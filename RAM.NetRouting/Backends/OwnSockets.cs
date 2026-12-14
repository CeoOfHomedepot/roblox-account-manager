using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace RAM.NetRouting.Backends
{
    /// <summary>
    /// The UDP ports this process itself has open for relaying and probing.
    ///
    /// The capture filter matches on destination port, and proxies and tunnels live in the same high range as game
    /// servers (WireGuard's 51820 for one), so the router sees its own relay traffic. It has to let that through at
    /// once, without waiting for the driver to say who owns the socket, or relayed packets would queue behind
    /// themselves. A socket registers here before it sends anything.
    /// </summary>
    public static class OwnSockets
    {
        // One entry per port; counted because two sockets may share a port on different addresses.
        private static readonly int[] Counts = new int[65536];

        public static bool Contains(ushort port) => Volatile.Read(ref Counts[port]) > 0;

        internal static void Add(ushort port) => Interlocked.Increment(ref Counts[port]);

        internal static void Remove(ushort port) => Interlocked.Decrement(ref Counts[port]);

        /// <summary>
        /// A UDP socket connected to <paramref name="remote"/>, registered as ours, that never blocks the caller on send.
        /// Close it with <see cref="Close"/>.
        /// </summary>
        internal static Socket CreateConnected(IPEndPoint remote)
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            try
            {
                // Without this, one ICMP "port unreachable" from the far side makes the next receive fail with a reset.
                const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

                socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);

                socket.SendBufferSize = 1 << 20;
                socket.ReceiveBufferSize = 1 << 20;
                socket.Bind(new IPEndPoint(IPAddress.Any, 0));

                Add((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);

                try { socket.Connect(remote); }
                catch
                {
                    Remove((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);

                    throw;
                }

                return socket;
            }
            catch
            {
                socket.Dispose();

                throw;
            }
        }

        internal static void Close(Socket? socket)
        {
            if (socket == null) return;

            ushort port = 0;

            try { if (socket.LocalEndPoint is IPEndPoint local) port = (ushort)local.Port; }
            catch (ObjectDisposedException) { return; } // closed before: the port was released then
            catch (SocketException) { }

            socket.Dispose();

            if (port != 0) Remove(port);
        }
    }
}
