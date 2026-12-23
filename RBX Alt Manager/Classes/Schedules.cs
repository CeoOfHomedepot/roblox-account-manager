using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>When a launch preset starts by itself. Never changed once a preset has it, only replaced, so any thread may read it.</summary>
    public sealed class PresetSchedule
    {
        public bool On;

        /// <summary>Minutes after midnight, on the PC's own clock.</summary>
        public int Minute;

        /// <summary>The days it runs on. None: once, at <see cref="Date"/>.</summary>
        public List<DayOfWeek> Days = new List<DayOfWeek>();
        public DateTime Date;

        /// <summary>Closes the accounts' Roblox this many minutes after they were started. 0: they stay open.</summary>
        public int CloseAfter;

        /// <summary>Also starts accounts that are in a game already. Otherwise they are left alone.</summary>
        public bool Restart;

        /// <summary>When it was set up (the PC's clock). A time before that is not one it missed.</summary>
        [JsonIgnore] public DateTime Since = DateTime.MinValue;
    }

    /// <summary>
    /// Starts launch presets at their set times, while the app is open and the PC is awake. A time that passed while the
    /// PC was asleep is skipped, not caught up on hours later.
    ///
    /// Nothing runs while no schedule is on. Otherwise one timer looks at most once a minute instead of sleeping until the
    /// next time, so a changed clock, summer time or a night's sleep can't make it late.
    /// </summary>
    internal static class Schedules
    {
        public const int MaxCloseAfter = 23 * 60; // less than a day: a daily schedule must have closed its games before it starts them again

        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5), LongestLook = TimeSpan.FromMinutes(1), LongestWait = TimeSpan.FromMinutes(30), JustLaunched = TimeSpan.FromMinutes(2);

        private static readonly object Sync = new object(); // the fields below
        private static Timer Ticker;
        private static bool Started, Stopped, Busy;
        private static DateTime LookedAt; // the PC's clock
        private static readonly Dictionary<LaunchPreset, DateTime> Ran = new Dictionary<LaunchPreset, DateTime>(); // the time last started, so a clock set back doesn't start it twice
        private static readonly List<Closing> ToClose = new List<Closing>();
        private static readonly SemaphoreSlim OneAtATime = new SemaphoreSlim(1, 1);

        private sealed class Closing
        {
            public DateTime At, StartedAt, DoneAt; // UTC: when to close, and when its launch began and ended
            public List<Account> Accounts;
            public LaunchPreset Preset;
        }

        // Replaced by the tests, so nothing is launched or closed there
        internal static Func<LaunchPreset, List<Account>, DateTime, Task<List<Account>>> StartNow = Launch; // gives the accounts it started, or null when another launch was running
        internal static Action<List<Account>, DateTime, DateTime> CloseNow = Close;

        /// <summary>The main window is open. Reads the presets, so not on the interface thread.</summary>
        public static void Start()
        {
            lock (Sync)
            {
                Started = true;
                LookedAt = DateTime.Now;
            }

            LaunchPresets.Changed += Look;
            Look();
        }

        public static void Stop()
        {
            LaunchPresets.Changed -= Look;

            lock (Sync)
            {
                Stopped = true;
                Ticker?.Dispose();
                Ticker = null;
                ToClose.Clear();
                Ran.Clear();
            }
        }

        private static void Look()
        {
            TimeZoneInfo.ClearCachedData(); // the PC may be in another time zone than when the app was started
            Look(DateTime.Now, DateTime.UtcNow);
        }

        /// <summary>Starts and closes what is due, and sets the timer for the next look. Any thread.</summary>
        internal static void Look(DateTime Now, DateTime Utc)
        {
            List<(LaunchPreset Preset, PresetSchedule When)> Due = new List<(LaunchPreset, PresetSchedule)>();
            List<Closing> Close = null;
            bool Finished = false;

            lock (Sync)
            {
                if (!Started || Stopped || Busy) return;

                Busy = true;
            }

            try
            {
                List<LaunchPreset> All = LaunchPresets.Snapshot();

                lock (Sync)
                {
                    if (Now < LookedAt || Now - LookedAt > TimeSpan.FromDays(1)) LookedAt = Now - LongestLook; // the clock was changed

                    foreach (LaunchPreset Preset in All)
                    {
                        PresetSchedule When = Preset.Schedule;

                        if (When?.On != true) continue;

                        if (LatestAt(When, Now) is DateTime At && At > LookedAt && At > When.Since && (!Ran.TryGetValue(Preset, out DateTime Last) || Last < At || Last > Now.AddDays(1)))
                        {
                            Ran[Preset] = At;

                            if (Now - At > Grace) Program.Logger.Warn($"Schedule: \"{Preset.Name}\" was due at {At:t} and is skipped, because the PC was asleep or its clock was changed");
                            else Due.Add((Preset, When));
                        }

                        // A one-time schedule is over once its time has passed, also when the app was closed at the time
                        if (When.Days.Count == 0 && On(When.Date, When) <= Now)
                        {
                            PresetSchedule Over = new PresetSchedule { Minute = When.Minute, Date = When.Date, CloseAfter = When.CloseAfter, Restart = When.Restart };

                            Finished |= Interlocked.CompareExchange(ref Preset.Schedule, Over, When) == When; // unless the user just set another
                        }
                    }

                    foreach (LaunchPreset Gone in Ran.Keys.Except(All).ToList()) Ran.Remove(Gone);

                    ToClose.RemoveAll(Each => !All.Contains(Each.Preset)); // the preset was removed

                    LookedAt = Now;
                    Close = ToClose.Where(Each => Each.At <= Utc).ToList();
                    ToClose.RemoveAll(Close.Contains);
                }

                if (Finished) LaunchPresets.Save(); // comes back here through Changed, and stops at Busy
            }
            catch (Exception x) { Program.Logger.Error($"Looking at the schedules failed: {x}"); }
            finally
            {
                lock (Sync)
                {
                    Busy = false;

                    if (!Stopped) SetTimer(DateTime.Now, DateTime.UtcNow);
                }
            }

            if (Due.Count > 0 || Close?.Count > 0) _ = Task.Run(() => CloseThenStart(Close, Due));
        }

        // Closing first: a start leaves accounts alone that are still in a game
        private static void CloseThenStart(List<Closing> Close, List<(LaunchPreset, PresetSchedule)> Due)
        {
            if (Close != null)
                foreach (Closing Each in Close)
                {
                    Program.Logger.Info($"Schedule: closing the accounts of \"{Each.Preset.Name}\"");

                    try { CloseNow(Each.Accounts, Each.StartedAt, Each.DoneAt); }
                    catch (Exception x) { Program.Logger.Error($"Schedule: closing \"{Each.Preset.Name}\" failed: {x}"); }
                }

            foreach ((LaunchPreset Preset, PresetSchedule When) in Due) _ = Run(Preset, When);
        }

        private static void SetTimer(DateTime Now, DateTime Utc) // under Sync
        {
            TimeSpan? Next = null;

            void Sooner(TimeSpan Wait) { if (Next == null || Wait < Next) Next = Wait; }

            foreach (LaunchPreset Preset in LaunchPresets.Snapshot())
                if (NextAt(Preset.Schedule, Now) is DateTime At) Sooner(At - Now);

            foreach (Closing Each in ToClose) Sooner(Each.At - Utc);

            if (Next == null)
            {
                Ticker?.Dispose();
                Ticker = null;
                return;
            }

            if (Next > LongestLook) Next = LongestLook;
            if (Next < TimeSpan.FromMilliseconds(50)) Next = TimeSpan.FromMilliseconds(50); // a timer that is a little early must not spin

            Ticker ??= new Timer(_ => Look(), null, Timeout.Infinite, Timeout.Infinite);
            Ticker.Change(Next.Value, Timeout.InfiniteTimeSpan);
        }

        #region Times

        private static DateTime On(DateTime Day, PresetSchedule When)
        {
            DateTime At = Day.Date.AddMinutes(When.Minute);

            return TimeZoneInfo.Local.IsInvalidTime(At) ? At.AddHours(1) : At; // the hour summer time leaves out
        }

        /// <summary>The next time it starts, or null when it is off or over.</summary>
        public static DateTime? NextAt(PresetSchedule When, DateTime Now)
        {
            if (When?.On != true) return null;

            if (When.Days.Count == 0) return On(When.Date, When) is DateTime Once && Once > Now ? Once : null;

            for (int Ahead = 0; Ahead <= 7; Ahead++)
                if (When.Days.Contains(Now.Date.AddDays(Ahead).DayOfWeek) && On(Now.Date.AddDays(Ahead), When) is DateTime At && At > Now) return At;

            return null;
        }

        /// <summary>The last time it should have started, today or yesterday (a look can fall just after midnight), or null.</summary>
        private static DateTime? LatestAt(PresetSchedule When, DateTime Now)
        {
            for (int Back = 0; Back <= 1; Back++)
            {
                DateTime Day = Now.Date.AddDays(-Back), At = On(Day, When);

                if (At <= Now && (When.Days.Count == 0 ? When.Date.Date == Day : When.Days.Contains(Day.DayOfWeek))) return At;
            }

            return null;
        }

        /// <summary>"18:00 every day", "18:00 Mon, Wed", "18:00 on 24 December" or an empty text when it is off.</summary>
        public static string Describe(PresetSchedule When)
        {
            if (When?.On != true) return string.Empty;

            string Time = DateTime.Today.AddMinutes(When.Minute).ToString("t");

            if (When.Days.Count == 0) return When.Date.Date == DateTime.Today ? $"{Time} today" : When.Date.Date == DateTime.Today.AddDays(1) ? $"{Time} tomorrow" : $"{Time} on {When.Date:M}";
            if (When.Days.Count == 7) return $"{Time} every day";

            return $"{Time} {string.Join(", ", WeekFromFirstDay().Where(When.Days.Contains).Select(CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName))}";
        }

        public static IEnumerable<DayOfWeek> WeekFromFirstDay() =>
            Enumerable.Range(0, 7).Select(Each => (DayOfWeek)(((int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + Each) % 7));

        /// <summary>Makes a schedule read from the file usable, or drops it.</summary>
        internal static PresetSchedule Clean(PresetSchedule Read) => Read == null || Read.Minute < 0 || Read.Minute >= 24 * 60 ? null : new PresetSchedule
        {
            On = Read.On,
            Minute = Read.Minute,
            Days = (Read.Days ?? new List<DayOfWeek>()).Where(Each => Enum.IsDefined(Each)).Distinct().ToList(),
            Date = Read.Date.Date,
            CloseAfter = Math.Max(0, Math.Min(MaxCloseAfter, Read.CloseAfter)),
            Restart = Read.Restart
        };

        #endregion

        #region Running one

        /// <summary>The user turned a schedule off or changed it: what its last start was going to close stays open.</summary>
        public static void Forget(LaunchPreset Preset)
        {
            lock (Sync) ToClose.RemoveAll(Each => Each.Preset == Preset);
        }

        // Not removed, turned off or changed since it was due. A one-time schedule is turned off here as it starts, which is not the user's doing.
        private static bool StillWanted(LaunchPreset Preset, PresetSchedule When)
        {
            PresetSchedule Now = Preset.Schedule;

            return LaunchPresets.Snapshot().Contains(Preset) && (Now == When || (When.Days.Count == 0 && Now != null && !Now.On && Now.Date == When.Date && Now.Minute == When.Minute));
        }

        private static async Task Run(LaunchPreset Preset, PresetSchedule When)
        {
            DateTime Asked = DateTime.UtcNow;

            await OneAtATime.WaitAsync(); // two at the same time go one after the other: a new launch ends the one before

            try
            {
                List<Account> Started = null, Accounts;

                while (true)
                {
                    // Nor does it end one the user started, and one that ended just now gets the usual gap
                    while (AccountManager.Progress.Active && !Program.Closed && DateTime.UtcNow - Asked < LongestWait) await Task.Delay(1000);

                    await AccountManager.WaitForLaunchDelay();

                    string Problem = Program.Closed || Stopped ? "the app is closing" : AccountManager.WhyStopped(Asked) != null ? "every Roblox was closed or the panic stop is still on" :
                        DateTime.UtcNow - Asked >= LongestWait ? "another launch was still running" : !StillWanted(Preset, When) ? "it was turned off or changed" : null;

                    Accounts = LaunchPresets.AccountsOf(Preset, out int Missing);

                    if (Problem == null && Accounts.Count == 0) Problem = "none of its accounts are in the list any more";

                    if (Problem != null)
                    {
                        Program.Logger.Warn($"Schedule: \"{Preset.Name}\" was not started: {Problem}");

                        if (!Stopped && AccountManager.WhyStopped(Asked) == null && StillWanted(Preset, When)) // not the user's own doing
                            UI.Notifier.Show("Scheduled launch failed", () => $"It did not start: {Problem}."); // without the preset's name, which can hold a username
                        return;
                    }

                    if (!When.Restart)
                    {
                        HashSet<string> Open = OpenTrackers();

                        // One the user launched a moment ago may not have its game open yet
                        Accounts.RemoveAll(Each => (!string.IsNullOrEmpty(Each.BrowserTrackerID) && Open.Contains(Each.BrowserTrackerID)) || DateTime.UtcNow - Each.LaunchedByUserAt < JustLaunched);

                        if (Accounts.Count == 0)
                        {
                            Program.Logger.Info($"Schedule: every account of \"{Preset.Name}\" is in a game already");
                            return;
                        }
                    }

                    Program.Logger.Info($"Schedule: starting \"{Preset.Name}\" with {Accounts.Count} account(s)" + (Missing > 0 ? $"; {Missing} of its accounts are no longer in the list" : string.Empty));

                    DateTime Begun = DateTime.UtcNow;

                    Started = await StartNow(Preset, Accounts, Asked);

                    if (Started == null) { await Task.Delay(1000); continue; } // a launch of the user's got in first

                    lock (Sync)
                    {
                        // These games are this start's now: an earlier one does not close them
                        foreach (Closing Each in ToClose) Each.Accounts.RemoveAll(Started.Contains);
                        ToClose.RemoveAll(Each => Each.Accounts.Count == 0);

                        if (When.CloseAfter > 0 && Started.Count > 0 && !Stopped && StillWanted(Preset, When))
                        {
                            ToClose.Add(new Closing { At = DateTime.UtcNow.AddMinutes(When.CloseAfter), StartedAt = Begun, DoneAt = DateTime.UtcNow, Accounts = Started, Preset = Preset });
                            SetTimer(DateTime.Now, DateTime.UtcNow);
                        }
                    }

                    return;
                }
            }
            catch (Exception x) { Program.Logger.Error($"Schedule: \"{Preset.Name}\" failed: {x}"); }
            finally { OneAtATime.Release(); }
        }

        private static Task<List<Account>> Launch(LaunchPreset Preset, List<Account> Accounts, DateTime Asked) =>
            AccountManager.Instance.LaunchScheduled(Accounts, Preset.PlaceId, Preset.JobId, string.IsNullOrEmpty(Preset.PlaceName) ? null : Preset.PlaceName, Asked);

        /// <summary>The launch ids of the accounts whose Roblox is open. Not for the interface's thread.</summary>
        internal static HashSet<string> OpenTrackers()
        {
            HashSet<string> Open = new HashSet<string>();

            foreach (Process Each in RobloxClients.OpenShared())
                if (RobloxBackground.TrackerOf(Each.Id, RobloxClients.CommandLineOf(Each)) is string Tracker) Open.Add(Tracker);

            return Open;
        }

        /// <summary>Closes the accounts' Roblox, except for accounts the user has launched themself since.</summary>
        private static void Close(List<Account> Accounts, DateTime StartedAt, DateTime DoneAt)
        {
            Dictionary<string, Account> Wanted = new Dictionary<string, Account>();

            foreach (Account Each in Accounts)
                if (!string.IsNullOrEmpty(Each.BrowserTrackerID) && Each.LaunchedByUserAt < StartedAt && Each.LaunchedByScheduleAt <= DoneAt) Wanted[Each.BrowserTrackerID] = Each;

            foreach (Account Each in Wanted.Values) Each.StartedOrClosedAt = DateTime.UtcNow; // also one that crashed and is about to rejoin

            List<(Process Game, Account Owner)> Found = new List<(Process, Account)>();

            foreach (Process Each in RobloxClients.Shared())
                if (RobloxBackground.TrackerOf(Each.Id, RobloxClients.CommandLineOf(Each)) is string Tracker && Wanted.TryGetValue(Tracker, out Account Owner)) Found.Add((Each, Owner));
                else Each.Dispose();

            try
            {
                foreach ((Process Game, Account Owner) in Found) // asked first, so Roblox leaves its server properly
                {
                    Owner.ClosedBySchedule = true;
                    ClientAlerts.ClosedByManager(Owner, "is being closed: its schedule has ended");

                    try { RobloxClients.AskToClose(Game); } catch (InvalidOperationException) { }
                }

                if (Found.Count > 0) Thread.Sleep(1000);

                foreach ((Process Game, _) in Found)
                    try { if (!Game.HasExited) RobloxBackground.CloseClient(Game); }
                    catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
            }
            finally { foreach ((Process Game, _) in Found) Game.Dispose(); }
        }

        #endregion
    }
}
