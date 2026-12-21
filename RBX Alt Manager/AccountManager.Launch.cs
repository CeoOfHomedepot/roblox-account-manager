using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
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
        private volatile bool LaunchNext;
        private int LaunchTurn; // which account of the running launch may say it has started; see NextAccount(int)

        /// <summary>The shortest wait between two accounts, even when the first one's window is already up.</summary>
        private static readonly TimeSpan MinimumJoinGap = TimeSpan.FromSeconds(2);
        private CancellationTokenSource LauncherToken; // the running launch; a new launch or Cancel ends it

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

            JobText = (JobText ?? string.Empty).Trim();

            bool VIPServer = JobText.Length > 4 && JobText.StartsWith("VIP:", StringComparison.Ordinal);
            string JobId = VIPServer ? JobText.Substring(4) : JobText;

            _ = Task.Run(() => AddRecentGame(new Game(PlaceId)));
            _ = Task.Run(() => RunLaunch(Targets, PlaceId, JobId, false, VIPServer, UseSaved, Destination));
        }

        /// <summary>Sends accounts after a user, into whatever game that user is in.</summary>
        public void LaunchFollow(IEnumerable<Account> Accounts, long UserId, string Username)
        {
            List<Account> Targets = Accounts?.Where(Each => Each != null).Distinct().ToList() ?? new List<Account>();

            if (Targets.Count == 0 || UserId <= 0) return;

            _ = Task.Run(() => RunLaunch(Targets, UserId, string.Empty, true, false, false, Username));
        }

        private static readonly object JoinGapLock = new object();
        private static DateTime LastRobloxStart = DateTime.MinValue; // UTC, under JoinGapLock

        /// <summary>
        /// Called by JoinServer just before it starts Roblox. A join from outside the queue waits until MinimumJoinGap has
        /// passed since the last Roblox start, queued or not, so it can't land on top of a queued account (Roblox refuses
        /// one of two that start together). The queue spaces its own accounts out, so they never wait here.
        /// </summary>
        internal static async Task WaitForJoinGap(bool Queued)
        {
            TimeSpan Wait;

            lock (JoinGapLock)
            {
                DateTime Now = DateTime.UtcNow, Earliest = LastRobloxStart == DateTime.MinValue ? Now : LastRobloxStart + MinimumJoinGap;

                // The queue spaces out its own accounts, so it only waits here for a slot a direct join has already booked ahead.
                DateTime At = Earliest <= Now || (Queued && LastRobloxStart <= Now) ? Now : Earliest;

                LastRobloxStart = At; // reserves the slot, so two direct joins at once are spaced out as well
                Wait = At - Now;
            }

            if (Wait > TimeSpan.Zero) await Task.Delay(Wait);
        }

        public void NextAccount() => LaunchNext = true;

        /// <summary>The turn JoinServer is called in; pass it back to NextAccount(int) once that account's Roblox has started.</summary>
        public int CurrentLaunchTurn => Volatile.Read(ref LaunchTurn);

        /// <summary>
        /// Lets the next account go, but only if Turn is still the account being waited on: a slow window from an
        /// earlier account must not cut the wait after a later one short.
        /// </summary>
        public void NextAccount(int Turn)
        {
            if (Turn >= 0 && Turn == Volatile.Read(ref LaunchTurn)) LaunchNext = true; // -1: a join from outside the queue
        }

        public void CancelLaunching()
        {
            try { LauncherToken?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>When Close all Roblox was last pressed (UTC). A launch that began before then does not start its game.</summary>
        public static DateTime ClosedAllAt { get; private set; } = DateTime.MinValue;

        private static readonly string[] RobloxProcessNames = { "RobloxPlayerBeta", "RobloxPlayerLauncher" };

        /// <summary>
        /// Stops the running launch (the accounts still queued are not started), then closes every Roblox client:
        /// the ones in game and the ones still loading. Returns how many were closed.
        /// </summary>
        public int CloseAllRoblox()
        {
            ClosedAllAt = DateTime.UtcNow;

            CancelLaunching();

            int Closed = KillRoblox();

            // An account that was a moment from starting may have started Roblox just after the first sweep.
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                KillRoblox();
            });

            return Closed;
        }

        private static int KillRoblox()
        {
            int Closed = 0;

            foreach (string Name in RobloxProcessNames)
                foreach (System.Diagnostics.Process Client in System.Diagnostics.Process.GetProcessesByName(Name))
                    using (Client)
                        try
                        {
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

        private async Task RunLaunch(List<Account> Accounts, long PlaceID, string JobID, bool FollowUser, bool VIPServer, bool UseSaved, string Destination)
        {
            CancellationTokenSource Token = new CancellationTokenSource(), Previous;

            lock (LaunchLock)
            {
                Previous = LauncherToken;
                LauncherToken = Token;
            }

            try { Previous?.Cancel(); } // one launch at a time: starting another ends the one before
            catch (ObjectDisposedException) { }

            int Count = Accounts.Count, Started = 0;
            int Delay = General.Exists("AccountJoinDelay") ? Math.Max(0, General.Get<int>("AccountJoinDelay")) : 8;
            bool AsyncJoin = General.Get<bool>("AsyncJoin");

            // Batches: start BatchSize accounts, then let them load for BatchPause before the next ones start.
            int BatchSize = LaunchBatchSize;
            bool Batched = BatchSize >= 2 && Count > BatchSize;
            int Batches = Batched ? (Count + BatchSize - 1) / BatchSize : 1, StartedInBatch = 0;
            TimeSpan BatchPause = LaunchBatchPause;
            string BatchOf(int At) => Batched ? $"  ·  batch {At / BatchSize + 1} of {Batches}" : string.Empty;

            List<string> Failed = new List<string>(), FailedInFull = new List<string>();
            string Who = Count == 1 ? DisplayName(Accounts[0]) : $"{Count} accounts";
            string Where = !string.IsNullOrWhiteSpace(Destination) ? Destination.Trim() : FollowUser ? "a user" : $"place {PlaceID}";
            string Together = string.Empty;

            LaunchNext = false;

            Progress.Begin(Token, $"Launching {Who} {(FollowUser ? "to join" : "into")} {Where}", Count);

            try
            {
                // Without a job id every account lands wherever Roblox puts it, which is rarely the same server.
                if (Count > 1 && !FollowUser && !VIPServer && string.IsNullOrEmpty(JobID) && State.SameServer)
                {
                    int Unplaced = UseSaved ? Accounts.Count(Each => string.IsNullOrEmpty(Each.GetField("SavedPlaceId")) && string.IsNullOrEmpty(Each.GetField("SavedJobId"))) : Count;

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
                    long PlaceId = PlaceID;
                    string JobId = JobID;

                    if (UseSaved && Count > 1 && !FollowUser)
                    {
                        if (!string.IsNullOrEmpty(account.GetField("SavedPlaceId")) && long.TryParse(account.GetField("SavedPlaceId"), out long PID)) PlaceId = PID;
                        if (!string.IsNullOrEmpty(account.GetField("SavedJobId"))) JobId = account.GetField("SavedJobId");
                    }

                    await WaitForRobloxUpdate(Token, Index, Count);

                    if (Token.IsCancellationRequested) break;

                    Progress.Report(Token, Index + 0.4, Count == 1 ? "Starting Roblox…" : $"{Index + 1} of {Count}{BatchOf(Index)}  ·  starting {DisplayName(account)}");

                    string Result;

                    LaunchNext = false;
                    Interlocked.Increment(ref LaunchTurn);

                    try { Result = await account.JoinServer(PlaceId, JobId, FollowUser, VIPServer, FromQueue: true) ?? string.Empty; }
                    catch (Exception x)
                    {
                        Program.Logger.Error($"Failed to launch {account.Username}: {x}");

                        Result = $"ERROR: {x.Message}";
                    }

                    bool Succeeded = Result.Contains("Success");

                    if (Succeeded) { Started++; StartedInBatch++; }
                    else
                    {
                        string Reason = Result.StartsWith("ERROR: ", StringComparison.Ordinal) ? Result.Substring(7) : Result;
                        string Short = Reason.Split('\n')[0].Trim();
                        string Name = DisplayName(account);

                        // The reason usually names the account itself; no need to say it twice.
                        Failed.Add(Short.StartsWith(Name, StringComparison.OrdinalIgnoreCase) ? Short : $"{Name}: {Short}");
                        FailedInFull.Add($"{Name}\n{Reason.Trim()}");
                    }

                    Progress.Report(Token, Index + 1, $"{Index + 1} of {Count} done");

                    bool EndOfBatch = Batched && (Index + 1) % BatchSize == 0;
                    bool PauseForBatch = EndOfBatch && StartedInBatch > 0; // a batch where nothing started has nothing to load

                    if (EndOfBatch) StartedInBatch = 0;

                    if (Index == Count - 1 || (!Succeeded && !PauseForBatch)) { LaunchNext = false; continue; }

                    // Roblox needs a moment between accounts, or it refuses the next one.
                    if (Succeeded)
                    {
                        if (AsyncJoin)
                            while (!LaunchNext && !Token.IsCancellationRequested)
                                await Task.Delay(50);
                        else
                            await WaitBeforeNextAccount(Token, Index, Count, TimeSpan.FromSeconds(Delay));
                    }

                    LaunchNext = false;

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
                LaunchNext = false;

                bool Stopped = Token.IsCancellationRequested && Started + Failed.Count < Count;

                string Outcome =
                    Stopped ? $"Stopped  ·  {Started} of {Count} started" :
                    Failed.Count == 0 ? (Count == 1 ? $"{Who} was started" : $"All {Count} accounts were started{Together}") :
                    Count == 1 ? $"{Who} could not be started" : $"{Started} of {Count} started  ·  {Failed.Count} failed";

                Progress.End(Token, Outcome, string.Join("\n", Failed), string.Join("\n\n", FailedInFull), Failed.Count == 0);

                try { Token.Cancel(); } // marks the launch as over for CancelLaunching
                catch (ObjectDisposedException) { }
            }

            // One account failing is worth a message of its own, as it always was; several are listed on the progress card.
            if (Count == 1 && FailedInFull.Count == 1)
                MessageBox.Show(FailedInFull[0].Substring(FailedInFull[0].IndexOf('\n') + 1), "Could not start " + Who, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>The longest a launch waits for Roblox to finish updating before it starts the next account anyway.</summary>
        private static readonly TimeSpan LongestRobloxUpdate = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Waits while Roblox's own installer is running. When a new Roblox version is out, the first account's Roblox
        /// hands its launch to RobloxPlayerInstaller and closes, which let the next account go at once; its Roblox then
        /// started a second installer, which stopped with "another RobloxPlayerInstaller is running" and that account
        /// never joined. The installer starts the waiting account's game itself once it is done.
        /// </summary>
        private async Task WaitForRobloxUpdate(CancellationTokenSource Token, int Index, int Count)
        {
            if (!RobloxIsUpdating()) return;

            Program.Logger.Info("Roblox is updating: waiting for its installer to finish before starting the next account");

            System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
            string Where = Count == 1 ? string.Empty : $"{Index} of {Count} started  ·  ";

            while (!Token.IsCancellationRequested && Waited.Elapsed < LongestRobloxUpdate && RobloxIsUpdating())
            {
                Progress.Report(Token, Index, $"{Where}Roblox is updating, the next account starts once it is done ({(int)Waited.Elapsed.TotalSeconds}s)");

                await Task.Delay(500);
            }

            if (Waited.Elapsed >= LongestRobloxUpdate) Program.Logger.Warn($"Roblox's installer was still running after {LongestRobloxUpdate.TotalMinutes} minutes; launching anyway");
            else
                await Task.Delay(MinimumJoinGap); // the updated Roblox is starting the game it was asked for; let it get going first
        }

        private static bool RobloxIsUpdating()
        {
            System.Diagnostics.Process[] Installers = System.Diagnostics.Process.GetProcessesByName("RobloxPlayerInstaller");

            foreach (System.Diagnostics.Process Installer in Installers) Installer.Dispose();

            return Installers.Length > 0;
        }

        /// <summary>
        /// The wait between two accounts when async launching is off. The launch delay is the longest it waits: the next
        /// account goes as soon as this one's Roblox window has opened, but never sooner than MinimumJoinGap.
        /// </summary>
        private async Task WaitBeforeNextAccount(CancellationTokenSource Token, int Index, int Count, TimeSpan Longest)
        {
            TimeSpan Shortest = Longest < MinimumJoinGap ? Longest : MinimumJoinGap;
            System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
            int Shown = -1;

            while (!Token.IsCancellationRequested)
            {
                TimeSpan Elapsed = Waited.Elapsed;

                if (Elapsed >= Longest || (LaunchNext && Elapsed >= Shortest)) return;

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
                List<ServerData> Fits = new List<ServerData>();
                string Cursor = null;

                for (int Page = 0; Page < 3; Page++)
                {
                    string Path = $"v1/games/{PlaceId}/servers/public?sortOrder={(Emptiest ? "Asc" : "Desc")}&excludeFullGames=true&limit=100" + (string.IsNullOrEmpty(Cursor) ? "" : "&cursor=" + Cursor);
                    RestResponse Response = await ServerList.GamesClient.ExecuteAsync(Viewer != null ? Viewer.MakeRequest(Path) : new RestRequest(Path), Cancel);

                    if (Response.StatusCode != HttpStatusCode.OK || string.IsNullOrEmpty(Response.Content)) break;

                    ServersInfo Listed = JsonConvert.DeserializeObject<ServersInfo>(Response.Content);

                    if (Listed?.data == null) break;

                    Fits.AddRange(Listed.data.Where(Server => !string.IsNullOrEmpty(Server.id) && Server.maxPlayers - Server.playing >= Needed));

                    Cursor = Listed.nextPageCursor;

                    if ((Fits.Count > 0 && (!ShuffleJobID || Emptiest)) || string.IsNullOrEmpty(Cursor) || Cursor == "_") break;
                }

                if (Fits.Count == 0) return string.Empty;

                if (ShuffleJobID && !Emptiest) return Fits[new Random().Next(Fits.Count)].id; // shuffle is on: any server with room will do

                List<ServerData> Roomy = Fits.Where(Server => Server.maxPlayers - Server.playing >= Needed + 2).ToList();

                if (Roomy.Count > 0) Fits = Roomy;

                return (Emptiest ? Fits.OrderBy(Server => Server.playing) : Fits.OrderByDescending(Server => Server.playing)).First().id;
            }
            catch (OperationCanceledException) { return string.Empty; }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not pick a shared server for place {PlaceId}: {x.Message}");

                return string.Empty;
            }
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

        internal void Begin(object Launch, string Title, int Total)
        {
            Owner = Launch;

            this.Total = Total;
            Value = 0;
            this.Title = Title;
            Status = "Getting ready…";
            Problems = ProblemDetails = string.Empty;
            Active = true;
            Visible = true;
        }

        internal void Report(object Launch, double Value, string Status)
        {
            if (!ReferenceEquals(Owner, Launch)) return;

            this.Value = Value;
            this.Status = Status;
        }

        internal void End(object Launch, string Outcome, string Problems, string Details, bool HideSoon)
        {
            if (!ReferenceEquals(Owner, Launch)) return;

            Status = Outcome;
            this.Problems = Problems ?? string.Empty;
            ProblemDetails = Details ?? string.Empty;
            Active = false;

            // A launch that went well does not need to stay on screen; one with failures waits to be read.
            if (HideSoon)
                _ = Task.Delay(6000).ContinueWith(Done => { if (ReferenceEquals(Owner, Launch) && !Active) Visible = false; });
        }

        /// <summary>Takes the finished launch off the screen.</summary>
        public void Dismiss()
        {
            if (!Active) Visible = false;
        }
    }
}
