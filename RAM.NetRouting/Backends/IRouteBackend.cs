using System;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends
{
    public enum RouteBackendKind
    {
        /// <summary>The normal route: packets leave the way Windows would have sent them anyway.</summary>
        Direct,
        Socks5,
        WireGuard,

        /// <summary>Every packet over several routes at once, to a relay that removes the duplicates.</summary>
        Multipath,

        /// <summary>Through the user's own entry and exit relays (ram-relayd), over one or more paths at once.</summary>
        Relay,
    }

    /// <summary>
    /// One way of getting a process's game traffic to the server. An instance stands for one exit point: one proxy
    /// account, one tunnel. Give two processes the same instance and they leave through the same address; give them
    /// different instances and they do not.
    /// </summary>
    public interface IRouteBackend : IAsyncDisposable
    {
        /// <summary>Identifies this exit in logs and in the probe cache, e.g. "socks5://203.0.113.9:1080".</summary>
        string Name { get; }

        RouteBackendKind Kind { get; }

        /// <summary>
        /// Opens the relay for one local UDP socket of a routed process. Replies arriving through the relay are handed
        /// to <paramref name="sink"/>. Never called for <see cref="RouteBackendKind.Direct"/>.
        /// </summary>
        /// <exception cref="RouterException">The relay could not be set up; the error says why.</exception>
        ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken);

        /// <summary>
        /// Opens a throwaway UDP path to <paramref name="address"/>:<paramref name="port"/> through this backend, for
        /// measuring it before any game traffic is committed to it.
        /// </summary>
        ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken);
    }

    /// <summary>The sending half of a relay, used from the capture loop for every outgoing packet of its socket.</summary>
    public interface IFlowRelay : IDisposable
    {
        /// <summary>
        /// Sends one captured packet through the relay. <paramref name="packet"/> is the whole IPv4 packet and belongs to
        /// the relay for the duration of the call: it may overwrite the headers to avoid copying the payload.
        /// Must not block and must not allocate. False means the packet was dropped.
        /// </summary>
        bool Send(Span<byte> packet, in UdpPacketInfo info);
    }

    /// <summary>Where a relay delivers what comes back. Implemented by the router; one per local socket.</summary>
    public interface IRelaySink
    {
        /// <summary>The routed process's local UDP port.</summary>
        ushort LocalPort { get; }

        /// <summary>
        /// A datagram from <paramref name="remoteAddress"/>:<paramref name="remotePort"/>. Its payload is in
        /// <paramref name="buffer"/> at <paramref name="payloadOffset"/>, with at least <see cref="Ipv4Udp.Headroom"/>
        /// bytes before it that the sink overwrites with the packet headers. The buffer is the relay's again on return.
        /// </summary>
        void DeliverDatagram(byte[] buffer, int payloadOffset, int payloadLength, uint remoteAddress, ushort remotePort);

        /// <summary>
        /// A whole IPv4 UDP packet from the far side of a tunnel, still addressed to the tunnel's inner address.
        /// The sink re-addresses it to the client in place.
        /// </summary>
        void DeliverPacket(Span<byte> packet, in UdpPacketInfo info);

        /// <summary>The relay stopped working and will not deliver anything more.</summary>
        void RelayFaulted(RouterException error);
    }

    /// <summary>A UDP path to one destination, for probing. Not on the hot path; it may allocate.</summary>
    public interface IProbeChannel : IAsyncDisposable
    {
        ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

        /// <summary>Waits for the next datagram from the destination and returns its length.</summary>
        ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    }
}
