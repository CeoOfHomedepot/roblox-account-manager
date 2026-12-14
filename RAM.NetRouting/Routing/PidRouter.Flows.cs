using System;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Probing;

namespace RAM.NetRouting.Routing
{
    // Per-socket and per-connection state, and how a connection's route gets decided.
    public sealed partial class PidRouter
    {
        /// <summary>More server addresses than this on one socket and the quietest is forgotten. A game client uses one or two.</summary>
        private const int MaxFlowsPerSocket = 64;

        // ---- deciding a route ----------------------------------------------------------------------------------

        /// <summary>
        /// Starts deciding the route of a new connection. <paramref name="firstPayload"/> is what the client just tried
        /// to send; it doubles as the probe (see <see cref="RouteProber"/>).
        /// </summary>
        private void BeginResolution(LocalSocket socket, RemoteFlow flow, ReadOnlySpan<byte> firstPayload)
        {
            byte[] payload = firstPayload.ToArray(); // once per connection, not per packet

            _ = Task.Run(() => ResolveAsync(socket, flow, payload));
        }

        /// <summary>A blocked connection of an isolated process tries its relay again.</summary>
        private void RestartResolution(LocalSocket socket, RemoteFlow flow, ReadOnlySpan<byte> packet, in UdpPacketInfo info)
        {
            lock (flow)
            {
                if (flow.Route != FlowRoute.Blocked) return;

                flow.Route = FlowRoute.Pending;
            }

            BeginResolution(socket, flow, packet.Slice(info.PayloadOffset, info.PayloadLength));
        }

