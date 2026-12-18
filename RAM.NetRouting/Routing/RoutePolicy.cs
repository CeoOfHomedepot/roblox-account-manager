using System;
using System.Threading;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Probing;

namespace RAM.NetRouting.Routing
{
    /// <summary>How one process's game traffic should travel.</summary>
    public sealed class RoutePolicy
    {
        /// <summary>Leave the process on the normal route. Assigning this is the same as not assigning anything.</summary>
        public static RoutePolicy Direct { get; } = new RoutePolicy(DirectBackend.Instance);

        /// <summary>The relay to use, or <see cref="DirectBackend.Instance"/>.</summary>
        public IRouteBackend Backend { get; }

        /// <summary>
        /// Always use the relay, whatever the latency, and never fall back to the ISP route: if the relay is down the
        /// process's game traffic is dropped until it is back. For running several accounts that must not share an
        /// address. Without it the router probes both routes and uses the relay only where it is actually better.
        /// </summary>
        public bool ForceIpIsolation { get; init; }

        public RoutePolicy(IRouteBackend backend)
        {
            Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        internal bool IsDirect => Backend.Kind == RouteBackendKind.Direct;

        internal bool Isolated => ForceIpIsolation && !IsDirect;
    }

    public sealed class RouterOptions
    {
        /// <summary>The destination ports that count as Roblox gameplay. Roblox documents UDP 49152-65535.</summary>
        public ushort GamePortStart { get; init; } = 49152;
        public ushort GamePortEnd { get; init; } = 65535;

        /// <summary>
        /// The destination addresses that count as Roblox: by default the networks Roblox announces. Packets to
        /// anywhere else never reach the router, whichever process sends them, so nothing else on the machine is
        /// touched or delayed. <see cref="AddressRanges.Any"/> removes the restriction.
        /// </summary>
        public AddressRanges Destinations { get; init; } = AddressRanges.Roblox;

        public ProbeOptions Probe { get; init; } = new ProbeOptions();

        /// <summary>
        /// How long the first packet of a socket may wait for the driver to report who owns that socket. The report
        /// is sent before the packet, so this only matters when the machine is too busy to read it in time.
        /// </summary>
        public TimeSpan OwnerLookupTimeout { get; init; } = TimeSpan.FromMilliseconds(5);

        /// <summary>
        /// While any process has isolation forced: how long packets from a socket nobody has been reported to own are
        /// held back (dropped) before they are let through as somebody else's. Without this, an isolated process's
        /// first packets would leave directly whenever the driver's report about its new socket arrived late.
        /// A client simply resends its connection request. Zero turns the hold off.
        /// </summary>
        public TimeSpan OwnerGracePeriod { get; init; } = TimeSpan.FromMilliseconds(250);

        /// <summary>Packets kept per connection while its route is being decided; more than this are dropped.</summary>
        public int MaxHeldPackets { get; init; } = 32;

