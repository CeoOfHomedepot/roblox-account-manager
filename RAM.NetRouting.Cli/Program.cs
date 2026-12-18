using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Backends.Relay;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Backends.WireGuard;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Multipath;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;

namespace RAM.NetRouting.Cli
{
    internal static class Program
    {
        private const string Usage = @"ram-netroute: per-process routing of Roblox game traffic (UDP 49152-65535)

  ram-netroute check
      Says whether this machine can run the router: elevation, driver files, filters, WireGuard support.
      Run it elevated to also load the driver and open the handles for real.

  ram-netroute route (--pid <id> | --process <name>) [relay] [--force]
      Routes the game traffic of one process, or of every process with that name (e.g. RobloxPlayerBeta),
      including ones started later. Needs an elevated console. Ctrl+C stops it and restores normal routing.
        --force   Force IP isolation: always use the relay and block the traffic if the relay is down.
                  Without it both routes are measured for every connection and the faster one is used.
        --for <seconds>      Stop by itself after that long.
        --stop-file <path>   Stop when that file appears: a way to end it from a console that is not elevated.

  ram-netroute probe <address:port> [relay] [--payload-hex <bytes>]
      Measures the ISP route and the relay to a server and says which one the router would pick.
      A game server only answers a real connection request, so without --payload-hex expect no replies.

  ram-netroute paths --relay <file>
      Measures each path of a relay configuration to its relay: round trip, jitter and loss.
      Needs no administrator rights and sends no game traffic. Try this first with new relays.

  relay is one of:
        --relay <file>     Your own relays (ram-relayd, see relay-server/README.md). The file is JSON and
                           holds your token, so keep it in relay-secrets/ (which git ignores):
                             { ""token"": ""..."", ""exit"": 1, ""paths"": [""198.51.100.4:41820"", ""203.0.113.9:41820""] }
                           Or list all your relays and let the best exit and two paths be chosen from
                           continuous measurements, afresh for every new connection:
                             { ""token"": ""..."", ""exits"": [{ ""id"": 1, ""address"": ""203.0.113.9:41820"" }], ""entries"": [""198.51.100.4:41820""] }
                           Every packet is sent on each path (an entry relay, or the exit itself) and the
                           exit drops the duplicates. A path can also say how to reach its relay:
                             { ""relay"": ""203.0.113.9:41820"", ""via"": ""adapter:192.168.43.12"" }
        --socks5 <host:port | socks5://user:password@host:port>     (the proxy must support UDP ASSOCIATE)
        --wireguard <path to a .conf file>
        --multipath <relay host[:port]> (--key-file <file> | --key <key>) --via <route> [--via <route>]
            Sends every packet over each route to a relay of your own (ram-relay), which drops the duplicates.
            A packet is then only lost if it is lost on both routes. A route is one of:
              direct                               the normal connection
              adapter:<IPv4 address>               a second network adapter (Wi-Fi next to Ethernet, a tethered phone)
              socks5://[user:password@]host:port   through a SOCKS5 proxy with UDP support
              wireguard:<path to a .conf file>     through a WireGuard tunnel
      and may be left out for 'route' to only watch what the router would capture.";

        private static async Task<int> Main(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                Console.WriteLine(Usage);

                return args.Length == 0 ? 2 : 0;
            }

            try
            {
                Dictionary<string, string?> options = ParseOptions(args, out List<string> positional);

                switch (args[0].ToLowerInvariant())
                {
                    case "check": return Check();
                    case "probe": return await ProbeAsync(options, positional).ConfigureAwait(false);
                    case "paths": return await PathsAsync(options).ConfigureAwait(false);
                    case "route": return await RouteAsync(options).ConfigureAwait(false);
                    default:
                        Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");

                        return 2;
                }
            }
            catch (RouterException x)
            {
                Console.Error.WriteLine($"error ({x.Error}): {x.Message}");

                return 1;
            }
            catch (FormatException x)
            {
                Console.Error.WriteLine($"error: {x.Message}");

                return 2;
            }
        }

        // ---- check ---------------------------------------------------------------------------------------------

        private static int Check()
        {
            bool elevated = NativeAssets.IsProcessElevated();
            bool ok = true;

            Console.WriteLine($"Elevated:           {(elevated ? "yes" : "no (routing needs an elevated process)")}");

            try
            {
                NativeAssets.EnsureWinDivert();

                Console.WriteLine("WinDivert files:    extracted and verified (2.2.2, official build)");
            }
            catch (RouterException x)
            {
                Console.WriteLine($"WinDivert files:    FAILED: {x.Message}");

                return 1;
            }

            RouterOptions options = new RouterOptions();

            foreach ((string name, string filter, WinDivertLayer layer) in new[]
            {
                ("network", options.NetworkFilter, WinDivertLayer.Network),
                ("socket", options.EventFilter, WinDivertLayer.Socket),
                ("flow", options.EventFilter, WinDivertLayer.Flow),
            })
            {
                string? problem = WinDivertFactory.ValidateFilter(filter, layer);

                Console.WriteLine($"Filter ({name + "):",-9}  {(problem == null ? "valid" : "INVALID: " + problem)}   [{filter}]");

                ok &= problem == null;
            }

