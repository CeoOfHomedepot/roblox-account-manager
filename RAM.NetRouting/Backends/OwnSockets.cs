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
        /// <param name="local">The address of the network adapter to send from; null lets Windows choose by its routes.</param>
        /// <param name="interfaceIndex">That adapter's interface index, or 0.</param>
        internal static Socket CreateConnected(IPEndPoint remote, IPAddress? local = null, int interfaceIndex = 0)
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            try
            {
                // Without this, one ICMP "port unreachable" from the far side makes the next receive fail with a reset.
                const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

                socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);

                socket.SendBufferSize = 1 << 20;
                socket.ReceiveBufferSize = 1 << 20;
                socket.Bind(new IPEndPoint(local ?? IPAddress.Any, 0));

                if (interfaceIndex > 0)
                {
                    // Sending from an adapter's address already keeps the packets on that adapter (Windows only sends
                    // a packet out of the interface that owns its source address). This says the same thing a second
                    // way, for the route lookup; if the option is refused the bind above still holds.
                    const int IP_UNICAST_IF = 31;

                    try { socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF, IPAddress.HostToNetworkOrder(interfaceIndex)); }
                    catch (SocketException) { }
                }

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
