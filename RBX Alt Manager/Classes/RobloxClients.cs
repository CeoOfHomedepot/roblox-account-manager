using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Listing the open Roblox processes, in one place for every feature that looks at them (Performance Mode, the
    /// Watcher, window layout, window titles, anti-AFK, Account Control, Multi Roblox and the background-client handling).
    ///
    /// Whether one is a game client is decided by <see cref="RobloxBackground.IsGameClient"/>: Roblox's helper process
    /// (command line starting with \??\) and its idle background process are not; a background process a launch was
    /// handed to is.
    /// </summary>
    public static class RobloxClients
    {
        /// <summary>The Roblox client's process name.</summary>
        public const string ProcessName = "RobloxPlayerBeta";

        /// <summary>The game itself, and the launcher that starts it: both carry the launch id of the account they were started for.</summary>
        public static readonly string[] ClientAndLauncherNames = { ProcessName, "RobloxPlayerLauncher" };

        /// <summary>
        /// The open processes with the name, listed when the enumeration starts. Every one is disposed when the
        /// enumeration ends (also on break, return or an exception), so the caller must not keep them, nor buffer them
        /// with Reverse, OrderBy or ToList and use them afterwards: they are disposed by then. Reading a value such as Id
        /// inside Select is fine.
        /// </summary>
        public static IEnumerable<Process> Open(string Name = ProcessName)
        {
            Process[] Found = Process.GetProcessesByName(Name);

            try
            {
                foreach (Process Each in Found) yield return Each;
            }
            finally { foreach (Process Each in Found) Each.Dispose(); }
        }

        #region Shared listing

        // Listing processes by name makes Windows describe every process on the PC (about 10 ms with 450 of them), and
        // Performance Mode, the Watcher, anti-AFK and the Running Roblox widget each did that every few seconds: most of
        // the manager's CPU with Roblox open. The ids of all processes come far cheaper (about 0.05 ms), so the name of a
        // process is only looked up when its id is new. Everything is listed in full again every few seconds anyway, in
        // case Windows gave a closed process's id to a new one in between.

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EnumProcesses([Out] int[] ProcessIds, int Size, out int Returned);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint Access, bool Inherit, int ProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr Handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr Process, int Flags, [Out] char[] Name, ref int Size);

        // The full listing reads the same list of every process that Process.GetProcesses() reads, but takes only each one's
        // id and file name: GetProcesses also makes an object for every thread of every process (thousands each time),
        // which was most of what the manager allocated while idle. Measured with about 450 processes: 10.2 ms and 42 KB a
        // listing, against 11.5 ms and 988 KB.
        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int Class, IntPtr Buffer, int Length, out int Needed);

        private const int SystemProcessInformation = 5;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        private static int ListingSize = 512 * 1024; // grown to what Windows last needed; the buffer itself is freed after each listing

        // SYSTEM_PROCESS_INFORMATION: where the fields read here are, in a 64-bit process (the app is built for x64 only)
        private const int NextEntryAt = 0, ImageNameLengthAt = 56, ImageNameBufferAt = 64, ProcessIdAt = 80;

        private const uint QueryLimitedInformation = 0x1000;

        // In milliseconds of Environment.TickCount64, which only moves forward: a clock set back must not stop the listing.

        /// <summary>How long the names known from the last full listing are trusted before everything is listed again.</summary>
        private const long FullListingEvery = 10_000;

        /// <summary>A pass this soon after the last one uses its result as it is.</summary>
        private const long ReuseFor = 250;

        /// <summary>A new process Windows won't name lists everything again, but not more often than this (busy PCs start many short-lived ones).</summary>
        private const long ForcedListingEvery = 2_000;

        private const int ErrorInvalidParameter = 87; // OpenProcess: no process has the id (it already closed)

        private static readonly object SharedSync = new object();
        private static readonly Dictionary<int, string> NameOfId = new Dictionary<int, string>(); // without ".exe"; null until the next full listing names it
        private static int[] Ids = new int[2048];
        private static readonly HashSet<int> StillOpen = new HashSet<int>(); // under SharedSync
        private static long ListedAt = long.MinValue / 2, CheckedAt = long.MinValue / 2, ForcedAt = long.MinValue / 2;

        /// <summary>The name of the process's file without ".exe", or null when Windows will not say (it closed, or it is protected).</summary>
        public static string NameOf(int ProcessId)
        {
            string Name = ImageNameOf(ProcessId);

            if (Name != null) return Name;

            lock (SharedSync) return NameOfId.TryGetValue(ProcessId, out Name) ? Name : null; // e.g. a client run as administrator: the last full listing named it
        }

        private static string ImageNameOf(int ProcessId) => ImageNameOf(ProcessId, out _);

        private static string ImageNameOf(int ProcessId, out bool Closed)
        {
            Closed = false;

            IntPtr Handle = OpenProcess(QueryLimitedInformation, false, ProcessId);

            if (Handle == IntPtr.Zero) { Closed = Marshal.GetLastWin32Error() == ErrorInvalidParameter; return null; }

            char[] Name = System.Buffers.ArrayPool<char>.Shared.Rent(1024);

            try
            {
                int Size = Name.Length;

                if (!QueryFullProcessImageName(Handle, 0, Name, ref Size)) return null;

                return WithoutExe(System.IO.Path.GetFileName(Name.AsSpan(0, Size)));
            }
            finally
            {
                CloseHandle(Handle);
                System.Buffers.ArrayPool<char>.Shared.Return(Name);
            }
        }

        /// <summary>A file name without ".exe", as Process.ProcessName gives it.</summary>
        private static string WithoutExe(ReadOnlySpan<char> File) => (File.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? File.Slice(0, File.Length - 4) : File).ToString();

        private static void ListEverything(long Now)
        {
            NameOfId.Clear();

            if (!ListNative())
                foreach (Process Each in Process.GetProcesses()) // the snapshot failed: the old, heavier way
                    using (Each)
                        try { NameOfId[Each.Id] = Each.ProcessName; }
                        catch (InvalidOperationException) { } // closed while it was listed

            ListedAt = CheckedAt = Now;
        }

        /// <summary>Fills NameOfId with every process, protected ones included. False (and nothing added) if Windows would not list them.</summary>
        private static bool ListNative()
        {
            if (IntPtr.Size != 8) return false; // the offsets above are for 64-bit processes

            for (int Attempt = 0; Attempt < 5; Attempt++)
            {
                IntPtr Buffer = Marshal.AllocHGlobal(ListingSize);

                try
                {
                    int Status = NtQuerySystemInformation(SystemProcessInformation, Buffer, ListingSize, out int Needed);

                    if (Status == StatusInfoLengthMismatch) { ListingSize = Math.Max(Needed, ListingSize) + 64 * 1024; continue; } // processes started in between: a little extra
                    if (Status != 0) return false;

                    for (int Offset = 0; ; )
                    {
                        IntPtr Entry = Buffer + Offset;
                        int Id = (int)Marshal.ReadInt64(Entry, ProcessIdAt);
                        int Length = (ushort)Marshal.ReadInt16(Entry, ImageNameLengthAt) / 2;
                        IntPtr Name = Marshal.ReadIntPtr(Entry, ImageNameBufferAt);

                        // As Process.ProcessName gives it: the file name without ".exe", and "Idle" and "System" for processes 0 and 4 if nameless
                        NameOfId[Id] = Length > 0 && Name != IntPtr.Zero ? WithoutExe(System.IO.Path.GetFileName(Marshal.PtrToStringUni(Name, Length).AsSpan())) : Id == 0 ? "Idle" : Id == 4 ? "System" : string.Empty;

                        int Next = Marshal.ReadInt32(Entry, NextEntryAt);

                        if (Next == 0) return true;

                        Offset += Next;
                    }
                }
                finally { Marshal.FreeHGlobal(Buffer); }
            }

            return false;
        }

        /// <summary>Brings the names by id up to date. Under SharedSync.</summary>
        private static void UpdateShared()
        {
            long Now = Environment.TickCount64;

            if (Now - CheckedAt < ReuseFor) return;

            if (Now - ListedAt > FullListingEvery) { ListEverything(Now); return; }

            int Count;

            while (true)
            {
                if (!EnumProcesses(Ids, Ids.Length * sizeof(int), out int Returned)) { ListEverything(Now); return; }

                Count = Returned / sizeof(int);

                if (Count < Ids.Length) break;

                Ids = new int[Ids.Length * 2]; // it may not have fit
            }

            HashSet<int> Open = StillOpen;

            Open.Clear(); // kept between passes, so it is not grown again from nothing every time

            for (int i = 0; i < Count; i++)
            {
                int Id = Ids[i];

                Open.Add(Id);

                if (NameOfId.ContainsKey(Id)) continue;

                string Name = ImageNameOf(Id, out bool Gone);

                if (Name == null)
                {
                    if (Gone) { Open.Remove(Id); continue; } // gone already

                    if (Now - ForcedAt >= ForcedListingEvery) { ForcedAt = Now; ListEverything(Now); return; } // one Windows won't name this way: the full listing names every one
                }

                NameOfId[Id] = Name;
            }

            List<int> Closed = null;

            foreach (int Id in NameOfId.Keys)
                if (!Open.Contains(Id)) (Closed ??= new List<int>()).Add(Id);

            if (Closed != null) foreach (int Id in Closed) NameOfId.Remove(Id);

            CheckedAt = Now;
        }

        /// <summary>
        /// The open processes with the name, from the listing every periodic check shares (see above), as the caller's
        /// own: dispose each one. Values that make .NET list every process again (ProcessName, WorkingSet64,
        /// PrivateMemorySize64, Threads and the like) are as slow as before on these; read memory with Utilities.ReadMemory.
        /// </summary>
        public static List<Process> Shared(string Name = ProcessName)
        {
            List<int> Matching = new List<int>();

            lock (SharedSync)
            {
                UpdateShared();

                foreach (KeyValuePair<int, string> Each in NameOfId)
                    if (string.Equals(Each.Value, Name, StringComparison.OrdinalIgnoreCase)) Matching.Add(Each.Key);
            }

            List<Process> Found = new List<Process>(Matching.Count);

            foreach (int Id in Matching)
            {
                string Now = ImageNameOf(Id); // the id is asked about again, in case it closed and was given to another program since the listing

                if (Now != null && !string.Equals(Now, Name, StringComparison.OrdinalIgnoreCase)) continue;

                try { Found.Add(Process.GetProcessById(Id)); }
                catch (ArgumentException) { } // closed since
                catch (InvalidOperationException) { }
            }

            return Found;
        }

        /// <summary><see cref="Shared"/> as an enumeration that disposes every one when it ends, like <see cref="Open(string)"/>.</summary>
        public static IEnumerable<Process> OpenShared(string Name = ProcessName)
        {
            List<Process> Found = Shared(Name);

            try
            {
                foreach (Process Each in Found) yield return Each;
            }
            finally { foreach (Process Each in Found) Each.Dispose(); }
        }

        #endregion

        /// <summary>Asks a Roblox to close itself, so it leaves its server properly. It has to be running for that, see <see cref="FrameThrottle"/>.</summary>
        public static void AskToClose(Process Target)
        {
            FrameThrottle.LetRun(Target.Id);
            Target.CloseMainWindow();
        }

        /// <summary><see cref="Open(string)"/> for each name in turn.</summary>
        public static IEnumerable<Process> Open(IEnumerable<string> Names)
        {
            foreach (string Name in Names)
                foreach (Process Each in Open(Name))
                    yield return Each;
        }

        /// <summary>The command line a process was started with, or null when it closed, is not ours to read, or WMI (the fallback) failed.</summary>
        public static string CommandLineOf(Process Target)
        {
            try { return Target.GetCommandLine(); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The command lines of every open process with the name, by process id, read straight from Windows (well under a
        /// millisecond for all of them). WMI, which takes about 350 ms, is only asked about a process Windows would not
        /// answer for. A value is null when neither gave it. Never throws: a failed WMI fallback is logged.
        /// </summary>
        public static Dictionary<int, string> CommandLines(string Name = ProcessName)
        {
            Dictionary<int, string> Lines = new Dictionary<int, string>();
            bool Missing = false;

            foreach (Process Each in Open(Name))
            {
                int Pid;

                try { Pid = Each.Id; } catch (InvalidOperationException) { continue; }

                string Line = Utilities.ReadCommandLine(Pid);

                Lines[Pid] = Line;
                Missing |= Line == null;
            }

            if (Missing)
                try
                {
                    foreach (KeyValuePair<int, string> Found in CommandLinesByWmi(Name))
                        if (Lines.TryGetValue(Found.Key, out string Line) && Line == null) Lines[Found.Key] = Found.Value;
                }
                catch (Exception x) { Program.Logger.Warn($"Could not read some {Name} command lines through WMI: {x.Message}"); }

            return Lines;
        }

        /// <summary>
        /// The command lines of every open process with the name, by process id, in one WMI query (slow: about as long as
        /// one query for a single process, so cheaper than <see cref="CommandLineOf"/> for many). A value is null when
        /// Windows did not give it. Throws when the query fails; callers log it their own way.
        /// </summary>
        public static Dictionary<int, string> CommandLinesByWmi(string Name = ProcessName)
        {
            Dictionary<int, string> CommandLines = new Dictionary<int, string>();

            using ManagementObjectSearcher Searcher = new ManagementObjectSearcher($"SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = '{Name}.exe'");
            using ManagementObjectCollection Results = Searcher.Get();

            foreach (ManagementBaseObject Result in Results)
                using (Result)
                    CommandLines[Convert.ToInt32(Result["ProcessId"])] = Result["CommandLine"]?.ToString();

            return CommandLines;
        }

        /// <summary>An open Roblox process that has a main window.</summary>
        public readonly struct Windowed
        {
            public readonly int Pid;
            public readonly IntPtr Window;

            /// <summary>When the process started (local time), or null when it can't be read (it runs as administrator and we don't).</summary>
            public readonly DateTime? StartTime;

            public Windowed(int Pid, IntPtr Window, DateTime? StartTime) { this.Pid = Pid; this.Window = Window; this.StartTime = StartTime; }
        }

        /// <summary>
        /// The open processes with the name that have a main window, in the order Windows lists them. One that closes
        /// while it is looked at is left out. Its start time is only read for one with a window.
        /// </summary>
        public static List<Windowed> Windows(string Name = ProcessName)
        {
            List<Windowed> Found = new List<Windowed>();

            foreach (Process Each in Open(Name))
            {
                IntPtr Window;

                try { Window = Each.MainWindowHandle; }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { continue; } // closed while it was looked at

                if (Window == IntPtr.Zero) continue;

                DateTime? StartTime;

                try { StartTime = Each.StartTime; }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { StartTime = null; } // closed, or elevated

                Found.Add(new Windowed(Each.Id, Window, StartTime));
            }

            return Found;
        }

        /// <summary>
        /// Command lines by process id, each read once: Roblox's helper process can only be read through WMI, which is
        /// slow. One that can't be read is asked again for its process's first seconds, in case it was still starting.
        /// Not thread-safe: one scan at a time.
        /// </summary>
        public sealed class CommandLineCache
        {
            private readonly Dictionary<int, string> Known = new Dictionary<int, string>();
            private readonly TimeSpan RetryFor;

            public CommandLineCache(TimeSpan RetryFor) => this.RetryFor = RetryFor;

            /// <summary>The process's command line, or null when it can't be read. Throws what <see cref="Process.StartTime"/> throws (closed, or elevated) when it is not known yet and can't be read.</summary>
            public string Get(Process Target)
            {
                if (Known.TryGetValue(Target.Id, out string CommandLine)) return CommandLine;

                CommandLine = CommandLineOf(Target);

                if (CommandLine != null || DateTime.Now - Target.StartTime > RetryFor) Known[Target.Id] = CommandLine;

                return CommandLine;
            }

            /// <summary>Forgets the processes that are not in <paramref name="Open"/>, so a reused process id is read again.</summary>
            public void KeepOnly(ICollection<int> Open)
            {
                List<int> Gone = new List<int>();

                foreach (int Pid in Known.Keys) if (!Open.Contains(Pid)) Gone.Add(Pid);
                foreach (int Pid in Gone) Known.Remove(Pid);
            }
        }
    }
}
