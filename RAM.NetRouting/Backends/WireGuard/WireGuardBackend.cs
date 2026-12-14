using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.WireGuard
{
    /// <summary>
    /// Routes a process's game traffic through a WireGuard tunnel that exists only inside this process.
    ///
    /// There is no network adapter and no route: BoringTun does the cryptography on packets the router hands it, and
    /// the result leaves through one ordinary UDP socket. Nothing else on the machine can use the tunnel or is
    /// affected by it, which is the point of routing per process.
    ///
    /// The server only accepts packets from the tunnel's inner address, so outgoing packets get that as their
    /// source (the port is kept) and incoming ones are matched back to the client socket by that port.
    /// </summary>
    public sealed class WireGuardBackend : IRouteBackend, IDatagramPathProvider
    {
        private readonly WireGuardOptions _options;
        private readonly uint _tunnelAddress;
        private readonly SemaphoreSlim _startGate = new SemaphoreSlim(1, 1);

        // Inner destination port -> who gets packets addressed to it. Lookups do not allocate.
        private readonly ConcurrentDictionary<ushort, IInnerEndpoint> _endpoints = new ConcurrentDictionary<ushort, IInnerEndpoint>();

        private Tunnel? _tunnel;
        private int _disposed;

        public WireGuardBackend(WireGuardOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _tunnelAddress = Ipv4Udp.ToUInt32(options.Address);
        }

        public string Name => _options.ToString();

        public RouteBackendKind Kind => RouteBackendKind.WireGuard;

        public async ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken)
        {
            Tunnel tunnel = await EnsureTunnelAsync(cancellationToken).ConfigureAwait(false);
            Relay relay = new Relay(this, tunnel, sink);

            _endpoints[sink.LocalPort] = relay;

            // The tunnel may have failed between the two lines above, after it told the endpoints it knew about.
            if (tunnel.IsClosed)
            {
                relay.Dispose();

                throw new RouterException(RouterError.RelayLost, $"The WireGuard tunnel to {_options.EndpointHost} closed while it was being set up.");
            }

            return relay;
        }

        public async ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken)
        {
            Tunnel tunnel = await EnsureTunnelAsync(cancellationToken).ConfigureAwait(false);

            // A source port of our own inside the tunnel, away from the range clients are given by Windows.
            for (int attempt = 0; attempt < 64; attempt++)
            {
                ushort local = (ushort)Random.Shared.Next(20000, 40000);
                ProbeChannel channel = new ProbeChannel(this, tunnel, local, address, port);

                if (_endpoints.TryAdd(local, channel)) return channel;
            }

            throw new RouterException(RouterError.Unknown, "No free port inside the WireGuard tunnel for a probe.");
        }

        /// <summary>The tunnel as one of the routes to a multipath relay.</summary>
        async ValueTask<IDatagramPath> IDatagramPathProvider.OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken)
        {
            Tunnel tunnel = await EnsureTunnelAsync(cancellationToken).ConfigureAwait(false);

            for (int attempt = 0; attempt < 64; attempt++)
            {
                ushort local = (ushort)Random.Shared.Next(20000, 40000);
                DatagramPath route = new DatagramPath(this, tunnel, local, destination, path, sink);

                if (!_endpoints.TryAdd(local, route)) continue;

                // As in OpenRelayAsync: the tunnel may have failed just before the entry it would have told existed.
                if (tunnel.IsClosed)
                {
                    route.Dispose();

                    throw new RouterException(RouterError.RelayLost, $"The WireGuard tunnel to {_options.EndpointHost} closed while it was being set up.");
                }

                return route;
            }

            throw new RouterException(RouterError.Unknown, "No free port inside the WireGuard tunnel for a multipath route.");
        }

        private async Task<Tunnel> EnsureTunnelAsync(CancellationToken cancellationToken)
        {
            Tunnel? existing = Volatile.Read(ref _tunnel);

            if (existing != null && !existing.IsClosed) return existing;

            await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                existing = _tunnel;

                if (existing != null && !existing.IsClosed) return existing;

                NativeAssets.EnsureWireGuard();

                uint abi = WireGuardNative.ramwg_abi_version();

                if (abi != WireGuardNative.AbiVersion)
                    throw new RouterException(RouterError.WireGuardUnavailable, $"The WireGuard library in this build is version {abi} of its interface; this code expects {WireGuardNative.AbiVersion}.");

                IPAddress endpoint = await ResolveEndpointAsync(cancellationToken).ConfigureAwait(false);
                Tunnel tunnel = Tunnel.Open(this, new IPEndPoint(endpoint, _options.EndpointPort));

                try
                {
                    await tunnel.WaitForHandshakeAsync(_options.HandshakeTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    tunnel.Close(null);

                    throw;
                }

                Volatile.Write(ref _tunnel, tunnel);

                return tunnel;
            }
            finally
            {
                _startGate.Release();
            }
        }

        private async Task<IPAddress> ResolveEndpointAsync(CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(_options.EndpointHost, out IPAddress? literal))
            {
                if (literal.AddressFamily == AddressFamily.InterNetwork) return literal;

                throw new RouterException(RouterError.WireGuardConfiguration, "WireGuard configuration: the endpoint is an IPv6 address. Only IPv4 endpoints are supported.");
            }

            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(_options.EndpointHost, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);

                if (addresses.Length > 0) return addresses[0];
            }
            catch (SocketException x)
            {
                throw new RouterException(RouterError.RelayUnreachable, $"The WireGuard endpoint {_options.EndpointHost} could not be looked up: {x.Message}", x, x.ErrorCode);
            }

            throw new RouterException(RouterError.RelayUnreachable, $"The WireGuard endpoint {_options.EndpointHost} has no IPv4 address.");
        }

        /// <summary>A decrypted packet from the server: find the socket or probe it is for.</summary>
        private void Demux(byte[] buffer, int length)
        {
            if (!Ipv4Udp.TryParse(buffer.AsSpan(0, length), out UdpPacketInfo info) || info.IsFragment) return;
            if (info.DestinationAddress != _tunnelAddress) return;

            if (_endpoints.TryGetValue(info.DestinationPort, out IInnerEndpoint? endpoint))
                endpoint.OnPacket(buffer, in info);
        }

        /// <summary>The tunnel died on its own: everyone using it has to know, and the next user starts a new one.</summary>
        private void OnTunnelFaulted(Tunnel tunnel, RouterException error)
        {
            Interlocked.CompareExchange(ref _tunnel, null, tunnel);

            foreach (KeyValuePair<ushort, IInnerEndpoint> entry in _endpoints)
            {
                if (entry.Value.Tunnel != tunnel) continue;

                if (_endpoints.TryRemove(entry)) entry.Value.OnFault(error);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await _startGate.WaitAsync().ConfigureAwait(false);

            try
            {
                Interlocked.Exchange(ref _tunnel, null)?.Close(null);
                _endpoints.Clear();
            }
            finally
            {
                _startGate.Release();
            }
        }

        private interface IInnerEndpoint
        {
            Tunnel Tunnel { get; }

            /// <summary>A whole inner packet at the start of <paramref name="buffer"/>, which the endpoint may write to until it returns.</summary>
            void OnPacket(byte[] buffer, in UdpPacketInfo info);

            void OnFault(RouterException error);
        }

        /// <summary>One BoringTun session and the UDP socket its encrypted side lives on.</summary>
        private sealed class Tunnel
        {
            private readonly WireGuardBackend _owner;
            private readonly Socket _socket;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();

            // Guards the native handle: no call may run while, or after, it is freed.
            private readonly object _handleGate = new object();
            private nint _handle;

            // Senders share one output buffer; there is normally a single sender (the capture loop).
            private readonly object _sendGate = new object();
            private readonly byte[] _sendBuffer = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);

            private int _closed;

            public bool IsClosed => Volatile.Read(ref _closed) != 0;

            private Tunnel(WireGuardBackend owner, Socket socket, nint handle)
            {
                _owner = owner;
                _socket = socket;
                _handle = handle;
            }

            public static unsafe Tunnel Open(WireGuardBackend owner, IPEndPoint endpoint)
            {
                WireGuardOptions options = owner._options;
                Socket socket;

                try { socket = OwnSockets.CreateConnected(endpoint); }
                catch (SocketException x)
                {
                    throw new RouterException(RouterError.RelayUnreachable, $"Could not open a socket to the WireGuard endpoint {endpoint}: {x.Message}", x, x.ErrorCode);
                }

                socket.Blocking = false; // a full send buffer drops the packet instead of stalling the capture loop

                nint handle;

                fixed (byte* privateKey = options.PrivateKey)
                fixed (byte* publicKey = options.PeerPublicKey)
                fixed (byte* presharedKey = options.PresharedKey)
                    handle = WireGuardNative.ramwg_tunnel_new(privateKey, publicKey, presharedKey, options.PersistentKeepalive, (uint)Random.Shared.Next(1, 1 << 24));

                if (handle == 0)
                {
                    OwnSockets.Close(socket);

                    throw new RouterException(RouterError.WireGuardConfiguration, "WireGuard configuration: the keys were not accepted.");
                }

                Tunnel tunnel = new Tunnel(owner, socket, handle);

                _ = Task.Run(tunnel.ReceiveLoopAsync);
                _ = Task.Run(tunnel.TimerLoopAsync);

                return tunnel;
            }

            public async Task WaitForHandshakeAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                SendHandshake();

                long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

                while (!HasHandshake())
                {
                    if (IsClosed || Environment.TickCount64 >= deadline)
                        throw new RouterException(RouterError.RelayUnreachable,
                            $"The WireGuard server {_owner._options.EndpointHost}:{_owner._options.EndpointPort} did not complete a handshake within {timeout.TotalSeconds:0.#} seconds. " +
                            "Check the endpoint and the keys; a server that does not know this key simply stays silent.");

                    await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                }
            }

            private unsafe bool HasHandshake()
            {
                WireGuardStats stats = default;

                lock (_handleGate)
                {
                    if (_handle == 0 || WireGuardNative.ramwg_stats(_handle, &stats) != WireGuardNative.Done) return false;
                }

                return stats.SecondsSinceHandshake >= 0;
            }

            private unsafe void SendHandshake()
            {
                lock (_sendGate)
                {
                    nuint written = 0;
                    int code;

                    lock (_handleGate)
                    {
                        if (_handle == 0) return;

                        fixed (byte* dst = _sendBuffer)
                            code = WireGuardNative.ramwg_handshake(_handle, dst, (nuint)_sendBuffer.Length, &written, 1);
                    }

                    if (code == WireGuardNative.WriteToNetwork) SendToPeer(_sendBuffer.AsSpan(0, (int)written));
                }
            }

            /// <summary>Encrypts and sends one inner IP packet. Hot path: no allocation, no blocking.</summary>
            public unsafe bool Send(ReadOnlySpan<byte> packet)
            {
                lock (_sendGate)
                {
                    nuint written = 0;
                    int code;

                    lock (_handleGate)
                    {
                        if (_handle == 0) return false;

                        fixed (byte* src = packet)
                        fixed (byte* dst = _sendBuffer)
                            code = WireGuardNative.ramwg_encapsulate(_handle, src, (nuint)packet.Length, dst, (nuint)_sendBuffer.Length, &written);
                    }

                    // Without a session BoringTun keeps the packet and hands back a handshake to send instead;
                    // either way what it wrote goes to the peer.
                    return code == WireGuardNative.WriteToNetwork && SendToPeer(_sendBuffer.AsSpan(0, (int)written));
                }
            }

            private bool SendToPeer(ReadOnlySpan<byte> datagram)
            {
                try
                {
                    _socket.Send(datagram, SocketFlags.None, out SocketError error);

                    return error == SocketError.Success;
                }
                catch (ObjectDisposedException) { return false; }
            }

            private async Task ReceiveLoopAsync()
            {
                byte[] encrypted = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);
                byte[] plain = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);

                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        int received;

                        try { received = await _socket.ReceiveAsync(encrypted.AsMemory(0, PacketBufferPool.DatagramSize), SocketFlags.None, _stop.Token).ConfigureAwait(false); }
                        catch (SocketException x) when (x.SocketErrorCode == SocketError.MessageSize)
                        {
                            continue; // larger than any game packet: dropped, and no reason to take the tunnel down
                        }

                        Process(encrypted.AsSpan(0, received), plain);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException x)
                {
                    Close(new RouterException(RouterError.RelayLost, $"The WireGuard tunnel's socket failed: {x.Message}", x, x.ErrorCode));
                }
                finally
                {
                    PacketBufferPool.Return(encrypted);
                    PacketBufferPool.Return(plain);
                }
            }

            /// <summary>One datagram from the server: a handshake message, a keep-alive or an encrypted packet.</summary>
            private void Process(ReadOnlySpan<byte> datagram, byte[] plain)
            {
                int code = Decapsulate(datagram, plain, out int written);

                // Handshake replies, and after a handshake the packets that waited for it, come out one per call.
                while (code == WireGuardNative.WriteToNetwork)
                {
                    SendToPeer(plain.AsSpan(0, written));

                    code = Decapsulate(ReadOnlySpan<byte>.Empty, plain, out written);
                }

                if (code == WireGuardNative.WriteToTunnelV4) _owner.Demux(plain, written);
            }

            private unsafe int Decapsulate(ReadOnlySpan<byte> datagram, byte[] plain, out int written)
            {
                nuint count = 0;
                int code;

                lock (_handleGate)
                {
                    if (_handle == 0) { written = 0; return WireGuardNative.ErrorArgument; }

                    fixed (byte* src = datagram)
                    fixed (byte* dst = plain)
                        code = WireGuardNative.ramwg_decapsulate(_handle, src, (nuint)datagram.Length, dst, (nuint)plain.Length, &count);
                }

                written = (int)count;

                return code;
            }

            /// <summary>WireGuard's clockwork: handshake retries, key rotation every two minutes, keep-alives.</summary>
            private async Task TimerLoopAsync()
            {
                byte[] buffer = new byte[256];

                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        await Task.Delay(250, _stop.Token).ConfigureAwait(false);

                        int code = Tick(buffer, out int written);

                        if (code == WireGuardNative.WriteToNetwork)
                            SendToPeer(buffer.AsSpan(0, written));
                        else if (code == WireGuardNative.ErrorConnectionExpired || code == WireGuardNative.ErrorPanic)
                        {
                            Close(new RouterException(RouterError.RelayLost, code == WireGuardNative.ErrorPanic
                                ? "The WireGuard library failed internally; the tunnel was closed."
                                : $"The WireGuard server {_owner._options.EndpointHost} stopped answering; the tunnel was closed."));

                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }

            private unsafe int Tick(byte[] buffer, out int written)
            {
                nuint count = 0;
                int code;

                lock (_handleGate)
                {
                    if (_handle == 0) { written = 0; return WireGuardNative.Done; }

                    fixed (byte* dst = buffer)
                        code = WireGuardNative.ramwg_tick(_handle, dst, (nuint)buffer.Length, &count);
                }

                written = (int)count;

                return code;
            }

            /// <summary>Stops the tunnel. With <paramref name="fault"/> set, everyone using it is told why.</summary>
            public void Close(RouterException? fault)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                _stop.Cancel();

                OwnSockets.Close(_socket);

                lock (_handleGate)
                {
                    WireGuardNative.ramwg_tunnel_free(_handle);

                    _handle = 0;
                }

                // Not returned to the pool: a sender may still be inside Send with it. One buffer per tunnel lifetime.

                if (fault != null) _owner.OnTunnelFaulted(this, fault);
            }
        }

        private sealed class Relay : IFlowRelay, IInnerEndpoint
        {
            private readonly WireGuardBackend _owner;
            private readonly IRelaySink _sink;
            private int _closed;

            public Tunnel Tunnel { get; }

            public Relay(WireGuardBackend owner, Tunnel tunnel, IRelaySink sink)
            {
                _owner = owner;
                _sink = sink;
                Tunnel = tunnel;
            }

            public bool Send(Span<byte> packet, in UdpPacketInfo info)
            {
                // The UDP checksum covers the whole datagram; one piece of it cannot be re-addressed on its own.
                if (info.IsFragment || Volatile.Read(ref _closed) != 0) return false;

                Span<byte> whole = packet.Slice(0, info.TotalLength);

                Ipv4Udp.SetSourceAddress(whole, _owner._tunnelAddress);

                // Captured packets often leave the checksums for the network card to fill in. There is no card inside
                // the tunnel, and the source address just changed anyway.
                return Ipv4Udp.ComputeChecksums(whole) && Tunnel.Send(whole);
            }

            public void OnPacket(byte[] buffer, in UdpPacketInfo info) => _sink.DeliverPacket(buffer.AsSpan(0, info.TotalLength), in info);

            public void OnFault(RouterException error)
            {
                if (Interlocked.Exchange(ref _closed, 1) == 0) _sink.RelayFaulted(error);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                // Only if the port is still ours: a newer socket on the same port may have replaced the entry.
                _owner._endpoints.TryRemove(new KeyValuePair<ushort, IInnerEndpoint>(_sink.LocalPort, this));
            }
        }

        private sealed class ProbeChannel : IProbeChannel, IInnerEndpoint
        {
            private readonly WireGuardBackend _owner;
            private readonly ushort _localPort;
            private readonly uint _address;
            private readonly ushort _port;
            private readonly Channel<byte[]> _replies = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });
            private ushort _identification;

            public Tunnel Tunnel { get; }

            public ProbeChannel(WireGuardBackend owner, Tunnel tunnel, ushort localPort, uint address, ushort port)
            {
                _owner = owner;
                _localPort = localPort;
                _address = address;
                _port = port;
                Tunnel = tunnel;
            }

            public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            {
                byte[] packet = new byte[Ipv4Udp.Headroom + payload.Length];

                payload.CopyTo(packet.AsMemory(Ipv4Udp.Headroom));

                Ipv4Udp.WriteHeaders(packet, _owner._tunnelAddress, _localPort, _address, _port, payload.Length, ++_identification);
                Ipv4Udp.ComputeChecksums(packet);

                Tunnel.Send(packet);

                return default;
            }

            public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                byte[] reply = await _replies.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int length = Math.Min(reply.Length, buffer.Length);

                reply.AsMemory(0, length).CopyTo(buffer);

                return length;
            }

            public void OnPacket(byte[] buffer, in UdpPacketInfo info)
            {
                if (info.SourceAddress != _address || info.SourcePort != _port) return;

                _replies.Writer.TryWrite(buffer.AsSpan(info.PayloadOffset, info.PayloadLength).ToArray());
            }

            public void OnFault(RouterException error) => _replies.Writer.TryComplete(error);

            public ValueTask DisposeAsync()
            {
                _owner._endpoints.TryRemove(new KeyValuePair<ushort, IInnerEndpoint>(_localPort, this));
                _replies.Writer.TryComplete();

                return default;
            }
        }

        /// <summary>A UDP conversation with one address through the tunnel, from an inner port of its own.</summary>
        private sealed class DatagramPath : IDatagramPath, IInnerEndpoint
        {
            private readonly WireGuardBackend _owner;
            private readonly ushort _localPort;
            private readonly uint _address;
            private readonly ushort _port;
            private readonly int _path;
            private readonly IDatagramPathSink _sink;
            private int _identification;
            private int _closed;

            public Tunnel Tunnel { get; }

            public DatagramPath(WireGuardBackend owner, Tunnel tunnel, ushort localPort, IPEndPoint destination, int path, IDatagramPathSink sink)
            {
                _owner = owner;
                _localPort = localPort;
                _address = Ipv4Udp.ToUInt32(destination.Address);
                _port = (ushort)destination.Port;
                _path = path;
                _sink = sink;
                Tunnel = tunnel;
            }

            // The inner IPv4 and UDP headers are written in front of the datagram, in the caller's buffer.
            public int Headroom => Ipv4Udp.Headroom;

            public bool Send(byte[] buffer, int offset, int length)
            {
                if (Volatile.Read(ref _closed) != 0) return false;

                Span<byte> packet = buffer.AsSpan(offset - Ipv4Udp.Headroom, Ipv4Udp.Headroom + length);

                Ipv4Udp.WriteHeaders(packet, _owner._tunnelAddress, _localPort, _address, _port, length, (ushort)Interlocked.Increment(ref _identification));

                return Ipv4Udp.ComputeChecksums(packet) && Tunnel.Send(packet);
            }

            public void OnPacket(byte[] buffer, in UdpPacketInfo info)
            {
                if (info.SourceAddress != _address || info.SourcePort != _port || Volatile.Read(ref _closed) != 0) return;

                _sink.OnDatagram(_path, buffer, info.PayloadOffset, info.PayloadLength);
            }

            public void OnFault(RouterException error)
            {
                if (Volatile.Read(ref _closed) == 0) _sink.OnPathFaulted(_path, error);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                _owner._endpoints.TryRemove(new KeyValuePair<ushort, IInnerEndpoint>(_localPort, this));
            }
        }
    }
}
