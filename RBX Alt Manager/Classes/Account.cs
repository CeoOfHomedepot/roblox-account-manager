using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using RestSharp;
using System;
using System.Threading;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.ComponentModel;

namespace RBX_Alt_Manager
{
    public partial class Account : INotifyPropertyChanged
    {
        /// <summary>Raised when something the interface shows about this account changes. May come from any thread.</summary>
        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Tells the interface to redraw this account. Leave the name out to refresh everything shown about it.</summary>
        public void NotifyChanged(string Property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        // What is saved, under the names in quotes (or its own) and in this order: the fields first, then the properties. Older versions
        // read the same file, so no name or type there may change, nothing may move, and a field may not become a property.

        /// <summary>Roblox has accepted its sign-in once.</summary>
        [JsonProperty("Valid")] public bool SignInWorked;
        /// <summary>The .ROBLOSECURITY cookie, or null for an account that is not signed in. Changed under a lock on the account.</summary>
        [JsonProperty("SecurityToken")] public string SignInCookie;
        /// <summary>The account's user id on Roblox; 0 while it is not known.</summary>
        [JsonProperty("UserID")] public long RobloxId;
        /// <summary>Values that scripts and features keep with the account. Never edited in place, see <see cref="ChangeField"/>.</summary>
        [JsonProperty("Fields", NullValueHandling = NullValueHandling.Ignore)] public Dictionary<string, string> SavedValues = new(); // a null in the file leaves the empty list
        /// <summary>When its cookie was last taken to Roblox to be renewed (Classes.CookieRotation).</summary>
        [JsonProperty("LastAttemptedRefresh")] public DateTime CookieCheckedAt;
        /// <summary>Goes into every launch link, and so into the command line of the account's Roblox: that is how its windows are told from those of others.</summary>
        [JsonProperty("BrowserTrackerID")] public string TrackerId;

        public string Username { get; set; }

        private DateTime _LastUse;
        public DateTime LastUse { get => _LastUse; set { _LastUse = value; NotifyChanged(nameof(LastUse)); } }

        private string _DisplayName;
        /// <summary>The name Roblox shows for the account, which its owner can change. Looked up for the account cards; empty until then.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string DisplayName { get => _DisplayName; set { if (_DisplayName == value) return; _DisplayName = value; NotifyChanged(nameof(DisplayName)); } }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Group { get; set; } = "Default";
        /// <summary>Kept off the main account list and shown on its Hidden tab instead. Change it through UI.HiddenAccounts, which also covers whole groups.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Hidden { get; set; }
        /// <summary>"Rejoin if Roblox Crashes" (Classes.AutoRejoin). Call ClientMonitor.LoadSetting after changing it.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool AutoRejoin { get; set; }

        private UserWhereabouts _Presence;
        /// <summary>Where Roblox last said the account is; null until it was asked.</summary>
        [JsonIgnore] public UserWhereabouts Presence { get => _Presence; set { _Presence = value; NotifyChanged(nameof(Presence)); } }
        /// <summary>When the user last launched this account themself (UTC): a schedule does not close that game.</summary>
        [JsonIgnore] public DateTime LaunchedByUserAt;
        /// <summary>When a schedule last launched it (UTC): an earlier schedule does not close that game.</summary>
        [JsonIgnore] public DateTime LaunchedByScheduleAt;
        /// <summary>A schedule, a rule or the user on the phone closed its game, so Account Control's auto relaunch leaves it closed until something launches it again.</summary>
        [JsonIgnore] public bool ClosedBySchedule;
        /// <summary>When the app last started or closed its Roblox itself (UTC): an ending around then, or before it, is not one to rejoin after.</summary>
        [JsonIgnore] public DateTime StartedOrClosedAt;
        /// <summary>Until when the account's settings stay unlocked after its PIN was entered.</summary>
        [JsonIgnore] public DateTime SettingsOpenUntil;
        /// <summary>Roblox wants this token with every request that changes something, and replaces it now and then.</summary>
        [JsonIgnore] public string RequestToken;
        /// <summary>When <see cref="RequestToken"/> was fetched.</summary>
        [JsonIgnore] public DateTime RequestTokenAt;
        /// <summary>The cookie <see cref="RequestToken"/> was fetched with: a token from before a cookie renewal is not reused.</summary>
        [JsonIgnore] private string TokenCookie;

        /// <summary>When Roblox last said this account lets anyone invite it to private servers; launches in the next few minutes skip asking again.</summary>
        [JsonIgnore] private DateTime PrivateServerInvitesOpenAt;
        private static readonly TimeSpan PrivateServerInvitesAge = TimeSpan.FromMinutes(5);

        /// <summary>Access codes read from private-server link pages, by place and link code, so every account launched into one link reads the page once.</summary>
        private static readonly Dictionary<(long, string), (string Code, DateTime Read)> LinkAccessCodes = new Dictionary<(long, string), (string, DateTime)>();
        private static readonly TimeSpan LinkAccessCodeAge = TimeSpan.FromMinutes(5); // a link whose server was remade works again after this

        /// <summary>How long a fetched security token is reused for launches before a new one is asked for.</summary>
        private static readonly TimeSpan TokenReuse = TimeSpan.FromMinutes(5);

        /// <summary>True while the account has no cookie: it was imported by name only and its owner has not signed in to it here yet.</summary>
        [JsonIgnore] public bool NeedsLogin => string.IsNullOrEmpty(SignInCookie);

        public const string NeedsLoginMessage = "This account is not signed in yet. Sign in to it first (right-click it and choose Sign In).";

        /// <summary>Longer text is not saved: the setters below leave the old one as it is, so callers that report back check first.</summary>
        public const int MaxAliasLength = 50, MaxDescriptionLength = 5000;

        /// <summary>
        /// For imports: sets the alias and description, cut to the longest that can be saved. What had to be cut is added to
        /// Shortened ("name's alias"), so the user can be told. Null leaves that one as it is.
        /// </summary>
        internal void ImportTexts(string NewAlias, string NewDescription, List<string> Shortened)
        {
            string Fit(string Text, int Most, string What)
            {
                if (Text == null || Text.Length <= Most) return Text;

                Shortened.Add($"{Username}'s {What}");

                return Text.Substring(0, char.IsHighSurrogate(Text[Most - 1]) ? Most - 1 : Most); // never half an emoji
            }

            if (NewAlias != null) Alias = Fit(NewAlias, MaxAliasLength, "alias");
            if (NewDescription != null) Description = Fit(NewDescription, MaxDescriptionLength, "description");
        }

        /// <summary>What to tell the user after an import that had to shorten something, or an empty text.</summary>
        internal static string ShortenedNote(List<string> Shortened) => Shortened.Count == 0 ? string.Empty
            : $"Too long, so the end was cut off: {string.Join(", ", Shortened.Take(5))}{(Shortened.Count > 5 ? $" and {Shortened.Count - 5} more" : "")}. " +
              $"An alias can have {MaxAliasLength} characters and a description {MaxDescriptionLength:N0}. The full text is still in the place you imported from.";

        // These are also set while the account file is read, so they never throw. The saves they ask for then come to one, later.
        private string _Alias = string.Empty, _Description = string.Empty, _Password = string.Empty;
        private const int MaxPasswordLength = 5000;

        /// <summary>What the user calls the account.</summary>
        public string Alias { get => _Alias; set => Take(ref _Alias, value, MaxAliasLength, nameof(Alias)); }

        /// <summary>The user's own notes about it; scripts keep things here too.</summary>
        public string Description { get => _Description; set => Take(ref _Description, value, MaxDescriptionLength, nameof(Description)); }

        public string Password { get => _Password; set => Take(ref _Password, value, MaxPasswordLength); }

        /// <param name="Shown">The property to tell the interface about, or null for one that is not on screen.</param>
        private void Take(ref string Text, string New, int Longest, string Shown = null)
        {
            if (New == null || New.Length > Longest) return;

            Text = New;
            AccountManager.RequestSave();

            if (Shown != null) NotifyChanged(Shown);
        }

        /// <summary>An account of another PC in the team (Hive/TeamLink.cs): what it is called, and nothing to sign in with. It is in no list and never saved.</summary>
        internal static Account OnAnotherPc(string Username, long Id, string Group, string Alias, string Description) =>
            new Account { Username = Username, RobloxId = Id, Group = Group, _Alias = Alias, _Description = Description };

        /// <summary>
        /// The account a cookie signs in to; <see cref="SignInWorked"/> says whether Roblox knows it. Blocking: it asks Roblox, unless
        /// Details already holds what www.roblox.com/my/account/json gave (a browser window that goes through a proxy asks there itself).
        /// </summary>
        public static Account FromCookie(string Cookie, string Details = null)
        {
            Account Found = new Account { SignInCookie = Cookie };

            if (Details == null)
            {
                RestRequest Request = Found.MakeRequest("my/account/json");

                Details = AccountManager.MainClient.Execute(Request).Content;

                // Roblox may renew the cookie in this very reply, and no account in the list has it yet that would be given the new one
                Found.SignInCookie = CookieRotation.Newest(Request, Cookie);
            }

            JObject Me = ReadObject(Details); // whatever else Roblox puts in it does not matter

            Found.Username = Words(Me?["Name"]);
            Found.RobloxId = Whole(Me?["UserId"]);
            Found.SignInWorked = Found.RobloxId > 0 && !string.IsNullOrEmpty(Found.Username); // or it is signed out, or this is an error or a web page

            if (Found.SignInWorked)
            {
                Found.DisplayName = Words(Me["DisplayName"]);
                Found.UsedNow();
                AccountManager.AnySignedIn = Found;
            }

            return Found;
        }

        private void UsedNow() => LastUse = DateTime.Now;

        #region Reading answers

        // Roblox's answers are read piece by piece: a new or missing name in one must not make everything else in it unreadable

        private static JObject ReadObject(string Json) => Tools.TryParseJson(Json, out JToken Read) ? Read as JObject : null;

        private static string Words(JToken Value) => Value?.Type == JTokenType.String ? Value.Value<string>() : null;

        /// <summary>A whole number, or 0 when it is something else.</summary>
        private static long Whole(JToken Value) => Value?.Type == JTokenType.Integer && long.TryParse(Value.ToString(), out long Number) ? Number : 0;

        private static string HeaderOf(RestResponse Response, string Name) =>
            Response.Headers?.FirstOrDefault(Each => string.Equals(Each.Name, Name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

        private static string StatusOf(RestResponse Response) => Response.StatusCode == 0 ? "no answer" : $"{(int)Response.StatusCode} {Response.StatusDescription}";

        #endregion

        /// <summary>For an account that was removed for good: nothing that still holds it can sign in as it.</summary>
        internal void ForgetSignIn()
        {
            lock (this) SignInCookie = TokenCookie = RequestToken = null; // the lock a cookie renewal takes

            _Password = string.Empty; // not through Password: there is nothing to save
        }

        private const string Website = "https://www.roblox.com/", SomeGamePage = "https://www.roblox.com/games/4924922222/Brookhaven-RP";

        /// <summary>A request signed in as this account (as nobody while it <see cref="NeedsLogin"/>).</summary>
        public RestRequest MakeRequest(string url, Method method = Method.Get)
        {
            RestRequest Request = new RestRequest(url, method);
            string Cookie = SignInCookie; // read once: another thread may renew it or take it away

            if (string.IsNullOrEmpty(Cookie)) return Request;

            try { return Request.AddCookie(".ROBLOSECURITY", Cookie, "/", ".roblox.com"); }
            catch (CookieException)
            {
                // An import can bring any text. .NET quotes the whole cookie in this error, and whoever catches it logs it: so not that one, also not inside this one
                throw new CookieException("The saved sign-in cookie is damaged. Sign in to this account again.");
            }
        }

        /// <summary>A request that changes something: signed in, with a security token, from the page a browser would send it from.</summary>
        private RestRequest MakeChange(string Url, string Token, string Referer = Website, Method Method = Method.Post) =>
            WithToken(MakeRequest(Url, Method).AddHeader("Referer", Referer), Token);

        private static RestRequest WithToken(RestRequest Request, string Token) => Request.AddHeader("X-CSRF-TOKEN", Token ?? string.Empty);

        /// <summary>The same for the sites that don't look at the page it comes from.</summary>
        private RestRequest MakePost(string Url, string Token) => WithToken(MakeRequest(Url, Method.Post), Token);

        /// <summary>
        /// A request for the parts of apis.roblox.com that also want the browser id every web browser has as a cookie
        /// (user settings, blocking): without it they answer 400 "BrowserTrackerID is missing or invalid". It is the id the
        /// account's games are launched with.
        /// </summary>
        public RestRequest MakeTrackedRequest(string url, Method method = Method.Get)
        {
            if (NeedsLogin) return MakeRequest(url, method);
            if (!IsTracker(TrackerId)) EnsureOwnTracker(); // a shared one is left to the next launch: its open games are known by it

            return MakeRequest(url, method).AddCookie("RBXEventTrackerV2", $"browserid={TrackerId}", "/", ".roblox.com");
        }

        /// <summary>
        /// Sends an authentication request, and sends it again when Roblox says "too many requests" (429), has a
        /// server error (5xx) or cannot be reached. Launching many accounts in a row asks for a token and a ticket for
        /// each, and Roblox's rate limit used to fail some of them with an HTTP error. Off the interface thread it waits
        /// 1, 2 then 4 seconds (or what Roblox's Retry-After asks, at most 10); on the interface thread it does not wait.
        /// </summary>
        private RestResponse ExecuteRetrying(RestRequest Request, string What)
        {
            int Tries = Ui.Dispatcher?.CheckAccess() == true ? 1 : 4;

            Soon(Request);

            for (int Attempt = 1; ; Attempt++)
            {
                RestResponse Response = AccountManager.AuthClient.Execute(Request);
                int Status = (int)Response.StatusCode;
                // Only "too many requests", a server error or no answer at all is worth asking again. Any other reply is Roblox's
                // answer: the security token in particular always comes back with a 403, and RestSharp sets ErrorException
                // for every reply that is not a success, so retrying on that made each launch wait about 15 seconds.
                bool Transient = Status == 429 || Status >= 500 || Status == 0;

                if (!Transient || Attempt >= Tries) return Response;

                TimeSpan Wait = TimeSpan.FromSeconds(1 << (Attempt - 1));
                string RetryAfter = Response.Headers?.FirstOrDefault(x => string.Equals(x.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value as string;

                if (int.TryParse(RetryAfter, out int Seconds) && Seconds > 0) Wait = TimeSpan.FromSeconds(Math.Min(Seconds, 10));

                Wait += TimeSpan.FromMilliseconds(Random.Shared.Next(0, 400)); // accounts that hit the limit together do not all come back together

                Program.Logger.Info($"Roblox answered {(Status == 0 ? Response.ErrorException?.Message : Status.ToString())} when {Username} asked for {What}; trying again in {Wait.TotalSeconds:0.#}s ({Attempt} of {Tries - 1})");

                Thread.Sleep(Wait);
            }
        }

        /// <summary>A connection that never answers would hold a launch for minutes.</summary>
        private static RestRequest Soon(RestRequest Request) { Request.Timeout = TimeSpan.FromSeconds(20); return Request; }

        /// <summary>The beginning of an answer, for a message or the log: an error page can be long, and there is one for every account.</summary>
        private static string Start(string Content) => Content is { Length: > 300 } ? Content.Substring(0, 300) + "…" : Content;

        /// <summary>Asks for a launch ticket: it signs Roblox in as this account, once, and only for a few minutes.</summary>
        /// <param name="Ticket">Empty when there is none.</param>
        /// <param name="Failure">Why there is none; empty when there is.</param>
        /// <param name="Token">A security token the caller already has.</param>
        public bool TryGetTicket(out string Ticket, out string Failure, string Token = null)
        {
            Ticket = Failure = string.Empty;

            if (string.IsNullOrEmpty(Token) && !TryGetToken(out Token))
            {
                Failure = Token;
                return false;
            }

            RestResponse Response = AskForTicket(Token);

            // Roblox replaced the token since it was fetched, and hands over the new one. Once is enough: a second refusal has another reason
            if (Response.StatusCode == HttpStatusCode.Forbidden && HeaderOf(Response, "x-csrf-token") is { Length: > 0 } Fresh && Fresh != Token)
            {
                RememberToken(Fresh);
                Response = AskForTicket(Fresh);
            }

            string Given = HeaderOf(Response, "rbx-authentication-ticket");

            if (string.IsNullOrEmpty(Given))
            {
                Failure = Response.ErrorException?.Message ?? $"[{StatusOf(Response)}] {Start(Response.Content)}";
                RequestTokenAt = DateTime.MinValue; // the next launch asks for a fresh token

                Program.Logger.Error($"Roblox gave {Username} no launch ticket: [{StatusOf(Response)}] {Failure}");

                if (Response.StatusCode == HttpStatusCode.Unauthorized) ClientAlerts.SignedOut(this);

                return false;
            }

            Ticket = Given;

            WasUsed();

            return true;
        }

        // As the website asks for it when Play is pressed
        private RestResponse AskForTicket(string Token) => ExecuteRetrying(MakeChange("https://auth.roblox.com/v1/authentication-ticket/", Token)
            .AddHeader("Origin", "https://www.roblox.com")
            .AddHeader("RBXAuthenticationNegotiation", "1")
            .AddHeader("User-Agent", Http.UserAgent)
            .AddStringBody("{}", ContentType.Json), "the launch ticket");

        private void RememberToken(string Token)
        {
            lock (this)
            {
                if (NeedsLogin) return; // removed while Roblox was answering: nothing of its sign-in is kept

                (RequestToken, RequestTokenAt, TokenCookie) = (Token, DateTime.Now, SignInCookie);
            }
        }

        private void WasUsed()
        {
            UsedNow();

            AccountManager.Used(this);
            AccountManager.RequestSave();
        }

        /// <summary>
        /// The security token for a launch: the one fetched in the last few minutes for this cookie, or a new one. A launch
        /// used to ask Roblox for a new token every time, one round-trip more than needed. Reusing it is safe because
        /// <see cref="TryGetTicket"/> takes the new token Roblox hands back with a 403 and
        /// tries again, so a token Roblox has since replaced costs the same two requests as before.
        /// </summary>
        public bool TryGetToken(out string Token)
        {
            Token = RequestToken;

            TimeSpan Age = DateTime.Now - RequestTokenAt; // below zero after the PC's clock was set back
            bool Usable = !NeedsLogin && !string.IsNullOrEmpty(Token) && TokenCookie == SignInCookie && Age >= TimeSpan.Zero && Age < TokenReuse;

            return Usable || TryFetchToken(out Token);
        }

        /// <summary>
        /// Asks Roblox for a new security token, which also shows whether the account is still signed in. Answer is the token, or why there is none.
        /// </summary>
        public bool TryFetchToken(out string Answer)
        {
#if DEBUG
            if (Environment.GetEnvironmentVariable("RAM_TEST_SIGNED_IN") == "1") { Answer = "test"; return true; } // tests/AccountControl: made-up accounts
#endif

            if (NeedsLogin)
            {
                Answer = NeedsLoginMessage;
                return false;
            }

            RestResponse Response = ExecuteRetrying(MakeRequest("https://auth.roblox.com/v1/authentication-ticket/", Method.Post).AddHeader("Referer", SomeGamePage), "a security token");

            // Being refused is what this is for: only then does Roblox hand out a token
            if (Response.StatusCode != HttpStatusCode.Forbidden)
            {
                Answer = $"[{(int)Response.StatusCode} {Response.StatusDescription}] {(Response.StatusCode == 0 ? Response.ErrorMessage : Start(Response.Content))}";

                if (Response.StatusCode == HttpStatusCode.Unauthorized) ClientAlerts.SignedOut(this);

                return false;
            }

            Answer = HeaderOf(Response, "x-csrf-token") ?? string.Empty;

            RememberToken(Answer);

            if (Answer.Length == 0) return false;

            WasUsed();

            return true;
        }

        #region Account settings

        private static void Tell(string Text, MessageBoxIcon Icon) => JoinPrivacy.Show(Text, MessageBoxButtons.OK, Icon);

        /// <summary>
        /// Whether the account's settings may be changed: it is signed in, and has no PIN or an unlocked one. Says what is wrong
        /// unless Quiet.
        /// </summary>
        public bool SettingsAreOpen(bool Quiet = false)
        {
            string Problem = !TryFetchToken(out _) ? "Invalid Account Session!" : PinIsInTheWay() ? "Pin required!" : null;

            if (Problem != null && !Quiet) Tell(Problem, MessageBoxIcon.Error);

            return Problem == null;
        }

        private bool PinIsInTheWay()
        {
            if (DateTime.Now < SettingsOpenUntil) return false;

            RestResponse Response = AccountManager.AuthClient.Execute(MakeRequest("https://auth.roblox.com/v1/account/pin/").AddHeader("Referer", Website));

            if (Response.StatusCode == HttpStatusCode.NotFound || Response.StatusCode == HttpStatusCode.Gone) return false; // Roblox has no PINs any more, and is taking this address away

            return !(Response.StatusCode == HttpStatusCode.OK && ReadObject(Response.Content) is JObject Pin
                && ((Pin["isEnabled"]?.Type == JTokenType.Boolean && !Pin.Value<bool>("isEnabled")) || Whole(Pin["unlockedUntil"]) > 0));
        }

        /// <summary><see cref="SettingsAreOpen"/>, and the token to change something with. Whatever is wrong was said already.</summary>
        private bool MayChange(out string Token, bool Quiet = false)
        {
            Token = null;

            return SettingsAreOpen(Quiet) && TryGetToken(out Token); // the one that was fetched just now
        }

        /// <summary>Unlocks the account's settings with its PIN, for as long as Roblox allows.</summary>
        public bool OpenSettings(string Pin)
        {
            if (Pin?.Length != 4)
            {
                Tell("The PIN is 4 digits.", MessageBoxIcon.Error);
                return false;
            }

            if (SettingsAreOpen(Quiet: true))
            {
                Tell("This account's settings are already unlocked, or it has no PIN.", MessageBoxIcon.Information);
                return true;
            }

            if (!TryFetchToken(out string Token))
            {
                Tell("Invalid Account Session!", MessageBoxIcon.Error);
                return false;
            }

            RestResponse Response = AccountManager.AuthClient.Execute(MakeChange("https://auth.roblox.com/v1/account/pin/unlock", Token).AddParameter("pin", Pin));

            if (Response.StatusCode == HttpStatusCode.OK && ReadObject(Response.Content) is JObject Answer
                && Answer["isEnabled"]?.Type == JTokenType.Boolean && Answer.Value<bool>("isEnabled") && Whole(Answer["unlockedUntil"]) is > 0 and long Seconds)
            {
                SettingsOpenUntil = DateTime.Now.AddSeconds(Math.Min(Seconds, 86400));
                Tell("Pin unlocked for 5 minutes", MessageBoxIcon.Information);
                return true;
            }

            Tell(RobloxRefusal(Response, "The PIN could not be unlocked. Check it and try again."), MessageBoxIcon.Error);

            return false;
        }

        /// <summary>Roblox's answer about the account's email address, as it is.</summary>
        internal async Task<string> GetEmailJSON() => (await AccountManager.AccountClient.ExecuteAsync(MakeRequest("https://accountsettings.roblox.com/v1/email"))).Content;

        /// <summary>The account's public profile, or null when Roblox did not give it.</summary>
        internal async Task<JToken> GetUserInfo()
        {
            RestResponse Response = await AccountManager.UsersClient.ExecuteAsync(MakeRequest($"https://users.roblox.com/v1/users/{RobloxId}"));

            return Response.StatusCode == HttpStatusCode.OK && Tools.TryParseJson(Response.Content, out JToken Info) ? Info : null;
        }

        /// <summary>How many Robux the account has; 0 when Roblox did not say.</summary>
        internal async Task<long> GetRobux() =>
            Whole(ReadObject((await AccountManager.EconClient.ExecuteAsync(MakeRequest($"https://economy.roblox.com/v1/users/{RobloxId}/currency"))).Content)?["robux"]);

        /// <summary>
        /// Changes who can join the account in games to the choice at this place in <see cref="JoinPrivacy.Choices"/>, and says how
        /// that went, once. Returns the place of what the account has afterwards, or -1 when that is not known.
        ///
        /// Two things about Roblox shape this. Nobody can be allowed to join who can't see that the account is online, so that
        /// setting may have to be widened first (and put back if it was for nothing). And an OK does not prove that a change was
        /// applied, so the setting is read again.
        /// </summary>
        public int SetFollowPrivacy(int Privacy)
        {
            if (Privacy < 0 || Privacy >= JoinPrivacy.Choices.Length) return -1;

            JoinPrivacy.State Before = JoinPrivacy.Read(this);
            int Unchanged = Before?.Join ?? -1;

            if (!MayChange(out string Token)) return Unchanged;

            (string Join, string Online, string Label) Wanted = JoinPrivacy.Choices[Privacy];
            bool Widened = false;

            if (Before?.OnlineTooNarrow(Privacy) == true)
            {
                string OnlineNow = JoinPrivacy.Choices[Before.Online].Label;

                if (Before.FirstNeeded(Privacy) is string First)
                {
                    Tell($"Roblox does not let more people join this account for now.\n\n{First}", MessageBoxIcon.Error);
                    return Unchanged;
                }

                if (JoinPrivacy.Show($"Only people who can see that this account is online can join it, and its online status is set to \"{OnlineNow}\".\n\nChange the online status to \"{Wanted.Label}\" as well?",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return Unchanged;

                RestResponse Opened = JoinPrivacy.Send(this, Token, JoinPrivacy.OnlineSetting, Wanted.Online);

                if (!Opened.IsSuccessful)
                {
                    Program.Logger.Warn($"Roblox did not change who sees {Username} online: [{StatusOf(Opened)}] {Opened.Content}");
                    Tell(RobloxRefusal(Opened, $"Roblox did not change this account's online status ({StatusOf(Opened)}), so who can join it was left as it was."), MessageBoxIcon.Error);
                    return Unchanged;
                }

                Widened = true;
            }

            RestResponse Sent = JoinPrivacy.Send(this, Token, JoinPrivacy.JoinSetting, Wanted.Join);
            bool Accepted = Sent.IsSuccessful;
            JoinPrivacy.State Seen = Accepted ? JoinPrivacy.ReadBack(this, Privacy) : JoinPrivacy.Read(this);
            int Now = Seen?.Join ?? (Accepted ? -1 : Unchanged);
            bool Applied = Accepted && Now == Privacy;
            string Notes = string.Empty;

            if (!Applied)
            {
                // The online status from before says nothing once it was changed, but what Roblox wants for a choice stays true
                string Reason = Seen?.OnlineTooNarrow(Privacy) == true ? $"Only people who can see that the account is online can join it, and its online status is set to \"{JoinPrivacy.Choices[Seen.Online].Label}\"."
                    : (Seen ?? Before)?.WhyNot(Privacy);

                if (Reason != null) Notes = "\n\n" + Reason;
            }

            if (Widened)
            {
                string Was = JoinPrivacy.Choices[Before.Online].Label;

                if (Applied || (Accepted && Now < 0)) Notes += $"\n\nIts online status was changed to \"{Wanted.Label}\" for this.";
                else
                    Notes += JoinPrivacy.Send(this, Token, JoinPrivacy.OnlineSetting, JoinPrivacy.Choices[Before.Online].Online).IsSuccessful
                        ? $"\n\nIts online status was put back to \"{Was}\"."
                        : $"\n\nIts online status could not be put back to \"{Was}\" and may still be \"{Wanted.Label}\". Check it on the Roblox site.";
            }

            if (!Accepted)
            {
                Program.Logger.Warn($"Roblox did not change who can join {Username}: [{StatusOf(Sent)}] {Sent.Content}");
                Tell(RobloxRefusal(Sent, $"Roblox did not change who can join this account ({StatusOf(Sent)}).{Notes}"), MessageBoxIcon.Error);
            }
            else if (Now < 0) Tell($"Roblox accepted the change, but the app could not check whether it was applied. Look at the account's privacy settings on the Roblox site.{Notes}", MessageBoxIcon.Warning);
            else if (!Applied) Tell($"Roblox accepted the change but did not apply it: who can join this account is still \"{JoinPrivacy.Choices[Now].Label}\".{Notes}", MessageBoxIcon.Error);
            else Tell($"Saved. Who can join this account in games: {Wanted.Label}.{Notes}", MessageBoxIcon.Information);

            return Now;
        }

        /// <summary>Changes the password on Roblox, which ends the sign-in as well, and says how it went.</summary>
        public bool ReplacePassword(string Current, string New)
        {
            if (!MayChange(out string Token)) return false;

            RestRequest Request = MakeChange("https://auth.roblox.com/v2/user/passwords/change", Token).AddParameter("currentPassword", Current).AddParameter("newPassword", New);
            string Sent = CookieRotation.CookieIn(Request, null);
            RestResponse Response = AccountManager.AuthClient.Execute(Request);

            if (Response.StatusCode != HttpStatusCode.OK)
            {
                Tell(RobloxRefusal(Response, "Failed to change password!"), MessageBoxIcon.Error);
                return false;
            }

            Password = AccountManager.General.Get<bool>("SavePasswords") ? New : string.Empty;

            if (TakeNewCookie(Request, Sent)) Tell("Password changed!", MessageBoxIcon.Information);
            else Tell("Password changed!\n\nRoblox did not send a new sign-in with it, so this account may have to be signed in again.", MessageBoxIcon.Warning);

            return true;
        }

        /// <summary>
        /// After a request that ends the sign-in it was sent with: keeps the new one Roblox gave and saves it. False when there
        /// is none. <see cref="CookieRotation"/> may have stored it already, and an account that was signed in again or removed
        /// meanwhile is left as it is.
        /// </summary>
        private bool TakeNewCookie(RestRequest Request, string Sent)
        {
            string Fresh = CookieRotation.CookieIn(Request, Sent); // not simply the one in the jar: the one that was sent is still there too
            bool Changed;

            lock (this)
            {
                if (Fresh != null && Fresh != Sent && SignInCookie == Sent)
                {
                    SignInCookie = Fresh;
                    RequestToken = null; // it went with the old one
                }

                Changed = SignInCookie != Sent;
            }

            if (Changed) AccountManager.RequestSave(true);
            else Program.Logger.Warn($"Roblox ended {Username}'s sign-in but sent no new one");

            return Changed;
        }

        /// <summary>Changes the email address on Roblox and says how it went.</summary>
        public bool ReplaceEmail(string Password, string NewEmail)
        {
            if (!MayChange(out string Token)) return false;

            RestResponse Response = AccountManager.AccountClient.Execute(MakeChange("https://accountsettings.roblox.com/v1/email", Token).AddParameter("password", Password).AddParameter("emailAddress", NewEmail));
            bool Changed = Response.StatusCode == HttpStatusCode.OK;

            if (Changed) Tell("Email changed!", MessageBoxIcon.Information);
            else Tell(RobloxRefusal(Response, "Failed to change email, maybe your password is incorrect!"), MessageBoxIcon.Error);

            return Changed;
        }

        /// <summary>Signs the account out everywhere else. Roblox gives a new cookie for it and ends the old one. Quiet: nobody is there, so nothing is shown.</summary>
        public bool EndOtherSessions(bool Quiet = false)
        {
            if (!MayChange(out string Token, Quiet)) return false;

            RestRequest Request = MakeChange("https://auth.roblox.com/v2/logoutfromallsessionsandreauthenticate", Token).AddStringBody("{}", ContentType.Json);
            string Sent = CookieRotation.CookieIn(Request, null);
            RestResponse Response = AccountManager.AuthClient.Execute(Request);

            bool Ended = Response.IsSuccessful, Kept = Ended && TakeNewCookie(Request, Sent);

            if (!Ended) Program.Logger.Warn($"Roblox did not sign {Username} out of its other sessions: {StatusOf(Response)}");

            if (Quiet) return Ended;

            if (!Ended) Tell("Failed to log out of other sessions!", MessageBoxIcon.Error);
            else
            {
                if (!Kept) Tell("Roblox did not send a new sign-in, so this account may need to be signed in again.", MessageBoxIcon.Warning);

                Tell("Signed out of all other sessions!", MessageBoxIcon.Information);
            }

            return Ended;
        }

        #endregion

        #region Blocking

        /// <summary>Blocks a user, or unblocks one who is blocked. Returns whether the user is blocked now. Throws with what to tell the user when it does not work.</summary>
        public bool SwitchBlock(string Name)
        {
            if (!SettingsAreOpen(Quiet: true)) throw new Exception("Pin is Locked!");

            long Id = AccountManager.FindUserId(Name).Id;

            if (Id < 0) throw new Exception($"Failed to obtain UserId of {Name}!");

            RestResponse Listed = ReadBlockedList(out List<string> Ids);

            if (!Listed.IsSuccessful) throw new Exception(RobloxRefusal(Listed, $"Roblox did not give the list of blocked users ({StatusOf(Listed)})."));

            string User = Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool Block = !Ids.Contains(User);
            RestResponse Changed = SetBlocked(User, Block, MayChange: true);

            if (!Changed.IsSuccessful) throw new Exception(RobloxRefusal(Changed, $"Roblox refused it ({StatusOf(Changed)})."));

            return Block;
        }

        /// <summary>Blocks or unblocks a user and returns Roblox's answer, whatever it is. Throws when the request can't be made.</summary>
        /// <param name="MayChange">The caller has made sure that the account's settings may be changed.</param>
        public RestResponse SetBlocked(string User, bool Block, bool MayChange = false)
        {
            if (!AccountManager.IsUserId(User)) throw new ArgumentException("Invalid UserId"); // it goes into the address, so it must not be able to change that
            if (!(MayChange || SettingsAreOpen(Quiet: true))) throw new Exception("Pin Locked");
            if (!TryGetToken(out string Token)) throw new Exception("Invalid X-CSRF-Token"); // one that is a few minutes old will do, or unblocking everyone asks for one each

            RestResponse Response = AccountManager.ApisClient.Execute(WithToken(MakeTrackedRequest($"https://apis.roblox.com/user-blocking-api/v1/users/{User}/{(Block ? "block-user" : "unblock-user")}", Method.Post), Token)
                .AddStringBody("{}", ContentType.Json));

            Program.Logger.Info($"{(Block ? "Blocking" : "Unblocking")} user {User} as {Username}: {StatusOf(Response)}");

            if (Response.StatusCode == HttpStatusCode.Forbidden) RequestTokenAt = DateTime.MinValue; // it may be the token: the next one is new

            return Response;
        }

        /// <summary>Starts unblocking everyone the account has blocked, which goes on in the background. Answer says what happens, in the web API's words.</summary>
        public (bool Started, string Answer) StartUnblockingAll()
        {
            if (!SettingsAreOpen(Quiet: true)) return (false, "Pin is Locked");
            if (!ReadBlockedList(out List<string> Ids).IsSuccessful) return (false, "Failed to unblock everyone");

            if (Interlocked.Exchange(ref Unblocking, 1) == 0) // or that is still going on: twice at once only meets Roblox's limit sooner
                _ = Task.Run(async () =>
                {
                    try { await UnblockAll(Ids); }
                    finally { Volatile.Write(ref Unblocking, 0); }
                });

            return (true, "Unblocking Everyone");
        }

        private int Unblocking;

        private async Task UnblockAll(List<string> Ids)
        {
            bool Unblock(string Id)
            {
                try { return SetBlocked(Id, false, MayChange: true).IsSuccessful; }
                catch (Exception x)
                {
                    Program.Logger.Error($"{Username} could not unblock user {Id}: {x.Message}");
                    return false;
                }
            }

            int Left = 0;

            foreach (string Id in Ids)
            {
                if (Program.Closed) return;
                if (Unblock(Id)) continue;

                await Task.Delay(20000); // Roblox limits how many can be unblocked in a row

                if (Unblock(Id)) continue;

                bool Locked;

                try { Locked = !SettingsAreOpen(Quiet: true); }
                catch (Exception x) { Program.Logger.Error($"{Username}'s PIN could not be checked: {x.Message}"); Locked = false; }

                if (Locked)
                {
                    Program.Logger.Warn($"Stopped unblocking everyone for {Username}: its settings are locked, or it is signed out");
                    return;
                }

                Left++;
            }

            if (Left > 0) Program.Logger.Warn($"{Left} of {Ids.Count} users could not be unblocked for {Username}");
        }

        /// <summary>
        /// The ids of everyone the account has blocked. Returns Roblox's last answer: when that is a refusal, the ids found so far
        /// are not all of them.
        /// </summary>
        public RestResponse GetBlockedList(out List<string> Ids) => SettingsAreOpen(Quiet: true) ? ReadBlockedList(out Ids) : throw new Exception("Pin is Locked");

        private RestResponse ReadBlockedList(out List<string> Ids)
        {
            HashSet<string> Found = new HashSet<string>(), Asked = new HashSet<string>();
            string Cursor = string.Empty;

            Ids = new List<string>();

            while (true)
            {
                Asked.Add(Cursor);

                // Both are required, also the empty cursor of the first page
                RestResponse Page = AccountManager.ApisClient.Execute(MakeTrackedRequest($"https://apis.roblox.com/user-blocking-api/v1/users/get-blocked-users?cursor={Uri.EscapeDataString(Cursor)}&count=50"));

                if (!Page.IsSuccessful)
                {
                    Program.Logger.Warn($"Roblox did not give all users {Username} has blocked: [{StatusOf(Page)}] {Page.Content}");
                    return Page;
                }

                foreach (string Id in BlockedIds(Page.Content))
                    if (Found.Add(Id)) Ids.Add(Id);

                Cursor = (ReadObject(Page.Content)?["data"] as JObject)?["cursor"]?.ToString() ?? string.Empty;

                if (Cursor.Length == 0 || Asked.Contains(Cursor)) return Page;
            }
        }

        /// <summary>
        /// The user ids in a blocked-users answer. Roblox's new list isn't documented, so each shape it has used is read:
        /// a list of ids ("blockedUserIds"), or of users ("blockedUsers" / "data", each with "blockedUserId", "userId" or "id").
        /// </summary>
        internal static List<string> BlockedIds(string Content)
        {
            List<string> Ids = new List<string>();

            if (!Tools.TryParseJson(Content ?? string.Empty, out JToken Answer) || !(Answer is JObject List)) return Ids;
            if (List["data"] is JObject Inner) List = Inner; // { "data": { "blockedUserIds": [...] } }

            foreach (string Name in new[] { "blockedUserIds", "blockedUsers", "data" })
            {
                if (!(List[Name] is JArray Items)) continue;

                foreach (JToken Item in Items)
                {
                    JToken Id = Item is JObject User ? User["blockedUserId"] ?? User["userId"] ?? User["id"] : Item;

                    // a number, or a number written as text; anything else is not an id
                    if (Id != null && (Id.Type == JTokenType.Integer || Id.Type == JTokenType.String) && long.TryParse(Id.ToString(), out long Parsed) && Parsed > 0)
                        Ids.Add(Parsed.ToString());
                }

                break;
            }

            return Ids;
        }

        #endregion

        /// <summary>
        /// Gives the account a browser tracker id no other account has. Its Roblox instances are told apart by this id,
        /// so two accounts sharing one (copied or imported account data) had their windows, settings and
        /// "close last process" mixed up.
        /// </summary>
        private void EnsureOwnTracker()
        {
            lock (ChoosingTracker) ChooseTracker();
        }

        // It goes into the launch link as it is, and account data from elsewhere can hold any text
        private static bool IsTracker(string Id) => Id is { Length: > 0 and <= 20 } && Id.All(char.IsAsciiDigit);

        private static readonly object ChoosingTracker = new object(); // a launch and a settings request at once must not give it two

        private void ChooseTracker()
        {
            Account[] Listed = AccountManager.AccountsSnapshot();

            // The same account listed twice may keep one id: whichever copy its Roblox belongs to, it is this account's
            bool Taken(string Id) => Array.Exists(Listed, Each => Each != null && Each != this && Each.TrackerId == Id && (RobloxId <= 0 || Each.RobloxId != RobloxId));

            bool Shared = IsTracker(TrackerId);

            if (Shared && !Taken(TrackerId)) return;

            string Chosen;

            do Chosen = $"{Random.Shared.Next(100000, 175000)}{Random.Shared.Next(100000, 900000)}";
            while (Taken(Chosen));

            TrackerId = Chosen;

            if (Shared) Program.Logger.Info($"{Username} had the same browser tracker id as another account (copied account data has that), so it got its own");

            AccountManager.RequestSave();
        }

        /// <summary>
        /// Tells the launch queue it may start the next account once Roblox has a window, has exited, or a minute has passed.
        /// A Roblox that exits at once may have handed the launch to Roblox's background process: the queue waits until
        /// that is known, so the next launch can't be mistaken for this one.
        /// </summary>
        private static async Task SignalWhenStarted(Process Launcher, int Turn, RobloxBackground.Snapshot Background, Account For, Action<bool> Started = null)
        {
            bool Window = false, Exited = false;

            try
            {
                Stopwatch Waited = Stopwatch.StartNew();

                while (Launcher != null && Waited.Elapsed < TimeSpan.FromMinutes(1))
                {
                    Launcher.Refresh();

                    if (Launcher.HasExited) { Exited = true; break; }
                    if (Launcher.MainWindowHandle != IntPtr.Zero) { Window = true; break; }

                    await Task.Delay(100);
                }

                if (Exited) Window = await RobloxBackground.AfterEarlyExit(Launcher, Background, For);
                if (Window) RobloxBackground.LaunchWorked();
            }
            catch (Exception x) { Program.Logger.Error($"Could not follow {For?.Username}'s Roblox after launching it: {x.Message}"); } // the process may already be gone
            finally
            {
                Launcher?.Dispose();
                AccountManager.Instance.NextAccount(Turn);

                try { Started?.Invoke(Window); } catch { }
            }
        }

        /// <summary>
        /// Books the account into a server without starting Roblox: it lands there when it next joins the game. This also works
        /// for places that can't be launched into directly. Blocking. Answer is what to show or send back.
        /// </summary>
        public (bool Booked, string Answer) BookServer(long PlaceID, string JobID)
        {
            if (!TryGetToken(out string Token)) return (false, NoToken(Token));

            RestResponse Response = AccountManager.GameJoinClient.Execute(MakePost("https://gamejoin.roblox.com/v1/join-game-instance", Token).AddJsonBody(new { gameId = JobID, placeId = PlaceID }));

            if (Response.StatusCode == HttpStatusCode.OK) return (true, JoinAnswer(Response));

            // It may be the token that is refused: the next call asks for a new one. A server that is full says nothing about it
            if (Response.StatusCode == HttpStatusCode.Forbidden || Response.StatusCode == HttpStatusCode.Unauthorized) RequestTokenAt = DateTime.MinValue;

            return (false, $"Failed {Response.StatusCode}: {Response.Content} {Response.ErrorMessage}");
        }

        private static string JoinAnswer(RestResponse Response)
        {
            JObject Answer = ReadObject(Response.Content);

            if (Answer?["joinScriptUrl"] is JToken Script && Script.Type != JTokenType.Null) return "Success";

            // Without the address of a join script, the answer says why there is none. What signs in to the server stays here: this goes out through the web API
            bool Secret = false;

            foreach (string Name in new[] { "authenticationTicket", "joinScript" })
                if (Answer?[Name] is JToken Value && Value.Type != JTokenType.Null) Secret |= Answer.Remove(Name);

            return Secret ? Answer.ToString(Formatting.None) : Response.Content;
        }

        /// <summary>Sends a user a friend request. Whether Roblox took it.</summary>
        public bool Befriend(string Name)
        {
            long Id = AccountManager.FindUserId(Name).Id;

            return Id >= 0 && TryFetchToken(out string Token)
                && AccountManager.FriendsClient.Execute(MakePost($"https://friends.roblox.com/v1/users/{Id}/request-friendship", Token).AddStringBody("{}", ContentType.Json)).StatusCode == HttpStatusCode.OK;
        }

        /// <summary>Changes the display name on Roblox. Throws with what to tell the user when Roblox refuses it.</summary>
        public void ChangeDisplayName(string To)
        {
            if (!TryFetchToken(out string Token)) throw new Exception($"Invalid Account Session!\n{Token}");

            RestResponse Response = AccountManager.UsersClient.Execute(WithToken(MakeRequest($"https://users.roblox.com/v1/users/{RobloxId}/display-names", Method.Patch), Token)
                .AddJsonBody(new { newDisplayName = To }));

            if (Response.StatusCode == HttpStatusCode.OK) return;

            string Reason = ReadObject(Response.Content)?["errors"] is JArray { Count: > 0 } Errors ? Words((Errors[0] as JObject)?["message"]) : null;

            throw new Exception(string.IsNullOrWhiteSpace(Reason) ? $"Something went wrong\n{StatusOf(Response)} {(Response.StatusCode == 0 ? Response.ErrorMessage : Response.Content)}" : Reason);
        }

        /// <summary>Puts on an avatar, given as avatar.roblox.com describes one. Each part it has is sent on its own; one that is refused does not stop the others. Blocking.</summary>
        public void WearAvatar(string Described)
        {
            if (!(ReadObject(Described) is JObject Avatar) || !TryFetchToken(out string Token)) return;

            RestResponse Send(string Path, JToken Body)
            {
                RestResponse Response = AccountManager.AvatarClient.Execute(MakePost(Path, Token).AddStringBody(Body.ToString(Formatting.None), ContentType.Json));

                if (!Response.IsSuccessful) Program.Logger.Warn($"Roblox refused {Path} for {Username}: [{StatusOf(Response)}] {Response.Content}");

                return Response;
            }

            JToken Part(string Name) => Avatar[Name] is JToken Found && Found.Type != JTokenType.Null ? Found : null;

            if (Part("playerAvatarType") is JToken Kind) Send("v1/avatar/set-player-avatar-type", new JObject { ["playerAvatarType"] = Kind });
            if ((Part("scales") ?? Part("scale")) is JToken Scales) Send("v1/avatar/set-scales", Scales);
            if (Part("bodyColors") is JToken Colors) Send("v1/avatar/set-body-colors", Colors);

            if (!(Part("assets") is JToken Assets)) return;

            RestResponse Worn = Send("v2/avatar/set-wearing-assets", new JObject { ["assets"] = Assets });

            if (!Worn.IsSuccessful || !(ReadObject(Worn.Content)?["invalidAssetIds"] is JArray Invalid)) return;

            long[] Missing = Invalid.Select(Whole).Where(Id => Id > 0).ToArray();

            if (Missing.Length > 0)
                Ui.Post(() =>
                {
                    MissingShown?.Close(); // one for each account: a script may put on avatars all day
                    MissingShown = new MissingAssetsDialog(this, Missing) { Owner = Ui.ActiveWindow };
                    MissingShown.Closed += (sender, e) => { if (MissingShown == sender) MissingShown = null; };
                    MissingShown.Show();
                });
        }

        private MissingAssetsDialog MissingShown; // interface thread

        /// <summary>
        /// Signs another device in to this account with the code it shows. Null: done. Empty: the user said no. Otherwise: what went wrong.
        /// </summary>
        public async Task<string> ApproveDevice(string Code)
        {
            Code = (Code ?? string.Empty).Trim();

            if (Code.Length != 6) return "Quick Log In codes are 6 characters long.";

            string Token = null;

            if (!await Task.Run(() => TryFetchToken(out Token))) return "This account's session has expired. Sign in to it again.";

            Task<RestResponse> Send(string Step) => AccountManager.ApisClient.ExecuteAsync(MakePost("https://apis.roblox.com/auth-token-service/v1/login/" + Step, Token)
                .AddJsonBody(new { code = Code }));

            RestResponse Entered = await Send("enterCode");

            if (!Entered.IsSuccessful || !(ReadObject(Entered.Content) is JObject Device)) return RobloxRefusal(Entered, "Roblox did not accept the code. It may have expired: get a new one on the other device.");

            // Without line breaks, or a device's name could add a line of its own to the question
            string Shown(string Name) => Words(Device[Name]) is string Text && !string.IsNullOrWhiteSpace(Text)
                ? new string(Text.Take(100).Select(Each => char.IsControl(Each) || Each is '\u2028' or '\u2029' ? ' ' : Each).ToArray()) : "Unknown";

            // The user's only protection against a code that somebody else sent them, so it is asked every time and a "yes" is never remembered
            if (!Questions.Ask("Quick Log In", "Please confirm you are logging in with this device", $"Device: {Shown("deviceInfo")}\nLocation: {Shown("location")}", MayRemember: false)) return string.Empty;

            RestResponse Confirmed = await Send("validateCode");

            return Confirmed.IsSuccessful ? null : RobloxRefusal(Confirmed, "Roblox did not sign the other device in.");
        }

        /// <summary>The message Roblox gave with a refused request, or Fallback when it gave none.</summary>
        private static string RobloxRefusal(RestResponse Response, string Fallback)
        {
            try
            {
                if (Response?.Content != null && Response.Content.TrimStart().StartsWith("{"))
                {
                    // Older addresses answer {"errors":[{"code","message"}]}, newer ones {"code","message"}
                    JObject Answer = JObject.Parse(Response.Content);
                    JToken Error = Answer["errors"] is JArray { Count: > 0 } Errors ? Errors[0] : Answer;
                    string Message = Error is JObject ? Error["message"]?.ToString() : null;

                    if (string.IsNullOrWhiteSpace(Message) && Error is JObject && Error["code"]?.Type == JTokenType.String) Message = Error["code"].ToString(); // a number says nothing to anyone
                    if (!string.IsNullOrWhiteSpace(Message)) return $"{Fallback}\n\nRoblox said: {Message.Trim()}";
                }
            }
            catch (Exception) { } // not the usual error shape; the fallback says enough

            // Some addresses answer with just a sentence in quotes
            if (Tools.TryParseJson(Response?.Content ?? string.Empty, out JToken Plain) && Plain?.Type == JTokenType.String && Plain.ToString().Trim() is { Length: > 0 and <= 300 } Said)
                return $"{Fallback}\n\nRoblox said: {Said}";

            return Response?.ErrorException != null && Response.StatusCode == 0 ? $"{Fallback}\n\n{Response.ErrorException.Message}" : Fallback;
        }

        public string GetField(string Name) => SavedValues.TryGetValue(Name, out string Value) && Value != null ? Value : string.Empty;
        public void RemoveField(string Name) => SetField(Name, null);

        /// <summary><see cref="ChangeField"/>, and saves it.</summary>
        public void SetField(string Name, string Value)
        {
            ChangeField(Name, Value);
            AccountManager.RequestSave();
        }

        private static readonly object ChangingFields = new object();

        /// <summary>
        /// Changes a field without saving; null removes it. The web server, the Watcher and the window change fields on their own
        /// threads while a save may be reading them, so a changed copy takes the place of the old list, which stays as it is.
        /// </summary>
        internal void ChangeField(string Name, string Value)
        {
            lock (ChangingFields)
            {
                Dictionary<string, string> Changed = new(SavedValues);

                if (Value == null) Changed.Remove(Name);
                else Changed[Name] = Value;

                SavedValues = Changed;
            }
        }
    }
}
