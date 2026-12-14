using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace RAM.NetRouting.Interop
{
    /// <summary>
    /// One snapshot of which process owns which UDP port, taken once when the router starts.
    ///
    /// WinDivert reports sockets as they are opened, and cannot report the ones that were open before it was
    /// listening. This fills that gap for clients that were already running. It is never used while packets are
    /// flowing: from the first event onwards the driver's own reports are both faster and exact.
    /// </summary>
    internal static unsafe partial class IpHelper
    {
        private const int AF_INET = 2;
        private const int UDP_TABLE_OWNER_PID = 1;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        [LibraryImport("iphlpapi.dll")]
        private static partial int GetExtendedUdpTable(byte* table, int* size, [MarshalAs(UnmanagedType.Bool)] bool order, int addressFamily, int tableClass, int reserved);

        /// <summary>Calls <paramref name="visit"/> with (local port, process ID) for every bound IPv4 UDP socket.</summary>
        /// <returns>How many sockets were reported, or -1 if Windows would not provide the table.</returns>
        public static int VisitUdpOwners(Action<ushort, uint> visit)
        {
            int size = 0;

            // The table can grow between asking for its size and reading it; a few tries settle it.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int result = GetExtendedUdpTable(null, &size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);

                if (result != ERROR_INSUFFICIENT_BUFFER || size <= 0) return result == 0 ? 0 : -1;

                size += 1024;

                byte[] table = new byte[size];

                fixed (byte* p = table)
                    result = GetExtendedUdpTable(p, &size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);

                if (result == ERROR_INSUFFICIENT_BUFFER) continue;
                if (result != 0) return -1;

                // MIB_UDPTABLE_OWNER_PID: a count, then rows of { local address, local port, owning PID }, 4 bytes each.
                // The port sits in the first two bytes of its field, in network order.
                ReadOnlySpan<byte> data = table;
                int count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data), (uint)((data.Length - 4) / 12));

                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> row = data.Slice(4 + i * 12, 12);

                    visit(BinaryPrimitives.ReadUInt16BigEndian(row.Slice(4)), BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(8)));
                }

                return count;
            }

            return -1;
        }
    }
}
