using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Backends.WireGuard;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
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

  ram-netroute probe <address:port> [relay] [--payload-hex <bytes>]
      Measures the ISP route and the relay to a server and says which one the router would pick.
      A game server only answers a real connection request, so without --payload-hex expect no replies.

  relay is one of:
        --socks5 <host:port | socks5://user:password@host:port>     (the proxy must support UDP ASSOCIATE)
        --wireguard <path to a .conf file>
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

            IRouteBackend relay = CreateBackend(options) ?? throw new FormatException("probe needs a relay to compare against: --socks5 or --wireguard.");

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

            if (force && relay == null) throw new FormatException("--force needs a relay to force: --socks5 or --wireguard.");

            RoutePolicy policy = relay == null ? RoutePolicy.Direct : new RoutePolicy(relay) { ForceIpIsolation = force };

            using CancellationTokenSource stop = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // stop cleanly: the driver handles must be closed

                stop.Cancel();
            };

            PidRouter router = new PidRouter();

            router.Log += (level, message) => Print(level == RouterLogLevel.Info ? ConsoleColor.Gray : level == RouterLogLevel.Warning ? ConsoleColor.Yellow : ConsoleColor.Red, message);
            router.FlowDecided += decision => Print(decision.Route == FlowRoute.Blocked ? ConsoleColor.Red : ConsoleColor.Cyan, decision.ToString());
            router.Faulted += _ => stop.Cancel();

            try
            {
                router.Start();

                if (byPid) router.Assign(pid, policy);

                HashSet<int> assigned = new HashSet<int>();
                long nextStatistics = Environment.TickCount64 + 10000;

                Console.WriteLine("Routing. Press Ctrl+C to stop.");

                while (!stop.IsCancellationRequested)
                {
                    if (byName) AssignByName(router, StripExe(processName!), policy, assigned);

                    if (byPid && router.AssignedProcesses.Count == 0)
                    {
                        Console.WriteLine("The process has exited.");

                        break;
                    }

                    if (Environment.TickCount64 >= nextStatistics)
                    {
                        Print(ConsoleColor.DarkGray, router.Statistics.ToString());

                        nextStatistics = Environment.TickCount64 + 10000;
                    }

                    try { await Task.Delay(500, stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                await router.DisposeAsync().ConfigureAwait(false);

                if (relay != null) await relay.DisposeAsync().ConfigureAwait(false);
            }

            return 0;
        }

        private static void AssignByName(PidRouter router, string name, RoutePolicy policy, HashSet<int> assigned)
        {
            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (!assigned.Add(process.Id)) continue;

                    try { router.Assign(process.Id, policy); }
                    catch (RouterException x) when (x.Error == RouterError.ProcessNotFound) { assigned.Remove(process.Id); } // gone again already
                }
            }

            // IDs are reused; forget the ones whose process is gone so a new process with the same ID is picked up.
            assigned.IntersectWith(router.AssignedProcesses);
        }

        private static string StripExe(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;

        // ---- shared --------------------------------------------------------------------------------------------

        private static IRouteBackend? CreateBackend(Dictionary<string, string?> options)
        {
            bool socks = options.TryGetValue("socks5", out string? proxy);
            bool wireGuard = options.TryGetValue("wireguard", out string? configurationPath);

            if (socks && wireGuard) throw new FormatException("Choose one relay: --socks5 or --wireguard.");

            if (socks) return new Socks5Backend(Socks5Options.Parse(proxy ?? string.Empty));

            if (wireGuard)
            {
                if (string.IsNullOrEmpty(configurationPath) || !File.Exists(configurationPath)) throw new FormatException($"WireGuard configuration file not found: {configurationPath}");

                return new WireGuardBackend(WireGuardOptions.Parse(File.ReadAllText(configurationPath)));
            }

            return null;
        }

        /// <summary>"--name value" and "--flag" into a dictionary; everything else after the command is positional.</summary>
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

                options[name] = isFlag ? null : args[++i];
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
