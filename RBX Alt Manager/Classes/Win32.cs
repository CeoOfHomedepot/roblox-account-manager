using System;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>The Windows functions that several parts of the app use.</summary>
    internal static class Win32
    {
        /// <summary>A rectangle as Windows hands it out: Right and Bottom are just outside it.</summary>
        public struct Area
        {
            public int Left, Top, Right, Bottom;

            public readonly int Width => Right - Left;
            public readonly int Height => Bottom - Top;
        }

        /// <summary>The window in use, or zero while there is none, as on a locked PC.</summary>
        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] internal static extern IntPtr WindowInFront();

        [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint OwnerOf(IntPtr Window, out int ProcessId);

        /// <summary>True for any window of the process, not only its main one: a client can have more than one, and which of them counts as the main one can change.</summary>
        internal static bool IsOf(IntPtr Window, int ProcessId) => Window != IntPtr.Zero && OwnerOf(Window, out int Owner) != 0 && Owner == ProcessId;

        /// <summary>True when both windows belong to the same process.</summary>
        internal static bool SameProcess(IntPtr First, IntPtr Second) => First != IntPtr.Zero && Second != IntPtr.Zero && OwnerOf(First, out int Owner) != 0 && IsOf(Second, Owner);

        [DllImport("user32.dll", EntryPoint = "GetWindowRect")] internal static extern bool PlaceOf(IntPtr Window, out Area Place);

        [DllImport("user32.dll", EntryPoint = "IsIconic")] internal static extern bool IsMinimized(IntPtr Window);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)] internal static extern bool Release(IntPtr Handle);
    }
}
