using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using RBX_Alt_Manager.UI;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Roblox's background ("tray") process.
    ///
    /// In a Roblox experiment seen in late 2026 (client logs say "Tray treatment is ON"), Roblox can keep a windowless
    /// "RobloxPlayerBeta.exe --launch-to-tray" running next to the clock: after a client closes, and when Windows starts.
    /// The next launch is then handed to it: the process the manager started exits (code 0) within seconds, and the
    /// background process opens the game window. That window has no launch id on its command line, so nothing in the
    /// manager could tell whose it was.
    ///
    /// Killing a background process while another Roblox is open leaves Roblox's hand-off record pointing at it. Every
    /// later launch then crashes about 3 seconds in ("SingleInstanceGuard", error 1400) until every Roblox is closed.
    ///
    /// So this class:
    /// - turns Roblox's own "run in the background" and "start with Windows" options off before a launch (a setting, on by default);
    /// - closes an idle background process before a launch, but only when no other Roblox is open (then nothing is left
    ///   holding the hand-off record, so it is safe);
    /// - follows a launch that was handed off anyway, and remembers which account the background process now plays as;
    /// - tells the user when launches crash because the hand-off is stuck.
    /// </summary>
    public static class RobloxBackground
    {
        public const string SettingKey = "StopRobloxBackground";

        private const string TrayArgument = "launch-to-tray";

        // Tests point these at stand-ins
        internal static string ProcessName = RobloxClients.ProcessName;
        internal static string LogsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");
        internal static string AppStoragePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "LocalStorage", "appStorage.json");
        internal static string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal static string RunValueName = "RobloxPlayerBeta"; // the name Roblox's own "start with Windows" uses
        internal static Func<bool> SettingOn = () => AccountManager.General?.Get<bool>(SettingKey) ?? true;

        /// <summary>How long after a hand-off the background process may take to open the game window.</summary>
        internal static TimeSpan HandOffWait = TimeSpan.FromSeconds(20);

        /// <summary>A launched process that ends within this time was handed off (exit code 0) or crashed before starting.</summary>
        private static readonly TimeSpan EarlyExit = TimeSpan.FromSeconds(30);

        private sealed class Adoption
        {
            public Process Process;
            public SafeProcessHandle Hold; // keeps Windows from giving the process id to another program while it is remembered: Process only knows the number. Invalid when Windows refused it
            public string Tracker;
            public long AccountId;
            public DateTime At;              // when the launch was handed to it (local time)
            public DateTime NextWindowCheck; // UTC
            public DateTime NoWindowSince;   // UTC; MaxValue while it has a window
        }

        /// <summary>A background process whose game window has been gone this long is back in the tray, idle, and no longer the account's.</summary>
        private static readonly TimeSpan BackInTray = TimeSpan.FromSeconds(5);

        private static readonly ConcurrentDictionary<int, Adoption> Adoptions = new ConcurrentDictionary<int, Adoption>();
        private static readonly object AdoptLock = new object();
        private static int StuckShown;
        private static string CheckedStorage;
        private static readonly object StorageLock = new object(); // last write time and size of appStorage.json when it was last seen to be right

        /// <summary>Raised (on a background thread) with the process id once a background process is known to be an account's.</summary>
        public static event Action<int> Adopted;

        /// <summary>Raised with the process id when a background process is no longer an account's (it closed, or its game ended and it went back to the tray).</summary>
        public static event Action<int> Released;

        private static int Following; // hand-offs being waited for; the next launch waits for them, so it can't be mistaken for one

        /// <summary>When a background process was last found to be playing as an account (local time). MinValue when never.</summary>
        public static DateTime LastAdoption { get; private set; } = DateTime.MinValue;

        /// <summary>True for the command line of Roblox's background process.</summary>
        public static bool IsBackgroundCommandLine(string CommandLine) =>
            CommandLine != null && CommandLine.IndexOf(TrayArgument, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// The launch id of an account's Roblox: the one on its command line, or, for a background process a launch was
        /// handed to, the one of the account it was handed for. Null when neither is known.
        /// </summary>
        public static string TrackerOf(int Pid, string CommandLine) => RobloxCommandLine.GetTrackerId(CommandLine) ?? AdoptedTracker(Pid);

        /// <summary>True for a Roblox launched to play: started with a game, or a background process a launch was handed to.</summary>
        public static bool IsGameClient(int Pid, string CommandLine) => RobloxCommandLine.IsGameClient(CommandLine) || AdoptedTracker(Pid) != null;

        /// <summary>The account (user id) a background process plays as, or 0 when it is not known to be one's.</summary>
        public static long AdoptedUser(int Pid) => Lookup(Pid)?.AccountId ?? 0;

        /// <summary>When a launch was handed to this background process (local time), or null when it is not playing as an account. Its own start time can be hours earlier.</summary>
        public static DateTime? AdoptedAt(int Pid) => Lookup(Pid)?.At;

        private static string AdoptedTracker(int Pid) => Lookup(Pid)?.Tracker;

        private static Adoption Lookup(int Pid)
        {
            if (Adoptions.IsEmpty || !Adoptions.TryGetValue(Pid, out Adoption Found)) return null;

            return StillPlaying(Found) ? Found : Drop(Pid, Found, "closed");
        }

        /// <summary>
        /// False once the process has exited, or has had no window for a few seconds: its game ended and it went back to
        /// waiting in the tray, so the next launch may be handed to it for another account. The window is looked at
        /// at most once a second.
        /// </summary>
        private static bool StillPlaying(Adoption Found)
        {
            try
            {
                if (Found.Process.HasExited) return false;

                DateTime Now = DateTime.UtcNow;

                lock (Found)
                {
                    if (Now < Found.NextWindowCheck) return true;

                    Found.NextWindowCheck = Now.AddSeconds(1);
                    Found.Process.Refresh();

                    if (Found.Process.MainWindowHandle != IntPtr.Zero) { Found.NoWindowSince = DateTime.MaxValue; return true; }
                    if (Found.NoWindowSince == DateTime.MaxValue) Found.NoWindowSince = Now;

                    return Now - Found.NoWindowSince < BackInTray;
                }
            }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return false; }
        }

        private static Adoption Drop(int Pid, Adoption Gone, string Why)
        {
            if (Adoptions.TryRemove(new KeyValuePair<int, Adoption>(Pid, Gone)))
            {
                Program.Logger.Info($"Roblox's background process {Pid} is no longer remembered as an account's ({Why})");
                Gone.Process.Dispose();
                Gone.Hold?.Dispose();

                try { Released?.Invoke(Pid); } catch (Exception x) { Program.Logger.Error($"Background process handler failed: {x.Message}"); }
            }

            return null;
        }

        /// <summary>
        /// Forgets background processes that closed or went back to the tray, so their handles don't stay open. Strict
        /// (before a launch): one without a window right now counts as back in the tray, however briefly it was seen so;
        /// nothing may have looked at it since its game ended.
        /// </summary>
        private static void Sweep(bool Strict = false)
        {
            foreach (KeyValuePair<int, Adoption> Entry in Adoptions)
                if (!StillPlaying(Entry.Value) || (Strict && !HasWindow(Entry.Value.Process)))
                    Drop(Entry.Key, Entry.Value, "closed or back in the tray");
        }

        private static bool HasWindow(Process Target)
        {
            try
            {
                Target.Refresh();
                return !Target.HasExited && Target.MainWindowHandle != IntPtr.Zero;
            }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return false; }
        }

        private static string CommandLineOf(Process Target) => RobloxClients.CommandLineOf(Target); // null (closed, not ours to read, or WMI failed) is treated as unknown

        /// <summary>
        /// True when a Roblox other than the given ones is open. Roblox's helper process (command line starting with \??\)
        /// doesn't count; one whose command line can't be read does, to be safe.
        /// </summary>
        private static bool OtherRobloxOpen(ICollection<int> Except)
        {
            foreach (Process Each in RobloxClients.Open(ProcessName))
            {
                if (Except.Contains(Each.Id)) continue;

                try
                {
                    if (Each.HasExited) continue;
                    if (Each.MainWindowHandle != IntPtr.Zero) return true;
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }

                string CommandLine = CommandLineOf(Each);

                if (!RobloxCommandLine.IsHelperProcess(CommandLine)) return true; // also when it can't be read
            }

            return false;
        }

        /// <summary>
        /// Closes an account's Roblox, for the app's own close paths (closing an account's old client, Performance Mode's
        /// restart, Account Control, the Watcher). An ordinary client is killed, as before. Roblox's background process
        /// is only asked to close its game window, which sends it back to the tray: killing it while another Roblox is
        /// open would make every later launch crash. It is killed only when no other Roblox is open, and an idle one
        /// (no game window) is left alone. Returns true when the process was killed. Kill's own exceptions are passed on.
        /// </summary>
        public static bool CloseClient(Process Target)
        {
            string CommandLine = CommandLineOf(Target);

            if (!IsBackgroundCommandLine(CommandLine))
            {
                Target.Kill();
                return true;
            }

            if (!HasWindow(Target))
            {
                Program.Logger.Info($"Left Roblox's background process {Target.Id} running: it has no game open");
                return false;
            }

            if (!OtherRobloxOpen(new[] { Target.Id }))
            {
                Target.Kill();
                return true;
            }

            Target.CloseMainWindow(); // ends its game; the process goes back to the tray
            Program.Logger.Info($"Closed the game window of Roblox's background process {Target.Id} instead of closing the process, because other Roblox clients are open");

            return false;
        }

        /// <summary>
        /// True for a background process that is not playing: no window, and no launch was handed to it. Reads the
        /// command line only when there is no window, so it is cheap for game clients.
        /// </summary>
        public static bool IsIdleBackground(Process Candidate)
        {
            try
            {
                if (Candidate.MainWindowHandle != IntPtr.Zero) return false;
                if (Lookup(Candidate.Id) != null) return false;

                return IsBackgroundCommandLine(CommandLineOf(Candidate));
            }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { return false; } // gone, or not ours to read
        }

        /// <summary>The background processes that were idle when a launch started, with their start times (so a reused process id is not mistaken for one).</summary>
        public sealed class Snapshot
        {
            internal readonly Dictionary<int, DateTime> Idle = new Dictionary<int, DateTime>();

            internal static readonly Snapshot Empty = new Snapshot();
        }

        /// <summary>
        /// Called right before a launch. With the setting on, turns Roblox's background options off and closes idle
        /// background processes when no other Roblox is open. Returns the idle background processes still running, so
        /// <see cref="AfterEarlyExit"/> can tell which one a launch was handed to. Never throws.
        /// </summary>
        public static Snapshot BeforeLaunch()
        {
            try
            {
                // A launch handed off a moment ago may still be on its way to a background process: wait for it to be
                // known, so this launch's snapshot can't take that process for its own. Bounded by HandOffWait.
                for (DateTime Ends = DateTime.UtcNow + HandOffWait + TimeSpan.FromSeconds(2); Volatile.Read(ref Following) > 0 && DateTime.UtcNow < Ends;)
                    Thread.Sleep(100);

                Sweep(true); // one whose game ended went back to the tray: it is idle again, and may take this launch

                bool On = SettingOn();

                if (On)
                {
                    TurnOffInRobloxSettings();
                    RemoveRobloxStartupEntry();
                }

                Process[] Running = Process.GetProcessesByName(ProcessName);

                try
                {
                    List<Process> Idle = Running.Where(IsIdleBackground).ToList();

                    if (Idle.Count == 0) return Snapshot.Empty;

                    // Closing them is safe only when no other Roblox is open: then nothing is left holding Roblox's hand-off record
                    if (On && !OtherRobloxOpen(Idle.Select(Each => Each.Id).ToList()))
                    {
                        foreach (Process Each in Idle)
                            try
                            {
                                Each.Kill();
                                Each.WaitForExit(2000);
                                Program.Logger.Info($"Closed Roblox's idle background process {Each.Id} before a launch (no other Roblox was open)");
                            }
                            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }

                        return Snapshot.Empty;
                    }

                    Snapshot Before = new Snapshot();

                    foreach (Process Each in Idle)
                        try { Before.Idle[Each.Id] = Each.StartTime; }
                        catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }

                    return Before;
                }
                finally { foreach (Process Each in Running) Each.Dispose(); }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not check for Roblox's background process before a launch: {x.Message}");
                return Snapshot.Empty;
            }
        }

        /// <summary>
        /// Called when the process a launch started has exited before its window opened. If it ended at once with
        /// code 0 and one of the background processes in <paramref name="Before"/> opens a window, that process is
        /// remembered as the account's and true is returned. If it crashed because the hand-off is stuck, the user is told.
        /// </summary>
        public static async Task<bool> AfterEarlyExit(Process Launcher, Snapshot Before, Account For)
        {
            int ExitCode;
            DateTime Started, Ended;

            try
            {
                ExitCode = Launcher.ExitCode;
                Started = Launcher.StartTime;
                Ended = Launcher.ExitTime;
            }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { return false; }

            if (Ended - Started > EarlyExit) return false; // it ran for a while: closed normally, not handed off

            if (ExitCode != 0)
            {
                // -1: closed by this app (Close all Roblox, for one). Its log scan would find the crash that led the user to close everything.
                if (ExitCode != -1 && AccountManager.ClosedAllAt < Started.ToUniversalTime() && await Task.Run(() => CrashedOnStuckHandOff(Started)))
                    ReportStuck(For);

                return false;
            }

            if (Before == null || Before.Idle.Count == 0 || For == null) return false;

            Interlocked.Increment(ref Following);

            try { return await FollowHandOff(Before, For); }
            finally { Interlocked.Decrement(ref Following); }
        }

        private static async Task<bool> FollowHandOff(Snapshot Before, Account For)
        {
            Dictionary<int, DateTime> Waiting = new Dictionary<int, DateTime>(Before.Idle);
            DateTime Ends = DateTime.UtcNow + HandOffWait;

            while (Waiting.Count > 0 && DateTime.UtcNow < Ends)
            {
                List<int> Opened = new List<int>();

                foreach (KeyValuePair<int, DateTime> Entry in Waiting.ToList())
                {
                    if (Lookup(Entry.Key) != null) { Waiting.Remove(Entry.Key); continue; } // another launch got it first

                    try
                    {
                        using Process Found = Process.GetProcessById(Entry.Key);

                        if (Found.HasExited || Found.StartTime != Entry.Value) { Waiting.Remove(Entry.Key); continue; }
                        if (Found.MainWindowHandle != IntPtr.Zero) Opened.Add(Entry.Key);
                    }
                    catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { Waiting.Remove(Entry.Key); } // closed
                }

                if (Opened.Count == 1) return Adopt(Opened[0], Waiting[Opened[0]], For);

                if (Opened.Count > 1)
                {
                    Program.Logger.Warn($"{For.Username}'s launch was handed to Roblox's background process, but {Opened.Count} of them opened a window at once ({string.Join(", ", Opened)}), so it is not known which one is {For.Username}'s");
                    return false;
                }

                await Task.Delay(250);
            }

            Program.Logger.Info($"{For.Username}'s Roblox closed right after starting and no background process opened a window");

            return false;
        }

        // Only what Roblox gives any program. Process.SafeHandle asks for full access
        private const uint Synchronize = 0x00100000, QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint Access, bool InheritHandle, int ProcessId);

        private static bool Adopt(int Pid, DateTime StartTime, Account For)
        {
            SafeProcessHandle Hold = OpenProcess(Synchronize | QueryLimitedInformation, false, Pid); // before the check, so what was checked is what is kept
            Process Kept = null;

            try
            {
                Kept = Process.GetProcessById(Pid);

                if (Kept.StartTime != StartTime) { Kept.Dispose(); Hold.Dispose(); return false; }
            }
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { Kept?.Dispose(); Hold.Dispose(); return false; }

            lock (AdoptLock)
            {
                if (Lookup(Pid) != null) { Kept.Dispose(); Hold.Dispose(); return false; }

                Sweep();

                Adoptions[Pid] = new Adoption { Process = Kept, Hold = Hold, Tracker = For.TrackerId, AccountId = For.RobloxId, At = DateTime.Now, NoWindowSince = DateTime.MaxValue };
                LastAdoption = DateTime.Now;
            }

            Program.Logger.Info($"{For.Username}'s launch was handed to Roblox's background process {Pid}; it is now known as {For.Username}'s Roblox");

            try { Adopted?.Invoke(Pid); } catch (Exception x) { Program.Logger.Error($"Background process handler failed: {x.Message}"); }

            return true;
        }

        /// <summary>A launch worked: the next stuck hand-off is reported again.</summary>
        public static void LaunchWorked() => Volatile.Write(ref StuckShown, 0);

        /// <summary>Every Roblox was closed, which clears a stuck hand-off.</summary>
        public static void AllClosed() => Volatile.Write(ref StuckShown, 0);

        /// <summary>True when a Roblox log written since <paramref name="Since"/> ends in the stuck hand-off crash.</summary>
        internal static bool CrashedOnStuckHandOff(DateTime Since)
        {
            try
            {
                if (!Directory.Exists(LogsFolder)) return false;

                DateTime From = Since.ToUniversalTime().AddSeconds(-2);

                for (int Attempt = 0; Attempt < 2; Attempt++)
                {
                    foreach (FileInfo Log in new DirectoryInfo(LogsFolder).EnumerateFiles("*_Player_*_last.log"))
                    {
                        if (Log.LastWriteTimeUtc < From || Log.Length > 256 * 1024) continue; // the crashed client's log is about ten lines

                        string Text;

                        try
                        {
                            using FileStream Stream = new FileStream(Log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            using StreamReader Reader = new StreamReader(Stream);
                            Text = Reader.ReadToEnd();
                        }
                        catch (IOException) { continue; }
                        catch (UnauthorizedAccessException) { continue; }

                        if (Text.IndexOf("SingleInstanceGuard", StringComparison.Ordinal) >= 0 && Text.IndexOf("error: 1400", StringComparison.Ordinal) >= 0)
                            return true;
                    }

                    if (Attempt == 0) Thread.Sleep(1000); // the crash line may still be on its way to the file
                }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is System.Security.SecurityException) { }

            return false;
        }

        private static void ReportStuck(Account For)
        {
            Program.Logger.Warn($"{For?.Username}'s Roblox crashed on start: Roblox's hand-off to its background process is stuck (SingleInstanceGuard, error 1400)");

            if (Interlocked.Exchange(ref StuckShown, 1) == 1) return; // once, until a launch works or every Roblox is closed

            AccountManager.Instance?.StopLaunching(); // the accounts still waiting would crash the same way

            Ui.Post(() =>
            {
                bool Close = MessageBox.Show(
                    "Roblox could not start. It is stuck handing new games to a background Roblox that has been closed, so every new Roblox closes a few seconds after it opens. The accounts still waiting to launch were not started.\n\n" +
                    "Closing every Roblox clears it. Close all Roblox now? Games that are open will close too.",
                    "Flam's Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

                if (Close) AccountManager.Instance?.CloseAllRoblox();
            });

            // The launch itself says nothing: it was cancelled. A schedule's or a phone's would have stopped without a word.
            Notifier.Show("Launch stopped", () => "Roblox closes again as soon as it starts, so accounts still waiting to launch were not started. Open the app to fix it.");
        }

        private static readonly JsonSerializerOptions StorageOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// Sets Roblox's own "keep running in the background" and "start with Windows" options to off, in Roblox's
        /// LocalStorage\appStorage.json (the same file Roblox's settings write). Only writes when they are not off already,
        /// and only re-reads the file after it changed.
        /// </summary>
        internal static void TurnOffInRobloxSettings()
        {
            lock (StorageLock)
            try
            {
                FileInfo Info = new FileInfo(AppStoragePath);

                if (!Info.Exists) return; // Roblox has not been run yet; nothing to change

                // Never write through a link: the folder is the user's, and something could have pointed it elsewhere
                if (IsLink(Info) || IsLink(Info.Directory) || IsLink(Info.Directory?.Parent)) { Program.Logger.Warn("Roblox's LocalStorage is a link; its background options were left alone"); return; }

                string Stamp = $"{Info.LastWriteTimeUtc.Ticks}:{Info.Length}";

                if (Stamp == CheckedStorage) return;

                string Text = File.ReadAllText(Info.FullName);

                if (string.IsNullOrWhiteSpace(Text) || JsonNode.Parse(Text) is not JsonObject Storage) return; // not what we expect: leave it alone

                bool Set(string Key, bool Value)
                {
                    JsonNode Now = Storage[Key];
                    string Text = Value ? "true" : "false";

                    if (Now?.ToString() == Text) return false;

                    // Roblox writes these as the strings "true"/"false"; a real JSON true/false stays one
                    Storage[Key] = Now is JsonValue Existing && Existing.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? JsonValue.Create(Value) : JsonValue.Create(Text);

                    return true;
                }

                bool Changed = Set("MinimizeToTray", false) | Set("LaunchAtStartup", false);

                if (Changed)
                {
                    Set("SystemTrayModalShown", true); // so Roblox doesn't ask to turn it back on

                    string Temporary = Path.Combine(Info.DirectoryName, $"appStorage.{Guid.NewGuid():N}.ram-tmp");

                    try
                    {
                        using (FileStream Out = new FileStream(Temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (StreamWriter Writer = new StreamWriter(Out, new UTF8Encoding(false)))
                            Writer.Write(Storage.ToJsonString(StorageOptions));

                        File.Move(Temporary, Info.FullName, true); // one rename over the old file: it is never missing, even if this fails
                    }
                    finally { try { File.Delete(Temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

                    Program.Logger.Info("Turned off Roblox's \"run in the background\" and \"start with Windows\" options");

                    Info.Refresh();
                    Stamp = $"{Info.LastWriteTimeUtc.Ticks}:{Info.Length}";
                }

                CheckedStorage = Stamp;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is JsonException || x is InvalidOperationException || x is ArgumentException) // ArgumentException: a key written twice
            {
                Program.Logger.Warn($"Could not turn off Roblox's background options: {x.Message}"); // tried again before the next launch
            }
        }

        private static bool IsLink(FileSystemInfo Item) => Item != null && Item.Exists && (Item.Attributes & FileAttributes.ReparsePoint) != 0;

        /// <summary>Removes Roblox's own "start with Windows" entry, which starts its background process when Windows starts. Only Roblox's entry.</summary>
        internal static void RemoveRobloxStartupEntry()
        {
            try
            {
                using RegistryKey Run = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);

                if (Run?.GetValue(RunValueName) is not string Entry) return;
                if (Entry.IndexOf("\\RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase) < 0) return; // not Roblox's: leave it

                using RegistryKey Writable = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);

                if (Writable == null) return;

                Writable.DeleteValue(RunValueName, false);

                Program.Logger.Info("Removed Roblox's \"start with Windows\" entry");
            }
            catch (Exception x) when (x is UnauthorizedAccessException || x is System.Security.SecurityException || x is IOException)
            {
                Program.Logger.Warn($"Could not remove Roblox's start-up entry: {x.Message}");
            }
        }
    }
}
