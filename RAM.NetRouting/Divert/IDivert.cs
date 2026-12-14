using System;
using RAM.NetRouting.Interop;

namespace RAM.NetRouting.Divert
{
    /// <summary>Why a blocking receive returned without a packet.</summary>
    public enum DivertReceiveStatus
    {
        Ok,
        /// <summary>The handle was shut down; the loop should end.</summary>
        Closed,
        /// <summary>The packet did not fit the buffer and was cut short. Count it and move on.</summary>
        Truncated,
        /// <summary>Any other failure; <c>nativeError</c> says which.</summary>
        Error,
    }

    /// <summary>
    /// A network-layer handle: captured packets come out, packets to inject go in. This is the seam between the router
    /// and the driver; the tests put a scripted implementation behind it, production uses <see cref="WinDivertPacketDivert"/>.
    /// </summary>
    public interface IPacketDivert : IDisposable
    {
        /// <summary>Blocks until a packet arrives or the handle is shut down. Must not allocate.</summary>
        DivertReceiveStatus Receive(Span<byte> buffer, out int length, out WinDivertAddress address, out int nativeError);

        /// <summary>
        /// Injects a packet. Safe to call from several threads at once. The packet's checksums must be valid, or the
        /// matching flags in <paramref name="address"/> clear. Must not allocate.
        /// </summary>
        bool Send(ReadOnlySpan<byte> packet, in WinDivertAddress address, out int nativeError);

        /// <summary>Fills in the IPv4 and UDP checksums of <paramref name="packet"/> and marks them valid in <paramref name="address"/>.</summary>
        void CalcChecksums(Span<byte> packet, ref WinDivertAddress address);

        /// <summary>
        /// Stops capturing. <see cref="Receive"/> still returns the packets that were already queued and then
        /// <see cref="DivertReceiveStatus.Closed"/>; <see cref="Send"/> keeps working until the handle is disposed.
        /// </summary>
        void Shutdown();
    }

    /// <summary>A flow-layer or socket-layer handle: events only, nothing to inject.</summary>
    public interface IEventDivert : IDisposable
    {
        DivertReceiveStatus Receive(out WinDivertAddress address, out int nativeError);

        void Shutdown();
    }

    /// <summary>Opens the three handles the router works with.</summary>
    public interface IDivertFactory
    {
        /// <exception cref="RouterException">The driver could not be loaded or the handle could not be opened.</exception>
        IPacketDivert OpenNetwork(string filter);

        IEventDivert OpenSocket(string filter);

        IEventDivert OpenFlow(string filter);
    }
}
