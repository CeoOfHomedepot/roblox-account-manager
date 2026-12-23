using RBX_Alt_Manager.Classes;
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// Which account a connection really comes from. Every client has the same key and says itself which account it is, so a
    /// script could say it is another one. But Windows knows which program opened a connection on this PC, and the manager knows
    /// which account it started that Roblox for: neither can be made up by a script.
    ///
    /// Not every connection can be told: one from another PC, from a Roblox that was not started here, or from an executor that
    /// connects through a program of its own.
    /// </summary>
    internal static class ConnectionOwner
    {
        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr Table, ref int Size, bool Sorted, int Family, int Class, uint Reserved);

        private const int IPv4 = 2, Connections = 4; // AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS
        private const uint TooSmall = 122;

        /// <summary>The account whose Roblox opened this connection, or null when that cannot be told for certain.</summary>
        public static Account Of(TcpClient Client)
        {
            try
            {
                if (Client.Client.RemoteEndPoint is not IPEndPoint Theirs || Client.Client.LocalEndPoint is not IPEndPoint Ours || Theirs.AddressFamily != AddressFamily.InterNetwork) return null;

                int Pid = ProcessOf(Theirs, Ours);

                return Pid > 0 ? PlayerOf(Pid) : null;
            }
            catch (Exception x) when (x is SocketException || x is ObjectDisposedException || x is InvalidOperationException) { return null; } // it is gone already
        }

        private static Account PlayerOf(int Pid)
        {
            string CommandLine = Utilities.ReadCommandLine(Pid);

            if (!RobloxBackground.IsGameClient(Pid, CommandLine)) return null;

            string Tracker = RobloxBackground.TrackerOf(Pid, CommandLine);

            if (string.IsNullOrEmpty(Tracker)) return null;

            Account[] Fits = AccountManager.AccountsAndRemoved().Where(Each => Each.BrowserTrackerID == Tracker).Take(2).ToArray();

            if (Fits.Length != 1) return null; // accounts from an older version can share a launch id until their next launch

            // Performance Mode may have matched it when the ids were still different ones
            return PerformanceManager.AccountOf(Pid) is Account Other && Other.UserID != Fits[0].UserID ? null : Fits[0];
        }

        // The other end of a connection on this PC has a row of its own, seen from its side
        private static int ProcessOf(IPEndPoint Theirs, IPEndPoint Ours)
        {
            int Size = 32 * 1024;

            for (int Attempt = 0; Attempt < 5; Attempt++)
            {
                IntPtr Table = Marshal.AllocHGlobal(Size);

                try
                {
                    uint Result = GetExtendedTcpTable(Table, ref Size, false, IPv4, Connections, 0);

                    if (Result == TooSmall) { Size += 8 * 1024; continue; } // more connections came in between
                    if (Result != 0) return 0;

                    uint From = Address(Theirs), To = Address(Ours);

                    for (int Row = 0, Rows = Marshal.ReadInt32(Table), At = 4; Row < Rows; Row++, At += 24) // state, their address and port, ours, process
                        if ((uint)Marshal.ReadInt32(Table, At + 4) == From && Port(Marshal.ReadInt32(Table, At + 8)) == Theirs.Port
                            && (uint)Marshal.ReadInt32(Table, At + 12) == To && Port(Marshal.ReadInt32(Table, At + 16)) == Ours.Port)
                            return Marshal.ReadInt32(Table, At + 20);

                    return 0;
                }
                finally { Marshal.FreeHGlobal(Table); }
            }

            return 0;
        }

        private static uint Address(IPEndPoint Of) => BitConverter.ToUInt32(Of.Address.GetAddressBytes(), 0);

        private static int Port(int Sent) => (Sent & 0xFF) << 8 | (Sent >> 8 & 0xFF); // the network's order of bytes
    }
}
