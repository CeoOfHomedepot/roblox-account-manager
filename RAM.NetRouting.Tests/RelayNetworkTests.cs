using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Relay;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>
    /// Choosing among relays: two exits and two entries (real relay programs), with the roads to them made longer,
    /// lossy or dead from the client's side.
    /// </summary>
    public class RelayNetworkTests
    {
        /// <summary>A small fleet and a client whose road to each relay can be changed while it runs.</summary>
        private sealed class Network : IAsyncDisposable
        {
            private readonly ConcurrentDictionary<string, LossyPath> _roads = new ConcurrentDictionary<string, LossyPath>();

            public RelayFleet Fleet { get; } = new RelayFleet();
            public RustRelay Exit1 { get; }
            public RustRelay Exit2 { get; }
            public RustRelay EntryA { get; }
            public RustRelay EntryB { get; }
            public RelayNetworkBackend Backend { get; }
            public List<string> Log { get; } = new List<string>();

            public Network(RelayToken? token = null, ushort pinned = 0, int paths = 2)
            {
                Exit1 = Fleet.StartExit(1);
                Exit2 = Fleet.StartExit(2);
                EntryA = Fleet.StartEntry(10, Exit1, Exit2);
                EntryB = Fleet.StartEntry(11, Exit1, Exit2);

                Backend = new RelayNetworkBackend(new RelayNetworkOptions(token ?? Fleet.Token(7), new[] { ((ushort)1, Exit1.Address), ((ushort)2, Exit2.Address) }, new[] { EntryA.Address, EntryB.Address })
                {
                    PinnedExit = pinned,
                    PathsPerSession = paths,
                    ProbeInterval = TimeSpan.FromMilliseconds(40),
                    ProbeTimeout = TimeSpan.FromMilliseconds(300),
                    FirstMeasurementTimeout = TimeSpan.FromSeconds(2),
                    Carrier = address => Road(address),
                    Configure = options => new RelayOptions(options.Token, options.Exit, options.Paths)
                    {
                        ConnectTimeout = TimeSpan.FromSeconds(2),
                        PingInterval = TimeSpan.FromMilliseconds(100),
                        PathTimeout = TimeSpan.FromMilliseconds(400),
                        RelayTimeout = TimeSpan.FromSeconds(3),
                    },
                });

                Backend.Log += message => { lock (Log) Log.Add(message); };
            }

            /// <summary>The road from the client to one relay.</summary>
            public LossyPath Road(string address) => _roads.GetOrAdd(address, _ => new LossyPath());

            public LossyPath Road(RustRelay relay) => Road(relay.Address);

            public bool Logged(string fragment)
            {
                lock (Log) return Log.Any(line => line.Contains(fragment));
            }

            public async ValueTask DisposeAsync()
            {
                await Backend.DisposeAsync();

                Fleet.Dispose();
            }
        }

        private static async Task<RelaySelection> ChoiceAsync(Network network, Func<RelaySelection, bool> wanted, string what)
        {
            RelaySelection? selection = null;

            await Wire.UntilAsync(() => (selection = network.Backend.Choose()) != null && wanted(selection), what, 10000);

            return selection!;
        }

        [RelayFact]
        public async Task The_shortest_roads_are_chosen_and_traffic_goes_over_them()
        {
            using UdpEchoServer server = new UdpEchoServer();
            await using Network network = new Network();

            // Straight to either exit is a long road; entry A is near, entry B a little further.
            network.Road(network.Exit1).DelayMs = 60;
            network.Road(network.Exit2).DelayMs = 60;
            network.Road(network.EntryA).DelayMs = 5;
            network.Road(network.EntryB).DelayMs = 25;

            RelaySelection selection = await ChoiceAsync(network, s => s.Paths.Count == 2 && s.Paths[0].FirstHop == network.EntryA.Address && s.Paths[1].FirstHop == network.EntryB.Address, "the two entries to be chosen, nearest first");

            Assert.Contains("through entry " + network.EntryA.Address, selection.Paths[0].Description);
            Assert.True(selection.Paths[0].Cost < selection.Paths[1].Cost);

            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(network.Backend) { ForceIpIsolation = true });

            for (int i = 1; i <= 5; i++) h.Send(server.Port, $"packet {i}");

            for (int i = 1; i <= 5; i++)
            {
                SentPacket reply = await h.Divert.Network.NextSentAsync();

                Assert.False(reply.Address.Outbound);
            }

            await Wire.UntilAsync(() => network.EntryA.Stat("relayed_up") >= 5 && network.EntryB.Stat("relayed_up") >= 5, "both chosen entries to carry the packets");

            Assert.Equal(5, server.Received);
            Assert.Single(server.Senders.Distinct());
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.True(network.Logged("new sessions use exit"));

            // The exit not chosen saw no session at all.
            RustRelay unused = selection.Exit == 1 ? network.Exit2 : network.Exit1;

            Assert.Equal(0, unused.Stat("exit_sessions_opened"));
        }

        [RelayFact]
        public async Task A_relay_that_does_not_answer_is_not_chosen()
        {
            await using Network network = new Network();

            // Entry A is unreachable from here, and exit 2 has stopped altogether.
            network.Road(network.EntryA).Dead = true;
            network.Exit2.Dispose();

            // The entries notice a dead exit after two seconds of unanswered probes.
            RelaySelection selection = await ChoiceAsync(network, s => s.Paths.Count == 2 && network.Backend.GetRoutes().All(route => route.Exit == 1 && route.FirstHop != network.EntryA.Address), "only roads that work to be left");

            Assert.Equal(1, selection.Exit);
            Assert.Equal(new[] { network.EntryB.Address, network.Exit1.Address }.OrderBy(a => a), selection.Paths.Select(path => path.FirstHop).OrderBy(a => a));

            IReadOnlyList<RelayHopMeasurement> measured = network.Backend.GetMeasurements();

            Assert.False(measured.Single(hop => hop.Hop == $"this PC to entry {network.EntryA.Address}").Usable);
            Assert.False(measured.Single(hop => hop.Hop == $"entry {network.EntryB.Address} to exit 2").Usable);
            Assert.True(measured.Single(hop => hop.Hop == $"entry {network.EntryB.Address} to exit 1").Usable);
        }

        [RelayFact]
        public async Task A_road_that_loses_packets_costs_more_than_a_longer_one_that_does_not()
        {
            await using Network network = new Network(paths: 1);

            // Entry A is nearest but drops every third answer; entry B is 20 ms further and clean.
            network.Road(network.Exit1).Dead = true;
            network.Road(network.Exit2).Dead = true;
            network.Road(network.EntryA).LoseInbound = (type, sequence) => type == RelayFrameType.ProbeReply && sequence % 3 == 0;
            network.Road(network.EntryB).DelayMs = 20;

            RelaySelection selection = await ChoiceAsync(network, s => s.Paths[0].FirstHop == network.EntryB.Address, "the clean road to win");

            RelayHopMeasurement lossy = network.Backend.GetMeasurements().Single(hop => hop.Hop == $"this PC to entry {network.EntryA.Address}");

            Assert.InRange(lossy.LossPercent, 10, 50);
            Assert.True(lossy.Usable);          // usable, just dearer
            Assert.Single(selection.Paths);
        }

        [RelayFact]
        public async Task A_session_keeps_its_exit_and_paths_while_the_next_one_gets_the_new_best()
        {
            using UdpEchoServer server = new UdpEchoServer();
            await using Network network = new Network(pinned: 1, paths: 1);

            network.Road(network.Exit1).DelayMs = 80;
            network.Road(network.EntryA).DelayMs = 5;
            network.Road(network.EntryB).DelayMs = 30;

            await ChoiceAsync(network, s => s.Paths[0].FirstHop == network.EntryA.Address, "entry A to be the best road");

            await using RouterHarness h = new RouterHarness();

            ushort second = (ushort)(h.ClientPort + 1);

            h.Bind();
            h.Bind(port: second, endpointId: 2);
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(network.Backend) { ForceIpIsolation = true });

            h.Send(server.Port, "first game");

            Assert.Equal("first game", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));

            // The roads change: entry A is now the long way round.
            network.Road(network.EntryA).DelayMs = 120;

            await ChoiceAsync(network, s => s.Paths[0].FirstHop == network.EntryB.Address, "entry B to become the best road");

            long viaA = network.EntryA.Stat("relayed_up"), viaB = network.EntryB.Stat("relayed_up");

            // The game that is running stays where it is: moving it would change nothing for the better and could
            // only break it. A game started now takes the new best road.
            h.Send(server.Port, "first game, later");
            h.Send(server.Port, "second game", fromPort: second);

            List<string> replies = new List<string> { RouterHarness.Text(await h.Divert.Network.NextSentAsync()), RouterHarness.Text(await h.Divert.Network.NextSentAsync()) };

            Assert.Equal(new[] { "first game, later", "second game" }, replies.OrderBy(text => text));

            await Wire.UntilAsync(() => network.EntryA.Stat("relayed_up") > viaA && network.EntryB.Stat("relayed_up") > viaB, "each game to have used its own road");

            // Both through the same exit, as two sessions.
            Assert.Equal(2, server.Senders.Distinct().Count());
            Assert.Equal(0, network.Exit2.Stat("exit_sessions_opened"));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task A_pinned_exit_is_used_even_when_another_is_nearer()
        {
            await using Network network = new Network(pinned: 2);

            network.Road(network.Exit2).DelayMs = 50;

            RelaySelection selection = await ChoiceAsync(network, s => s.Paths.Count == 2, "two roads to the pinned exit");

            Assert.Equal(2, selection.Exit);
            Assert.All(selection.Paths, path => Assert.Equal(2, path.Exit));
            Assert.Contains(network.Backend.GetRoutes(), route => route.Exit == 1); // exit 1 works; it was not asked for
        }

        [RelayFact]
        public async Task When_no_relay_answers_the_reason_is_given_hop_by_hop()
        {
            using RelayFleet someoneElses = new RelayFleet();
            await using Network network = new Network(token: someoneElses.Token(7));

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await network.Backend.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.RelayUnreachable, error.Error);
            Assert.Contains("None of the relays can be used right now", error.Message);
            Assert.Contains($"this PC to exit 1 ({network.Exit1.Address})", error.Message);
            Assert.Contains("a relay stays silent to a token it does not know", error.Message);
            Assert.Null(network.Backend.Choose());
        }

        [RelayFact]
        public async Task The_exits_are_asked_how_far_a_game_server_is_once_someone_wants_to_know()
        {
            await using Network network = new Network(pinned: 1);

            await ChoiceAsync(network, s => s.Paths.Count >= 1, "a way to the exit");

            long before = network.Exit1.Stat("received");

            // Asking is what starts it. The answer is null until an exit has pinged the server a few times; an exit
            // that cannot ping (this one, on Windows) says it knows nothing, and null is what the caller keeps getting.
            Assert.Null(network.Backend.GetServerLeg(Wire.Loopback));

            await Wire.UntilAsync(() => network.Exit1.Stat("received") > before + 10, "the exit to be asked");
            await Task.Delay(100);

            Assert.Equal(0, network.Exit1.Stat("refused"));
            Assert.Equal(0, network.Exit1.Stat("exit_sessions_opened"));
            Assert.Null(network.Backend.GetServerLeg(Wire.Loopback));
        }

        [Fact]
        public void A_list_of_relays_is_read_from_a_configuration_file()
        {
            string token = RelayFleet.MintToken(new byte[32], 42);

            string json = $$"""
                {
                  "token": "{{token}}",
                  "exits":   [ { "id": 1, "address": "203.0.113.9:41820" }, { "id": 2, "address": "198.51.100.7" } ],
                  "entries": [ "198.51.100.4:41820", "192.0.2.33:7000" ],
                  "paths": 3,
                  "exit": 2
                }
                """;

            Assert.True(RelayNetworkOptions.IsNetwork(json));
            Assert.False(RelayNetworkOptions.IsNetwork("{ \"token\": \"x\", \"exit\": 1, \"paths\": [\"203.0.113.9\"] }"));

            RelayNetworkOptions options = RelayNetworkOptions.Parse(json);

            Assert.Equal(42u, options.Token.User);
            Assert.Equal(new[] { ((ushort)1, "203.0.113.9:41820"), ((ushort)2, "198.51.100.7") }, options.Exits);
            Assert.Equal(new[] { "198.51.100.4:41820", "192.0.2.33:7000" }, options.Entries);
            Assert.Equal((3, (ushort)2), (options.PathsPerSession, options.PinnedExit));
        }

        [Theory]
        [InlineData("{ \"token\": \"TOKEN\" }", "needs \"exits\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exits\": [ { \"id\": 0, \"address\": \"203.0.113.9\" } ] }", "Each exit is written")]
        [InlineData("{ \"token\": \"TOKEN\", \"exits\": [ { \"id\": 1, \"address\": \"203.0.113.9\" }, { \"id\": 1, \"address\": \"203.0.113.10\" } ] }", "same number")]
        [InlineData("{ \"token\": \"TOKEN\", \"exits\": [ { \"id\": 1, \"address\": \"203.0.113.9\" } ], \"exit\": 5 }", "must be one of \"exits\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exits\": [ { \"id\": 1, \"address\": \"203.0.113.9\" } ], \"paths\": 9 }", "1 to 4")]
        [InlineData("{ \"token\": \"TOKEN\", \"exits\": [ { \"id\": 1, \"address\": \"203.0.113.9\" } ], \"entries\": [ 7 ] }", "Each entry is a relay address")]
        [InlineData("{ \"exits\": [ { \"id\": 1, \"address\": \"203.0.113.9\" } ] }", "no \"token\"")]
        public void Mistakes_in_a_list_of_relays_are_named(string json, string expected)
        {
            string token = RelayFleet.MintToken(new byte[32], 42);
            FormatException error = Assert.Throws<FormatException>(() => RelayNetworkOptions.Parse(json.Replace("TOKEN", token)));

            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain(token, error.Message);
        }

        [Fact]
        public void A_hops_cost_counts_jitter_and_loss_as_well_as_distance()
        {
            RelayHopMeasurement steady = new RelayHopMeasurement { Samples = 30, RoundTripMs = 40, JitterMs = 1 };
            RelayHopMeasurement wobbly = new RelayHopMeasurement { Samples = 30, RoundTripMs = 30, JitterMs = 10 };
            RelayHopMeasurement lossy = new RelayHopMeasurement { Samples = 30, RoundTripMs = 30, JitterMs = 1, LossPercent = 2 };

            Assert.True(steady.Cost < wobbly.Cost);
            Assert.True(steady.Cost < lossy.Cost);
            Assert.False(new RelayHopMeasurement { Samples = 0 }.Usable);
            Assert.False(new RelayHopMeasurement { Samples = 30, LossPercent = 60 }.Usable);
        }
    }
}
