using System;
using System.Linq;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>The table that says whose socket a port is, on its own.</summary>
    public class PortOwnersTests
    {
        private const ushort Port = 51000;

        private static void Report(PortOwners owners, bool ipv6, uint pid, ulong bindEndpoint = 0) => owners.Report(ipv6, Port, pid, bindEndpoint, out _, out _);

        [Fact]
        public void Ipv4_and_ipv6_ports_with_the_same_number_have_separate_owners()
        {
            PortOwners owners = new PortOwners();

            Report(owners, ipv6: false, pid: 100, bindEndpoint: 1);
            owners.Report(true, Port, 200, bindEndpoint: 2, out _, out bool v4Changed);

            Assert.False(v4Changed);
            Assert.Equal(100u, owners.Read(false, Port));
            Assert.Equal(200u, owners.Read(true, Port));

            // Not even a connect or a flow on the IPv6 side touches the IPv4 owner.
            Report(owners, ipv6: true, pid: 300);

            Assert.Equal(100u, owners.Read(false, Port));
        }

        [Fact]
        public void An_ipv6_bind_also_claims_an_unowned_ipv4_port_because_the_socket_may_be_dual_stack()
        {
            PortOwners owners = new PortOwners();

            owners.Report(true, Port, 200, bindEndpoint: 2, out uint previous, out bool v4Changed);

            Assert.True(v4Changed);
            Assert.Equal(PortOwners.NotSeen, previous);
            Assert.Equal(200u, owners.Read(false, Port));

            // Closing that socket releases both halves.
            Assert.True(owners.Closed(true, Port, 200, endpoint: 2, remotePort: 0));
            Assert.Equal(PortOwners.NotSeen, owners.Read(false, Port));
            Assert.Equal(PortOwners.NotSeen, owners.Read(true, Port));
        }

        [Fact]
        public void A_close_releases_the_port_only_when_it_is_the_socket_that_bound_it()
        {
            PortOwners owners = new PortOwners();

            Report(owners, ipv6: false, pid: 100, bindEndpoint: 7);

            Assert.False(owners.Closed(false, Port, 100, endpoint: 8, remotePort: 0));    // some other socket
            Assert.Equal(100u, owners.Read(false, Port));

            Assert.True(owners.Closed(false, Port, 100, endpoint: 7, remotePort: 53000));
            Assert.Equal(PortOwners.NotSeen, owners.Read(false, Port));
        }

        [Fact]
        public void A_close_reported_for_another_process_never_releases_the_owners_port()
        {
            PortOwners owners = new PortOwners();

            Report(owners, ipv6: false, pid: 100, bindEndpoint: 7);

            Assert.False(owners.Closed(false, Port, 999, endpoint: 7, remotePort: 0));
            Assert.False(owners.Closed(false, Port, 999, endpoint: 9, remotePort: 0));
            Assert.Equal(100u, owners.Read(false, Port));
        }

        [Fact]
        public void Without_a_known_bind_only_the_release_of_the_port_itself_counts_as_a_close()
        {
            PortOwners owners = new PortOwners();

            owners.Seed(false, Port, 100); // a socket that was open before the router started

            Assert.False(owners.Closed(false, Port, 100, endpoint: 5, remotePort: 53000));
            Assert.Equal(100u, owners.Read(false, Port));

            Assert.True(owners.Closed(false, Port, 100, endpoint: 5, remotePort: 0));
            Assert.Equal(PortOwners.NotSeen, owners.Read(false, Port));
        }

        [Fact]
        public void Seeding_never_overrides_what_the_driver_reported()
        {
            PortOwners owners = new PortOwners();

            Report(owners, ipv6: false, pid: 100, bindEndpoint: 1);
            owners.Seed(false, Port, 200);
            owners.Seed(true, Port, 300);

            Assert.Equal(100u, owners.Read(false, Port));
            Assert.Equal(300u, owners.Read(true, Port));
        }

        [Fact]
        public void A_process_that_exits_loses_all_its_ports()
        {
            PortOwners owners = new PortOwners();

            Report(owners, ipv6: false, pid: 100, bindEndpoint: 1);
            owners.Report(true, 52000, 100, 2, out _, out _);
            owners.Report(false, 53000, 200, 3, out _, out _);

            owners.Forget(100);

            Assert.Equal(PortOwners.NotSeen, owners.Read(false, Port));
            Assert.Equal(PortOwners.NotSeen, owners.Read(true, 52000));
            Assert.Equal(200u, owners.Read(false, 53000));
        }

        [Fact]
        public async Task Waiting_for_an_owner_lasts_for_the_grace_period_and_ends_when_the_owner_is_reported()
        {
            PortOwners owners = new PortOwners();

            Assert.False(owners.IsWaiting(false, Port));
            Assert.True(owners.WithinGrace(false, Port, graceMs: 60));
            Assert.True(owners.IsWaiting(false, Port));
            Assert.True(owners.WithinGrace(false, Port, graceMs: 60));

            await Task.Delay(120);

            Assert.False(owners.WithinGrace(false, Port, graceMs: 60));
            Assert.True(owners.GiveUp(false, Port));
            Assert.False(owners.GiveUp(false, Port));
            Assert.Equal(PortOwners.NotReported, owners.Read(false, Port));

            // A report replaces "given up" like anything else, and says so, which is how late reports are noticed.
            owners.Report(false, Port, 100, 1, out uint previous, out bool changed);

            Assert.True(changed);
            Assert.Equal(PortOwners.NotReported, previous);
            Assert.False(owners.IsWaiting(false, Port));
        }

        [Fact]
        public void A_grace_period_of_zero_never_holds_anything()
        {
            Assert.False(new PortOwners().WithinGrace(false, Port, graceMs: 0));
        }
    }

    /// <summary>Attribution as the router applies it: the cases where getting it wrong would send traffic down the wrong road.</summary>
    public class OwnershipRoutingTests
    {
        private const uint OtherProcess = 4; // the System process: always there, never ours

        private static RoutePolicy Isolated(FakeSocks5Server proxy) =>
            new RoutePolicy(new Socks5Backend(Socks5Options.Parse(proxy.Address))) { ForceIpIsolation = true };

        private static RouterOptions Options(int graceMs) => new RouterOptions
        {
            Destinations = AddressRanges.Any,
            SeedExistingSockets = false,
            OwnerLookupTimeout = TimeSpan.FromMilliseconds(2),
            OwnerGracePeriod = TimeSpan.FromMilliseconds(graceMs),
            RelayRetryInterval = TimeSpan.FromMilliseconds(100),
        };

        [Fact]
        public async Task Another_processes_ipv6_socket_on_the_same_port_number_does_not_take_an_isolated_socket_off_its_relay()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "one");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);

            // Same number, other address family, other process: an unrelated socket.
            h.Bind(processId: OtherProcess, endpointId: 50, ipv6: true);
            h.Router.HandleEvent(Wire.SocketEvent(RAM.NetRouting.Interop.WinDivertEvent.SocketConnect, OtherProcess, h.ClientPort, 50, ipv6: true));
            h.Send(server.Port, "two");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("two", RouterHarness.Text(reply));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(1, proxy.Associations); // and its relay was not torn down either
        }

        [Fact]
        public async Task A_dual_stack_socket_reported_only_as_ipv6_is_still_routed_for_its_ipv4_traffic()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Bind(ipv6: true);
            h.Send(server.Port, "hello");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task While_someone_is_isolated_packets_from_an_unreported_socket_are_held_back_not_passed()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Options(graceMs: 5000));

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // The client's socket exists, but the driver's report about it has not been read yet.
            for (int i = 0; i < 3; i++) h.Send(server.Port, "too early");

            await Wire.UntilAsync(() => h.Router.Statistics.AwaitingOwner == 3, "the early packets to be held back");

            Assert.Equal(0, h.Divert.Network.SendCount);
            Assert.Equal(0, server.Received);

            // The report arrives. The client's retry is routed, and nothing ever went out directly.
            h.Bind();
            h.Send(server.Port, "retry");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("retry", RouterHarness.Text(reply));
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
            Assert.Equal(0, h.Router.Statistics.LateOwner);
        }

        [Fact]
        public async Task A_socket_nobody_ever_reports_is_let_through_after_the_grace_period_and_a_late_report_is_flagged()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Options(graceMs: 80));

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));
            h.Send(server.Port, "held");

            await Wire.UntilAsync(() => h.Router.Statistics.AwaitingOwner == 1, "the first packet to be held back");
            await Task.Delay(150);

            // Some other program's socket that simply predates the router must not be cut off for ever.
            h.Send(server.Port, "passes");

            SentPacket passed = await h.Divert.Network.NextSentAsync();

            Assert.True(passed.Address.Outbound);
            Assert.Equal("passes", RouterHarness.Text(passed));
            Assert.Equal(1, h.Router.Statistics.UnknownOwner);

            // If it turns out to have been the isolated process after all, that is said out loud, and it is routed from then on.
            h.Bind();

            Assert.Equal(1, h.Router.Statistics.LateOwner);
            Assert.True(h.Logged("reported after its first packets"));

            h.Send(server.Port, "routed");

            Assert.False((await h.Divert.Network.NextSentAsync()).Address.Outbound);
        }

        [Fact]
        public async Task Without_any_isolated_process_an_unreported_socket_is_not_held_back()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Options(graceMs: 5000));

            h.Router.Assign((int)h.ProcessId, new RoutePolicy(new Socks5Backend(Socks5Options.Parse(proxy.Address))));
            h.Send(50123, "unknown socket");

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.AwaitingOwner);
        }

        [Fact]
        public async Task A_closed_sockets_port_is_forgotten_so_its_next_user_never_inherits_the_route()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxyA = new FakeSocks5Server();
            using FakeSocks5Server proxyB = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Options(graceMs: 5000));

            // Two isolated "accounts", each with its own proxy.
            h.Router.Assign((int)h.ProcessId, Isolated(proxyA));
            h.Router.Assign((int)OtherProcess, Isolated(proxyB));

            h.Bind();
            h.Send(server.Port, "account A");

            Assert.Equal("account A", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));

            // A closes its socket; B gets the same port number, and B's first packet beats the report about it.
            h.Close();
            h.Send(server.Port, "account B, early");

            await Wire.UntilAsync(() => h.Router.Statistics.AwaitingOwner == 1, "B's early packet to be held back");

            Assert.Equal(1, server.Received);           // it did not go out through A's proxy
            Assert.Equal(0, proxyB.Associations);

            h.Bind(processId: OtherProcess, endpointId: 2);
            h.Send(server.Port, "account B");

            Assert.Equal("account B", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));

            // What the server saw: A's packet from A's proxy, B's from B's. Never crossed, never direct.
            Assert.Contains(server.Senders[0].Port, proxyA.OutboundPorts);
            Assert.Contains(server.Senders[1].Port, proxyB.OutboundPorts);
            Assert.Equal(2, server.Received);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task Giving_a_process_a_new_policy_moves_its_next_connection_to_the_new_relay()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxyA = new FakeSocks5Server();
            using FakeSocks5Server proxyB = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxyA));
            h.Send(server.Port, "first");

            await h.Divert.Network.NextSentAsync();

            h.Router.Assign((int)h.ProcessId, Isolated(proxyB));
            h.Send(server.Port, "second");

            Assert.Equal("second", RouterHarness.Text(await h.Divert.Network.NextSentAsync()));
            Assert.Contains(server.Senders.Last().Port, proxyB.OutboundPorts);
            Assert.Single(h.Router.AssignedProcesses);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task A_relay_that_dies_the_moment_it_is_set_up_does_not_leave_the_connection_stuck()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { DropAfterAssociate = true };
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // The proxy accepts and hangs up, over and over. Whatever the timing, nothing may leak and nothing may wedge.
            for (int i = 0; i < 10; i++)
            {
                h.Send(server.Port, "into the void");

                await Task.Delay(40);
            }

            Assert.True(proxy.Associations >= 1);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);

            // The proxy behaves again: the same connection recovers by itself.
            proxy.DropAfterAssociate = false;

            SentPacket? reply = null;

            await Wire.UntilAsync(() =>
            {
                h.Send(server.Port, "back");

                // Earlier packets may still be echoed first; wait for one sent after the proxy recovered.
                while ((reply = h.Divert.Network.TryNextSentAsync(150).GetAwaiter().GetResult()) != null)
                    if (RouterHarness.Text(reply) == "back") return true;

                return false;
            }, "the connection to recover", 10000);

            Assert.False(reply!.Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }
    }
}