        /// <summary>How often an isolated process whose relay is down tries to bring it back.</summary>
        public TimeSpan RelayRetryInterval { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>A routed socket that has sent nothing for this long is forgotten, and its relay closed.</summary>
        public TimeSpan IdleSocketTimeout { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>Learn the owners of sockets that were already open when the router started. Off in tests.</summary>
        public bool SeedExistingSockets { get; init; } = true;

        /// <summary>
        /// The network-layer filter: outbound UDP to the game port range and to Roblox's addresses, and nothing else,
        /// so TCP (asset downloads over 443 included) and other programs' traffic are never touched.
        /// IPv6 is not narrowed by address: it is not relayed, only held back for isolated processes so that their
        /// clients fall back to IPv4, and that has to work for whatever IPv6 address a game server has.
        /// </summary>
        public string NetworkFilter
        {
            get
            {
                string filter = $"outbound and !loopback and udp and udp.DstPort >= {GamePortStart} and udp.DstPort <= {GamePortEnd}";
                string? addresses = Destinations.ToFilter();

                return addresses == null ? filter : $"{filter} and (ipv6 or {addresses})";
            }
        }

        /// <summary>Socket and flow events are only wanted for UDP; which socket matters is decided in code.</summary>
        public string EventFilter => "udp";
    }

    /// <summary>One connection of a routed process, as <see cref="PidRouter.GetConnections"/> reports it.</summary>
    public readonly record struct RouterConnection(uint ProcessId, ushort LocalPort, uint RemoteAddress, ushort RemotePort, FlowRoute Route);

    public enum FlowRoute
    {
        /// <summary>Being decided (probing, or the relay is connecting). Packets are held.</summary>
        Pending = 0,
        Direct = 1,
        Relay = 2,
        /// <summary>An isolated process whose relay is not available: packets are dropped rather than leaked.</summary>
        Blocked = 3,
    }

    /// <summary>Raised when the route of one connection (client socket to game server) has been settled.</summary>
    public sealed class FlowDecision
    {
        public int ProcessId { get; }
        public ushort LocalPort { get; }

        /// <summary>The game server, as "address:port".</summary>
        public string Remote { get; }

        public FlowRoute Route { get; }

        /// <summary>Which backend carries it ("direct" when <see cref="Route"/> is Direct).</summary>
        public string Backend { get; }

        /// <summary>The measurements behind the choice, or null when nothing was probed (isolation, or a cached decision is in <see cref="FromCache"/>).</summary>
        public RouteDecision? Probe { get; }

        public bool FromCache { get; }

        /// <summary>Why the relay was not used although it should have been, or null.</summary>
        public RouterException? Error { get; }

        internal FlowDecision(int processId, ushort localPort, string remote, FlowRoute route, string backend, RouteDecision? probe, bool fromCache, RouterException? error)
        {
            ProcessId = processId;
            LocalPort = localPort;
            Remote = remote;
            Route = route;
            Backend = backend;
            Probe = probe;
            FromCache = fromCache;
            Error = error;
        }

        public override string ToString()
        {
            string text = $"PID {ProcessId} :{LocalPort} -> {Remote}: {Route}";

            if (Route == FlowRoute.Relay) text += $" via {Backend}";
            if (Probe != null) text += $" [{Probe}{(FromCache ? ", cached" : string.Empty)}]";
            if (Error != null) text += $" ({Error.Message})";

            return text;
        }
    }

    public enum RouterLogLevel
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>Counters since the router started. Reading them is safe at any time.</summary>
    public sealed class RouterStatistics
    {
        internal long _captured, _passed, _relayed, _injected, _dropped, _held, _blocked, _ipv6Blocked;
        internal long _unknownOwner, _lateOwner, _awaitingOwner, _sendErrors, _receiveErrors, _truncated;

        /// <summary>Packets the filter diverted to the router.</summary>
        public long Captured => Volatile.Read(ref _captured);
        /// <summary>Handed back to Windows unchanged (other processes, and routed ones on the direct route).</summary>
        public long PassedThrough => Volatile.Read(ref _passed);
        /// <summary>Sent out through a relay.</summary>
        public long Relayed => Volatile.Read(ref _relayed);
        /// <summary>Replies from a relay delivered to a client.</summary>
        public long Injected => Volatile.Read(ref _injected);
        /// <summary>Lost: a relay refused it, a hold queue was full, or a reply had no connection to go to.</summary>
        public long Dropped => Volatile.Read(ref _dropped);
        /// <summary>Kept back while a route was being decided (they are sent afterwards).</summary>
        public long Held => Volatile.Read(ref _held);
        /// <summary>Dropped on purpose because an isolated process's relay was unavailable.</summary>
        public long Blocked => Volatile.Read(ref _blocked);
        /// <summary>IPv6 game packets of isolated processes, dropped so the client falls back to IPv4.</summary>
        public long Ipv6Blocked => Volatile.Read(ref _ipv6Blocked);
        /// <summary>Sockets whose owner the driver did not report in time; their packets pass through.</summary>
        public long UnknownOwner => Volatile.Read(ref _unknownOwner);
        /// <summary>Dropped while waiting to learn whose socket they came from (only while a process is isolated; see <see cref="RouterOptions.OwnerGracePeriod"/>).</summary>
        public long AwaitingOwner => Volatile.Read(ref _awaitingOwner);
        /// <summary>Of those, the ones that turned out to belong to a routed process after all.</summary>
        public long LateOwner => Volatile.Read(ref _lateOwner);
        public long SendErrors => Volatile.Read(ref _sendErrors);
        public long ReceiveErrors => Volatile.Read(ref _receiveErrors);
        public long Truncated => Volatile.Read(ref _truncated);

        public override string ToString() =>
            $"captured {Captured}, passed {PassedThrough}, relayed {Relayed}, injected {Injected}, held {Held}, dropped {Dropped}, blocked {Blocked + Ipv6Blocked}, awaiting owner {AwaitingOwner}, unknown owner {UnknownOwner} (late {LateOwner}), errors {SendErrors + ReceiveErrors}";
    }
}
