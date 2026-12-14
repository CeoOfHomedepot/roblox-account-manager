using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Backends.WireGuard;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Multipath;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    public class MultipathFrameTests
    {
        private static readonly MultipathKey Key = MultipathKey.Generate();

        private static byte[] Frame(string payload, out FrameHeader header, MultipathKey? key = null)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(payload);
            byte[] frame = new byte[MultipathFrame.Overhead + bytes.Length];

            bytes.CopyTo(frame, MultipathFrame.HeaderLength);

            header = new FrameHeader
            {
                Type = FrameType.ClientData,
                Path = 3,
                Session = 0xFEDCBA9876543210,
                Sequence = 0xA1B2C3D4,
                Time = 1_800_000_000,
                Address = 0x80740102,
                Port = 55123,
                PayloadLength = bytes.Length,
            };

            Assert.Equal(frame.Length, MultipathFrame.Write(frame, in header, key ?? Key));

            return frame;
        }

        [Fact]
        public void A_frame_reads_back_with_the_same_fields()
        {
            byte[] frame = Frame("game packet", out FrameHeader written);

            Assert.True(MultipathFrame.TryRead(frame, Key, out FrameHeader read));

            Assert.Equal(written.Type, read.Type);
            Assert.Equal(written.Path, read.Path);
            Assert.Equal(written.Session, read.Session);
            Assert.Equal(written.Sequence, read.Sequence);
            Assert.Equal(written.Time, read.Time);
            Assert.Equal(written.Address, read.Address);
            Assert.Equal(written.Port, read.Port);
            Assert.Equal("game packet", Encoding.ASCII.GetString(frame, MultipathFrame.HeaderLength, read.PayloadLength));
        }

        [Fact]
        public void The_header_takes_exactly_the_place_of_the_packet_headers_it_replaces()
        {
            // Both directions rely on this: the frame header is written over a packet's IP and UDP headers on the way
            // out, and those are written back over the frame header on the way in.
            Assert.Equal(Ipv4Udp.Headroom, MultipathFrame.HeaderLength);
        }

        [Fact]
        public void A_frame_changed_anywhere_is_refused()
        {
            byte[] frame = Frame("game packet", out _);

            for (int i = 0; i < frame.Length; i++)
            {
                byte[] altered = (byte[])frame.Clone();

                altered[i] ^= 0x01;

                Assert.False(MultipathFrame.TryRead(altered, Key, out _), $"a change in byte {i} went unnoticed");
            }
        }

        [Fact]
        public void A_frame_made_with_another_key_or_cut_short_is_refused()
        {
            byte[] frame = Frame("game packet", out _);

            Assert.False(MultipathFrame.TryRead(frame, MultipathKey.Generate(), out _));
            Assert.False(MultipathFrame.TryRead(frame.AsSpan(0, frame.Length - 1), Key, out _));
            Assert.False(MultipathFrame.TryRead(frame.AsSpan(0, MultipathFrame.Overhead - 1), Key, out _));
            Assert.False(MultipathFrame.TryRead(ReadOnlySpan<byte>.Empty, Key, out _));
        }

        [Fact]
        public void An_empty_payload_is_a_valid_frame()
        {
            byte[] frame = Frame(string.Empty, out _);

            Assert.True(MultipathFrame.TryRead(frame, Key, out FrameHeader read));
            Assert.Equal(0, read.PayloadLength);
        }

        [Fact]
        public void A_key_survives_being_written_down_and_read_back_and_never_shows_in_a_log()
        {
            MultipathKey key = MultipathKey.Generate();
            string exported = key.Export();

            Assert.Equal(44, exported.Length);
            Assert.True(MultipathKey.Parse(" " + exported + "\r\n").Bytes.SequenceEqual(key.Bytes));
            Assert.DoesNotContain(exported, key.ToString());
            Assert.NotEqual(exported, MultipathKey.Generate().Export());
        }

        [Theory]
        [InlineData("")]
        [InlineData("not base64 !!")]
        [InlineData("c2hvcnQ=")]
        public void A_malformed_key_is_refused_with_an_explanation(string text)
        {
            FormatException error = Assert.Throws<FormatException>(() => MultipathKey.Parse(text));

            Assert.Contains("ram-relay genkey", error.Message);
        }
    }

    public class ReplayWindowTests
    {
        [Fact]
        public void The_first_copy_is_accepted_and_every_later_one_refused()
        {
            ReplayWindow window = new ReplayWindow();

            Assert.True(window.Accept(1));
            Assert.False(window.Accept(1));
            Assert.True(window.Accept(2));
            Assert.False(window.Accept(2));
            Assert.False(window.Accept(1));
        }

        [Fact]
        public void Packets_overtaking_each_other_are_each_accepted_once()
        {
            ReplayWindow window = new ReplayWindow();

            foreach (uint sequence in new uint[] { 5, 3, 9, 4, 8, 6, 7 }) Assert.True(window.Accept(sequence), $"{sequence} was refused");
            foreach (uint sequence in new uint[] { 3, 4, 5, 6, 7, 8, 9 }) Assert.False(window.Accept(sequence), $"{sequence} was accepted twice");
        }

        [Fact]
        public void A_copy_older_than_the_window_is_refused_even_if_never_seen()
        {
            ReplayWindow window = new ReplayWindow();

            Assert.True(window.Accept(10));
            Assert.True(window.Accept(10 + ReplayWindow.Size));

            Assert.False(window.Accept(10));
            Assert.False(window.Accept(9));
            Assert.True(window.Accept(11)); // the oldest number still inside the window
        }

        [Fact]
        public void A_jump_far_ahead_leaves_no_false_memories()
        {
            ReplayWindow window = new ReplayWindow();

            for (uint sequence = 1; sequence <= ReplayWindow.Size; sequence++) Assert.True(window.Accept(sequence));

            uint far = 10 * ReplayWindow.Size + 5;

            Assert.True(window.Accept(far));

            // Numbers that share a slot with ones seen long ago are new all the same.
            for (uint sequence = far - 100; sequence < far; sequence++) Assert.True(window.Accept(sequence), $"{sequence} was refused");
        }

        [Fact]
        public void It_agrees_with_a_plain_set_on_a_long_disordered_stream()
        {
            Random random = new Random(12345);
            ReplayWindow window = new ReplayWindow();
            HashSet<uint> seen = new HashSet<uint>();
            uint highest = 0, next = 1;

            for (int i = 0; i < 200_000; i++)
            {
                // Mostly new numbers in order; sometimes a skip, a duplicate, or a straggler from a while back.
                uint sequence = random.Next(10) switch
                {
                    0 => next += (uint)random.Next(1, 50),
                    1 or 2 => (uint)Math.Max(1, (long)next - random.Next(0, 3 * ReplayWindow.Size)),
                    _ => next++,
                };

                bool expected = seen.Count == 0 || sequence > highest || (highest - sequence < ReplayWindow.Size && !seen.Contains(sequence));

                Assert.True(expected == window.Accept(sequence), $"step {i}: {sequence} (highest {highest}) should have been {(expected ? "accepted" : "refused")}");

                if (expected) seen.Add(sequence);

                highest = Math.Max(highest, sequence);
            }
        }

        [Fact]
        public void After_a_reset_the_numbers_start_over()
        {
            ReplayWindow window = new ReplayWindow();

            Assert.True(window.Accept(5000));

            window.Reset();

            Assert.True(window.Accept(1));
            Assert.False(window.Accept(1));
        }
    }

    /// <summary>The relay on its own, driven frame by frame.</summary>
    public class MultipathRelayTests
    {
        private static readonly MultipathKey Key = MultipathKey.Generate();

        internal static MultipathRelayServer StartRelay(MultipathKey key, Func<MultipathRelayOptions, MultipathRelayOptions>? change = null, int port = 0)
        {
            MultipathRelayOptions options = new MultipathRelayOptions
            {
                Key = key,
                Listen = new IPEndPoint(IPAddress.Loopback, port),
                AllowPrivateDestinations = true, // the game server of these tests is on loopback
                FirstPort = 1,
            };

            MultipathRelayServer relay = new MultipathRelayServer(change?.Invoke(options) ?? options);

            relay.Start();

            return relay;
        }

        [Fact]
        public async Task Two_copies_of_a_packet_reach_the_game_server_once_and_the_answer_comes_back_on_both_routes()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 1, server.Port, "hello");
            client.Send(1, FrameType.ClientData, 1, server.Port, "hello");

            (FrameHeader Header, string Payload)? first = client.Receive(0), second = client.Receive(1);

            Assert.NotNull(first);
            Assert.NotNull(second);

            Assert.Equal(FrameType.RelayData, first.Value.Header.Type);
            Assert.Equal("hello", first.Value.Payload);
            Assert.Equal("hello", second.Value.Payload);

            // The same packet on both routes: same number, same session, from the game server's address.
            Assert.Equal(first.Value.Header.Sequence, second.Value.Header.Sequence);
            Assert.Equal(client.Session, first.Value.Header.Session);
            Assert.Equal(Wire.Loopback, first.Value.Header.Address);
            Assert.Equal(server.Port, first.Value.Header.Port);
            Assert.Equal(0, first.Value.Header.Path);
            Assert.Equal(1, second.Value.Header.Path);

            await Wire.UntilAsync(() => relay.Statistics.Duplicates == 1, "the second copy to be counted as a duplicate");

            Assert.Equal(1, server.Received);
            Assert.Equal(1, relay.Statistics.Forwarded);
            Assert.Equal(1, relay.SessionCount);
        }

        [Fact]
        public void A_packet_that_only_makes_it_on_one_route_is_forwarded_all_the_same()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 1, server.Port, "one");   // lost on route 2
            client.Send(1, FrameType.ClientData, 2, server.Port, "two");   // lost on route 1
            client.Send(0, FrameType.ClientData, 3, server.Port, "three");
            client.Send(1, FrameType.ClientData, 3, server.Port, "three");

            string[] replies = Enumerable.Range(0, 3).Select(_ => client.Receive(0)!.Value.Payload).ToArray();

            Assert.Equal(new[] { "one", "two", "three" }, replies);
            Assert.Equal(3, server.Received);
        }

        [Fact]
        public async Task Every_session_leaves_from_a_port_of_its_own_and_keeps_it()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient a = new RawMultipathClient(relay, Key);
            using RawMultipathClient b = new RawMultipathClient(relay, Key);

            a.Send(0, FrameType.ClientData, 1, server.Port, "a1");
            Assert.NotNull(a.Receive(0));

            b.Send(0, FrameType.ClientData, 1, server.Port, "b1");
            Assert.NotNull(b.Receive(0));

            a.Send(1, FrameType.ClientData, 2, server.Port, "a2");
            Assert.NotNull(a.Receive(0));

            await Wire.UntilAsync(() => server.Received == 3, "all three packets to arrive");

            IPEndPoint[] senders = server.Senders;

            Assert.Equal(senders[0], senders[2]);        // session a, whichever route its packets took
            Assert.NotEqual(senders[0], senders[1]);     // session b
            Assert.Equal(2, relay.SessionCount);
        }

        [Fact]
        public async Task A_datagram_without_the_key_gets_no_answer_and_opens_nothing()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 1, server.Port, "hello", key: MultipathKey.Generate());
            client.Send(0, FrameType.Ping, 1, key: MultipathKey.Generate());
            client.SendRaw(client.Routes[0], new byte[] { 1, 2, 3 });
            client.SendRaw(client.Routes[0], new byte[200]);

            await Wire.UntilAsync(() => relay.Statistics.Unauthenticated == 4, "the four datagrams to be counted");

            Assert.Null(client.Receive(0, 200));
            Assert.Equal(0, relay.SessionCount);
            Assert.Equal(0, server.Received);
        }

        [Fact]
        public void A_client_whose_clock_is_far_off_is_told_so_and_gets_no_session()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 1, server.Port, "from the past", time: MultipathFrame.UnixTime() - 3600);

            (FrameHeader Header, string Payload)? reply = client.Receive(0);

            Assert.NotNull(reply);
            Assert.Equal(FrameType.Reject, reply.Value.Header.Type);
            Assert.Equal((char)RejectReason.ClockDifference, reply.Value.Payload[0]);
            Assert.InRange((long)reply.Value.Header.Time - MultipathFrame.UnixTime(), -5, 5); // the relay's own clock, to compare with

            Assert.Equal(0, relay.SessionCount);
            Assert.Equal(0, server.Received);
        }

        [Fact]
        public void A_recording_of_old_traffic_cannot_open_a_session_later()
        {
            // The same thing seen from the attacker's side: a frame captured an hour ago, played back unchanged.
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 7, server.Port, "recorded", time: MultipathFrame.UnixTime() - 3600);

            Assert.Equal(FrameType.Reject, client.Receive(0)!.Value.Header.Type);
            Assert.Equal(0, server.Received);
        }

        [Theory]
        [InlineData(0x7F000001u, 55000, false)]   // the relay machine itself
        [InlineData(0x0A000005u, 55000, false)]   // its private network
        [InlineData(0xC0A80101u, 55000, false)]
        [InlineData(0xA9FE0001u, 55000, false)]   // link-local, where cloud metadata services live
        [InlineData(0x80740102u, 443, false)]     // a public address, but not a game port
        [InlineData(0x80740102u, 55000, true)]
        public void With_its_default_settings_the_relay_only_forwards_to_game_ports_on_public_addresses(uint address, int port, bool allowed)
        {
            using MultipathRelayServer relay = StartRelay(Key, options => new MultipathRelayOptions { Key = options.Key, Listen = options.Listen });
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.ClientData, 1, (ushort)port, "hello", address);

            (FrameHeader Header, string Payload)? reply = client.Receive(0, allowed ? 300 : 2000);

            if (allowed)
            {
                // Nothing answers at that address from here; what matters is that the relay did not refuse.
                Assert.Null(reply);
                Assert.Equal(0, relay.Statistics.Refused);
                Assert.Equal(1, relay.Statistics.Forwarded);
            }
            else
            {
                Assert.Equal(FrameType.Reject, reply!.Value.Header.Type);
                Assert.Equal((char)RejectReason.DestinationNotAllowed, reply.Value.Payload[0]);
                Assert.Equal(0, relay.Statistics.Forwarded);
            }
        }

        [Theory]
        [InlineData(0x08080808u, true)]
        [InlineData(0x80740102u, true)]
        [InlineData(0x00000001u, false)]
        [InlineData(0x0A010203u, false)]
        [InlineData(0x64400001u, false)]   // 100.64.0.1, carrier-grade NAT
        [InlineData(0x647F0001u, false)]
        [InlineData(0x64800001u, true)]    // 100.128.0.1 is ordinary again
        [InlineData(0x7F000001u, false)]
        [InlineData(0xA9FEA9FEu, false)]   // 169.254.169.254
        [InlineData(0xAC100001u, false)]
        [InlineData(0xAC200001u, true)]    // 172.32.0.1
        [InlineData(0xC0A80001u, false)]
        [InlineData(0xE0000001u, false)]   // multicast
        [InlineData(0xFFFFFFFFu, false)]
        public void Public_and_special_addresses_are_told_apart(uint address, bool isPublic)
        {
            Assert.Equal(isPublic, MultipathRelayServer.IsPublic(address));
        }

        [Fact]
        public void Old_traffic_played_back_from_elsewhere_does_not_pull_a_route_over_to_that_address()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key, routes: 1);
            using Socket attacker = RawMultipathClient.NewSocket();

            client.Send(0, FrameType.ClientData, 1, server.Port, "one");

            byte[] recorded = client.LastFrame;

            Assert.Equal("one", client.Receive(0)!.Value.Payload);

            client.Send(0, FrameType.ClientData, 2, server.Port, "two");

            Assert.Equal("two", client.Receive(0)!.Value.Payload);

            // The attacker sends the recording from its own address, hoping the relay now thinks the route is there.
            client.SendRaw(attacker, recorded);

            client.Send(0, FrameType.ClientData, 3, server.Port, "three");

            Assert.Equal("three", client.Receive(0)!.Value.Payload);
            Assert.Null(client.Receive(attacker, 200));
            Assert.Equal(3, server.Received); // and the recording was not forwarded a second time
        }

        [Fact]
        public void A_route_whose_address_changes_is_followed()
        {
            // A home router handing the connection a new port, or a phone moving between cells.
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key, routes: 1);

            client.Send(0, FrameType.ClientData, 1, server.Port, "one");

            Assert.Equal("one", client.Receive(0)!.Value.Payload);

            Socket old = client.Routes[0];

            client.Routes[0] = RawMultipathClient.NewSocket();
            client.Send(0, FrameType.ClientData, 2, server.Port, "two");

            Assert.Equal("two", client.Receive(0)!.Value.Payload);
            Assert.Null(client.Receive(old, 100));

            old.Dispose();
        }

        [Fact]
        public async Task A_route_that_has_gone_silent_stops_getting_copies_until_it_is_heard_again()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key, options => new MultipathRelayOptions
            {
                Key = options.Key, Listen = options.Listen, AllowPrivateDestinations = true, FirstPort = 1,
                PathTimeout = TimeSpan.FromMilliseconds(300),
            });
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(0, FrameType.Ping, 1);
            client.Send(1, FrameType.Ping, 1);

            Assert.Equal(FrameType.Pong, client.Receive(0)!.Value.Header.Type);
            Assert.Equal(FrameType.Pong, client.Receive(1)!.Value.Header.Type);

            await Task.Delay(500);

            // Only route 1 speaks again.
            client.Send(0, FrameType.ClientData, 1, server.Port, "after the silence");

            Assert.Equal("after the silence", client.Receive(0)!.Value.Payload);
            Assert.Null(client.Receive(1, 200));

            client.Send(1, FrameType.Ping, 2);

            Assert.Equal(FrameType.Pong, client.Receive(1)!.Value.Header.Type);

            client.Send(0, FrameType.ClientData, 2, server.Port, "both again");

            Assert.Equal("both again", client.Receive(0)!.Value.Payload);
            Assert.Equal("both again", client.Receive(1)!.Value.Payload);
        }

        [Fact]
        public void A_ping_is_answered_once_with_what_it_carried()
        {
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key);

            client.Send(1, FrameType.Ping, 1, payload: "12345678");

            byte[] recorded = client.LastFrame;
            (FrameHeader Header, string Payload)? pong = client.Receive(1);

            Assert.Equal(FrameType.Pong, pong!.Value.Header.Type);
            Assert.Equal("12345678", pong.Value.Payload);
            Assert.Equal(1u, pong.Value.Header.Sequence);
            Assert.Equal(1, pong.Value.Header.Path);

            // The same ping again is a recording, not a ping.
            client.SendRaw(client.Routes[1], recorded);

            Assert.Null(client.Receive(1, 200));
        }

        [Fact]
        public void When_the_relay_is_full_a_new_client_is_told_so()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key, options => new MultipathRelayOptions
            {
                Key = options.Key, Listen = options.Listen, AllowPrivateDestinations = true, FirstPort = 1,
                MaxSessions = 1,
            });
            using RawMultipathClient first = new RawMultipathClient(relay, Key);
            using RawMultipathClient second = new RawMultipathClient(relay, Key);

            first.Send(0, FrameType.ClientData, 1, server.Port, "in");

            Assert.Equal("in", first.Receive(0)!.Value.Payload);

            second.Send(0, FrameType.ClientData, 1, server.Port, "one too many");

            (FrameHeader Header, string Payload)? reply = second.Receive(0);

            Assert.Equal(FrameType.Reject, reply!.Value.Header.Type);
            Assert.Equal((char)RejectReason.RelayFull, reply.Value.Payload[0]);
            Assert.Equal(1, server.Received);
        }

        [Fact]
        public async Task A_session_ends_when_its_client_says_so_or_falls_silent()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key, options => new MultipathRelayOptions
            {
                Key = options.Key, Listen = options.Listen, AllowPrivateDestinations = true, FirstPort = 1,
                SessionIdleTimeout = TimeSpan.FromMilliseconds(400),
            });
            using RawMultipathClient polite = new RawMultipathClient(relay, Key);
            using RawMultipathClient silent = new RawMultipathClient(relay, Key);

            polite.Send(0, FrameType.ClientData, 1, server.Port, "polite");
            silent.Send(0, FrameType.ClientData, 1, server.Port, "silent");

            Assert.NotNull(polite.Receive(0));
            Assert.NotNull(silent.Receive(0));
            Assert.Equal(2, relay.SessionCount);

            polite.Send(0, FrameType.Close, 0);

            await Wire.UntilAsync(() => relay.SessionCount == 1, "the closed session to go");

            // A copy of the client's last packet arriving after its goodbye, over the slower route, starts nothing new.
            polite.Send(1, FrameType.ClientData, 1, server.Port, "polite");
            polite.Send(1, FrameType.ClientData, 2, server.Port, "late");

            await Wire.UntilAsync(() => relay.SessionCount == 0, "the silent session to be closed as idle");

            Assert.Equal(2, server.Received);
        }

        [Fact]
        public async Task Only_servers_a_session_has_sent_to_can_answer_through_it()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = StartRelay(Key);
            using RawMultipathClient client = new RawMultipathClient(relay, Key, routes: 1);
            using Socket stranger = RawMultipathClient.NewSocket();

            client.Send(0, FrameType.ClientData, 1, server.Port, "hello");

            Assert.Equal("hello", client.Receive(0)!.Value.Payload);

            // The session's port at the relay, as the game server saw it.
            stranger.SendTo(Encoding.ASCII.GetBytes("unsolicited"), server.Senders[0]);

            await Wire.UntilAsync(() => relay.Statistics.Unsolicited == 1, "the stranger's datagram to be turned away");

            Assert.Null(client.Receive(0, 100));
        }

        [Fact]
        public void A_port_already_in_use_is_reported_when_the_relay_is_created()
        {
            using MultipathRelayServer relay = StartRelay(Key);

            Assert.Throws<SocketException>(() => StartRelay(Key, port: relay.LocalEndPoint.Port));
        }
    }

    /// <summary>The whole thing: a routed process, the router, two routes, the relay, a game server.</summary>
    public class MultipathRoutingTests
    {
        private static MultipathOptions Options(MultipathRelayServer relay, MultipathKey key, params MultipathRoute[] routes) =>
            new MultipathOptions($"127.0.0.1:{relay.LocalEndPoint.Port}", key, routes)
            {
                ConnectTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.FromMilliseconds(100),
                RouteTimeout = TimeSpan.FromMilliseconds(400),
                RelayTimeout = TimeSpan.FromMilliseconds(1200),
                ReopenInterval = TimeSpan.FromMilliseconds(200),
            };

        private static RoutePolicy Isolated(MultipathBackend backend) => new RoutePolicy(backend) { ForceIpIsolation = true };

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
        /// Opens the client's session and waits until the relay has answered on every route. The relay sends its
        /// copies to the routes it has heard from, so in a session's first moments the slower route is not in use
        /// yet; tests that count copies start counting after that.
        /// </summary>
        private static async Task WarmUpAsync(RouterHarness h, MultipathBackend backend, UdpEchoServer server)
        {
            h.Send(server.Port, "warm up");

            Assert.Equal(new[] { "warm up" }, await RepliesAsync(h, 1));

            await Wire.UntilAsync(() => backend.GetStatistics().Routes.All(route => route.Up), "the relay to answer on every route");

            // A second copy of the warm-up's answer may still be on its way.
            await Task.Delay(100);
        }

        [Fact]
        public async Task A_packet_goes_out_over_both_routes_reaches_the_server_once_and_its_answer_is_injected_once()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct(), MultipathRoute.Direct()));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            MultipathStatistics before = backend.GetStatistics();
            long relayDuplicates = relay.Statistics.Duplicates;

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

            await Wire.UntilAsync(() => relay.Statistics.Duplicates == relayDuplicates + 1 && backend.GetStatistics().Duplicates == before.Duplicates + 1, "both ends to drop their duplicate");

            Assert.Null(await h.Divert.Network.TryNextSentAsync(150)); // the second copy of the answer went nowhere
            Assert.Equal(2, server.Received);                          // the warm-up and this one, once each
            Assert.Equal(0, h.Router.Statistics.PassedThrough);

            // The game server saw the relay, not the client, and the same address both times.
            Assert.NotEqual(h.ClientPort, server.Senders[0].Port);
            Assert.Equal(server.Senders[0], server.Senders[1]);

            MultipathStatistics after = backend.GetStatistics();

            Assert.Equal(before.Sent + 1, after.Sent);
            Assert.Equal(before.Received + 1, after.Received);

            for (int route = 0; route < 2; route++)
            {
                Assert.True(after.Routes[route].Up);
                Assert.Equal(before.Routes[route].Sent + 1, after.Routes[route].Sent);
                Assert.Equal(before.Routes[route].Received + 1, after.Routes[route].Received);
            }
        }

        [Fact]
        public async Task Packets_lost_on_one_route_or_the_other_all_arrive()
        {
            MultipathKey key = MultipathKey.Generate();

            LossyRoute a = new LossyRoute(), b = new LossyRoute();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, a.AsRoute("a"), b.AsRoute("b")));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            long relayDuplicates = relay.Statistics.Duplicates;

            // From here on the two routes between them lose every packet once, in both directions: what one drops
            // the other carries. Alone, either would lose half the game's traffic.
            a.LoseOutbound = (type, sequence) => type == FrameType.ClientData && sequence % 2 == 1;
            b.LoseOutbound = (type, sequence) => type == FrameType.ClientData && sequence % 2 == 0;
            a.LoseInbound = (type, sequence) => type == FrameType.RelayData && sequence % 2 == 0;
            b.LoseInbound = (type, sequence) => type == FrameType.RelayData && sequence % 2 == 1;

            const int count = 60;

            for (int i = 1; i <= count; i++)
            {
                h.Send(server.Port, $"packet {i}");

                if (i % 20 == 0) await Task.Delay(20); // a burst no larger than the simulated driver queue likes
            }

            List<string> replies = await RepliesAsync(h, count);

            Assert.Equal(Enumerable.Range(1, count).Select(i => $"packet {i}"), replies.OrderBy(text => int.Parse(text.Substring(7))));
            Assert.Equal(count + 1, server.Received);
            Assert.Equal(relayDuplicates, relay.Statistics.Duplicates); // nothing arrived twice, so there was nothing to spare

            MultipathStatistics statistics = backend.GetStatistics();

            Assert.Equal(count + 1, statistics.Received);
            Assert.InRange(statistics.Routes[0].LossPercent, 45, 55);
            Assert.InRange(statistics.Routes[1].LossPercent, 45, 55);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task A_route_that_dies_in_the_middle_of_a_game_costs_nothing_and_is_noticed()
        {
            MultipathKey key = MultipathKey.Generate();
            LossyRoute a = new LossyRoute(), b = new LossyRoute();
            List<string> log = new List<string>();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, a.AsRoute("cable"), b.AsRoute("phone")));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            bool Logged(string fragment) { lock (log) return log.Any(line => line.Contains(fragment)); }

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "before");

            Assert.Equal(new[] { "before" }, await RepliesAsync(h, 1));

            await Wire.UntilAsync(() => Logged("route 'cable' is up") && Logged("route 'phone' is up"), "both routes to be reported up");

            a.Dead = true;

            for (int i = 1; i <= 10; i++) h.Send(server.Port, $"during {i}");

            Assert.Equal(10, (await RepliesAsync(h, 10)).Count);

            await Wire.UntilAsync(() => Logged("route 'cable' stopped answering. Traffic continues on the other route."), "the dead route to be reported");

            MultipathStatistics statistics = backend.GetStatistics();

            Assert.False(statistics.Routes[0].Up);
            Assert.True(statistics.Routes[1].Up);

            // It comes back, and without anything being reopened: packets were sent on it all along.
            lock (log) log.Clear();

            a.Dead = false;

            await Wire.UntilAsync(() => Logged("route 'cable' is up"), "the route to be reported up again");

            Assert.Equal(1, a.Opened);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(0, h.Router.Statistics.Blocked);
            Assert.Empty(h.Faults);
        }

        [Fact]
        public async Task A_route_that_is_dead_from_the_start_does_not_stop_the_other_from_working()
        {
            MultipathKey key = MultipathKey.Generate();
            LossyRoute dead = new LossyRoute { Dead = true };

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, dead.AsRoute("dead"), MultipathRoute.Direct()));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            Assert.Equal(new[] { "hello" }, await RepliesAsync(h, 1));

            MultipathStatistics statistics = backend.GetStatistics();

            Assert.False(statistics.Routes[0].Up);
            Assert.True(statistics.Routes[1].Up);
            Assert.Equal(1, statistics.Routes[1].First);
        }

        [Fact]
        public async Task A_route_that_breaks_outright_is_opened_again_while_the_other_carries_on()
        {
            MultipathKey key = MultipathKey.Generate();
            LossyRoute fragile = new LossyRoute();
            List<string> log = new List<string>();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, fragile.AsRoute("proxy"), MultipathRoute.Direct()));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "before");

            Assert.Single(await RepliesAsync(h, 1));

            // The proxy hangs up and for a while refuses to be reached at all.
            fragile.Unpluggable = true;
            fragile.Break("the proxy hung up");

            for (int i = 1; i <= 5; i++) h.Send(server.Port, $"during {i}");

            Assert.Equal(5, (await RepliesAsync(h, 5)).Count);

            await Task.Delay(700); // several attempts to reopen it

            fragile.Unpluggable = false;

            await Wire.UntilAsync(() => fragile.Opened == 2 && backend.GetStatistics().Routes[0].Up, "the route to be reopened and answering");

            lock (log)
            {
                Assert.Contains(log, line => line.Contains("route 'proxy' failed: the proxy hung up Traffic continues on the other route."));

                // Told once that it cannot be opened, not once per attempt.
                Assert.Single(log, line => line.Contains("route 'proxy' could not be opened"));
            }

            Assert.Equal(0, h.Router.Statistics.Blocked);
            Assert.Empty(h.Faults);
        }

        [Fact]
        public async Task When_every_route_is_dead_an_isolated_process_is_blocked_and_recovers_when_one_returns()
        {
            MultipathKey key = MultipathKey.Generate();
            LossyRoute a = new LossyRoute(), b = new LossyRoute();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(new MultipathOptions($"127.0.0.1:{relay.LocalEndPoint.Port}", key, new[] { a.AsRoute("a"), b.AsRoute("b") })
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(400),
                PingInterval = TimeSpan.FromMilliseconds(100),
                RouteTimeout = TimeSpan.FromMilliseconds(300),
                RelayTimeout = TimeSpan.FromMilliseconds(700),
            });
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "before");

            Assert.Single(await RepliesAsync(h, 1));

            a.Dead = b.Dead = true;

            await Wire.UntilAsync(() => h.Logged("has not answered on any route"), "the relay to be declared lost");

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
            }, "the connection to recover over the route that returned", 10000);

            Assert.False(reply!.Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task The_wrong_key_means_no_relay_which_for_an_isolated_process_means_no_traffic()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(MultipathKey.Generate());
            await using MultipathBackend backend = new MultipathBackend(new MultipathOptions($"127.0.0.1:{relay.LocalEndPoint.Port}", MultipathKey.Generate(), new[] { MultipathRoute.Direct(), MultipathRoute.Direct() })
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(300),
            });
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            await Wire.UntilAsync(() => h.Logged("did not answer on any route"), "the failure to be reported");

            Assert.True(h.Logged("a relay stays silent to a key it does not know"));
            Assert.True(relay.Statistics.Unauthenticated > 0);
            Assert.Equal(0, relay.SessionCount);
            Assert.Equal(0, server.Received);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task A_clock_that_is_wrong_is_named_as_the_reason()
        {
            MultipathKey key = MultipathKey.Generate();

            // A relay that tolerates no difference at all stands in for a PC whose clock is off.
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key, options => new MultipathRelayOptions
            {
                Key = options.Key, Listen = options.Listen, AllowPrivateDestinations = true, FirstPort = 1,
                MaxClockDifference = TimeSpan.FromSeconds(-1),
            });
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct()));

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await backend.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.RelayProtocol, error.Error);
            Assert.Contains("clock", error.Message);
        }

        [Fact]
        public async Task A_socks5_proxy_can_be_one_of_the_routes()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct(), MultipathRoute.Parse($"socks5://{proxy.Address}")));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));

            await WarmUpAsync(h, backend, server);

            MultipathStatistics before = backend.GetStatistics();
            long relayDuplicates = relay.Statistics.Duplicates;

            for (int i = 1; i <= 5; i++) h.Send(server.Port, $"packet {i}");

            Assert.Equal(5, (await RepliesAsync(h, 5)).Count);

            await Wire.UntilAsync(() => relay.Statistics.Duplicates == relayDuplicates + 5 && backend.GetStatistics().Duplicates == before.Duplicates + 5,
                "every packet to have travelled both routes, both ways");

            MultipathStatistics after = backend.GetStatistics();

            Assert.Equal(1, proxy.Associations);
            Assert.Equal(6, server.Received);
            Assert.Equal(before.Routes[0].Received + 5, after.Routes[0].Received);
            Assert.Equal(before.Routes[1].Received + 5, after.Routes[1].Received);
            Assert.Contains("socks5://127.0.0.1", backend.Name);
        }

        [Fact]
        public async Task A_network_adapter_can_be_one_of_the_routes_and_a_missing_one_is_explained()
        {
            MultipathKey key = MultipathKey.Generate();
            List<string> log = new List<string>();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);

            // The loopback adapter is the one adapter every machine has; 203.0.113.77 is one no machine has.
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Parse("adapter:127.0.0.1"), MultipathRoute.Adapter(IPAddress.Parse("203.0.113.77"))));
            await using RouterHarness h = new RouterHarness();

            backend.Log += message => { lock (log) log.Add(message); };

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            Assert.Equal(new[] { "hello" }, await RepliesAsync(h, 1));

            MultipathStatistics statistics = backend.GetStatistics();

            Assert.True(statistics.Routes[0].Up);
            Assert.False(statistics.Routes[1].Up);

            lock (log) Assert.Contains(log, line => line.Contains("route 'adapter 203.0.113.77' could not be opened: No connected network adapter has the address 203.0.113.77."));
        }

        [Fact]
        public async Task With_no_route_that_can_be_opened_the_reason_for_each_is_given()
        {
            MultipathKey key = MultipathKey.Generate();

            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, new LossyRoute { Unpluggable = true }.AsRoute("first"), MultipathRoute.Adapter(IPAddress.Parse("203.0.113.77"))));

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await backend.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.RelayUnreachable, error.Error);
            Assert.Contains("first: the test route is unplugged", error.Message);
            Assert.Contains("adapter 203.0.113.77: No connected network adapter", error.Message);
        }

        [Fact]
        public async Task A_relay_that_restarts_is_picked_up_again_without_a_new_connection()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();

            MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            int port = relay.LocalEndPoint.Port;

            try
            {
                await using MultipathBackend backend = new MultipathBackend(new MultipathOptions($"127.0.0.1:{port}", key, new[] { MultipathRoute.Direct(), MultipathRoute.Direct() })
                {
                    PingInterval = TimeSpan.FromMilliseconds(100),
                    RelayTimeout = TimeSpan.FromSeconds(8),
                });
                await using RouterHarness h = new RouterHarness();

                h.Bind();
                h.Router.Assign((int)h.ProcessId, Isolated(backend));

                for (int i = 1; i <= 20; i++) h.Send(server.Port, $"before {i}");

                Assert.Equal(20, (await RepliesAsync(h, 20)).Count);

                relay.Dispose();

                // The relay tells its sessions apart by the second they were opened in.
                await Task.Delay(1100);

                relay = MultipathRelayTests.StartRelay(key, port: port);

                // The new relay numbers its packets from 1 again, which the client has all "seen" already.
                // It must notice that this is a new session at the relay, not twenty duplicates.
                h.Send(server.Port, "after");

                Assert.Equal(new[] { "after" }, await RepliesAsync(h, 1));
                Assert.Equal(0, h.Router.Statistics.Blocked);
                Assert.Equal(0, h.Router.Statistics.PassedThrough);
                Assert.False(h.Logged("has not answered"));
            }
            finally
            {
                relay.Dispose();
            }
        }

        [Fact]
        public async Task Closing_the_clients_socket_ends_the_session_at_the_relay()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct(), MultipathRoute.Direct()));
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(backend));
            h.Send(server.Port, "hello");

            Assert.Single(await RepliesAsync(h, 1));
            Assert.Equal(1, relay.SessionCount);
            Assert.Equal(1, backend.GetStatistics().Sessions);

            h.Close();

            await Wire.UntilAsync(() => relay.SessionCount == 0 && backend.GetStatistics().Sessions == 0, "the session to end on both sides");
        }

        [Fact]
        public async Task The_relay_can_be_measured_like_any_other_before_traffic_is_committed_to_it()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct(), MultipathRoute.Direct()));

            PathMeasurement measurement = await RouteProber.MeasureAsync(backend, Wire.Loopback, server.Port, Encoding.ASCII.GetBytes("connection request"), new ProbeOptions { ProbeInterval = TimeSpan.FromMilliseconds(1) }, default);

            Assert.Null(measurement.Error);
            Assert.Equal(5, measurement.Sent);
            Assert.Equal(5, measurement.Received);
            Assert.Equal(5, server.Received);

            await Wire.UntilAsync(() => backend.GetStatistics().Sessions == 0, "the probe's session to be closed");
        }

        [Fact]
        public async Task Sending_a_packet_over_two_routes_allocates_nothing()
        {
            MultipathKey key = MultipathKey.Generate();

            using UdpEchoServer server = new UdpEchoServer();
            using MultipathRelayServer relay = MultipathRelayTests.StartRelay(key);
            await using MultipathBackend backend = new MultipathBackend(Options(relay, key, MultipathRoute.Direct(), MultipathRoute.Direct()));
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

            MultipathStatistics statistics = backend.GetStatistics();

            // And the packets really went out, twice each, rather than being dropped cheaply.
            Assert.True(statistics.Sent - sentBefore >= 4000, $"only {statistics.Sent - sentBefore} of 5000 packets were sent");
            Assert.All(statistics.Routes, route => Assert.True(route.Sent >= 4000));
        }

        [Fact]
        public void Routes_and_relay_addresses_are_parsed_and_mistakes_explained()
        {
            MultipathKey key = MultipathKey.Generate();
            MultipathRoute[] one = { MultipathRoute.Direct() };

            Assert.Equal("direct", MultipathRoute.Parse(" Direct ").Name);
            Assert.Equal("adapter 192.168.1.20", MultipathRoute.Parse("adapter:192.168.1.20").Name);
            Assert.Equal("socks5://proxy.example:1080", MultipathRoute.Parse("socks5://user:secret@proxy.example:1080").Name);
            Assert.Equal("socks5://proxy.example:1080", MultipathRoute.Parse("socks5:proxy.example:1080").Name);

            Assert.Contains("is not a route", Assert.Throws<FormatException>(() => MultipathRoute.Parse("carrier pigeon")).Message);
            Assert.Contains("adapter:<the adapter's IPv4 address>", Assert.Throws<FormatException>(() => MultipathRoute.Parse("adapter:Wi-Fi")).Message);
            Assert.Contains("not found", Assert.Throws<FormatException>(() => MultipathRoute.Parse(@"wireguard:C:\no\such\tunnel.conf")).Message);
            Assert.Throws<ArgumentException>(() => MultipathRoute.Through(DirectBackend.Instance));

            MultipathOptions named = new MultipathOptions("relay.example", key, one);

            Assert.Equal("relay.example", named.RelayHost);
            Assert.Equal(MultipathRelayServer.DefaultPort, named.RelayPort);
            Assert.Equal(7000, new MultipathOptions("203.0.113.9:7000", key, one).RelayPort);

            Assert.Throws<FormatException>(() => new MultipathOptions("203.0.113.9:port", key, one));
            Assert.Throws<FormatException>(() => new MultipathOptions("", key, one));
            Assert.Throws<ArgumentException>(() => new MultipathOptions("203.0.113.9", key, Array.Empty<MultipathRoute>()));
            Assert.Throws<ArgumentException>(() => new MultipathOptions("203.0.113.9", key, Enumerable.Repeat(MultipathRoute.Direct(), 5)));
        }

        [Fact]
        public void The_name_used_in_logs_shows_the_relay_and_the_routes_but_no_secrets()
        {
            MultipathKey key = MultipathKey.Generate();
            MultipathBackend backend = new MultipathBackend(new MultipathOptions("203.0.113.9:7000", key, new[] { MultipathRoute.Direct(), MultipathRoute.Parse("socks5://user:secret@proxy.example:1080") }));

            Assert.Equal("multipath://203.0.113.9:7000 over direct + socks5://proxy.example:1080", backend.Name);
            Assert.Equal(RouteBackendKind.Multipath, backend.Kind);
            Assert.DoesNotContain("secret", backend.Name);
            Assert.DoesNotContain(key.Export(), backend.Name);
        }

        /// <summary>
        /// The tunnel as a route, at the level of the route itself: a datagram goes in with room in front of it,
        /// crosses the tunnel as a proper packet, and what the far side sends back is handed over where it lies.
        /// </summary>
        [WireGuardFact]
        public async Task A_wireguard_tunnel_carries_a_routes_datagrams_both_ways()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer();

            await using WireGuardBackend backend = new WireGuardBackend(server.ClientOptions());

            RecordingSink sink = new RecordingSink();
            IPEndPoint relay = new IPEndPoint(IPAddress.Parse("10.9.9.9"), 41820);

            using IDatagramPath route = await ((IDatagramPathProvider)backend).OpenPathAsync(relay, 2, sink, default);

            Assert.Equal(Ipv4Udp.Headroom, route.Headroom);

            byte[] buffer = new byte[64];
            byte[] datagram = Encoding.ASCII.GetBytes("a frame for the relay");

            datagram.CopyTo(buffer, 32);

            Assert.True(route.Send(buffer, 32, datagram.Length));

            await Wire.UntilAsync(() => sink.Datagrams.Count == 1, "the far side's answer");

            Assert.Equal((2, "a frame for the relay"), sink.Datagrams.Single());

            // Inside the tunnel it was a well-formed packet from the tunnel's address to the relay.
            Assert.True(server.InnerPackets.TryPeek(out byte[]? inner));
            Assert.True(Ipv4Udp.TryParse(inner, out UdpPacketInfo info));
            Assert.Equal(FakeWireGuardServer.ClientTunnelAddress, info.SourceAddress);
            Assert.Equal(0x0A090909u, info.DestinationAddress);
            Assert.Equal(41820, info.DestinationPort);

            PidRouterTests.AssertChecksumsValid(inner!);
        }

        private sealed class RecordingSink : IDatagramPathSink
        {
            public List<(int Path, string Text)> Datagrams { get; } = new List<(int, string)>();

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                // What the multipath session needs of every route: room for packet headers in front of a frame's payload.
                Assert.True(offset + MultipathFrame.HeaderLength >= Ipv4Udp.Headroom);

                lock (Datagrams) Datagrams.Add((path, Encoding.ASCII.GetString(buffer, offset, length)));
            }

            public void OnPathFaulted(int path, RouterException error) { }
        }
    }
}
