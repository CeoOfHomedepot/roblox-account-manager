using System;
using System.Runtime.InteropServices;
using System.Threading;
using RAM.NetRouting.Interop;

namespace RAM.NetRouting.Divert
{
    /// <summary>Opens real WinDivert handles. Needs an elevated process.</summary>
    public sealed class WinDivertFactory : IDivertFactory
    {
        // A game packet that has waited a second is worth nothing; dropping it beats delivering it late.
        private const ulong QueueLength = 8192;
        private const ulong QueueTimeMs = 1000;
        private const ulong QueueSizeBytes = 8 * 1024 * 1024;

        public IPacketDivert OpenNetwork(string filter)
        {
            nint handle = Open(filter, WinDivertLayer.Network, WinDivertOpenFlags.None);

            // Best effort: the defaults work, these only give more room before the driver starts dropping.
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueLength, QueueLength);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueTime, QueueTimeMs);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueSize, QueueSizeBytes);

            return new WinDivertPacketDivert(handle);
        }

        // Sniff is what makes these two observers. Without it a socket-layer handle BLOCKS every operation it matches,
        // which here would mean no program on the machine could open a UDP socket.
        public IEventDivert OpenSocket(string filter) =>
            new WinDivertEventDivert(Open(filter, WinDivertLayer.Socket, WinDivertOpenFlags.Sniff | WinDivertOpenFlags.RecvOnly));

        public IEventDivert OpenFlow(string filter) =>
            new WinDivertEventDivert(Open(filter, WinDivertLayer.Flow, WinDivertOpenFlags.Sniff | WinDivertOpenFlags.RecvOnly));

        private static nint Open(string filter, WinDivertLayer layer, WinDivertOpenFlags flags)
        {
            NativeAssets.EnsureWinDivert();

            nint handle = WinDivertNative.WinDivertOpen(filter, layer, WinDivertNative.PriorityDefault, (ulong)flags);

            if (handle != WinDivertNative.InvalidHandle && handle != 0) return handle;

            throw DescribeOpenFailure(Marshal.GetLastPInvokeError(), layer, filter);
        }

        /// <summary>Turns WinDivertOpen's Win32 error into something a person can act on.</summary>
        internal static RouterException DescribeOpenFailure(int error, WinDivertLayer layer, string filter)
        {
            switch (error)
            {
                case WinDivertNative.ErrorAccessDenied:
                    return new RouterException(RouterError.NotElevated, "Per-process routing needs administrator rights: the WinDivert driver can only be used by an elevated process.", null, error);

                case WinDivertNative.ErrorFileNotFound:
                    return new RouterException(RouterError.DriverFilesUnavailable, "WinDivert64.sys was not found next to WinDivert.dll. Antivirus software sometimes removes it; check its quarantine.", null, error);

                case WinDivertNative.ErrorInvalidImageHash:
                    return new RouterException(RouterError.DriverSignatureRejected, "Windows rejected the WinDivert driver's digital signature.", null, error);

                case WinDivertNative.ErrorDriverFailedPriorUnload:
                    return new RouterException(RouterError.DriverVersionConflict, "Another program has loaded a different version of the WinDivert driver. Close that program (or restart Windows) and try again.", null, error);

                case WinDivertNative.ErrorDriverBlocked:
                    return new RouterException(RouterError.DriverBlocked, "The WinDivert driver was blocked. Security software does this, and so do virtual machines that do not allow drivers.", null, error);

                case WinDivertNative.EptSNotRegistered:
                    return new RouterException(RouterError.FilteringEngineDisabled, "The Windows 'Base Filtering Engine' service is disabled. Per-process routing cannot work without it.", null, error);

                case WinDivertNative.ErrorInvalidParameter:
                    return new RouterException(RouterError.InvalidFilter, $"WinDivert rejected the {layer} filter \"{filter}\".", null, error);

                default:
                    return new RouterException(RouterError.DriverFailure, $"WinDivert could not be opened at the {layer} layer (Windows error {error}: {Marshal.GetPInvokeErrorMessage(error)}).", null, error);
            }
        }

        /// <summary>
        /// Checks a filter string without the driver. Returns null when it is valid, otherwise WinDivert's complaint.
        /// </summary>
        public static unsafe string? ValidateFilter(string filter, WinDivertLayer layer)
        {
            NativeAssets.EnsureWinDivert();

            byte* error = null;
            uint position = 0;

            if (WinDivertNative.WinDivertHelperCompileFilter(filter, layer, null, 0, &error, &position)) return null;

            return $"{Marshal.PtrToStringUTF8((nint)error) ?? "invalid filter"} (at character {position})";
        }

        /// <summary>
        /// Whether the driver would hand a packet to a handle opened with this filter. Evaluated by WinDivert's own
        /// code, without the driver: the way to know what a filter captures on a machine where it cannot be loaded.
        /// </summary>
        public static unsafe bool WouldCapture(string filter, ReadOnlySpan<byte> packet, in WinDivertAddress address)
        {
            NativeAssets.EnsureWinDivert();

            WinDivertAddress copy = address;

            fixed (byte* data = packet)
                return WinDivertNative.WinDivertHelperEvalFilter(filter, data, (uint)packet.Length, &copy);
        }
    }

    internal abstract class WinDivertHandle : IDisposable
    {
        private nint _handle;
        private int _shutdown;

        protected WinDivertHandle(nint handle) => _handle = handle;

        protected nint Handle => _handle;

        protected bool IsShutdown => Volatile.Read(ref _shutdown) != 0;

        public void Shutdown()
        {
            if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;

            nint handle = _handle;

            // Receiving only: the driver stops queueing, hands over what it had already queued, and then fails the
            // receive with ERROR_NO_DATA. Sending stays possible so that those last packets can still be re-injected.
            if (handle != 0) WinDivertNative.WinDivertShutdown(handle, WinDivertShutdown.Recv);
        }

        /// <summary>Maps a failed WinDivertRecv onto what the loop should do about it.</summary>
        protected DivertReceiveStatus ClassifyReceiveFailure(int error)
        {
            if (IsShutdown) return DivertReceiveStatus.Closed;

            switch (error)
            {
                case WinDivertNative.ErrorNoData:
                case WinDivertNative.ErrorInvalidHandle:
                case WinDivertNative.ErrorOperationAborted:
                    return DivertReceiveStatus.Closed;

                case WinDivertNative.ErrorInsufficientBuffer:
                    return DivertReceiveStatus.Truncated;

                default:
                    return DivertReceiveStatus.Error;
            }
        }

        public void Dispose()
        {
            Shutdown();

            nint handle = Interlocked.Exchange(ref _handle, 0);

            if (handle != 0) WinDivertNative.WinDivertClose(handle);
        }
    }

    internal sealed unsafe class WinDivertPacketDivert : WinDivertHandle, IPacketDivert
    {
        public WinDivertPacketDivert(nint handle) : base(handle) { }

        public DivertReceiveStatus Receive(Span<byte> buffer, out int length, out WinDivertAddress address, out int nativeError)
        {
            uint received = 0;
            bool ok;

            address = default;

            fixed (byte* packet = buffer)
            fixed (WinDivertAddress* addr = &address)
                ok = WinDivertNative.WinDivertRecv(Handle, packet, (uint)buffer.Length, &received, addr);

            length = (int)received;

            if (ok)
            {
                nativeError = 0;

                return DivertReceiveStatus.Ok;
            }

            nativeError = Marshal.GetLastPInvokeError();

            return ClassifyReceiveFailure(nativeError);
        }

        public bool Send(ReadOnlySpan<byte> packet, in WinDivertAddress address, out int nativeError)
        {
            nint handle = Handle;

            if (handle == 0)
            {
                nativeError = WinDivertNative.ErrorInvalidHandle;

                return false;
            }

            bool ok;

            fixed (byte* data = packet)
            fixed (WinDivertAddress* addr = &address)
                ok = WinDivertNative.WinDivertSend(handle, data, (uint)packet.Length, null, addr);

            nativeError = ok ? 0 : Marshal.GetLastPInvokeError();

            return ok;
        }

        public void CalcChecksums(Span<byte> packet, ref WinDivertAddress address)
        {
            fixed (byte* data = packet)
            fixed (WinDivertAddress* addr = &address)
                WinDivertNative.WinDivertHelperCalcChecksums(data, (uint)packet.Length, addr, 0);
        }
    }

    internal sealed unsafe class WinDivertEventDivert : WinDivertHandle, IEventDivert
    {
        public WinDivertEventDivert(nint handle) : base(handle) { }

        public DivertReceiveStatus Receive(out WinDivertAddress address, out int nativeError)
        {
            bool ok;

            address = default;

            // Events carry no data; everything is in the address.
            fixed (WinDivertAddress* addr = &address)
                ok = WinDivertNative.WinDivertRecv(Handle, null, 0, null, addr);

            if (ok)
            {
                nativeError = 0;

                return DivertReceiveStatus.Ok;
            }

            nativeError = Marshal.GetLastPInvokeError();

            return ClassifyReceiveFailure(nativeError);
        }
    }
}
