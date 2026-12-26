using System;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager
{
    /// <summary>What Windows knows about a running process: its command line, its memory and what started it.</summary>
    public static class ProcessReader
    {
        /// <summary>
        /// The command line a process was started with. Read straight from Windows, which takes about a millisecond;
        /// the WMI query this used to be took about 400 ms per process, and a launch asked it once for every open Roblox.
        /// WMI is still used if Windows will not answer directly.
        /// </summary>
        public static string GetCommandLine(this Process Of) => ReadCommandLine(Of.Id) ?? GetCommandLineWmi(Of);

        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const int ProcessCommandLineInformation = 60;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr Handle, int InformationClass, IntPtr Information, int Length, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint Access, bool InheritHandle, int ProcessId);

        [DllImport("kernel32.dll")]
        private static extern int CloseHandle(nint Opened);

        /// <summary>The command line straight from Windows, or null when Windows will not give it (no WMI fallback).</summary>
        internal static string ReadCommandLine(int ProcessId)
        {
            IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

            if (Handle == IntPtr.Zero) return null;

            try
            {
                int Length = 8192;

                for (int Attempt = 0; Attempt < 3; Attempt++)
                {
                    IntPtr Buffer = Marshal.AllocHGlobal(Length);

                    try
                    {
                        int Status = NtQueryInformationProcess(Handle, ProcessCommandLineInformation, Buffer, Length, out int Needed);

                        if (Status == 0)
                        {
                            // A UNICODE_STRING: its length in bytes, then (after padding) a pointer to the text, which lies inside Buffer.
                            int Bytes = (ushort)Marshal.ReadInt16(Buffer);
                            IntPtr Text = Marshal.ReadIntPtr(Buffer, IntPtr.Size);

                            return Text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(Text, Bytes / 2);
                        }

                        if (Status == StatusInfoLengthMismatch && Needed > Length) { Length = Needed; continue; }

                        return null;
                    }
                    finally { Marshal.FreeHGlobal(Buffer); }
                }

                return null;
            }
            catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return null; }
            finally { CloseHandle(Handle); }
        }

        private struct ProcessMemoryCountersEx
        {
            public uint cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(IntPtr Process, out ProcessMemoryCountersEx Counters, uint Size);

        /// <summary>
        /// A process's working set and private (committed) bytes, straight from Windows: the same numbers as
        /// Process.WorkingSet64 and PrivateMemorySize64. Those two, read from a Process that was refreshed, make .NET list
        /// every process on the PC again (about 12 ms each time); this asks about the one process (well under 0.1 ms).
        /// False when Windows will not say.
        /// </summary>
        internal static bool ReadMemory(int ProcessId, out long WorkingSet, out long Private)
        {
            WorkingSet = Private = 0;

            IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

            if (Handle == IntPtr.Zero) return false;

            try
            {
                if (!GetProcessMemoryInfo(Handle, out ProcessMemoryCountersEx Counters, (uint)Marshal.SizeOf<ProcessMemoryCountersEx>())) return false;

                WorkingSet = (long)Counters.WorkingSetSize.ToUInt64();
                Private = (long)Counters.PrivateUsage.ToUInt64();

                return true;
            }
            catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return false; }
            finally { CloseHandle(Handle); }
        }

        private const int ProcessBasicInformation = 0;

        /// <summary>
        /// The id of the process that started this one, straight from Windows (about the cost of reading a command line,
        /// where the WMI query used for it took about 350 ms), or null when Windows will not say.
        /// </summary>
        internal static int? ReadParentProcessId(int ProcessId)
        {
            IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

            if (Handle == IntPtr.Zero) return null;

            try
            {
                // PROCESS_BASIC_INFORMATION is six pointer-sized fields; the parent's id is the last one.
                IntPtr[] Info = new IntPtr[6];
                GCHandle Pinned = GCHandle.Alloc(Info, GCHandleType.Pinned);

                try
                {
                    int Size = IntPtr.Size * Info.Length;

                    if (NtQueryInformationProcess(Handle, ProcessBasicInformation, Pinned.AddrOfPinnedObject(), Size, out _) != 0) return null;

                    return (int)Info[5].ToInt64();
                }
                finally { Pinned.Free(); }
            }
            catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return null; }
            finally { CloseHandle(Handle); }
        }

        /// <summary>The command line according to WMI (slow, about 400 ms). Null when the process is gone or WMI does not answer.</summary>
        internal static string GetCommandLineWmi(Process Target)
        {
            try
            {
                using ManagementObjectSearcher Search = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {Target.Id}");
                using ManagementObjectCollection Found = Search.Get();

                string CommandLine = null;

                foreach (ManagementBaseObject Each in Found)
                    using (Each) CommandLine ??= Each["CommandLine"] as string;

                return CommandLine;
            }
            catch (Exception x) when (x is ManagementException || x is COMException || x is UnauthorizedAccessException || x is InvalidOperationException) { return null; }
        }
    }
}
