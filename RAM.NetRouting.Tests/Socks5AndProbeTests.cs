using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Socks5;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    public class Socks5Tests
    {
        [Theory]
        [InlineData("203.0.113.9:1080", "203.0.113.9", 1080, null, null)]
        [InlineData("socks5://proxy.example:9050", "proxy.example", 9050, null, null)]
        [InlineData("socks5://alice:s3cret@203.0.113.9:1080", "203.0.113.9", 1080, "alice", "s3cret")]
        [InlineData("socks5://alice:p%40ss%3Aword@host:1", "host", 1, "alice", "p@ss:word")]
        public void Proxy_addresses_are_parsed(string text, string host, int port, string? user, string? password)
        {
            Socks5Options options = Socks5Options.Parse(text);

            Assert.Equal(host, options.Host);
            Assert.Equal(port, options.Port);
            Assert.Equal(user, options.Username);
            Assert.Equal(password, options.Password);
        }

        [Theory]
        [InlineData("")]
        [InlineData("no-port")]
        [InlineData("http://203.0.113.9:8080")]
        [InlineData("socks4://203.0.113.9:1080")]
        public void Things_that_are_not_a_socks5_proxy_address_are_refused(string text)
        {
            Assert.Throws<FormatException>(() => Socks5Options.Parse(text));
        }

        [Fact]
        public void The_name_used_in_logs_never_contains_the_credentials()
        {
            Socks5Backend backend = new Socks5Backend(Socks5Options.Parse("socks5://alice:s3cret@203.0.113.9:1080"));

            Assert.Equal("socks5://203.0.113.9:1080", backend.Name);
            Assert.DoesNotContain("s3cret", backend.Name);
            Assert.DoesNotContain("alice", backend.Name);
        }

        [Fact]
        public void The_udp_header_round_trips_and_unusable_datagrams_are_refused()
        {
            byte[] datagram = new byte[14];

            Socks5Datagram.WriteIpv4Header(datagram, 0x01020304, 53124);

            Assert.Equal(new byte[] { 0, 0, 0, 1, 1, 2, 3, 4, 0xCF, 0x84 }, datagram.AsSpan(0, 10).ToArray());
            Assert.True(Socks5Datagram.TryReadHeader(datagram, out uint address, out ushort port, out int headerLength));
            Assert.Equal(0x01020304u, address);
            Assert.Equal(53124, port);
            Assert.Equal(10, headerLength);

            byte[] fragment = (byte[])datagram.Clone(); fragment[2] = 1;
            byte[] ipv6 = (byte[])datagram.Clone(); ipv6[3] = 4;

            Assert.False(Socks5Datagram.TryReadHeader(fragment, out _, out _, out _));
            Assert.False(Socks5Datagram.TryReadHeader(ipv6, out _, out _, out _));
            Assert.False(Socks5Datagram.TryReadHeader(datagram.AsSpan(0, 9), out _, out _, out _));
        }

        [Fact]
        public async Task A_datagram_goes_to_the_server_through_the_proxy_and_the_answer_comes_back()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server();

            Socks5Backend backend = new Socks5Backend(Socks5Options.Parse(proxy.Address));

            await using IProbeChannel channel = await backend.OpenProbeChannelAsync(Wire.Loopback, server.Port, default);

            await channel.SendAsync(Encoding.ASCII.GetBytes("ping"), default);

            byte[] reply = new byte[64];
            int length = await channel.ReceiveAsync(reply, new CancellationTokenSource(3000).Token);

            Assert.Equal("ping", Encoding.ASCII.GetString(reply, 0, length));
            Assert.Equal(proxy.OutboundPorts.Single(), server.Senders.Single().Port);
        }

        [Fact]
        public async Task Logging_in_works_with_the_right_password()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { RequiredUser = "alice", RequiredPassword = "s3cret" };

            Socks5Backend backend = new Socks5Backend(Socks5Options.Parse($"socks5://alice:s3cret@{proxy.Address}"));

            await using IProbeChannel channel = await backend.OpenProbeChannelAsync(Wire.Loopback, server.Port, default);

            Assert.Equal(1, proxy.Associations);
        }

        [Fact]
        public async Task A_wrong_password_and_a_missing_one_are_both_reported_as_a_login_problem()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server { RequiredUser = "alice", RequiredPassword = "s3cret" };

            RouterException wrong = await Assert.ThrowsAsync<RouterException>(() => Open($"socks5://alice:nope@{proxy.Address}"));
            RouterException missing = await Assert.ThrowsAsync<RouterException>(() => Open(proxy.Address));

            Assert.Equal(RouterError.RelayAuthentication, wrong.Error);
            Assert.Equal(RouterError.RelayAuthentication, missing.Error);
            Assert.Contains("requires a user name", missing.Message);
            Assert.DoesNotContain("nope", wrong.Message);
        }

        [Fact]
        public async Task A_proxy_without_udp_support_is_named_as_exactly_that()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server { UdpSupported = false };

            RouterException error = await Assert.ThrowsAsync<RouterException>(() => Open(proxy.Address));

            Assert.Equal(RouterError.RelayUdpUnsupported, error.Error);
            Assert.Contains("does not relay UDP", error.Message);
        }

        [Fact]
        public async Task A_proxy_that_is_not_there_is_reported_as_unreachable()
        {
            int port;

            using (FakeSocks5Server gone = new FakeSocks5Server()) port = gone.Port;

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () =>
            {
                using Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(new Socks5Options("127.0.0.1", port) { ConnectTimeout = TimeSpan.FromSeconds(1) }, default);
            });

            Assert.Equal(RouterError.RelayUnreachable, error.Error);
        }

        [Fact]
        public async Task Something_that_is_not_a_socks5_server_is_recognised()
        {
            TcpListener http = new TcpListener(IPAddress.Loopback, 0);

            http.Start();

            Task serve = Task.Run(async () =>
            {
                using Socket client = await http.AcceptSocketAsync();

                await client.ReceiveAsync(new byte[16], SocketFlags.None);
                await client.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"));
            });

            try
            {
                RouterException error = await Assert.ThrowsAsync<RouterException>(() => Open($"127.0.0.1:{((IPEndPoint)http.LocalEndpoint).Port}"));

                Assert.Equal(RouterError.RelayProtocol, error.Error);
            }
            finally
            {
                http.Stop();
            }
        }

        [Fact]
        public async Task A_relay_address_of_all_zeroes_means_the_proxys_own_address()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server { ReportUnspecifiedAddress = true };
            using Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(Socks5Options.Parse(proxy.Address), default);

            Assert.Equal(IPAddress.Loopback, association.RelayEndPoint.Address);
            Assert.NotEqual(0, association.RelayEndPoint.Port);
        }

        [Fact]
        public async Task The_association_reports_when_the_proxy_hangs_up()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server();
            using Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(Socks5Options.Parse(proxy.Address), default);

            Task closed = association.WaitForCloseAsync(default);

            await Task.Delay(50);

            Assert.False(closed.IsCompleted);

            proxy.DropClients();

            await closed.WaitAsync(TimeSpan.FromSeconds(3));
        }

        private static async Task Open(string proxy)
        {
            using Socks5UdpAssociation association = await Socks5UdpAssociation.OpenAsync(Socks5Options.Parse(proxy), default);
        }
    }

    public class RouteProberTests
    {
        private static readonly ProbeOptions Fast = new ProbeOptions { ProbeTimeout = TimeSpan.FromMilliseconds(150), ProbeInterval = TimeSpan.FromMilliseconds(1) };
        private static readonly byte[] Payload = Encoding.ASCII.GetBytes("connection request");

        private static PathMeasurement Path(string name, int sent, params double[] roundTrips) => new PathMeasurement(name, sent, roundTrips);

        [Fact]
        public void Statistics_are_computed_from_the_round_trips()
        {
            PathMeasurement path = Path("direct", 5, 10, 14, 12, 20);

            Assert.Equal(5, path.Sent);
            Assert.Equal(4, path.Received);
            Assert.Equal(20, path.LossPercent);
            Assert.Equal(14, path.AverageRttMs);
            Assert.Equal(10, path.MinRttMs);
            Assert.Equal(20, path.MaxRttMs);
            Assert.Equal((4 + 2 + 8) / 3.0, path.JitterMs, 6);
            Assert.True(path.Responded);

            PathMeasurement silent = Path("direct", 2);

            Assert.False(silent.Responded);
            Assert.Equal(100, silent.LossPercent);
            Assert.Equal(100, PathMeasurement.Failed("relay", new RouterException(RouterError.RelayUnreachable, "down")).LossPercent);
        }

        [Fact]
        public void The_isp_is_kept_when_it_is_faster_and_loses_nothing()
        {
            RouteDecision decision = RouteProber.Decide(Path("direct", 5, 20, 21, 20, 22, 20), Path("relay", 5, 35, 36, 35, 34, 35), new ProbeOptions());

            Assert.Equal(RouteChoice.Direct, decision.Choice);
            Assert.Equal(RouteReason.DirectIsBetter, decision.Reason);
        }

        [Fact]
        public void The_relay_is_used_when_it_is_clearly_faster()
        {
            RouteDecision decision = RouteProber.Decide(Path("direct", 5, 80, 82, 81, 80, 83), Path("relay", 5, 45, 46, 44, 45, 45), new ProbeOptions());

            Assert.Equal(RouteChoice.Relay, decision.Choice);
            Assert.Equal(RouteReason.RelayIsBetter, decision.Reason);
        }

        [Fact]
        public void A_relay_that_is_faster_by_less_than_the_margin_is_not_worth_a_tunnel()
        {
            ProbeOptions options = new ProbeOptions { RelayAdvantage = TimeSpan.FromMilliseconds(2) };

            Assert.Equal(RouteChoice.Direct, RouteProber.Decide(Path("direct", 5, 31, 31, 31, 31, 31), Path("relay", 5, 30, 30, 30, 30, 30), options).Choice);
            Assert.Equal(RouteChoice.Relay, RouteProber.Decide(Path("direct", 5, 33, 33, 33, 33, 33), Path("relay", 5, 30, 30, 30, 30, 30), options).Choice);
        }

        [Fact]
        public void A_faster_isp_that_drops_packets_loses_to_a_clean_relay()
        {
            RouteDecision decision = RouteProber.Decide(Path("direct", 5, 20, 20, 20, 20), Path("relay", 5, 40, 40, 40, 40, 40), new ProbeOptions());

            Assert.Equal(RouteChoice.Relay, decision.Choice);
            Assert.Equal(RouteReason.RelayIsBetter, decision.Reason);
        }

        [Fact]
        public void A_relay_that_is_worse_in_every_respect_is_not_used()
        {
            Assert.Equal(RouteChoice.Direct, RouteProber.Decide(Path("direct", 5, 20, 20, 20, 20), Path("relay", 5, 40, 40, 40), new ProbeOptions()).Choice);
        }

        [Fact]
        public void Silence_on_one_side_decides_for_the_other_and_silence_on_both_keeps_the_users_choice()
        {
            PathMeasurement answered = Path("x", 5, 30, 30, 30, 30, 30);
            PathMeasurement silent = Path("x", 2);
            PathMeasurement broken = PathMeasurement.Failed("relay", new RouterException(RouterError.RelayUdpUnsupported, "no udp"));

            Assert.Equal(RouteReason.RelayUnavailable, RouteProber.Decide(answered, silent, new ProbeOptions()).Reason);
            Assert.Equal(RouteReason.DirectUnresponsive, RouteProber.Decide(silent, answered, new ProbeOptions()).Reason);

            RouteDecision inconclusive = RouteProber.Decide(silent, silent, new ProbeOptions());

            Assert.Equal(RouteChoice.Relay, inconclusive.Choice);
            Assert.Equal(RouteReason.Inconclusive, inconclusive.Reason);

            // ...unless the relay is not merely quiet but broken.
            Assert.Equal(RouteChoice.Direct, RouteProber.Decide(silent, broken, new ProbeOptions()).Choice);
        }

        [Fact]
        public async Task Five_probes_to_a_server_that_answers_all_come_back()
        {
            using UdpEchoServer server = new UdpEchoServer();

            PathMeasurement path = await RouteProber.MeasureAsync(DirectBackend.Instance, Wire.Loopback, server.Port, Payload, Fast, default);

            Assert.Equal(5, path.Sent);
            Assert.Equal(5, path.Received);
            Assert.Equal(0, path.LossPercent);
            Assert.True(path.AverageRttMs > 0 && path.AverageRttMs < 100);
            Assert.Equal(5, server.Received);
        }

        [Fact]
        public async Task A_server_that_never_answers_costs_two_probes_not_five()
        {
            using UdpEchoServer server = new UdpEchoServer { ShouldReply = _ => false };

            PathMeasurement path = await RouteProber.MeasureAsync(DirectBackend.Instance, Wire.Loopback, server.Port, Payload, Fast, default);

            Assert.Equal(2, path.Sent);
            Assert.False(path.Responded);
            Assert.Null(path.Error);
        }

        [Fact]
        public async Task Lost_probes_are_counted_as_loss()
        {
            int seen = 0;

            using UdpEchoServer server = new UdpEchoServer { ShouldReply = _ => Interlocked.Increment(ref seen) % 2 == 1 };

            PathMeasurement path = await RouteProber.MeasureAsync(DirectBackend.Instance, Wire.Loopback, server.Port, Payload, Fast, default);

            Assert.Equal(5, path.Sent);
            Assert.Equal(3, path.Received);
            Assert.Equal(40, path.LossPercent);
        }

        [Fact]
        public async Task A_relay_that_cannot_be_set_up_is_a_measurement_with_an_error_not_an_exception()
        {
            using FakeSocks5Server proxy = new FakeSocks5Server { UdpSupported = false };

            PathMeasurement path = await RouteProber.MeasureAsync(new Socks5Backend(Socks5Options.Parse(proxy.Address)), Wire.Loopback, 50123, Payload, Fast, default);

            Assert.Equal(RouterError.RelayUdpUnsupported, path.Error!.Error);
            Assert.False(path.Responded);
            Assert.Contains("unavailable", path.ToString());
        }

        [Fact]
        public async Task Both_routes_are_measured_side_by_side_and_the_slower_proxy_loses()
        {
            using UdpEchoServer server = new UdpEchoServer();
            using FakeSocks5Server proxy = new FakeSocks5Server { ReplyDelay = TimeSpan.FromMilliseconds(30) };

            RouteDecision decision = await RouteProber.CompareAsync(new Socks5Backend(Socks5Options.Parse(proxy.Address)), Wire.Loopback, server.Port, Payload, Fast, default);

            Assert.Equal(RouteChoice.Direct, decision.Choice);
            Assert.Equal(5, decision.Direct.Received);
            Assert.Equal(5, decision.Relay.Received);
            Assert.True(decision.Relay.AverageRttMs >= 25, decision.ToString());
            Assert.Equal(10, server.Received);
        }

        [Fact]
        public async Task Probing_can_be_cancelled()
        {
            using UdpEchoServer server = new UdpEchoServer { ShouldReply = _ => false };
            using CancellationTokenSource cancel = new CancellationTokenSource(50);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RouteProber.MeasureAsync(DirectBackend.Instance, Wire.Loopback, server.Port, Payload, new ProbeOptions { ProbeTimeout = TimeSpan.FromSeconds(5) }, cancel.Token));
        }
    }
}
