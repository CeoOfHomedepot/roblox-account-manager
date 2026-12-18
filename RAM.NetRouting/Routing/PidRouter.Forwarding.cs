using System;
using System.Diagnostics;
using System.Threading;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Routing
{
    // The loops that run for every packet and every socket event.
    //
    // Nothing in the per-packet path allocates: the capture buffer is rented once for the life of the loop, lookups
    // are array reads, relays rewrite headers in place, and held packets go into buffers from the same pool. Objects
    // are created per socket and per connection (a handful per game session), never per packet.
    public sealed partial class PidRouter
    {
        /// <summary>How many failed receives in a row mean the handle is broken rather than hiccuping.</summary>
        private const int MaxConsecutiveReceiveErrors = 32;

        private void CaptureLoop()
        {
            IPacketDivert network = _network!;
            byte[] buffer = PacketBufferPool.Rent(PacketBufferPool.CaptureSize);
            int consecutiveErrors = 0;

            try
            {
                while (true)
                {
                    DivertReceiveStatus status = network.Receive(buffer, out int length, out WinDivertAddress address, out int nativeError);

                    if (status == DivertReceiveStatus.Closed)
                    {
                        // Expected when the router is stopping. If the handle went away by itself the driver may still
                        // be diverting packets into a queue nobody reads: stop properly and say so.
                        if (IsRunning) Fault(new RouterException(RouterError.DriverFailure, $"The WinDivert handle closed unexpectedly (Windows error {nativeError}).", null, nativeError));

                        break;
                    }

                    if (status == DivertReceiveStatus.Truncated)
                    {
                        // Cannot happen with a buffer of WinDivert's own maximum, but must not kill the loop if it does.
                        Interlocked.Increment(ref Statistics._truncated);

                        continue;
                    }

                    if (status == DivertReceiveStatus.Error)
                    {
                        Interlocked.Increment(ref Statistics._receiveErrors);

                        if (++consecutiveErrors >= MaxConsecutiveReceiveErrors)
                        {
                            Fault(new RouterException(RouterError.DriverFailure, $"WinDivert stopped delivering packets (Windows error {nativeError}).", null, nativeError));

                            break;
                        }

                        continue;
                    }

                    consecutiveErrors = 0;

                    Interlocked.Increment(ref Statistics._captured);

                    try
                    {
                        HandleOutbound(network, buffer.AsSpan(0, length), ref address);
                    }
                    catch (Exception x)
                    {
                        // One packet that trips a bug must not take every client's connection down with it.
                        Interlocked.Increment(ref Statistics._dropped);

                        RaiseLog(RouterLogLevel.Error, $"A packet could not be processed and was dropped: {x}");
                    }
                }
            }
            catch (Exception x)
            {
                Fault(new RouterException(RouterError.Unknown, $"The capture loop failed: {x.Message}", x));
            }
            finally
            {
                PacketBufferPool.Return(buffer);
            }
        }

        /// <summary>Runs one packet through the hot path on the calling thread, so tests can measure exactly what it costs.</summary>
        internal void ProcessCaptured(Span<byte> packet, ref WinDivertAddress address) => HandleOutbound(_network!, packet, ref address);

        /// <summary>Decides what happens to one captured outbound packet. This is the hot path.</summary>
        private void HandleOutbound(IPacketDivert network, Span<byte> packet, ref WinDivertAddress address)
        {
            if (address.IPv6)
            {
                HandleIpv6(network, packet, in address);

                return;
            }

            // Anything that is not a readable UDP packet (a later fragment, mostly) cannot be tied to a socket.
            // And only Roblox's addresses are this router's business. The driver's filter already says so; this is
            // the same rule again for a filter that was widened or a driver that hands over more than it was asked.
            if (!Ipv4Udp.TryParse(packet, out UdpPacketInfo info) || OwnSockets.Contains(info.SourcePort) || !_options.Destinations.Contains(info.DestinationAddress))
            {
                Pass(network, packet, in address);

                return;
            }

            uint owner = ResolveOwner(ipv6: false, info.SourcePort, out bool undecided);

            if (undecided)
            {
                // Nobody is known to own this socket yet and somebody on this machine is isolated. Letting the packet
                // through could be exactly the leak isolation exists to prevent, so it waits for the driver's report.
                Interlocked.Increment(ref Statistics._awaitingOwner);

                return;
            }

            if (owner == PortOwners.NotSeen || !_routes.TryGetValue(owner, out ProcessRoute? route) || route.Policy.IsDirect)
            {
                Pass(network, packet, in address);

                return;
            }

            LocalSocket socket = GetSocket(info.SourcePort, route);
            RemoteFlow flow = socket.Find(info.DestinationAddress, info.DestinationPort) ?? socket.AddFlow(in info, in address, packet);

            socket.Touch();

            FlowRoute state = flow.Route;

            if (state == FlowRoute.Pending)
            {
                lock (flow)
                {
                    state = flow.Route;

                    // Still undecided: keep the packet. Whoever settles the route sends it, under this same lock,
                    // so held packets always leave before the ones that come after them.
                    if (state == FlowRoute.Pending)
                    {
                        if (flow.Hold(packet, in address, _options.MaxHeldPackets)) Interlocked.Increment(ref Statistics._held);
                        else Interlocked.Increment(ref Statistics._dropped);

                        return;
                    }
                }
            }

            Dispatch(network, socket, flow, state, packet, in info, in address);
        }

        private void Dispatch(IPacketDivert network, LocalSocket socket, RemoteFlow flow, FlowRoute state, Span<byte> packet, in UdpPacketInfo info, in WinDivertAddress address)
        {
            switch (state)
            {
                case FlowRoute.Direct:
                    Pass(network, packet, in address);
                    break;

                case FlowRoute.Relay:
                    IFlowRelay? relay = socket.Relay;

                    if (relay != null && relay.Send(packet, in info)) Interlocked.Increment(ref Statistics._relayed);
                    else
                    {
                        Interlocked.Increment(ref Statistics._dropped);

                        // A connection on a relay that no longer exists would drop packets for ever.
                        if (relay == null) FallBack(socket, flow);
                    }

                    break;

                default:
                    // Blocked: the relay of an isolated process is down. Nothing leaves; every so often the packet
                    // that would have been dropped is used to try the relay again instead.
                    Interlocked.Increment(ref Statistics._blocked);

                    if (socket.TryClaimRetry(_options.RelayRetryInterval)) RestartResolution(socket, flow, packet, in info);

                    break;
            }
        }

        /// <summary>
        /// IPv6 is not relayed. For an isolated process that would be a hole: its game traffic could leave over IPv6
        /// with the machine's own address. Dropping it makes the client use IPv4, which is routed.
        /// </summary>
        private void HandleIpv6(IPacketDivert network, Span<byte> packet, in WinDivertAddress address)
        {
            // (The router's own sockets are all IPv4, so there is nothing of ours to recognise here.)
            if (Ipv4Udp.TryGetIpv6UdpSourcePort(packet, out ushort port))
            {
                uint owner = ResolveOwner(ipv6: true, port, out bool undecided);

                if (undecided)
                {
                    Interlocked.Increment(ref Statistics._awaitingOwner);

                    return;
                }

                if (owner != PortOwners.NotSeen && _routes.TryGetValue(owner, out ProcessRoute? route) && route.Policy.Isolated)
                {
                    Interlocked.Increment(ref Statistics._ipv6Blocked);

                    return;
                }
            }
            else if (Volatile.Read(ref _isolatedRoutes) > 0)
            {
                // Game-port UDP whose sender cannot be told (its port is not readable): while any process is isolated
                // it may be one of them, so it is held back rather than let out with this PC's own address.
                Interlocked.Increment(ref Statistics._ipv6Blocked);

                return;
            }

            Pass(network, packet, in address);
        }

        /// <summary>Hands a captured packet back to Windows exactly as it was.</summary>
        private void Pass(IPacketDivert network, ReadOnlySpan<byte> packet, in WinDivertAddress address)
        {
            if (network.Send(packet, in address, out _)) Interlocked.Increment(ref Statistics._passed);
            else Interlocked.Increment(ref Statistics._sendErrors);
        }

        /// <summary>
        /// Which process owns a local UDP port. Normally a single array read. Only the first packets of a socket can
        /// find the slot empty, when they overtake the driver's report about that socket. The very first one waits
        /// a moment for the report. If it still has not come:
        ///
        ///   while some process is isolated   the packets are held back (<paramref name="undecided"/>) for a grace
        ///                                    period, because passing them could be that process's traffic leaving
        ///                                    by the wrong road; a client just resends its connection request
        ///   otherwise, or after the grace    the port is marked as nobody's and its packets pass from then on
        /// </summary>
        private uint ResolveOwner(bool ipv6, ushort port, out bool undecided)
        {
            undecided = false;

            uint owner = _owners.Read(ipv6, port);

            if (owner == PortOwners.NotReported) return PortOwners.NotSeen;
            if (owner != PortOwners.NotSeen) return owner;

            // With nothing to route the answer changes nothing, so do not make anyone wait for it.
            if (_routes.IsEmpty) return PortOwners.NotSeen;

            // Only the first packet spins; while a port is being waited on, the rest are decided at once.
            if (!_owners.IsWaiting(ipv6, port))
            {
                long deadline = Stopwatch.GetTimestamp() + _ownerLookupTicks;
                SpinWait spin = default;

                do
                {
                    spin.SpinOnce(sleep1Threshold: -1); // yield, but never sleep: a sleep is a whole timer tick

                    owner = _owners.Read(ipv6, port);

                    if (owner != PortOwners.NotSeen) return owner == PortOwners.NotReported ? PortOwners.NotSeen : owner;
                }
                while (Stopwatch.GetTimestamp() < deadline);
            }

            if (Volatile.Read(ref _isolatedRoutes) > 0 && _owners.WithinGrace(ipv6, port, _ownerGraceMs))
            {
                undecided = true;

                return PortOwners.NotSeen;
            }

            if (_owners.GiveUp(ipv6, port)) Interlocked.Increment(ref Statistics._unknownOwner);

            return PortOwners.NotSeen;
        }

        private LocalSocket GetSocket(ushort port, ProcessRoute route)
        {
            LocalSocket? socket = Volatile.Read(ref _sockets[port]);

            if (socket != null && ReferenceEquals(socket.Owner, route) && !socket.IsClosed) return socket;

            // A new socket on this port: another process's, or the same process under a new policy.
            LocalSocket created = new LocalSocket(this, route, port);

            Interlocked.Exchange(ref _sockets[port], created)?.Close();

            return created;
        }

        // ---- socket and flow events ----------------------------------------------------------------------------

        private void EventLoop(IEventDivert? source, string name)
        {
            int consecutiveErrors = 0;

            try
            {
                while (source != null)
                {
                    DivertReceiveStatus status = source.Receive(out WinDivertAddress address, out int nativeError);

                    if (status == DivertReceiveStatus.Closed) break;

                    if (status != DivertReceiveStatus.Ok)
                    {
                        if (++consecutiveErrors >= MaxConsecutiveReceiveErrors)
                        {
                            RaiseLog(RouterLogLevel.Error, $"WinDivert stopped delivering {name} events (Windows error {nativeError}).");

                            break;
                        }

                        continue;
                    }

                    consecutiveErrors = 0;

                    HandleEvent(in address);
                }
            }
            catch (Exception x)
            {
                RaiseLog(RouterLogLevel.Error, $"The {name} event loop failed: {x}");
            }

            // One source of ownership reports is enough to keep going; with neither, new sockets can no longer be
            // attributed and isolated processes would leak. Stop loudly rather than route wrongly.
            if (Interlocked.Decrement(ref _eventLoopsAlive) == 0 && IsRunning)
                Fault(new RouterException(RouterError.DriverFailure, "WinDivert stopped reporting which process owns which socket."));
        }

        internal void HandleEvent(in WinDivertAddress address)
        {
            const byte ProtocolUdp = 17;

            if (address.Protocol != ProtocolUdp) return;

            ushort port = address.LocalPort;
            uint pid = address.ProcessId;
            bool ipv6 = address.IPv6;

            if (port == 0) return;

            switch (address.Event)
            {
                case WinDivertEvent.SocketBind:
                    // Before the owner is recorded: when the first packet finds the owner, the route must be there.
                    RouteByName(pid);
                    OnOwnerReported(ipv6, port, pid, address.EndpointId);
                    break;

                case WinDivertEvent.SocketConnect:
                case WinDivertEvent.FlowEstablished:
                    RouteByName(pid);
                    OnOwnerReported(ipv6, port, pid, bindEndpoint: 0);
                    break;

                case WinDivertEvent.SocketClose:
                    // The port is free: forget its owner, so the next socket to get this number starts unknown
                    // instead of inheriting the last one's route, and close the relay that served it.
                    if (_owners.Closed(ipv6, port, pid, address.EndpointId, address.RemotePort)) CloseSocket(port, s => s.ProcessId == pid);

                    break;

                case WinDivertEvent.FlowDeleted:
                    if (!ipv6 && address.TryGetRemoteIPv4(out uint remote))
                    {
                        LocalSocket? socket = Volatile.Read(ref _sockets[port]);

                        if (socket != null && socket.ProcessId == pid) socket.RemoveIdleFlow(remote, address.RemotePort);
                    }

                    break;
            }
        }

        private void OnOwnerReported(bool ipv6, ushort port, uint pid, ulong bindEndpoint)
        {
            _owners.Report(ipv6, port, pid, bindEndpoint, out uint previousV4, out bool v4Changed);

            // Only IPv4 is relayed, so only a change of the IPv4 port's owner concerns the relays.
            if (!v4Changed) return;

            // The port changed hands: whatever was tracked for the previous owner's socket is over.
            CloseSocket(port, s => s.ProcessId != pid);

            if (previousV4 == PortOwners.NotReported && _routes.ContainsKey(pid))
            {
                // The report came after the grace period had run out, so the socket's first packets went out
                // directly. From here on it is routed; the client retries its connection attempt and that goes the right way.
                Interlocked.Increment(ref Statistics._lateOwner);

                RaiseLog(RouterLogLevel.Warning, $"Process {pid}: socket :{port} was reported after its first packets had left. Those took the normal route.");
            }
        }

        private void CloseSocket(ushort port, Func<LocalSocket, bool> when)
        {
            LocalSocket? socket = Volatile.Read(ref _sockets[port]);

            if (socket != null && when(socket) && Interlocked.CompareExchange(ref _sockets[port], null, socket) == socket)
                socket.Close();
        }

        // ---- replies from relays -------------------------------------------------------------------------------

        /// <summary>Gives a finished inbound packet to Windows as if it had just arrived from the game server.</summary>
        private void Inject(Span<byte> packet, RemoteFlow flow)
        {
            IPacketDivert? network = _network;

            if (network == null || !IsRunning) return;

            WinDivertAddress address = default;

            address.Layer = WinDivertLayer.Network;
            address.Event = WinDivertEvent.NetworkPacket;
            address.Outbound = false;

            // Inbound packets must name the adapter they "arrived" on: the one the client's packets left through.
            address.IfIdx = flow.InterfaceIndex;
            address.SubIfIdx = flow.SubInterfaceIndex;

            // The headers were written or rewritten here, so both checksums are stale. Windows validates them on
            // packets it believes came from the wire (there is no network card to have done it), and silently
            // drops the packet if they are wrong.
            network.CalcChecksums(packet, ref address);

            if (network.Send(packet, in address, out _)) Interlocked.Increment(ref Statistics._injected);
            else Interlocked.Increment(ref Statistics._sendErrors);
        }

        private ushort NextIpIdentification() => (ushort)Interlocked.Increment(ref _ipIdentification);
    }
}
