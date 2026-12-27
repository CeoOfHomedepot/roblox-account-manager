using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    // Launching accounts into a game: one after another, with progress the interface can show.
    // Everything that starts Roblox for more than a single click on a server goes through here:
    // the launch panel, favorites, presets, joining a friend and following a user.
    public sealed partial class AccountManager
    {
        /// <summary>The launch that is running, or the outcome of the last one. Bind to it.</summary>
        public static LaunchProgress Progress { get; } = new LaunchProgress();

        private readonly object LaunchLock = new object();
        private volatile int StartedTurn = -1; // the turn whose Roblox has started last: a launch that was replaced can't take that signal from the next one
        private int LaunchTurn; // which account of the running launch may say it has started; see NextAccount(int)

        /// <summary>The shortest wait between two accounts, even when the first one's window is already up.</summary>
        private static readonly TimeSpan MinimumJoinGap = TimeSpan.FromSeconds(2);
        private CancellationTokenSource LauncherToken; // the running launch; a new launch or Cancel ends it
        private bool RemoteWaiting; // under LaunchLock: a phone's launch was accepted and has not taken its place as the running launch yet

        /// <summary>
        /// How many accounts a launch starts before it pauses so they can load ("Launch in batches of" in Settings).
        /// 0 or 1 means no batches: every account goes one after another, as before.
        /// </summary>
        public static int LaunchBatchSize => WholeSetting("LaunchBatchSize", 0, 0, 50);

        /// <summary>The pause after each batch, counted from when its last account has started: after the usual wait for its window.</summary>
        public static TimeSpan LaunchBatchPause => TimeSpan.FromSeconds(WholeSetting("LaunchBatchPause", 30, 5, 600));

        private static int WholeSetting(string Key, int Fallback, int Minimum, int Maximum)
        {
            string Saved = General?.Get(Key);

            if (!decimal.TryParse(Saved, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal Value)) return Fallback;

            return (int)Math.Max(Minimum, Math.Min(Maximum, Math.Round(Value)));
        }

        /// <summary>
        /// Launches accounts into a place, one after another. JobText is what the launch panel's Job ID box takes:
        /// empty, a job id, "VIP:" plus an access code, or a private server link.
        /// UseSaved lets an account's own saved place and job replace the given ones when several accounts are launched.
        /// </summary>
        public void Launch(IEnumerable<Account> Accounts, long PlaceId, string JobText, string Destination = null, bool UseSaved = false)
        {
            List<Account> Targets = Accounts?.Where(Each => Each != null).Distinct().ToList() ?? new List<Account>();

            if (Targets.Count == 0 || PlaceId <= 0) return;

            if (!FitsOrAsk(Targets)) return;

            string JobId = ReadJobText(JobText, out bool VIPServer);
            DateTime Asked = Resume(); // only the user launches through here

            foreach (Account Each in Targets) Each.LaunchedByUserAt = Asked;

            RememberGame(PlaceId);
            _ = Task.Run(() => RunLaunch(Targets, PlaceId, JobId, false, VIPServer, UseSaved, Destination, Asked));
        }

        /// <summary>Puts the game on top of the recent ones, in the background: its name is asked first.</summary>
        private static void RememberGame(long PlaceId) => _ = Task.Run(() => AddRecentGame(new RecentGame(PlaceId)));

        /// <summary>Asks before the user launches more accounts than Windows has memory for. True to go ahead.</summary>
        internal static bool FitsOrAsk(List<Account> Targets)
        {
            (int Fit, int Of)? Found;

            try { Found = PcRoom.TooMany(Targets); }
            catch (Exception x) { Program.Logger.Error($"Could not work out whether the launch fits: {x.Message}"); return true; }

            if (!(Found is (int Fit, int Of))) return true;

            string Text = (Fit == 0 ? "Windows has too little memory left for another Roblox, so it will probably crash, and others may too."
                : $"There is memory for about {Fit} of the {Of} accounts that would open, counted with each account's own performance settings. After that, Roblox will probably crash.")
                + "\n\nClose some programs or accounts first. The PC check on the Performance page shows how to make more room.";

            bool Go = MessageBox.Show(Text, MessageBox.DefaultCaption, "This may be more than your PC can run", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, true, out bool Remember, "Launch anyway", "Don't launch") == DialogResult.Yes;

            if (Remember && Go && PerformanceManager.Store != null) { PerformanceManager.Store.WarnBeforeTooMany = false; PerformanceManager.SettingsChanged(); }

            return Go;
        }

        private static string ReadJobText(string JobText, out bool VIPServer)
        {
            JobText = (JobText ?? string.Empty).Trim();
            VIPServer = LaunchLink.IsVipText(JobText);

            return VIPServer ? JobText.Substring(4) : JobText;
        }

        /// <summary>Launches for a schedule and ends when every account has been started. Unlike the user's own launches it does not end a panic stop, and asks and shows nothing. Returns the accounts it started, or null when another launch is running: it never ends one.</summary>
        internal async Task<List<Account>> LaunchScheduled(List<Account> Accounts, long PlaceId, string JobText, string Destination, DateTime Asked)
        {
            string JobId = ReadJobText(JobText, out bool VIPServer);

            List<Account> Started = new List<Account>();

            return await RunLaunch(Accounts, PlaceId, JobId, false, VIPServer, false, Destination, Asked, Started) ? Started : null;
        }

        /// <summary>
        /// Launches an account again after its Roblox crashed (Classes/AutoRejoin.cs): like a schedule's launch it shows no message
        /// box and never ends a panic stop or a running launch. It stays the game of whoever launched it, so a schedule still
        /// closes it on time. Returns whether it was started, or null when another launch was running or took its place.
        /// </summary>
        internal async Task<bool?> LaunchRejoin(Account Rejoining, PerformanceManager.JoinInfo Join, DateTime EndedAt, Func<string> Stop)
        {
            List<Account> Started = new List<Account>();

            return await RunLaunch(new List<Account> { Rejoining }, Join.Place, Join.JobID, Join.FollowUser, Join.JoinVIP, false, "the game it was in", EndedAt, Started, Stop: Stop) ? Started.Count > 0 : null;
        }

        /// <summary>
        /// A launch asked for from a paired phone (Classes/PhoneApi.cs). It counts as the user's, so a schedule leaves these
        /// games open. Unlike a launch at the PC it never ends a panic stop, never cuts a running launch short and shows no
        /// message box: nobody may be at the PC. Returns why it was not started, or null.
        /// </summary>
        internal string LaunchFromPhone(List<Account> Accounts, long PlaceId, string JobText, string Destination)
        {
            List<Account> Targets = Accounts?.Where(Each => Each != null).Distinct().ToList() ?? new List<Account>();

            if (Targets.Count == 0 || PlaceId <= 0) return "There is nothing to launch.";

            DateTime Asked = DateTime.UtcNow;

            if (Panicked(Asked)) return "The panic stop is on. Launch an account at the PC to allow launches again.";

            string JobId = ReadJobText(JobText, out bool VIPServer);

            lock (LaunchLock)
            {
                if (RemoteWaiting || (LauncherToken != null && !LauncherToken.IsCancellationRequested)) return "Another launch is still running.";

                RemoteWaiting = true; // until RunLaunch has taken its place: a second phone's launch in between is told so, not dropped without a word
            }

            foreach (Account Each in Targets) Each.LaunchedByUserAt = Asked;

            RememberGame(PlaceId);
            _ = Task.Run(() => RunLaunch(Targets, PlaceId, JobId, false, VIPServer, false, Destination, Asked, Remote: true));

            return null;
        }

        /// <summary>Waits out the launch delay after the last Roblox that was started, by anything.</summary>
        internal static async Task WaitForLaunchDelay()
        {
            int Delay = Math.Max(0, Math.Min(60, General.Get("AccountJoinDelay", 8)));
            TimeSpan Wait;

            lock (JoinGapLock) Wait = LastRobloxStart == DateTime.MinValue ? TimeSpan.Zero : LastRobloxStart.AddSeconds(Delay) - DateTime.UtcNow;

            if (Wait > TimeSpan.Zero && Wait.TotalSeconds <= 60) await Task.Delay(Wait);
        }

        /// <summary>Sends accounts after a user, into whatever game that user is in.</summary>
        public void LaunchFollow(IEnumerable<Account> Accounts, long UserId, string Username)
        {
            List<Account> Targets = Accounts?.Where(Each => Each != null).Distinct().ToList() ?? new List<Account>();

            if (Targets.Count == 0 || UserId <= 0) return;

            if (!FitsOrAsk(Targets)) return;

            DateTime Asked = Resume();

            foreach (Account Each in Targets) Each.LaunchedByUserAt = Asked;

            _ = Task.Run(() => RunLaunch(Targets, UserId, string.Empty, true, false, false, Username, Asked));
        }

        private static int JoinsUnderway;

        /// <summary>
        /// An account is on its way into a game: a launch from the queue, a join from anywhere else, or one that was closed and is
        /// about to be brought back (Performance Mode, a rejoin). The app must not restart by itself then.
        /// </summary>
        internal static bool Joining => Progress.Active || Volatile.Read(ref JoinsUnderway) > 0;

        /// <summary>Counts as <see cref="Joining"/> until it is disposed.</summary>
        internal static IDisposable JoinUnderway() => new Underway();

        private sealed class Underway : IDisposable
        {
            private int Done;

            public Underway() { Interlocked.Increment(ref JoinsUnderway); }

            public void Dispose() { if (Interlocked.Exchange(ref Done, 1) == 0) Interlocked.Decrement(ref JoinsUnderway); }
        }

        private static readonly object JoinGapLock = new object();
        private static readonly TimeSpan LongestBooking = TimeSpan.FromSeconds(10); // one start at a time books, so more is a clock that was set back
        private static DateTime LastRobloxStart = DateTime.MinValue; // UTC, under JoinGapLock

        /// <summary>
        /// Called by JoinServer just before it starts Roblox. A join from outside the queue waits until MinimumJoinGap has
        /// passed since the last Roblox start, queued or not, so it can't land on top of a queued account (Roblox refuses
        /// one of two that start together). A launch spaces its own accounts out, so they don't wait here for each other.
        /// </summary>
        /// <param name="Launch">The queue's launch it belongs to (<see cref="CurrentLaunch"/>), or null.</param>
        internal static async Task WaitForJoinGap(object Launch)
        {
            TimeSpan Wait;

            lock (JoinGapLock)
            {
                DateTime Now = DateTime.UtcNow;

                if (LastRobloxStart > Now + LongestBooking) LastRobloxStart = DateTime.MinValue; // the PC's clock was set back

                DateTime Earliest = LastRobloxStart == DateTime.MinValue ? Now : LastRobloxStart + MinimumJoinGap;

                bool Spaced = Launch != null && LastStartOf != null && LastStartOf.TryGetTarget(out object Last) && Last == Launch;
                DateTime At = Earliest <= Now || (Spaced && LastRobloxStart <= Now) ? Now : Earliest;

                LastStartOf = Launch == null ? null : new WeakReference<object>(Launch);
                LastRobloxStart = At; // reserves the slot, so two direct joins at once are spaced out as well
                Wait = At - Now;
            }

            if (Wait > TimeSpan.Zero) await Task.Delay(Wait);
        }

        /// <summary>The gap to the next one is counted from here: the settings can take longer than it lasts.</summary>
        internal static void StartsNow() { lock (JoinGapLock) LastRobloxStart = DateTime.UtcNow; }

        private static WeakReference<object> LastStartOf; // the launch that started the last Roblox, under JoinGapLock

        internal object CurrentLaunch { get { lock (LaunchLock) return LauncherToken; } }

        /// <summary>The turn JoinServer is called in; pass it back to NextAccount(int) once that account's Roblox has started.</summary>
        public int CurrentLaunchTurn => Volatile.Read(ref LaunchTurn);

        /// <summary>
        /// Lets the next account go, but only if Turn is still the account being waited on: a slow window from an
        /// earlier account must not cut the wait after a later one short.
        /// </summary>
        public void NextAccount(int Turn)
        {
            if (Turn >= 0 && Turn == Volatile.Read(ref LaunchTurn)) StartedTurn = Turn; // -1: a join from outside the queue
        }

        /// <summary>Ends the running launch, if there is one: the accounts still waiting are not started. Any thread.</summary>
        public void StopLaunching()
        {
            CancellationTokenSource Running;

            lock (LaunchLock) Running = LauncherToken;

            try { Running?.Cancel(); }
            catch (ObjectDisposedException) { } // it was over
            finally { Volatile.Write(ref CancelledTurn, Volatile.Read(ref LaunchTurn)); } // afterwards: the launch takes a turn first and then looks at the token
        }

        private int CancelledTurn = -1;

        /// <summary>True for a turn that had begun when a launch was cancelled, also when it is one of a launch before that. Not after another was merely started.</summary>
        internal bool WasCancelled(int Turn) => Turn <= Volatile.Read(ref CancelledTurn);

        /// <summary>When Close all Roblox was last pressed (UTC). A launch that began before then does not start its game.</summary>
        public static DateTime ClosedAllAt { get; private set; } = DateTime.MinValue;

        /// <summary>
        /// Stops the running launch (the accounts still queued are not started), then closes every Roblox client:
        /// the ones in game and the ones still loading. Returns how many were closed.
        /// </summary>
        public int CloseAllRoblox()
        {
            DateTime Pressed = ClosedAllAt = DateTime.UtcNow;

            StopLaunching();

            int Closed = KillRoblox();

            // An account that was a moment from starting may have started Roblox just after the first sweep.
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                KillRoblox(FirstStartAfter(Pressed)); // not the game somebody launched since
            });

            return Closed;
        }

        private static long NewStart; // UTC ticks: the first Roblox started after ClosedAllAt

        /// <summary>Called before Roblox is started, by a launch that Close all Roblox did not stop.</summary>
        internal static void RobloxStarts() { if (Interlocked.Read(ref NewStart) <= ClosedAllAt.Ticks) Interlocked.Exchange(ref NewStart, DateTime.UtcNow.Ticks); }

        private static DateTime FirstStartAfter(DateTime Time) { long At = Interlocked.Read(ref NewStart); return At > Time.Ticks ? new DateTime(At, DateTimeKind.Utc) : DateTime.MaxValue; }

        private static readonly object PanicLock = new object();
        private static volatile bool halted;
        private static DateTime PanicAt = DateTime.MinValue; // UTC, under PanicLock
        private static DateTime SweepUntil;                    // UTC, under PanicLock
        private static int[] Installers = Array.Empty<int>(); // under PanicLock: Roblox installers running at the panic stop
        private static bool Sweeping;                          // under PanicLock

        /// <summary>True from a panic stop until the user launches something themself: nothing the app would launch on its own is started.</summary>
        public static bool Halted => halted;

        /// <summary>True for a launch asked for (UTC) before the last panic stop was over, or while it still is on.</summary>
        internal static bool Panicked(DateTime Asked) { lock (PanicLock) return halted || PanicAt >= Asked; }

        /// <summary>Why a launch asked for at this time (UTC) must not start Roblox any more, as JoinServer's result; null when it may.</summary>
        internal static string WhyStopped(DateTime Asked) =>
            Program.Closed ? "ERROR: The app is closing" :
            Panicked(Asked) ? "ERROR: Stopped by the panic stop. Launch an account in the manager to allow launches again." :
            ClosedAllAt >= Asked ? "ERROR: Stopped by Close all Roblox" : null;

        /// <summary>
        /// The user launches, or starts Account Control or a script, themself: launches are allowed again. What was asked
        /// for before this moment stays stopped. Returns the time to give the new launch.
        /// </summary>
        public static DateTime Resume()
        {
            lock (PanicLock)
            {
                DateTime Now = DateTime.UtcNow;

                if (halted)
                {
                    PanicAt = Now.AddTicks(-1);
                    halted = false;
                    Program.Logger.Info("Launches are allowed again after the panic stop");
                }
                else if (PanicAt >= Now) PanicAt = Now.AddTicks(-1); // the PC's clock was set back since

                if (ClosedAllAt >= Now) ClosedAllAt = Now.AddTicks(-1);

                return Now;
            }
        }

        /// <summary>
        /// The panic stop hotkey: closes every Roblox at once, without asking, and stops everything that would open one again:
        /// the running launch, scripts started in the app, and Account Control with its auto relaunch. Until the user launches
        /// something themself, no launch is started for anyone else either (Performance Mode, the Web API). Any thread.
        /// </summary>
        public void PanicStop()
        {
            lock (PanicLock) // first, so nothing can ask for a launch in between
            {
                PanicAt = DateTime.UtcNow;
                halted = true;
            }

            try { CloseAllRoblox(); }
            finally
            {
                Hive.AppScripts.StopAll();

                if (Hive.HiveServer.Running) UI.Ui.Post(Hive.HiveServer.Stop); // started again with its Start button

                int[] Updating = InstallerIds();
                bool Start;

                lock (PanicLock)
                {
                    SweepUntil = DateTime.UtcNow.AddSeconds(10);
                    Installers = Updating;
                    Start = !Sweeping;
                    Sweeping = true;
                }

                if (Start) _ = Task.Run(SweepAfterPanic);
            }

            Program.Logger.Info("Panic stop: closed every Roblox and stopped launches, scripts and Account Control");
        }

        /// <summary>
        /// Closes what was already on its way when the panic stop was used: a Roblox still being started, or the game that
        /// Roblox's installer opens once its update is done (the installer itself is left alone, or Roblox could end up broken).
        /// Ends 10 seconds after the last panic stop, or after such an installer is done, or when the user launches something.
        /// Only installers that were running at the panic stop count: one started later was started by the user.
        /// </summary>
        private static async Task SweepAfterPanic()
        {
            while (true)
            {
                await Task.Delay(1000);

                int[] Updating;

                lock (PanicLock)
                {
                    // Ended under the lock, so a panic stop at this moment either extends this sweep or starts its own
                    if (!halted || Program.Closed || DateTime.UtcNow >= SweepUntil) { Sweeping = false; Installers = Array.Empty<int>(); return; }

                    Updating = Installers;
                }

                try
                {
                    KillRoblox();

                    if (Updating.Length > 0 && RobloxInstaller.IsWorking(Updating))
                        lock (PanicLock)
                            if (DateTime.UtcNow < PanicAt.AddMinutes(15)) SweepUntil = DateTime.UtcNow.AddSeconds(10);
                }
                catch (Exception x) { Program.Logger.Error($"Closing Roblox after the panic stop failed: {x.Message}"); }
            }
        }

        private static int[] InstallerIds()
        {
            System.Diagnostics.Process[] Found = System.Diagnostics.Process.GetProcessesByName("RobloxPlayerInstaller");
            int[] Ids = Array.ConvertAll(Found, Each => Each.Id);

            foreach (System.Diagnostics.Process Each in Found) Each.Dispose();

            return Ids;
        }

        private static int KillRoblox() => KillRoblox(DateTime.MaxValue);

        private static int KillRoblox(DateTime StartedBefore)
        {
            int Closed = 0;

            foreach (System.Diagnostics.Process Client in RobloxClients.Open(RobloxClients.ClientAndLauncherNames)) // disposed by Open
                try
                {
                    if (StartedBefore != DateTime.MaxValue && Client.StartTime.ToUniversalTime() >= StartedBefore) continue;

                    Client.Kill();
                    Closed++;
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // already closing

            if (Closed > 0) Program.Logger.Info($"Close all Roblox: closed {Closed} Roblox process(es)");

            RobloxBackground.AllClosed(); // a stuck hand-off to Roblox's background process is cleared now

            return Closed;
        }

        /// <summary>What to call an account on screen: its username, or its alias (or a masked name) while usernames are hidden.</summary>
        public static string DisplayName(Account Named)
        {
            if (Named == null) return string.Empty;
            if (!State.HideUsernames) return Named.Username;
            return MaskedName(Named.Username, Named.Alias);
        }

        // Scheduled: for a launch nobody is waiting at (a schedule, a rejoin), which adds the accounts it started to it. Remote: asked for from a phone.
        // Stop: only for a rejoin, see JoinServer. Returns false when any of those gave way to a running launch, or a rejoin to one that began after it.
        private async Task<bool> RunLaunch(List<Account> Accounts, long PlaceID, string JobID, bool FollowUser, bool VIPServer, bool UseSaved, string Destination, DateTime Asked, List<Account> Scheduled = null, bool Remote = false, Func<string> Stop = null)
        {
            bool Quiet = Scheduled != null;
            CancellationTokenSource Token = new CancellationTokenSource(), Previous;

            lock (LaunchLock)
            {
                Previous = LauncherToken;

                if (Remote) RemoteWaiting = false;

                if (Quiet && RemoteWaiting) return false; // a phone was told its launch is on its way
                if ((Quiet || Remote) && Previous != null && !Previous.IsCancellationRequested) return false; // cancelled as soon as a launch is over

                // Asked for before Close all Roblox (a name was still being looked up): what the user launched since goes on
                if (Previous != null && !Previous.IsCancellationRequested && WhyStopped(Asked) != null) return true;

                LauncherToken = Token;
            }

            try { Previous?.Cancel(); } // one launch at a time: starting another ends the one before
            catch (ObjectDisposedException) { }

            if (WhyStopped(Asked) != null) Token.Cancel(); // closed or panicked after the click, before there was a token to cancel

            int Count = Accounts.Count, Started = 0, Elsewhere = 0;
            int Delay = Math.Max(0, General.Get("AccountJoinDelay", 8));
            bool WaitForWindow = General.Get<bool>("AsyncJoin");

            // Batches: start BatchSize accounts, then let them load for BatchPause before the next ones start.
            int BatchSize = LaunchBatchSize;
            bool Batched = BatchSize >= 2 && Count > BatchSize;
            int Batches = Batched ? (Count + BatchSize - 1) / BatchSize : 1, StartedInBatch = 0;
            TimeSpan BatchPause = LaunchBatchPause;
            string BatchOf(int At) => Batched ? $"  ·  batch {At / BatchSize + 1} of {Batches}" : string.Empty;

            List<string> Failed = new List<string>(), FailedInFull = new List<string>(), FailedNames = new List<string>();
            List<Account> NotStarted = new List<Account>();
            bool Notify = false;

            // A launch nobody asked for just now can come while the screen is shared: it does not name an account on the Hidden tab
            string NameOf(Account Each)
            {
                bool Unseen = false;

                if (Quiet) UI.Ui.Invoke(() => Unseen = UI.HiddenAccounts.IsHidden(Each));

                return Unseen ? "an account" : DisplayName(Each);
            }

            string Who = Count == 1 ? NameOf(Accounts[0]) : $"{Count} accounts";
            string Where = !string.IsNullOrWhiteSpace(Destination) ? Destination.Trim() : FollowUser ? "a user" : $"place {PlaceID}";
            string Together = string.Empty;

            // Nobody asked for a rejoin just now, so a newer launch stops it until Roblox starts. An account the user launched themself still starts then,
            // unless it is the one that is launched again (see Account.JoinServer)
            string StoppedBy = null;
            Func<string> StopNow = Stop == null ? null : () => StoppedBy = Token.IsCancellationRequested ? "ERROR: Cancelled" : Stop();

            Progress.Begin(Token, $"Launching {Who} {(FollowUser ? "to join" : "into")} {Where}", Count, FollowUser ? $"Launching {Who} to join a user" : null);

            try
            {
                // Without a job id every account lands wherever Roblox puts it, which is rarely the same server.
                if (Count > 1 && !FollowUser && !VIPServer && string.IsNullOrEmpty(JobID) && State.SameServer)
                {
                    int Unplaced = UseSaved ? Accounts.Count(Each => OwnTarget(Each, PlaceID, JobID, VIPServer) == (PlaceID, JobID, VIPServer)) : Count;

                    if (Unplaced > 1)
                    {
                        Progress.Report(Token, 0, "Finding a server with room for everyone…");

                        JobID = await PickSharedServer(Accounts.FirstOrDefault(Each => !Each.NeedsLogin), PlaceID, Unplaced, Token.Token);

                        // A batched launch takes long enough for others to fill the server, so it does not promise everyone got in.
                        Together = string.IsNullOrEmpty(JobID) ? "  ·  no server had room for everyone, so Roblox chooses" : Batched ? "  ·  sent to the same server" : "  ·  all in the same server";
                    }
                }

                for (int Index = 0; Index < Count && !Token.IsCancellationRequested; Index++)
                {
                    Account account = Accounts[Index];
                    (long PlaceId, string JobId, bool Private) = UseSaved && Count > 1 && !FollowUser ? OwnTarget(account, PlaceID, JobID, VIPServer) : (PlaceID, JobID, VIPServer);

                    await WaitForRobloxUpdate(Token, Index, Count);

                    int Turn = Interlocked.Increment(ref LaunchTurn); // before the look at the token, see StopLaunching

                    if (Token.IsCancellationRequested) break;

                    Progress.Report(Token, Index + 0.4, Count == 1 ? "Starting Roblox…" : $"{Index + 1} of {Count}{BatchOf(Index)}  ·  starting {NameOf(account)}");

                    string Result;

                    DateTime StartedBefore = account.LaunchedByScheduleAt;

                    if (Quiet && Stop == null) account.LaunchedByScheduleAt = DateTime.UtcNow; // from here on: another schedule's closing may fall due while Roblox starts

                    try { Result = await account.JoinServer(PlaceId, JobId, FollowUser, Private, FromQueue: true, Quiet: Quiet || Remote, Stop: StopNow) ?? string.Empty; }
                    catch (Exception x)
                    {
                        Program.Logger.Error($"Failed to launch {account.Username}: {x}");

                        Result = $"ERROR: {x.Message}";
                    }

                    bool Succeeded = Result == "Success"; // an account can be called that

                    if (Quiet && Stop == null && !Succeeded) account.LaunchedByScheduleAt = StartedBefore;

                    if (StoppedBy != null || (Token.IsCancellationRequested && (Account.WasStopped(Result) || WhyStopped(Asked) != null) && !Succeeded)) { Token.Cancel(); break; } // stopped, not failed: nothing to read on the card

                    if (Succeeded) { Started++; StartedInBatch++; Scheduled?.Add(account); }
                    else if (Account.WasStopped(Result)) Elsewhere++; // something else launched it meanwhile: nothing went wrong
                    else
                    {
                        string Name = NameOf(account);
                        string Reason = Result.StartsWith("ERROR: ", StringComparison.Ordinal) ? Result.Substring(7) : Result;

                        if (!string.IsNullOrEmpty(account.Username)) Reason = Reason.Replace(account.Username, Name); // the reason can hold the real one

                        string Short = Reason.Split('\n')[0].Trim();

                        // The reason usually names the account itself; no need to say it twice.
                        Failed.Add(Short.StartsWith(Name, StringComparison.OrdinalIgnoreCase) ? Short : $"{Name}: {Short}");
                        FailedInFull.Add($"{Name}\n{Reason.Trim()}");
                        FailedNames.Add(Name);
                        NotStarted.Add(account);
                    }

                    Progress.Report(Token, Index + 1, $"{Index + 1} of {Count} done");

                    bool EndOfBatch = Batched && (Index + 1) % BatchSize == 0;
                    bool PauseForBatch = EndOfBatch && StartedInBatch > 0; // a batch where nothing started has nothing to load

                    if (EndOfBatch) StartedInBatch = 0;

                    if (Index == Count - 1 || (!Succeeded && !PauseForBatch)) continue;

                    // Roblox needs a moment between accounts, or it refuses the next one.
                    if (Succeeded)
                    {
                        // Async launching: the next one goes once this Roblox has a window, however long that takes (a minute at most, see
                        // Account.SignalWhenStarted, and a little more when Roblox handed it on; the limit is for a signal that never comes)
                        if (WaitForWindow) for (System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew(); StartedTurn != Turn && !Token.IsCancellationRequested && Waited.Elapsed < TimeSpan.FromMinutes(3);) await Task.Delay(50);
                        else await WaitBeforeNextAccount(Token, Turn, Index, Count, TimeSpan.FromSeconds(Delay));
                    }

                    if (PauseForBatch) await WaitForBatchToLoad(Token, Index, Count, Index / BatchSize + 1, Batches, BatchPause);
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"The launch stopped unexpectedly: {x}");

                Failed.Add(x.Message);
                FailedInFull.Add(x.ToString());
            }
            finally
            {
                bool Stopped = Token.IsCancellationRequested && Started + Elsewhere + Failed.Count < Count;

                string Outcome =
                    Stopped ? $"Stopped  ·  {Started} of {Count} started" :
                    Failed.Count == 0 && Elsewhere > 0 ? (Count == 1 ? $"{Who} was launched by something else" : $"{Started} of {Count} started  ·  {Elsewhere} launched by something else") :
                    Failed.Count == 0 ? (Count == 1 ? $"{Who} was started" : $"All {Count} accounts were started{Together}") :
                    Count == 1 ? $"{Who} could not be started" : $"{Started} of {Count} started  ·  {Failed.Count} failed";

                Progress.End(Token, Outcome, string.Join("\n", Failed), string.Join("\n\n", FailedInFull), Failed.Count == 0,
                    FailedNames.Count > 0 ? $"Not started: {string.Join(", ", FailedNames)}. The PC shows why." : Failed.Count > 0 ? "The launch stopped early. The PC shows why." : string.Empty);

                // Not one that was cancelled, replaced or closed by the user, and a rejoin tells its own (AutoRejoin.Tell)
                Notify = Stop == null && !Token.IsCancellationRequested && Started + Failed.Count > 0;

                try { Token.Cancel(); } // marks the launch as over for StopLaunching
                catch (ObjectDisposedException) { }
            }

            if (Stop != null && Started == 0) lock (LaunchLock) if (LauncherToken != Token) return false;

            void Tell() { if (Notify) NotifyOutcome(Accounts, NotStarted, Started, Failed.Count > 0, Quiet, Remote); }

            // One account failing is worth a message of its own, as it always was; several are listed on the progress card.
            if (Count == 1 && FailedInFull.Count == 1 && !Quiet && !Remote && !Program.Closed)
                UI.Ui.Invoke(() => // both from the interface thread: the notification then waits until the box is open, and is left out if that is in front
                {
                    Tell();
                    MessageBox.Show(FailedInFull[0].Substring(FailedInFull[0].IndexOf('\n') + 1), "Could not start " + Who, MessageBoxButtons.OK, MessageBoxIcon.Error);
                });
            else Tell();

            return true;
        }

        /// <summary>
        /// Where an account goes that is launched with others: into its own saved place and server, as far as it has them. A server
        /// belongs to one place, so the launch's is not taken along to another.
        /// </summary>
        private static (long Place, string Job, bool Private) OwnTarget(Account Of, long Place, string Job, bool Private)
        {
            string Text = Of.GetField("SavedPlaceId");

            // Saved as it was typed: an id, a link or the name of a recent game
            if (!LaunchState.TryGetPlace(Text, out long Own) || Own <= 0)
            {
                if (!string.IsNullOrWhiteSpace(Text)) return (Place, Job, Private); // its server would be in a game nobody knows

                Own = Place;
            }

            if (Own != Place) (Place, Job, Private) = (Own, string.Empty, false);
            if (Of.GetField("SavedJobId") is { Length: > 0 } Saved) Job = ReadJobText(Saved, out Private);

            return (Place, Job, Private);
        }

        /// <summary>The Windows notification for a launch that is over. The reasons are left to the app: they could hold a name or a code.</summary>
        private static void NotifyOutcome(List<Account> Accounts, List<Account> NotStarted, int Started, bool Failed, bool Scheduled, bool Remote)
        {
            int Count = Accounts.Count;

            if (!Failed && Count == 1 && !Scheduled && !Remote) return; // launched at the PC a moment ago: its Roblox opens in front of the user

            UI.Notifier.Show(
                (Scheduled ? "Scheduled launch " : Remote ? "Launch from your phone " : "Launch ") + (!Failed ? "finished" : Started == 0 ? "failed" : "finished with problems"),
                () => (Count == 1 ? $"{UI.Notifier.NameOf(Accounts[0])} {(Failed ? "could not be started" : "was started")}." : Failed ? $"{Started} of {Count} accounts were started." : $"All {Count} accounts were started.")
                    + (Count > 1 && NotStarted.Count > 0 ? $"\nNot started: {UI.Notifier.NamesOf(NotStarted)}." : string.Empty)
                    + (Failed ? "\nOpen the app to see why." : string.Empty),
                Failed ? null : "launch");
        }

        /// <summary>The longest a launch waits for Roblox to finish updating before it starts the next account anyway.</summary>
        private static readonly TimeSpan LongestRobloxUpdate = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Waits while Roblox's own installer is running. When a new Roblox version is out, the first account's Roblox
        /// hands its launch to RobloxPlayerInstaller and closes, which let the next account go at once; its Roblox then
        /// started a second installer, which stopped with "another RobloxPlayerInstaller is running" and that account
        /// never joined. The installer starts the waiting account's game itself once it is done. One that is done but stays
        /// open is not waited for, see <see cref="RobloxInstaller"/>.
        /// </summary>
        private async Task WaitForRobloxUpdate(CancellationTokenSource Token, int Index, int Count)
        {
            if (!RobloxIsUpdating()) return;

            if (!RobloxInstaller.IsWorking()) { await RobloxInstaller.CloseFinished(); return; } // left open since an earlier update

            Program.Logger.Info("Roblox is updating: waiting for its installer to finish before starting the next account");

            System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
            string Where = Count == 1 ? string.Empty : $"{Index} of {Count} started  ·  ";

            while (!Token.IsCancellationRequested && Waited.Elapsed < LongestRobloxUpdate && RobloxInstaller.IsWorking())
            {
                Progress.Report(Token, Index, $"{Where}Roblox is updating, the next account starts once it is done ({(int)Waited.Elapsed.TotalSeconds}s)");

                await Task.Delay(500);
            }

            if (Waited.Elapsed >= LongestRobloxUpdate) Program.Logger.Warn($"Roblox's installer was still running after {LongestRobloxUpdate.TotalMinutes} minutes; launching anyway");
            else if (!Token.IsCancellationRequested)
            {
                await RobloxInstaller.CloseFinished();
                await Task.Delay(MinimumJoinGap); // the updated Roblox is starting the game it was asked for; let it get going first
            }
        }

        internal static bool RobloxIsUpdating()
        {
            System.Diagnostics.Process[] Installers = System.Diagnostics.Process.GetProcessesByName("RobloxPlayerInstaller");

            foreach (System.Diagnostics.Process Installer in Installers) Installer.Dispose();

            return Installers.Length > 0;
        }

        /// <summary>
        /// The wait between two accounts when async launching is off. The launch delay is the longest it waits: the next
        /// account goes as soon as this one's Roblox window has opened, but never sooner than MinimumJoinGap.
        /// </summary>
        private async Task WaitBeforeNextAccount(CancellationTokenSource Token, int Turn, int Index, int Count, TimeSpan Longest)
        {
            TimeSpan Shortest = Longest < MinimumJoinGap ? Longest : MinimumJoinGap;
            System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
            int Shown = -1;

            while (!Token.IsCancellationRequested)
            {
                TimeSpan Elapsed = Waited.Elapsed;

                if (Elapsed >= Longest || (StartedTurn == Turn && Elapsed >= Shortest)) return;

                int Left = (int)Math.Ceiling((Longest - Elapsed).TotalSeconds);

                if (Left != Shown)
                {
                    Shown = Left;
                    Progress.Report(Token, Index + 1, $"{Index + 1} of {Count} started  ·  next account once Roblox opens, at most {Left}s");
                }

                await Task.Delay(100);
            }
        }

        /// <summary>
        /// The pause after a batch of accounts, so their games can load before the next batch adds to the load.
        /// Close all Roblox, Cancel or a new launch ends it.
        /// </summary>
        private static async Task WaitForBatchToLoad(CancellationTokenSource Token, int Index, int Count, int Batch, int Batches, TimeSpan Pause)
        {
            Program.Logger.Info($"Launch: batch {Batch} of {Batches} started, pausing {Pause.TotalSeconds:0}s so it can load");

            System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
            int Shown = -1;

            while (!Token.IsCancellationRequested && Waited.Elapsed < Pause)
            {
                CookieRotation.LastLaunch = DateTime.UtcNow; // still launching: the automatic sign-in refresh keeps waiting

                int Left = (int)Math.Ceiling((Pause - Waited.Elapsed).TotalSeconds);

                if (Left != Shown)
                {
                    Shown = Left;
                    Progress.Report(Token, Index + 1, $"{Index + 1} of {Count} started  ·  batch {Batch} of {Batches} is loading, next batch in {Left}s");
                }

                await Task.Delay(200);
            }
        }

        /// <summary>
        /// Picks one public server with free slots for a number of accounts, or returns an empty string when there is none.
        /// It prefers a server with a couple of slots to spare, since one that only just fits may fill up before the last account arrives.
        /// </summary>
        private static async Task<string> PickSharedServer(Account Viewer, long PlaceId, int Needed, CancellationToken Cancel)
        {
            try
            {
                // "Shuffle chooses the lowest server" only applies with shuffle on, as its setting says.
                bool Emptiest = ShuffleJobID && General.Get<bool>("ShuffleChoosesLowestServer");
                List<GameServer> Fits = new List<GameServer>();
                ServerQuery Query = new ServerQuery { PlaceId = PlaceId, SortOrder = Emptiest ? "Asc" : "Desc", ExcludeFullGames = true, MaxPages = 3, Viewer = Viewer };

                // A page Roblox refuses ends the search with whatever fitted so far.
                await PublicServers.ForEachPage(Query, Listed =>
                {
                    Fits.AddRange(Listed.Servers.Where(Server => !string.IsNullOrEmpty(Server.JobId) && Server.Slots - Server.PlayerCount >= Needed));

                    return !(Fits.Count > 0 && (!ShuffleJobID || Emptiest));
                }, Cancel);

                if (Fits.Count > 0 && ShuffleJobID && !Emptiest) return Fits[new Random().Next(Fits.Count)].JobId; // shuffle is on: any server with room will do

                List<GameServer> Roomy = Fits.Where(Server => Server.Slots - Server.PlayerCount >= Needed + 2).ToList();

                if (Roomy.Count > 0) Fits = Roomy;

                GameServer Best = Emptiest ? Fits.MinBy(Server => Server.PlayerCount) : Fits.MaxBy(Server => Server.PlayerCount);

                if (Best != null) return Best.JobId;
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Could not pick a shared server for place {PlaceId}: {x.Message}"); }

            return string.Empty;
        }

        /// <summary>The name of a place, or an empty string when Roblox does not say.</summary>
        public static Task<string> GetPlaceName(long PlaceId, CancellationToken Cancel = default) => RobloxPlaces.GetName(PlaceId, Cancel);
    }

    /// <summary>
    /// How a launch is going, for the card on the Accounts page. Set from the launching thread; the interface binds to it.
    /// Only the launch that owns the card can change it, so one that was replaced cannot overwrite its successor's progress.
    /// </summary>
    public sealed class LaunchProgress : INotifyPropertyChanged
    {
        private object Owner;
        private bool _Visible, _Active;
        private string _Title = string.Empty, _Status = string.Empty, _Problems = string.Empty, _Details = string.Empty;
        private double _Value;
        private int _Total = 1;

        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        /// <summary>Whether there is anything to show: a launch is running, or its outcome has not been dismissed yet.</summary>
        public bool Visible { get => _Visible; private set { if (_Visible == value) return; _Visible = value; Changed(nameof(Visible)); } }

        public bool Active { get => _Active; private set { if (_Active == value) return; _Active = value; Changed(nameof(Active)); Changed(nameof(ActionLabel)); } }

        public string Title { get => _Title; private set { _Title = value; Changed(nameof(Title)); } }

        /// <summary>The line under the bar: which account is starting, the wait before the next, or the outcome.</summary>
        public string Status { get => _Status; private set { _Status = value; Changed(nameof(Status)); } }

        /// <summary>One line per account that could not be started. Empty when all went well.</summary>
        public string Problems { get => _Problems; private set { _Problems = value; Changed(nameof(Problems)); } }

        /// <summary>The same failures with everything Roblox said about them.</summary>
        public string ProblemDetails { get => _Details; private set { _Details = value; Changed(nameof(ProblemDetails)); } }

        /// <summary>How many accounts have been dealt with; a fraction while one is starting.</summary>
        public double Value { get => _Value; private set { _Value = value; Changed(nameof(Value)); } }

        public int Total { get => _Total; private set { _Total = Math.Max(1, value); Changed(nameof(Total)); } }

        /// <summary>What the card's button does right now.</summary>
        public string ActionLabel => Active ? "Cancel" : "Dismiss";

        /// <summary>What a paired phone is shown instead of Title and Problems: the same without another user's name or the text of an error.</summary>
        public string PhoneTitle { get; private set; } = string.Empty;
        public string PhoneProblems { get; private set; } = string.Empty;

        // One at a time: a launch that was just replaced may still be reporting, and must not change the card of the next one
        [MethodImpl(MethodImplOptions.Synchronized)]
        internal void Begin(object Launch, string Title, int Total, string ForPhone = null)
        {
            Owner = Launch;

            PhoneTitle = ForPhone ?? Title;
            PhoneProblems = string.Empty;

            this.Total = Total;
            Value = 0;
            this.Title = Title;
            Status = "Getting ready…";
            Problems = ProblemDetails = string.Empty;
            Active = true;
            Visible = true;
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        internal void Report(object Launch, double Value, string Status)
        {
            if (!ReferenceEquals(Owner, Launch)) return;

            this.Value = Value;
            this.Status = Status;
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        internal void End(object Launch, string Outcome, string Problems, string Details, bool HideSoon, string ForPhone = null)
        {
            if (!ReferenceEquals(Owner, Launch)) return;

            PhoneProblems = ForPhone ?? string.Empty;

            Status = Outcome;
            this.Problems = Problems ?? string.Empty;
            ProblemDetails = Details ?? string.Empty;
            Active = false;

            // A launch that went well does not need to stay on screen; one with failures waits to be read.
            if (HideSoon)
                _ = Task.Delay(6000).ContinueWith(Done => { if (ReferenceEquals(Owner, Launch)) Dismiss(); });
        }

        /// <summary>Takes the finished launch off the screen.</summary>
        [MethodImpl(MethodImplOptions.Synchronized)]
        public void Dismiss()
        {
            if (!Active) Visible = false;
        }
    }
}
