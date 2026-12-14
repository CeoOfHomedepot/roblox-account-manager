using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.Socks5
{
    /// <summary>
    /// Routes a process's game traffic through a SOCKS5 proxy with UDP ASSOCIATE.
    ///
    /// Each local socket of the process gets an association of its own. That is what lets replies find their way
    /// back: the proxy tells us which server a datagram came from, and the association it arrived on tells us which
    /// client socket it is for.
    /// </summary>
    public sealed class Socks5Backend : IRouteBackend, IDatagramPathProvider
    {
        private readonly Socks5Options _options;

        public Socks5Backend(Socks5Options options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public string Name => _options.ToString();

        public RouteBackendKind Kind => RouteBackendKind.Socks5;

        public async ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken)
        {
            Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(_options, cancellationToken).ConfigureAwait(false);

            return new Relay(association, sink, _options);
        }

        public async ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken)
        {
            Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(_options, cancellationToken).ConfigureAwait(false);

            return new ProbeChannel(association, address, port);
        }

        /// <summary>The proxy as one of the routes to a multipath relay: an association whose only destination is the relay.</summary>
        async ValueTask<IDatagramPath> IDatagramPathProvider.OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken)
        {
            Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(_options, cancellationToken).ConfigureAwait(false);

            return new DatagramPath(association, destination, path, sink, _options);
        }

        public ValueTask DisposeAsync() => default; // relays and probe channels own their connections

        private sealed class DatagramPath : IDatagramPath
        {
            private readonly Socks5UdpAssociation _association;
            private readonly Socket _udp;
            private readonly uint _address;
            private readonly ushort _port;
            private readonly int _path;
            private readonly IDatagramPathSink _sink;
            private readonly Socks5Options _options;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private int _closed;

            public DatagramPath(Socks5UdpAssociation association, IPEndPoint destination, int path, IDatagramPathSink sink, Socks5Options options)
            {
                _association = association;
                _udp = association.Udp;
                _address = Ipv4Udp.ToUInt32(destination.Address);
                _port = (ushort)destination.Port;
                _path = path;
                _sink = sink;
                _options = options;

                _udp.Blocking = false;

                _ = Task.Run(ReceiveLoopAsync);
                _ = Task.Run(WatchControlAsync);
            }

            public int Headroom => Socks5Datagram.Ipv4HeaderLength;

            public bool Send(byte[] buffer, int offset, int length)
            {
                if (Volatile.Read(ref _closed) != 0) return false;

                int start = offset - Socks5Datagram.Ipv4HeaderLength;

                Socks5Datagram.WriteIpv4Header(buffer.AsSpan(start, Socks5Datagram.Ipv4HeaderLength), _address, _port);

                try
                {
                    _udp.Send(buffer.AsSpan(start, Socks5Datagram.Ipv4HeaderLength + length), SocketFlags.None, out SocketError error);

                    return error == SocketError.Success;
                }
                catch (ObjectDisposedException) { return false; }
            }

            private async Task ReceiveLoopAsync()
            {
                byte[] buffer = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);

                // Received at an offset: what is delivered must have room for packet headers in front of its payload,
                // and the SOCKS header alone (10 bytes) is less than that.
                Memory<byte> window = buffer.AsMemory(Ipv4Udp.Headroom, PacketBufferPool.DatagramSize - Ipv4Udp.Headroom);

                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        int received;

                        try { received = await _udp.ReceiveAsync(window, SocketFlags.None, _stop.Token).ConfigureAwait(false); }
                        catch (SocketException x) when (x.SocketErrorCode == SocketError.MessageSize)
                        {
                            continue;
                        }

                        // Where the proxy says it came from is not checked: the relay's frames prove themselves.
                        if (Socks5Datagram.TryReadHeader(buffer.AsSpan(Ipv4Udp.Headroom, received), out _, out _, out int headerLength))
                            _sink.OnDatagram(_path, buffer, Ipv4Udp.Headroom + headerLength, received - headerLength);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException x)
                {
                    Fault(new RouterException(RouterError.RelayLost, $"the UDP relay of {_options} failed: {x.Message}", x, x.ErrorCode));
                }
                finally
                {
                    PacketBufferPool.Return(buffer);
                }
            }

            private async Task WatchControlAsync()
            {
                try { await _association.WaitForCloseAsync(_stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (!_stop.IsCancellationRequested)
                    Fault(new RouterException(RouterError.RelayLost, $"{_options} closed the connection that keeps its UDP relay open."));
            }

            private void Fault(RouterException error)
            {
                if (Volatile.Read(ref _closed) == 0) _sink.OnPathFaulted(_path, error);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                _stop.Cancel();
                _association.Dispose();
            }
        }

        private sealed class Relay : IFlowRelay
        {
            private readonly Socks5UdpAssociation _association;
            private readonly Socket _udp;
            private readonly IRelaySink _sink;
            private readonly Socks5Options _options;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private int _closed;

            public Relay(Socks5UdpAssociation association, IRelaySink sink, Socks5Options options)
            {
                _association = association;
                _udp = association.Udp;
                _sink = sink;
                _options = options;

                // The capture loop must never wait on a full send buffer: a dropped game packet is better than a late one.
                _udp.Blocking = false;

                _ = Task.Run(ReceiveLoopAsync);
                _ = Task.Run(WatchControlAsync);
            }

            public bool Send(Span<byte> packet, in UdpPacketInfo info)
            {
                // A fragment is not a whole datagram and the proxy would forward it as one.
                if (info.IsFragment || Volatile.Read(ref _closed) != 0) return false;

                // The IP and UDP headers in front of the payload (28 bytes) are of no use to the proxy, and the SOCKS
                // header (10 bytes) fits in their place: the payload goes out without being copied.
                int start = info.PayloadOffset - Socks5Datagram.Ipv4HeaderLength;

                Socks5Datagram.WriteIpv4Header(packet.Slice(start, Socks5Datagram.Ipv4HeaderLength), info.DestinationAddress, info.DestinationPort);

                try
                {
                    _udp.Send(packet.Slice(start, Socks5Datagram.Ipv4HeaderLength + info.PayloadLength), SocketFlags.None, out SocketError error);

                    return error == SocketError.Success;
                }
                catch (ObjectDisposedException) { return false; }
            }

            private async Task ReceiveLoopAsync()
            {
                byte[] buffer = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);

                // Received at an offset so the sink can write packet headers in front of the payload in place.
                Memory<byte> window = buffer.AsMemory(Ipv4Udp.Headroom, PacketBufferPool.DatagramSize - Ipv4Udp.Headroom);

                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        int received;

                        try { received = await _udp.ReceiveAsync(window, SocketFlags.None, _stop.Token).ConfigureAwait(false); }
                        catch (SocketException x) when (x.SocketErrorCode == SocketError.MessageSize)
                        {
                            continue; // larger than any game packet: dropped, and no reason to give up the relay
                        }

                        Deliver(buffer, received);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException x)
                {
                    Fault(new RouterException(RouterError.RelayLost, $"The UDP relay of {_options} failed: {x.Message}", x, x.ErrorCode));
                }
                finally
                {
                    PacketBufferPool.Return(buffer);
                }
            }

            private void Deliver(byte[] buffer, int received)
            {
                if (!Socks5Datagram.TryReadHeader(buffer.AsSpan(Ipv4Udp.Headroom, received), out uint address, out ushort port, out int headerLength)) return;

                _sink.DeliverDatagram(buffer, Ipv4Udp.Headroom + headerLength, received - headerLength, address, port);
            }

            private async Task WatchControlAsync()
            {
                try { await _association.WaitForCloseAsync(_stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (!_stop.IsCancellationRequested)
                    Fault(new RouterException(RouterError.RelayLost, $"{_options} closed the connection that keeps the UDP relay open."));
            }

            private void Fault(RouterException error)
            {
                if (Close()) _sink.RelayFaulted(error);
            }

            private bool Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

                _stop.Cancel();
                _association.Dispose();

                return true;
            }

            public void Dispose() => Close();
        }

        private sealed class ProbeChannel : IProbeChannel
        {
            private readonly Socks5UdpAssociation _association;
            private readonly uint _address;
            private readonly ushort _port;
            private readonly byte[] _buffer = new byte[PacketBufferPool.DatagramSize];

            public ProbeChannel(Socks5UdpAssociation association, uint address, ushort port)
            {
                _association = association;
                _address = address;
                _port = port;
            }

            public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            {
                byte[] datagram = new byte[Socks5Datagram.Ipv4HeaderLength + payload.Length];

                Socks5Datagram.WriteIpv4Header(datagram, _address, _port);
                payload.CopyTo(datagram.AsMemory(Socks5Datagram.Ipv4HeaderLength));

                await _association.Udp.SendAsync(datagram.AsMemory(), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }

            public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                while (true)
                {
                    int received = await _association.Udp.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None, cancellationToken).ConfigureAwait(false);

                    if (!TryUnwrap(received, out int offset, out int length)) continue;

                    length = Math.Min(length, buffer.Length);

                    _buffer.AsMemory(offset, length).CopyTo(buffer);

                    return length;
                }
            }

            /// <summary>Accepts only datagrams the proxy says came from the address being probed.</summary>
            private bool TryUnwrap(int received, out int offset, out int length)
            {
                offset = 0; length = 0;

                if (!Socks5Datagram.TryReadHeader(_buffer.AsSpan(0, received), out uint address, out ushort port, out int headerLength)) return false;
                if (address != _address || port != _port) return false;

                offset = headerLength;
                length = received - headerLength;

                return true;
            }

            public ValueTask DisposeAsync()
            {
                _association.Dispose();

                return default;
            }
        }
    }
}
