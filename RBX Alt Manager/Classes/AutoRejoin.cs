using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// "Rejoin if Roblox Crashes", a tick per account: launches the account again, into the server it was in, a few seconds
    /// after its Roblox crashed (ClientMonitor sees that, the same way as for the Discord alert) or, when
    /// "Rejoin after that" is on in the Watcher's settings (off by default), was closed by the Watcher because it had lost its game. Any other closing, by the user or the app, never brings it back.
    ///
    /// Nothing runs here until that happens. The rejoin then goes through the launch queue, like a schedule's launch: one at
    /// a time, after a running launch and a Roblox update. <see cref="WhyNot"/> is asked again right before Roblox starts.
    /// </summary>
    internal static class AutoRejoin
    {
        private const int MaxRejoins = 3;

        private static readonly TimeSpan Within = TimeSpan.FromMinutes(15), LongestWait = TimeSpan.FromMinutes(30);

        /// <summary>
        /// A game that ends this soon after the app started or closed it is not a crash to rejoin after: Roblox can crash
        /// while it closes, and one that crashes as it starts (its stuck hand-off, see RobloxBackground) would only do so again.
        /// </summary>
        private static readonly TimeSpan OwnDoing = TimeSpan.FromSeconds(30);

        private const string TooLate = "Another launch was still running, or Roblox could not be reached";

        private static TimeSpan Wait = TimeSpan.FromSeconds(5);

        private static readonly object Sync = new object();
        private static readonly HashSet<long> Waiting = new HashSet<long>();                                  // one rejoin per account at a time
        private static readonly Dictionary<long, Queue<DateTime>> Done = new Dictionary<long, Queue<DateTime>>(); // at most MaxRejoins times (UTC) per account
        private static long CancelledTicks; // UTC
        private static readonly SemaphoreSlim Turn = new SemaphoreSlim(1, 1); // rejoins that come together go one at a time, so only one of them looks and asks

        // Replaced by the tests, so nothing is launched or asked there
        internal static Func<Account, PerformanceManager.JoinInfo, DateTime, Func<string>, Task<bool?>> StartNow = (Owner, Join, EndedAt, Stop) => AccountManager.Instance.LaunchRejoin(Owner, Join, EndedAt, Stop);
        internal static Func<Account, Task<UserWhereabouts>> WhereIs = Owner => Whereabouts.FindOne(Owner.RobloxId, Owner);
        internal static Func<long, string, Account, Task<bool?>> CanJoin = Whereabouts.CanJoinServer;
        internal static Func<long, Account, Task<bool?>> CanFollow = async (UserId, Owner) => (await Whereabouts.CanFollow(UserId, Owner)).Joinable;
        internal static Func<Task<bool>> RobloxAnswers = Reachable;

        /// <summary>Whether any account has it on: ClientMonitor only looks for crashes while something wants them.</summary>
        public static bool AnyOn => AccountManager.AccountsSnapshot().Any(Each => Each.AutoRejoin);

        /// <summary>What was waiting to rejoin stays closed.</summary>
        public static void CancelAll() => Volatile.Write(ref CancelledTicks, DateTime.UtcNow.Ticks);

        /// <summary>The account's Roblox crashed at this time (UTC).</summary>
        public static void Crashed(Account Owner, uint ExitCode, DateTime EndedAt) => Consider(Owner, EndedAt, $"crashed (0x{ExitCode:X8})");

        /// <summary>The Watcher closed the account's Roblox because it had lost its game, and is set to have it rejoin. True when the user is notified of that here.</summary>
        public static bool LostGame(Account Owner) => Consider(Owner, DateTime.UtcNow, "lost its game and was closed by the Watcher");

        private static bool Consider(Account Owner, DateTime EndedAt, string What)
        {
            if (Owner?.AutoRejoin != true) return false;

            if (WhyNot(Owner, EndedAt) is string Reason) { Tell(Owner, $"{What}, not rejoined. {Reason}"); return false; }
            if (!(PerformanceManager.LastJoin(Owner.RobloxId) is PerformanceManager.JoinInfo Join)) { Tell(Owner, $"{What}, not rejoined: it was not launched from the app since the app was opened", GaveUp: true); return true; }

            bool TooMany;

            lock (Sync)
            {
                TooMany = LimitReached(Owner.RobloxId, DateTime.UtcNow);

                if (!TooMany && !Waiting.Add(Owner.RobloxId)) return false;
            }

            if (TooMany) { Tell(Owner, $"{What} again, left closed: it was already rejoined {MaxRejoins} times in {Within.TotalMinutes} minutes", GaveUp: true); return true; }

            Tell(Owner, $"{What}, rejoining in {Wait.TotalSeconds} seconds", GaveUp: false);

            _ = Task.Run(() => Rejoin(Owner, Join, EndedAt));

            return true;
        }

        /// <summary>Why the account must not be launched again after its Roblox ended at this time (UTC), as JoinServer's result; null when it may.</summary>
        private static string WhyNot(Account Owner, DateTime EndedAt) =>
            Program.Closed ? "ERROR: The app is closing" :
            AccountManager.WhyStopped(EndedAt - OwnDoing) is string Stopped ? Stopped : // it may have ended a moment after everything was closed
            Volatile.Read(ref CancelledTicks) >= (EndedAt - OwnDoing).Ticks ? "ERROR: Every Roblox was closed" :
            !Owner.AutoRejoin ? "ERROR: Rejoining was turned off for it" :
            Owner.StartedOrClosedAt + OwnDoing >= EndedAt || Owner.LaunchedByUserAt >= EndedAt ? "ERROR: It was closed or launched by the app itself" :
            Hive.HiveServer.Launches(Owner) ? "ERROR: Account Control launches it" :
            !AccountManager.IsListed(Owner) ? "ERROR: The account was removed" : null;

        private static async Task Rejoin(Account Owner, PerformanceManager.JoinInfo Last, DateTime EndedAt)
        {
            using IDisposable Counted = AccountManager.JoinUnderway();

            try
            {
                Task<UserWhereabouts> Asked = WhereIs(Owner); // only Roblox knows which server it ended up in, and only for a short while

                await Task.Delay(Wait);

                UserWhereabouts Seen = await Asked;

                while (!await Turn.WaitAsync(1000)) // one that is not wanted any more does not stay in line
                    if (WhyNot(Owner, EndedAt) is string Gone) { Tell(Owner, $"not rejoined. {Gone}"); return; }

                try
                {
                    bool? Started = null;
                    string Stopped = null; // why it was, on its way

                    while (Started == null)
                    {
                        string Reason;

                        // After a running launch, and once Roblox can be reached: a lost connection is often the internet's
                        while ((Reason = WhyNot(Owner, EndedAt) ?? (DateTime.UtcNow - EndedAt >= LongestWait ? TooLate : null)) == null
                            && (AccountManager.Progress.Active || !await RobloxAnswers())) await Task.Delay(1000);

                        PerformanceManager.JoinInfo Join = Reason == null ? await Destination(Owner, Last, Seen) : null;

                        if (Reason == null) await AccountManager.WaitForLaunchDelay();

                        Reason ??= WhyNot(Owner, EndedAt) ??
                            (!string.IsNullOrEmpty(Owner.TrackerId) && Schedules.OpenTrackers().Contains(Owner.TrackerId) ? "ERROR: It has another Roblox open" : null);

                        if (Reason != null) { Tell(Owner, $"was not rejoined. {Reason}", Reason == TooLate ? true : null); return; }

                        Started = await StartNow(Owner, Join, EndedAt, () => Stopped = WhyNot(Owner, EndedAt));

                        if (Started == null) await Task.Delay(1000); // another launch got in first
                    }

                    if (Started == true)
                        lock (Sync)
                        {
                            if (!Done.TryGetValue(Owner.RobloxId, out Queue<DateTime> Times)) Done[Owner.RobloxId] = Times = new Queue<DateTime>();

                            Times.Enqueue(DateTime.UtcNow);
                        }

                    if (Started == true) Tell(Owner, "rejoined");
                    else if (Stopped != null) Tell(Owner, $"not rejoined. {Stopped}");
                    else Tell(Owner, "could not be rejoined", AccountManager.Progress.Problems.Length > 0 ? true : null); // the launch card says why; it says nothing when Cancel or Close all Roblox ended it
                }
                finally { Turn.Release(); }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Rejoining {Owner.Username} failed: {x}");
                Tell(Owner, "could not be rejoined", WhyNot(Owner, EndedAt) == null ? true : null);
            }
            finally { lock (Sync) Waiting.Remove(Owner.RobloxId); }
        }

        /// <summary>
        /// Where it goes back to: the server Roblox saw it in, or the one it was launched into. When Roblox says that one can't be joined
        /// (it shut down or is full), another of the same game: a Roblox sent there anyway only shows a message and stays out.
        /// </summary>
        private static async Task<PerformanceManager.JoinInfo> Destination(Account Owner, PerformanceManager.JoinInfo Last, UserWhereabouts Seen)
        {
            if (Last.JoinVIP || LaunchLink.FindLinkCode(Last.JobID).Length > 0) return Last; // Roblox opens a private server again by itself

            string SeenIn = Seen?.Doing == UserActivity.InGame && !string.IsNullOrEmpty(Seen.JobId) ? Seen.JobId : null;

            if (Last.FollowUser)
                // The one it followed may have crashed as well, or have left: then its own server, if that can be joined
                return SeenIn != null && Seen.PlaceId is long Place && Place == Seen.StartPlace && await CanFollow(Last.Place, Owner) == false && await CanJoin(Place, SeenIn, Owner) == true
                    ? new PerformanceManager.JoinInfo { Place = Place, JobID = SeenIn } : Last;

            string Server = SeenIn != null && Seen.PlaceId == Last.Place ? SeenIn : Last.JobID;

            if (!string.IsNullOrEmpty(Server) && await CanJoin(Last.Place, Server, Owner) == false) Server = string.Empty;

            return new PerformanceManager.JoinInfo { Place = Last.Place, JobID = Server };
        }

        private static async Task<bool> Reachable()
        {
            try
            {
                using CancellationTokenSource Limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using HttpRequestMessage Request = new HttpRequestMessage(HttpMethod.Head, "https://auth.roblox.com/");
                using HttpResponseMessage Any = await Http.Client.SendAsync(Request, Limit.Token);

                return true; // whatever it says
            }
            catch (Exception x) when (x is HttpRequestException || x is OperationCanceledException) { return false; }
        }

        private static bool LimitReached(long UserID, DateTime Now) // under Sync
        {
            if (!Done.TryGetValue(UserID, out Queue<DateTime> Times)) return false;

            while (Times.Count > 0 && Now - Times.Peek() >= Within) Times.Dequeue();

            if (Times.Count == 0) Done.Remove(UserID);

            return Times.Count >= MaxRejoins;
        }

        /// <summary>
        /// Everything the user could want to know about a rejoin comes through here. GaveUp makes it a notification too: false while it
        /// is being rejoined, true when it stays out. Left out for what the user or another part of the app did, and for a rejoin that worked.
        /// </summary>
        private static void Tell(Account Owner, string What, bool? GaveUp = null)
        {
            Program.Logger.Info($"Auto-rejoin: {Owner.Username} {What}");

            if (GaveUp is bool Out) UI.Notifier.Show(Out ? "Not rejoined" : "Rejoining", () => $"{UI.Notifier.NameOf(Owner)} {What}.", Out ? null : "rejoin");
        }
    }
}
