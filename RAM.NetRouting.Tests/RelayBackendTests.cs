using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Backends.Relay;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>The client's side of the wire format, against bytes computed by a separate program (relay-server/tools/make-vectors.py).</summary>
    public class RelayProtocolTests
    {
        private static readonly Dictionary<string, string> Vectors = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "protocol-vectors.txt"))
            .Where(line => !line.StartsWith('#') && line.Contains(" = "))
            .ToDictionary(line => line.Substring(0, line.IndexOf(" = ", StringComparison.Ordinal)), line => line.Substring(line.IndexOf(" = ", StringComparison.Ordinal) + 3));

        private static string Build(RelayToken token, RelayFrameType type, byte path, uint sequence, uint time, uint address, ushort port, byte[] payload)
        {
            byte[] frame = new byte[RelayFrame.Overhead + payload.Length];

            payload.CopyTo(frame, RelayFrame.HeaderLength);

            RelayHeader header = new RelayHeader { Type = type, Path = path, User = token.User, Session = 0x0123456789ABCDEF, Sequence = sequence, Time = time, Address = address, Port = port, Exit = 3, PayloadLength = payload.Length };

            Assert.Equal(frame.Length, RelayFrame.Write(frame, in header, token));

            return Convert.ToHexString(frame).ToLowerInvariant();
        }

        [Fact]
        public void Frames_are_byte_for_byte_what_the_format_says()
        {
            RelayToken token = RelayToken.Parse(Vectors["token"]);

            Assert.Equal(42u, token.User);

            const uint server = 0x80740102; // 128.116.1.2

            Assert.Equal(Vectors["client_data"], Build(token, RelayFrameType.ClientData, 1, 7, 1_800_000_000, server, 55000, Encoding.ASCII.GetBytes("hello")));
            Assert.Equal(Vectors["relay_data"], Build(token, RelayFrameType.RelayData, 0, 9, 1_800_000_123, server, 55000, Enumerable.Range(0, 40).Select(i => (byte)i).ToArray()));
            Assert.Equal(Vectors["ping"], Build(token, RelayFrameType.Ping, 2, 1, 1_800_000_000, 0, 0, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }));
            Assert.Equal(Vectors["close"], Build(token, RelayFrameType.Close, 0, 0, 1_800_000_000, 0, 0, Array.Empty<byte>()));
        }

        [Fact]
        public void A_token_is_the_users_number_and_a_key_derived_from_the_master_key()
        {
            // The same derivation the tests' own relays are given tokens by; here it is checked against the vectors.
            Assert.Equal(Vectors["token"], RelayFleet.MintToken(Convert.FromBase64String(Vectors["master_key"]), 42));
        }

        [Fact]
        public void A_frame_from_the_relay_reads_back_and_one_changed_anywhere_does_not()
        {
            RelayToken token = RelayToken.Parse(Vectors["token"]);
            byte[] frame = Convert.FromHexString(Vectors["relay_data"]);

            Assert.True(RelayFrame.TryRead(frame, token, out RelayHeader header));
            Assert.Equal(RelayFrameType.RelayData, header.Type);
            Assert.Equal((42u, 0x0123456789ABCDEFul, 9u, 1_800_000_123u), (header.User, header.Session, header.Sequence, header.Time));
            Assert.Equal((0x80740102u, (ushort)55000, (ushort)3, 40), (header.Address, header.Port, header.Exit, header.PayloadLength));

            for (int i = 0; i < frame.Length; i++)
            {
                byte[] altered = (byte[])frame.Clone();

                altered[i] ^= 1;

                Assert.False(RelayFrame.TryRead(altered, token, out _), $"a change in byte {i} went unnoticed");
            }

            Assert.False(RelayFrame.TryRead(frame.AsSpan(0, frame.Length - 1), token, out _));
            Assert.False(RelayFrame.TryRead(frame, RelayToken.Parse(RelayFleet.MintToken(new byte[32], 42)), out _));
        }

        [Fact]
        public void The_header_leaves_room_for_the_packet_headers_written_back_over_it()
        {
            Assert.True(RelayFrame.HeaderLength >= Ipv4Udp.Headroom);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not base64 !!")]
        [InlineData("c2hvcnQ=")]
        public void A_malformed_token_is_refused_with_an_explanation(string text)
        {
            Assert.Contains("ram-relayd token", Assert.Throws<FormatException>(() => RelayToken.Parse(text)).Message);
        }

        [Fact]
        public void A_token_never_shows_its_key_and_the_relays_own_identity_is_not_a_token()
        {
            string text = Vectors["token"];

            Assert.Equal("user 42", RelayToken.Parse(text).ToString());
            Assert.Contains("user 0", Assert.Throws<FormatException>(() => RelayToken.Parse(RelayFleet.MintToken(new byte[32], 0))).Message);
        }

        [Fact]
        public void The_duplicate_filter_accepts_each_number_once_within_its_window()
        {
            DuplicateFilter filter = new DuplicateFilter();

            foreach (uint sequence in new uint[] { 5, 3, 9, 4, 8, 6, 7 }) Assert.True(filter.Accept(sequence));
            foreach (uint sequence in new uint[] { 3, 4, 5, 6, 7, 8, 9 }) Assert.False(filter.Accept(sequence));

            Assert.True(filter.Accept(9 + DuplicateFilter.Size));
            Assert.False(filter.Accept(9));
            Assert.True(filter.Accept(10));

            filter.Reset();

            Assert.True(filter.Accept(1));
            Assert.False(filter.Accept(1));
        }

        [Fact]
        public void A_configuration_file_gives_the_token_the_exit_and_the_paths()
        {
            string token = Vectors["token"];

            RelayOptions options = RelayOptions.Parse($$"""
                {
                  // the token is a password: this file belongs in relay-secrets/
                  "token": "{{token}}",
                  "exit": 3,
                  "paths": [
                    "198.51.100.4",
                    { "relay": "203.0.113.9:7000", "via": "adapter:192.168.43.12" },
                  ]
                }
                """);

            Assert.Equal(42u, options.Token.User);
            Assert.Equal(3, options.Exit);
            Assert.Equal(new[] { "198.51.100.4:41820", "203.0.113.9:7000 via adapter 192.168.43.12" }, options.Paths.Select(path => path.Name));

            RelayBackend backend = new RelayBackend(options);

            Assert.Equal("relay exit 3 over 198.51.100.4:41820 + 203.0.113.9:7000 via adapter 192.168.43.12", backend.Name);
            Assert.Equal(RouteBackendKind.Relay, backend.Kind);
            Assert.DoesNotContain(token, backend.Name);
        }

        [Fact]
        public void The_token_can_live_in_a_file_of_its_own_beside_the_configuration()
        {
            string directory = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "config-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            Directory.CreateDirectory(directory);

            try
            {
                File.WriteAllText(Path.Combine(directory, "user.token"), Vectors["token"] + "\r\n");
                File.WriteAllText(Path.Combine(directory, "client.json"), "{ \"token_file\": \"user.token\", \"exit\": 1, \"paths\": [\"203.0.113.9\"] }");

                Assert.Equal(42u, RelayOptions.Load(Path.Combine(directory, "client.json")).Token.User);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData("not json", "not valid JSON")]
        [InlineData("{ \"exit\": 1, \"paths\": [\"203.0.113.9\"] }", "no \"token\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"paths\": [\"203.0.113.9\"] }", "needs \"exit\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 0, \"paths\": [\"203.0.113.9\"] }", "needs \"exit\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 1 }", "needs \"paths\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 1, \"paths\": [] }", "needs \"paths\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 1, \"paths\": [7] }", "Each entry of \"paths\"")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 1, \"paths\": [\"203.0.113.9:port\"] }", "address:port")]
        [InlineData("{ \"token\": \"TOKEN\", \"exit\": 1, \"paths\": [{ \"relay\": \"203.0.113.9\", \"via\": \"pigeon\" }] }", "is not a route")]
        public void Mistakes_in_a_configuration_are_named(string json, string expected)
        {
            FormatException error = Assert.Throws<FormatException>(() => RelayOptions.Parse(json.Replace("TOKEN", Vectors["token"])));

            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain(Vectors["token"], error.Message);
        }
    }

    /// <summary>The client's relay backend against the real relay (ram-relayd), through the router, on loopback.</summary>
    public class RelayBackendTests
    {
        private static RelayOptions Options(RelayToken token, ushort exit, params RelayPath[] paths) =>
            new RelayOptions(token, exit, paths)
            {
                ConnectTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.FromMilliseconds(100),
                PathTimeout = TimeSpan.FromMilliseconds(400),
                RelayTimeout = TimeSpan.FromMilliseconds(1200),
                ReopenInterval = TimeSpan.FromMilliseconds(200),
                TrustFor = TimeSpan.Zero, // each test says so when it wants sessions to start on trust
            };

        private static RoutePolicy Isolated(RelayBackend backend) => new RoutePolicy(backend) { ForceIpIsolation = true };

        private static async Task<List<string>> RepliesAsync(RouterHarness h, int count, int timeoutMs = 5000)
        {
            List<string> replies = new List<string>();
            long deadline = Environment.TickCount64 + timeoutMs;

            while (replies.Count < count && Environment.TickCount64 < deadline)
            {
                SentPacket? reply = await h.Divert.Network.TryNextSentAsync(100);

                if (reply == null) continue;

                Assert.False(reply.Address.Outbound, "a packet left directly");

                replies.Add(RouterHarness.Text(reply));
            }

            return replies;
        }

        /// <summary>
        /// Opens the client's session and waits until the exit has answered on every path. The exit sends its copies
        /// to the paths it has heard from, so in a session's first moments the slower path is not in use yet; tests
        /// that count copies start counting after that.
        /// </summary>
        private static async Task WarmUpAsync(RouterHarness h, RelayBackend backend, UdpEchoServer server)
        {
            h.Send(server.Port, "warm up");

            Assert.Equal(new[] { "warm up" }, await RepliesAsync(h, 1));

            await Wire.UntilAsync(() => backend.GetStatistics().Paths.All(path => path.Up), "the exit to answer on every path");

            await Task.Delay(150);
        }

        [RelayFact]
        public async Task A_packet_sent_over_two_paths_reaches_the_server_once_and_its_answer_is_injected_once()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(exit.Address), new RelayPath(exit.Address)));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            RelayStatistics before = backend.GetStatistics();
            long exitDuplicates = exit.Stat("duplicates");

            h.Send(server.Port, "hello");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            // What the client gets back looks like the game server answered it directly.
            Assert.False(reply.Address.Outbound);
            Assert.Equal("hello", RouterHarness.Text(reply));
            Assert.Equal(Wire.Loopback, reply.Info.SourceAddress);
            Assert.Equal(server.Port, reply.Info.SourcePort);
            Assert.Equal(Wire.ClientAddress, reply.Info.DestinationAddress);
            Assert.Equal(h.ClientPort, reply.Info.DestinationPort);

            PidRouterTests.AssertChecksumsValid(reply.Data);

            await Wire.UntilAsync(() => exit.Stat("duplicates") == exitDuplicates + 1 && backend.GetStatistics().Duplicates == before.Duplicates + 1, "both ends to drop their duplicate");

            Assert.Null(await h.Divert.Network.TryNextSentAsync(150)); // the second copy of the answer went nowhere
            Assert.Equal(2, server.Received);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);

            // The game server saw the exit's session port: the same both times, and not the client.
            Assert.NotEqual(h.ClientPort, server.Senders[0].Port);
            Assert.NotEqual(exit.Port, server.Senders[0].Port);
            Assert.Equal(server.Senders[0], server.Senders[1]);

            RelayStatistics after = backend.GetStatistics();

            Assert.Equal(before.Sent + 1, after.Sent);
            Assert.Equal(before.Received + 1, after.Received);
        }

        [RelayFact]
        public async Task Copies_sent_through_two_entries_meet_at_the_exit_and_the_server_sees_one_client()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay near = fleet.StartEntry(10, exit), far = fleet.StartEntry(11, exit);

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(near.Address), new RelayPath(far.Address)));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            long exitDuplicates = exit.Stat("duplicates");

            for (int i = 1; i <= 10; i++) h.Send(server.Port, $"packet {i}");

            Assert.Equal(10, (await RepliesAsync(h, 10)).Count);

            await Wire.UntilAsync(() => exit.Stat("duplicates") == exitDuplicates + 10, "the exit to drop the second copy of each packet");

            Assert.Equal(11, server.Received);
            Assert.Single(server.Senders.Distinct());

            // The relays print their counters every 40 ms, so what a test reads is that old at most.
            await Wire.UntilAsync(() => near.Stat("relayed_up") >= 11 && far.Stat("relayed_up") >= 11, "both entries to have carried every packet");
            await Wire.UntilAsync(() => near.Stat("relayed_down") >= 11 && far.Stat("relayed_down") >= 11, "both entries to have carried every answer");

            Assert.Equal(0, near.Stat("forwarded") + far.Stat("forwarded")); // an entry never sends game traffic itself
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task An_entry_and_the_exit_itself_can_be_the_two_paths()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay entry = fleet.StartEntry(10, exit);

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(entry.Address), new RelayPath(exit.Address)));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            h.Send(server.Port, "hello");

            Assert.Equal(new[] { "hello" }, await RepliesAsync(h, 1));
            Assert.Single(server.Senders.Distinct());
            Assert.All(backend.GetStatistics().Paths, path => Assert.True(path.Up));
        }

        [RelayFact]
        public async Task Packets_lost_on_one_path_or_the_other_all_arrive()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay near = fleet.StartEntry(10, exit), far = fleet.StartEntry(11, exit);
            LossyPath a = new LossyPath(), b = new LossyPath();

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, a.To(near.Address, "a"), b.To(far.Address, "b")));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            long exitDuplicates = exit.Stat("duplicates");

            // From here on the two paths between them lose every packet once, in both directions: what one drops
            // the other carries. Alone, either would lose half the game's traffic.
            a.LoseOutbound = (type, sequence) => type == RelayFrameType.ClientData && sequence % 2 == 1;
            b.LoseOutbound = (type, sequence) => type == RelayFrameType.ClientData && sequence % 2 == 0;
            a.LoseInbound = (type, sequence) => type == RelayFrameType.RelayData && sequence % 2 == 0;
            b.LoseInbound = (type, sequence) => type == RelayFrameType.RelayData && sequence % 2 == 1;

            const int count = 60;

            for (int i = 1; i <= count; i++)
            {
                h.Send(server.Port, $"packet {i}");

                if (i % 20 == 0) await Task.Delay(20);
            }

            List<string> replies = await RepliesAsync(h, count);

            Assert.Equal(Enumerable.Range(1, count).Select(i => $"packet {i}"), replies.OrderBy(text => int.Parse(text.Substring(7))));
            Assert.Equal(count + 1, server.Received);
            Assert.Equal(exitDuplicates, exit.Stat("duplicates")); // nothing arrived twice, so there was nothing to spare

            RelayStatistics statistics = backend.GetStatistics();

            Assert.InRange(statistics.Paths[0].LossPercent, 45, 55);
            Assert.InRange(statistics.Paths[1].LossPercent, 45, 55);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task A_path_that_dies_in_the_middle_of_a_game_costs_nothing_and_is_noticed()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            LossyPath a = new LossyPath(), b = new LossyPath();
            List<string> log = new List<string>();

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, a.To(exit.Address, "cable"), b.To(exit.Address, "phone")));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            bool Logged(string fragment) { lock (log) return log.Any(line => line.Contains(fragment)); }

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            Assert.True(Logged("path 'cable' is up") && Logged("path 'phone' is up"));

            a.Dead = true;

            for (int i = 1; i <= 10; i++) h.Send(server.Port, $"during {i}");

            Assert.Equal(10, (await RepliesAsync(h, 10)).Count);

            await Wire.UntilAsync(() => Logged("path 'cable' stopped answering. Traffic continues on the other path."), "the dead path to be reported");

            Assert.False(backend.GetStatistics().Paths[0].Up);
            Assert.True(backend.GetStatistics().Paths[1].Up);

            // It comes back, and without anything being reopened: packets were sent on it all along.
            lock (log) log.Clear();

            a.Dead = false;

            await Wire.UntilAsync(() => Logged("path 'cable' is up"), "the path to be reported up again");

            Assert.Equal(1, a.Opened);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(0, h.Router.Statistics.Blocked);
            Assert.Empty(h.Faults);
        }

        [RelayFact]
        public async Task A_path_that_breaks_outright_is_opened_again_while_the_other_carries_on()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            LossyPath fragile = new LossyPath();
            List<string> log = new List<string>();

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, fragile.To(exit.Address, "proxy"), new RelayPath(exit.Address)));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            fragile.Unpluggable = true;
            fragile.Break("the proxy hung up");

            for (int i = 1; i <= 5; i++) h.Send(server.Port, $"during {i}");

            Assert.Equal(5, (await RepliesAsync(h, 5)).Count);

            await Task.Delay(700); // several attempts to reopen it

            fragile.Unpluggable = false;

            await Wire.UntilAsync(() => fragile.Opened == 2 && backend.GetStatistics().Paths[0].Up, "the path to be reopened and answering");

            lock (log)
            {
                Assert.Contains(log, line => line.Contains("path 'proxy' failed: the proxy hung up Traffic continues on the other path."));
                Assert.Single(log, line => line.Contains("path 'proxy' could not be opened"));
            }

            Assert.Equal(0, h.Router.Statistics.Blocked);
            Assert.Empty(h.Faults);
        }

        [RelayFact]
        public async Task When_every_path_is_dead_an_isolated_process_is_blocked_and_recovers_when_one_returns()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            LossyPath a = new LossyPath(), b = new LossyPath();

            await using RelayBackend backend = new RelayBackend(new RelayOptions(fleet.Token(7), 1, new[] { a.To(exit.Address, "a"), b.To(exit.Address, "b") })
            {
                ConnectTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.FromMilliseconds(100),
                PathTimeout = TimeSpan.FromMilliseconds(300),
                RelayTimeout = TimeSpan.FromMilliseconds(700),
                TrustFor = TimeSpan.Zero,
            });
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "before");

            Assert.Single(await RepliesAsync(h, 1));

            a.Dead = b.Dead = true;

            await Wire.UntilAsync(() => h.Logged("has not answered on any path"), "the exit to be declared lost");

            Assert.True(h.Logged("blocked until the relay is back"));

            long blockedBefore = h.Router.Statistics.Blocked;

            for (int i = 0; i < 5; i++)
            {
                h.Send(server.Port, "into the void");

                await Task.Delay(50);
            }

            Assert.True(h.Router.Statistics.Blocked > blockedBefore);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(1, server.Received);

            b.Dead = false;

            SentPacket? reply = null;

            await Wire.UntilAsync(() =>
            {
                h.Send(server.Port, "back");

                while ((reply = h.Divert.Network.TryNextSentAsync(150).GetAwaiter().GetResult()) != null)
                    if (RouterHarness.Text(reply) == "back") return true;

                return false;
            }, "the connection to recover over the path that returned", 10000);

            Assert.False(reply!.Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task Without_isolation_a_process_falls_back_to_the_normal_route_when_the_relays_are_gone()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);

            await using RelayBackend backend = new RelayBackend(new RelayOptions(fleet.Token(7), 1, new[] { new RelayPath(exit.Address) }) { ConnectTimeout = TimeSpan.FromMilliseconds(400) });
            await using RouterHarness h = new RouterHarness();

            // The relay is switched off before the client ever sends: nothing answers the measurement either.
            exit.Dispose();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(backend));
            h.Send(server.Port, "hello");

            FlowDecision decision = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Direct, decision.Route);

            // The client's packet went out the normal way, untouched, instead of being lost.
            SentPacket passed = await h.Divert.Network.NextSentAsync();

            Assert.True(passed.Address.Outbound);
            Assert.Equal("hello", RouterHarness.Text(passed));
            Assert.Equal(0, h.Router.Statistics.Blocked);
        }

        [RelayFact]
        public async Task A_token_the_relay_does_not_know_means_no_relay_and_the_reason_is_given()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();
            using RelayFleet someoneElses = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);

            await using RelayBackend backend = new RelayBackend(new RelayOptions(someoneElses.Token(7), 1, new[] { new RelayPath(exit.Address) }) { ConnectTimeout = TimeSpan.FromMilliseconds(300), TrustFor = TimeSpan.Zero });
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            await Wire.UntilAsync(() => h.Logged("did not answer on any path"), "the failure to be reported");

            Assert.True(h.Logged("a relay stays silent to a token it does not know"));

            await Wire.UntilAsync(() => exit.Stat("unauthenticated") > 0, "the exit to count the frames it ignored");

            Assert.Equal(0, exit.Stat("exit_sessions_opened"));
            Assert.Equal(0, server.Received);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task A_withdrawn_token_and_a_misconfigured_path_are_each_named()
        {
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1, settings: "revoked_users = [7]");
            RustRelay entry = fleet.StartEntry(10, exit);

            // Withdrawn: the whole session is refused.
            await using RelayBackend revoked = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(exit.Address)));

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await revoked.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.RelayAuthentication, error.Error);
            Assert.Contains("withdrawn", error.Message);

            // An entry asked for an exit it does not know: that path cannot be used, and the log says why.
            List<string> log = new List<string>();

            await using RelayBackend wrongExit = new RelayBackend(new RelayOptions(fleet.Token(9), 2, new[] { new RelayPath(entry.Address) }) { ConnectTimeout = TimeSpan.FromMilliseconds(600), TrustFor = TimeSpan.Zero });

            wrongExit.Log += message => { lock (log) log.Add(message); };

            error = await Assert.ThrowsAsync<RouterException>(async () => await wrongExit.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.RelayUnreachable, error.Error);

            lock (log) Assert.Contains(log, line => line.Contains("cannot be used: it does not know the exit this configuration names"));
        }

        [RelayFact]
        public async Task An_exit_that_restarts_is_picked_up_again_without_a_new_connection()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            int port = exit.Port;

            await using RelayBackend backend = new RelayBackend(new RelayOptions(fleet.Token(7), 1, new[] { new RelayPath(exit.Address), new RelayPath(exit.Address) })
            {
                PingInterval = TimeSpan.FromMilliseconds(100),
                RelayTimeout = TimeSpan.FromSeconds(8),
            });
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            for (int i = 1; i <= 20; i++) h.Send(server.Port, $"before {i}");

            Assert.Equal(20, (await RepliesAsync(h, 20)).Count);

            exit.Dispose();

            // The exit tells its sessions apart by the second they were opened in.
            await Task.Delay(1100);

            fleet.StartExit(1, port);

            // The new exit numbers its packets from 1 again, which the client has all "seen" already. It must notice
            // that this is a new session at the exit, not twenty duplicates.
            h.Send(server.Port, "after");

            Assert.Equal(new[] { "after" }, await RepliesAsync(h, 1));
            Assert.Equal(0, h.Router.Statistics.Blocked);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task Once_the_exit_has_answered_new_connections_send_at_once_instead_of_waiting_for_it()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            LossyPath path = new LossyPath();

            await using RelayBackend backend = new RelayBackend(new RelayOptions(fleet.Token(7), 1, new[] { path.To(exit.Address, "only") })
            {
                ConnectTimeout = TimeSpan.FromSeconds(1.5),
                PingInterval = TimeSpan.FromMilliseconds(100),
                TrustFor = TimeSpan.FromSeconds(30),
            });
            await using RouterHarness h = new RouterHarness();

            ushort second = (ushort)(h.ClientPort + 1);

            h.Bind();
            h.Bind(port: second, endpointId: 2);
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            // The first connection has no proof yet: it waits for the exit, which answers.
            h.Send(server.Port, "first");

            Assert.Equal(new[] { "first" }, await RepliesAsync(h, 1));

            // From now on nothing the exit says gets back. A connection that waited for an answer would never send.
            path.LoseInbound = (_, _) => true;

            h.Send(server.Port, "second", fromPort: second);

            await Wire.UntilAsync(() => server.Received == 2, "the second connection's first packet to reach the server without waiting for the exit");

            // The trust is checked: with no answer after all, that connection is declared lost a moment later.
            await Wire.UntilAsync(() => h.Logged("did not answer on any path"), "the unanswered session to be noticed");

            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task Each_path_can_be_measured_without_sending_any_game_traffic()
        {
            using RelayFleet fleet = new RelayFleet();
            using RelayFleet someoneElses = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay entry = fleet.StartEntry(10, exit);
            int nowhere = FreePort();

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1,
                new RelayPath(entry.Address), new RelayPath(exit.Address), new RelayPath($"127.0.0.1:{nowhere}"), new RelayPath(exit.Address, MultipathRoute.Adapter(IPAddress.Parse("203.0.113.77")))));

            IReadOnlyList<RelayPathMeasurement> measured = await backend.MeasurePathsAsync(5);

            Assert.Equal(4, measured.Count);

            foreach (RelayPathMeasurement reachable in measured.Take(2))
            {
                Assert.Null(reachable.Error);
                Assert.Equal((5, 5), (reachable.Sent, reachable.Received));
                Assert.InRange(reachable.AverageMs, 0.001, 5000); // a real measurement; how fast depends on the machine
            }

            Assert.Equal(0, measured[2].Received);
            Assert.Equal(100, measured[2].LossPercent);
            Assert.Contains("No connected network adapter has the address 203.0.113.77", measured[3].Error);

            // Nothing was opened at the relays for it. (Their counters are printed every 40 ms: give them that.)
            await Wire.UntilAsync(() => exit.Stat("received") >= 6 && entry.Stat("received") >= 6, "the relays to count the probes");

            Assert.Equal(0, exit.Stat("exit_sessions_opened") + entry.Stat("entry_sessions_opened"));

            // A stranger's token measures nothing: the relay does not answer it.
            await using RelayBackend stranger = new RelayBackend(Options(someoneElses.Token(7), 1, new RelayPath(exit.Address)));

            Assert.Equal(0, (await stranger.MeasurePathsAsync(3))[0].Received);
        }

        private static int FreePort()
        {
            using System.Net.Sockets.Socket socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);

            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            return ((IPEndPoint)socket.LocalEndPoint!).Port;
        }

        [RelayFact]
        public async Task The_exit_refusing_a_server_is_reported_once()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            // An exit as deployed: Roblox's networks only. The game server of this test is not one of them.
            File.WriteAllText(Path.Combine(fleet.Directory, "roblox.txt"), "128.116.0.0/17\n");

            RustRelay exit = fleet.StartExit(1, exitSettings: "allow_file = \"roblox.txt\"");
            List<string> log = new List<string>();

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(exit.Address)));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            for (int i = 0; i < 5; i++)
            {
                h.Send(server.Port, "hello");

                await Task.Delay(30);
            }

            await Wire.UntilAsync(() => { lock (log) return log.Any(line => line.Contains("the exit refuses to forward to a server this client is talking to")); }, "the refusal to be reported");

            lock (log) Assert.Single(log, line => line.Contains("refuses to forward"));

            await Wire.UntilAsync(() => exit.Stat("refused") >= 5, "the exit to count what it refused");

            Assert.Equal(0, server.Received);
            Assert.Equal(0, exit.Stat("forwarded"));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [RelayFact]
        public async Task Closing_the_clients_socket_ends_the_session_at_the_relays()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay entry = fleet.StartEntry(10, exit);

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(entry.Address)));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            Assert.Single(await RepliesAsync(h, 1));

            await Wire.UntilAsync(() => exit.Stat("exit_sessions") == 1 && entry.Stat("entry_sessions") == 1, "the session to be counted at both relays");

            h.Close();

            // A closed session lingers for three seconds at each relay, deaf, before it is let go.
            await Wire.UntilAsync(() => exit.Stat("exit_sessions") == 0 && entry.Stat("entry_sessions") == 0 && backend.GetStatistics().Sessions == 0, "the session to end everywhere", 10000);
        }

        [RelayFact]
        public async Task The_relays_can_be_measured_like_any_other_route_before_traffic_is_committed_to_them()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            RustRelay exit = fleet.StartExit(1);
            RustRelay entry = fleet.StartEntry(10, exit);

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(entry.Address), new RelayPath(exit.Address)));

            // A generous wait per probe: the relays are programs started a moment ago, and on a busy machine the first
            // packets through a new process can take a while. What is checked is that every probe is answered.
            ProbeOptions options = new ProbeOptions { ProbeInterval = TimeSpan.FromMilliseconds(1), ProbeTimeout = TimeSpan.FromSeconds(3) };

            PathMeasurement measurement = await RouteProber.MeasureAsync(backend, Wire.Loopback, server.Port, Encoding.ASCII.GetBytes("connection request"), options, default);

            await Task.Delay(100); // the relays' counters, for the message below

            string seen = $"exit forwarded {exit.Stat("forwarded")}, returned {exit.Stat("returned")}, duplicates {exit.Stat("duplicates")}; entry up {entry.Stat("relayed_up")}, down {entry.Stat("relayed_down")}; server {server.Received}; client {backend.GetStatistics()}";

            Assert.Null(measurement.Error);
            Assert.True((measurement.Sent, measurement.Received) == (5, 5), $"{measurement.Received} of {measurement.Sent} probes were answered. {seen}");
            Assert.Equal(5, server.Received);
        }

        [RelayFact]
        public async Task Sending_a_packet_over_two_paths_allocates_nothing()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using RelayFleet fleet = new RelayFleet();

            // The exit's limit per user is far below what this test sends in a burst; it is about the client.
            RustRelay exit = fleet.StartExit(1, limits: "packets_per_second = 1000000\nburst = 1000000");

            await using RelayBackend backend = new RelayBackend(Options(fleet.Token(7), 1, new RelayPath(exit.Address), new RelayPath(exit.Address)));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "warm up");

            await h.Divert.Network.NextSentAsync();

            h.Divert.Network.RecordSends = false;

            byte[] template = Wire.Udp(Wire.ClientAddress, h.ClientPort, Wire.Loopback, server.Port, new byte[1200]);
            byte[] work = new byte[template.Length];

            long Measure(int count)
            {
                WinDivertAddress address = Wire.Outbound();
                long before = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 0; i < count; i++)
                {
                    template.CopyTo(work, 0);

                    h.Router.ProcessCaptured(work, ref address);
                }

                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            Measure(2000); // let the JIT finish first

            long sentBefore = backend.GetStatistics().Sent;

            Assert.Equal(0, Measure(5000));

            RelayStatistics statistics = backend.GetStatistics();

            Assert.True(statistics.Sent - sentBefore >= 4000, $"only {statistics.Sent - sentBefore} of 5000 packets were sent");
            Assert.All(statistics.Paths, path => Assert.True(path.Sent >= 4000));
        }
    }
}
