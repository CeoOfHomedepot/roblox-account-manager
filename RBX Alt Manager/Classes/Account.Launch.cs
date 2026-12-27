using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace RBX_Alt_Manager
{
    // Starting one account's Roblox. Which account goes when is the launch queue's business (AccountManager.Launch.cs).
    public partial class Account
    {
        private const string Cancelled = "ERROR: Cancelled", LaunchedAgain = "ERROR: The account was launched again meanwhile";
        private const string Removed = "ERROR: The account was removed";
        private const string SessionExpired = "ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)";

        /// <summary>True when JoinServer's answer says that the user stopped it, and not that it went wrong.</summary>
        internal static bool WasStopped(string Result) => Result == Cancelled || Result == LaunchedAgain;

        /// <summary>Why there is no security token. Only an account that is signed out has to be added again, not every one while Roblox is down.</summary>
        private static string NoToken(string Reason) =>
            (Reason.StartsWith("[0 ", StringComparison.Ordinal) || Reason.StartsWith("[429", StringComparison.Ordinal) || Reason.StartsWith("[5", StringComparison.Ordinal)
                ? "ERROR: Roblox did not answer, or is too busy right now. Try again later." : SessionExpired) + "\n" + Reason;

        /// <summary>One call of <see cref="JoinServer"/>: what was asked for, and what was found out on the way.</summary>
        private sealed class Join
        {
            public Account Who;
            public long Destination; // a place, or the user to follow
            public string JobID;
            public bool FollowUser, PrivateServer, FromQueue, Quiet;
            public Func<string> Stop;

            /// <summary>When it was asked for (UTC): Close all Roblox and the panic stop end what was asked for before them.</summary>
            public DateTime Asked;

            /// <summary>The server as it was asked for, before a shuffle or a private server's link gave another.</summary>
            public (string JobID, bool Private) OwnTarget;

            /// <summary>The queue's turn, or -1 outside the queue.</summary>
            public int Turn;

            /// <summary>The queue's launch it belongs to, or null.</summary>
            public object Launch;

            /// <summary>Since when it has the ticket.</summary>
            public Stopwatch TicketAge;

            public string Token, Ticket, LinkCode = string.Empty;

            /// <summary>The server a shuffle counted this account into.</summary>
            public string Shuffled;

            /// <summary>What was written into Roblox's files for it.</summary>
            public PerformanceManager.StartingLaunch Files;

            /// <summary>When the user had last launched this account as it began.</summary>
            public DateTime LaunchedBefore;

            private readonly Stopwatch Total = Stopwatch.StartNew();
            private readonly List<string> Steps = new List<string>();
            private TimeSpan Counted;

            /// <summary>Why it must not start Roblox any more, or null.</summary>
            public string WhyStopped() => Stop?.Invoke() ?? AccountManager.WhyStopped(Asked) ?? (!AccountManager.IsListed(Who) ? Removed :
                Launch != null && AccountManager.Instance.WasCancelled(Turn) ? Cancelled :
                Stop == null && Who.LaunchedByUserAt != LaunchedBefore ? LaunchedAgain : null); // or both would start it

            /// <summary>Notes how long the step that just ended took.</summary>
            public void Took(string Step)
            {
                TimeSpan Now = Total.Elapsed;

                Steps.Add($"{Step} {(Now - Counted).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}");
                Counted = Now;
            }

            public string Times => $"{Total.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s ({string.Join(", ", Steps)})";
        }

        /// <summary>
        /// Starts this account's Roblox. Returns "Success", or a text that begins with "ERROR: " and says why it was not started.
        /// </summary>
        /// <param name="PlaceID">The place, or with FollowUser the id of the user to follow.</param>
        /// <param name="JobID">A server's job id, a private server's access code (with JoinVIP) or a private server link. Empty: Roblox chooses.</param>
        /// <param name="FromQueue">The launch queue calls. Only the caller can know: a button clicked while the queue is busy must not count as the queue's.</param>
        /// <param name="Quiet">Nobody is there to answer: nothing is asked or shown.</param>
        /// <param name="Stop">Only for a rejoin after a crash: gives a reason to stop, or null.</param>
        /// <param name="Asked">When it was asked for (UTC), when that was before this call: a Close all Roblox since then stops it.</param>
        public async Task<string> JoinServer(long PlaceID, string JobID = "", bool FollowUser = false, bool JoinVIP = false, bool FromQueue = false, bool Quiet = false, Func<string> Stop = null, DateTime? Asked = null)
        {
            // Nothing about the account changes before these three
            if (Stop?.Invoke() is string Unneeded) return Unneeded;
            if (!AccountManager.IsListed(this)) return Removed;
            if (NeedsLogin) return $"ERROR: {Username}: {NeedsLoginMessage}";

            using IDisposable Counted = AccountManager.JoinUnderway(); // the app does not restart by itself meanwhile

            Join This = new Join
            {
                Who = this, Destination = PlaceID, JobID = JobID ?? string.Empty, FollowUser = FollowUser, PrivateServer = JoinVIP, FromQueue = FromQueue, Quiet = Quiet, Stop = Stop,
                Asked = Asked ?? DateTime.UtcNow, Turn = FromQueue ? AccountManager.Instance.CurrentLaunchTurn : -1,
                Launch = FromQueue && Stop == null ? AccountManager.Instance.CurrentLaunch : null, LaunchedBefore = LaunchedByUserAt
            };

            This.OwnTarget = (This.JobID, JoinVIP);

            if (Stop == null) StartedOrClosedAt = DateTime.UtcNow;

            string Problem = "ERROR: The launch did not finish"; // what an exception leaves behind

            try
            {
                // The ticket only lasts a few minutes, so what can be slow is done before it is asked for, or it is asked for again
                Problem = await PrepareLaunch(This) ?? await FindWayIn(This) ?? await GetTicket(This) ?? await StartRoblox(This);
            }
            finally
            {
                if (Problem != null) ShuffledServers.GiveBack(PlaceID, This.Shuffled); // its place there is free again
            }

            // Outside the queue the caller only wants it started, which the newer launch does. As a failure it would be tried again, on top of that one
            return Problem == null || (Problem == LaunchedAgain && This.Launch == null) ? "Success" : Problem;
        }

        /// <summary>Security token and shuffled server. Like the next steps it returns what went wrong, or null.</summary>
        private async Task<string> PrepareLaunch(Join This)
        {
            EnsureOwnTracker();
            CookieRotation.LastLaunch = DateTime.UtcNow; // the automatic sign-in refresh keeps out of the way for a while

            if (!await OnOwnThread(() => TryGetToken(out This.Token))) return NoToken(This.Token);

            This.Took("security token");

            if (AccountManager.ShuffleJobID && !This.FollowUser && This.JobID.Length == 0)
            {
                This.JobID = This.Shuffled = await ShuffledServers.Pick(This.Destination, AccountManager.General.Get<bool>("ShuffleChoosesLowestServer")) ?? string.Empty;
                This.Took("shuffle");
            }

            return null;
        }

        /// <summary>For requests that wait seconds between their tries: many at once would keep the threads that everything else shares busy.</summary>
        private static Task<bool> OnOwnThread(Func<bool> Do) => Task.Factory.StartNew(Do, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private async Task<string> GetTicket(Join This)
        {
            string Refused = null;

            if (!await OnOwnThread(() => TryGetTicket(out This.Ticket, out Refused, This.Token))) return $"ERROR: Roblox would not give {Username} a launch ticket, so the game could not start.\n\nRoblox replied: {Refused}";

            This.TicketAge = Stopwatch.StartNew();

            if (RequestToken is { Length: > 0 } Newer) This.Token = Newer; // Roblox may have replaced it just now

            This.Took("ticket");

            return null;
        }

        /// <summary>Tests turn this off, so that the settings of the Roblox on the PC stay as they are.</summary>
        private static bool ChangesRoblox = true;

        /// <summary>What the user wants this Roblox to start with. It also starts without.</summary>
        private async Task ApplySettings(Join This)
        {
            try { ClientFlags.Prepare(); }
            catch (Exception x) { Program.Logger.Error($"Roblox's settings could not be changed before launching {Username}: {x.Message}"); }

            try { This.Files = await PerformanceManager.BeforeLaunch(this, This.Destination, This.OwnTarget.JobID, This.FollowUser, This.OwnTarget.Private, This.Stop == null || This.OwnTarget.JobID.Length == 0); }
            catch (Exception x) { Program.Logger.Error($"The performance settings could not be applied before launching {Username}: {x.Message}"); }
        }

        /// <summary>Looks up what a private server needs.</summary>
        private async Task<string> FindWayIn(Join This)
        {
            if (LaunchLink.FindLinkCode(This.JobID) is { Length: > 0 } LinkCode)
            {
                This.PrivateServer = true;
                This.LinkCode = LinkCode;
                This.JobID = await FindAccessCode(This.Destination, LinkCode, This.Token); // also when there is none: the link itself must never be sent as a job id
            }

            if (This.PrivateServer)
            {
                await CheckPrivateServerInvites(This.Token, This.Quiet);
                This.Took("private server");
            }

            return This.WhyStopped();
        }

        /// <summary>
        /// Closes the Roblox this account still has open. It is asked first and given a moment, so that it leaves its server:
        /// otherwise the new one is told that the same account launched twice.
        /// </summary>
        private async Task CloseOwnRoblox(bool Ours)
        {
            foreach (Process Each in RobloxClients.Open())
                try
                {
                    if (RobloxBackground.TrackerOf(Each.Id, Each.GetCommandLine()) != TrackerId) continue;

                    if (Ours) StartedOrClosedAt = DateTime.UtcNow; // it may crash while it closes, and that is no reason to rejoin

                    for (int Times = 0; Times < 2; Times++)
                    {
                        RobloxClients.AskToClose(Each);
                        await Task.Delay(250);
                    }

                    RobloxBackground.CloseClient(Each); // leaves Roblox's own background process alone
                }
                catch (Exception x) { Program.Logger.Error($"The Roblox {Username} had open could not be closed: {x.Message}"); } // most often it closed by itself just now
        }

        #region Private servers

        private static readonly Regex AccessCode = new Regex(@"Roblox\.GameLauncher\.joinPrivateGame\(\d+,\s*'(\w+(?:-\w+){4})'", RegexOptions.Compiled);

        /// <summary>The access code in the page a private server's link opens, or "" when there is none.</summary>
        internal static string ReadAccessCode(string Page) => string.IsNullOrEmpty(Page) ? string.Empty : AccessCode.Match(Page).Groups[1].Value;

        /// <summary>The access code behind a private server link, or "". Roblox takes the link code alone too, which is what the button on its own page sends.</summary>
        private async Task<string> FindAccessCode(long PlaceID, string LinkCode, string Token)
        {
            lock (LinkAccessCodes)
                if (LinkAccessCodes.TryGetValue((PlaceID, LinkCode), out var Known) && DateTime.UtcNow - Known.Read < LinkAccessCodeAge) return Known.Code;

            string Path = $"games/{PlaceID}?privateServerLinkCode={LinkCode}";

            Task<RestResponse> Read(RestClient Client, string Site) =>
                Client.ExecuteAsync(Soon(MakeRequest(Site + Path).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", SomeGamePage)));

            RestResponse Page = await Read(AccountManager.MainClient, Website);

            if ((int)Page.StatusCode is >= 300 and < 400) Page = await Read(AccountManager.Web13Client, "https://web.roblox.com/"); // sent on to another address: the older site still has the page

            string Code = Page.StatusCode == HttpStatusCode.OK ? ReadAccessCode(Page.Content) : string.Empty;

            if (Code.Length > 0)
                lock (LinkAccessCodes)
                {
                    foreach ((long, string) Old in LinkAccessCodes.Where(Each => DateTime.UtcNow - Each.Value.Read >= LinkAccessCodeAge).Select(Each => Each.Key).ToList()) LinkAccessCodes.Remove(Old);

                    LinkAccessCodes[(PlaceID, LinkCode)] = (Code, DateTime.UtcNow);
                }
            else Program.Logger.Warn($"No access code on the page of {Username}'s private server link ({StatusOf(Page)}), so only its link code is used");

            return Code;
        }

        private const string UserSettings = "https://apis.roblox.com/user-settings-api/v1/user-settings";

        /// <summary>Roblox only lets an account into private servers that its own privacy settings allow. Offers to change them when they don't. Never stops the launch.</summary>
        private async Task CheckPrivateServerInvites(string Token, bool Quiet)
        {
            if (DateTime.UtcNow - PrivateServerInvitesOpenAt < PrivateServerInvitesAge) return;

            RestRequest Settings(Method Method, string With) => Soon(MakeTrackedRequest(UserSettings, Method).AddHeader("X-CSRF-TOKEN", With).AddHeader("Referer", "https://www.roblox.com/my/account"));

            RestResponse Now = await AccountManager.ApisClient.ExecuteAsync(Settings(Method.Get, Token));
            string Allowed = Now.StatusCode == HttpStatusCode.OK ? Words(ReadObject(Now.Content)?["privateServerPrivacy"]) : null;

            if (Allowed == null) return;

            if (Allowed != "AllUsers")
            {
                if (Quiet)
                {
                    Program.Logger.Warn($"{Username}'s privacy settings may keep it out of private servers ({Allowed})");
                    return;
                }

                bool Change = false;

                // The saved answer is filed under these texts: other words would ask everybody again
                Ui.Invoke(() => Change = Questions.Ask("Flam's Account Manager", "Account Manager has detected your account's privacy settings do not allow you to join private servers.", "Would you like to change this setting to Everyone now?"));

                if (!Change || !await Task.Run(() => SettingsAreOpen(Quiet: true))) return;

                RestResponse Changed = await AccountManager.ApisClient.ExecuteAsync(Settings(Method.Post, RequestToken ?? Token).AddJsonBody(new { privateServerPrivacy = "AllUsers" }));

                if (!Changed.IsSuccessful)
                {
                    Program.Logger.Warn($"Roblox did not change {Username}'s private server setting: [{StatusOf(Changed)}] {Changed.Content}");
                    return;
                }
            }

            PrivateServerInvitesOpenAt = DateTime.UtcNow;
        }

        #endregion

        #region Starting

        /// <summary>The link that starts Roblox. PrivateServer: JobID is the access code. It holds the ticket, so it never goes into a log or a message.</summary>
        internal static string MakeLaunchLink(string Ticket, long Time, string Tracker, long PlaceID, string JobID, bool PrivateServer, string LinkCode, bool FollowUser, bool Teleport, string Channel)
        {
            JobID = Uri.EscapeDataString(JobID ?? string.Empty); // the web API passes on any text, which could otherwise add values of its own

            string Wanted;

            if (PrivateServer) Wanted = $"RequestPrivateGame&placeId={PlaceID}&accessCode={JobID}&linkCode={LinkCode}"; // the link code came out of an address and is escaped already
            else if (FollowUser) Wanted = $"RequestFollowUser&userId={PlaceID}";
            else
                Wanted = (JobID.Length > 0 ? "RequestGameJob" : "RequestGame") + $"&browserTrackerId={Tracker}&placeId={PlaceID}"
                    + (JobID.Length > 0 ? $"&gameId={JobID}" : string.Empty) + "&isPlayTogetherGame=false" + (Teleport ? "&isTeleport=true" : string.Empty);

            return string.Join("+", "roblox-player:1", "launchmode:play", "gameinfo:" + Ticket, $"launchtime:{Time}",
                "placelauncherurl:" + HttpUtility.UrlEncode("https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=" + Wanted),
                "browsertrackerid:" + Tracker, // stays readable in the command line of the Roblox it starts, which tells whose it is
                "robloxLocale:en_us", "gameLocale:en_us", "channel:" + Channel, "LaunchExp:InApp");
        }

        /// <summary>Tests put their own here, so that no Roblox starts.</summary>
        private static Func<string, Process> OpenLink = Link => Process.Start(new ProcessStartInfo(Link) { UseShellExecute = true });

        private static readonly TimeSpan LongestTicketAge = TimeSpan.FromMinutes(1);
        private static readonly SemaphoreSlim StartTurn = new SemaphoreSlim(1, 1);

        private async Task<string> StartRoblox(Join This)
        {
            if (This.WhyStopped() is string Stopped) return Stopped; // or it would close the Roblox that somebody started meanwhile

            // Only now that it has a ticket: without one the game that is open would be closed for nothing
            if (AccountManager.General.Get<bool>("AutoCloseLastProcess")) await Task.Run(() => CloseOwnRoblox(This.Stop == null)); // reading a command line can be slow

            await AccountManager.MultiRobloxReady;

            string Channel = await RobloxChannel.ForLaunchAsync() ?? string.Empty; // another channel than the installed one makes Roblox install itself again

            if (Channel.Length > 0) Program.Logger.Info($"Launching {Username} on Roblox's channel {Channel}");

            // One at a time, and last: what comes before can take long. The files that hold the settings are the same for every account, so what
            // one writes there must not be replaced before its Roblox has started
            await StartTurn.WaitAsync();

            RobloxBackground.Snapshot Background;

            try
            {
                if (This.WhyStopped() is string Gone) return Gone; // before the gap: the next one must not wait for those that were stopped

                await AccountManager.WaitForJoinGap(This.Launch);

                if (This.WhyStopped() is string Late) return Late;

                // Here, or two would take the same background Roblox for their own. Before Multi Roblox: it closes an idle one, which that would search through first
                Background = await Task.Run(RobloxBackground.BeforeLaunch);

                if (!await Task.Run(MultiRoblox.Ensure)) Program.Logger.Warn($"Multi Roblox is not ready: starting {Username} may close other Roblox windows"); // it can search every open handle in Windows

                // Many that were asked for at once wait minutes for each other, and Roblox would only say that the ticket is no good
                if (This.TicketAge.Elapsed > LongestTicketAge && await GetTicket(This) is string Refused) return Refused;

                if (ChangesRoblox) await ApplySettings(This);

                This.Took("settings");
                AccountManager.StartsNow();
            }
            finally { StartTurn.Release(); } // before the link is opened: Windows can hang on that, and nobody else has to wait for it

            string Problem = await Task.Run(() => Open(This, Background, Channel)); // Windows can hang on opening a link

            if (Problem != null) PerformanceManager.HasStarted(This.Files); // it never will

            return Problem;
        }

        private string Open(Join This, RobloxBackground.Snapshot Background, string Channel)
        {
            if (This.WhyStopped() is string Stopped) return Stopped; // the last steps can take many seconds

            AccountManager.RobloxStarts();

            if (This.WhyStopped() is string Closed) return Closed; // again: a Close all Roblox from here on closes this one, and one just before may not

            string Link = MakeLaunchLink(This.Ticket, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TrackerId, This.Destination, This.JobID, This.PrivateServer, This.LinkCode, This.FollowUser, AccountManager.IsTeleport, Channel);
            Process Started;

            StartedOrClosedAt = DateTime.UtcNow;
            ClosedBySchedule = false;
            ClientMonitor.Launched(); // first, so that playtime counts from the beginning

            try { Started = OpenLink(Link); }
            catch (Exception x)
            {
                // The message of this exception quotes the whole link with its unused ticket: only what Windows says about the error code is passed on
                string Reason = x is Win32Exception Refused ? new Win32Exception(Refused.NativeErrorCode).Message : "Windows could not open Roblox's launch link.";

                Program.Logger.Error($"Roblox could not be started for {Username}: {Reason}");

                if (This.Quiet) return $"ERROR: {Reason}";

                if (This.FromQueue && This.Launch == AccountManager.Instance.CurrentLaunch) AccountManager.Instance.StopLaunching(); // it would go wrong for every other account too

                return $"ERROR: Failed to launch Roblox! Try re-installing Roblox.\n\n{Reason}";
            }

            PerformanceManager.Wake();
            Welcome.RobloxStarted();
            This.Took("start");

            bool Followed = Started != null;

            // Not waited for: this is usually the game itself, which runs until it is closed
            _ = SignalWhenStarted(Started, This.Turn, Background, this, Window =>
            {
                PerformanceManager.HasStarted(This.Files, !Window && (!Followed || AccountManager.RobloxIsUpdating()));
                This.Took("window");
                Program.Logger.Info($"{Username}'s Roblox {(Window ? "has a window" : "was started but showed no window")} after {This.Times}");
            });

            _ = AdjustWindowPosition();

            return null;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool MoveWindow(IntPtr Window, int X, int Y, int Width, int Height, bool Repaint);

        /// <summary>Puts the account's new window where its last one was (the Watcher remembers that), once it appears.</summary>
        private async Task AdjustWindowPosition()
        {
            try
            {
                if (WindowArranger.Enabled)
                {
                    WindowArranger.ExpectWindow(); // the layout decides where windows go
                    return;
                }

                bool Remembered(string Field, out int Value) => int.TryParse(GetField(Field), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out Value);

                if (!ClientWatcher.RememberWindowPositions || !Remembered("Window_Position_X", out int X) || !Remembered("Window_Position_Y", out int Y)
                    || !Remembered("Window_Width", out int Width) || !Remembered("Window_Height", out int Height)) return;

                RobloxClients.CommandLineCache CommandLines = new RobloxClients.CommandLineCache(TimeSpan.FromSeconds(10));

                bool IsMine(int Pid)
                {
                    try
                    {
                        using Process Client = Process.GetProcessById(Pid);

                        return RobloxBackground.TrackerOf(Pid, CommandLines.Get(Client)) == TrackerId;
                    }
                    catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is Win32Exception) { return false; } // it closed, or runs as administrator
                }

                for (Stopwatch Looking = Stopwatch.StartNew(); Looking.Elapsed < TimeSpan.FromSeconds(45); await Task.Delay(350))
                    foreach (RobloxClients.Windowed Each in RobloxClients.Windows().OrderByDescending(Each => Each.StartTime))
                    {
                        if (!IsMine(Each.Pid)) continue;

                        MoveWindow(Each.Window, X, Y, Width, Height, true);
                        return;
                    }
            }
            catch (Exception x) { Program.Logger.Error($"{Username}'s window could not be put back in its place: {x.Message}"); }
        }

        #endregion
    }
}
