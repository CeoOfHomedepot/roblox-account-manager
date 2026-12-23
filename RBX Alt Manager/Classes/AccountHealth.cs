using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.UI;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    public enum HealthState { Pending, Running, Passed, Warning, Failed, Skipped }

    /// <summary>What the health window's Fix button does for an account's first problem.</summary>
    public enum HealthFix { None, SignIn, OpenOnRoblox, InstallRoblox, CheckAgain }

    /// <summary>One line of a health check: what was checked, how it went, and Roblox's answer in words.</summary>
    public sealed class HealthStep : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private HealthState _State = HealthState.Pending;
        private string _Detail = string.Empty;

        public string Name { get; }
        public HealthState State { get => _State; set { _State = value; Changed(nameof(State)); } }
        public string Detail { get => _Detail; set { _Detail = value ?? string.Empty; Changed(nameof(Detail)); } }

        public HealthStep(string Name) => this.Name = Name;

        private void Changed(string Property) => Ui.Post(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property)));

        public void Set(HealthState State, string Detail) { this.State = State; this.Detail = Detail; }
    }

    /// <summary>The health check of one account: its steps in order, and the verdict once they have run.</summary>
    public sealed class HealthReport : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private string _Summary = "Waiting...";
        private HealthState _Overall = HealthState.Pending;

        public Account Account { get; }
        public string Name => string.IsNullOrEmpty(Account.Alias) || AccountManager.State.HideUsernames ? AccountManager.DisplayName(Account) : $"{Account.Username} ({Account.Alias})";
        public List<HealthStep> Steps { get; } = new List<HealthStep>();

        public string Summary { get => _Summary; set { _Summary = value; Changed(nameof(Summary)); } }
        public HealthState Overall { get => _Overall; set { _Overall = value; Changed(nameof(Overall)); } }

        /// <summary>The sign-in itself is broken (no cookie, or Roblox no longer accepts it): signing in again is the fix.</summary>
        public bool NeedsSignIn { get; set; }

        private HealthFix _Fix;

        /// <summary>The Fix button's action for the account's first problem; None hides the button.</summary>
        public HealthFix Fix { get => _Fix; set { _Fix = value; Changed(nameof(Fix)); Changed(nameof(FixLabel)); } }

        public string FixLabel => Fix switch
        {
            HealthFix.SignIn => "Sign in again",
            HealthFix.OpenOnRoblox => "Open on Roblox",
            HealthFix.InstallRoblox => "Install Roblox",
            HealthFix.CheckAgain => "Check again",
            _ => string.Empty,
        };

        /// <summary>Roblox has banned the account (a ban, not a warning), as opposed to the ban check itself going wrong.</summary>
        public bool Banned { get; set; }

        public HealthReport(Account Account) => this.Account = Account;

        private void Changed(string Property) => Ui.Post(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property)));

        /// <summary>Usernames were hidden, or are shown again.</summary>
        internal void NameChanged() => Changed(nameof(Name));

        public string ToText()
        {
            StringBuilder Text = new StringBuilder();

            Text.AppendLine($"{Name}: {Summary}");

            foreach (HealthStep Step in Steps)
                Text.AppendLine($"  [{Step.State}] {Step.Name}{(string.IsNullOrEmpty(Step.Detail) ? "" : " - " + Step.Detail)}");

            return Text.ToString();
        }
    }

    /// <summary>
    /// Checks that an account is signed in and would launch, without starting Roblox or opening any window.
    /// It goes through what a real launch asks Roblox for, in the same order: the cookie is accepted and belongs to this
    /// account, the account is not banned, a security token and a launch ticket are given out, Roblox is installed so the
    /// launch link can open, and Roblox's game server would seat the account in the launch panel's game. That last step is
    /// the request the Roblox client itself makes right before it connects; nothing connects, so no one sees the account join.
    /// </summary>
    public static class AccountHealth
    {
        private const string RenewLater = "Check again later.";

        private static readonly RestClient ModerationClient = CookieRotation.Client("https://usermoderation.roblox.com/");

        // Roblox's game join statuses; 0 and 1 mean "ask again", 2 means a server is ready for the account.
        private static readonly Dictionary<int, string> JoinStatuses = new Dictionary<int, string>
        {
            { 3, "the game is turned off" },
            { 4, "Roblox had an error finding a server" },
            { 5, "the server is shutting down" },
            { 6, "every server is full right now" },
            { 10, "the user to follow is not in a game" },
            { 11, "the server is no longer available" },
            { 12, "the account is not allowed to play this game" },
        };

        public static HealthReport Prepare(Account Account)
        {
            HealthReport Report = new HealthReport(Account);

            foreach (string Name in new[] { "Saved sign-in", "Signed in to Roblox", "Account standing", "Security token", "Launch ticket", "Roblox installed", "Joins a game" })
                Report.Steps.Add(new HealthStep(Name));

            return Report;
        }

        /// <summary>
        /// Where a just-checked report belongs in a list that shows problems first, then warnings, then everything else.
        /// It moves no further than needed, so accounts with the same kind of result keep their order.
        /// </summary>
        public static int SortedIndex(IReadOnlyList<HealthReport> Reports, HealthReport Report)
        {
            static int Rank(HealthReport Each) => Each.Overall switch { HealthState.Failed => 0, HealthState.Warning => 1, _ => 2 };

            int Mine = Rank(Report), Position = 0, First = 0, Same = 0;

            for (int i = 0; i < Reports.Count; i++)
            {
                if (ReferenceEquals(Reports[i], Report)) Position = i;
                else if (Rank(Reports[i]) < Mine) First++;
                else if (Rank(Reports[i]) == Mine) Same++;
            }

            return Math.Clamp(Position, First, First + Same);
        }

        /// <summary>Runs every step of <paramref name="Report"/>. Never throws for Roblox's answers; runs off the interface thread.</summary>
        public static Task Run(HealthReport Report, long PlaceId, CancellationToken Token) => Task.Run(() => RunSteps(Report, PlaceId, Token), Token);

        private static async Task RunSteps(HealthReport Report, long PlaceId, CancellationToken Token)
        {
            Account Account = Report.Account;
            List<HealthStep> S = Report.Steps;
            HealthStep SavedSignIn = S[0], SignedIn = S[1], Standing = S[2], Security = S[3], Ticket = S[4], Installed = S[5], Join = S[6];

            Report.Overall = HealthState.Running;
            Report.Summary = "Checking...";
            Report.NeedsSignIn = false;
            Report.Fix = HealthFix.None;
            Report.Banned = false;

            foreach (HealthStep Step in S) Step.Set(HealthState.Pending, string.Empty);

            void SkipRest(string Why)
            {
                foreach (HealthStep Step in S.Where(Step => Step.State == HealthState.Pending || Step.State == HealthState.Running))
                    Step.Set(HealthState.Skipped, Why);
            }

            try
            {
                // 1. A cookie is saved at all
                SavedSignIn.State = HealthState.Running;

                if (Account.NeedsLogin)
                {
                    SavedSignIn.Set(HealthState.Failed, "No sign-in is saved for this account. Sign in to it again.");
                    Report.NeedsSignIn = true;
                    SkipRest("Needs a sign-in first");
                    return;
                }

                SavedSignIn.Set(HealthState.Passed, "A sign-in cookie is saved");

                // 2. Roblox accepts the cookie, and it is this account's
                Token.ThrowIfCancellationRequested();
                SignedIn.State = HealthState.Running;

                RestResponse Me = await AccountManager.UsersClient.ExecuteAsync(Account.MakeRequest("v1/users/authenticated"), Token);

                if (Me.StatusCode == HttpStatusCode.Unauthorized)
                {
                    SignedIn.Set(HealthState.Failed, "Roblox no longer accepts the saved sign-in (it expired, or the account was logged out everywhere). Sign in to it again.");
                    Report.NeedsSignIn = true;
                    SkipRest("Needs a sign-in first");
                    return;
                }

                if (Me.StatusCode != HttpStatusCode.OK || !Utilities.TryParseJson(Me.Content, out JObject MeData) || MeData?["id"] == null)
                {
                    SignedIn.Set(HealthState.Failed, $"Could not ask Roblox who is signed in: {Describe(Me)}");
                    SkipRest("Roblox could not be reached");
                    return;
                }

                long SignedInId = MeData["id"].Value<long>();
                string SignedInName = MeData["name"]?.Value<string>() ?? "?";

                if (Account.UserID != 0 && SignedInId != Account.UserID)
                {
                    SignedIn.Set(HealthState.Failed, $"The saved cookie signs in as {Shown(SignedInName)} (id {SignedInId}), not as this account (id {Account.UserID}). Sign in to the right account again.");
                    Report.NeedsSignIn = true;
                    SkipRest("Signed in as a different account");
                    return;
                }

                SignedIn.Set(HealthState.Passed, "Signed in as this account" + (!string.Equals(SignedInName, Account.Username, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(Account.Username) ? $" (its username was changed to {Shown(SignedInName)}: sign in to it again to update the list)" : ""));

                // Roblox rejects cookies in its old formats, the oldest first; one that still signs in may stop any day: renew it now
                if (CookieRotation.IsOutdated(Account.SecurityToken))
                {
                    CookieRotation.RefreshResult Renewal = CookieRotation.Refresh(Account);

                    if (Renewal == CookieRotation.RefreshResult.Renewed)
                        SignedIn.Detail += ". Its sign-in cookie was in Roblox's old format and has been renewed";
                    else if (Renewal == CookieRotation.RefreshResult.Failed)
                        SignedIn.Set(HealthState.Warning, SignedIn.Detail + ", but its sign-in cookie is in Roblox's old format, which Roblox may stop accepting any day, and Roblox could not be asked to renew it just now. " + RenewLater);
                    else
                        SignedIn.Set(HealthState.Warning, SignedIn.Detail + ", but its sign-in cookie is in Roblox's old format, which Roblox may stop accepting any day, and Roblox did not renew it. Sign in to it again.");
                }

                // 3. Not banned. A banned account still signs in, but Roblox will not let it play.
                Token.ThrowIfCancellationRequested();
                Standing.State = HealthState.Running;

                RestResponse Moderation = await ModerationClient.ExecuteAsync(Account.MakeRequest("v1/not-approved"), Token);

                if (Moderation.StatusCode == HttpStatusCode.OK && Utilities.TryParseJson(Moderation.Content, out JObject Punishment))
                {
                    string Type = Punishment?["punishmentTypeDescription"]?.Value<string>();

                    if (string.IsNullOrEmpty(Type)) Standing.Set(HealthState.Passed, "No ban or warning");
                    else
                    {
                        string Ends = null;
                        JToken EndDate = Punishment["endDate"];

                        if (EndDate?.Type == JTokenType.Date) Ends = EndDate.Value<DateTime>().ToLocalTime().ToString("g");
                        else if (EndDate?.Type == JTokenType.String && DateTime.TryParse(EndDate.Value<string>(), out DateTime Parsed)) Ends = Parsed.ToLocalTime().ToString("g");
                        bool Warning = Type.IndexOf("warn", StringComparison.OrdinalIgnoreCase) >= 0 || Type.IndexOf("remind", StringComparison.OrdinalIgnoreCase) >= 0;

                        Report.Banned = !Warning;

                        Standing.Set(Warning ? HealthState.Warning : HealthState.Failed,
                            $"Roblox has given this account: {Type}{(string.IsNullOrEmpty(Ends) ? "" : $", until {Ends}")}." + (Warning ? " Sign in on the website once to accept it, or Roblox may not let it play." : " It cannot play until it ends."));
                    }
                }
                else Standing.Set(HealthState.Warning, $"Could not check for a ban: {Describe(Moderation)}");

                // 4. The security token every launch asks for first
                Token.ThrowIfCancellationRequested();
                Security.State = HealthState.Running;

                if (!Account.GetCSRFToken(out string CsrfResult))
                {
                    Security.Set(HealthState.Failed, $"Roblox would not give a security token, so a launch would stop here: {CsrfResult}");
                    SkipRest("A launch would already have stopped");
                    return;
                }

                Security.Set(HealthState.Passed, "Given");

                // 5. The one-time ticket that signs the Roblox client in. It is asked for and thrown away: tickets are single use and expire within minutes.
                Token.ThrowIfCancellationRequested();
                Ticket.State = HealthState.Running;

                if (!Account.GetAuthTicket(out string LaunchTicket, out string TicketFailure, CsrfResult) || string.IsNullOrEmpty(LaunchTicket))
                {
                    Ticket.Set(HealthState.Failed, $"Roblox would not give a launch ticket, so Roblox could not sign in: {TicketFailure}");
                    SkipRest("A launch would already have stopped");
                    return;
                }

                LaunchTicket = null;
                Ticket.Set(HealthState.Passed, "Given (not used, so no window opens)");

                // 6. The roblox-player: link has a program to open it
                Installed.State = HealthState.Running;

                System.IO.DirectoryInfo Version = null;

                try { Version = ClientSettingsPatcher.FindVersionFolder(); } catch (Exception x) { Program.Logger.Error($"Health check could not look for Roblox: {x.Message}"); }

                if (Version != null) Installed.Set(HealthState.Passed, Version.Name);
                else Installed.Set(HealthState.Failed, "Roblox Player was not found, so the launch link would not open anything. Install Roblox from roblox.com.");

                // 7. Roblox's game server would seat the account. Skipped while the account is in a game: asking for a seat
                // then is not needed (it already launched) and is best not done next to its live session.
                Token.ThrowIfCancellationRequested();
                Join.State = HealthState.Running;

                IntPtr Window = IntPtr.Zero;

                try { Window = WindowNames.FindWindow(Account, Candidate => PerformanceManager.IsWindowOfOtherAccount(Candidate, Account.UserID)); } catch { }

                if (Window != IntPtr.Zero)
                    Join.Set(HealthState.Skipped, "Roblox is open for this account right now. The join test was left out so it does not disturb that game.");
                else if (Account.Presence?.userPresenceType == UserPresenceType.InGame)
                    Join.Set(HealthState.Skipped, "Roblox shows this account in a game (maybe on another device). The join test was left out so it does not disturb that game.");
                else if (PlaceId <= 0)
                    Join.Set(HealthState.Skipped, "Choose a game on the Launch panel to test joining it");
                else
                    await CheckJoin(Account, PlaceId, Join, Token);
            }
            catch (OperationCanceledException)
            {
                SkipRest("Stopped");
                Report.Overall = HealthState.Skipped;
                Report.Summary = "Stopped";
                return;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Health check of {Account.Username} failed: {x}");

                HealthStep Current = S.FirstOrDefault(Step => Step.State == HealthState.Running);

                (Current ?? S.FirstOrDefault(Step => Step.State == HealthState.Pending))?.Set(HealthState.Failed, $"Something went wrong: {x.Message}");
                SkipRest("Not reached");
            }
            finally
            {
                if (Report.Overall == HealthState.Running) Conclude(Report);
            }
        }

        private static string Shown(string Username) => AccountManager.State.HideUsernames ? AccountManager.MaskedName(Username, null) : Username;

        private static async Task CheckJoin(Account Account, long PlaceId, HealthStep Join, CancellationToken Token)
        {
            // The Roblox client asks again while Roblox is still finding or starting a server; so does this, for a little while.
            for (int Attempt = 0; Attempt < 8; Attempt++)
            {
                if (Attempt > 0) await Task.Delay(1500, Token);

                RestRequest Request = Account.MakeRequest("v1/join-game", Method.Post)
                    .AddHeader("Content-Type", "application/json")
                    .AddHeader("X-CSRF-TOKEN", Account.CSRFToken ?? string.Empty) // just fetched by the security token step
                    .AddJsonBody(new { placeId = PlaceId, isTeleport = false });

                RestResponse Response = await AccountManager.GameJoinClient.ExecuteAsync(Request, Token);

                if (Response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Join.Set(HealthState.Failed, "Roblox's game server did not accept the sign-in.");
                    return;
                }

                if (Response.StatusCode != HttpStatusCode.OK || !Utilities.TryParseJson(Response.Content, out JObject Data) || Data == null)
                {
                    Join.Set(HealthState.Warning, $"Could not ask Roblox for a server: {Describe(Response)}");
                    return;
                }

                int Status = Data["status"]?.Type == JTokenType.Integer ? Data["status"].Value<int>() : -1;
                string Message = Data["message"]?.Value<string>();

                if (Status == 0 || Status == 1) continue; // still finding or starting one

                if (Status == 2)
                {
                    JObject Script = Data["joinScript"] as JObject;
                    long ScriptUser = Script?["UserId"]?.Type == JTokenType.Integer ? Script["UserId"].Value<long>() : 0;

                    if (ScriptUser != 0 && Account.UserID != 0 && ScriptUser != Account.UserID)
                    {
                        Join.Set(HealthState.Failed, $"Roblox would seat a different user (id {ScriptUser}) with this sign-in.");
                        return;
                    }

                    Join.Set(HealthState.Passed, $"Roblox has a server ready for it in place {PlaceId}. Nothing connected, so it did not join.");
                    return;
                }

                // Full servers and closed games are about the game, not the account: the account itself got that far.
                // Only a refusal of the sign-in is the account's fault; any other answer (unknown ones included) means it got that far.
                bool AboutTheGame = Status != 12;
                string Reason = JoinStatuses.TryGetValue(Status, out string Known) ? Known : $"status {Status}";

                Join.Set(AboutTheGame ? HealthState.Warning : HealthState.Failed, $"Roblox answered: {(string.IsNullOrEmpty(Message) ? Reason : $"{Message} ({Reason})")}"
                    + (AboutTheGame ? "" : ". If the game is for a group, age-limited or private, try a public game on the Launch panel."));
                return;
            }

            Join.Set(HealthState.Warning, "Roblox was still looking for a server after about 10 seconds. The account signed in; try again, or try another game.");
        }

        private static void Conclude(HealthReport Report)
        {
            List<HealthStep> S = Report.Steps;
            HealthStep Problem = S.FirstOrDefault(Step => Step.State == HealthState.Failed) ?? S.FirstOrDefault(Step => Step.State == HealthState.Warning);

            if (Problem != null)
            {
                bool Failed = Problem.State == HealthState.Failed;
                int Index = S.IndexOf(Problem);

                Report.Overall = Problem.State;

                // In step order: saved sign-in, signed in, standing, security token, launch ticket, installed, joins a game
                (Report.Summary, Report.Fix) = Index switch
                {
                    0 => ("Not signed in", HealthFix.SignIn),
                    1 when Report.NeedsSignIn => ("Signed out", HealthFix.SignIn),
                    1 when !Failed && Problem.Detail.EndsWith(RenewLater, StringComparison.Ordinal) => ("Old sign-in cookie", HealthFix.CheckAgain),
                    1 when !Failed => ("Old sign-in cookie", HealthFix.SignIn),
                    1 => ("Roblox could not be reached", HealthFix.CheckAgain),
                    2 when Report.Banned => ("Banned", HealthFix.OpenOnRoblox),
                    2 when Failed || Problem.Detail.StartsWith("Could not", StringComparison.Ordinal) => ("Could not check for a ban", HealthFix.CheckAgain),
                    2 => ("Has a warning to accept", HealthFix.OpenOnRoblox),
                    3 or 4 => ("Cannot launch", HealthFix.CheckAgain),
                    5 => ("Roblox is not installed", HealthFix.InstallRoblox),
                    _ => (Failed ? "Cannot join the game" : "Signed in, joining was not sure", HealthFix.CheckAgain),
                };
            }
            else if (Report.Steps.Any(Step => Step.State == HealthState.Skipped))
            {
                Report.Overall = HealthState.Passed;
                Report.Summary = "Healthy (joining not tested)";
            }
            else
            {
                Report.Overall = HealthState.Passed;
                Report.Summary = "Healthy";
            }
        }

        private static string Describe(RestResponse Response)
        {
            if (Response.StatusCode == 0) return Response.ErrorException?.Message ?? "no answer";

            string Content = Response.Content ?? string.Empty;

            if (Content.Length > 200) Content = Content.Substring(0, 200) + "...";

            return $"[{(int)Response.StatusCode} {Response.StatusCode}] {Content}".Trim();
        }
    }
}
