using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Backends.WireGuard;
using RAM.NetRouting.Multipath;

namespace RAM.NetRouting.Backends.Multipath
{
    /// <summary>
    /// One of the ways a multipath backend reaches its relay. Redundancy is only as good as the routes are
    /// different: two that share a cable share its losses.
    /// </summary>
    public sealed class MultipathRoute
    {
        /// <summary>Safe to log: never contains credentials or keys.</summary>
        public string Name { get; }

        internal IDatagramPathProvider Provider { get; }

        /// <summary>The backend carrying the route, if any; it is disposed together with the multipath backend.</summary>
        internal IRouteBackend? Backend { get; }

        private MultipathRoute(string name, IDatagramPathProvider provider, IRouteBackend? backend)
        {
            Name = name;
            Provider = provider;
            Backend = backend;
        }

        /// <summary>Straight to the relay, the way Windows routes it.</summary>
        public static MultipathRoute Direct() => new MultipathRoute("direct", new SocketPathProvider(null), null);

        /// <summary>
        /// Straight to the relay from one particular network adapter, named by its IPv4 address: a second
        /// connection such as Wi-Fi next to Ethernet, or a tethered phone.
        /// </summary>
        public static MultipathRoute Adapter(IPAddress adapterAddress)
        {
            ArgumentNullException.ThrowIfNull(adapterAddress);

            if (adapterAddress.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("An adapter is named by its IPv4 address.", nameof(adapterAddress));

            return new MultipathRoute($"adapter {adapterAddress}", new SocketPathProvider(adapterAddress), null);
        }

        /// <summary>
        /// To the relay through a SOCKS5 proxy or a WireGuard tunnel. The multipath backend takes the backend over
        /// and disposes it; do not also assign it to a process on its own.
        /// </summary>
        public static MultipathRoute Through(IRouteBackend backend)
        {
            ArgumentNullException.ThrowIfNull(backend);

            if (backend is not IDatagramPathProvider provider)
                throw new ArgumentException($"A {backend.Kind} backend cannot carry a multipath route; a SOCKS5 or WireGuard backend can.", nameof(backend));

            return new MultipathRoute(backend.Name, provider, backend);
        }

        /// <summary>For tests: a route with behaviour of its own, such as losing packets.</summary>
        internal static MultipathRoute Custom(string name, IDatagramPathProvider provider) => new MultipathRoute(name, provider, null);

        /// <summary>
        /// Parses a route as the console tool and settings files write it: "direct", "adapter:192.168.1.20",
        /// "socks5://user:password@host:port" (or "socks5:host:port") or "wireguard:path\to\tunnel.conf".
        /// </summary>
        public static MultipathRoute Parse(string text)
        {
            string route = (text ?? string.Empty).Trim();

            if (route.Equals("direct", StringComparison.OrdinalIgnoreCase)) return Direct();

            int colon = route.IndexOf(':');
            string kind = colon < 0 ? route : route.Substring(0, colon);
            string rest = colon < 0 ? string.Empty : route.Substring(colon + 1);

            switch (kind.ToLowerInvariant())
            {
                case "adapter":
                    if (!IPAddress.TryParse(rest, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
                        throw new FormatException($"'{route}': an adapter route is written adapter:<the adapter's IPv4 address>, e.g. adapter:192.168.1.20.");

                    return Adapter(address);

                case "socks5":
                case "socks5h":
                    return Through(new Socks5Backend(Socks5Options.Parse(rest.StartsWith("//", StringComparison.Ordinal) ? route : rest)));

                case "wireguard":
                    if (rest.Length == 0 || !File.Exists(rest)) throw new FormatException($"WireGuard configuration file not found: {rest}");

                    return Through(new WireGuardBackend(WireGuardOptions.Parse(File.ReadAllText(rest))));

                default:
                    throw new FormatException($"'{route}' is not a route. A route is one of: direct, adapter:<IPv4 address>, socks5://[user:password@]host:port, wireguard:<path to a .conf file>.");
            }
        }

        public override string ToString() => Name;
    }

    public sealed class MultipathOptions
    {
        public string RelayHost { get; }

        public int RelayPort { get; }

        public MultipathKey Key { get; }

        /// <summary>One to four routes. One works, as a plain relay, but protects against nothing.</summary>
        public IReadOnlyList<MultipathRoute> Routes { get; }

        /// <summary>
        /// How long the relay has to answer on at least one route when a client socket is first routed. Kept under the
        /// prober's own limit for setting a relay up (3 seconds), so that this backend's explanation is the one reported.
        /// </summary>
        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2.5);

        /// <summary>How often each route is pinged. This keeps the route known to the relay and measures it.</summary>
        public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>A route silent this long is reported as down. Packets are still sent on it, so it is back the moment it works.</summary>
        public TimeSpan RouteTimeout { get; init; } = TimeSpan.FromSeconds(4);

        /// <summary>When every route has been silent this long the relay counts as lost and the router is told.</summary>
        public TimeSpan RelayTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>How often a route that failed outright (a proxy that hung up, an adapter that went away) is tried again.</summary>
        public TimeSpan ReopenInterval { get; init; } = TimeSpan.FromSeconds(5);

        /// <param name="relay">The relay as host:port; the port may be left out for the default (41820).</param>
        public MultipathOptions(string relay, MultipathKey key, IEnumerable<MultipathRoute> routes)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            Routes = (routes ?? throw new ArgumentNullException(nameof(routes))).ToArray();

            if (Routes.Count < 1 || Routes.Count > MultipathFrame.MaxPaths)
                throw new ArgumentException($"Multipath takes 1 to {MultipathFrame.MaxPaths} routes; {Routes.Count} were given.", nameof(routes));

            if (Routes.Any(route => route == null)) throw new ArgumentException("A route is missing.", nameof(routes));

            string text = (relay ?? string.Empty).Trim();
            int colon = text.LastIndexOf(':');
            int port = MultipathRelayServer.DefaultPort;

            if (colon >= 0 && (!int.TryParse(text.AsSpan(colon + 1), out port) || port <= 0 || port > 65535))
                throw new FormatException($"'{relay}': the multipath relay is written host:port.");

            RelayHost = colon >= 0 ? text.Substring(0, colon) : text;
            RelayPort = port;

            if (RelayHost.Length == 0 || RelayHost.Contains(':')) throw new FormatException($"'{relay}': the multipath relay is written host:port, with an IPv4 address or a name.");
        }
    }

