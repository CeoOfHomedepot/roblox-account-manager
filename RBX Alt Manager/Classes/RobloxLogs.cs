using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Finds the log a Roblox client is writing. Nothing in a log's name says which client it belongs to, and several clients are often
    /// open, so Windows is asked who has the file open: its Restart Manager, which installers use to see what is in the way of an update.
    /// Only that question is asked. Nothing is ever closed or restarted through it.
    /// </summary>
    internal static class RobloxLogs
    {
        private const string Ending = "_last.log", Player = "_Player_";
        private const string Stamp = "yyyyMMdd'T'HHmmss'Z'";

        // A log is named after the moment it is made, so never before its client started; the rest is for a clock being set.
        private static readonly TimeSpan Slack = TimeSpan.FromSeconds(10);

        // Windows allows 64 of these sessions at once, for all programs together. Clients opened together would each use one.
        private static readonly object OneAtATime = new object();

        // What Windows answered lately, by log; used while holding OneAtATime. An answer names every program that has the log open, so clients
        // looking at the same moment share it: ten opened together would otherwise each ask about all ten logs, seconds of work for the processor.
        private static readonly Dictionary<string, (long At, User[] Users)> Answers = new Dictionary<string, (long, User[])>();

        /// <summary>Milliseconds an answer from before a search began still counts for it. Less than the time between two searches for one client.</summary>
        private const long Recent = 1000;

        /// <summary>Milliseconds after which an answer is thrown away. Longer than nearly any search takes.</summary>
        private const long Old = 30_000;

        /// <summary>A program that has a log open, and when it started (as a Windows file time).</summary>
        private readonly record struct User(uint ProcessId, long Started);

        /// <summary>The full path of the log this process has open, or null when none can be shown to be its own.</summary>
        /// <param name="StartTime">When the process started (as Process.StartTime says), as Windows gives a closed process's id to a new one.</param>
        /// <param name="NotIts">For looking again later: how often each log turned out not to be its own. Asking takes about 60 ms, so not more than three times for one log.</param>
        public static string FindOpen(int ProcessId, DateTime StartTime, Dictionary<string, int> NotIts = null)
        {
            DateTime Started = StartTime.ToUniversalTime();
            long Since = Environment.TickCount64 - Recent;

            foreach (string Log in Candidates(Started))
            {
                int Times = NotIts?.GetValueOrDefault(Log) ?? 0;

                if (Times >= 3) continue;

                bool? Its = HasOpen(Log, ProcessId, Started, Since);

                if (Its == true) return Log;
                if (Its == false && NotIts != null) NotIts[Log] = Times + 1;
            }

            return null;
        }

        /// <summary>The logs that could belong to a client started then, the likeliest first: a client makes its log in its first seconds. The folder can hold thousands, so only names are looked at.</summary>
        internal static List<string> Candidates(DateTime StartedUtc)
        {
            List<(DateTime Made, string Path)> Found = new List<(DateTime, string)>();
            DateTime Earliest = StartedUtc - Slack;

            try
            {
                // The names are looked at where Windows put them, so the old logs cost no memory: with 3000 of them 4 ms instead of 15, for every search
                Found.AddRange(new FileSystemEnumerable<(DateTime, string)>(RobloxBackground.LogsFolder,
                    (ref FileSystemEntry Each) => (MadeAt(Each.FileName) ?? Earliest, Each.ToFullPath()), new EnumerationOptions { AttributesToSkip = 0 })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry Each) => MadeAt(Each.FileName) >= Earliest && !Each.IsDirectory
                });
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { } // there is no folder until Roblox first ran

            Found.Sort((A, B) => (A.Made - StartedUtc).Duration().CompareTo((B.Made - StartedUtc).Duration()));

            return Found.ConvertAll(Each => Each.Path);
        }

        /// <summary>When a client's log was made, going by a name like 0.751.0.7511605_20261225T192916Z_Player_4AF34_last.log. Null for any other file.</summary>
        internal static DateTime? MadeAt(ReadOnlySpan<char> Name)
        {
            int At = Name.IndexOf(Player);

            if (At < 1 || !Name.EndsWith(Ending, StringComparison.OrdinalIgnoreCase) || Name.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase)) return null; // the crash handler is a program of its own

            int From = Name.Slice(0, At).LastIndexOf('_') + 1;

            return DateTime.TryParseExact(Name.Slice(From, At - From), Stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime Made) ? Made : null;
        }

        /// <summary>Whether Windows says that this process, started at this time, has the file open. Null when Windows could not be asked just now.</summary>
        /// <param name="Since">An answer from this moment (of Environment.TickCount64) or later is used again.</param>
        private static bool? HasOpen(string File, int ProcessId, DateTime StartedUtc, long Since)
        {
            User[] Users;

            lock (OneAtATime)
            {
                if (Answers.TryGetValue(File, out (long At, User[] Users) Known) && Known.At >= Since) Users = Known.Users;
                else
                {
                    long Now = Environment.TickCount64; // from before asking: a program that opens it meanwhile may not be in the answer

                    if ((Users = AskWindows(File)) == null) return null;

                    foreach (KeyValuePair<string, (long At, User[] Users)> Each in Answers)
                        if (Now - Each.Value.At > Old) Answers.Remove(Each.Key);

                    Answers[File] = (Now, Users);
                }
            }

            foreach (User Each in Users)
                if (Each.ProcessId == (uint)ProcessId) return Math.Abs(Each.Started - StartedUtc.ToFileTimeUtc()) < TimeSpan.TicksPerSecond;

            return false;
        }

        /// <summary>Every program that has the file open, or null when Windows does not say. Under OneAtATime.</summary>
        private static User[] AskWindows(string File)
        {
            if (RmStartSession(out uint Session, 0, new char[SessionKeyLength + 1]) != 0) return null; // none free right now

            try
            {
                if (RmRegisterResources(Session, 1, new[] { File }, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return null;

                ProcessInfo[] Found = new ProcessInfo[8]; // Roblox, its crash handler, this app, perhaps a virus scanner

                for (int Attempt = 0; Attempt < 4; Attempt++)
                {
                    uint Count = (uint)Found.Length;
                    int Result = RmGetList(Session, out uint Needed, ref Count, Found, out _);

                    if (Result == ErrorMoreData) { Found = new ProcessInfo[Math.Min(Needed, 1024) + 8]; continue; } // more may open it before it is asked again

                    if (Result != 0) return null;

                    User[] Users = new User[Count];

                    for (int i = 0; i < Users.Length; i++) Users[i] = new User(Found[i].ProcessId, (long)Found[i].StartedHigh << 32 | Found[i].StartedLow);

                    return Users;
                }

                return null;
            }
            finally { RmEndSession(Session); }
        }

        private const int SessionKeyLength = 32; // CCH_RM_SESSION_KEY, without the closing zero
        private const int ErrorMoreData = 234;

        /// <summary>
        /// RM_PROCESS_INFO: only the start of it is read. The rest is names (256 and 64 characters) and four numbers, which
        /// Size makes room for, so Windows fills an array of these directly.
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Size = 12 + (256 + 64) * 2 + 16)]
        private struct ProcessInfo
        {
            public uint ProcessId, StartedLow, StartedHigh;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint Session, int Flags, [Out] char[] Key);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint Session, uint FileCount, string[] Files, uint ProcessCount, IntPtr Processes, uint ServiceCount, IntPtr Services);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint Session, out uint Needed, ref uint Count, [In, Out] ProcessInfo[] Users, out uint RebootReasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint Session);
    }
}
