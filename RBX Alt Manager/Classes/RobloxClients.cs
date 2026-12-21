using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;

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
