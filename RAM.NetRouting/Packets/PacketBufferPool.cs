using System.Buffers;

namespace RAM.NetRouting.Packets
{
    /// <summary>
    /// The one place packet buffers come from. Every loop that touches packets rents its buffers here once (or per
    /// connection) and reuses them, so forwarding a packet never allocates and the garbage collector has nothing to
    /// pause the game for.
    ///
    /// It is a pool of its own rather than <see cref="ArrayPool{T}.Shared"/> so that the rest of the process cannot
    /// drain it, and so its buffers are not trimmed away between bursts.
    /// </summary>
    public static class PacketBufferPool
    {
        /// <summary>Large enough for anything WinDivert can hand over (WINDIVERT_MTU_MAX).</summary>
        public const int CaptureSize = 40 + 0xFFFF;

        /// <summary>
        /// Large enough for any game datagram plus the headers put around it. Roblox stays under the usual 1500-byte
        /// MTU; the slack covers tunnel and proxy headers.
        /// </summary>
        public const int DatagramSize = 4096;

        private static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Create(maxArrayLength: 128 * 1024, maxArraysPerBucket: 256);

        public static byte[] Rent(int minimumLength) => Pool.Rent(minimumLength);

        public static void Return(byte[]? buffer)
        {
            if (buffer != null) Pool.Return(buffer);
        }
    }
}