        private async Task ResolveAsync(LocalSocket socket, RemoteFlow flow, byte[] payload)
        {
            RoutePolicy policy = socket.Owner.Policy;
            FlowRoute route = FlowRoute.Relay;
            RouteDecision? probe = null;
            RouterException? error = null;
            bool cached = false;

            // If the relay cannot be used, an isolated process is blocked; any other falls back to its ISP.
            FlowRoute fallback = policy.Isolated ? FlowRoute.Blocked : FlowRoute.Direct;

            try
            {
                // Isolation means the relay regardless of what a measurement would say, so nothing is measured.
                if (!policy.Isolated)
                {
                    (probe, cached) = await DecideAsync(policy.Backend, flow.RemoteAddress, flow.RemotePort, payload).ConfigureAwait(false);

                    if (probe.Choice == RouteChoice.Direct)
                    {
                        route = FlowRoute.Direct;
                        error = probe.Relay.Error;
                    }
                }

                if (route == FlowRoute.Relay) await socket.EnsureRelayAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (RouterException x)
            {
                error = x;
                route = fallback;
            }
            catch (OperationCanceledException)
            {
                route = fallback; // shutting down
            }
            catch (Exception x)
            {
                error = new RouterException(RouterError.Unknown, $"The route could not be set up: {x.Message}", x);
                route = fallback;
            }

            route = Settle(socket, flow, route, fallback);

            if (route == FlowRoute.Blocked) socket.ArmRetry(_options.RelayRetryInterval);

            RaiseFlowDecided(new FlowDecision((int)socket.ProcessId, socket.LocalPort, Ipv4Udp.Format(flow.RemoteAddress, flow.RemotePort), route,
                route == FlowRoute.Direct ? DirectBackend.Instance.Name : policy.Backend.Name, probe, cached, error));

            if (route == FlowRoute.Blocked)
                RaiseLog(RouterLogLevel.Warning, $"Process {socket.ProcessId}: {policy.Backend.Name} is not available ({error?.Message ?? "stopping"}). Isolation is on, so its game traffic is blocked until the relay is back.");
        }

        /// <summary>Probes both routes, or reuses a recent answer for the same server through the same relay.</summary>
        private async Task<(RouteDecision Decision, bool Cached)> DecideAsync(IRouteBackend backend, uint address, ushort port, byte[] payload)
        {
            (string, uint) key = (backend.Name, address);

            if (_decisions.TryGetValue(key, out CachedDecision known) && known.Expires > Environment.TickCount64)
                return (known.Decision, true);

            RouteDecision decision = await RouteProber.CompareAsync(backend, address, port, payload, _options.Probe, _stop.Token).ConfigureAwait(false);

            // Only real comparisons are worth remembering. "The relay was down" should be asked again next time.
            if (decision.Direct.Responded && decision.Relay.Responded)
                _decisions[key] = new CachedDecision(decision, Environment.TickCount64 + (long)_options.Probe.CacheLifetime.TotalMilliseconds);

            return (decision, false);
        }

        /// <summary>
        /// Makes the decision take effect: the packets that were held go out the chosen way, in order, and only then
        /// does the capture loop start sending new ones itself.
        /// </summary>
        /// <returns>The route that took effect, which is <paramref name="fallback"/> if the relay was lost in the meantime.</returns>
        private FlowRoute Settle(LocalSocket socket, RemoteFlow flow, FlowRoute route, FlowRoute fallback)
        {
            IPacketDivert? network = _network;

            lock (flow)
            {
                // The relay can fail between being opened and this point. Its fault handler only moves connections
                // that are already on the relay, so this one has to notice for itself, or it would sit on a relay
                // that does not exist and drop everything for ever.
                if (route == FlowRoute.Relay && socket.Relay == null) route = fallback;

                // From the first held packet sent, answers may arrive; see RelayStarted.
                flow.RelayStarted = route == FlowRoute.Relay;

                for (int i = 0; i < flow.HeldCount; i++)
                {
                    ref HeldPacket held = ref flow.HeldAt(i);
                    Span<byte> packet = held.Buffer.AsSpan(0, held.Length);

                    if (network == null || socket.IsClosed)
                        Interlocked.Increment(ref Statistics._dropped);
                    else if (route == FlowRoute.Direct)
                        Pass(network, packet, in held.Address);
                    else if (route == FlowRoute.Relay && Ipv4Udp.TryParse(packet, out UdpPacketInfo info) && socket.Relay is IFlowRelay relay && relay.Send(packet, in info))
                        Interlocked.Increment(ref Statistics._relayed);
                    else if (route == FlowRoute.Blocked)
                        Interlocked.Increment(ref Statistics._blocked);
                    else
                        Interlocked.Increment(ref Statistics._dropped);
                }

                flow.ReleaseHeld();
                flow.Route = route;
            }

            return route;
        }

        /// <summary>A connection found itself on a relay that is gone (a fault raced with it): move it to where a fault would have.</summary>
        private void FallBack(LocalSocket socket, RemoteFlow flow)
        {
            FlowRoute fallback = socket.Owner.Policy.Isolated ? FlowRoute.Blocked : FlowRoute.Direct;

            lock (flow)
            {
                if (flow.Route == FlowRoute.Relay && socket.Relay == null) flow.Route = fallback;
            }
        }

        /// <summary>A relay stopped working while connections were using it.</summary>
        private void OnRelayFaulted(LocalSocket socket, RouterException error)
        {
            bool isolated = socket.Owner.Policy.Isolated;

            socket.DropRelay(_options.RelayRetryInterval);

            foreach (RemoteFlow flow in socket.Flows)
            {
                lock (flow)
                {
                    // The server knows these connections by the relay's address, so they are lost either way. What
                    // differs is where the client's reconnect goes: nowhere (isolated) or out through the ISP.
                    if (flow.Route == FlowRoute.Relay) flow.Route = isolated ? FlowRoute.Blocked : FlowRoute.Direct;
                }
            }

            RaiseLog(RouterLogLevel.Warning, $"Process {socket.ProcessId} :{socket.LocalPort}: {error.Message} " +
                (isolated ? "Isolation is on: its game traffic is blocked until the relay is back." : "Its game traffic continues on the normal route."));
        }

        // ---- state -----------------------------------------------------------------------------------------------

        /// <summary>A packet waiting for its connection's route to be decided.</summary>
        private struct HeldPacket
        {
            public byte[] Buffer;
            public int Length;
            public WinDivertAddress Address;
        }

        /// <summary>One connection: a client socket talking to one game server.</summary>
        private sealed class RemoteFlow
        {
            public readonly uint RemoteAddress;
            public readonly ushort RemotePort;

            /// <summary>The address the client sent from, which is where replies have to be addressed.</summary>
            public readonly uint LocalAddress;

            /// <summary>The adapter the client's packets were leaving through; replies are injected as arriving on it.</summary>
            public readonly uint InterfaceIndex;
            public readonly uint SubInterfaceIndex;

            private int _route;
            private HeldPacket[]? _held;

            public RemoteFlow(in UdpPacketInfo info, in WinDivertAddress address)
            {
                RemoteAddress = info.DestinationAddress;
                RemotePort = info.DestinationPort;
                LocalAddress = info.SourceAddress;
                InterfaceIndex = address.IfIdx;
                SubInterfaceIndex = address.SubIfIdx;
            }

            public FlowRoute Route
            {
                get => (FlowRoute)Volatile.Read(ref _route);
                set => Volatile.Write(ref _route, (int)value);
            }

            private volatile bool _relayStarted;

            /// <summary>
            /// The connection's held packets are leaving through the relay right now. Its route still reads
            /// <see cref="FlowRoute.Pending"/> until the last of them is out (that is what keeps new packets behind
            /// them), but the first answers can be back before then and belong to this connection already.
            /// </summary>
            public bool RelayStarted
            {
                get => _relayStarted;
                set => _relayStarted = value;
            }

            /// <summary>Whether a datagram coming back through the socket's relay can be for this connection.</summary>
            public bool TakesReplies
            {
                get
                {
                    FlowRoute route = Route;

                    return route == FlowRoute.Relay || (route == FlowRoute.Pending && _relayStarted);
                }
            }

            /// <summary>Only meaningful, like everything about held packets, while holding the lock on this flow.</summary>
            public int HeldCount { get; private set; }

            public ref HeldPacket HeldAt(int index) => ref _held![index];

            public bool Hold(ReadOnlySpan<byte> packet, in WinDivertAddress address, int limit)
            {
                _held ??= new HeldPacket[limit];

                if (HeldCount >= _held.Length) return false;

                byte[] copy = PacketBufferPool.Rent(packet.Length);

                packet.CopyTo(copy);

                _held[HeldCount++] = new HeldPacket { Buffer = copy, Length = packet.Length, Address = address };

                return true;
            }

            public void ReleaseHeld()
            {
                for (int i = 0; i < HeldCount; i++)
                {
                    PacketBufferPool.Return(_held![i].Buffer);

                    _held[i] = default;
                }

                HeldCount = 0;
                _held = null;
            }
        }

        /// <summary>One UDP socket of a routed process, and the relay that serves it.</summary>
        private sealed class LocalSocket : IRelaySink
        {
            private readonly PidRouter _router;
            private readonly object _gate = new object();

            // Replaced as a whole when it changes, so readers never need the lock.
            private RemoteFlow[] _flows = Array.Empty<RemoteFlow>();

            private IFlowRelay? _relay;
            private Task<IFlowRelay>? _opening;
            private bool _faultedWhileOpening;
            private long _lastActivity = Environment.TickCount64;
            private long _nextRetry;
            private int _closed;

            public ProcessRoute Owner { get; }
            public ushort LocalPort { get; }

            public LocalSocket(PidRouter router, ProcessRoute owner, ushort localPort)
            {
                _router = router;
                Owner = owner;
                LocalPort = localPort;
            }

            public uint ProcessId => Owner.ProcessId;
            public bool IsClosed => Volatile.Read(ref _closed) != 0;
            public long LastActivity => Volatile.Read(ref _lastActivity);
            public IFlowRelay? Relay => Volatile.Read(ref _relay);
            public RemoteFlow[] Flows => Volatile.Read(ref _flows);

            public void Touch() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

            public RemoteFlow? Find(uint address, ushort port)
            {
                RemoteFlow[] flows = Volatile.Read(ref _flows);

                for (int i = 0; i < flows.Length; i++)
                {
                    RemoteFlow flow = flows[i];

                    if (flow.RemoteAddress == address && flow.RemotePort == port) return flow;
                }

                return null;
            }

            /// <summary>The first packet to a server this socket has not talked to before.</summary>
            public RemoteFlow AddFlow(in UdpPacketInfo info, in WinDivertAddress address, ReadOnlySpan<byte> packet)
            {
                RemoteFlow flow = new RemoteFlow(in info, in address);
                RemoteFlow? evicted = null;

                lock (_gate)
                {
                    RemoteFlow[] current = _flows;
                    int keep = current.Length;

                    if (keep >= MaxFlowsPerSocket)
                    {
                        // Drop the oldest; entries are in the order they were added.
                        evicted = current[0];
                        keep--;
                    }

                    RemoteFlow[] next = new RemoteFlow[keep + 1];

                    Array.Copy(current, current.Length - keep, next, 0, keep);

                    next[keep] = flow;

                    Volatile.Write(ref _flows, next);
                }

                if (evicted != null) Discard(evicted);

                _router.BeginResolution(this, flow, packet.Slice(info.PayloadOffset, info.PayloadLength));

                return flow;
            }

            /// <summary>Windows reported the connection gone (the socket closed, or nothing was sent for a long time).</summary>
            public void RemoveIdleFlow(uint address, ushort port)
            {
                RemoteFlow? removed = null;

                lock (_gate)
                {
                    RemoteFlow[] current = _flows;
                    int index = Array.FindIndex(current, f => f.RemoteAddress == address && f.RemotePort == port);

                    // A route still being decided has packets waiting on it; the decision will come and tidy up.
                    if (index < 0 || current[index].Route == FlowRoute.Pending) return;

                    removed = current[index];

                    RemoteFlow[] next = new RemoteFlow[current.Length - 1];

                    Array.Copy(current, 0, next, 0, index);
                    Array.Copy(current, index + 1, next, index, next.Length - index);

                    Volatile.Write(ref _flows, next);
                }

                Discard(removed);
            }

            private static void Discard(RemoteFlow flow)
            {
                lock (flow)
                {
                    flow.ReleaseHeld();

                    // Whatever still holds a reference sees a connection that goes nowhere, not one waiting forever.
                    if (flow.Route == FlowRoute.Pending) flow.Route = FlowRoute.Blocked;
                }
            }

            /// <summary>The relay for this socket, opened on first use. Concurrent callers share one attempt.</summary>
            public Task<IFlowRelay> EnsureRelayAsync(CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    if (IsClosed) throw new RouterException(RouterError.NotRunning, "The socket was closed before its relay was ready.");

                    if (_relay != null) return Task.FromResult(_relay);

                    return _opening ??= Task.Run(() => OpenRelayAsync(cancellationToken));
                }
            }

            private async Task<IFlowRelay> OpenRelayAsync(CancellationToken cancellationToken)
            {
                try
                {
                    IFlowRelay relay = await Owner.Policy.Backend.OpenRelayAsync(this, cancellationToken).ConfigureAwait(false);

                    lock (_gate)
                    {
                        if (IsClosed)
                        {
                            relay.Dispose();

                            throw new RouterException(RouterError.NotRunning, "The socket was closed before its relay was ready.");
                        }

                        // A relay starts watching for failure before it is handed over, so it can report one before
                        // anybody here knows it exists. Such a relay must not be put into service.
                        if (_faultedWhileOpening)
                        {
                            relay.Dispose();

                            throw new RouterException(RouterError.RelayLost, $"{Owner.Policy.Backend.Name} failed as soon as it was set up.");
                        }

                        Volatile.Write(ref _relay, relay);
                    }

                    return relay;
                }
                finally
                {
                    lock (_gate)
                    {
                        _opening = null;
                        _faultedWhileOpening = false;
                    }
                }
            }

            /// <summary>The relay failed: let go of it and do not try again before <paramref name="retryAfter"/> has passed.</summary>
            public void DropRelay(TimeSpan retryAfter)
            {
                IFlowRelay? relay;

                lock (_gate)
                {
                    relay = _relay;

                    // No relay in service, but one being opened: the fault is that one's. See OpenRelayAsync.
                    if (relay == null && _opening != null) _faultedWhileOpening = true;

                    Volatile.Write(ref _relay, null);
                }

                ArmRetry(retryAfter);

                relay?.Dispose();
            }

            public void ArmRetry(TimeSpan retryAfter) => Volatile.Write(ref _nextRetry, Environment.TickCount64 + (long)retryAfter.TotalMilliseconds);

            /// <summary>True for one caller each time the retry interval has passed.</summary>
            public bool TryClaimRetry(TimeSpan interval)
            {
                long now = Environment.TickCount64;
                long next = Volatile.Read(ref _nextRetry);

                return now >= next && Interlocked.CompareExchange(ref _nextRetry, now + (long)interval.TotalMilliseconds, next) == next;
            }

            public void Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                IFlowRelay? relay;
                RemoteFlow[] flows;

                lock (_gate)
                {
                    relay = _relay;
                    flows = _flows;

                    Volatile.Write(ref _relay, null);
                    Volatile.Write(ref _flows, Array.Empty<RemoteFlow>());
                }

                relay?.Dispose();

                foreach (RemoteFlow flow in flows) Discard(flow);
            }