            Console.WriteLine($"WireGuard library:  {(NativeAssets.IsWireGuardBuilt ? "included in this build" : "not included (built only when Rust is installed)")}");

            if (!elevated)
            {
                Console.WriteLine("Driver:             not tested. Run this command from an elevated console to load it.");

                return ok ? 0 : 1;
            }

            try
            {
                WinDivertFactory factory = new WinDivertFactory();

                // Sniffing handles only: nothing is diverted, so this cannot disturb any traffic.
                using (factory.OpenSocket(options.EventFilter)) { }
                using (factory.OpenFlow(options.EventFilter)) { }

                Console.WriteLine("Driver:             loaded; socket and flow handles open fine");
            }
            catch (RouterException x)
            {
                Console.WriteLine($"Driver:             FAILED ({x.Error}): {x.Message}");

                ok = false;
            }

            return ok ? 0 : 1;
        }

        // ---- probe ---------------------------------------------------------------------------------------------

        private static async Task<int> ProbeAsync(Dictionary<string, string?> options, List<string> positional)
        {
            if (positional.Count != 1 || !IPEndPoint.TryParse(positional[0], out IPEndPoint? target) || target.Port == 0)
                throw new FormatException("probe needs the server as address:port, e.g. 128.116.1.2:55000.");

            IRouteBackend relay = CreateBackend(options) ?? throw new FormatException("probe needs a relay to compare against: --relay, --socks5, --wireguard or --multipath.");

            byte[] payload = options.TryGetValue("payload-hex", out string? hex) && hex != null
                ? Convert.FromHexString(hex.Replace(" ", string.Empty).Replace("-", string.Empty))
                : new byte[] { 0 };

            await using (relay.ConfigureAwait(false))
            {
                Console.WriteLine($"Probing {target} directly and through {relay.Name} ...");

                RouteDecision decision = await RouteProber.CompareAsync(relay, Ipv4Udp.ToUInt32(target.Address), (ushort)target.Port, payload, new ProbeOptions(), CancellationToken.None).ConfigureAwait(false);

                Console.WriteLine($"  {decision.Direct}");
                Console.WriteLine($"  {decision.Relay}");
                Console.WriteLine($"Decision: {decision.Choice} ({decision.Reason})");

                if (decision.Reason == RouteReason.Inconclusive)
                    Console.WriteLine("Neither route got a reply. That is normal for a made-up payload: the router itself probes with the client's own connection request.");
            }

            return 0;
        }

        // ---- paths ---------------------------------------------------------------------------------------------

        private static async Task<int> PathsAsync(Dictionary<string, string?> options)
        {
            IRouteBackend? backend = CreateBackend(options);

            if (backend is RelayNetworkBackend network) return await NetworkAsync(network).ConfigureAwait(false);

            if (backend is not RelayBackend relay) throw new FormatException("paths needs a relay configuration: --relay <file>.");

            await using (relay.ConfigureAwait(false))
            {
                Console.WriteLine($"Measuring {relay.Name} ...");

                IReadOnlyList<RelayPathMeasurement> measured = await relay.MeasurePathsAsync(10).ConfigureAwait(false);

                foreach (RelayPathMeasurement path in measured) Console.WriteLine($"  {path}");

                if (measured.All(path => path.Received == 0))
                {
                    Console.WriteLine("No relay answered. Check the addresses, that the relays are running and their UDP port is open,");
                    Console.WriteLine("and the token: a relay stays silent to a token it does not know.");

                    return 1;
                }
            }

            return 0;
        }

        /// <summary>A list of relays: what each hop measures, every way to every exit, and what a session would get.</summary>
        private static async Task<int> NetworkAsync(RelayNetworkBackend network)
        {
            await using (network.ConfigureAwait(false))
            {
                Console.WriteLine($"Measuring {network.Name} for five seconds ...");

                await Task.Delay(5000).ConfigureAwait(false);

                Console.WriteLine("Hops:");

                foreach (RelayHopMeasurement hop in network.GetMeasurements()) Console.WriteLine($"  {hop}");

                IReadOnlyList<RelayRoute> routes = network.GetRoutes();

                Console.WriteLine(routes.Count == 0 ? "No way to any exit works." : "Ways to an exit, best first (cost = round trip + 2 x jitter + 10 per percent lost):");

                foreach (RelayRoute route in routes) Console.WriteLine($"  {route}");

                RelaySelection? choice = network.Choose();

                if (choice == null)
                {
                    Console.WriteLine("Check that the relays are running and their UDP port is open, and the token: a relay stays silent to a token it does not know.");

                    return 1;
                }

                Console.WriteLine($"A session started now would use: {choice}");
            }

            return 0;
        }

        // ---- route ---------------------------------------------------------------------------------------------

        private static async Task<int> RouteAsync(Dictionary<string, string?> options)
        {
            bool byPid = options.TryGetValue("pid", out string? pidText);
            bool byName = options.TryGetValue("process", out string? processName);

            if (byPid == byName) throw new FormatException("route needs exactly one of --pid <id> or --process <name>.");

            int pid = 0;

            if (byPid && (!int.TryParse(pidText, out pid) || pid <= 0)) throw new FormatException("--pid needs a process ID.");
            if (byName && string.IsNullOrWhiteSpace(processName)) throw new FormatException("--process needs a process name.");

            IRouteBackend? relay = CreateBackend(options);
            bool force = options.ContainsKey("force");

            if (force && relay == null) throw new FormatException("--force needs a relay to force: --relay, --socks5, --wireguard or --multipath.");

            MultipathBackend? multipath = relay as MultipathBackend;
            RelayBackend? relays = relay as RelayBackend;

            if (multipath != null) multipath.Log += message => Print(ConsoleColor.Gray, message);

            RelayNetworkBackend? relayNetwork = relay as RelayNetworkBackend;

            if (relayNetwork != null) relayNetwork.Log += message => Print(ConsoleColor.Gray, message);

            if (relays != null)
            {
                relays.Log += message => Print(ConsoleColor.Gray, message);

                // Says at once whether the relays can be reached, and lets the first connection start without
                // waiting for them: they have just answered.
                foreach (RelayPathMeasurement path in await relays.MeasurePathsAsync(5).ConfigureAwait(false)) Print(ConsoleColor.Gray, $"path {path}");
            }

            RoutePolicy policy = relay == null ? RoutePolicy.Direct : new RoutePolicy(relay) { ForceIpIsolation = force };

            using CancellationTokenSource stop = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // stop cleanly: the driver handles must be closed

                stop.Cancel();
            };

            if (options.TryGetValue("for", out string? duration))
            {
                if (!int.TryParse(duration, out int seconds) || seconds <= 0) throw new FormatException("--for needs a number of seconds.");

                stop.CancelAfter(TimeSpan.FromSeconds(seconds));
            }

            options.TryGetValue("stop-file", out string? stopFile);

            PidRouter router = new PidRouter();

            router.Log += (level, message) => Print(level == RouterLogLevel.Info ? ConsoleColor.Gray : level == RouterLogLevel.Warning ? ConsoleColor.Yellow : ConsoleColor.Red, message);
            router.FlowDecided += decision => Print(decision.Route == FlowRoute.Blocked ? ConsoleColor.Red : ConsoleColor.Cyan, decision.ToString());
            router.Faulted += _ => stop.Cancel();

            try
            {
                router.Start();

                // By name, the router itself picks each process up when it opens its first socket.
                if (byPid) router.Assign(pid, policy);
                else router.AssignByName(processName!, policy);

                long nextStatistics = Environment.TickCount64 + 10000;

                Console.WriteLine("Routing. Press Ctrl+C to stop.");

                while (!stop.IsCancellationRequested)
                {
                    if (stopFile != null && File.Exists(stopFile))
                    {
                        Console.WriteLine("The stop file appeared.");

                        break;
                    }

                    if (byPid && router.AssignedProcesses.Count == 0)
                    {
                        Console.WriteLine("The process has exited.");

                        break;
                    }

                    if (Environment.TickCount64 >= nextStatistics)
                    {
                        Print(ConsoleColor.DarkGray, router.Statistics.ToString());

                        if (multipath != null) Print(ConsoleColor.DarkGray, multipath.GetStatistics().ToString());
                        if (relays != null) Print(ConsoleColor.DarkGray, relays.GetStatistics().ToString());

                        if (relayNetwork != null)
                        {
                            foreach ((string route, RelayStatistics statistics) in relayNetwork.GetStatistics()) Print(ConsoleColor.DarkGray, $"{route}: {statistics}");

                            if (relayNetwork.Choose() is RelaySelection next) Print(ConsoleColor.DarkGray, $"best now: {next}");
                        }

                        nextStatistics = Environment.TickCount64 + 10000;
                    }

                    try { await Task.Delay(500, stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                // What happened in all, for whoever reads this afterwards.
                Print(ConsoleColor.Gray, "Stopping. " + router.Statistics);

                if (relays != null) Print(ConsoleColor.Gray, relays.GetStatistics().ToString());

                await router.DisposeAsync().ConfigureAwait(false);

                if (relay != null) await relay.DisposeAsync().ConfigureAwait(false);
            }

            return 0;
        }

        // ---- shared --------------------------------------------------------------------------------------------

        private static IRouteBackend? CreateBackend(Dictionary<string, string?> options)
        {
            bool socks = options.TryGetValue("socks5", out string? proxy);
            bool wireGuard = options.TryGetValue("wireguard", out string? configurationPath);

            bool multipath = options.TryGetValue("multipath", out string? multipathRelay);
            bool ownRelays = options.TryGetValue("relay", out string? relayConfiguration);

            if ((socks ? 1 : 0) + (wireGuard ? 1 : 0) + (multipath ? 1 : 0) + (ownRelays ? 1 : 0) > 1) throw new FormatException("Choose one relay: --relay, --socks5, --wireguard or --multipath.");

            if (ownRelays)
            {
                if (string.IsNullOrEmpty(relayConfiguration) || !File.Exists(relayConfiguration)) throw new FormatException($"Relay configuration file not found: {relayConfiguration}");

                // A file with "exits" lists relays to choose from; one with "paths" names the paths to use.
                return RelayNetworkOptions.IsNetwork(File.ReadAllText(relayConfiguration))
                    ? new RelayNetworkBackend(RelayNetworkOptions.Load(relayConfiguration))
                    : new RelayBackend(RelayOptions.Load(relayConfiguration));
            }

            if (multipath) return CreateMultipath(options, multipathRelay);

            if (options.ContainsKey("via") || options.ContainsKey("key") || options.ContainsKey("key-file"))
                throw new FormatException("--via, --key and --key-file belong to --multipath <relay>.");

            if (socks) return new Socks5Backend(Socks5Options.Parse(proxy ?? string.Empty));

            if (wireGuard)
            {
                if (string.IsNullOrEmpty(configurationPath) || !File.Exists(configurationPath)) throw new FormatException($"WireGuard configuration file not found: {configurationPath}");

                return new WireGuardBackend(WireGuardOptions.Parse(File.ReadAllText(configurationPath)));
            }

            return null;
        }

        private static MultipathBackend CreateMultipath(Dictionary<string, string?> options, string? relay)
        {
            if (string.IsNullOrWhiteSpace(relay)) throw new FormatException("--multipath needs the relay's address, e.g. --multipath 203.0.113.9:41820.");

            MultipathKey key;

            if (options.TryGetValue("key-file", out string? keyFile))
            {
                if (string.IsNullOrEmpty(keyFile) || !File.Exists(keyFile)) throw new FormatException($"Key file not found: {keyFile}");

                key = MultipathKey.Parse(File.ReadAllText(keyFile));
            }
            else if (options.TryGetValue("key", out string? keyText) && keyText != null) key = MultipathKey.Parse(keyText);
            else throw new FormatException("--multipath needs the relay's key: --key-file <file> or --key <key> (the one 'ram-relay genkey' made).");

            if (!options.TryGetValue("via", out string? via) || string.IsNullOrWhiteSpace(via))
                throw new FormatException("--multipath needs its routes: --via <route>, twice for two routes (e.g. --via direct --via adapter:192.168.1.20).");

            List<MultipathRoute> routes = via.Split('\n').Select(MultipathRoute.Parse).ToList();

            if (routes.Count == 1)
                Print(ConsoleColor.Yellow, "Only one route was given. Traffic goes through the relay, but a packet lost on that route is lost: add a second --via.");

            return new MultipathBackend(new MultipathOptions(relay, key, routes));
        }

        /// <summary>
        /// "--name value" and "--flag" into a dictionary; everything else after the command is positional.
        /// An option given more than once keeps all its values, one per line.
        /// </summary>
        private static Dictionary<string, string?> ParseOptions(string[] args, out List<string> positional)
        {
            Dictionary<string, string?> options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            positional = new List<string>();

            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    positional.Add(args[i]);

                    continue;
                }

                string name = args[i].Substring(2);
                bool isFlag = name.Equals("force", StringComparison.OrdinalIgnoreCase) || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal);

                string? value = isFlag ? null : args[++i];

                options[name] = value != null && options.TryGetValue(name, out string? earlier) && earlier != null ? earlier + "\n" + value : value;
            }

            return options;
        }

        private static readonly object ConsoleGate = new object();

        private static void Print(ConsoleColor color, string message)
        {
            lock (ConsoleGate)
            {
                Console.ForegroundColor = color;
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {message}");
                Console.ResetColor();
            }
        }
    }
}
