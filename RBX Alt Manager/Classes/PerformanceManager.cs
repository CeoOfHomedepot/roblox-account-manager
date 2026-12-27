using RBX_Alt_Manager.Hive;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What the Performance page shows for one running Roblox instance.</summary>
    public class PerformanceInstanceInfo
    {
        public int Pid;
        public long AccountId;
        public double CpuPercent;
        public long RamMB;
        public long CommittedMB;
        public string Status;

        /// <summary>No account could be matched to this instance; AccountId is 0.</summary>
        public bool Unmatched;
        /// <summary>The account's FPS cap or graphics level changed since this instance started, which only a restart applies.</summary>
        public bool NeedsRestart;
        /// <summary>The instance was launched from the manager this session, so a restart can rejoin its server.</summary>
        public bool CanRejoin;
        /// <summary>The most RAM it used lately: right after its memory was freed, RamMB says very little.</summary>
        public long PeakRamMB;
        public int AgeSeconds;
        /// <summary>It has limits on it now that hold it back (not the main account's boosts, and not lifted because it is in use).</summary>
        public bool Limited;
        /// <summary>It runs the way its settings say: not still on the ones it was started with, and nothing held back or let go for the moment. Only then does its use say what those settings cost.</summary>
        public bool AsSet;
    }

    /// <summary>
    /// Watches running Roblox instances, works out which account each belongs to,
    /// and keeps every instance's limits in line with that account's Performance Mode settings.
    /// </summary>
    public static class PerformanceManager
    {
        private const int TickMs = 1500;

        /// <summary>
        /// How often it looks while no Roblox client is open and the Performance page is closed: a pass then only finds
        /// nothing, so waking every 1.5 seconds was wasted. A launch (and anything else that calls Wake) goes back to
        /// TickMs for a while, so a new client is still seen at once.
        /// </summary>
        private const int QuietTickMs = 5000;

        /// <summary>How long after a Wake the quick pace is kept even with nothing open (a launched client takes a few seconds to appear).</summary>
        private const long QuickAfterWakeMs = 60_000;

        private static int Period = TickMs;
        private static long QuickUntil; // Environment.TickCount64

        /// <summary>Wake and SetPace change the pace under this, so one can't undo the other's Timer.Change. Taken before Sync, never inside it.</summary>
        private static readonly object PaceSync = new object();
        private const int MinSecondsBetweenRestarts = 300;
        private const int MinUptimeBeforeRestart = 120;

        public static PerformanceStore Store { get; private set; }

        /// <summary>Raised (on a background thread) after every pass over the running instances.</summary>
        public static event Action Updated;

        /// <summary>Raised (on the calling thread) whenever a setting, a preset or the main account changes, so every view of them stays in step.</summary>
        public static event Action Changed;

        /// <summary>While the Performance page is on screen, instances are tracked even if nothing is enabled.</summary>
        public static bool UiOpen;

        private sealed class Instance
        {
            public int Pid;
            public DateTime StartTime;
            public Process Process;

            public Account Account;
            public int ResolveAttempts;
            public DateTime NextResolve;
            public bool GameClient;      // launched with a ticket and a place to join (not Roblox's helper process), or Roblox's background process a launch was handed to
            public volatile bool Reresolve; // a launch was handed to this background process, or it went back to the tray: match it again
            public DateTime AgeFrom;        // UTC: its start, or when a launch was handed to it (a background process starts long before its game)
            public string TrackerID;
            public string LaunchSignature; // the launch-only settings it started with; null when not known
            public bool NeedsRestart;

            public PerformanceLimiter Limiter;
            public DateTime NextOpenAttempt;
            public string OpenError;

            public string AppliedSignature; // null while no limits are on the process
            public bool HeldBack;           // those limits hold it back, rather than being only boosts
            public bool ForNow;             // automatic tuning, measuring or its window being in use changes its limits for the moment
            public List<string> Failed = new List<string>();
            public DateTime NextGpuRetry;
            public string WindowSignature;
            public bool KeptMinimized;      // the settings last put on its window ask for it to be minimized
            public PerformanceWindowSize SizedTo; // the last size settings gave its window
            public int OpenLooks, OpenTries; // see OpenAgain: how often it still has to be seen open, and how often it was opened
            public bool GrowOnOpen;         // it is given a usable size when it is opened again
            public bool GrownForFocus;      // its smallest window was given a usable size while it was in use
            public bool UnfocusedSinceSized; // it was out of focus at least once after its window was sized (a new window starts in front)
            public DateTime LastTrim = DateTime.UtcNow;
            public long PeakMB;                                  // highest working set seen in the current memory window
            public long LastPeakMB = -1;                         // highest in the window before it; -1 until one has ended
            public DateTime PeakWindowStart = DateTime.UtcNow;   // UTC
            public DateTime LastRealTrim = DateTime.MinValue;    // UTC; when its working set was last emptied (LastTrim also moves when limits change)
            public int TrimEverySeconds;                         // the trim interval in use at the last trim

            public bool Muted;
            public bool WantMute;
            public DateTime LastInFront;    // UTC; when it was last seen being used
            public readonly HashSet<string> Unmuted = new HashSet<string>(); // the audio sessions that were made sure to have sound, see UnmuteNew
            public DateTime NextMuteAttempt;

            public TimeSpan LastCpuTime;
            public DateTime LastCpuSample;
            public double CpuPercent;
            public long RamMB;
            public long CommittedMB;
            public IntPtr Window;

            public bool Restarting;
            public string LiveFpsRefused; // why Windows would not let the live FPS limit pause it
            public string Status = "Detecting account...";
        }

        internal sealed class JoinInfo
        {
            public long Place;
            public string JobID;
            public bool FollowUser;
            public bool JoinVIP;
        }

        private static readonly Dictionary<int, Instance> Instances = new Dictionary<int, Instance>();
        private static readonly ConcurrentDictionary<long, JoinInfo> LastJoins = new ConcurrentDictionary<long, JoinInfo>();
        private static readonly ConcurrentDictionary<long, DateTime> LastRestarts = new ConcurrentDictionary<long, DateTime>();

        private sealed class LaunchRecord
        {
            public long AccountId;
            public Account Account;
            public DateTime At;
            public string LaunchSignature;
        }

        // The launches of this session by browser tracker id. Two accounts can carry the same id (copied or imported data),
        // so the account that actually launched with it last is the one its instance belongs to.
        private static readonly ConcurrentDictionary<string, LaunchRecord> Launches = new ConcurrentDictionary<string, LaunchRecord>();

        // Roblox reads its shared settings files once, while starting. A launch that needs other values waits until the
        // instances we wrote them for have started, so they can never pick up the next account's FPS cap or graphics.
        private static readonly SemaphoreSlim LaunchFiles = new SemaphoreSlim(1, 1);
        private static DateTime LastFilesWrite = DateTime.MinValue;
        private static string LastFilesSignature;
        private const int MaxWaitForStartSeconds = 25;

        private static readonly object HoldSync = new object();
        private static readonly List<StartingLaunch> Starting = new List<StartingLaunch>(); // each launch whose Roblox may still have to read the files. Under HoldSync, like the next two
        private static PerformanceSettings HeldFor;
        private static bool Holding; // HoldSettings is running
        private const int MaxHoldSeconds = RobloxGraphicsSettings.MaxStartSeconds; // Roblox can update itself before it starts; one that never starts must not keep the player's settings away for long

        private static readonly object Sync = new object();

        private static Timer TickTimer;
        private static int Busy;
        private static volatile bool Stopped;
        private static DateTime NextCrashHandlerSweep, NextUnmute;

        /// <summary>True while a client pinned to the background cores is running, which is when the main account stays off them.</summary>
        public static bool BackgroundRunning { get; private set; }

        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr Window);

        public static void Start()
        {
            if (Store != null) return;

            Store = PerformanceStore.Load();

            FrameThrottle.RecoverLeftovers();
            LimitGuard.Enable();

            AppDomain.CurrentDomain.ProcessExit += (s, e) => Shutdown(); // covers exits that skip the main window closing
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Task.WaitAny(new[] { Task.Run(Shutdown) }, 5000); // the limits come off at once, LimitGuard is only for when this can't run. Not waited for longer: the crash may hold a lock this needs

            void Rematch(int Pid)
            {
                lock (Sync)
                    if (Instances.TryGetValue(Pid, out Instance Running)) Running.Reresolve = true;

                Wake();
            }

            RobloxBackground.Adopted += Rematch;
            RobloxBackground.Released += Rematch;

            TickTimer = new Timer(_ => Tick(), null, 3000, TickMs);
        }

        /// <summary>Call after changing any setting so running instances pick it up straight away.</summary>
        public static void SettingsChanged()
        {
            Store?.Save();

            Wake();

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode change handler failed: {x.Message}"); }
        }

        /// <summary>Runs a pass now instead of waiting for the next one. The Performance page calls this when it opens so PIDs show up straight away.</summary>
        public static void Wake()
        {
            lock (PaceSync)
            {
                QuickUntil = Environment.TickCount64 + QuickAfterWakeMs;
                Period = TickMs;

                try { TickTimer?.Change(0, TickMs); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>After a pass: the quiet pace while nothing is open, the quick one otherwise.</summary>
        private static void SetPace()
        {
            lock (PaceSync)
            {
                bool Quiet;

                // Roblox's idle background process doesn't count as open: it can stay for hours with nothing to do. One the
                // manager has limited or muted does, so those are put back promptly.
                lock (Sync) Quiet = !Stopped && !UiOpen && Environment.TickCount64 >= QuickUntil
                    && !Instances.Values.Any(Running => Running.GameClient || Running.AppliedSignature != null || Running.Muted);

                int Wanted = Quiet ? QuietTickMs : TickMs;

                if (Period == Wanted) return;

                Period = Wanted;

                try { TickTimer?.Change(Wanted, Wanted); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>Takes every limit off again. Called when the manager closes.</summary>
        public static void Shutdown()
        {
            FrameThrottle.StopAll(); // before anything that waits: no Roblox may be left paused

            lock (Sync)
            {
                if (Stopped) return;

                Stopped = true;
            }

            WindowNames.Stop();

            try { TickTimer?.Dispose(); } catch { }

            SpinWait.SpinUntil(() => Volatile.Read(ref Busy) == 0, 3000);

            lock (Sync)
            {
                foreach (Instance Running in Instances.Values)
                {
                    try
                    {
                        if (Running.AppliedSignature != null) Running.Limiter?.Revert();
                        if (Running.Muted) ProcessAudio.SetMute(Running.Pid, false);
                    }
                    catch (Exception x) { Program.Logger.Error($"Failed to remove limits from {Running.Pid}: {x.Message}"); }

                    try { WindowNames.Restore(Running.Window); } catch { } // the title only stays right while the manager is watching

                    Running.Limiter?.Dispose();
                    Running.Process?.Dispose();
                }

                Instances.Clear();
            }

            // Nobody is left to do it later. A Roblox that closes after this writes its own values over them: that is put right when the app starts again
            lock (HoldSync) if (Store != null) RobloxGraphicsSettings.PrepareForLaunch(null, Store);

            LimitGuard.Stop();
        }

        /// <summary>The settings Roblox only reads while starting, as one comparable string.</summary>
        public static string LaunchSignatureOf(PerformanceSettings Settings) =>
            Settings == null ? "-" : $"{(Settings.FpsCapOnLaunch ? Settings.FpsCap : 0)}|{(Settings.LowGraphicsOnLaunch ? 1 : 0)}|{ClientFlags.FlagsSignature(Settings)}";

        /// <summary>A launch between the moment the files were written for it and the moment its Roblox has read them.</summary>
        public sealed class StartingLaunch
        {
            internal readonly DateTime At = DateTime.Now;
            internal bool Unfollowed; // nobody will say when its Roblox has started
        }

        /// <summary>
        /// Called by an account right before it launches Roblox. What it returns goes to <see cref="HasStarted"/> (null: nothing to tell). Remember: false for the server a rejoin found, which is only good for now and must not replace the one that was chosen.
        /// </summary>
        public static async Task<StartingLaunch> BeforeLaunch(Account Launching, long PlaceID, string JobID, bool FollowUser, bool JoinVIP, bool Remember)
        {
            if (Launching == null || Store == null) return null; // Performance Mode is not running yet

            StartingLaunch This = null;

            if (Remember) LastJoins[Launching.RobloxId] = new JoinInfo { Place = PlaceID, JobID = JobID, FollowUser = FollowUser, JoinVIP = JoinVIP };

            PcCheck.KeepGraphics();

            PerformanceSettings Settings = Store.GetEffective(Launching.RobloxId);
            string Signature = LaunchSignatureOf(Settings);

            await LaunchFiles.WaitAsync();

            try
            {
                if (LastFilesSignature != null && LastFilesSignature != Signature)
                    await WaitForLastLaunchToStart();

                lock (HoldSync)
                {
                    if (Stopped) return null; // the player's own values are back for good

                    Starting.RemoveAll(Each => (DateTime.Now - Each.At).TotalSeconds > MaxHoldSeconds);
                    Starting.Add(This = new StartingLaunch());
                    HeldFor = Settings;

                    RobloxGraphicsSettings.PrepareForLaunch(Settings, Store);

                    if (!Holding && Store.WrittenGraphics.Count > 0)
                    {
                        Holding = true;
                        _ = Task.Run(HoldSettings);
                    }
                }

                try { ClientFlags.TakeOutFps(Store); }
                catch (Exception x) { Program.Logger.Error($"Could not take an older version's FPS cap out of Roblox's FastFlags: {x.Message}"); }

                try { ClientFlags.ApplyPerformanceFlags(Settings, Store); }
                catch (Exception x) { Program.Logger.Error($"Could not set the FastFlags for {Launching.Username}'s launch: {x.Message}"); }

                LastFilesSignature = Signature;
                LastFilesWrite = DateTime.Now;
            }
            finally { LaunchFiles.Release(); }

            if (!string.IsNullOrEmpty(Launching.TrackerId))
                Launches[Launching.TrackerId] = new LaunchRecord { AccountId = Launching.RobloxId, Account = Launching, At = DateTime.UtcNow, LaunchSignature = Signature };

            return This;
        }

        /// <summary>
        /// The launch's Roblox has a window, so it has read the files; or it will never read them: it was not started after all, or closed again.
        /// Unknown: neither can be told, as when Roblox updates itself first and is then started by its installer.
        /// </summary>
        public static void HasStarted(StartingLaunch Launch, bool Unknown = false)
        {
            if (Launch == null) return;

            lock (HoldSync)
                if (Unknown) Launch.Unfollowed = true;
                else Starting.Remove(Launch);
        }

        /// <summary>Waits until the launches the settings were last written for have read them.</summary>
        private static async Task WaitForLastLaunchToStart()
        {
            for (DateTime Ends = LastFilesWrite.AddSeconds(MaxWaitForStartSeconds); DateTime.Now < Ends && !AllStarted(MaxWaitForStartSeconds);) await Task.Delay(400);
        }

        /// <summary>True when no launch of the last seconds is still to read the files.</summary>
        private static bool AllStarted(int WithinSeconds)
        {
            List<StartingLaunch> Waiting;

            lock (HoldSync) Waiting = Starting.Where(Each => (DateTime.Now - Each.At).TotalSeconds < WithinSeconds).ToList();

            if (Waiting.Count == 0) return true;
            if (Waiting.Any(Each => !Each.Unfollowed)) return false;

            List<RobloxClients.Windowed> Windows = RobloxClients.Windows();

            return Waiting.All(Each => Windows.Any(Found => Found.StartTime >= Each.At));
        }

        /// <summary>
        /// Keeps what was written into Roblox's settings file for a launch there until its Roblox has read it: one that closes or starts
        /// meanwhile writes its own values over them. Then the player's own are put back.
        /// </summary>
        private static async Task HoldSettings()
        {
            try
            {
                for (int Round = 1; ; Round++)
                {
                    await Task.Delay(100);

                    lock (HoldSync)
                    {
                        if (Stopped) return; // under the lock: once the app is closing, nothing may be written after what Shutdown put back

                        if (Round % 5 == 0 && AllStarted(MaxHoldSeconds))
                        {
                            Starting.Clear();
                            Holding = false;
                        }

                        RobloxGraphicsSettings.Keep(Holding ? HeldFor : null, Store);

                        if (!Holding) return;
                    }
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not hold Roblox's settings for a launch: {x.Message}");

                lock (HoldSync) Holding = false; // the next pass puts the player's own back
            }
        }

        /// <summary>The main window of the account's running Roblox, if Performance Mode is tracking one (newest first). Zero when none is known.</summary>
        public static IntPtr WindowOf(long UserID)
        {
            lock (Sync)
                return Instances.Values.Where(Running => Running.Account?.RobloxId == UserID && Running.Window != IntPtr.Zero)
                    .OrderByDescending(Running => Running.StartTime).Select(Running => Running.Window).FirstOrDefault();
        }

        /// <summary>
        /// For the Watcher's "memory too low" check. Null while Performance Mode has no limits on the process: its working
        /// set can then be read as it is. While it has, the working set is emptied on purpose every so often, so right after
        /// a trim even a healthy client looks tiny; its committed memory stays high even once the client is dead, so that
        /// says nothing either. What this returns is the most RAM the client used in the last full memory window and the
        /// current one (each about a minute, ending at a trim): a working client fills back up between trims, a dead or
        /// stuck one does not. This is also used for a while after the limits come off, since the last trim may have just
        /// emptied it. <paramref name="CanTell"/> is false when trims come so often that a client has no time to fill back
        /// up: then nothing can be said and the check is skipped.
        /// </summary>
        public static long? LimitedPeakMB(int Pid, out bool CanTell)
        {
            CanTell = true;

            lock (Sync)
            {
                if (!Instances.TryGetValue(Pid, out Instance Running)) return null;

                bool RecentlyTrimmed = (DateTime.UtcNow - Running.LastRealTrim).TotalSeconds < 2 * MemoryWindowSeconds;

                if (Running.AppliedSignature == null && !RecentlyTrimmed) return null;

                CanTell = !RecentlyTrimmed || Running.TrimEverySeconds >= MinTrimSecondsToJudge;

                return Math.Max(Running.LastPeakMB, Running.PeakMB);
            }
        }

        private const int MinTrimSecondsToJudge = 20; // with trims closer together than this, even a working client may look nearly empty

        private const int MemoryWindowSeconds = 60;      // a window ends after this long at most
        private const int MemoryWindowMinSeconds = 30;   // and at a trim once it is this old, so it holds a full refill

        private static void EndMemoryWindow(Instance Running, DateTime Now)
        {
            Running.LastPeakMB = Running.PeakMB;
            Running.PeakMB = 0;
            Running.PeakWindowStart = Now;
        }

        /// <summary>Where the account was last launched to since the app was opened, or null.</summary>
        internal static JoinInfo LastJoin(long UserID) => LastJoins.TryGetValue(UserID, out JoinInfo Join) ? Join : null;

#if DEBUG
        internal static void TestLaunched(long UserID, JoinInfo Join) => LastJoins[UserID] = Join; // the tests' stand-in for a launch
#endif

        /// <summary>The account Performance Mode matched this Roblox process to, or null.</summary>
        public static Account AccountOf(int Pid)
        {
            lock (Sync) return Instances.TryGetValue(Pid, out Instance Running) ? Running.Account : null;
        }

        /// <summary>True when the window is tracked as a different account's Roblox.</summary>
        public static bool IsWindowOfOtherAccount(IntPtr Window, long UserID)
        {
            lock (Sync)
                return Instances.Values.Any(Running => Running.Window == Window && Running.Account != null && Running.Account.RobloxId != UserID);
        }

        public static List<PerformanceInstanceInfo> Snapshot()
        {
            lock (Sync)
                return Instances.Values.Where(Running => Running.Account != null || (Running.GameClient && Running.ResolveAttempts > 0)).Select(Running => new PerformanceInstanceInfo
                {
                    Pid = Running.Pid,
                    AccountId = Running.Account?.RobloxId ?? 0,
                    CpuPercent = Running.CpuPercent,
                    RamMB = Running.RamMB,
                    CommittedMB = Running.CommittedMB,
                    Status = Running.Status,
                    Unmatched = Running.Account == null,
                    NeedsRestart = Running.NeedsRestart,
                    CanRejoin = Running.Account != null && LastJoins.ContainsKey(Running.Account.RobloxId),
                    PeakRamMB = Math.Max(Running.LastPeakMB, Running.PeakMB),
                    AgeSeconds = (int)Math.Max(0, (DateTime.UtcNow - Running.AgeFrom).TotalSeconds),
                    Limited = Running.AppliedSignature != null && Running.HeldBack,
                    AsSet = !Running.NeedsRestart && !Running.ForNow && !Running.Restarting
                }).ToList();
        }

        private static void Tick()
        {
            if (Stopped || Store == null) return;
            if (Interlocked.Exchange(ref Busy, 1) == 1) return;

            bool Scanned = false;

            LimitGuard.Rest();

            try
            {
                lock (HoldSync) if (!Holding) RobloxGraphicsSettings.Keep(null, Store); // a Roblox that closes writes the FPS cap and graphics it had back into its settings

                bool Wanted = UiOpen || Store.AnyEnabled || Store.AnyLiveFps || Store.MuteUsed || WindowNames.Enabled || WindowNames.AnyApplied; // AnyApplied: titles are put back after the setting is turned off

                lock (Sync)
                {
                    if (Stopped) return;

                    if (!Wanted && !Instances.Values.Any(Running => Running.AppliedSignature != null || Running.Muted))
                    {
                        foreach (Instance Running in Instances.Values) { FrameThrottle.Remove(Running.Pid); Running.Limiter?.Dispose(); Running.Process?.Dispose(); WindowNames.Forget(Running.Window); }

                        Instances.Clear();

                        return;
                    }
                }

                Scan();
                Scanned = true;
            }
            catch (Exception x) { Program.Logger.Error($"Performance Mode pass failed: {x}"); }
            finally
            {
                Volatile.Write(ref Busy, 0);

                if (!Stopped) SetPace();
            }

            if (Scanned)
                try { Updated?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode update handler failed: {x.Message}"); }
        }

        private static void Scan()
        {
            DateTime Now = DateTime.UtcNow;
            HashSet<int> Alive = new HashSet<int>();

            foreach (Process Found in RobloxClients.Shared()) // not OpenShared: a new one is kept
            {
                bool Keep = false;

                try
                {
                    DateTime StartTime = Found.StartTime.ToUniversalTime(); // throws when Roblox is elevated and we are not

                    Alive.Add(Found.Id);

                    lock (Sync)
                    {
                        if (Instances.TryGetValue(Found.Id, out Instance Known) && Known.StartTime != StartTime)
                        {
                            Forget(Known); // the PID was reused by a new instance
                            Known = null;
                        }

                        if (Known == null)
                        {
                            Instances[Found.Id] = new Instance { Pid = Found.Id, StartTime = StartTime, AgeFrom = StartTime, Process = Found, LastCpuSample = Now, NextResolve = Now };
                            Keep = true;
                        }
                    }
                }
                catch (Exception x) when (x is System.ComponentModel.Win32Exception || x is InvalidOperationException || x is NotSupportedException) { }
                finally { if (!Keep) Found.Dispose(); }
            }

            List<Instance> Current;

            lock (Sync)
            {
                foreach (Instance Gone in Instances.Values.Where(Running => !Alive.Contains(Running.Pid)).ToList())
                    Forget(Gone);

                Current = Instances.Values.ToList();
            }

            ResolveAccounts(Current, Now);

            ForgetRemovedMain();

            BackgroundRunning = Current.Any(Running => Running.Account != null && Store.GetPreset(Running.Account.RobloxId) == PerformancePreset.Background);

            UpdateTuning(Current, Now);

            IntPtr Focused = Win32.WindowInFront();

            if (AntiAfk.IsBorrowed(Focused)) Focused = IntPtr.Zero; // only borrowed for a key press: not "in use", so its limits stay on

            foreach (Instance Running in Current)
            {
                try
                {
                    IntPtr OldWindow = Running.Window;

                    UpdateStats(Running, Now);

                    if (OldWindow != IntPtr.Zero && OldWindow != Running.Window) WindowNames.Forget(OldWindow);

                    Evaluate(Running, Now, Focused);
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // exited mid-pass; removed next time

                if (Stopped) break; // Shutdown may already have put the titles back

                try { WindowNames.Update(Running.Window, Running.GameClient ? Running.Account : null); }
                catch (Exception x) { Program.Logger.Error($"Could not update the window title of {Running.Pid}: {x.Message}"); }
            }

            WindowNames.PassDone();

            UnmuteNew(Current, Now);

            if (Store.CloseLeftoverCrashHandlers && Now >= NextCrashHandlerSweep)
            {
                NextCrashHandlerSweep = Now.AddSeconds(30);

                CloseLeftoverCrashHandlers(Alive);
            }
        }

        /// <summary>A main account that was removed from the manager would leave every other account on Background with nothing to make room for.</summary>
        private static void ForgetRemovedMain()
        {
            long? Main = Store.MainUserID;

            if (Main == null) return;

            try
            {
                List<Account> Accounts = AccountManager.ListedAccounts;

                if (Accounts == null || Accounts.Count == 0 || Accounts.Any(Candidate => Candidate.RobloxId == Main.Value)) return; // an empty list is one that has not loaded yet
            }
            catch (InvalidOperationException) { return; } // list changed while reading; check again next pass

            if (AccountManager.AccountsAndRemoved().Any(Candidate => Candidate.RobloxId == Main.Value)) return; // removed a moment ago: an undo may put it back

            Store.SetMain(Main.Value, false);
            Store.Save();

            Program.Logger.Info("The main account is no longer in the manager, so no account is marked as main");

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode change handler failed: {x.Message}"); }
        }

        private static void Forget(Instance Gone)
        {
            FrameThrottle.Remove(Gone.Pid);

            // It may still be running (Windows would not say for a moment). Once the limiter is let go, nothing can take its CPU cap off any more:
            // the game would run in bursts until it is closed. On a process that has closed this does nothing.
            if (Gone.AppliedSignature != null) Gone.Limiter?.Revert();

            Gone.Limiter?.Dispose();
            Gone.Process?.Dispose();
            LimitGuard.SetMuted(Gone.Pid, false);

            WindowNames.Forget(Gone.Window);

            Instances.Remove(Gone.Pid);
        }

        /// <summary>Matches new instances to accounts through the browser tracker id on their command line.</summary>
        private static void ResolveAccounts(List<Instance> Current, DateTime Now)
        {
            // No limit on tries: an instance that cannot be matched yet (accounts still loading, or added later) is looked at
            // again less and less often, instead of being dropped from the Performance page for good.
            List<Instance> Pending = Current.Where(Running => Running.Reresolve || (Running.Account == null && Now >= Running.NextResolve)).ToList();

            if (Pending.Count == 0) return;

            Dictionary<int, string> CommandLines;

            try { CommandLines = RobloxClients.CommandLines(); }
            catch (Exception x) { CommandLines = new Dictionary<int, string>(); Program.Logger.Error($"Could not read Roblox command lines: {x.Message}"); }

            List<Account> Accounts = null;

            try { Accounts = AccountManager.ListedAccounts?.ToList(); } catch (InvalidOperationException) { } // list changed while copying; try again next pass

            foreach (Instance Running in Pending)
            {
                if (Running.Reresolve)
                {
                    Running.Reresolve = false;
                    Running.Account = null;
                    Running.ResolveAttempts = 0;
                    Running.AgeFrom = RobloxBackground.AdoptedAt(Running.Pid)?.ToUniversalTime() ?? Running.StartTime;

                    RemoveLimits(Running); // the old account's limits; the new account's (if any) are put on in this pass
                }

                Running.ResolveAttempts++;
                Running.NextResolve = Now.AddSeconds(Running.ResolveAttempts < 5 ? 2 : Running.ResolveAttempts < 40 ? 15 : 60);

                if (!CommandLines.TryGetValue(Running.Pid, out string CommandLine) || CommandLine == null) continue;

                Running.GameClient = RobloxBackground.IsGameClient(Running.Pid, CommandLine);
                Running.TrackerID = RobloxBackground.TrackerOf(Running.Pid, CommandLine);

                // Roblox's helper process: never an account's. Roblox's idle background process becomes one only when a
                // launch is handed to it, and then RobloxBackground.Adopted asks for it to be matched again.
                if (!Running.GameClient) { Running.NextResolve = DateTime.MaxValue; continue; }

                if (Accounts == null || string.IsNullOrEmpty(Running.TrackerID))
                {
                    Running.Status = "Not launched from the manager, so its account is unknown";
                    continue;
                }

                Running.Account = MatchAccount(Running, Accounts);

                if (Running.Account != null) Running.Status = "Off";
                else Running.Status = "No account in the manager has this instance's launch id";
            }
        }

        private static Account MatchAccount(Instance Running, List<Account> Accounts)
        {
            // A background process a launch was handed to: its own start was long before the launch, so the launch records can't match it
            long HandedTo = RobloxBackground.AdoptedUser(Running.Pid);

            if (HandedTo != 0) return Accounts.FirstOrDefault(Candidate => Candidate.RobloxId == HandedTo);

            // A launch from this session is the surest match: it also tells two accounts that share a tracker id apart.
            if (Launches.TryGetValue(Running.TrackerID, out LaunchRecord Launch) && Launch.At <= Running.StartTime.AddSeconds(5) && (Running.StartTime - Launch.At).TotalMinutes < 10)
            {
                Running.LaunchSignature = Launch.LaunchSignature;

                return Accounts.FirstOrDefault(Candidate => Candidate.RobloxId == Launch.AccountId) ?? Launch.Account;
            }

            List<Account> Sharing = Accounts.Where(Candidate => Candidate.TrackerId == Running.TrackerID).ToList();

            if (Sharing.Count > 1)
                Program.Logger.Warn($"Roblox {Running.Pid} carries a launch id shared by {string.Join(", ", Sharing.Select(Each => Each.Username))}; it was launched before the manager started, so it is shown under {Sharing[0].Username}. Relaunching those accounts gives each its own id.");

            return Sharing.FirstOrDefault();
        }

        private static void UpdateStats(Instance Running, DateTime Now)
        {
            Running.Process.Refresh();

            TimeSpan CpuTime = Running.Process.TotalProcessorTime;
            double Elapsed = (Now - Running.LastCpuSample).TotalMilliseconds;

            if (Elapsed > 200)
            {
                if (Running.LastCpuTime != TimeSpan.Zero)
                    Running.CpuPercent = Math.Max(0, (CpuTime - Running.LastCpuTime).TotalMilliseconds / Elapsed / Environment.ProcessorCount * 100);

                Running.LastCpuTime = CpuTime;
                Running.LastCpuSample = Now;
            }

            // Asked of the process itself: WorkingSet64 and PrivateMemorySize64 on a refreshed Process listed every process on
            // the PC again for each client, about 12 ms apiece every 1.5 seconds (nearly all of the manager's CPU with clients open).
            if (!ProcessReader.ReadMemory(Running.Pid, out long WorkingSet, out long Private)) // Windows would not answer for it (e.g. a client run as administrator)
            {
                WorkingSet = Running.Process.WorkingSet64;
                Private = Running.Process.PrivateMemorySize64;
            }

            Running.RamMB = WorkingSet / 1024 / 1024;
            Running.CommittedMB = Private / 1024 / 1024;

            if ((Now - Running.PeakWindowStart).TotalSeconds >= MemoryWindowSeconds) EndMemoryWindow(Running, Now);

            Running.PeakMB = Math.Max(Running.PeakMB, Running.RamMB);
            Running.Window = Running.Process.MainWindowHandle;
        }

        /// <summary>
        /// True while the instance is the one being used. Any window of its own in front counts: compared with its main window alone, a client
        /// with a second window could be taken for a background one while it was played, and be slowed down and muted.
        /// </summary>
        private static bool InFront(Instance Running, IntPtr Focused) => Focused != IntPtr.Zero && (Running.Window == Focused || Win32.IsOf(Focused, Running.Pid));

        /// <summary>True while the window is being used and the account's settings lift their limits for that.</summary>
        private static bool PausedForFocus(Instance Running, PerformanceSettings Wanted, IntPtr Focused) =>
            Wanted != null && Wanted.PauseWhileFocused && Running.Window != IntPtr.Zero && InFront(Running, Focused) && !PerformanceLimiter.IsMinimized(Running.Window);

        /// <summary>How long an instance still counts as used after something else came in front: a notification, an overlay or a key press by anti-AFK must not slow it down for a moment.</summary>
        private const int StillInUseSeconds = 3;

        private static void Evaluate(Instance Running, DateTime Now, IntPtr Focused)
        {
            if (InFront(Running, Focused)) Running.LastInFront = Now;
            else if ((Now - Running.LastInFront).TotalSeconds < StillInUseSeconds) Focused = Running.Window;

            PerformanceSettings Wanted = Running.Account == null ? null : Store.GetEffective(Running.Account.RobloxId, BackgroundRunning);

            // The mute is lifted with the other limits while the window is in use, and comes back once it is not.
            UpdateMute(Running, Wanted != null && Wanted.Mute && !PausedForFocus(Running, Wanted, Focused), Now);

            if (Running.Account == null) { FrameThrottle.Remove(Running.Pid); return; }

            Running.NeedsRestart = Running.LaunchSignature != null && Running.LaunchSignature != LaunchSignatureOf(Wanted);

            if (Running.NeedsRestart && Running.Restarting) Running.NeedsRestart = false;

            Evaluate(Running, Now, Focused, Wanted);

            if (Running.NeedsRestart && !Running.Restarting)
                Running.Status += " · FPS cap or graphics changed: restart to apply";

            LimitFps(Running, Now, Focused);
        }

        /// <summary>How long a new game runs at full speed before a live FPS limit starts, so it can load and join.</summary>
        private const int LiveFpsDelaySeconds = 20;

        /// <summary>The same for one Account Control waits for, at most, also after a teleport: loading at a few FPS, it would be taken for one that never joined and be launched again and again.</summary>
        private const int LiveFpsControlledDelaySeconds = 180;

        /// <summary>
        /// Puts the account's live FPS limit on this instance, changes it or takes it off. It is separate from the FPS cap of a preset, which
        /// Roblox only reads while starting: with both, the lower one decides, because a game can't be paused into running faster.
        /// </summary>
        private static void LimitFps(Instance Running, DateTime Now, IntPtr Focused)
        {
            int? Fps = Store.GetLiveFps(Running.Account.RobloxId, out bool WhileFocused);

            // An account that was removed keeps its settings (an undo may put it back), but nobody could turn its limit off.
            // Roblox's background process is never paused, not even while it plays: other launches talk to it.
            if (Fps == null || !Running.GameClient || RobloxBackground.AdoptedAt(Running.Pid) != null || !AccountManager.IsListed(Running.Account)) { FrameThrottle.Remove(Running.Pid); return; }

            double Wait = LiveFpsDelaySeconds - (Now - Running.StartTime).TotalSeconds;
            bool Joining = HiveServer.AwaitsClient(Running.Account, Running.StartTime.ToLocalTime(), Now.ToLocalTime().AddSeconds(-LiveFpsControlledDelaySeconds));

            if (Wait > 0 || Joining || Running.Window == IntPtr.Zero)
            {
                FrameThrottle.Remove(Running.Pid);
                Running.Status += $" · live {Fps} FPS limit starts {(Wait > 0 ? $"in {Math.Ceiling(Wait):0}s" : Joining ? "once its script has connected" : "once the game has a window")}";

                return;
            }

            // Windows takes its window for frozen: the pauses leave it too little time (a busy PC, a heavy game), so it gets to catch up
            if (IsHungAppWindow(Running.Window)) FrameThrottle.LetRun(Running.Pid, 10);

            int Own = OwnFps(Running);
            bool InUse = !WhileFocused && InFront(Running, Focused) && !PerformanceLimiter.IsMinimized(Running.Window);
            string Refused;

            FrameCounter.ListCards(); // before the lock

            lock (Sync) // Restart takes the limit off on another thread: not put back on after that
            {
                if (Running.Restarting || !Instances.ContainsKey(Running.Pid)) return;

                Refused = FrameThrottle.Set(Running.Pid, Running.StartTime, Running.Window, Fps.Value, Own, WhileFocused, InUse);
            }

            if (Refused != Running.LiveFpsRefused && Refused != null) Program.Logger.Warn($"No live FPS limit on Roblox {Running.Pid}: {Refused}");

            Running.LiveFpsRefused = Refused;
            Running.Status += Refused != null ? $" · no live FPS limit ({Refused})"
                : InUse ? $" · live {Fps} FPS limit lifted while the window is in use"
                : Fps >= Own ? $" · live {Fps} FPS limit not needed (it runs at {Own} FPS or less)"
                : $" · live limit about {Fps} FPS";
        }

        /// <summary>What the instance runs at by itself: the FPS cap it was launched with, else the player's own from Roblox's settings, or Roblox's usual 60.</summary>
        private static int OwnFps(Instance Running)
        {
            if (int.TryParse(Running.LaunchSignature?.Split('|')[0], out int Launched) && Launched > 0) return Launched;

            return Store.NormalGraphics?.FramerateCap is int Chosen && Chosen > 0 ? Chosen : 60;
        }

        private static void Evaluate(Instance Running, DateTime Now, IntPtr Focused, PerformanceSettings Wanted)
        {
            Running.ForNow = false;

            if (Wanted == null)
            {
                RemoveLimits(Running);
                if (Running.KeptMinimized) StopMinimizing(Running, PerformanceWindowSize.Unchanged);
                OpenAgain(Running);
                Running.WindowSignature = null;
                Running.Status = "Off";

                return;
            }

            double Age = (Now - Running.AgeFrom).TotalSeconds;

            if (Age < Wanted.ApplyDelaySeconds)
            {
                Running.Status = $"Starting (limits in {Math.Ceiling(Wanted.ApplyDelaySeconds - Age):0}s)";

                return;
            }

            if (Running.Limiter == null)
            {
                if (Now < Running.NextOpenAttempt) { Running.Status = Running.OpenError ?? "Waiting..."; return; }

                Running.Limiter = PerformanceLimiter.Open(Running.Pid, out Running.OpenError);

                if (Running.Limiter == null)
                {
                    Running.NextOpenAttempt = Now.AddSeconds(15);
                    Running.Status = Running.OpenError;

                    return;
                }
            }

            Running.Limiter.SetInUse(InFront(Running, Focused) && !PerformanceLimiter.IsMinimized(Running.Window));

            if (IsLifted(Running.Pid, Now))
            {
                RemoveLimits(Running);

                Running.HeldBack = false;
                Running.ForNow = true;
                Running.Status = "Limits off for a moment (measuring)";

                return;
            }

            // Not the window the player is in, whatever its preset: with "pause while in use" off it would stay slow in their hands
            bool Tuned = TuneStep > 0 && CanTune(Running, Wanted, Now) && !InFront(Running, Focused);

            if (Tuned) { Wanted = AutoTune.Tighten(Wanted, TuneStep, Environment.ProcessorCount); Running.ForNow = true; }

            bool WindowJustSet = ApplyWindowMode(Running, Wanted);

            OpenAgain(Running);

            if (!WindowJustSet && Running.Window != IntPtr.Zero && !InFront(Running, Focused)) Running.UnfocusedSinceSized = true;

            if (PausedForFocus(Running, Wanted, Focused))
            {
                // A window opened at the smallest size (Background) is too small to play in, so it is given a usable size
                // once. It is not shrunk or minimized again when it loses focus: the player brought it up on purpose.
                // Not in the pass that just sized or minimized it (those changes may not have reached the window yet), and only once
                // the player has clicked back into it: a new window starts in front, which is not the player bringing it up.
                if (Wanted.WindowSize == PerformanceWindowSize.Smallest && !Running.GrownForFocus && Running.UnfocusedSinceSized && !WindowJustSet && !WindowArranger.Enabled)
                {
                    Running.GrownForFocus = true;
                    PerformanceLimiter.ResizeWindow(Running.Window, PerformanceWindowSize.Medium, 0, 0);
                }

                // The limits come off while the window is in use, but boosts stay: that is when they matter most.
                PerformanceSettings Paused = Wanted.WhilePaused();

                Running.HeldBack = false;
                Running.ForNow |= !Wanted.Boosts;

                if (!Paused.Boosts) RemoveLimits(Running);
                else
                {
                    ApplyIfChanged(Running, Paused, "paused:" + Paused.Signature(), Now);
                    RetryGpuPriority(Running, Paused, Age, Now);
                }

                Running.Status = "Paused (window is focused)";

                return;
            }

            ApplyIfChanged(Running, Wanted, Wanted.Signature(), Now);
            RetryGpuPriority(Running, Wanted, Age, Now);
            Running.HeldBack = !Wanted.Boosts;

            if (Wanted.TrimRam && (Now - Running.LastTrim).TotalSeconds >= Wanted.TrimIntervalSeconds)
            {
                if ((Now - Running.PeakWindowStart).TotalSeconds >= MemoryWindowMinSeconds) EndMemoryWindow(Running, Now); // the window holds what it filled back up to since the last trim

                Running.Limiter.TrimWorkingSet();
                Running.LastTrim = Now;
                Running.LastRealTrim = Now;
                Running.TrimEverySeconds = Wanted.TrimIntervalSeconds;
            }

            Running.Status = Running.Failed.Count > 0 ? $"Active (could not set: {string.Join(", ", Running.Failed)})" : "Active";

            if (Tuned) Running.Status += $" · held back more while the PC is full (at most {Wanted.CpuCapPercent}% CPU)";

            if (Wanted.RestartOnHighRam && Running.CommittedMB > Wanted.RestartRamMB && Age > MinUptimeBeforeRestart && !Running.Restarting)
                TryRestart(Running, Now);
        }

        /// <summary>
        /// Closes the given accounts' instances and joins them back to the same server, so settings Roblox only reads while
        /// starting (FPS cap, graphics) take effect. Only instances launched from the manager this session can be rejoined.
        /// </summary>
        /// <returns>How many instances were restarted, and how many could not be because their server is not known.</returns>
        public static (int Restarted, int Skipped) RestartToApply(IEnumerable<long> UserIDs, bool OnlyIfNeeded)
        {
            HashSet<long> Wanted = new HashSet<long>(UserIDs);
            int Restarted = 0, Skipped = 0;
            DateTime Now = DateTime.UtcNow;

            lock (Sync)
                foreach (Instance Running in Instances.Values.ToList())
                {
                    if (Running.Account == null || !Wanted.Contains(Running.Account.RobloxId) || Running.Restarting) continue;
                    if (OnlyIfNeeded && !Running.NeedsRestart) continue;

                    if (!LastJoins.ContainsKey(Running.Account.RobloxId) || !AccountManager.IsListed(Running.Account)) { Skipped++; continue; }

                    LastRestarts[Running.Account.RobloxId] = Now;
                    Restart(Running, "Restarting to apply new settings");
                    Restarted++;
                }

            return (Restarted, Skipped);
        }

        #region Automatic tuning and measuring

        private const int TuneAfterSeconds = 60; // a game that is still loading gets what it needs

        private static readonly AutoTune Tuner = new AutoTune();
        private static GpuStats TuneCard;
        private static CpuLoad TuneProcessor;

        /// <summary>How far automatic tuning holds background accounts back now; 0 is not at all.</summary>
        public static int TuneStep { get; private set; }

        /// <summary>Automatic tuning has a main account to make room for and an account to hold back.</summary>
        public static bool TuneWatching { get; private set; }

        /// <summary>How busy the PC was at automatic tuning's last look, in percent.</summary>
        public static (double Processor, double Card) TuneLoad { get; private set; }

        /// <summary>The account marked as the main one (which may have settings of its own), or any on the Main preset.</summary>
        private static bool IsMain(Instance Running) => Store.IsMain(Running.Account.RobloxId) || Store.GetPreset(Running.Account.RobloxId) == PerformancePreset.Main;

        private static bool CanTune(Instance Running, PerformanceSettings Wanted, DateTime Now) =>
            Running.GameClient && Wanted != null && !Wanted.Boosts && !IsMain(Running) && (Now - Running.AgeFrom).TotalSeconds >= TuneAfterSeconds;

        /// <summary>Reads how busy the PC is and moves automatic tuning's step. Does nothing, and keeps nothing open, while it is off or has nothing to do.</summary>
        private static void UpdateTuning(List<Instance> Current, DateTime Now)
        {
            List<Instance> Background = Store.AutoTune && Current.Any(Running => Running.Account != null && IsMain(Running))
                ? Current.Where(Running => Running.Account != null && CanTune(Running, Store.GetEffective(Running.Account.RobloxId, BackgroundRunning), Now)).ToList() : new List<Instance>();
            bool On = Background.Count > 0;

            TuneWatching = On;

            if (!On)
            {
                if (TuneStep > 0) Program.Logger.Info("Automatic tuning: back to the accounts' own limits");

                Tuner.Reset();
                TuneStep = 0;
                TuneCard?.Dispose();
                TuneCard = null;
                TuneProcessor = null;

                return;
            }

            if (TuneProcessor == null)
            {
                TuneProcessor = new CpuLoad();
                TuneCard = GpuStats.Open();

                return; // the first look has nothing to compare with
            }

            TuneLoad = (TuneProcessor.Look(), TuneCard?.Look() == true ? TuneCard.Busy : 0);

            lock (LiftSync) if (Lifted != null) return; // the limits are off for measuring, which says nothing about the usual

            double Processor = AutoTune.Counts(TuneLoad.Processor, Background.Sum(Running => Running.CpuPercent)), Card = AutoTune.Counts(TuneLoad.Card, Background.Sum(Running => TuneCard?.BusyBy.GetValueOrDefault(Running.Pid) ?? 0));

            if (!Tuner.Feed(Now, Processor, Card)) return;

            TuneStep = Tuner.Step;

            Program.Logger.Info($"Automatic tuning: step {TuneStep} of {AutoTune.Steps} (processor {TuneLoad.Processor:0}%, graphics card {TuneLoad.Card:0}%)");
        }

        private static readonly object LiftSync = new object();
        private static HashSet<int> Lifted;
        private static DateTime LiftedUntil;

        private static bool IsLifted(int Pid, DateTime Now)
        {
            lock (LiftSync)
            {
                if (Lifted != null && Now >= LiftedUntil) Lifted = null; // whoever asked never came back

                return Lifted?.Contains(Pid) == true;
            }
        }

        /// <summary>Takes the limits off these instances for a moment, so SavingsTest can see what they do. They come back at EndLift, or by themselves after AtMost.</summary>
        internal static void Lift(IEnumerable<int> Pids, TimeSpan AtMost)
        {
            lock (LiftSync) { Lifted = Pids.ToHashSet(); LiftedUntil = DateTime.UtcNow + AtMost; }

            Wake();
        }

        internal static void EndLift()
        {
            lock (LiftSync) { if (Lifted == null) return; Lifted = null; }

            Wake();
        }

        #endregion

        private static void ApplyIfChanged(Instance Running, PerformanceSettings Settings, string Signature, DateTime Now)
        {
            if (Running.AppliedSignature == Signature) return;

            Running.Failed = Running.Limiter.Apply(Settings);
            Running.AppliedSignature = Signature;
            LimitGuard.Hold(Running.Limiter);
            Running.LastTrim = Now;
            Running.NextGpuRetry = Now.AddSeconds(GpuRetryEverySeconds);

            Program.Logger.Info($"Performance Mode applied to {Running.Pid} ({Running.Account.Username}){(Running.Failed.Count > 0 ? $", could not set: {string.Join(", ", Running.Failed)}" : "")}");
        }

        /// <summary>
        /// Windows only takes a GPU priority once the process has opened the graphics card, which Roblox does a moment after
        /// it starts. Limits applied before that would otherwise never get it, so it is tried again for a few minutes.
        /// </summary>
        private static void RetryGpuPriority(Instance Running, PerformanceSettings Settings, double Age, DateTime Now)
        {
            if (!Running.Failed.Contains(PerformanceLimiter.GpuPriorityFailure) || Age > GpuRetryForSeconds || Now < Running.NextGpuRetry) return;

            Running.NextGpuRetry = Now.AddSeconds(GpuRetryEverySeconds);

            if (!Running.Limiter.ApplyGpuPriority(Settings)) return;

            Running.Failed.Remove(PerformanceLimiter.GpuPriorityFailure);

            Program.Logger.Info($"GPU priority set on {Running.Pid} ({Running.Account.Username}) after the graphics card was opened");
        }

        private const int GpuRetryEverySeconds = 5, GpuRetryForSeconds = 180;

        private static void RemoveLimits(Instance Running)
        {
            if (Running.AppliedSignature == null) return;

            Running.Limiter?.Revert();
            LimitGuard.Drop(Running.Pid);
            Running.AppliedSignature = null;
            Running.HeldBack = false;
            Running.Failed.Clear();

            Program.Logger.Info($"Performance Mode limits removed from {Running.Pid}");
        }

        /// <summary>Its settings no longer ask for a minimized window: <see cref="OpenAgain"/> opens it, in this pass and the next ones.</summary>
        /// <param name="Size">The size the settings it gets now ask for.</param>
        private static void StopMinimizing(Instance Running, PerformanceWindowSize Size)
        {
            Running.KeptMinimized = false;
            Running.OpenLooks = 2;
            Running.OpenTries = 0;
            // It would open at the smallest size, too small to play in
            Running.GrowOnOpen = Size == PerformanceWindowSize.Unchanged && Running.SizedTo == PerformanceWindowSize.Smallest && !Running.GrownForFocus;
        }

        /// <summary>
        /// Opens a window that earlier settings kept minimized, behind the others. Done once it was seen open in two passes in a row: a
        /// Roblox that is still loading minimizes itself late, and a picture or Anti-AFK opens a minimized window only for a moment.
        /// </summary>
        private static void OpenAgain(Instance Running)
        {
            if (Running.OpenLooks == 0 || Running.Window == IntPtr.Zero) return;

            if (!PerformanceLimiter.IsMinimized(Running.Window)) { Running.OpenLooks--; return; }

            if (!Monitor.TryEnter(WindowCapture.WindowGate)) return; // in use for a picture or Anti-AFK, which puts it back first

            try
            {
                Running.OpenLooks = ++Running.OpenTries < 10 ? 2 : 0; // one that will not open is left alone in the end

                if (Running.GrowOnOpen && !WindowArranger.Enabled)
                {
                    PerformanceLimiter.ResizeWindow(Running.Window, PerformanceWindowSize.Medium, 0, 0);
                    Running.SizedTo = PerformanceWindowSize.Medium;
                }

                PerformanceLimiter.ReopenWindow(Running.Window);
            }
            finally { Monitor.Exit(WindowCapture.WindowGate); }
        }

        /// <returns>True when the window was changed in this pass.</returns>
        private static bool ApplyWindowMode(Instance Running, PerformanceSettings Wanted)
        {
            if (Running.Window == IntPtr.Zero) return false;

            string Signature = $"{Wanted.MinimizeWindow}:{Wanted.WindowSize}:{Wanted.WindowWidth}x{Wanted.WindowHeight}";

            if (Running.WindowSignature == Signature) return false; // done once, so the player can still restore or resize the window

            Running.WindowSignature = Signature;
            Running.UnfocusedSinceSized = false;

            // Sized first, so a window that is also minimized opens at that size when restored.
            // With a window layout on, the layout decides each window's size and place.
            if (!WindowArranger.Enabled)
            {
                PerformanceLimiter.ResizeWindow(Running.Window, Wanted.WindowSize, Wanted.WindowWidth, Wanted.WindowHeight);

                if (Wanted.WindowSize != PerformanceWindowSize.Unchanged) Running.SizedTo = Wanted.WindowSize;
            }

            // Minimized for the settings it had, it draws nothing: with settings that don't ask for that it has to open again.
            if (Wanted.MinimizeWindow)
            {
                PerformanceLimiter.MinimizeWindow(Running.Window);
                Running.OpenLooks = 0;
            }
            else if (Running.KeptMinimized)
                StopMinimizing(Running, Wanted.WindowSize);

            Running.KeptMinimized = Wanted.MinimizeWindow;
            Running.GrownForFocus = false;

            return true;
        }

        private static void UpdateMute(Instance Running, bool WantMute, DateTime Now)
        {
            Running.WantMute = WantMute;

            if (WantMute)
            {
                if (Now < Running.NextMuteAttempt) return;

                if (!Store.MuteUsed) { Store.MuteUsed = true; Store.Save(); }

                bool Done = ProcessAudio.SetMute(Running.Pid, true); // false until Roblox has played its first sound

                Running.Muted |= Done;
                if (Done) LimitGuard.SetMuted(Running.Pid, true);
                Running.Unmuted.Clear();
                Running.NextMuteAttempt = Now.AddSeconds(Done ? 30 : 5);

                return;
            }

            if (Running.Muted)
            {
                ProcessAudio.SetMute(Running.Pid, false);

                Running.Muted = false;
                LimitGuard.SetMuted(Running.Pid, false);
                Running.NextMuteAttempt = Now; // unmuted while its window is in use: mute again as soon as it is not
            }
        }

        private const int UnmuteEverySeconds = 5;

        /// <summary>
        /// Gives sound to every instance that should have it, for as long as it runs: Roblox can open its sound minutes after it started
        /// and more than once (another output device, voice chat, a background process that gets a game), each time muted.
        /// </summary>
        private static void UnmuteNew(List<Instance> Current, DateTime Now)
        {
            // Windows remembers the mixer's mute per program, so an instance started after a muted one can begin muted.
            // Once the mute option has ever been used, make sure instances that should have sound actually do.
            if (Stopped || !Store.MuteUsed || Now < NextUnmute) return;

            NextUnmute = Now.AddSeconds(UnmuteEverySeconds);

            ProcessAudio.UnmuteNew(Current.Where(Running => !Running.WantMute).ToDictionary(Running => Running.Pid, Running => Running.Unmuted));
        }

        private static void TryRestart(Instance Running, DateTime Now)
        {
            Account Owner = Running.Account;

            if (!AccountManager.IsListed(Owner))
            {
                Running.Status = "Active (over the memory limit, but its account was removed so it cannot be rejoined)";

                return;
            }

            if (!LastJoins.TryGetValue(Owner.RobloxId, out JoinInfo Join))
            {
                Running.Status = "Active (over the memory limit, but it was not launched in this session so it cannot be rejoined)";

                return;
            }

            if (LastRestarts.TryGetValue(Owner.RobloxId, out DateTime Last) && (Now - Last).TotalSeconds < MinSecondsBetweenRestarts) return;

            LastRestarts[Owner.RobloxId] = Now;

            Program.Logger.Info($"Restarting {Running.Pid} ({Owner.Username}): {Running.CommittedMB} MB committed");

            Restart(Running, "Restarting (memory limit reached)");

            ClientAlerts.ClosedByManager(Owner, "is being restarted: it used too much memory");
        }

        private static void Restart(Instance Running, string Status)
        {
            Account Owner = Running.Account;

            if (!LastJoins.TryGetValue(Owner.RobloxId, out JoinInfo Join)) return;

            Running.Restarting = true;
            Owner.StartedOrClosedAt = DateTime.UtcNow; // brought back below: not a crash to rejoin after as well
            Running.Status = Status;

            FrameThrottle.Remove(Running.Pid); // it has to be running to close itself properly

            int Pid = Running.Pid;
            DateTime Asked = DateTime.UtcNow;

            IDisposable Underway = AccountManager.JoinUnderway(); // from here on it is closed until it is back

            _ = Task.Run(async () => { using (Underway) await CloseAndRejoin(Pid, Owner, Join, Asked); }); // the client gets seconds to close
        }

        private static async Task CloseAndRejoin(int Pid, Account Owner, JoinInfo Join, DateTime Asked)
        {
            try
            {
                using (Process Target = Process.GetProcessById(Pid))
                {
                    RobloxClients.AskToClose(Target); // lets Roblox leave the server cleanly first

                    if (!Target.WaitForExit(3000) && RobloxBackground.CloseClient(Target)) // Roblox's background process only goes back to the tray
                        Target.WaitForExit(5000);
                }
            }
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }

            try
            {
                await Task.Delay(3000);

                if (AccountManager.WhyStopped(Asked) != null) return; // everything was closed meanwhile: don't bring this one back

                string Result = await Owner.JoinServer(Join.Place, Join.JobID, Join.FollowUser, Join.JoinVIP, Quiet: true); // nobody may be there to answer a question

                Program.Logger.Info($"Rejoin for {Owner.Username} after restart: {Result}");
            }
            catch (Exception x) { Program.Logger.Error($"Failed to rejoin {Owner.Username} after restart: {x}"); }
        }

        /// <summary>Closes crash-handler helpers whose Roblox instance has already gone.</summary>
        private static void CloseLeftoverCrashHandlers(HashSet<int> AliveRoblox)
        {
            try
            {
                // Each handler's parent is read straight from Windows; the WMI query this used took about 350 ms every sweep.
                foreach (Process Handler in RobloxClients.OpenShared("RobloxCrashHandler")) // each is disposed once the loop ends
                {
                    try
                    {
                        int Pid = Handler.Id;

                        if (!(ProcessReader.ReadParentProcessId(Pid) is int Parent)) continue; // Windows would not say: leave it alone

                        if (AliveRoblox.Contains(Parent) || ProcessExists(Parent)) continue; // still attached to something

                        if ((DateTime.Now - Handler.StartTime).TotalSeconds < 60) continue;

                        Handler.Kill();

                        Program.Logger.Info($"Closed leftover RobloxCrashHandler {Pid}");
                    }
                    catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
                }
            }
            catch (Exception x) { Program.Logger.Error($"Crash handler cleanup failed: {x.Message}"); }
        }

        private static bool ProcessExists(int Pid)
        {
            try { using Process Found = Process.GetProcessById(Pid); return !Found.HasExited; }
            catch (ArgumentException) { return false; }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return true; } // exists but is off limits
        }
    }
}
