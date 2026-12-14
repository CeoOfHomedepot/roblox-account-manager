using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>What the router takes an interest in at all: Roblox's addresses, game ports, Roblox's processes.</summary>
    public class AddressRangesTests
    {
        private static uint Ip(string text) => Ipv4Udp.ToUInt32(System.Net.IPAddress.Parse(text));

        [Fact]
        public void The_built_in_list_is_robloxs_networks_and_nothing_wide()
        {
            AddressRanges roblox = AddressRanges.Roblox;

            Assert.False(roblox.IsAny);
            Assert.True(roblox.Contains(Ip("128.116.0.1")));
            Assert.True(roblox.Contains(Ip("128.116.127.254")));
            Assert.False(roblox.Contains(Ip("128.116.128.1")));
            Assert.False(roblox.Contains(Ip("8.8.8.8")));
            Assert.False(roblox.Contains(Ip("127.0.0.1")));
            Assert.False(roblox.Contains(Ip("192.168.1.1")));

            // Nothing in it is wider than a /16: a typo in the list must not turn the router loose on the internet.
            Assert.All(roblox.Ranges, range => Assert.True(range.Last - range.First < 65536, $"{Ipv4Udp.ToIPAddress(range.First)} is too wide"));
        }

        [Fact]
        public void Networks_that_overlap_or_touch_become_one_range()
        {
            AddressRanges ranges = AddressRanges.Parse("10.0.1.0/24\n10.0.0.0/24  # touches the one above\n10.0.0.128/25\n\n192.0.2.7\n");

            Assert.Equal(new[] { (Ip("10.0.0.0"), Ip("10.0.1.255")), (Ip("192.0.2.7"), Ip("192.0.2.7")) }, ranges.Ranges);
            Assert.True(ranges.Contains(Ip("10.0.1.255")));
            Assert.False(ranges.Contains(Ip("10.0.2.0")));
            Assert.True(ranges.Contains(Ip("192.0.2.7")));
            Assert.False(ranges.Contains(Ip("192.0.2.8")));
        }

        [Fact]
        public void Any_means_no_restriction_and_a_bad_list_is_explained()
        {
            Assert.True(AddressRanges.Any.IsAny);
            Assert.True(AddressRanges.Any.Contains(0));
            Assert.True(AddressRanges.Any.Contains(uint.MaxValue));

            Assert.Contains("line 2", Assert.Throws<FormatException>(() => AddressRanges.Parse("10.0.0.0/8\nroblox.com/24")).Message);
            Assert.Contains("empty", Assert.Throws<FormatException>(() => AddressRanges.Parse("# nothing\n")).Message);
            Assert.Throws<FormatException>(() => AddressRanges.Parse("10.0.0.0/33"));
        }
    }

    /// <summary>
    /// The capture filter, judged by WinDivert's own code. The driver cannot be loaded in a test, but its filter
    /// evaluator is plain code in WinDivert.dll: these are the answers the driver itself would give.
    /// </summary>
    public class CaptureFilterTests
    {
        private static readonly string Filter = new RouterOptions().NetworkFilter;

        private static uint Ip(string text) => Ipv4Udp.ToUInt32(System.Net.IPAddress.Parse(text));

        private static bool Captured(string destination, ushort port, Action<byte[]>? change = null, Func<WinDivertAddress, WinDivertAddress>? address = null)
        {
            byte[] packet = Wire.Udp(Wire.ClientAddress, 51000, Ip(destination), port, new byte[] { 1, 2, 3, 4 });

            change?.Invoke(packet);

            WinDivertAddress where = Wire.Outbound();

            return WinDivertFactory.WouldCapture(Filter, packet, address == null ? where : address(where));
        }

        [Fact]
        public void The_default_filter_names_robloxs_networks_and_the_driver_accepts_it()
        {
            Assert.StartsWith("outbound and !loopback and udp and udp.DstPort >= 49152 and udp.DstPort <= 65535 and (ipv6 or ", Filter);
            Assert.Contains("(ip.DstAddr >= 128.116.0.0 and ip.DstAddr <= 128.116.127.255)", Filter);
            Assert.DoesNotContain("tcp", Filter);

            Assert.Null(WinDivertFactory.ValidateFilter(Filter, WinDivertLayer.Network));
        }

        [Theory]
        [InlineData("128.116.1.2", 55000, true)]      // a Roblox game server
        [InlineData("128.116.127.255", 49152, true)]  // the edges of the range and of the ports
        [InlineData("128.116.1.2", 65535, true)]
        [InlineData("128.116.1.2", 49151, false)]     // Roblox, but not a game port
        [InlineData("128.116.1.2", 443, false)]
        [InlineData("128.116.128.1", 55000, false)]   // just outside Roblox's network
        [InlineData("8.8.8.8", 55000, false)]         // somebody else's server on a high port
        [InlineData("192.168.1.20", 55000, false)]    // a device at home
        [InlineData("162.159.130.234", 50000, false)] // another program's voice chat, say
        public void Only_udp_to_game_ports_at_robloxs_addresses_is_captured(string destination, int port, bool expected)
        {
            Assert.Equal(expected, Captured(destination, (ushort)port));
        }

        [Fact]
        public void Tcp_inbound_and_loopback_traffic_is_never_captured_even_to_a_roblox_address()
        {
            Assert.True(Captured("128.116.1.2", 55000));

            // The same packet as TCP (protocol 6): asset downloads and API calls are not this router's business.
            Assert.False(Captured("128.116.1.2", 55000, packet => packet[9] = 6));

            Assert.False(Captured("128.116.1.2", 55000, address: where => { where.Outbound = false; return where; }));
            Assert.False(Captured("128.116.1.2", 55000, address: where => { where.Loopback = true; return where; }));
        }

        [Fact]
        public void Ipv6_game_traffic_is_still_captured_so_that_an_isolated_process_cannot_leak_through_it()
        {
            Assert.True(WinDivertFactory.WouldCapture(Filter, Wire.UdpV6(51000, 55000), Wire.Outbound(ipv6: true)));
            Assert.False(WinDivertFactory.WouldCapture(Filter, Wire.UdpV6(51000, 443), Wire.Outbound(ipv6: true)));
        }
    }

    public class CaptureScopeTests
    {
        private static RoutePolicy Isolated(FakeSocks5Server proxy) =>
            new RoutePolicy(new Socks5Backend(Socks5Options.Parse(proxy.Address))) { ForceIpIsolation = true };

        // "Roblox" for these tests is loopback, where their game server is; TEST-NET stands in for everywhere else.
        private const uint Elsewhere = 0xC0000201; // 192.0.2.1

        private static RouterOptions Scoped(int graceMs = 250) => new RouterOptions
        {
            Destinations = AddressRanges.Parse("127.0.0.0/8"),
            SeedExistingSockets = false,
            OwnerLookupTimeout = TimeSpan.FromMilliseconds(2),
            OwnerGracePeriod = TimeSpan.FromMilliseconds(graceMs),
        };

        [Fact]
        public async Task A_routed_process_is_only_routed_towards_the_addresses_that_count()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Scoped());

            h.Bind();
            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // The same socket of the same isolated process, talking to something that is not a game server:
            // out it goes, untouched and at once.
            h.Send(55000, "to somewhere else", destination: Elsewhere);

            SentPacket passed = await h.Divert.Network.NextSentAsync();

            Assert.True(passed.Address.Outbound);
            Assert.Equal("to somewhere else", RouterHarness.Text(passed));
            Assert.Equal(Elsewhere, passed.Info.DestinationAddress);
            Assert.Equal(0, proxy.Associations);

            // And to the game server: through the relay.
            h.Send(server.Port, "to the game");

            SentPacket reply = await h.Divert.Network.NextSentAsync();

            Assert.False(reply.Address.Outbound);
            Assert.Equal("to the game", RouterHarness.Text(reply));
            Assert.Equal(1, h.Router.Statistics.PassedThrough);
        }

        [Fact]
        public async Task Other_programs_traffic_to_other_addresses_is_never_held_back_while_someone_is_isolated()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness(Scoped(graceMs: 5000));

            h.Router.Assign((int)h.ProcessId, Isolated(proxy));

            // A socket nobody has reported yet. Towards a game address it would wait for the driver's report;
            // towards anything else it is none of the router's business.
            h.Send(55000, "someone's voice chat", destination: Elsewhere);

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.Equal(0, h.Router.Statistics.AwaitingOwner);

            h.Send(55000, "an unreported socket, towards a game address");

            await Wire.UntilAsync(() => h.Router.Statistics.AwaitingOwner == 1, "the packet to be held back");
        }

        [Fact]
        public async Task A_process_is_routed_by_its_name_whether_it_is_running_already_or_starts_later()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            RoutePolicy policy = Isolated(proxy);

            // Running already: this test's own process.
            using Process self = Process.GetCurrentProcess();

            h.Router.AssignByName(self.ProcessName + ".exe", policy);

            Assert.Contains((int)h.ProcessId, h.Router.AssignedProcesses);

            // Started later: it is picked up when the driver reports its first socket, before it has sent anything.
            h.Router.AssignByName("PING", policy);

            using Process later = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;

            try
            {
                Assert.DoesNotContain(later.Id, h.Router.AssignedProcesses);

                ushort port = (ushort)(h.ClientPort + 1);

                h.Bind(port: port, processId: (uint)later.Id, endpointId: 9);

                Assert.Contains(later.Id, h.Router.AssignedProcesses);

                h.Send(server.Port, "first packet", fromPort: port);

                SentPacket reply = await h.Divert.Network.NextSentAsync();

                Assert.False(reply.Address.Outbound);
                Assert.Equal("first packet", RouterHarness.Text(reply));
                Assert.Equal(0, h.Router.Statistics.PassedThrough);
            }
            finally
            {
                try { later.Kill(); }
                catch (InvalidOperationException) { }
            }
        }

        [Fact]
        public async Task A_name_rule_touches_no_other_process_and_can_be_taken_back()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            await using RouterHarness h = new RouterHarness();

            h.Router.AssignByName("RobloxPlayerBeta", Isolated(proxy));

            // This test's process is not called that: its sockets stay unrouted.
            h.Bind();
            h.Send(50123, "not roblox");

            Assert.True((await h.Divert.Network.NextSentAsync()).Address.Outbound);
            Assert.DoesNotContain((int)h.ProcessId, h.Router.AssignedProcesses);

            using Process self = Process.GetCurrentProcess();

            Assert.True(h.Router.UnassignByName("robloxplayerbeta.exe"));
            Assert.False(h.Router.UnassignByName("RobloxPlayerBeta"));

            // With the rule gone, a matching process that turns up is left alone too.
            h.Router.AssignByName(self.ProcessName, Isolated(proxy));
            h.Router.UnassignByName(self.ProcessName);
            h.Router.Unassign((int)h.ProcessId);

            h.Bind(port: (ushort)(h.ClientPort + 2), endpointId: 5);

            Assert.DoesNotContain((int)h.ProcessId, h.Router.AssignedProcesses);
        }
    }
}
