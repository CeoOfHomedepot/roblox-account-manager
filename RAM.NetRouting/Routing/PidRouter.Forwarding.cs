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

                    if (status == DivertReceiveStatus.Closed) break;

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
            if (!Ipv4Udp.TryParse(packet, out UdpPacketInfo info) || OwnSockets.Contains(info.SourcePort))
            {
                Pass(network, packet, in address);

                return;
            }

            uint owner = ResolveOwner(info.SourcePort);

            if (owner == OwnerNotSeen || !_routes.TryGetValue(owner, out ProcessRoute? route) || route.Policy.IsDirect)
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
                    else Interlocked.Increment(ref Statistics._dropped);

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
            if (Ipv4Udp.TryGetIpv6UdpSourcePort(packet, out ushort port) && !OwnSockets.Contains(port))
            {
                uint owner = ResolveOwner(port);

                if (owner != OwnerNotSeen && _routes.TryGetValue(owner, out ProcessRoute? route) && route.Policy.Isolated)
                {
                    Interlocked.Increment(ref Statistics._ipv6Blocked);

                    return;
                }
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
        /// Which process owns a local UDP port. Normally a single array read. Only the very first packet of a socket
        /// can find the slot empty, when it overtakes the driver's report about that socket; it then waits a moment
        /// for the report. If none comes the port is marked so that later packets do not wait again.
        /// </summary>
        private uint ResolveOwner(ushort port)
        {
            uint owner = Volatile.Read(ref _portOwner[port]);

            if (owner == OwnerNotReported) return OwnerNotSeen;
            if (owner != OwnerNotSeen) return owner;

            // With nothing to route the answer changes nothing, so do not make anyone wait for it.
            if (_routes.IsEmpty) return OwnerNotSeen;

            long deadline = Stopwatch.GetTimestamp() + _ownerLookupTicks;
            SpinWait spin = default;

            do
            {
                spin.SpinOnce(sleep1Threshold: -1); // yield, but never sleep: a sleep is a whole timer tick

                owner = Volatile.Read(ref _portOwner[port]);

                if (owner != OwnerNotSeen) return owner == OwnerNotReported ? OwnerNotSeen : owner;
            }
            while (Stopwatch.GetTimestamp() < deadline);

            if (Interlocked.CompareExchange(ref _portOwner[port], OwnerNotReported, OwnerNotSeen) == OwnerNotSeen)
                Interlocked.Increment(ref Statistics._unknownOwner);

            return OwnerNotSeen;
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

            if (port == 0) return;

            switch (address.Event)
            {
                case WinDivertEvent.SocketBind:
                    Volatile.Write(ref _portEndpoint[port], address.EndpointId);
                    SetOwner(port, pid);
                    break;

                case WinDivertEvent.SocketConnect:
                case WinDivertEvent.FlowEstablished:
                    SetOwner(port, pid);
                    break;

                case WinDivertEvent.SocketClose:
                    OnSocketClosed(port, pid, in address);
                    break;

                case WinDivertEvent.FlowDeleted:
                    if (address.TryGetRemoteIPv4(out uint remote))
                    {
                        LocalSocket? socket = Volatile.Read(ref _sockets[port]);

                        if (socket != null && socket.ProcessId == pid) socket.RemoveIdleFlow(remote, address.RemotePort);
                    }

                    break;
            }
        }

        private void SetOwner(ushort port, uint pid)
        {
            if (pid == 0) return;

            uint previous = Interlocked.Exchange(ref _portOwner[port], pid);

            if (previous == pid) return;

            // The port changed hands: whatever was tracked for the previous owner's socket is over.
            LocalSocket? socket = Volatile.Read(ref _sockets[port]);

            if (socket != null && socket.ProcessId != pid && Interlocked.CompareExchange(ref _sockets[port], null, socket) == socket)
                socket.Close();

            if (previous == OwnerNotReported && _routes.ContainsKey(pid))
            {
                // The report lost the race against the socket's first packets, which therefore went out directly.
                // From here on the socket is routed; the client retries its connection attempt and that goes the right way.
                Interlocked.Increment(ref Statistics._lateOwner);

                RaiseLog(RouterLogLevel.Warning, $"Process {pid}: socket :{port} was reported after its first packets had left. Those took the normal route.");
            }
        }

        /// <summary>
        /// A close event. Ownership is deliberately NOT cleared: a port only stops being a routed process's when
        /// another process binds it or the process exits. Forgetting an owner too early would let an isolated
        /// process's packets out unrouted; remembering one too long costs nothing, since a closed socket sends nothing.
        /// What does end here is the relay that served the socket.
        /// </summary>
        private void OnSocketClosed(ushort port, uint pid, in WinDivertAddress address)
        {
            ulong boundBy = Volatile.Read(ref _portEndpoint[port]);

            // Connected UDP sockets also report the end of each "connection". Only the end of the binding itself
            // means the socket is gone: the same endpoint that bound it, or failing that a close without a remote side.
            bool bindingReleased = boundBy != 0 ? address.EndpointId == boundBy : address.RemotePort == 0;

            if (!bindingReleased) return;

            LocalSocket? socket = Volatile.Read(ref _sockets[port]);

            if (socket != null && socket.ProcessId == pid && Interlocked.CompareExchange(ref _sockets[port], null, socket) == socket)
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
