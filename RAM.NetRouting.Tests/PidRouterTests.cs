using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>
    /// The router end to end, minus the driver: captured packets in, and what comes out towards Windows, the proxy
    /// and the game server.
    /// </summary>
    public class PidRouterTests
    {
        private static RoutePolicy Isolated(FakeSocks5Server proxy) =>
            new RoutePolicy(new Socks5Backend(Socks5Options.Parse(proxy.Address))) { ForceIpIsolation = true };

        private static RoutePolicy Auto(FakeSocks5Server proxy) =>
            new RoutePolicy(new Socks5Backend(Socks5Options.Parse(proxy.Address)));

        // ---- traffic that is none of the router's business ------------------------------------------------------

        [Fact]
        public async Task A_process_without_a_route_is_passed_through_untouched()
        {
            await using RouterHarness h = new RouterHarness();

            h.Bind();

            byte[] original = Wire.Udp(Wire.ClientAddress, h.ClientPort, Wire.Loopback, 50123, Encoding.ASCII.GetBytes("hello"));

            h.Divert.Network.Capture(original, Wire.Outbound());

            SentPacket sent = await h.Divert.Network.NextSentAsync();

            Assert.Equal(original, sent.Data);
            Assert.True(sent.Address.Outbound);

            await Wire.UntilAsync(() => h.Router.Statistics.PassedThrough == 1, "the packet to be counted");

            Assert.Equal(0, h.Router.Statistics.Relayed);
        }

        [Fact]
        public async Task A_process_assigned_the_direct_route_is_passed_through()
        {
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, RoutePolicy.Direct);
            h.Send(50123, "direct");

            Assert.Equal("direct", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));
            Assert.Empty(h.Decisions);
        }

        [Fact]
        public async Task Another_processes_socket_on_a_routed_machine_is_left_alone()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Bind(processId: 4); // the System process: exists, and is not ours
            h.Send(50123, "someone else");

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, proxy.Associations);
        }

        [Fact]
        public async Task The_routers_own_relay_sockets_are_never_captured_into_a_relay()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            await using IProbeChannel own = await DirectBackend.Instance.OpenProbeChannelAsync(Wire.Loopback, 50123, default);

            ushort ownPort = Enumerable.Range(49152, 16384).Select(p => (ushort)p).First(OwnSockets.Contains);

            // Even if the driver claimed the port for the routed process, a socket of ours goes straight through.
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Bind(port: ownPort);
            h.Send(50123, "relay traffic", fromPort: ownPort);

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, proxy.Associations);
        }

        // ---- forced isolation ------------------------------------------------------------------------------------

        [Fact]
        public async Task An_isolated_process_reaches_the_server_through_its_proxy_and_gets_the_reply_injected()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "join request");

            SentPacket reply = await h.Divert.Network.NextSentAsync();
            UdpPacketInfo info = reply.Info;

            // The client sees a packet from the game server, addressed to the socket it sent from...
            Assert.Equal("join request", RouterHarness.Text(reply));
            Assert.Equal(Wire.Loopback, info.SourceAddress);
            Assert.Equal(server.Port, info.SourcePort);
            Assert.Equal(Wire.ClientAddress, info.DestinationAddress);
            Assert.Equal(h.ClientPort, info.DestinationPort);

            // ...arriving on the adapter its own packets left through, with checksums Windows will accept.
            Assert.False(reply.Address.Outbound);
            Assert.Equal(Wire.InterfaceIndex, reply.Address.IfIdx);
            Assert.True(reply.Address.IPChecksum && reply.Address.UDPChecksum);
            AssertChecksumsValid(reply.Data);

            // The server never saw the client: every datagram came from the proxy.
            Assert.All(server.Senders, sender => Assert.Contains(sender.Port, proxy.OutboundPorts));

            // Nothing was probed and nothing went out directly.
            FlowDecision decision = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Relay, decision.Route);
            Assert.Null(decision.Probe);
            Assert.Equal(1, server.Received);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);

            await Wire.UntilAsync(() => h.Router.Statistics.Injected == 1, "the reply to be counted");
        }

        [Fact]
        public async Task Packets_sent_while_the_relay_is_connecting_are_held_and_delivered_in_order()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            string[] sent = { "one", "two", "three", "four", "five" };

            foreach (string text in sent) h.Send(server.Port, text);

            string[] echoed = new string[sent.Length];

            for (int i = 0; i < echoed.Length; i++) echoed[i] = RouterHarness.Text(await h.Divert.Network.NextSentAsync());

            Assert.Equal(sent, echoed);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.True(h.Router.Statistics.Held >= 1);
        }

        [Fact]
        public async Task An_isolated_process_is_blocked_not_leaked_while_its_proxy_is_down_and_resumes_when_it_is_back()
        {
            using UdpEchoServer server = new UdpEchoServer();

            int proxyPort;

            using (FakeSocks5Server gone = new FakeSocks5Server()) proxyPort = gone.Port;

            RouterOptions options = new RouterOptions { SeedExistingSockets = false, RelayRetryInterval = TimeSpan.FromMilliseconds(500) };

            await using RouterHarness h = new RouterHarness(options);

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(new Socks5Backend(new Socks5Options("127.0.0.1", proxyPort) { ConnectTimeout = TimeSpan.FromSeconds(1) })) { ForceIpIsolation = true });
            h.Send(server.Port, "first");

            FlowDecision blocked = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Blocked, blocked.Route);
            Assert.Equal(RouterError.RelayUnreachable, blocked.Error!.Error);

            // Keep sending, as a client retrying its connection does. Nothing may reach Windows or the server.
            for (int i = 0; i < 3; i++) h.Send(server.Port, "retry");

            await Wire.UntilAsync(() => h.Router.Statistics.Blocked >= 3, "the retries to be blocked");

            Assert.Equal(0, h.Divert.Network.SendCount);
            Assert.Equal(0, server.Received);
            Assert.True(h.Logged("blocked"));

            // The proxy comes back on the same port. The next packets bring the relay up again by themselves.
            using FakeSocks5Server back = new FakeSocks5Server(proxyPort);

            SentPacket? reply = null;

            await Wire.UntilAsync(() =>
            {
                h.Send(server.Port, "again");

                reply = h.Divert.Network.TryNextSentAsync(150).GetAwaiter().GetResult();

                return reply != null;
            }, "traffic to resume through the proxy", 10000);

            Assert.Equal("again", RouterHarness.Text(reply!));
            Assert.False(reply!.Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task Losing_the_proxy_mid_session_blocks_an_isolated_process_instead_of_exposing_it()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "before");

            Assert.Equal("before", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));

            proxy.DropClients();

            await Wire.UntilAsync(() => h.Logged("blocked until the relay is back"), "the router to notice the proxy is gone");

            long passedBefore = h.Router.Statistics.PassedThrough;

            h.Send(server.Port, "after");

            await Wire.UntilAsync(() => h.Router.Statistics.Blocked >= 1, "the packet to be blocked");

            Assert.Equal(passedBefore, h.Router.Statistics.PassedThrough);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task Ipv6_game_traffic_of_an_isolated_process_is_dropped_so_it_cannot_bypass_the_relay()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();

            // Without a route IPv6 is none of the router's business.
            h.Divert.Network.Capture(Wire.UdpV6(h.ClientPort, 50123), Wire.Outbound(ipv6: true));

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.IPv6);

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Divert.Network.Capture(Wire.UdpV6(h.ClientPort, 50123), Wire.Outbound(ipv6: true));

            await Wire.UntilAsync(() => h.Router.Statistics.Ipv6Blocked == 1, "the IPv6 packet to be dropped");

            Assert.Equal(1, h.Divert.Network.SendCount);
        }

        // ---- automatic choice between ISP and relay ------------------------------------------------------------

        [Fact]
        public async Task When_the_isp_route_is_faster_the_relay_is_bypassed_and_held_packets_go_out_directly()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { ReplyDelay = TimeSpan.FromMilliseconds(40) };
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Auto(proxy));

            foreach (string text in new[] { "one", "two", "three" }) h.Send(server.Port, text);

            FlowDecision decision = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Direct, decision.Route);
            Assert.Equal(RouteReason.DirectIsBetter, decision.Probe!.Reason);
            Assert.Equal(0, decision.Probe.Direct.LossPercent);
            Assert.Equal(5, decision.Probe.Direct.Received);
            Assert.True(decision.Probe.Relay.AverageRttMs > decision.Probe.Direct.AverageRttMs);

            // The three packets come back out exactly as they went in, in order, on the outbound path.
            for (int i = 0; i < 3; i++)
            {
                SentPacket passed = await h.Divert.Network.NextSentAsync();

                Assert.True(passed.Address.Outbound);
                Assert.Equal(new[] { "one", "two", "three" }[i], RouterHarness.Text(passed));
                Assert.Equal(Wire.ClientAddress, passed.Info.SourceAddress);
            }

            Assert.Equal(0, h.Router.Statistics.Relayed);
        }

        [Fact]
        public async Task When_only_the_relay_gets_an_answer_the_relay_is_used()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            // The server ignores everyone but the proxy: the ISP route "loses" every probe.
            server.ShouldReply = sender => proxy.OutboundPorts.Contains(sender.Port);

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Auto(proxy));
            h.Send(server.Port, "hello");

            FlowDecision decision = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Relay, decision.Route);
            Assert.Equal(RouteReason.DirectUnresponsive, decision.Probe!.Reason);
            Assert.Equal(100, decision.Probe.Direct.LossPercent);

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("hello", RouterHarness.Text(reply));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task A_proxy_that_cannot_relay_udp_leaves_a_non_isolated_process_on_its_isp_and_says_why()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { UdpSupported = false };
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Auto(proxy));
            h.Send(server.Port, "hello");

            FlowDecision decision = await h.NextDecisionAsync();

            Assert.Equal(FlowRoute.Direct, decision.Route);
            Assert.Equal(RouteReason.RelayUnavailable, decision.Probe!.Reason);
            Assert.Equal(RouterError.RelayUdpUnsupported, decision.Error!.Error);
            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
        }

        [Fact]
        public async Task A_second_connection_to_the_same_server_reuses_the_measurement()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { ReplyDelay = TimeSpan.FromMilliseconds(30) };
            await using RouterHarness h = new RouterHarness();

            RoutePolicy policy = Auto(proxy);
            ushort secondPort = (ushort)(h.ClientPort + 1);

            h.Bind();
            h.Bind(port: secondPort, endpointId: 2);
            h.Router.Assign((int)h.ProcessId, policy);

            h.Send(server.Port, "first");

            Assert.False((await h.NextDecisionAsync()).FromCache);

            int probesSeen = server.Received;

            h.Send(server.Port, "second", fromPort: secondPort);

            FlowDecision second = await h.NextDecisionAsync();

            Assert.True(second.FromCache);
            Assert.Equal(FlowRoute.Direct, second.Route);
            Assert.Equal(probesSeen, server.Received); // no new probes reached the server
        }

        [Fact]
        public async Task Losing_the_proxy_mid_session_moves_a_non_isolated_process_back_to_its_isp()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            server.ShouldReply = sender => proxy.OutboundPorts.Contains(sender.Port);

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Auto(proxy));
            h.Send(server.Port, "via relay");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);

            proxy.DropClients();

            await Wire.UntilAsync(() => h.Logged("continues on the normal route"), "the router to notice the proxy is gone");

            h.Send(server.Port, "via isp");

            SentPacket passed = await h.Divert.Network.NextSentAsync();

            Assert.True(passed.Address.Outbound);
            Assert.Equal("via isp", RouterHarness.Text(passed));
        }

        // ---- who owns a socket -----------------------------------------------------------------------------------

        [Fact]
        public async Task Ownership_reported_through_the_event_handles_routes_the_very_first_packet()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // This time through the socket-layer handle and its thread, as in production.
            h.Divert.SocketEvents.Raise(Wire.SocketEvent(WinDivertEvent.SocketBind, h.ProcessId, h.ClientPort));

            await Wire.UntilAsync(() => h.Divert.SocketEvents.Delivered == 1, "the bind event to be read");
            await Task.Delay(20);

            h.Send(server.Port, "first packet");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(0, h.Router.Statistics.UnknownOwner);
        }

        [Fact]
        public async Task A_flow_event_alone_is_enough_to_attribute_a_socket()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Router.HandleEvent(Wire.SocketEvent(WinDivertEvent.FlowEstablished, h.ProcessId, h.ClientPort, remote: Wire.Loopback, remotePort: server.Port));
            h.Send(server.Port, "hello");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);
        }

        [Fact]
        public async Task A_socket_reported_too_late_passes_its_first_packet_and_is_routed_from_then_on()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "early"); // no bind event yet

            SentPacket early = await h.Divert.Network.NextSentAsync();

            Assert.True(early.Address.Outbound);
            Assert.Equal(1, h.Router.Statistics.UnknownOwner);

            h.Bind();

            Assert.Equal(1, h.Router.Statistics.LateOwner);
            Assert.True(h.Logged("reported after its first packets"));

            h.Send(server.Port, "routed");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("routed", RouterHarness.Text(reply));
        }

        [Fact]
        public async Task A_port_taken_over_by_another_process_stops_being_routed()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "mine");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);

            h.Close();
            h.Bind(processId: 4, endpointId: 9);
            h.Send(server.Port, "theirs");

            SentPacket passed = await h.Divert.Network.NextSentAsync();

            Assert.True(passed.Address.Outbound);
            Assert.Equal("theirs", RouterHarness.Text(passed));
        }

        [Fact]
        public async Task A_close_of_the_socket_does_not_forget_who_owned_the_port()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "one");

            await h.Divert.Network.NextSentAsync();

            // The relay goes with the socket, but a packet that still shows up from that port is the routed
            // process's until another process binds it. It must take the relay, never the ISP.
            h.Close();
            h.Send(server.Port, "two");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("two", RouterHarness.Text(reply));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(2, proxy.Associations);
        }

        [Fact]
        public async Task Unassigning_a_process_puts_it_back_on_the_normal_route()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "relayed");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Contains((int)h.ProcessId, h.Router.AssignedProcesses);

            Assert.True(h.Router.Unassign((int)h.ProcessId));
            Assert.False(h.Router.Unassign((int)h.ProcessId));

            h.Send(server.Port, "direct");

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Empty(h.Router.AssignedProcesses);
        }

        // ---- lifecycle and failures ----------------------------------------------------------------------------

        [Fact]
        public void The_capture_filter_is_outbound_udp_to_the_game_ports_only()
        {
            RouterOptions options = new RouterOptions();

            Assert.Equal("outbound and !loopback and udp and udp.DstPort >= 49152 and udp.DstPort <= 65535", options.NetworkFilter);
            Assert.DoesNotContain("tcp", options.NetworkFilter);
        }

        [Fact]
        public async Task A_driver_that_cannot_be_opened_is_reported_with_its_reason_and_leaves_nothing_running()
        {
            await using RouterHarness h = new RouterHarness(start: false);

            h.Divert.OpenFailure = WinDivertFactory.DescribeOpenFailure(5, WinDivertLayer.Network, "x");

            RouterException error = Assert.Throws<RouterException>(() => h.Router.Start());

            Assert.Equal(RouterError.NotElevated, error.Error);
            Assert.Contains("administrator", error.Message);
            Assert.False(h.Router.IsRunning);
            Assert.Throws<InvalidOperationException>(() => h.Router.Start());
        }

        [Fact]
        public async Task Assigning_needs_a_running_router_and_a_process_that_exists()
        {
            await using RouterHarness stopped = new RouterHarness(start: false);

            Assert.Equal(RouterError.NotRunning, Assert.Throws<RouterException>(() => stopped.Router.Assign(Environment.ProcessId, RoutePolicy.Direct)).Error);

            await using RouterHarness h = new RouterHarness();

            Assert.Equal(RouterError.ProcessNotFound, Assert.Throws<RouterException>(() => h.Router.Assign(int.MaxValue - 7, RoutePolicy.Direct)).Error);
        }

        [Fact]
        public async Task A_few_failed_receives_are_survived_but_a_dead_handle_stops_the_router_and_reports_it()
        {
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Divert.Network.FailReceive(DivertReceiveStatus.Error, 3);
            h.Divert.Network.FailReceive(DivertReceiveStatus.Truncated);
            h.Send(50123, "still alive");

            Assert.Equal("still alive", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));
            Assert.True(h.Router.IsRunning);
            Assert.Equal(3, h.Router.Statistics.ReceiveErrors);
            Assert.Equal(1, h.Router.Statistics.Truncated);

            h.Divert.Network.FailReceive(DivertReceiveStatus.Error, 32);

            await Wire.UntilAsync(() => !h.Faults.IsEmpty, "the fault to be reported");

            Assert.False(h.Router.IsRunning);
            Assert.True(h.Faults.TryPeek(out RouterException? fault));
            Assert.Equal(RouterError.DriverFailure, fault!.Error);
            Assert.True(h.Divert.Network.IsDisposed);
        }

        [Fact]
        public async Task Stopping_closes_the_handles_and_the_relays()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();

            static int OwnPorts() => Enumerable.Range(0, 65536).Count(port => OwnSockets.Contains((ushort)port));

            int before = OwnPorts();

            RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "x");

            await h.Divert.Network.NextSentAsync();

            Assert.Equal(before + 1, OwnPorts()); // the relay's UDP socket

            await h.DisposeAsync();

            Assert.False(h.Router.IsRunning);
            Assert.True(h.Divert.Network.IsShutdown && h.Divert.Network.IsDisposed);
            Assert.Equal(before, OwnPorts());
            Assert.True(h.Logged("stopped"));
        }

        // ---- the hot path ----------------------------------------------------------------------------------------

        [Fact]
        public async Task Forwarding_a_packet_allocates_nothing_on_the_direct_and_on_the_relay_path()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            ushort otherPort = (ushort)(h.ClientPort + 1);

            h.Bind();                                   // the routed socket
            h.Bind(port: otherPort, processId: 4);      // somebody else's
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // Bring the relay up through the normal path first, then stop recording what the router sends.
            h.Send(server.Port, "warm up");

            await h.Divert.Network.NextSentAsync();

            h.Divert.Network.RecordSends = false;

            byte[] relayed = Wire.Udp(Wire.ClientAddress, h.ClientPort, Wire.Loopback, server.Port, new byte[1200]);
            byte[] passed = Wire.Udp(Wire.ClientAddress, otherPort, Wire.Loopback, server.Port, new byte[1200]);
            byte[] work = new byte[relayed.Length];

            long Measure(byte[] template, int count)
            {
                WinDivertAddress address = Wire.Outbound();
                long before = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 0; i < count; i++)
                {
                    // The relay overwrites the headers of the packet it is given, as it may; start from a fresh copy.
                    template.CopyTo(work, 0);

                    h.Router.ProcessCaptured(work, ref address);
                }

                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            // Let the JIT finish with both paths before counting.
            Measure(relayed, 2000);
            Measure(passed, 2000);

            long relayedBefore = h.Router.Statistics.Relayed;

            Assert.Equal(0, Measure(passed, 5000));
            Assert.Equal(0, Measure(relayed, 5000));

            // And they really went where they should have, rather than being dropped cheaply.
            Assert.True(h.Router.Statistics.Relayed - relayedBefore >= 4000, $"only {h.Router.Statistics.Relayed - relayedBefore} of 5000 packets were relayed");
        }

        /// <summary>Checks both checksums the way a receiver does: summing everything, checksum included, gives all ones.</summary>
        internal static void AssertChecksumsValid(byte[] packet)
        {
            static uint Sum(ReadOnlySpan<byte> data, uint sum)
            {
                for (int i = 0; i + 1 < data.Length; i += 2) sum += (uint)((data[i] << 8) | data[i + 1]);

                if ((data.Length & 1) != 0) sum += (uint)(data[data.Length - 1] << 8);

                return sum;
            }

            static ushort Fold(uint sum)
            {
                while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);

                return (ushort)sum;
            }

            Assert.Equal(0xFFFF, Fold(Sum(packet.AsSpan(0, 20), 0)));

            ReadOnlySpan<byte> udp = packet.AsSpan(20);
            uint pseudo = Sum(packet.AsSpan(12, 8), 0) + 17 + (uint)udp.Length;

            Assert.Equal(0xFFFF, Fold(Sum(udp, pseudo)));
            Assert.False(udp[6] == 0 && udp[7] == 0, "a UDP checksum of zero means 'none'");
        }
    }
}