    public sealed class MultipathRouteStatistics
    {
        public string Name { get; init; } = string.Empty;

        /// <summary>The relay has answered on this route recently, in at least one session.</summary>
        public bool Up { get; init; }

        /// <summary>Copies sent on this route.</summary>
        public long Sent { get; init; }

        /// <summary>Copies of the relay's packets that arrived on this route, first or not.</summary>
        public long Received { get; init; }

        /// <summary>How many of the relay's packets this route delivered before any other.</summary>
        public long First { get; init; }

        /// <summary>The last measured round trip to the relay on this route, or -1.</summary>
        public int RoundTripMs { get; init; }

        /// <summary>The share of the relay's packets that never arrived on this route, i.e. that the other routes saved.</summary>
        public double LossPercent { get; init; }
    }

    public sealed class MultipathStatistics
    {
        public IReadOnlyList<MultipathRouteStatistics> Routes { get; init; } = Array.Empty<MultipathRouteStatistics>();

        /// <summary>Game packets sent to the relay (each counted once).</summary>
        public long Sent { get; init; }

        /// <summary>Game packets received from the relay and handed to the client (each once).</summary>
        public long Received { get; init; }

        /// <summary>Later copies dropped.</summary>
        public long Duplicates { get; init; }

        public int Sessions { get; init; }

        public override string ToString()
        {
            StringBuilder text = new StringBuilder($"multipath: sent {Sent}, received {Received}, duplicates dropped {Duplicates}");

            foreach (MultipathRouteStatistics route in Routes)
            {
                text.Append($" | {route.Name}: {(route.Up ? "up" : "down")}");

                if (route.RoundTripMs >= 0) text.Append($", {route.RoundTripMs} ms");
                if (Received > 0) text.Append($", first on {route.First}, lost {route.LossPercent:0.#}%");
            }

            return text.ToString();
        }
    }
}
