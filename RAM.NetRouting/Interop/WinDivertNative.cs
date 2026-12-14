using System;
using System.Runtime.InteropServices;

namespace RAM.NetRouting.Interop
{
    /// <summary>WINDIVERT_LAYER (windivert.h, 2.2).</summary>
    public enum WinDivertLayer
    {
        Network = 0,
        NetworkForward = 1,
        Flow = 2,
        Socket = 3,
        Reflect = 4,
    }

    /// <summary>WINDIVERT_EVENT.</summary>
    public enum WinDivertEvent : byte
    {
        NetworkPacket = 0,
        FlowEstablished = 1,
        FlowDeleted = 2,
        SocketBind = 3,
        SocketConnect = 4,
        SocketListen = 5,
        SocketAccept = 6,
        SocketClose = 7,
        ReflectOpen = 8,
        ReflectClose = 9,
    }

    [Flags]
    public enum WinDivertOpenFlags : ulong
    {
        None = 0,
        /// <summary>Copy instead of divert: the original packet or event goes on untouched.</summary>
        Sniff = 0x0001,
        Drop = 0x0002,
        RecvOnly = 0x0004,
        SendOnly = 0x0008,
        NoInstall = 0x0010,
        Fragments = 0x0020,
    }

    internal enum WinDivertParam
    {
        QueueLength = 0,
        QueueTime = 1,
        QueueSize = 2,
        VersionMajor = 3,
        VersionMinor = 4,
    }

    internal enum WinDivertShutdown
    {
        Recv = 1,
        Send = 2,
        Both = 3,
    }

    /// <summary>
    /// WINDIVERT_ADDRESS: 80 bytes. The first 16 are common; the rest is a union whose meaning depends on the layer
    /// (<see cref="IfIdx"/>/<see cref="SubIfIdx"/> at the network layer, the endpoint and 5-tuple fields at the
    /// flow and socket layers). Addresses and ports in it are in host byte order.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    public unsafe struct WinDivertAddress
    {
        public const int Size = 80;

        private const uint SniffedBit = 1u << 16;
        private const uint OutboundBit = 1u << 17;
        private const uint LoopbackBit = 1u << 18;
        private const uint ImpostorBit = 1u << 19;
        private const uint IPv6Bit = 1u << 20;
        private const uint IPChecksumBit = 1u << 21;
        private const uint TCPChecksumBit = 1u << 22;
        private const uint UDPChecksumBit = 1u << 23;

        /// <summary>When the packet or event was captured (QueryPerformanceCounter clock).</summary>
        [FieldOffset(0)] public long Timestamp;

        // Layer:8, Event:8, then one bit per flag (the C header packs them into one UINT32, lowest bit first).
        [FieldOffset(8)] private uint _bits;
        [FieldOffset(12)] private uint _reserved;

        // WINDIVERT_DATA_NETWORK
        [FieldOffset(16)] public uint IfIdx;
        [FieldOffset(20)] public uint SubIfIdx;

        // WINDIVERT_DATA_FLOW and WINDIVERT_DATA_SOCKET (identical layout)
        [FieldOffset(16)] public ulong EndpointId;
        [FieldOffset(24)] public ulong ParentEndpointId;
        [FieldOffset(32)] public uint ProcessId;
        [FieldOffset(36)] private fixed uint _localAddr[4];
        [FieldOffset(52)] private fixed uint _remoteAddr[4];
        [FieldOffset(68)] public ushort LocalPort;
        [FieldOffset(70)] public ushort RemotePort;
        [FieldOffset(72)] public byte Protocol;

        public WinDivertLayer Layer
        {
            readonly get => (WinDivertLayer)(_bits & 0xFF);
            set => _bits = (_bits & ~0xFFu) | ((uint)value & 0xFF);
        }

        public WinDivertEvent Event
        {
            readonly get => (WinDivertEvent)((_bits >> 8) & 0xFF);
            set => _bits = (_bits & ~0xFF00u) | (((uint)value & 0xFF) << 8);
        }

        public bool Sniffed { readonly get => (_bits & SniffedBit) != 0; set => SetBit(SniffedBit, value); }
        public bool Outbound { readonly get => (_bits & OutboundBit) != 0; set => SetBit(OutboundBit, value); }
        public bool Loopback { readonly get => (_bits & LoopbackBit) != 0; set => SetBit(LoopbackBit, value); }
        public bool Impostor { readonly get => (_bits & ImpostorBit) != 0; set => SetBit(ImpostorBit, value); }
        public bool IPv6 { readonly get => (_bits & IPv6Bit) != 0; set => SetBit(IPv6Bit, value); }
        public bool IPChecksum { readonly get => (_bits & IPChecksumBit) != 0; set => SetBit(IPChecksumBit, value); }
        public bool TCPChecksum { readonly get => (_bits & TCPChecksumBit) != 0; set => SetBit(TCPChecksumBit, value); }
        public bool UDPChecksum { readonly get => (_bits & UDPChecksumBit) != 0; set => SetBit(UDPChecksumBit, value); }

        private void SetBit(uint bit, bool on) => _bits = on ? _bits | bit : _bits & ~bit;

        /// <summary>
        /// The local IPv4 address of a flow or socket event, as a number (1.2.3.4 is 0x01020304). False for IPv6.
        /// IPv4 arrives IPv4-mapped (::ffff:a.b.c.d); an unbound socket reports all zeroes, which is IPv4 "any" here.
        /// </summary>
        public readonly bool TryGetLocalIPv4(out uint address)
        {
            fixed (uint* a = _localAddr) return TryMapped(a, out address);
        }

        /// <summary>The remote IPv4 address of a flow or socket event; see <see cref="TryGetLocalIPv4"/>.</summary>
        public readonly bool TryGetRemoteIPv4(out uint address)
        {
            fixed (uint* a = _remoteAddr) return TryMapped(a, out address);
        }

        internal void SetLocalIPv4(uint address)
        {
            _localAddr[0] = address; _localAddr[1] = 0xFFFF; _localAddr[2] = 0; _localAddr[3] = 0;
        }

        internal void SetRemoteIPv4(uint address)
        {
            _remoteAddr[0] = address; _remoteAddr[1] = 0xFFFF; _remoteAddr[2] = 0; _remoteAddr[3] = 0;
        }

        private static bool TryMapped(uint* a, out uint address)
        {
            address = a[0];

            if (a[2] != 0 || a[3] != 0) return false;

            return a[1] == 0xFFFF || (a[1] == 0 && a[0] == 0);
        }
    }

