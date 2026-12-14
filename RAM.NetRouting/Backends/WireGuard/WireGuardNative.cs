using System.Runtime.InteropServices;

namespace RAM.NetRouting.Backends.WireGuard
{
    /// <summary>RamWgStats in native/ram-wgtun/src/lib.rs.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct WireGuardStats
    {
        /// <summary>-1 until the first handshake completes.</summary>
        public long SecondsSinceHandshake;
        public ulong TxBytes;
        public ulong RxBytes;
        public float EstimatedLoss;
        public int EstimatedRttMs;
    }

    /// <summary>
    /// The functions exported by native/ram-wgtun (BoringTun). The names, constants and signatures here mirror
    /// src/lib.rs; <see cref="AbiVersion"/> must match RAMWG_ABI_VERSION there. "ram_wgtun" is resolved by
    /// <see cref="Interop.NativeAssets"/> to the copy embedded in this assembly.
    /// </summary>
    internal static unsafe partial class WireGuardNative
    {
        public const string Library = "ram_wgtun";

        public const uint AbiVersion = 1;

        public const int Done = 0;
        public const int WriteToNetwork = 1;
        public const int WriteToTunnelV4 = 4;
        public const int WriteToTunnelV6 = 6;

        public const int ErrorArgument = -1;
        public const int ErrorBuffer = -2;
        public const int ErrorPanic = -3;
        public const int ErrorWireGuard = -100;

        /// <summary>Handshakes went unanswered for so long that BoringTun gave the session up.</summary>
        public const int ErrorConnectionExpired = ErrorWireGuard - 15;

        /// <summary>What encryption adds to a packet.</summary>
        public const int DataOverhead = 32;

        private static readonly string[] WireGuardErrors =
        {
            "destination buffer too small", "incorrect packet length", "unexpected packet", "wrong packet type", "wrong index",
            "wrong key", "invalid timestamp", "replayed timestamp", "invalid MAC", "authentication failed", "invalid counter",
            "duplicate counter", "invalid packet", "no current session", "lock failed", "connection expired", "under load",
        };

        [LibraryImport(Library)]
        public static partial uint ramwg_abi_version();

        [LibraryImport(Library)]
        public static partial int ramwg_public_key(byte* privateKey, byte* publicKey);

        [LibraryImport(Library)]
        public static partial nint ramwg_tunnel_new(byte* privateKey, byte* peerPublicKey, byte* presharedKey, ushort keepaliveSeconds, uint index);

        [LibraryImport(Library)]
        public static partial void ramwg_tunnel_free(nint tunnel);

        [LibraryImport(Library)]
        public static partial int ramwg_encapsulate(nint tunnel, byte* src, nuint srcLength, byte* dst, nuint dstCapacity, nuint* written);

        [LibraryImport(Library)]
        public static partial int ramwg_decapsulate(nint tunnel, byte* src, nuint srcLength, byte* dst, nuint dstCapacity, nuint* written);

        [LibraryImport(Library)]
        public static partial int ramwg_tick(nint tunnel, byte* dst, nuint dstCapacity, nuint* written);

        [LibraryImport(Library)]
        public static partial int ramwg_handshake(nint tunnel, byte* dst, nuint dstCapacity, nuint* written, byte force);

        [LibraryImport(Library)]
        public static partial int ramwg_stats(nint tunnel, WireGuardStats* stats);

        public static string Describe(int code)
        {
            if (code >= 0) return "ok";

            switch (code)
            {
                case ErrorArgument: return "invalid argument";
                case ErrorBuffer: return "buffer too small";
                case ErrorPanic: return "internal error in the WireGuard library";
            }

            int index = ErrorWireGuard - code;

            return index >= 0 && index < WireGuardErrors.Length ? WireGuardErrors[index] : $"WireGuard error {code}";
        }
    }
}
