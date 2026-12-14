using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends
{
    /// <summary>
    /// The ISP route. The router does not relay anything for it: a packet on this route is handed straight back to
    /// Windows untouched. What this class provides is the probe side, so the ISP can be measured like any relay.
    /// </summary>
    public sealed class DirectBackend : IRouteBackend
    {
        public static readonly DirectBackend Instance = new DirectBackend();

        private DirectBackend() { }

        public string Name => "direct";

        public RouteBackendKind Kind => RouteBackendKind.Direct;

        public ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The direct route has no relay; the router passes its packets through.");

        public ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken)
        {
            Socket socket = OwnSockets.CreateConnected(new IPEndPoint(Ipv4Udp.ToIPAddress(address), port));

            return new ValueTask<IProbeChannel>(new SocketProbeChannel(socket));
        }

        public ValueTask DisposeAsync() => default; // the one shared instance owns nothing

        /// <summary>A probe path that is just a connected UDP socket.</summary>
        private sealed class SocketProbeChannel : IProbeChannel
        {
            private Socket? _socket;

            public SocketProbeChannel(Socket socket) => _socket = socket;

            public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            {
                Socket socket = _socket ?? throw new ObjectDisposedException(nameof(SocketProbeChannel));

                await socket.SendAsync(payload, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                Socket socket = _socket ?? throw new ObjectDisposedException(nameof(SocketProbeChannel));

                return socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                OwnSockets.Close(Interlocked.Exchange(ref _socket, null));

                return default;
            }
        }
    }
}
