using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RAM.NetRouting.Service;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>The helper process's work and the manager's view of it, over a real pipe, with a real relay.</summary>
    public class RoutingServiceTests
    {
        private static string NewPipe() => "ram-netrouting-test-" + Guid.NewGuid().ToString("N");

        [Fact]
        public async Task Only_the_manager_that_started_the_helper_may_use_its_pipe()
        {
            // A configuration that cannot be read: the helper then stays only to report why, which is all this needs.
            string missing = Path.Combine(Path.GetTempPath(), "ram-netrouting-missing-" + Guid.NewGuid().ToString("N") + ".json");

            async Task<(List<RoutingStatus> Seen, string? Gone)> ConnectAsync(int manager)
            {
                string pipe = NewPipe();

                RoutingHost host = new RoutingHost(new RoutingHostOptions { PipeName = pipe, RelayConfiguration = missing, ParentProcessId = manager });

                Task<int> running = host.RunAsync();

                List<RoutingStatus> seen = new List<RoutingStatus>();
                string? gone = null;

                using (RoutingClient client = new RoutingClient(pipe))
                {
                    client.StatusReceived += status => { lock (seen) seen.Add(status); };
                    client.Disconnected += reason => gone = reason;

                    await client.RunAsync(TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
                }

                host.Stop();
                await running;

                return (seen, gone);
            }

            // Another program of the same user: the helper hangs up without a word.
            using Process other = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

            try
            {
                (List<RoutingStatus> refused, string? gone) = await ConnectAsync(other.Id);

                Assert.Empty(refused);
                Assert.NotNull(gone);
            }
            finally { try { other.Kill(); } catch (InvalidOperationException) { } }

            // The manager itself (here: this test) is told what is going on.
            using Process self = Process.GetCurrentProcess();

            (List<RoutingStatus> told, _) = await ConnectAsync(self.Id);

            Assert.Contains(told, status => status.State == "failed");
        }

        [RelayFact]
        public async Task The_manager_sees_each_routed_instance_its_server_and_the_paths_in_use_and_can_stop_it()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay entry = fleet.StartEntry(10, exit);

            File.WriteAllText(Path.Combine(fleet.Directory, "user.token"), RelayFleet.MintToken(fleet.MasterKey, 7));
            File.WriteAllText(Path.Combine(fleet.Directory, "client.json"),
                $"{{ \"token_file\": \"user.token\", \"exits\": [ {{ \"id\": 1, \"address\": \"{exit.Address}\" }} ], \"entries\": [ \"{entry.Address}\" ] }}");

            await using RouterHarness h = new RouterHarness();

            using Process self = Process.GetCurrentProcess();

            string pipe = NewPipe();

            RoutingHost host = new RoutingHost(new RoutingHostOptions
            {
                PipeName = pipe,
                RelayConfiguration = Path.Combine(fleet.Directory, "client.json"),
                ProcessName = self.ProcessName,   // the "Roblox" of this test is the test itself
                Force = true,
                RouterFactory = () => h.Router,
            });

            Task<int> running = host.RunAsync();

            List<RoutingStatus> seen = new List<RoutingStatus>();
            string? gone = null;

            using RoutingClient client = new RoutingClient(pipe);

            client.StatusReceived += status => { lock (seen) seen.Add(status); };
            client.Disconnected += reason => gone = reason;

            Task listening = client.RunAsync(TimeSpan.FromSeconds(10));

            RoutingStatus? Latest() { lock (seen) return seen.LastOrDefault(); }

            await Wire.UntilAsync(() => Latest()?.State == "running", "the helper to report that it is running", 10000);

            // The entry was started a moment ago and has to have measured its exit before a way through it counts.
            await Wire.UntilAsync(() => Latest()?.BestNow?.Contains(" + ") == true, "both ways to the exit to be measured", 10000);

            // The client's game traffic, as the driver would hand it over.
            h.Bind();

            for (int i = 0; i < 5; i++) h.Send(server.Port, $"packet {i}");

            for (int i = 0; i < 5; i++) Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);

            await Wire.UntilAsync(() => Latest() is RoutingStatus status && status.Relayed >= 5 && status.Instances.Any(instance => instance.Connections.Any(connection => connection.Route == "Relay" && connection.RelayPingMs != null)), "the connection to show up with its figures", 10000);

            RoutingStatus now = Latest()!;
            InstanceStatus mine = now.Instances.Single(instance => instance.Pid == (int)h.ProcessId);
            ConnectionStatus connection = mine.Connections.Single();

            Assert.Equal($"127.0.0.1:{server.Port}", connection.Server);
            Assert.Equal(h.ClientPort, connection.LocalPort);
            Assert.StartsWith("relay network (1 exit, 1 entry)", now.Backend);
            Assert.Equal(2, now.Paths.Count);                      // straight to the exit, and through the entry
            Assert.All(now.Paths, path => Assert.True(path.Sent >= 5));
            Assert.Contains(now.Hops, hop => hop.StartsWith($"entry {entry.Address} to exit 1"));
            Assert.NotNull(now.BestNow);

            lock (seen)
            {
                string everything = string.Join("\n", seen.Select(status => status.ToJson()));

                // What crosses the pipe says nothing that identifies the user or would let someone use the relays.
                Assert.DoesNotContain(RelayFleet.MintToken(fleet.MasterKey, 7), everything);
                Assert.Contains("new sessions use exit 1", everything);
            }

            // "Stop" from the manager ends the helper, and the manager is told that it stopped.
            client.RequestStop();

            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));

            await listening.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(gone);

            lock (seen) Assert.Equal("stopped", seen.Last().State);
        }

        [Fact]
        public async Task A_helper_that_cannot_start_routing_says_why_instead_of_vanishing()
        {
            string directory = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "host-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            Directory.CreateDirectory(directory);

            try
            {
                File.WriteAllText(Path.Combine(directory, "broken.json"), "{ \"exits\": [] }");

                string pipe = NewPipe();
                RoutingHost host = new RoutingHost(new RoutingHostOptions { PipeName = pipe, RelayConfiguration = Path.Combine(directory, "broken.json") });
                Task<int> running = host.RunAsync();

                RoutingStatus? first = null;

                using RoutingClient client = new RoutingClient(pipe);

                client.StatusReceived += status => first ??= status;

                _ = client.RunAsync(TimeSpan.FromSeconds(10));

                await Wire.UntilAsync(() => first != null, "the helper's explanation", 10000);

                Assert.Equal("failed", first!.State);
                Assert.Contains("no \"token\"", first.Error);

                host.Stop();

                Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task A_manager_that_finds_no_helper_is_told_that_it_did_not_start()
        {
            string? gone = null;

            using RoutingClient client = new RoutingClient(NewPipe());

            client.Disconnected += reason => gone = reason;

            await client.RunAsync(TimeSpan.FromMilliseconds(300));

            Assert.Contains("did not start", gone);
        }

        [Fact]
        public void Finished_games_are_logged_without_anything_that_identifies_the_player()
        {
            string path = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "sessions-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".jsonl");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            try
            {
                RoutingSessionLog log = new RoutingSessionLog(path) { Shortest = TimeSpan.Zero };

                RoutingStatus During(double direct, double relay) => new RoutingStatus
                {
                    State = "running",
                    Instances =
                    {
                        new InstanceStatus
                        {
                            Pid = 56060,
                            Connections =
                            {
                                new ConnectionStatus { LocalPort = 54105, Server = "128.116.48.33:52236", Route = "Relay", DirectPingMs = direct, DirectJitterMs = 2, DirectLossPercent = 0, RelayPingMs = relay, RelayLossPercent = 0, ExitToServerMs = 4, RelayedPingMs = relay + 4 },
                                new ConnectionStatus { LocalPort = 54106, Server = "128.116.30.33:63625", Route = "Pending" },
                            },
                        },
                    },
                };

                log.Observe(During(40, 30));
                log.Observe(During(44, 34));

                Assert.False(File.Exists(path)); // nothing is written while the game is running

                log.Observe(new RoutingStatus { State = "running" }); // the connection is gone

                string line = Assert.Single(File.ReadAllLines(path));

                Assert.Contains("\"route\":\"Relay\"", line);
                Assert.Contains("\"server\":\"128.116.48.33:52236\"", line);
                Assert.Contains("\"direct_ping_ms\":42", line);
                Assert.Contains("\"relay_ping_to_exit_ms\":32", line);

                // The whole relayed path was 36 ms against 42 direct: the relays saved 6.
                Assert.Contains("\"relayed_ping_ms\":36", line);
                Assert.Contains("\"saved_ms\":6", line);

                // No process ID, no local port, nothing about the account.
                Assert.DoesNotContain("56060", line);
                Assert.DoesNotContain("54105", line);

                // A connection that only ever waited for a route is not a game.
                Assert.DoesNotContain("63625", line);

                // Routing stopped with a game still open: it is written then.
                log.Observe(During(40, 30));
                log.Flush();

                Assert.Equal(2, File.ReadAllLines(path).Length);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void A_connection_too_short_to_be_a_game_is_not_logged()
        {
            string path = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "sessions-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".jsonl");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            RoutingSessionLog log = new RoutingSessionLog(path);

            log.Observe(new RoutingStatus { Instances = { new InstanceStatus { Pid = 1, Connections = { new ConnectionStatus { LocalPort = 1, Server = "128.116.1.2:55000", Route = "Direct" } } } } });
            log.Flush();

            Assert.False(File.Exists(path));
        }
    }
}
