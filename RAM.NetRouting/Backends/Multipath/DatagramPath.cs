using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.Multipath
{
    /// <summary>
    /// One route to the multipath relay: a way of getting datagrams to a single fixed address and back.
    /// Unlike a probe channel it is used for every game packet, so sending must not block and must not allocate.
    /// </summary>
    internal interface IDatagramPath : IDisposable
    {
        /// <summary>How many bytes in front of each datagram the route overwrites with its own framing.</summary>
        int Headroom { get; }

        /// <summary>
        /// Sends <paramref name="length"/> bytes at <paramref name="offset"/>. The <see cref="Headroom"/> bytes before
        /// them belong to the route for the duration of the call. False means the datagram was dropped.
        /// </summary>
        bool Send(byte[] buffer, int offset, int length);
    }

    internal interface IDatagramPathSink
    {
        /// <summary>
        /// A datagram arrived on route number <paramref name="path"/>. The buffer is the route's again on return, and
        /// until then the receiver may write anywhere in it. May be called before the route's opening has returned.
        /// </summary>
        void OnDatagram(int path, byte[] buffer, int offset, int length);

        /// <summary>The route stopped working and will deliver nothing more. It still has to be disposed.</summary>
        void OnPathFaulted(int path, RouterException error);
    }

    /// <summary>Something that can open routes: the plain network, a network adapter, a proxy, a tunnel.</summary>
    internal interface IDatagramPathProvider
    {
        ValueTask<IDatagramPath> OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken);
    }

    /// <summary>The plain route: a UDP socket, sent the way Windows routes it or from one particular adapter.</summary>
    internal sealed class SocketPathProvider : IDatagramPathProvider
    {
        private readonly IPAddress? _adapterAddress;

        /// <param name="adapterAddress">The IPv4 address of the adapter to use, or null for Windows' own choice.</param>
        public SocketPathProvider(IPAddress? adapterAddress) => _adapterAddress = adapterAddress;

        public ValueTask<IDatagramPath> OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken)
        {
            int interfaceIndex = _adapterAddress == null ? 0 : FindAdapter(_adapterAddress);
            Socket socket;

            try { socket = OwnSockets.CreateConnected(destination, _adapterAddress, interfaceIndex); }
            catch (SocketException x)
            {
                throw new RouterException(RouterError.RelayUnreachable, _adapterAddress == null
                    ? $"Could not open a socket to {destination}: {x.Message}"
                    : $"Could not open a socket to {destination} from the adapter with address {_adapterAddress}: {x.Message}", x, x.ErrorCode);
            }

            return new ValueTask<IDatagramPath>(new SocketPath(socket, path, sink));
        }

        /// <summary>The interface index of the adapter that has this address right now.</summary>
        private static int FindAdapter(IPAddress address)
        {
            List<string> present = new List<string>();

            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up) continue;

                    IPInterfaceProperties properties = adapter.GetIPProperties();

                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;

                        if (unicast.Address.Equals(address)) return properties.GetIPv4Properties().Index;

                        if (!IPAddress.IsLoopback(unicast.Address)) present.Add($"{unicast.Address} ({adapter.Name})");
                    }
                }
            }
            catch (NetworkInformationException x)
            {
                throw new RouterException(RouterError.RelayUnreachable, $"The network adapters could not be listed: {x.Message}", x, x.ErrorCode);
            }

            // Adapters come and go (a phone being plugged in, Wi-Fi reconnecting), so this is a route being down, not a mistake in the setup.
            throw new RouterException(RouterError.RelayUnreachable,
                $"No connected network adapter has the address {address}. " +
                (present.Count == 0 ? "No adapter is connected." : "Connected now: " + string.Join(", ", present) + "."));
        }

        private sealed class SocketPath : IDatagramPath
        {
            private readonly Socket _socket;
            private readonly int _path;
            private readonly IDatagramPathSink _sink;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private int _closed;

            public SocketPath(Socket socket, int path, IDatagramPathSink sink)
            {
                _socket = socket;
                _path = path;
                _sink = sink;

                // A full send buffer drops the packet; the capture loop never waits.
                _socket.Blocking = false;

                _ = Task.Run(ReceiveLoopAsync);
            }

            public int Headroom => 0;

            public bool Send(byte[] buffer, int offset, int length)
            {
                if (Volatile.Read(ref _closed) != 0) return false;

                try
                {
                    _socket.Send(buffer.AsSpan(offset, length), SocketFlags.None, out SocketError error);

                    return error == SocketError.Success;
                }
                catch (ObjectDisposedException) { return false; }
            }

            private async Task ReceiveLoopAsync()
            {
                byte[] buffer = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);

                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        int received;

                        try { received = await _socket.ReceiveAsync(buffer.AsMemory(0, PacketBufferPool.DatagramSize), SocketFlags.None, _stop.Token).ConfigureAwait(false); }
                        catch (SocketException x) when (x.SocketErrorCode == SocketError.MessageSize)
                        {
                            continue;
                        }

                        _sink.OnDatagram(_path, buffer, 0, received);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException x)
                {
                    // Typically the adapter went away under the socket.
                    if (Volatile.Read(ref _closed) == 0)
                        _sink.OnPathFaulted(_path, new RouterException(RouterError.RelayLost, $"its socket failed: {x.Message}", x, x.ErrorCode));
                }
                finally
                {
                    PacketBufferPool.Return(buffer);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                _stop.Cancel();

                OwnSockets.Close(_socket);
            }
        }
    }
}