            // ---- IRelaySink: replies coming back through the relay -----------------------------------------------

            /// <summary>
            /// The connection a reply belongs to. A reply from an address the socket never sent to is still delivered,
            /// as a UDP socket would receive it, using the socket's most recent relayed connection for the local details.
            /// </summary>
            private RemoteFlow? FindForReply(uint address, ushort port)
            {
                RemoteFlow[] flows = Volatile.Read(ref _flows);
                RemoteFlow? fallback = null;

                for (int i = flows.Length - 1; i >= 0; i--)
                {
                    RemoteFlow flow = flows[i];

                    if (!flow.TakesReplies) continue;
                    if (flow.RemoteAddress == address && flow.RemotePort == port) return flow;

                    fallback ??= flow;
                }

                return fallback;
            }

            public void DeliverDatagram(byte[] buffer, int payloadOffset, int payloadLength, uint remoteAddress, ushort remotePort)
            {
                RemoteFlow? flow = IsClosed ? null : FindForReply(remoteAddress, remotePort);

                if (flow == null || payloadOffset < Ipv4Udp.Headroom || payloadLength < 0 || payloadOffset + payloadLength > buffer.Length)
                {
                    Interlocked.Increment(ref _router.Statistics._dropped);

                    return;
                }

                // The headers go into the room the relay left in front of the payload: from the game server, to the client.
                Span<byte> packet = buffer.AsSpan(payloadOffset - Ipv4Udp.Headroom, Ipv4Udp.Headroom + payloadLength);

                Ipv4Udp.WriteHeaders(packet, remoteAddress, remotePort, flow.LocalAddress, LocalPort, payloadLength, _router.NextIpIdentification());

                _router.Inject(packet, flow);
            }

            public void DeliverPacket(Span<byte> packet, in UdpPacketInfo info)
            {
                RemoteFlow? flow = IsClosed ? null : FindForReply(info.SourceAddress, info.SourcePort);

                if (flow == null || info.TotalLength > packet.Length)
                {
                    Interlocked.Increment(ref _router.Statistics._dropped);

                    return;
                }

                // It arrived addressed to the tunnel's inner address; the client is listening on its real one.
                Ipv4Udp.SetDestinationAddress(packet, flow.LocalAddress);

                _router.Inject(packet.Slice(0, info.TotalLength), flow);
            }

            public void RelayFaulted(RouterException error)
            {
                if (!IsClosed) _router.OnRelayFaulted(this, error);
            }
        }
    }
}
