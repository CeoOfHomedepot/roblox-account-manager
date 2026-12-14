using System;
using System.Threading;

namespace RAM.NetRouting.Routing
{
    /// <summary>
    /// Which process owns which local UDP port, as reported by the driver's socket and flow events.
    ///
    /// IPv4 and IPv6 have separate port spaces: two unrelated sockets may hold the same port number, one in each.
    /// So there is one table per family, and an event only speaks for its own. The exception is a dual-stack socket
    /// (an IPv6 socket that also carries IPv4): its bind is reported as IPv6, so an IPv6 bind also claims the IPv4
    /// port, but only when nobody is known to hold it.
    ///
    /// Ownership ends when the driver reports the socket closed. That matters as much as learning it: a stale entry
    /// would attribute the first packets of the port's next user to whoever had it before.
    ///
    /// Reads are a single array access and are safe from any thread. Writes come from the two event threads.
    /// </summary>
    internal sealed class PortOwners
    {
        /// <summary>Nothing is known about the port.</summary>
        public const uint NotSeen = 0;

        /// <summary>Packets were seen from the port, the driver never said whose it is, and waiting for it was given up.</summary>
        public const uint NotReported = uint.MaxValue;

        private sealed class Family
        {
            public readonly uint[] Owner = new uint[65536];

            // The endpoint ID of the bind that claimed the port, to recognise the close of that same socket.
            public readonly ulong[] Endpoint = new ulong[65536];

            // When the first packet from a port nobody has claimed was seen (tick count, never 0 when set).
            public readonly int[] FirstUnclaimed = new int[65536];
        }

        private readonly Family _v4 = new Family();
        private readonly Family _v6 = new Family();

        private Family Of(bool ipv6) => ipv6 ? _v6 : _v4;

        public uint Read(bool ipv6, ushort port) => Volatile.Read(ref Of(ipv6).Owner[port]);

        /// <summary>
        /// The driver reported that <paramref name="processId"/> uses the port (a bind, a connect or a new flow).
        /// </summary>
        /// <param name="bindEndpoint">The endpoint ID if the report is a bind, otherwise 0.</param>
        /// <param name="previousV4">Who held the IPv4 port before, when <paramref name="v4Changed"/> is true.</param>
        /// <param name="v4Changed">The IPv4 port changed hands, directly or through a dual-stack bind.</param>
        public void Report(bool ipv6, ushort port, uint processId, ulong bindEndpoint, out uint previousV4, out bool v4Changed)
        {
            previousV4 = NotSeen;
            v4Changed = false;

            if (processId == 0 || processId == NotReported) return;

            Family family = Of(ipv6);
            uint previous = Interlocked.Exchange(ref family.Owner[port], processId);

            Volatile.Write(ref family.FirstUnclaimed[port], 0);

            if (bindEndpoint != 0) Volatile.Write(ref family.Endpoint[port], bindEndpoint);

            if (!ipv6)
            {
                previousV4 = previous;
                v4Changed = previous != processId;

                return;
            }

            if (bindEndpoint == 0) return;

            // An IPv6 bind may be a dual-stack socket. Claim the IPv4 port too, unless someone is known to hold it:
            // an IPv4 socket's own events are the better witness and must not be overridden by a guess.
            uint current = Volatile.Read(ref _v4.Owner[port]);

            if ((current == NotSeen || current == NotReported) && Interlocked.CompareExchange(ref _v4.Owner[port], processId, current) == current)
            {
                Volatile.Write(ref _v4.Endpoint[port], bindEndpoint);
                Volatile.Write(ref _v4.FirstUnclaimed[port], 0);

                previousV4 = current;
                v4Changed = true;
            }
        }

        /// <summary>
        /// The driver reported a close. Windows reports both the end of a socket's "connection" and the release of
        /// its port; either means the socket is gone, as long as it is the socket that claimed the port.
        /// </summary>
        /// <returns>True when the IPv4 port was released by this.</returns>
        public bool Closed(bool ipv6, ushort port, uint processId, ulong endpoint, ushort remotePort)
        {
            bool v4Released = false;

            if (Release(Of(ipv6), port, processId, endpoint, remotePort)) v4Released = !ipv6;

            // The IPv4 half of a dual-stack socket goes with it. Only if it was claimed by that very bind.
            if (ipv6 && endpoint != 0 && Volatile.Read(ref _v4.Endpoint[port]) == endpoint && Release(_v4, port, processId, endpoint, remotePort))
                v4Released = true;

            return v4Released;
        }

        private static bool Release(Family family, ushort port, uint processId, ulong endpoint, ushort remotePort)
        {
            ulong boundBy = Volatile.Read(ref family.Endpoint[port]);

            // Known bind: only that socket's close counts (another socket may have used the number before).
            // Unknown bind (the socket predates the router): only the release of the port itself, which has no remote side.
            bool sameSocket = boundBy != 0 ? endpoint == boundBy : remotePort == 0;

            if (!sameSocket) return false;

            bool released = Interlocked.CompareExchange(ref family.Owner[port], NotSeen, processId) == processId;

            // A port given up on belongs to a socket whose events were never seen; a close on that number is the
            // best sign there will be that it is free again.
            if (!released) Interlocked.CompareExchange(ref family.Owner[port], NotSeen, NotReported);

            if (released || boundBy == endpoint) Volatile.Write(ref family.Endpoint[port], 0);

            Volatile.Write(ref family.FirstUnclaimed[port], 0);

            return released;
        }

        /// <summary>Records an owner found in Windows' own socket table at start-up; never overrides a live report.</summary>
        public void Seed(bool ipv6, ushort port, uint processId)
        {
            if (port == 0 || processId == 0) return;

            Interlocked.CompareExchange(ref Of(ipv6).Owner[port], processId, NotSeen);

            // May be dual-stack; see Report.
            if (ipv6) Interlocked.CompareExchange(ref _v4.Owner[port], processId, NotSeen);
        }

        /// <summary>The process is gone: none of its ports are its any more.</summary>
        public void Forget(uint processId)
        {
            foreach (Family family in new[] { _v4, _v6 })
                for (int port = 0; port < family.Owner.Length; port++)
                    Interlocked.CompareExchange(ref family.Owner[port], NotSeen, processId);
        }

        /// <summary>Whether packets from this unclaimed port are already being waited on (so the caller need not spin again).</summary>
        public bool IsWaiting(bool ipv6, ushort port) => Volatile.Read(ref Of(ipv6).FirstUnclaimed[port]) != 0;

        /// <summary>
        /// A packet arrived from a port nobody has claimed. True while it is still within <paramref name="graceMs"/>
        /// of the first such packet, i.e. while it is worth holding traffic back for the driver's report.
        /// </summary>
        public bool WithinGrace(bool ipv6, ushort port, int graceMs)
        {
            Family family = Of(ipv6);
            int now = Environment.TickCount | 1; // never 0, which means "not waiting"
            int first = Volatile.Read(ref family.FirstUnclaimed[port]);

            if (first == 0)
            {
                Volatile.Write(ref family.FirstUnclaimed[port], now);

                return graceMs > 0;
            }

            return unchecked(now - first) < graceMs;
        }

        /// <summary>Stops waiting for the port's owner. True if this call is the one that gave up.</summary>
        public bool GiveUp(bool ipv6, ushort port)
        {
            Family family = Of(ipv6);

            Volatile.Write(ref family.FirstUnclaimed[port], 0);

            return Interlocked.CompareExchange(ref family.Owner[port], NotReported, NotSeen) == NotSeen;
        }
    }
}
