using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Probing
{
    public sealed class ProbeOptions
    {
        /// <summary>Probes sent down each path.</summary>
        public int ProbeCount { get; init; } = 5;

        /// <summary>How long one probe waits for its reply before it counts as lost.</summary>
        public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(400);

        /// <summary>Pause between a reply and the next probe.</summary>
        public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromMilliseconds(10);

        /// <summary>
        /// A path whose first probes all go unanswered is given up early, so that a server that never answers probes
        /// costs the client a fraction of a second rather than the full set of timeouts.
        /// </summary>
        public int GiveUpAfterSilentProbes { get; init; } = 2;

        /// <summary>How long setting up the relay side of a probe may take.</summary>
        public TimeSpan SetupTimeout { get; init; } = TimeSpan.FromSeconds(3);

        /// <summary>
        /// The relay has to beat the ISP by more than this to be chosen. Below it the difference is measurement noise,
        /// and a tunnel is one more thing that can fail.
        /// </summary>
        public TimeSpan RelayAdvantage { get; init; } = TimeSpan.FromMilliseconds(2);

        /// <summary>How long a decision for one server and relay is reused, e.g. when several clients join the same server.</summary>
        public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromSeconds(60);
    }

    /// <summary>What a run of probes down one path found.</summary>
    public sealed class PathMeasurement
    {
        /// <summary>The backend's name ("direct", "socks5://...").</summary>
        public string Path { get; }
        public int Sent { get; }
        public int Received { get; }

        /// <summary>Round-trip times in milliseconds; all zero when nothing came back.</summary>
        public double AverageRttMs { get; }
        public double MinRttMs { get; }
        public double MaxRttMs { get; }

        /// <summary>The mean difference between consecutive round trips, in milliseconds.</summary>
        public double JitterMs { get; }

        /// <summary>Why the path could not be measured at all (relay unreachable, login refused, ...), or null.</summary>
        public RouterException? Error { get; }

        public bool Responded => Received > 0;

        /// <summary>0 to 100. A path that could not even be set up counts as total loss.</summary>
        public double LossPercent => Sent == 0 ? 100 : 100.0 * (Sent - Received) / Sent;

        public PathMeasurement(string path, int sent, ReadOnlySpan<double> roundTripsMs, RouterException? error = null)
        {
            Path = path;
            Sent = sent;
            Received = roundTripsMs.Length;
            Error = error;

            if (roundTripsMs.Length == 0) return;

            double sum = 0, min = double.MaxValue, max = 0, jitter = 0;

            for (int i = 0; i < roundTripsMs.Length; i++)
            {
                double rtt = roundTripsMs[i];

                sum += rtt;
                min = Math.Min(min, rtt);
                max = Math.Max(max, rtt);

                if (i > 0) jitter += Math.Abs(rtt - roundTripsMs[i - 1]);
            }

            AverageRttMs = sum / roundTripsMs.Length;
            MinRttMs = min;
            MaxRttMs = max;
            JitterMs = roundTripsMs.Length > 1 ? jitter / (roundTripsMs.Length - 1) : 0;
        }

        public static PathMeasurement Failed(string path, RouterException error) => new PathMeasurement(path, 0, ReadOnlySpan<double>.Empty, error);

        public override string ToString()
        {
            if (Error != null) return $"{Path}: unavailable ({Error.Message})";
            if (!Responded) return $"{Path}: no reply to {Sent} probes";

            return string.Format(CultureInfo.InvariantCulture, "{0}: {1:0.0} ms average, {2:0.0} ms jitter, {3:0}% loss ({4}/{5})", Path, AverageRttMs, JitterMs, LossPercent, Received, Sent);
        }
    }

    public enum RouteChoice
    {
        Direct,
        Relay,
    }

    public enum RouteReason
    {
        /// <summary>The ISP route is at least as fast and loses no more packets.</summary>
        DirectIsBetter,
        /// <summary>The relay is faster by more than the margin, or the ISP route loses packets.</summary>
        RelayIsBetter,
        /// <summary>The relay did not work or did not answer, and the ISP route did.</summary>
        RelayUnavailable,
        /// <summary>Only the relay got an answer.</summary>
        DirectUnresponsive,
        /// <summary>Neither path got an answer: the server does not reply to probes. The relay the user picked is used.</summary>
        Inconclusive,
    }

    public sealed class RouteDecision
    {
        public RouteChoice Choice { get; }
        public RouteReason Reason { get; }
        public PathMeasurement Direct { get; }
        public PathMeasurement Relay { get; }

        public RouteDecision(RouteChoice choice, RouteReason reason, PathMeasurement direct, PathMeasurement relay)
        {
            Choice = choice;
            Reason = reason;
            Direct = direct;
            Relay = relay;
        }

        public override string ToString() => $"{Choice} ({Reason}). {Direct}; {Relay}";
    }

    /// <summary>
    /// Measures the ISP route and a relay to the same game server and picks one.
    ///
    /// A game server does not echo arbitrary packets, so there is no generic "ping" to send it. What it does answer
    /// is the first packet of a connection attempt, so that is what the router probes with: a copy of the datagram
    /// the client itself just tried to send, from a separate port. Each copy is a connection attempt that is never
    /// completed, which costs the server nothing it does not already handle for every client that retries.
    /// </summary>
    public static class RouteProber
    {
        /// <summary>Sends <see cref="ProbeOptions.ProbeCount"/> probes down one path, one at a time, timing each reply.</summary>
        public static async Task<PathMeasurement> MeasureAsync(IRouteBackend backend, uint address, ushort port, ReadOnlyMemory<byte> payload, ProbeOptions options, CancellationToken cancellationToken)
        {
            IProbeChannel channel;

            try
            {
                using CancellationTokenSource setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                setup.CancelAfter(options.SetupTimeout);

                channel = await backend.OpenProbeChannelAsync(address, port, setup.Token).ConfigureAwait(false);
            }
            catch (RouterException x)
            {
                return PathMeasurement.Failed(backend.Name, x);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return PathMeasurement.Failed(backend.Name, new RouterException(RouterError.RelayUnreachable, $"{backend.Name} was not ready within {options.SetupTimeout.TotalSeconds:0.#} seconds."));
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                return PathMeasurement.Failed(backend.Name, new RouterException(RouterError.RelayUnreachable, $"{backend.Name} could not be probed: {x.Message}", x));
            }

            double[] roundTrips = new double[Math.Max(1, options.ProbeCount)];
            byte[] reply = new byte[PacketBufferPool.DatagramSize];
            int sent = 0, received = 0;
            bool lastTimedOut = false;

            try
            {
                for (int i = 0; i < roundTrips.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // A reply that arrives after its probe timed out must not be taken for the answer to the next one.
                    if (lastTimedOut) await DrainAsync(channel, reply, cancellationToken).ConfigureAwait(false);

                    long started = Stopwatch.GetTimestamp();

                    await channel.SendAsync(payload, cancellationToken).ConfigureAwait(false);

                    sent++;

                    if (await WaitForReplyAsync(channel, reply, options.ProbeTimeout, cancellationToken).ConfigureAwait(false))
                    {
                        roundTrips[received++] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        lastTimedOut = false;

                        if (i + 1 < roundTrips.Length && options.ProbeInterval > TimeSpan.Zero)
                            await Task.Delay(options.ProbeInterval, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        lastTimedOut = true;

                        if (received == 0 && sent >= options.GiveUpAfterSilentProbes) break;
                    }
                }
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                // The path broke mid-measurement. What was measured so far stands; the rest counts as lost.
                return new PathMeasurement(backend.Name, Math.Max(sent, 1), roundTrips.AsSpan(0, received),
                    received > 0 ? null : x as RouterException ?? new RouterException(RouterError.RelayLost, $"{backend.Name} failed while it was being probed: {x.Message}", x));
            }
            finally
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            return new PathMeasurement(backend.Name, sent, roundTrips.AsSpan(0, received));
        }

        /// <summary>Measures the ISP route and <paramref name="relay"/> at the same time and decides between them.</summary>
        public static async Task<RouteDecision> CompareAsync(IRouteBackend relay, uint address, ushort port, ReadOnlyMemory<byte> payload, ProbeOptions options, CancellationToken cancellationToken)
        {
            Task<PathMeasurement> direct = MeasureAsync(DirectBackend.Instance, address, port, payload, options, cancellationToken);
            Task<PathMeasurement> viaRelay = MeasureAsync(relay, address, port, payload, options, cancellationToken);

            await Task.WhenAll(direct, viaRelay).ConfigureAwait(false);

            return Decide(direct.Result, viaRelay.Result, options);
        }

        /// <summary>
        /// The rule: stay on the ISP when it is no slower than the relay (within the margin) and loses no more packets.
        /// With a clean ISP line that is exactly "lower latency and 0% loss". Anything else goes through the relay.
        /// </summary>
        public static RouteDecision Decide(PathMeasurement direct, PathMeasurement relay, ProbeOptions options)
        {
            if (!direct.Responded && !relay.Responded)
            {
                // Nothing to compare. If the relay itself is broken there is no point sending the game into it.
                return relay.Error != null
                    ? new RouteDecision(RouteChoice.Direct, RouteReason.RelayUnavailable, direct, relay)
                    : new RouteDecision(RouteChoice.Relay, RouteReason.Inconclusive, direct, relay);
            }

            if (!relay.Responded) return new RouteDecision(RouteChoice.Direct, RouteReason.RelayUnavailable, direct, relay);
            if (!direct.Responded) return new RouteDecision(RouteChoice.Relay, RouteReason.DirectUnresponsive, direct, relay);

            bool directLosesNoMore = direct.LossPercent <= relay.LossPercent;
            bool directIsNoSlower = direct.AverageRttMs <= relay.AverageRttMs + options.RelayAdvantage.TotalMilliseconds;

            return directLosesNoMore && directIsNoSlower
                ? new RouteDecision(RouteChoice.Direct, RouteReason.DirectIsBetter, direct, relay)
                : new RouteDecision(RouteChoice.Relay, RouteReason.RelayIsBetter, direct, relay);
        }

        private static async Task<bool> WaitForReplyAsync(IProbeChannel channel, byte[] buffer, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            limit.CancelAfter(timeout);

            try
            {
                await channel.ReceiveAsync(buffer, limit.Token).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        private static async Task DrainAsync(IProbeChannel channel, byte[] buffer, CancellationToken cancellationToken)
        {
            for (int i = 0; i < 8; i++)
            {
                if (!await WaitForReplyAsync(channel, buffer, TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false)) return;
            }
        }
    }
}
