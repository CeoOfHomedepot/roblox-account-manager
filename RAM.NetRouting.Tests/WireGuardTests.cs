using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.WireGuard;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>
    /// Runs only when this build contains the WireGuard library, i.e. when Rust was installed at build time. CI builds
    /// it and requires it; on a machine without Rust these tests show up as skipped rather than passing vacuously.
    /// </summary>
    public sealed class WireGuardFactAttribute : FactAttribute
    {
        public WireGuardFactAttribute()
        {
            if (!NativeAssets.IsWireGuardBuilt) Skip = "The WireGuard library (native/ram-wgtun) is not part of this build; it needs the Rust toolchain.";
        }
    }

    public class WireGuardOptionsTests
    {
        private const string Sample = @"
# a provider's file, more or less
[Interface]
PrivateKey = AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=
Address = 10.2.0.2/32, fd00::2/128
DNS = 10.2.0.1
MTU = 1420

[Peer]
PublicKey = ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=
AllowedIPs = 0.0.0.0/0, ::/0
Endpoint = vpn.example.net:51820
PersistentKeepalive = 15
";

        [Fact]
        public void A_standard_configuration_file_is_understood()
        {
            WireGuardOptions options = WireGuardOptions.Parse(Sample);

            Assert.Equal(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), options.PrivateKey);
            Assert.Equal(Enumerable.Range(32, 32).Select(i => (byte)i).ToArray(), options.PeerPublicKey);
            Assert.Null(options.PresharedKey);
            Assert.Equal("vpn.example.net", options.EndpointHost);
            Assert.Equal(51820, options.EndpointPort);
            Assert.Equal(IPAddress.Parse("10.2.0.2"), options.Address);
            Assert.Equal(15, options.PersistentKeepalive);
        }

        [Fact]
        public void The_name_used_in_logs_contains_no_key()
        {
            string name = new WireGuardBackend(WireGuardOptions.Parse(Sample)).Name;

            Assert.Equal("wireguard://vpn.example.net:51820/10.2.0.2", name);
        }

        [Theory]
        [InlineData("PrivateKey = AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=", "", "no PrivateKey")]
        [InlineData("PrivateKey = AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=", "PrivateKey = not base64!", "not valid base64")]
        [InlineData("PrivateKey = AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=", "PrivateKey = AAECAw==", "must be 32 bytes")]
        [InlineData("Endpoint = vpn.example.net:51820", "Endpoint = vpn.example.net", "host:port")]
        [InlineData("Endpoint = vpn.example.net:51820", "Endpoint = [2001:db8::1]:51820", "IPv6")]
        [InlineData("Address = 10.2.0.2/32, fd00::2/128", "Address = fd00::2/128", "no IPv4 address")]
        [InlineData("PersistentKeepalive = 15", "PersistentKeepalive = often", "number of seconds")]
        [InlineData("[Peer]", "[Peer]\nPublicKey = ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=\n[Peer]", "more than one")]
        public void A_broken_configuration_says_what_is_wrong_with_it(string original, string replacement, string expected)
        {
            RouterException error = Assert.Throws<RouterException>(() => WireGuardOptions.Parse(Sample.Replace(original, replacement)));

            Assert.Equal(RouterError.WireGuardConfiguration, error.Error);
            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain("AAECAwQF", error.Message);
        }

        [Fact]
        public void Keep_alives_default_to_on_and_can_be_switched_off()
        {
            Assert.Equal(25, WireGuardOptions.Parse(Sample.Replace("PersistentKeepalive = 15", "")).PersistentKeepalive);
            Assert.Equal(0, WireGuardOptions.Parse(Sample.Replace("PersistentKeepalive = 15", "PersistentKeepalive = off")).PersistentKeepalive);
        }

        [Fact]
        public async Task Without_the_library_the_backend_says_so_instead_of_failing_obscurely()
        {
            if (NativeAssets.IsWireGuardBuilt) return; // covered by the tests below instead

            await using WireGuardBackend backend = new WireGuardBackend(WireGuardOptions.Parse(Sample));

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await backend.OpenProbeChannelAsync(Wire.Loopback, 50000, default));

            Assert.Equal(RouterError.WireGuardUnavailable, error.Error);
            Assert.Contains("Rust", error.Message);
        }
    }

    public class WireGuardTunnelTests
    {
        [WireGuardFact]
        public async Task A_datagram_crosses_the_tunnel_and_the_answer_comes_back()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer();

            await using WireGuardBackend backend = new WireGuardBackend(server.ClientOptions());
            await using IProbeChannel channel = await backend.OpenProbeChannelAsync(0x0A090909, 50000, default);

            await channel.SendAsync(Encoding.ASCII.GetBytes("through the tunnel"), default);

            byte[] reply = new byte[64];
            int length = await channel.ReceiveAsync(reply, new CancellationTokenSource(3000).Token);

            Assert.Equal("through the tunnel", Encoding.ASCII.GetString(reply, 0, length));

            // Inside the tunnel the packet came from the tunnel's address, with checksums a real server would accept.
            Assert.True(server.InnerPackets.TryPeek(out byte[]? inner));
            Assert.True(Ipv4Udp.TryParse(inner, out UdpPacketInfo info));
            Assert.Equal(FakeWireGuardServer.ClientTunnelAddress, info.SourceAddress);
            Assert.Equal(0x0A090909u, info.DestinationAddress);

            PidRouterTests.AssertChecksumsValid(inner!);
        }

        [WireGuardFact]
        public async Task A_server_that_does_not_know_the_key_is_reported_as_unreachable()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer();

            WireGuardOptions stranger = new WireGuardOptions(RandomNumberGenerator.GetBytes(32), server.PublicKey, "127.0.0.1", server.Port, IPAddress.Parse("10.66.0.2"))
            {
                HandshakeTimeout = TimeSpan.FromMilliseconds(600),
            };

            await using WireGuardBackend backend = new WireGuardBackend(stranger);

            RouterException error = await Assert.ThrowsAsync<RouterException>(async () => await backend.OpenProbeChannelAsync(0x0A090909, 50000, default));

            Assert.Equal(RouterError.RelayUnreachable, error.Error);
            Assert.Contains("handshake", error.Message);
        }

        [WireGuardFact]
        public async Task The_tunnel_can_be_measured_like_any_other_route()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer();

            await using WireGuardBackend backend = new WireGuardBackend(server.ClientOptions());

            PathMeasurement path = await RouteProber.MeasureAsync(backend, 0x0A090909, 50000, Encoding.ASCII.GetBytes("probe"), new ProbeOptions { ProbeTimeout = TimeSpan.FromMilliseconds(500) }, default);

            Assert.Equal(5, path.Received);
            Assert.Null(path.Error);
        }

        [WireGuardFact]
        public async Task An_isolated_process_is_routed_through_the_tunnel_and_gets_the_reply_injected()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer();

            await using WireGuardBackend backend = new WireGuardBackend(server.ClientOptions());
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(backend) { ForceIpIsolation = true });
            h.Send(51111, "join request", destination: 0x0A090909);

            SentPacket reply = await h.Divert.Network.NextSentAsync();
            UdpPacketInfo info = reply.Info;

            Assert.Equal("join request", RouterHarness.Text(reply));
            Assert.Equal(0x0A090909u, info.SourceAddress);
            Assert.Equal(51111, info.SourcePort);
            Assert.Equal(Wire.ClientAddress, info.DestinationAddress);     // re-addressed from the tunnel's address to the client's
            Assert.Equal(h.ClientPort, info.DestinationPort);
            Assert.False(reply.Address.Outbound);
            Assert.Equal(Wire.InterfaceIndex, reply.Address.IfIdx);

            PidRouterTests.AssertChecksumsValid(reply.Data);

            // What the "game server" saw: the tunnel's address and the client's own port, never the client's address.
            Assert.True(server.InnerPackets.TryPeek(out byte[]? inner));
            Assert.True(Ipv4Udp.TryParse(inner, out UdpPacketInfo seen));
            Assert.Equal(FakeWireGuardServer.ClientTunnelAddress, seen.SourceAddress);
            Assert.Equal(h.ClientPort, seen.SourcePort);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        [WireGuardFact]
        public async Task Sending_through_the_tunnel_allocates_nothing()
        {
            using FakeWireGuardServer server = new FakeWireGuardServer { Echo = false };

            await using WireGuardBackend backend = new WireGuardBackend(server.ClientOptions());
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(backend) { ForceIpIsolation = true });
            h.Send(51111, "warm up", destination: 0x0A090909);

            await Wire.UntilAsync(() => h.Router.Statistics.Relayed >= 1, "the tunnel to come up");

            byte[] template = Wire.Udp(Wire.ClientAddress, h.ClientPort, 0x0A090909, 51111, new byte[1200]);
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

            Measure(2000);

            long relayedBefore = h.Router.Statistics.Relayed;

            Assert.Equal(0, Measure(5000));
            Assert.True(h.Router.Statistics.Relayed - relayedBefore >= 4000);
        }
    }

    /// <summary>
    /// The far end of a tunnel: a WireGuard responder (the same BoringTun, with the server's keys) that plays the
    /// game server behind it by sending every inner datagram back to where it came from.
    /// </summary>
    internal sealed unsafe class FakeWireGuardServer : IDisposable
    {
        public const uint ClientTunnelAddress = 0x0A420002; // 10.66.0.2

        private readonly Socket _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly byte[] _serverPrivate = RandomNumberGenerator.GetBytes(32);
        private readonly byte[] _clientPrivate = RandomNumberGenerator.GetBytes(32);
        private readonly Thread _thread;
        private nint _tunnel;
        private volatile bool _stopped;

        public byte[] PublicKey { get; } = new byte[32];
        public int Port { get; }
        public bool Echo { get; set; } = true;

        /// <summary>Every decrypted packet, as the server side of the tunnel saw it.</summary>
        public ConcurrentQueue<byte[]> InnerPackets { get; } = new ConcurrentQueue<byte[]>();

        public FakeWireGuardServer()
        {
            NativeAssets.EnsureWireGuard();

            byte[] clientPublic = new byte[32];

            fixed (byte* serverPrivate = _serverPrivate)
            fixed (byte* clientPrivate = _clientPrivate)
            fixed (byte* serverPublic = PublicKey)
            fixed (byte* client = clientPublic)
            {
                Assert.Equal(WireGuardNative.Done, WireGuardNative.ramwg_public_key(serverPrivate, serverPublic));
                Assert.Equal(WireGuardNative.Done, WireGuardNative.ramwg_public_key(clientPrivate, client));

                _tunnel = WireGuardNative.ramwg_tunnel_new(serverPrivate, client, null, 0, 77);
            }

            Assert.NotEqual(0, _tunnel);

            TestSockets.IgnoreUnreachable(_socket);

            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _socket.ReceiveTimeout = 100;

            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;

            _thread = new Thread(Loop) { IsBackground = true, Name = "fake WireGuard server" };
            _thread.Start();
        }

        public WireGuardOptions ClientOptions() =>
            new WireGuardOptions(_clientPrivate, PublicKey, "127.0.0.1", Port, Ipv4Udp.ToIPAddress(ClientTunnelAddress)) { PersistentKeepalive = 0, HandshakeTimeout = TimeSpan.FromSeconds(3) };

        private void Loop()
        {
            byte[] encrypted = new byte[4096], plain = new byte[4096], outgoing = new byte[4096];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);

            while (!_stopped)
            {
                int received;

                try { received = _socket.ReceiveFrom(encrypted, ref from); }
                catch (SocketException x) when (x.SocketErrorCode == SocketError.TimedOut) { continue; }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }

                int code = Call(encrypted, received, plain, out int written, decapsulate: true);

                while (code == WireGuardNative.WriteToNetwork)
                {
                    _socket.SendTo(plain, 0, written, SocketFlags.None, from);

                    code = Call(encrypted, 0, plain, out written, decapsulate: true);
                }

                if (code != WireGuardNative.WriteToTunnelV4) continue;

                byte[] inner = plain.AsSpan(0, written).ToArray();

                InnerPackets.Enqueue(inner);

                if (!Echo || !Ipv4Udp.TryParse(inner, out UdpPacketInfo info)) continue;

                // The game server's answer: same payload, source and destination swapped.
                byte[] answer = new byte[Ipv4Udp.Headroom + info.PayloadLength];

                inner.AsSpan(info.PayloadOffset, info.PayloadLength).CopyTo(answer.AsSpan(Ipv4Udp.Headroom));

                Ipv4Udp.WriteHeaders(answer, info.DestinationAddress, info.DestinationPort, info.SourceAddress, info.SourcePort, info.PayloadLength, 1);
                Ipv4Udp.ComputeChecksums(answer);

                if (Call(answer, answer.Length, outgoing, out written, decapsulate: false) == WireGuardNative.WriteToNetwork)
                    _socket.SendTo(outgoing, 0, written, SocketFlags.None, from);
            }
        }

        private int Call(byte[] source, int length, byte[] destination, out int written, bool decapsulate)
        {
            nuint count = 0;
            int code;

            fixed (byte* src = source)
            fixed (byte* dst = destination)
            {
                code = decapsulate
                    ? WireGuardNative.ramwg_decapsulate(_tunnel, src, (nuint)length, dst, (nuint)destination.Length, &count)
                    : WireGuardNative.ramwg_encapsulate(_tunnel, src, (nuint)length, dst, (nuint)destination.Length, &count);
            }

            written = (int)count;

            return code;
        }

        public void Dispose()
        {
            _stopped = true;
            _socket.Dispose();
            _thread.Join(2000);

            WireGuardNative.ramwg_tunnel_free(_tunnel);

            _tunnel = 0;
        }
    }
}
