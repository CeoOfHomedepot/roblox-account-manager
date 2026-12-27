using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    // Accounts working together through Account Control: messages between accounts, and locks that let one account take
    // another for itself, launch it and give it back. Account Control is the referee: it alone decides who holds a lock.
    //
    // Two switches per account, both off until the user turns them on:
    //   CanUseOthers: may list, lock, launch and close the shared accounts.
    //   Shared:       may be locked, launched and closed by those accounts.
    // An account with either switch on can send messages to, and gets messages from, the others with a switch on.
    public partial class ControlledAccount
    {
        private bool _CanUseOthers, _Shared, _Ready;
        private string _LockedBy;

        /// <summary>May list, lock, launch and close the accounts that are <see cref="Shared"/>.</summary>
        public bool CanUseOthers { get => _CanUseOthers; set { bool Before = InHive; _CanUseOthers = value; if (!Before && value) HiveServer.TellWhatWaited(this); Changed(nameof(CanUseOthers)); HiveServer.Touch(); } }

        /// <summary>May be locked, launched and closed by accounts that have <see cref="CanUseOthers"/>.</summary>
        public bool Shared { get => _Shared; set { bool Before = InHive; _Shared = value; if (!Before && value) HiveServer.TellWhatWaited(this); Changed(nameof(Shared)); HiveServer.Touch(); } }

        /// <summary>The account that holds this one's lock, or null. Change it only through <see cref="HiveServer"/>.</summary>
        [JsonIgnore] public string LockedBy { get => _LockedBy; internal set { _LockedBy = value; Changed(nameof(LockedBy)); } }

        /// <summary>Its own script said it is set up and ready to work (Hive:SetReady). Cleared when it disconnects or is freed.</summary>
        [JsonIgnore] public bool Ready { get => _Ready; internal set { _Ready = value; Changed(nameof(Ready)); } }

        [JsonIgnore] internal DateTime? LockedSince;

        /// <summary>When the lock runs out if its owner asked for a time limit.</summary>
        [JsonIgnore] internal DateTime? LockExpires;

        /// <summary>Since when the lock's owner has been disconnected; the lock is freed when that lasts too long.</summary>
        [JsonIgnore] internal DateTime? LockOwnerGone;

        /// <summary>
        /// Whether the owner has been connected while holding the lock. A lock taken through the Web API for an account
        /// that is not connected is not freed for "its owner disconnected" until that account has shown up once.
        /// </summary>
        [JsonIgnore] internal bool LockOwnerSeen;

        /// <summary>Just freed and its Roblox is still being closed; nobody gets it until that is done.</summary>
        [JsonIgnore] internal bool Closing;

        /// <summary>A launch for its owner is under way right now. Nobody else gets it until that has finished.</summary>
        [JsonIgnore] internal bool Launching;

        /// <summary>When launching it for another account last failed. It is not handed out to be launched again for a short while.</summary>
        [JsonIgnore] internal DateTime LaunchFailed;

        /// <summary>
        /// When it was launched for the account that holds it, until its client connects. If that does not happen within
        /// <see cref="HiveServer.JoinTimeoutSeconds"/> it never joined: it is launched again while retries are left, otherwise freed.
        /// </summary>
        [JsonIgnore] internal DateTime? AwaitingJoin;

        /// <summary>When its client last connected.</summary>
        [JsonIgnore] internal DateTime LastJoined;

        /// <summary>Where its owner last launched it, and how many more times that launch may be tried again.</summary>
        [JsonIgnore] internal long LaunchPlace;
        [JsonIgnore] internal string LaunchJob;

        /// <summary>It is launched by following the account that holds it (through that account's Roblox profile), not into a place and server.</summary>
        [JsonIgnore] internal bool LaunchFollow;

        /// <summary>The account it was last not allowed to follow, and when: that account's next Follow request tries others first.</summary>
        [JsonIgnore] internal string FollowRefusedBy;
        [JsonIgnore] internal DateTime FollowRefusedAt;
        [JsonIgnore] internal int RetriesLeft;

        [JsonIgnore] public bool InHive => CanUseOthers || Shared;

        /// <summary>False for an account of another PC in the team while that PC is not connected: it cannot be launched or closed now.</summary>
        [JsonIgnore] internal bool IsReachable => Elsewhere == null || Elsewhere.IsConnected;

        /// <summary>Handles a "Hive.*" command from this account's client. Returns false when the name is not one.</summary>
        private bool HandleHive(Command Sent, Func<string, string> Value, HiveConnection From)
        {
            if (!Sent.Asked.StartsWith("Hive.", StringComparison.Ordinal)) return false;

            Action<bool, string, Dictionary<string, object>> Answer = Answering(Value, From);

            void Reply(bool Ok, string Error = null) => Answer(Ok, Error, null);

            if (!InHive && !MayWaitForSwitches(Sent.Asked))
            {
                Reply(false, $"{Username} is not allowed to work with other accounts. Turn that on for it in Account Control.");
                return true;
            }

            try { HandleHive(Sent, Value, From ?? Context, Answer); }
            catch (Exception x)
            {
                // Whatever went wrong, the script must get an answer: a request that waits has no time limit of its own
                Program.Logger.Error($"Account Control: {Username}'s {Sent.Asked} failed: {x}");
                Reply(false, "Account Control could not handle that request.");
            }

            return true;
        }

        // Starting or stopping to listen is remembered while both switches are off, and nothing is told until one is on: a script asks
        // only once, and would otherwise hear nothing until it connects again. An answer it owes ends the other's waiting, and a lock it
        // is done with would stay its own for ever if a switch is on again before the next sweep.
        private static bool MayWaitForSwitches(string Name) =>
            Name is "Hive.Shared.Watch" or "Hive.Shared.Unwatch" or "Hive.Channel.Join" or "Hive.Channel.Leave" or "Hive.Leader.Join" or "Hive.Leader.Leave" or "Hive.Lock.Free" or "Hive.Answer";

        private static readonly string LongJob = $"JobId may have at most {HiveServer.MaxNameLength} characters.";
        private static readonly string WaitsForSwitches = "This account is not allowed to work with other accounts yet. It listens as soon as that is turned on for it in Account Control.";

        /// <summary>What answers a request (its Id is in Value) with "hive:reply {json}": whether it worked, why not, and anything more.</summary>
        private Action<bool, string, Dictionary<string, object>> Answering(Func<string, string> Value, HiveConnection From)
        {
            string Id = Value("Id");

            if (Id?.Length > HiveServer.MaxNameLength) Id = Id.Substring(0, HiveServer.MaxNameLength); // kept for as long as a request waits; Hive.lua's own are far shorter

            // The answer goes back on the connection that asked, and nowhere else. An answer that comes late (a launch can
            // take a while) must not reach a newer connection of the same account: after a teleport its script has started
            // over, counts its requests from 1 again, and would take the old answer for one of its own.
            HiveConnection Asker = From ?? Context;

            return (Ok, Error, More) =>
            {
                if (string.IsNullOrEmpty(Id)) return; // the script did not ask for an answer

                Dictionary<string, object> Answer = More ?? new Dictionary<string, object>();

                Answer["Id"] = Id;
                Answer["Ok"] = Ok;

                if (Error != null) Answer["Error"] = Error;

                try { Asker?.Send("hive:reply " + JsonConvert.SerializeObject(Answer)); }
                catch (Exception x) { Program.Logger.Error($"Failed to answer {Username}: {x.Message}"); }
            };
        }

        private void HandleHive(Command Sent, Func<string, string> Value, HiveConnection From, Action<bool, string, Dictionary<string, object>> Answer)
        {
            void Reply(bool Ok, string Error = null, Dictionary<string, object> More = null) => Answer(Ok, Error, More);

            string Id = Value("Id");

            switch (Sent.Asked)
            {
                case "Hive.Send":
                {
                    string To = Value("To");
                    object Content = MessageContent(Value, out string Wrong);

                    if (string.IsNullOrEmpty(To) || Content == null) { Reply(false, Wrong ?? "To is needed."); break; }

                    int Delivered = HiveServer.Deliver(this, To, Content);

                    Reply(Delivered > 0, Delivered > 0 ? null : To == "*" ? "No other account is connected." : $"{To} is not connected, or not allowed to work with other accounts.", new Dictionary<string, object> { ["Delivered"] = Delivered });
                    break;
                }

                case "Hive.Accounts":
                    Reply(true, null, new Dictionary<string, object> { ["Accounts"] = HiveServer.Describe(this) });
                    break;

                case "Hive.Claim":
                case "Hive.Summon": // Summon: find a free shared account that matches, lock it and launch it, in one step
                {
                    if (!CanUseOthers) { Reply(false, NotAllowed); break; }

                    bool Launch = Sent.Asked == "Hive.Summon";
                    long Place = 0;

                    if (Launch && (!long.TryParse(Value("PlaceId"), out Place) || Place <= 0)) { Reply(false, "PlaceId is needed."); break; }
                    if (Value("JobId")?.Length > HiveServer.MaxNameLength) { Reply(false, LongJob); break; }

                    // Wait = true waits in line for as long as it takes, Wait = 30 for at most that many seconds
                    string Wait = Value("Wait");
                    double? WaitSeconds = bool.TryParse(Wait, out bool Forever) ? (Forever ? 0 : (double?)null)
                        : double.TryParse(Wait, NumberStyles.Float, CultureInfo.InvariantCulture, out double Limit) && Limit > 0 ? Math.Min(Limit, MaxWaitSeconds) : (double?)null; // "inf" parses too, and is capped like any other

                    HiveServer.Ask(new HiveRequest
                    {
                        Owner = this,
                        Query = HiveQuery.From(Value),
                        Online = bool.TryParse(Value("Online"), out bool WantOnline) ? WantOnline : (bool?)null,
                        Seconds = ReadSeconds(Value("Seconds")),
                        Launch = Launch,
                        Place = Place,
                        Job = Value("JobId") ?? string.Empty,
                        Follow = Launch && bool.TryParse(Value("Follow"), out bool WantFollow) && WantFollow,
                        Retries = HiveServer.ReadRetries(Value("Retries")),
                        Ticket = Id,
                        WaitSeconds = WaitSeconds,
                        Reply = Reply,
                    });

                    break;
                }

                case "Hive.Leave": // stop waiting in line: every request of this account, or the one with this ticket
                    Reply(true, null, new Dictionary<string, object> { ["Left"] = HiveServer.LeaveLine(this, Value("Ticket"), "You left the line.", true) });
                    break;

                case "Hive.Queue":
                    Reply(true, null, new Dictionary<string, object> { ["Waiting"] = HiveServer.DescribeLine(this) });
                    break;

                case "Hive.Release":
                {
                    string Name = Value("Account");

                    List<ControlledAccount> Freed = HiveServer.ReleaseHeldBy(this, Name);

                    Reply(Freed.Count > 0 || string.IsNullOrEmpty(Name), Freed.Count > 0 || string.IsNullOrEmpty(Name) ? null : $"You do not hold {Name}.", new Dictionary<string, object> { ["Released"] = Freed.Select(Each => Each.Username).ToArray() });
                    break;
                }

                case "Hive.Launch":
                {
                    ControlledAccount Target = HiveServer.FindInTeam(Value("Account"));

                    if (Target == null || Target.LockedBy != Username) { Reply(false, $"You do not hold {Value("Account")}. Claim it first."); break; }
                    if (!long.TryParse(Value("PlaceId"), out long Place) || Place <= 0) { Reply(false, "PlaceId is needed."); break; }
                    if (Value("JobId")?.Length > HiveServer.MaxNameLength) { Reply(false, LongJob); break; }

                    int Wait = HiveServer.LaunchWait(this);

                    if (Wait > 0) { Reply(false, HiveServer.TooFast(Wait), new Dictionary<string, object> { ["RetryIn"] = Wait }); break; }

                    string Job = Value("JobId") ?? string.Empty;
                    int Retries = HiveServer.ReadRetries(Value("Retries"));

                    // A launch waits its turn behind the other launches scripts asked for, so answer when it is done instead of
                    // holding up this client's messages. A failed launch keeps the lock here: the script claimed it itself and may try again.
                    Task<string> Launching = HiveServer.LaunchClaimed(this, Target, Place, Job, false, Retries);

                    async Task AnswerOnceLaunched()
                    {
                        try
                        {
                            string Error = await Launching;

                            Reply(Error == null, Error);
                        }
                        catch (Exception x)
                        {
                            Program.Logger.Error($"Account Control: {Username} could not launch {Target.Username}: {x}");
                            Reply(false, x.Message);
                        }
                    }

                    Task.Run(AnswerOnceLaunched);

                    break;
                }

                case "Hive.Close":
                {
                    ControlledAccount Target = HiveServer.FindInTeam(Value("Account"));

                    if (Target == null || Target.LockedBy != Username) { Reply(false, $"You do not hold {Value("Account")}. Claim it first."); break; }

                    void CloseIt()
                    {
                        try
                        {
                            int Closed = HiveServer.CloseHeld(this, Target);

                            Reply(Closed >= 0, Closed >= 0 ? null : $"You do not hold {Target.Username} any more.", new Dictionary<string, object> { ["Closed"] = Math.Max(0, Closed) });
                        }
                        catch (Exception Problem) { Reply(false, Problem.Message); }
                    }

                    Task.Run(CloseIt);

                    break;
                }

                case "Hive.Ready": // this account tells whoever holds it that it is set up (or, with false, that it is not any more)
                {
                    bool Now = !bool.TryParse(Value("Ready"), out bool Said) || Said;

                    HiveServer.SetReady(this, Now);

                    Reply(true);
                    break;
                }

                default:
                    if (HandleShared(Sent.Asked, Value, From, Answer) || HandleTalking(Sent.Asked, Value, From, Answer) || HandleJobs(Sent.Asked, Value, From, Answer) || HandleBarrier(Sent.Asked, Value, From, Answer) || HandleTurns(Sent.Asked, Value, From, Answer)) break;

                    Reply(false, $"Unknown command {Sent.Asked}.");
                    break;
            }
        }

        private const double MaxWaitSeconds = 7 * 24 * 60 * 60;

        private static double ReadSeconds(string Text) =>
            double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double Asked) && Asked > 0 && !double.IsInfinity(Asked) ? Asked : 0;

        private string NotAllowed => $"{Username} is not allowed to use other accounts. Turn that on for it in Account Control.";

        /// <summary>Tells this account's client that something happened, as "hive:event {json}".</summary>
        internal void SendEvent(string Event, Dictionary<string, object> Details = null)
        {
            Details ??= new Dictionary<string, object>();
            Details["Event"] = Event;

            try { Tell("hive:event " + JsonConvert.SerializeObject(Details)); }
            catch (Exception x) { Program.Logger.Error($"Failed to tell {Username} about {Event}: {x.Message}"); }
        }

        /// <summary>Whether a message's first word is one of the names only Account Control itself may send ("hive:...", and what the user did with a control).</summary>
        private static bool IsReserved(string Message) => Message.TrimStart() is string Start && (Start.StartsWith("hive:", StringComparison.OrdinalIgnoreCase) || Start.StartsWith("ElementChanged:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Which account is wanted: by username, group, alias, description, or <see cref="Match"/> for any of those. An account
    /// fits when it fits one of the things asked for, or with <see cref="All"/> every one of them. Names, groups and
    /// aliases must be the whole text; a description only has to contain it. Capital letters never matter.
    /// </summary>
    public class HiveQuery
    {
        public string Username, Group, Alias, Description, Match;
        public bool All;

        /// <summary>Reads Account or Username, Group, Alias, Description, Match and All from a request's values.</summary>
        public static HiveQuery From(Func<string, string> Value) => new HiveQuery
        {
            Username = Clean(Value("Account")) ?? Clean(Value("Username")),
            Group = Clean(Value("Group")),
            Alias = Clean(Value("Alias")),
            Description = Clean(Value("Description")),
            Match = Clean(Value("Match")),
            All = bool.TryParse(Value("All"), out bool Every) && Every,
        };

        private static string Clean(string Text) => string.IsNullOrWhiteSpace(Text) ? null : Text.Length > MaxLength ? Text.Substring(0, MaxLength) : Text.Trim();

        private const int MaxLength = 5000; // as long as a description can be. It is kept for as long as the request waits in line

        public bool IsEmpty => Username == null && Group == null && Alias == null && Description == null && Match == null;

        /// <summary>Only a username was asked for, so it is one particular account.</summary>
        public bool ByName => Username != null && Group == null && Alias == null && Description == null && Match == null;

        public bool Names(ControlledAccount Account) => ByName && Same(Account.Username, Username);

        private static bool Same(string Have, string Want) => string.Equals(Have ?? "", Want, StringComparison.OrdinalIgnoreCase);

        private static bool Has(string Have, string Want) => (Have ?? "").IndexOf(Want, StringComparison.OrdinalIgnoreCase) >= 0;

        // Groups may carry a number in front that only orders them ("2 Farmers"); the name without it fits as well
        private static bool SameGroup(string Have, string Want) => Same(Have, Want) || Same((Have ?? "").TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').TrimStart(), Want);

        public bool Matches(ControlledAccount Account)
        {
            if (IsEmpty) return true;

            Account Linked = Account.Listing;
            List<bool> Fits = new List<bool>();

            if (Username != null) Fits.Add(Same(Account.Username, Username));
            if (Group != null) Fits.Add(SameGroup(Linked?.Group, Group));
            if (Alias != null) Fits.Add(Same(Linked?.Alias, Alias));
            if (Description != null) Fits.Add(Has(Linked?.Description, Description));
            if (Match != null) Fits.Add(Same(Account.Username, Match) || SameGroup(Linked?.Group, Match) || Same(Linked?.Alias, Match) || Has(Linked?.Description, Match));

            return All ? Fits.TrueForAll(Fit => Fit) : Fits.Contains(true);
        }

        public override string ToString()
        {
            List<string> Parts = new List<string>();

            if (Username != null) Parts.Add($"username \"{Username}\"");
            if (Group != null) Parts.Add($"group \"{Group}\"");
            if (Alias != null) Parts.Add($"alias \"{Alias}\"");
            if (Description != null) Parts.Add($"description \"{Description}\"");
            if (Match != null) Parts.Add($"\"{Match}\"");

            return string.Join(All ? " and " : " or ", Parts);
        }
    }

    /// <summary>One account asking for another: what it wants, whether it will wait in line for it, and how to answer it.</summary>
    internal sealed class HiveRequest
    {
        public ControlledAccount Owner;
        public HiveQuery Query;
        public bool? Online;
        public double Seconds;

        /// <summary>Also launch it (a Summon) into <see cref="Place"/> and <see cref="Job"/>, trying again <see cref="Retries"/> times.</summary>
        public bool Launch;
        public long Place;
        public string Job;
        public int Retries;

        /// <summary>Launch it by following <see cref="Owner"/> instead: for games that refuse to be joined by server id.</summary>
        public bool Follow;

        /// <summary>The id of the client's request; it names this request when leaving the line.</summary>
        public string Ticket;

        /// <summary>Null: do not wait. 0: wait as long as it takes. Otherwise at most this many seconds.</summary>
        public double? WaitSeconds;
        public DateTime? GiveUpAt;
        public readonly DateTime Since = DateTime.Now;

        /// <summary>It did not ask to wait; it is only in line for the moment a just-freed account's Roblox takes to close.</summary>
        public bool Briefly;

        public Action<bool, string, Dictionary<string, object>> Reply;

        public string What => Query.IsEmpty ? "any shared account" : Query.ToString();
    }

    /// <summary>One row of the Teamwork tab's account list.</summary>
    public sealed class HiveAccountInfo
    {
        public string Name, Role, State, Holder, Held, Left, Pc;
        public bool Online, Locked;
    }

    /// <summary>One row of the Teamwork tab's waiting line.</summary>
    public sealed class HiveLineInfo
    {
        public int Position;
        public string Owner, For, Kind, Waited, Ticket;
    }

    public static partial class HiveServer
    {
        /// <summary>
        /// Guards every lock, the waiting line and the launch counts. Lock order: this one first, then <see cref="Accounts"/>'
        /// lock inside it; never the other way round. Nothing slow happens inside it: messages to clients are queued, not sent.
        /// </summary>
        private static readonly object HiveLock = new object();

        private static readonly string LocksFile = Path.Combine(Program.DataFolder, "AccountControlLocks.json");

        private static System.Timers.Timer LockTimer;
        private static DateTime LastSweep = DateTime.MaxValue; // guarded by HiveLock

        #region Settings and what the interface shows

        /// <summary>How long a lock survives its owner being disconnected (a teleport or rejoin reconnects well within it).</summary>
        public static int LockGraceSeconds => Clamped("LockGraceSeconds", 60, 0, 3600);

        /// <summary>How long a locked account that was launched has to connect before it counts as never joined. 0 turns this off.</summary>
        public static int JoinTimeoutSeconds => Clamped("JoinTimeoutSeconds", 120, 0, 3600);

        /// <summary>How many more times a launch for another account is tried when it fails or the account never joins, unless the script says otherwise.</summary>
        public static int LaunchRetries => Clamped("LaunchRetries", 0, 0, MaxRetries);

        /// <summary>How many launches one account may ask for per minute. 0 turns the limit off.</summary>
        public static int LaunchesPerMinute => Clamped("LaunchesPerMinute", 6, 0, 120);

        /// <summary>Whether messages between accounts are shown in the activity list.</summary>
        public static bool ShowAccountMessages => Settings.Get<bool>("ShowAccountMessages");

        public const int MaxRetries = 5;

        private const int MaxLockSeconds = 24 * 60 * 60;
        private const int RestoreGraceSeconds = 30;
        private const int LaunchRetrySeconds = 60;
        private const int RetryDelayMs = 5000;
        private const int MaxActivityLines = 500;

        /// <summary>Hive.lua pings every second. An owner that is still connected but has been silent this long has frozen or crashed without closing its connection.</summary>
        internal const int SilentSeconds = 15;

        /// <summary>A lock, the waiting line or a switch changed. May be raised on any thread, and often: listeners should only note it and refresh later.</summary>
        public static event Action HiveChanged;

        internal static void Touch()
        {
            try { HiveChanged?.Invoke(); }
            catch (Exception x) { Program.Logger.Error($"Account Control: a listener failed: {x.Message}"); }
        }

        /// <summary>What the accounts did with each other, newest last, each line with its time. Only changed on the interface thread.</summary>
        public static readonly ObservableCollection<string> Activity = new ObservableCollection<string>();

        /// <summary>Adds a line to the activity list and the log file. Safe from any thread.</summary>
        internal static void Note(string Message)
        {
            Message = Flat(Message.Length > MaxNoteLength ? Message.Substring(0, MaxNoteLength) + "..." : Message); // parts of it come from scripts

            Program.Logger.Info($"Account Control: {Message}");

            lock (NewNotes)
            {
                while (NewNotes.Count >= MaxActivityLines) NewNotes.Dequeue();

                NewNotes.Enqueue($"{DateTime.Now:HH:mm:ss}  {Message}");

                if (ShowingNotes || Ui.Dispatcher == null) return;

                ShowingNotes = true;
            }

            Ui.Post(ShowNotes);
        }

        private const int MaxNoteLength = 1000;
        private static readonly Queue<string> NewNotes = new Queue<string>(); // not in the list yet, and the lock for both
        private static bool ShowingNotes;

        // All that came since the last time in one go, four times a second at most: a script that causes line after line must not hold up the window
        private static async void ShowNotes()
        {
            while (true)
            {
                string[] Lines;

                lock (NewNotes)
                {
                    if (NewNotes.Count == 0) { ShowingNotes = false; return; }

                    Lines = NewNotes.ToArray();
                    NewNotes.Clear();
                }

                foreach (string Line in Lines)
                {
                    while (Activity.Count >= MaxActivityLines) Activity.RemoveAt(0);

                    Activity.Add(Line);
                }

                await Task.Delay(250);
            }
        }

        internal static int ReadRetries(string Text) =>
            int.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int Asked) ? Math.Max(0, Math.Min(MaxRetries, Asked)) : LaunchRetries;

        internal static ControlledAccount[] Everyone()
        {
            lock (Accounts) return Accounts.ToArray();
        }

        /// <summary>Everyone who can take part in the team: the accounts here, and on the main PC of a team those of the other PCs.</summary>
        internal static ControlledAccount[] TeamAccounts()
        {
            ControlledAccount[] Here = Everyone(), Others = TeamLink.Guests;

            return Others.Length == 0 ? Here : Here.Concat(Others).ToArray();
        }

        internal static ControlledAccount FindInTeam(string Username) => Find(Username) ?? Array.Find(TeamLink.Guests, Each => Each.Username == Username);

        // Connected and still pinging. A Roblox that crashed drops its connection; one that froze keeps it open but stops pinging.
        private static bool IsAlive(ControlledAccount Owner, DateTime Now) => Owner.IsOnline && (Now - Owner.LastSign).TotalSeconds < SilentSeconds;

        #endregion

        #region Starting and stopping

        /// <summary>Starts Roblox for an account: into a place and server, or (when the last value is true) after the user whose id is given instead of the place. Returns "Success" or why not.</summary>
        internal static readonly Func<Account, long, string, bool, Task<string>> Launcher =
#if DEBUG
            // Debug builds only: lets a test decide how launches end, since test accounts cannot really sign in.
            // RAM_TEST_FAKE_LAUNCH=1: every launch works. =fail: none does. =flaky: each account's first launch fails, later ones work.
            FakeLauncher() ??
#endif
            ((Who, Place, Job, Follow) => GatedJoin(Who, Place, Job, Follow));

        private static readonly System.Threading.SemaphoreSlim LaunchGate = new System.Threading.SemaphoreSlim(1, 1);
        private static DateTime LastLaunch = DateTime.MinValue; // only touched while holding LaunchGate

        // Launches asked for by scripts, and auto relaunches, go one at a time and with the same pause between them as the
        // app's own launches ("Wait between accounts" in Settings). Several accounts starting Roblox in the same second get in each
        // other's way, and a line being served can grant several at once.
        internal static async Task<string> GatedJoin(Account Who, long Place, string Job, bool Follow, bool PrivateServer = false)
        {
            DateTime Asked = DateTime.UtcNow;

            await LaunchGate.WaitAsync();

            try
            {
                int Pause = Math.Max(0, Math.Min(30, AccountManager.General.Get("AccountJoinDelay", 8)));
                TimeSpan Wait = LastLaunch.AddSeconds(Pause) - DateTime.Now;

                if (Wait > TimeSpan.Zero && Wait.TotalSeconds <= 30) await Task.Delay(Wait);

                if (AccountManager.WhyStopped(Asked) is string Stopped) return Stopped; // the panic stop or Close all Roblox was used while it waited its turn

                LastLaunch = DateTime.Now;

                return await Who.JoinServer(Place, Job, Follow, PrivateServer, Quiet: true); // a question nobody answers would hold up every launch after it
            }
            finally { LaunchGate.Release(); }
        }

#if DEBUG
        private static Func<Account, long, string, bool, Task<string>> FakeLauncher()
        {
            string Mode = Environment.GetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH");

            if (string.IsNullOrEmpty(Mode)) return null;

            HashSet<string> Tried = new HashSet<string>();

            return (Who, Place, Job, Follow) =>
            {
                bool First;

                lock (Tried) First = Tried.Add(Who.Username);

                Program.Logger.Info($"TEST launch of {Who.Username} {(Follow ? "after user" : "into")} {Place}");
                PerformanceManager.TestLaunched(Who.RobloxId, new PerformanceManager.JoinInfo { Place = Place, JobID = Job, FollowUser = Follow });

                return Task.FromResult(Mode == "fail" || (Mode == "flaky" && First) ? "ERROR: test launch failure" : "Success");
            };
        }
#endif

        private static void StartLocks()
        {
            lock (HiveLock) LastSweep = DateTime.Now;

            RestoreLocks();

            LockTimer = new System.Timers.Timer(2000) { AutoReset = true };
            LockTimer.Elapsed += (s, e) => SweepLocks();
            LockTimer.Start();

            Touch();
        }

        // Account Control was stopped. The locks stay in the file, so starting again (or restarting the app) picks them up;
        // each owner then has the usual grace period to connect again before its accounts are freed.
        private static void StopLocks()
        {
            LockTimer?.Dispose();
            LockTimer = null;

            ControlledAccount[] All = TeamAccounts();

            lock (HiveLock)
            {
                foreach (ControlledAccount Each in All)
                {
                    if (Each.LockedBy != null) Clear(Each);

                    Each.Ready = false;
                }

                foreach (HiveRequest Request in Line) Request.Reply(false, "Account Control was stopped.", null);

                Line.Clear();
                LaunchTimes.Clear();
            }

            StopJobs();
            SaveStores();

            Touch();
        }

        private sealed class SavedLock
        {
            public string Account, Owner;
            public DateTime? Expires;
            public DateTime Since;
            public bool OwnerSeen = true; // false: locked through the web server for an owner that has never connected
        }

        private static readonly object LocksFileLock = new object();
        private static string LocksToWrite;

        // Call inside HiveLock. Only notes what to write; the file itself is written off this thread, newest state last,
        // so a slow disk never holds the locks up. Not while Account Control is stopped: then the locks in memory are
        // already cleared and the file is what remembers them for the next start.
        private static void SaveLocks()
        {
            if (!Running) return;

            List<SavedLock> Held = TeamAccounts().Where(Each => Each.LockedBy != null)
                .Select(Each => new SavedLock { Account = Each.Username, Owner = Each.LockedBy, Expires = Each.LockExpires, Since = Each.LockedSince ?? DateTime.Now, OwnerSeen = Each.LockOwnerSeen }).ToList();

            System.Threading.Volatile.Write(ref LocksToWrite, JsonConvert.SerializeObject(Held));

            Task.Run(WriteLocks);

            static void WriteLocks()
            {
                lock (LocksFileLock)
                {
                    string Json = System.Threading.Interlocked.Exchange(ref LocksToWrite, null);

                    if (Json == null) return; // a later save already wrote this state or a newer one

                    const string What = "the Account Control locks";

                    try
                    {
                        WholeFile.Write(LocksFile, Target => Target.Write(Json));
                        SaveProblems.Saved(What);
                    }
                    catch (Exception x)
                    {
                        Program.Logger.Error($"Account Control: could not save the locks: {x.Message}");
                        SaveProblems.Failed(What, x.Message, () => { if (Running) SaveLocks(); else SaveProblems.Saved(What); }); // stopped: there are none to keep
                    }
                }
            }
        }

        // The locks that were held when Account Control last ran. An owner counts as disconnected from now, so it has the
        // grace period to come back; a lock whose accounts or switches are gone, or whose time ran out, is dropped.
        private static void RestoreLocks()
        {
            List<SavedLock> Saved;

            try
            {
                if (!File.Exists(LocksFile)) return;

                Saved = JsonConvert.DeserializeObject<List<SavedLock>>(File.ReadAllText(LocksFile)) ?? new List<SavedLock>();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Account Control: could not read the saved locks: {x.Message}");
                return;
            }

            ControlledAccount[] All = TeamAccounts();
            DateTime Now = DateTime.Now;
            int Restored = 0;

            lock (HiveLock)
            {
                foreach (SavedLock Each in Saved)
                {
                    if (Each?.Account == null || Each.Owner == null) continue;

                    ControlledAccount Target = All.FirstOrDefault(Other => Other.Username == Each.Account);
                    ControlledAccount Owner = All.FirstOrDefault(Other => Other.Username == Each.Owner);

                    if (Target == null || Owner == null || Target == Owner || !Target.Shared || !Owner.CanUseOthers || Target.LockedBy != null) continue;
                    if (Each.Expires is DateTime Expires && Expires <= Now) continue;

                    Target.LockedBy = Owner.Username;
                    Target.LockedSince = Each.Since;
                    Target.LockExpires = Each.Expires;
                    Target.LockOwnerSeen = Each.OwnerSeen; // an owner that never connected still does not have to

                    // The owner counts as away from now. Hive.lua tries to connect again every 12 seconds, so however short
                    // the grace period is set, a restored lock gets at least half a minute.
                    Target.LockOwnerGone = Now.AddSeconds(Math.Max(0, RestoreGraceSeconds - LockGraceSeconds));

                    Restored++;
                }

                SaveLocks();
            }

            if (Restored > 0) Note($"Picked up {Restored} lock{(Restored == 1 ? "" : "s")} from last time. Each owner has {Math.Max(RestoreGraceSeconds, LockGraceSeconds)} s to connect again.");
        }

        #endregion

        #region Locks

        // Call inside HiveLock.
        private static void Clear(ControlledAccount Target)
        {
            Target.LockedBy = null;
            Target.LockedSince = null;
            Target.LockExpires = null;
            Target.LockOwnerGone = null;
            Target.LockOwnerSeen = false;
            Target.AwaitingJoin = null;
            Target.RetriesLeft = 0;
            Target.Ready = false;
        }

        /// <summary>
        /// Gives <paramref name="Owner"/> the lock on a shared account nobody holds that matches <paramref name="Query"/>
        /// (any shared account when it is empty), connected or not as <paramref name="Online"/> asks. Returns null when it
        /// worked, otherwise why not. Claiming an account you already hold by its name works and renews its time limit.
        /// </summary>
        public static string Claim(ControlledAccount Owner, HiveQuery Query, bool? Online, double Seconds, bool PreferOffline, out ControlledAccount Got) =>
            Claim(Owner, Query, Online, Seconds, PreferOffline, out Got, out _);

        /// <summary><paramref name="Busy"/>: it failed only because the accounts that fit are in use, so waiting in line can help.</summary>
        public static string Claim(ControlledAccount Owner, HiveQuery Query, bool? Online, double Seconds, bool PreferOffline, out ControlledAccount Got, out bool Busy, bool Follow = false)
        {
            Got = null;
            Busy = false;

            ControlledAccount[] All = TeamAccounts();

            lock (HiveLock)
            {
                List<ControlledAccount> Matching = All.Where(Each => Each != Owner && Each.Shared && Query.Matches(Each) && (Online == null || Each.IsOnline == Online)).ToList();

                if (Matching.Count == 0)
                    return Query.Names(Owner) ? "An account cannot claim itself."
                        : Query.IsEmpty ? "No shared account is free."
                        : $"No shared account matches {Query}.";

                Busy = true; // from here on there are accounts that fit; they are only not available right now

                DateTime Now = DateTime.Now;

                // For a launch (PreferOffline), one that just failed to launch is left alone for a while, so one broken
                // account does not fail everybody waiting in line one after the other
                IEnumerable<ControlledAccount> Free = Matching.Where(Each => Each.LockedBy == null && Each.IsReachable && !Each.Closing && !Each.Launching && !(PreferOffline && (Now - Each.LaunchFailed).TotalSeconds < LaunchRetrySeconds));

                if (PreferOffline) Free = Free.OrderBy(Each => Each.IsOnline); // one that is not in a game yet, when there is one

                // One that Roblox did not let follow this owner (not a friend, say) goes last, or it would be picked and refused every time
                if (Follow) Free = Free.OrderBy(Each => Each.FollowRefusedBy == Owner.Username ? Each.FollowRefusedAt : DateTime.MinValue);

                ControlledAccount Target = Free.FirstOrDefault();

                // Asked for by name and already yours: the same lock, with a fresh time limit
                if (Target == null && Query.ByName) Target = Matching.FirstOrDefault(Each => Each.LockedBy == Owner.Username);

                if (Target == null)
                {
                    ControlledAccount Only = Matching.Count == 1 ? Matching[0] : null;

                    return Query.IsEmpty ? "No shared account is free."
                        : Only == null ? $"Every shared account that matches {Query} is in use."
                        : Only.LockedBy != null ? $"{Only.Username} is in use by {Only.LockedBy}."
                        : !Only.IsReachable ? $"{Only.Username} is on {Only.Elsewhere.Name}, which is not connected right now."
                        : Only.Closing || Only.Launching ? $"{Only.Username} was just freed and its Roblox is still closing."
                        : $"{Only.Username} failed to launch or join a moment ago; it can be launched again in {Math.Max(1, (int)Math.Ceiling(LaunchRetrySeconds - (Now - Only.LaunchFailed).TotalSeconds))} s.";
                }

                Busy = false;

                bool Renewed = Target.LockedBy == Owner.Username;

                Target.LockExpires = Seconds > 0 ? Now.AddSeconds(Math.Min(Seconds, MaxLockSeconds)) : (DateTime?)null;
                Target.LockOwnerGone = null;
                Target.LockOwnerSeen |= Owner.IsOnline;

                if (!Renewed)
                {
                    Target.LockedBy = Owner.Username;
                    Target.LockedSince = Now;
                    Target.LockOwnerSeen = Owner.IsOnline;
                    Target.AwaitingJoin = null;
                    Target.RetriesLeft = 0;

                    Note($"{Owner.Username} locked {Target.Username}.");
                    Target.SendEvent("Claimed", new Dictionary<string, object> { ["By"] = Owner.Username });
                }

                SaveLocks();

                Got = Target;
            }

            Touch();

            return null;
        }

        /// <summary>Frees the named account if <paramref name="Owner"/> holds it, or everything it holds when no name is given.</summary>
        public static List<ControlledAccount> ReleaseHeldBy(ControlledAccount Owner, string Name)
        {
            ControlledAccount[] All = TeamAccounts();

            List<ControlledAccount> Freed = new List<ControlledAccount>();

            lock (HiveLock)
                foreach (ControlledAccount Each in All)
                    if (Each.LockedBy == Owner.Username && (string.IsNullOrEmpty(Name) || string.Equals(Each.Username, Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        Free(Each, "released", false);
                        Freed.Add(Each);
                    }

            return Freed;
        }

        /// <summary>Frees locks from Account Control itself (the user's "Release lock"). The owners are told they lost them.</summary>
        public static void ForceRelease(IEnumerable<ControlledAccount> Targets)
        {
            lock (HiveLock)
                foreach (ControlledAccount Each in Targets.ToList())
                    if (Each.LockedBy != null)
                        Free(Each, "released in Account Control", true);
        }

        // Call inside HiveLock. TellOwner: the owner did not ask for this, so it hears that it lost the account.
        private static void Free(ControlledAccount Target, string Reason, bool TellOwner)
        {
            string OwnerName = Target.LockedBy;

            if (OwnerName == null) return;

            Clear(Target);
            SaveLocks();

            Note($"{Target.Username} is free again ({OwnerName}: {Reason}).");

            Target.SendEvent("Released", new Dictionary<string, object> { ["By"] = OwnerName, ["Reason"] = Reason });

            if (TellOwner) FindInTeam(OwnerName)?.SendEvent("LockLost", new Dictionary<string, object> { ["Account"] = Target.Username, ["Reason"] = Reason });

            // A freed account does not stay in the game: its Roblox is closed, however the lock ended. Off this thread, since
            // looking through the running Roblox clients takes a moment. Until that is done nobody gets the account, or
            // closing it could hit the Roblox its next owner launches.
            Target.Closing = true;

            Task.Run(CloseFreed);

            async Task CloseFreed()
            {
                try
                {
                    int Closed = await CloseClientFully(Target);

                    if (Closed > 0) Program.Logger.Info($"Account Control: closed {Target.Username}'s Roblox because it was freed ({Reason})");
                }
                catch (Exception x) { Program.Logger.Error($"Account Control: could not close {Target.Username}'s Roblox after it was freed: {x}"); }
                finally
                {
                    lock (HiveLock)
                    {
                        Target.Closing = false;

                        ServeLine(); // whoever has waited longest for an account like this one gets it now
                    }

                    Touch();
                }
            }

            Touch();
        }

        // Frees locks that ran out, whose owner stayed away, whose account never joined, or that the switches no longer allow.
        private static void SweepLocks()
        {
            if (!Running) return;

            try
            {
                SweepQuestions();

                ControlledAccount[] All = TeamAccounts();

                SweepJobs(All);
                SampleStats(Everyone()); // the figures of an account stay on its own PC
                Rules.Sweep(Everyone());
                SweepBarriers();
                SweepTurns();
                ScriptSettings.Sweep();

                DateTime Now = DateTime.Now;
                int Grace = LockGraceSeconds, JoinTimeout = JoinTimeoutSeconds;

                lock (HiveLock)
                {
                    // After the PC slept or the app stalled, every client looks silent and every time limit looks passed,
                    // though nothing went wrong. That sweep judges nobody: the pings are back by the next one. The time
                    // the clocks missed is given back to the accounts that were waiting to join.
                    TimeSpan Gap = Now - LastSweep;

                    LastSweep = Now;

                    if (Gap.TotalSeconds > 10 && Gap.TotalDays < 3650)
                    {
                        foreach (ControlledAccount Each in All)
                        {
                            if (Each.AwaitingJoin is DateTime Asked) Each.AwaitingJoin = Asked + Gap;
                            if (Each.LockOwnerGone is DateTime Gone) Each.LockOwnerGone = Gone + Gap;
                        }

                        return;
                    }

                    foreach (ControlledAccount Each in All)
                    {
                        if (Each.LockedBy == null) continue;

                        ControlledAccount Owner = All.FirstOrDefault(Other => Other.Username == Each.LockedBy);

                        if (Owner == null || !Owner.CanUseOthers) Free(Each, "its owner may no longer use other accounts", true);
                        else if (!Each.Shared) Free(Each, "it is no longer shared", true);
                        else if (Each.LockExpires is DateTime Expires && Expires <= Now) Free(Each, "its time ran out", true);
                        else if (JoinTimeout > 0 && !Each.Launching && Each.AwaitingJoin is DateTime Launched && (Now - Launched).TotalSeconds >= JoinTimeout)
                        {
                            // Roblox was started but the account never connected (crashed while loading, a full server, stuck, or its
                            // executor did not run Hive.lua). While retries are left it is launched again; otherwise freeing it
                            // closes that Roblox and hands the account to the next in line.
                            Each.AwaitingJoin = null;

                            if (Each.RetriesLeft > 0 && Each.LaunchPlace > 0)
                            {
                                Each.RetriesLeft--;

                                Relaunch(Owner, Each, "it never joined");
                            }
                            else
                            {
                                Each.LaunchFailed = Now; // not straight back out for another launch
                                Free(Each, "it never joined", true);
                            }
                        }
                        else if (IsAlive(Owner, Now)) { Each.LockOwnerGone = null; Each.LockOwnerSeen = true; }
                        else if (!Each.LockOwnerSeen) continue;
                        else if (Each.LockOwnerGone == null) Each.LockOwnerGone = Now;
                        else if ((Now - Each.LockOwnerGone.Value).TotalSeconds >= Grace) Free(Each, Owner.IsOnline ? "its owner stopped responding" : "its owner disconnected", Owner.IsOnline);
                    }

                    // Also here, not only when an account is freed: an account can become available by being shared, by joining
                    // or leaving a game, or because its owner may launch again
                    ServeLine(true);
                }
            }
            catch (Exception x) { Program.Logger.Error($"Account Control: checking locks failed: {x}"); }
        }

        /// <summary>Removed accounts lose their locks, and the accounts they held are freed, straight away.</summary>
        private static void DropLocksOf(IEnumerable<ControlledAccount> Removed)
        {
            ControlledAccount[] All = TeamAccounts();

            lock (HiveLock)
            {
                foreach (ControlledAccount Gone in Removed)
                {
                    // Freed like any other: its owner hears it, and its Roblox is closed
                    if (Gone.LockedBy != null) Free(Gone, "it was removed from Account Control", true);

                    foreach (HiveRequest Request in Line.Where(Each => Each.Owner == Gone).ToList())
                    {
                        Line.Remove(Request);
                        Request.Reply(false, "This account was removed from Account Control.", new Dictionary<string, object> { ["Left"] = true });
                    }

                    foreach (ControlledAccount Each in All)
                        if (Each.LockedBy == Gone.Username)
                            Free(Each, "its owner was removed from Account Control", false);
                }

                SaveLocks();
            }

            Touch();
        }

        /// <summary>The account's client connected: it is not waiting to join any more.</summary>
        internal static void Joined(ControlledAccount Account)
        {
            lock (HiveLock)
            {
                Account.AwaitingJoin = null;
                Account.LastJoined = DateTime.Now;
            }

            TellOwner(Account, "AccountConnected");
            Touch();
        }

        /// <summary>The account's client went away: it is not ready any more, and no script of it is waiting in line.</summary>
        internal static void Left(ControlledAccount Account)
        {
            lock (HiveLock) Account.Ready = false;

            LeaveLine(Account, null, null, false);
            TellOwner(Account, "AccountDisconnected");
            Touch();
        }

        /// <summary>An account says whether it is set up and ready to work; whoever holds it hears about it.</summary>
        internal static void SetReady(ControlledAccount Account, bool Ready)
        {
            lock (HiveLock)
            {
                if (Account.Ready == Ready) return;

                Account.Ready = Ready;
            }

            if (Ready)
            {
                Note($"{Account.Username} is ready.");

                if (Account.Elsewhere == null) AppScripts.Happened("OnReady", Account);
            }

            TellOwner(Account, "AccountReady", new Dictionary<string, object> { ["Ready"] = Ready });
            Touch();
        }

        /// <summary>Something happened to a locked account: its owner hears about it.</summary>
        internal static void TellOwner(ControlledAccount Target, string Event, Dictionary<string, object> More = null)
        {
            string OwnerName = Target.LockedBy;

            if (OwnerName == null) return;

            Dictionary<string, object> Details = More ?? new Dictionary<string, object>();

            Details["Account"] = Target.Username;
            Details["JobId"] = Target.InGameJobId ?? "";

            FindInTeam(OwnerName)?.SendEvent(Event, Details);
        }

        #endregion

        #region Launching

        // When each account asked for a launch in the last minute. Guarded by HiveLock.
        private static readonly Dictionary<string, Queue<DateTime>> LaunchTimes = new Dictionary<string, Queue<DateTime>>();

        /// <summary>How many seconds this account must wait before it may launch another account (0: it may now).</summary>
        public static int LaunchWait(ControlledAccount Owner)
        {
            int Limit = LaunchesPerMinute;

            if (Limit <= 0) return 0;

            lock (HiveLock)
            {
                if (!LaunchTimes.TryGetValue(Owner.Username, out Queue<DateTime> Times)) return 0;

                DateTime Now = DateTime.Now;

                while (Times.Count > 0 && (Now - Times.Peek()).TotalSeconds >= 60) Times.Dequeue();

                return Times.Count < Limit ? 0 : Math.Max(1, (int)Math.Ceiling(60 - (Now - Times.Peek()).TotalSeconds));
            }
        }

        internal const string TooManyLaunches = "Too many launches in the last minute";

        internal static string TooFast(int Seconds) => $"{TooManyLaunches} (the limit is {LaunchesPerMinute}, in Account Control's Settings tab). Try again in {Seconds} s.";

        // Call inside HiveLock.
        private static void CountLaunch(ControlledAccount Owner)
        {
            if (!LaunchTimes.TryGetValue(Owner.Username, out Queue<DateTime> Times)) LaunchTimes[Owner.Username] = Times = new Queue<DateTime>();

            Times.Enqueue(DateTime.Now);

            while (Times.Count > 240) Times.Dequeue();
        }

        // Takes the latest launch back: Roblox was not started after all. Call inside HiveLock.
        private static void UncountLaunch(ControlledAccount Owner)
        {
            if (LaunchTimes.TryGetValue(Owner.Username, out Queue<DateTime> Times) && Times.Count > 0)
                LaunchTimes[Owner.Username] = new Queue<DateTime>(Times.Take(Times.Count - 1));
        }

        /// <summary>
        /// Launches an account <paramref name="Owner"/> holds, trying again up to <paramref name="Retries"/> times when it
        /// fails. When it still fails the account is freed again, unless <paramref name="FreeOnFailure"/> is false. When
        /// it works, the account has <see cref="JoinTimeoutSeconds"/> to connect. Returns the error, or null.
        /// The launch is counted and marked as under way before this returns, so two launches of one account never run side by side.
        /// </summary>
        public static Task<string> LaunchClaimed(ControlledAccount Owner, ControlledAccount Target, long PlaceId, string JobId, bool FreeOnFailure = true, int Retries = 0, bool Follow = false)
        {
            lock (HiveLock)
            {
                if (!Running) return Task.FromResult("Account Control was stopped");
                if (Target.LockedBy != Owner.Username) return Task.FromResult($"You do not hold {Target.Username} any more.");
                if (Target.Launching) return Task.FromResult($"{Target.Username} is already being launched.");

                // Looked at here too, where the launch is counted: several asked for at the same moment all pass an earlier look
                if (LaunchWait(Owner) is int TooSoon && TooSoon > 0) return Task.FromResult(TooFast(TooSoon));

                Target.Launching = true;
                Target.LaunchPlace = PlaceId;
                Target.LaunchJob = JobId ?? string.Empty;
                Target.LaunchFollow = Follow;
                Target.RetriesLeft = Math.Max(0, Math.Min(MaxRetries, Retries));
                Target.AwaitingJoin = null;

                CountLaunch(Owner);
            }

            return Task.Run(() => RunLaunch(Owner, Target, FreeOnFailure));
        }

        // The account never joined and has retries left: close what is left of its Roblox and launch it again. Call inside
        // HiveLock, with the retry already taken off.
        private static void Relaunch(ControlledAccount Owner, ControlledAccount Target, string Reason)
        {
            Target.Launching = true;

            CountLaunch(Owner);

            Note($"{Target.Username} is launched again for {Owner.Username} ({Reason}; {Target.RetriesLeft} more tr{(Target.RetriesLeft == 1 ? "y" : "ies")} left).");
            Owner.SendEvent("Relaunching", new Dictionary<string, object> { ["Account"] = Target.Username, ["Reason"] = Reason, ["RetriesLeft"] = Target.RetriesLeft });

            Task.Run(TryAgain);

            async Task TryAgain()
            {
                try
                {
                    await CloseClientFully(Target);

                    await RunLaunch(Owner, Target, true);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: launching {Target.Username} again failed: {x}");

                    lock (HiveLock)
                    {
                        Target.Launching = false;
                        ServeLine();
                    }
                }
            }
        }

        // The caller has set Target.Launching and counted the first launch. Launching is cleared on every way out, also
        // when something unexpected throws: an account left marked as launching could never be claimed or launched again.
        private static async Task<string> RunLaunch(ControlledAccount Owner, ControlledAccount Target, bool FreeOnFailure)
        {
            try { return await RunLaunchSteps(Owner, Target, FreeOnFailure); }
            catch (Exception x)
            {
                Program.Logger.Error($"Account Control: launching {Target.Username} for {Owner.Username} failed unexpectedly: {x}");

                lock (HiveLock)
                {
                    Target.Launching = false;
                    ServeLine();
                }

                Touch();

                return $"{Target.Username}: {x.Message}";
            }
        }

        private static async Task<string> RunLaunchSteps(ControlledAccount Owner, ControlledAccount Target, bool FreeOnFailure)
        {
            DateTime Begun = DateTime.UtcNow;
            bool Counted = true;

            Target.Listing.LaunchedByUserAt = Begun;

            while (true)
            {
                long Place;
                string Job;
                bool Follow;

                lock (HiveLock)
                {
                    if (Target.LockedBy != Owner.Username)
                    {
                        Target.Launching = false;
                        ServeLine();

                        return $"{Target.Username} was freed before it could be launched.";
                    }

                    Place = Target.LaunchPlace;
                    Job = Target.LaunchJob;
                    Follow = Target.LaunchFollow;

                    if (!Counted) CountLaunch(Owner);

                    Counted = false;
                }

                Note($"{Owner.Username} is launching {Target.Username} {(Follow ? "to follow it into its game" : $"into {Place}{(string.IsNullOrEmpty(Job) ? "" : " (" + Job + ")")}")}.");
                Touch();

                DateTime Started = DateTime.Now;
                string Result;
                bool Refused = false, JoinsOff = false; // following only: Roblox says it would not work, so Roblox is not started

                try
                {
                    (Result, Refused, JoinsOff) = AccountManager.WhyStopped(Begun) is string Stopped ? (Stopped, false, false) : Target.Elsewhere != null
                        ? await Target.Elsewhere.Launch(Target, Place, Job ?? string.Empty, Follow ? Owner.Listing : null)
                        : await StartRoblox(Target.Listing, Place, Job ?? string.Empty, Follow ? Owner.Listing : null, Begun);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: launching {Target.Username} for {Owner.Username} failed: {x}");
                    Result = x.Message;
                }

                if (Result != "Success" && AccountManager.Panicked(Begun)) return StoppedLaunch(Target);

                bool Stray = false, Retry = false;
                bool ClosedAll = Result != "Success" && AccountManager.WhyStopped(Begun) != null; // the user closed all Roblox since: not tried again, and nothing is wrong with the account
                int Left = 0;

                lock (HiveLock)
                {
                    if (Refused)
                    {
                        UncountLaunch(Owner);

                        if (!JoinsOff)
                        {
                            Target.FollowRefusedBy = Owner.Username;
                            Target.FollowRefusedAt = DateTime.Now;
                        }
                    }

                    if (Target.LockedBy != Owner.Username)
                    {
                        // Freed while the launch was under way, so the Roblox that launch started belongs to nobody.
                        // Launching stays set until it is closed, so the next owner cannot get the account before that.
                        Stray = true;
                    }
                    else if (Result == "Success")
                    {
                        Target.Launching = false;
                        Target.LastSign = DateTime.Now; // gives auto relaunch its usual wait before it looks at this account

                        // From now on it has to connect in time, unless it already did while the launch was finishing. Counted
                        // from here, after the launch, so waiting behind other launches does not use the time up.
                        if (Target.LastJoined < Started) Target.AwaitingJoin = DateTime.Now;
                    }
                    else if (Target.RetriesLeft > 0 && !JoinsOff && !ClosedAll) // a setting does not change by itself: trying again is no use
                    {
                        Target.RetriesLeft--;
                        Left = Target.RetriesLeft;
                        Retry = true;
                    }
                    else
                    {
                        Target.Launching = false;

                        if (!Refused && !ClosedAll) Target.LaunchFailed = DateTime.Now; // refused: nothing is wrong with this account, it may be summoned the usual way at once

                        if (FreeOnFailure) Free(Target, Refused ? $"it could not be launched: {FirstLine(Result)}" : "it could not be launched", true);
                    }
                }

                Touch();

                if (Stray)
                {
                    // Not when Account Control was stopped in the middle: then the lock was not given up (it is still in the
                    // file for the next start), and the Roblox that was just started is left running
                    if (Running)
                        try { await CloseClientFully(Target); }
                        catch (Exception x) { Program.Logger.Error($"Account Control: could not close {Target.Username}'s Roblox: {x.Message}"); }

                    lock (HiveLock)
                    {
                        Target.Launching = false;
                        ServeLine();
                    }

                    Touch();

                    return $"{Target.Username} was freed while it was being launched.";
                }

                if (Result == "Success") return null;
                if (!Retry) return $"{Target.Username}: {Result}";

                Note($"Launching {Target.Username} failed ({FirstLine(Result)}); trying again in {RetryDelayMs / 1000} s, {Left} more tr{(Left == 1 ? "y" : "ies")} left.");
                Owner.SendEvent("Relaunching", new Dictionary<string, object> { ["Account"] = Target.Username, ["Reason"] = Result, ["RetriesLeft"] = Left });

                await Task.Delay(RetryDelayMs);

                if (AccountManager.Panicked(Begun)) return StoppedLaunch(Target);
            }
        }

        // Into a place and server, or after its leader when there is one
        private static async Task<(string Result, bool Refused, bool JoinsOff)> StartRoblox(Account Who, long Place, string Job, Account Leader, DateTime Begun)
        {
            if (Leader == null) return (await Launcher(Who, Place, Job, false), false, false);

            (string Reason, bool JoinsOff) = await FollowCheck(Leader, Who);

            // The launch below only looks at what was stopped from its own start on, and asking took a moment
            if (AccountManager.WhyStopped(Begun) is string Stopped) return (Stopped, false, false);

            return Reason != null ? (Reason, true, JoinsOff) : (await Launcher(Who, Leader.RobloxId, string.Empty, true), false, false);
        }

        /// <summary>The main PC of the team wants this account of ours launched, for one that holds its lock there.</summary>
        internal static async Task<(string Result, bool Refused, bool JoinsOff)> LaunchForTeam(ControlledAccount Target, long Place, string Job, TeamAccount Leader)
        {
            DateTime Begun = DateTime.UtcNow;

            if (Target.Listing == null) return ($"{Target.Username} is not in the account list.", false, false);

            Target.Listing.LaunchedByUserAt = Begun;

            Note($"The team is launching {Target.Username} {(Leader != null ? $"to follow {Leader.Name} into its game" : $"into {Place}")}.");

            Account Follow = Leader == null ? null : (Find(Leader.Name) is { InHive: true } Ours ? Ours.Listing : null) ?? Account.OnAnotherPc(Leader.Name, Leader.RobloxId, Leader.Group, Leader.Alias, Leader.Description);

            (string Result, bool Refused, bool JoinsOff) = await StartRoblox(Target.Listing, Place, Job ?? string.Empty, Follow, Begun);

            if (Result == "Success") Target.LastSign = DateTime.Now; // gives auto relaunch its usual wait before it looks at this account
            else Note($"Launching {Target.Username} for the team failed: {FirstLine(Result)}");

            return (Result, Refused, JoinsOff);
        }

        /// <summary>An account of another PC was freed while that PC was away: its Roblox is closed now, and nobody gets it before that is done.</summary>
        internal static void CloseLeftOpen(ControlledAccount Target)
        {
            lock (HiveLock)
            {
                if (Target.LockedBy != null || Target.Closing || Target.Launching) return;

                Target.Closing = true;
            }

            Task.Run(CloseIt);

            async Task CloseIt()
            {
                try { await CloseClientFully(Target); }
                finally
                {
                    lock (HiveLock)
                    {
                        Target.Closing = false;
                        ServeLine();
                    }

                    Touch();
                }
            }
        }

        /// <summary>This PC joined the team of another one, which keeps the locks from now on. The ones here end; nobody's Roblox is closed.</summary>
        internal static void LetGoOfLocks()
        {
            lock (HiveLock)
            {
                foreach (ControlledAccount Each in Everyone()) if (Each.LockedBy != null) Clear(Each);
                foreach (HiveRequest Request in Line) Request.Reply(false, "This PC joined the team of another one.", null);

                Line.Clear();
                SaveLocks();
            }

            Touch();
        }

        /// <summary>Accounts of another PC are not part of the team any more.</summary>
        internal static void Forget(List<ControlledAccount> Gone)
        {
            if (Gone.Count == 0) return;

            DropLocksOf(Gone);

            foreach (ControlledAccount Each in Gone) Each.Kick();
        }

        /// <summary>Ends every client's connection. Hive.lua connects again by itself, and starts over with whatever it asked for here.</summary>
        internal static void ReconnectClients()
        {
            foreach (HiveConnection Each in ContextList.Keys) Each.Close();
        }

        /// <summary>
        /// Whether an account can follow its owner into the owner's game. Reason is null when it can, or when Roblox could not
        /// be asked (then it is simply tried). JoinsOff: the owner's own setting lets nobody join it.
        /// </summary>
        private static readonly Func<Account, Account, Task<(string Reason, bool JoinsOff)>> FollowCheck =
#if DEBUG
            FakeFollowCheck() ??
#endif
            AskToFollow;

        private static async Task<(string Reason, bool JoinsOff)> AskToFollow(Account Owner, Account Follower)
        {
            if (Follower.NeedsLogin) return (null, false); // the launch itself says so

            var (Joinable, Why) = await Whereabouts.CanFollow(Owner.RobloxId, Follower);

            if (Joinable == true) return (null, false);

            JoinPrivacy.State Setting = null;

            if (!Owner.NeedsLogin)
                try { Setting = await Task.Run(() => JoinPrivacy.Read(Owner)); }
                catch (Exception x) { Program.Logger.Error($"Could not read who can join {Owner.Username}: {x.Message}"); }

            return FollowProblem(Owner.Username, Follower.Username, Joinable, Why, Setting?.Join ?? -1);
        }

        /// <summary>What to tell the script when following would not work. Setting is the owner's place in <see cref="JoinPrivacy.Choices"/>, or -1 when not known.</summary>
        internal static (string Reason, bool JoinsOff) FollowProblem(string Owner, string Follower, bool? Joinable, string Why, int Setting)
        {
            if (Joinable == true) return (null, false);

            string Label = Setting >= 0 ? JoinPrivacy.Choices[Setting].Label : null;

            if (Label != null && JoinPrivacy.Choices[Setting].Join == "NoOne")
                return ($"{Owner}'s joins are off (who can join it is set to \"{Label}\"), so it cannot be followed. Turn them on, or summon without Follow.", true);

            if (Joinable == null) return (null, false);

            return ($"Roblox does not let {Follower} follow {Owner}: {Why}{(Setting > 0 ? $" Who can join {Owner} is set to \"{Label}\"." : "")}", false);
        }

#if DEBUG
        // With RAM_TEST_FAKE_LAUNCH=joinsoff nobody can be followed, =nofollow Roblox refuses for another reason; otherwise everybody can.
        private static Func<Account, Account, Task<(string Reason, bool JoinsOff)>> FakeFollowCheck()
        {
            string Mode = Environment.GetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH");

            if (string.IsNullOrEmpty(Mode)) return null;

            return (Owner, Follower) => Task.FromResult(
                Mode == "joinsoff" ? FollowProblem(Owner.Username, Follower.Username, false, "Test refusal.", JoinPrivacy.Choices.Length - 1)
                : Mode == "nofollow" ? FollowProblem(Owner.Username, Follower.Username, false, "Test refusal.", 3)
                : FollowProblem(Owner.Username, Follower.Username, true, null, 0));
        }
#endif

        // The panic stop was used while a launch waited or failed: nothing is tried again. The lock is not given up (it is still in the file for the next start).
        private static string StoppedLaunch(ControlledAccount Target)
        {
            lock (HiveLock) Target.Launching = false;

            Touch();

            return $"{Target.Username} was not launched: the panic stop was used.";
        }

        private static string FirstLine(string Text)
        {
            Text ??= string.Empty;

            int Break = Text.IndexOf('\n');

            return Break >= 0 ? Text.Substring(0, Break).Trim() : Text;
        }

        /// <summary>Closes the Roblox of an account <paramref name="Owner"/> holds. Returns how many were closed, or -1 when it does not hold it.</summary>
        public static int CloseHeld(ControlledAccount Owner, ControlledAccount Target)
        {
            lock (HiveLock)
            {
                if (Target.LockedBy != Owner.Username) return -1;

                Target.AwaitingJoin = null; // closed on purpose, so it is not "never joined"
                Target.RetriesLeft = 0;
            }

            Note($"{Owner.Username} closed {Target.Username}'s Roblox.");

            return CloseClientFully(Target).GetAwaiter().GetResult(); // called off the connection's thread, so waiting here holds nothing up
        }

        /// <summary>Closes the Roblox client(s) that were launched for this account. Returns how many were closed.</summary>
        public static int CloseClient(ControlledAccount Target) => CloseClient(Target.Listing);

        /// <summary>Closes the Roblox client(s) that were launched for this account. Returns how many were closed.</summary>
        public static int CloseClient(Account Target)
        {
            string Tracker = Target?.TrackerId;
            int Closed = 0;

            if (string.IsNullOrEmpty(Tracker)) return 0;

            Target.StartedOrClosedAt = DateTime.UtcNow; // also when it crashed and is about to rejoin

            // The game itself, and the launcher that starts it: both carry the launch id of the account they were started for
            foreach (Process Client in RobloxClients.Open(RobloxClients.ClientAndLauncherNames))
                try
                {
                    if (RobloxBackground.TrackerOf(Client.Id, Client.GetCommandLine()) != Tracker) continue;

                    RobloxBackground.CloseClient(Client); // kills it, or ends the game of Roblox's background process (see there)
                    Closed++;
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { } // already closing, or not ours to read

            return Closed;
        }

        /// <summary>
        /// <see cref="CloseClient"/>, then once more a moment later. A Roblox that was only just started may not exist yet,
        /// or still be its launcher, the first time; the account is only handed on after the second look.
        /// </summary>
        public static async Task<int> CloseClientFully(ControlledAccount Target)
        {
            if (Target.Elsewhere != null) return await Target.Elsewhere.Close(Target);

            int Closed = CloseClient(Target);

            await Task.Delay(1500);

            return Closed + CloseClient(Target);
        }

        // For the rules of the Stats tab. Launching is set meanwhile, so no other rule, Auto Relaunch or account launches it as well
        private static bool Reserve(ControlledAccount Target, out string Holder)
        {
            lock (HiveLock)
            {
                Holder = Target.LockedBy;

                if (Target.Launching || Target.Closing) return false;

                return Target.Launching = true;
            }
        }

        private static void Unreserve(ControlledAccount Target)
        {
            lock (HiveLock)
            {
                Target.Launching = false;
                ServeLine();
            }

            Touch();
        }

        /// <summary>Closes an account's Roblox on purpose, so its Auto Relaunch leaves it closed. False when there was none to close.</summary>
        internal static async Task<bool> CloseAlone(ControlledAccount Target)
        {
            if (!Reserve(Target, out _)) return true; // it is being launched or closed already

            Account Owner = Target.Listing;

            try
            {
                if (Owner != null) Owner.ClosedBySchedule = true;

                if (await CloseClientFully(Target) > 0) return true;

                if (Owner != null) Owner.ClosedBySchedule = false;

                return false;
            }
            finally { Unreserve(Target); }
        }

        /// <summary>Closes an account's Roblox and launches it again. Returns "Success" or why not.</summary>
        internal static async Task<string> LaunchAlone(ControlledAccount Target, Func<Task<string>> Launch)
        {
            if (!Reserve(Target, out string Holder)) return "it is being launched or closed already";

            try
            {
                await CloseClientFully(Target);

                if (!Running) return "Account Control was stopped";
                if (Target.LockedBy != Holder) return "it was freed meanwhile"; // and stays closed

                string Result = await Launch();

                if (Running && Target.LockedBy != Holder)
                {
                    await CloseClientFully(Target);

                    return "it was freed meanwhile";
                }

                return Result;
            }
            finally { Unreserve(Target); }
        }

        #endregion

        #region Waiting in line

        // Requests that found every fitting account in use and chose to wait, oldest first. Guarded by HiveLock.
        private static readonly List<HiveRequest> Line = new List<HiveRequest>();

        private const int MaxLine = 1000, MaxLineEach = 50;
        private const int ClosingWaitSeconds = 5;

        // Whether a shared account that fits is free except that its Roblox is still being closed. Call inside HiveLock.
        private static bool ClosingFor(ControlledAccount Owner, HiveQuery Query) =>
            TeamAccounts().Any(Each => Each != Owner && Each.Shared && (Each.Closing || Each.Launching) && Each.LockedBy == null && Query.Matches(Each));

        /// <summary>
        /// <see cref="Claim(ControlledAccount, HiveQuery, bool?, double, bool, out ControlledAccount)"/> for a caller that cannot
        /// wait in line (the Web API): it only waits out the moment in which a just-freed account's Roblox is being closed.
        /// <paramref name="Launch"/>, if given, is called for the account it got, unless too many were launched in the last minute.
        /// </summary>
        public static string ClaimSoon(ControlledAccount Owner, HiveQuery Query, bool? Online, double Seconds, bool PreferOffline, out ControlledAccount Got, Func<ControlledAccount, Task<string>> Launch = null)
        {
            for (int Tries = 0; ; Tries++)
            {
                bool Closing;
                string Error;

                lock (HiveLock)
                {
                    ServeLine(); // the scripts already waiting in line go first

                    Got = null;

                    // With the launch in the same step: of several asked for at once, only as many as are allowed lock an account
                    if (Launch != null && LaunchWait(Owner) is int TooSoon && TooSoon > 0) return TooFast(TooSoon);

                    Error = Claim(Owner, Query, Online, Seconds, PreferOffline, out Got, out bool Busy);

                    if (Error == null && Launch != null)
                        Launch(Got).ContinueWith(Done => Program.Logger.Error($"Account Control: a launch for {Owner.Username} failed: {Done.Exception}"), TaskContinuationOptions.OnlyOnFaulted);

                    Closing = Error != null && Busy && ClosingFor(Owner, Query);
                }

                if (!Closing || Tries >= ClosingWaitSeconds * 5) return Error;

                System.Threading.Thread.Sleep(200);
            }
        }

        /// <summary>
        /// Locks (and for a Summon launches) an account for the request now if one is free. If the ones that fit are all in
        /// use and the request wants to wait, it joins the line and is answered when its turn comes, it gives up, or it leaves.
        /// </summary>
        internal static void Ask(HiveRequest Request)
        {
            lock (HiveLock)
            {
                if (!Running) { Request.Reply(false, "Account Control was stopped", null); return; }

                // Whoever is already waiting goes first: an account can become available without being freed (it was just
                // shared, its cooldown ended), and a newcomer must not get in ahead of the line for it
                ServeLine();

                // A launch the account may not start yet (too many in the last minute) waits in line for that too, if it is willing to wait
                int TooSoon = Request.Launch ? LaunchWait(Request.Owner) : 0;

                ControlledAccount Got = null;
                bool Busy = TooSoon > 0;
                string Error = TooSoon > 0 ? TooFast(TooSoon) : Claim(Request.Owner, Request.Query, Request.Online, Request.Seconds, Request.Launch, out Got, out Busy, Request.Follow);

                if (Error == null) { Grant(Request, Got); return; }

                // Not willing to wait, but an account that fits was freed a moment ago and its Roblox is still being closed:
                // that is over within seconds, so the request quietly waits for it instead of failing
                bool Briefly = Request.WaitSeconds == null && TooSoon == 0 && Busy && ClosingFor(Request.Owner, Request.Query);

                if (Briefly)
                {
                    Request.WaitSeconds = ClosingWaitSeconds;
                    Request.Briefly = true;
                }

                if (!Busy || Request.WaitSeconds == null || string.IsNullOrEmpty(Request.Ticket))
                {
                    Request.Reply(false, Error, TooSoon > 0 ? new Dictionary<string, object> { ["RetryIn"] = TooSoon } : null);
                    return;
                }

                // Waiting for accounts that can never fit would never end
                if (TooSoon > 0 && !TeamAccounts().Any(Each => Each != Request.Owner && Each.Shared && Request.Query.Matches(Each)))
                {
                    Request.Reply(false, Request.Query.IsEmpty ? "No shared account is free." : $"No shared account matches {Request.Query}.", null);
                    return;
                }

                if (Line.Count >= MaxLine || Line.Count(Each => Each.Owner == Request.Owner) >= MaxLineEach) { Request.Reply(false, "The waiting line is full.", null); return; }

                if (Request.WaitSeconds > 0) Request.GiveUpAt = DateTime.Now.AddSeconds(Request.WaitSeconds.Value);

                Line.Add(Request);

                if (!Briefly)
                {
                    Note($"{Request.Owner.Username} is waiting for {Request.What} ({Line.Count} in line).");

                    Request.Owner.SendEvent("Queued", new Dictionary<string, object> { ["Ticket"] = Request.Ticket, ["Position"] = Line.Count, ["For"] = Request.What });
                }
            }

            Touch();
        }

        // The request has its account. A plain claim is answered now; a summon once the account has been launched.
        // Call inside HiveLock: the launch is marked as under way before the lock is let go.
        private static void Grant(HiveRequest Request, ControlledAccount Got)
        {
            if (!Request.Launch)
            {
                Request.Reply(true, null, new Dictionary<string, object> { ["Account"] = Got.Username, ["Online"] = Got.IsOnline });
                return;
            }

            Task<string> Launching = LaunchClaimed(Request.Owner, Got, Request.Place, Request.Job, true, Request.Retries, Request.Follow);

            Task.Run(AnswerOnceLaunched);

            async Task AnswerOnceLaunched()
            {
                try
                {
                    string Error = await Launching;

                    Request.Reply(Error == null, Error, new Dictionary<string, object> { ["Account"] = Got.Username });
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: {Request.Owner.Username} could not launch an account: {x}");
                    Request.Reply(false, x.Message, null);
                }
            }
        }

        // Call inside HiveLock. Goes down the line oldest first; each request takes the first free account that fits it.
        // Prune (the regular sweep only): also drop the requests of accounts that have stopped answering.
        private static void ServeLine(bool Prune = false)
        {
            if (Line.Count == 0) return;

            DateTime Now = DateTime.Now;
            bool Changed = false;

            foreach (HiveRequest Request in Line.ToList())
            {
                if ((Prune && !IsAlive(Request.Owner, Now)) || !Request.Owner.IsOnline || !Request.Owner.CanUseOthers)
                {
                    Line.Remove(Request);
                    Request.Reply(false, "You are no longer waiting in line.", new Dictionary<string, object> { ["Left"] = true });
                    Changed = true;
                }
                else if (Request.GiveUpAt is DateTime GiveUp && GiveUp <= Now)
                {
                    Line.Remove(Request);
                    Request.Reply(false, "No account came free in time.", new Dictionary<string, object> { ["TimedOut"] = true });
                    Changed = true;
                }
                else
                {
                    if (Request.Launch && LaunchWait(Request.Owner) > 0) continue; // it may not launch yet; it keeps its place

                    string Error = Claim(Request.Owner, Request.Query, Request.Online, Request.Seconds, Request.Launch, out ControlledAccount Got, out bool Busy, Request.Follow);

                    if (Error != null && Busy)
                    {
                        // One that only waited for an account to finish closing gets its answer as soon as that is over,
                        // with the real reason, instead of waiting its few seconds out for nothing
                        if (Request.Briefly && !ClosingFor(Request.Owner, Request.Query))
                        {
                            Line.Remove(Request);
                            Request.Reply(false, Error, null);
                            Changed = true;
                        }

                        continue; // still nothing for it; it keeps its place
                    }

                    Line.Remove(Request);
                    Changed = true;

                    if (Error == null) Grant(Request, Got);
                    else Request.Reply(false, Error, null); // nothing fits any more (unshared or removed)
                }
            }

            if (Changed) Touch();
        }

        /// <summary>
        /// Takes an account's requests out of the line: all of them, or the one with this ticket. With <paramref name="Tell"/>
        /// each waiting script is answered (it gets nil and the reason). Returns how many left.
        /// </summary>
        public static int LeaveLine(ControlledAccount Owner, string Ticket, string Reason, bool Tell)
        {
            int Count;

            lock (HiveLock)
            {
                List<HiveRequest> Leaving = Line.Where(Each => Each.Owner == Owner && (string.IsNullOrEmpty(Ticket) || Each.Ticket == Ticket)).ToList();

                foreach (HiveRequest Request in Leaving)
                {
                    Line.Remove(Request);

                    if (Tell) Request.Reply(false, Reason, new Dictionary<string, object> { ["Left"] = true });
                }

                Count = Leaving.Count;
            }

            if (Count > 0)
            {
                Note($"{Owner.Username} stopped waiting.");
                Touch();
            }

            return Count;
        }

        /// <summary>The line, oldest first, as an account (or with null, the Web API) is told about it.</summary>
        public static List<Dictionary<string, object>> DescribeLine(ControlledAccount Asker)
        {
            lock (HiveLock)
                return Line.Select((Each, Index) => new Dictionary<string, object>
                {
                    ["Position"] = Index + 1,
                    ["Owner"] = Each.Owner.Username,
                    ["For"] = Each.What,
                    ["Launch"] = Each.Launch,
                    ["Mine"] = Each.Owner == Asker,
                    ["Ticket"] = Each.Owner == Asker ? Each.Ticket : "",
                    ["WaitedSeconds"] = (int)(DateTime.Now - Each.Since).TotalSeconds,
                }).ToList();
        }

        #endregion

        #region Messages and descriptions

        /// <summary>The name scripts see as the sender of a message typed into Account Control itself.</summary>
        public const string ManagerName = "Account Control";

        /// <summary>
        /// Sends <paramref name="Content"/> from one account to another by name, or with "*" to every other connected account
        /// that works with others. It arrives as "hive:message {From, To, Content}", which Hive.lua never runs as a script.
        /// </summary>
        public static int Deliver(ControlledAccount From, string To, object Content) =>
            Deliver(From.Username, To, Content, TeamAccounts().Where(Each => Each != From && Each.InHive && (To == "*" || string.Equals(Each.Username, To, StringComparison.OrdinalIgnoreCase))).ToList());

        /// <summary>Sends a message typed into Account Control to these accounts. Scripts get it from Hive.AccountMessage, sent by "Account Control".</summary>
        public static int Announce(string Content, IEnumerable<ControlledAccount> Targets) => Deliver(ManagerName, "*", Content, Targets.ToList());

        private static int Deliver(string FromName, string To, object Content, List<ControlledAccount> Targets)
        {
            string Message = "hive:message " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["From"] = FromName, ["To"] = To, ["Content"] = Content });
            int Delivered = 0;

            foreach (ControlledAccount Each in Targets)
            {
                if (!Each.IsOnline) continue;

                try
                {
                    Each.Tell(Message);
                    Delivered++;
                }
                catch (Exception x) { Program.Logger.Error($"Failed to send {FromName}'s message to {Each.Username}: {x.Message}"); }
            }

            if (ShowAccountMessages)
            {
                string Text = Content.ToString(), Shown = Text.Length > 200 ? Text.Substring(0, 200) + "..." : Text;

                Note($"{FromName} to {(To == "*" ? $"everyone ({Delivered})" : To)}: {Flat(Shown)}{(Delivered == 0 ? "  (not delivered)" : "")}");
            }

            return Delivered;
        }

        /// <summary>What an account (or with null, the Web API) is told about the accounts that work together.</summary>
        public static List<Dictionary<string, object>> Describe(ControlledAccount Asker)
        {
            ControlledAccount[] All = TeamAccounts();
            DateTime Now = DateTime.Now;

            lock (HiveLock)
                return All.Where(Each => Each.InHive).Select(Each => new Dictionary<string, object>
                {
                    ["Name"] = Each.Username,
                    ["UserId"] = Each.Listing?.RobloxId ?? 0,
                    ["Group"] = Each.Listing?.Group ?? "",
                    ["Alias"] = Each.Listing?.Alias ?? "",
                    ["Description"] = Each.Listing?.Description ?? "",
                    ["Online"] = Each.IsOnline,
                    ["Ready"] = Each.Ready,
                    ["Joining"] = Each.LockedBy != null && (Each.Launching || Each.AwaitingJoin != null),
                    ["JobId"] = Each.IsOnline ? Each.InGameJobId ?? "" : "",
                    ["Shared"] = Each.Shared,
                    ["CanUseOthers"] = Each.CanUseOthers,
                    ["Pc"] = Each.Elsewhere?.Name ?? "",
                    ["LockedBy"] = Each.LockedBy ?? "",
                    ["HeldSeconds"] = Each.LockedSince is DateTime Since ? (int)(Now - Since).TotalSeconds : 0,
                    ["SecondsLeft"] = Each.LockExpires is DateTime Expires ? Math.Max(0, (int)(Expires - Now).TotalSeconds) : -1,
                    ["Mine"] = Asker != null && Each.LockedBy == Asker.Username,
                    ["Free"] = Each.Shared && Each.LockedBy == null && Each.IsReachable && !Each.Closing && !Each.Launching && Each != Asker,
                    ["Self"] = Each == Asker,
                }).ToList();
        }

        private static string Span(TimeSpan Time) =>
            Time.TotalSeconds < 0 ? "0 s"
            : Time.TotalSeconds < 60 ? $"{(int)Time.TotalSeconds} s"
            : Time.TotalMinutes < 60 ? $"{(int)Time.TotalMinutes} min {Time.Seconds} s"
            : $"{(int)Time.TotalHours} h {Time.Minutes} min";

        /// <summary>Everything the Teamwork tab shows: the accounts that work together and the waiting line.</summary>
        public static void HiveSnapshot(out List<HiveAccountInfo> Team, out List<HiveLineInfo> Waiting)
        {
            ControlledAccount[] All = TeamAccounts();
            DateTime Now = DateTime.Now;
            int JoinTimeout = JoinTimeoutSeconds;

            lock (HiveLock)
            {
                // The shared accounts first, those in use on top: they are what there is to watch. Then the accounts that use them.
                Team = All.Where(Each => Each.InHive).OrderBy(Each => !Each.Shared).ThenBy(Each => Each.LockedBy == null).Select(Each => new HiveAccountInfo
                {
                    Name = Each.Username,
                    Online = Each.IsOnline,
                    Locked = Each.LockedBy != null,
                    Role = Each.Shared && Each.CanUseOthers ? "Shared, uses others" : Each.Shared ? "Shared" : "Uses others",
                    Holder = Each.LockedBy ?? "",
                    Pc = Each.Elsewhere?.Name ?? "",
                    State = !Each.IsReachable ? "PC not connected" : Each.LockedBy != null
                            ? (Each.Launching ? "Launching"
                                : Each.AwaitingJoin is DateTime Launched ? (JoinTimeout > 0 ? $"Joining ({Math.Max(0, JoinTimeout - (int)(Now - Launched).TotalSeconds)} s left)" : "Joining")
                                : Each.Ready ? "Ready"
                                : Each.IsOnline ? "In a game"
                                : "Not in a game")
                        : Each.Closing || Each.Launching ? "Closing"
                        : Each.Shared && TeamLink.IsMember ? (Each.IsOnline ? "In a game" : "Not in a game") // whether it is free, the main PC knows
                        : Each.Shared ? (Each.IsOnline ? "Free (in a game)" : "Free")
                        : Each.IsOnline ? "Connected" : "Not connected",
                    Held = Each.LockedSince is DateTime Since ? Span(Now - Since) : "",
                    Left = Each.LockExpires is DateTime Expires ? Span(Expires - Now) : "",
                }).ToList();

                Waiting = Line.Select((Each, Index) => new HiveLineInfo
                {
                    Position = Index + 1,
                    Owner = Each.Owner.Username,
                    For = Each.What,
                    Kind = Each.Launch ? "Lock and launch" : "Lock",
                    Waited = Span(Now - Each.Since),
                    Ticket = Each.Ticket,
                }).ToList();
            }
        }

        /// <summary>Takes a request out of the line from Account Control itself. Its script gets nil and this reason.</summary>
        public static void RemoveFromLine(string OwnerName, string Ticket)
        {
            ControlledAccount Owner = FindInTeam(OwnerName);

            if (Owner != null) LeaveLine(Owner, Ticket, "Removed from the line in Account Control.", true);
        }

        #endregion
    }
}
