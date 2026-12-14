using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    /// <summary>
    /// A relay so fast that an answer is back before the router has finished sending what it was holding for the
    /// connection. On a real network that takes a relay a few hundred microseconds away; it must work all the same.
    /// </summary>
    public class FastRelayTests
    {
        [Fact]
        public async Task Answers_that_arrive_while_held_packets_are_still_going_out_are_delivered()
        {
            await using InstantEchoBackend backend = new InstantEchoBackend();
            await using RouterHarness h = new RouterHarness();

            h.Bind();
            h.Router.Assign((int)h.ProcessId, new RoutePolicy(backend) { ForceIpIsolation = true });

            // All of these arrive while the relay is still being opened, so they are held and then sent in one go.
            const int count = 12;

            for (int i = 1; i <= count; i++) h.Send(50123, $"packet {i}");

            List<string> replies = new List<string>();

            for (int i = 0; i < count; i++)
            {
                SentPacket? reply = await h.Divert.Network.TryNextSentAsync(3000);

                Assert.True(reply != null, $"only {replies.Count} of {count} answers were delivered; {h.Router.Statistics}");
                Assert.False(reply.Address.Outbound);

                replies.Add(RouterHarness.Text(reply));
            }

            // Every one of them, and in the order the client sent the packets they answer.
            for (int i = 1; i <= count; i++) Assert.Equal($"packet {i}", replies[i - 1]);

            Assert.Equal(count, h.Router.Statistics.Held);
            Assert.Equal(0, h.Router.Statistics.Dropped);
            Assert.Equal(0, h.Router.Statistics.PassedThrough);
        }

        /// <summary>Takes a moment to open, then answers every packet from inside the call that sends it.</summary>
        private sealed class InstantEchoBackend : IRouteBackend
        {
            public string Name => "instant echo";

            public RouteBackendKind Kind => RouteBackendKind.Socks5;

            public async ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken)
            {
                await Task.Delay(150, cancellationToken);

                return new Relay(sink);
            }

            public ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken) =>
                throw new NotSupportedException("An isolated process is never probed.");

            public ValueTask DisposeAsync() => default;

            private sealed class Relay : IFlowRelay
            {
                private readonly IRelaySink _sink;
                private readonly byte[] _buffer = new byte[2048];

                public Relay(IRelaySink sink) => _sink = sink;

                public bool Send(Span<byte> packet, in UdpPacketInfo info)
                {
                    packet.Slice(info.PayloadOffset, info.PayloadLength).CopyTo(_buffer.AsSpan(Ipv4Udp.Headroom));

                    _sink.DeliverDatagram(_buffer, Ipv4Udp.Headroom, info.PayloadLength, info.DestinationAddress, info.DestinationPort);

                    return true;
                }

                public void Dispose() { }
            }
        }
    }
}