    /// <summary>
    /// The WinDivert 2.2 functions this library uses. "WinDivert" is resolved by <see cref="NativeAssets"/> to the copy it
    /// extracted and verified, never by the normal DLL search.
    /// </summary>
    internal static unsafe partial class WinDivertNative
    {
        public const string Library = "WinDivert";

        public const short PriorityDefault = 0;

        /// <summary>WINDIVERT_MTU_MAX: no packet WinDivert hands over is larger.</summary>
        public const int MtuMax = 40 + 0xFFFF;

        public const ulong HelperNoIpChecksum = 1;
        public const ulong HelperNoUdpChecksum = 16;

        public static readonly nint InvalidHandle = -1;

        // Win32 errors WinDivert documents for its calls.
        public const int ErrorFileNotFound = 2;
        public const int ErrorAccessDenied = 5;
        public const int ErrorInvalidParameter = 87;
        public const int ErrorInsufficientBuffer = 122;
        public const int ErrorNoData = 232;
        public const int ErrorInvalidImageHash = 577;
        public const int ErrorDriverFailedPriorUnload = 654;
        public const int ErrorOperationAborted = 995;
        public const int ErrorHostUnreachable = 1232;
        public const int ErrorDriverBlocked = 1275;
        public const int ErrorInvalidHandle = 6;
        public const int EptSNotRegistered = 1753;

        [LibraryImport(Library, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint WinDivertOpen(string filter, WinDivertLayer layer, short priority, ulong flags);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertRecv(nint handle, byte* packet, uint packetLen, uint* recvLen, WinDivertAddress* address);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertSend(nint handle, byte* packet, uint packetLen, uint* sendLen, WinDivertAddress* address);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertShutdown(nint handle, WinDivertShutdown how);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertClose(nint handle);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertSetParam(nint handle, WinDivertParam param, ulong value);

        [LibraryImport(Library, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertGetParam(nint handle, WinDivertParam param, ulong* value);

        /// <summary>Recomputes the IPv4 and UDP checksums in place and marks them valid in <paramref name="address"/>.</summary>
        [LibraryImport(Library)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertHelperCalcChecksums(byte* packet, uint packetLen, WinDivertAddress* address, ulong flags);

        /// <summary>Compiles a filter without opening a handle; needs neither the driver nor elevation.</summary>
        [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertHelperCompileFilter(string filter, WinDivertLayer layer, byte* obj, uint objLen, byte** errorStr, uint* errorPos);

        /// <summary>Whether a packet would match a filter; needs neither the driver nor elevation.</summary>
        [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool WinDivertHelperEvalFilter(string filter, byte* packet, uint packetLen, WinDivertAddress* address);
    }
}
