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
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using System.ComponentModel;

namespace RBX_Alt_Manager
{
    public class Account : INotifyPropertyChanged
    {
        /// <summary>Raised when something the interface shows about this account changes. May come from any thread.</summary>
        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Tells the interface to redraw this account. Leave the name out to refresh everything shown about it.</summary>
        public void NotifyChanged(string Property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        private DateTime _LastUse;
        private UserPresence _Presence;

        public bool Valid;
        public string SecurityToken;
        public string Username { get; set; }
        public DateTime LastUse { get => _LastUse; set { _LastUse = value; NotifyChanged(nameof(LastUse)); } }
        private string _DisplayName;
        /// <summary>The name Roblox shows for the account, which its owner can change. Looked up for the account cards; empty until then.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string DisplayName { get => _DisplayName; set { if (_DisplayName == value) return; _DisplayName = value; NotifyChanged(nameof(DisplayName)); } }
        private string _Alias = "";
        private string _Description = "";
        private string _Password = "";
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Group { get; set; } = "Default";
        /// <summary>Kept off the main account list and shown on its Hidden tab instead. Change it through UI.HiddenAccounts, which also covers whole groups.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Hidden { get; set; }
        /// <summary>"Rejoin if Roblox Crashes" (Classes.AutoRejoin). Call ClientMonitor.LoadSetting after changing it.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool AutoRejoin { get; set; }
        public long UserID;
        public Dictionary<string, string> Fields = new Dictionary<string, string>();
        public DateTime LastAttemptedRefresh;
        [JsonIgnore] public DateTime PinUnlocked;
        [JsonIgnore] public DateTime TokenSet;
        /// <summary>When the user last launched this account themself (UTC): a schedule does not close that game.</summary>
        [JsonIgnore] public DateTime LaunchedByUserAt;
        /// <summary>When a schedule last launched it (UTC): an earlier schedule does not close that game.</summary>
        [JsonIgnore] public DateTime LaunchedByScheduleAt;
        /// <summary>A schedule, a rule or the user on the phone closed its game, so Account Control's auto relaunch leaves it closed until something launches it again.</summary>
        [JsonIgnore] public bool ClosedBySchedule;
        /// <summary>When the app last started or closed its Roblox itself (UTC): an ending around then, or before it, is not one to rejoin after.</summary>
        [JsonIgnore] public DateTime StartedOrClosedAt;
        [JsonIgnore] public string CSRFToken;
        /// <summary>The cookie <see cref="CSRFToken"/> was fetched with: a token from before a cookie renewal is not reused.</summary>
        [JsonIgnore] private string TokenCookie;

        /// <summary>When Roblox last said this account lets anyone invite it to private servers; launches in the next few minutes skip asking again.</summary>
        [JsonIgnore] private DateTime PrivateServerInvitesOpenAt;
        private static readonly TimeSpan PrivateServerInvitesAge = TimeSpan.FromMinutes(5);

        /// <summary>Access codes read from private-server link pages, by place and link code, so every account launched into one link reads the page once.</summary>
        private static readonly Dictionary<(long, string), (string Code, DateTime Read)> LinkAccessCodes = new Dictionary<(long, string), (string, DateTime)>();
        private static readonly TimeSpan LinkAccessCodeAge = TimeSpan.FromMinutes(5); // a link whose server was remade works again after this

        /// <summary>How long a fetched security token is reused for launches before a new one is asked for.</summary>
        private static readonly TimeSpan TokenReuse = TimeSpan.FromMinutes(5);
        [JsonIgnore] public UserPresence Presence { get => _Presence; set { _Presence = value; NotifyChanged(nameof(Presence)); } }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        public string BrowserTrackerID;

        /// <summary>True while the account has no cookie: it was imported by name only and its owner has not signed in to it here yet.</summary>
        [JsonIgnore] public bool NeedsLogin => string.IsNullOrEmpty(SecurityToken);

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

        public string Alias
        {
            get => _Alias;
            set
            {
                if (value == null || value.Length > MaxAliasLength)
                    return;

                _Alias = value;
                NotifyChanged(nameof(Alias));
                AccountManager.SaveAccounts();
            }
        }
        public string Description
        {
            get => _Description;
            set
            {
                if (value == null || value.Length > MaxDescriptionLength)
                    return;

                _Description = value;
                NotifyChanged(nameof(Description));
                AccountManager.SaveAccounts();
            }
        }
        public string Password
        {
            get => _Password;
            set
            {
                if (value == null || value.Length > 5000)
                    return;

                _Password = value;
                AccountManager.SaveAccounts();
            }
        }

        public Account() { }

        /// <summary>An account of another PC in the team (Nexus/TeamLink.cs): what it is called, and nothing to sign in with. It is in no list and never saved.</summary>
        internal static Account OnAnotherPc(string Username, long UserID, string Group, string Alias, string Description) =>
            new Account { Username = Username, UserID = UserID, Group = Group, _Alias = Alias, _Description = Description };

        public Account(string Cookie, string AccountJSON = null)
        {
            SecurityToken = Cookie;

            if (AccountJSON == null)
            {
                RestRequest Me = MakeRequest("my/account/json", Method.Get);

                AccountJSON = AccountManager.MainClient.Execute(Me).Content;

                SecurityToken = CookieRotation.Newest(Me, Cookie); // Roblox may have renewed it in that very reply; no listed account has it yet
            }

            if (!string.IsNullOrEmpty(AccountJSON) && Utilities.TryParseJson(AccountJSON, out AccountJson Data))
            {
                Username = Data.Name;
                UserID = Data.UserId;
                DisplayName = Data.DisplayName;

                Valid = true;

                LastUse = DateTime.Now;

                AccountManager.LastValidAccount = this;
            }
        }

        /// <summary>For an account that was removed for good: nothing that still holds it can sign in as it.</summary>
        internal void ForgetSignIn()
        {
            lock (this) SecurityToken = TokenCookie = CSRFToken = null; // the lock a cookie renewal takes

            _Password = string.Empty; // not through Password: there is nothing to save
        }

        public RestRequest MakeRequest(string url, Method method = Method.Get) => NeedsLogin ? new RestRequest(url, method) : new RestRequest(url, method).AddCookie(".ROBLOSECURITY", SecurityToken, "/", ".roblox.com");

        /// <summary>
        /// A request for the parts of apis.roblox.com that also want the browser id every web browser has as a cookie
        /// (user settings, blocking): without it they answer 400 "BrowserTrackerID is missing or invalid". It is the id the
        /// account's games are launched with.
        /// </summary>
        public RestRequest MakeTrackedRequest(string url, Method method = Method.Get)
        {
            if (NeedsLogin) return MakeRequest(url, method);
            if (string.IsNullOrEmpty(BrowserTrackerID)) EnsureOwnTrackerID(); // a shared one is left to the next launch: its open games are known by it

            return MakeRequest(url, method).AddCookie("RBXEventTrackerV2", $"browserid={BrowserTrackerID}", "/", ".roblox.com");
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

                Wait += TimeSpan.FromMilliseconds(Retries.Next(0, 400)); // accounts that hit the limit together do not all come back together

                Program.Logger.Info($"Roblox answered {(Status == 0 ? Response.ErrorException?.Message : Status.ToString())} when {Username} asked for {What}; trying again in {Wait.TotalSeconds:0.#}s ({Attempt} of {Tries - 1})");

                Thread.Sleep(Wait);
            }
        }

        private static readonly Random Retries = new Random();

        public bool GetAuthTicket(out string Ticket) => GetAuthTicket(out Ticket, out _);

        /// <summary>Asks Roblox for a one-time launch ticket. On failure, Failure holds Roblox's reply so the user sees why.</summary>
        public bool GetAuthTicket(out string Ticket, out string Failure) => GetAuthTicket(out Ticket, out Failure, null);

        /// <summary>As GetAuthTicket, using a security token the caller has just fetched instead of asking Roblox for another.</summary>
        public bool GetAuthTicket(out string Ticket, out string Failure, string KnownToken)
        {
            Ticket = string.Empty;

            string Token = KnownToken;

            if (string.IsNullOrEmpty(Token) && !GetLaunchToken(out Token))
            {
                Failure = Token;
                return false;
            }

            Failure = string.Empty;

            bool Unauthorized = false;

            for (int Attempt = 0; Attempt < 2; Attempt++)
            {
                // Sent the way the Roblox website sends it when you press Play
                RestRequest request = MakeRequest("v1/authentication-ticket/", Method.Post)
                    .AddHeader("X-CSRF-TOKEN", Token)
                    .AddHeader("Referer", "https://www.roblox.com/")
                    .AddHeader("Origin", "https://www.roblox.com")
                    .AddHeader("RBXAuthenticationNegotiation", "1")
                    .AddHeader("User-Agent", Http.UserAgent)
                    .AddStringBody("{}", ContentType.Json);

                RestResponse response = ExecuteRetrying(request, "the launch ticket");

                string Header(string Name) => response.Headers?.FirstOrDefault(x => string.Equals(x.Name, Name, StringComparison.OrdinalIgnoreCase))?.Value as string;

                string Fetched = Header("rbx-authentication-ticket");

                if (!string.IsNullOrEmpty(Fetched))
                {
                    Ticket = Fetched;
                    LastUse = DateTime.Now;

                    AccountManager.Used(this);
                    AccountManager.SaveAccounts(); // fetching a new token used to save this; with a reused token, the ticket does

                    return true;
                }

                Failure = response.ErrorException != null
                    ? response.ErrorException.Message
                    : $"[{(int)response.StatusCode} {response.StatusCode}] {response.Content}";

                Unauthorized = response.StatusCode == HttpStatusCode.Unauthorized;

                // Roblox rejects a token it has since replaced and hands back the new one with the 403: try once more with it
                string NewToken = Header("x-csrf-token");

                if (response.StatusCode == HttpStatusCode.Forbidden && !string.IsNullOrEmpty(NewToken) && NewToken != Token)
                {
                    Token = CSRFToken = NewToken;
                    TokenSet = DateTime.Now;
                    TokenCookie = SecurityToken;
                    continue;
                }

                break;
            }

            Program.Logger.Error($"Failed to get an authentication ticket for {Username}: {Failure}");

            if (Unauthorized) ClientAlerts.SignedOut(this);

            TokenSet = DateTime.MinValue; // the next launch asks for a fresh token instead of reusing this one

            return false;
        }

        /// <summary>
        /// The security token for a launch: the one fetched in the last few minutes for this cookie, or a new one. A launch
        /// used to ask Roblox for a new token every time, one round-trip more than needed. Reusing it is safe because
        /// <see cref="GetAuthTicket(out string, out string, string)"/> takes the new token Roblox hands back with a 403 and
        /// tries again, so a token Roblox has since replaced costs the same two requests as before.
        /// </summary>
        public bool GetLaunchToken(out string Result)
        {
            string Cached = CSRFToken;
            DateTime Now = DateTime.Now;

            if (!NeedsLogin && !string.IsNullOrEmpty(Cached) && TokenCookie == SecurityToken && Now >= TokenSet && Now - TokenSet < TokenReuse)
            {
                Result = Cached;
                return true;
            }

            return GetCSRFToken(out Result);
        }

        public bool GetCSRFToken(out string Result)
        {
#if DEBUG
            // For tests/AccountControl, whose made-up accounts cannot sign in
            if (Environment.GetEnvironmentVariable("RAM_TEST_SIGNED_IN") == "1") { Result = "test"; return true; }
#endif

            if (NeedsLogin)
            {
                Result = NeedsLoginMessage;
                return false;
            }

            RestRequest request = MakeRequest("v1/authentication-ticket/", Method.Post).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

            RestResponse response = ExecuteRetrying(request, "a security token");

            if (response.StatusCode != HttpStatusCode.Forbidden)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized) ClientAlerts.SignedOut(this);

                Result = $"[{(int)response.StatusCode} {response.StatusCode}] {response.Content}";
                return false;
            }

            Parameter result = response.Headers.FirstOrDefault(x => x.Name == "x-csrf-token");

            string Token = string.Empty;

            if (result != null)
            {
                Token = (string)result.Value;
                LastUse = DateTime.Now;

                AccountManager.Used(this);
                AccountManager.SaveAccounts();
            }

            CSRFToken = Token;
            TokenSet = DateTime.Now;
            TokenCookie = SecurityToken;
            Result = Token;

            return !string.IsNullOrEmpty(Result);
        }

        public bool CheckPin(bool Internal = false)
        {
            if (!GetCSRFToken(out _))
            {
                if (!Internal) MessageBox.Show("Invalid Account Session!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return false;
            }

            if (DateTime.Now < PinUnlocked)
                return true;

            RestRequest request = MakeRequest("v1/account/pin/", Method.Get).AddHeader("Referer", "https://www.roblox.com/");

            RestResponse response = AccountManager.AuthClient.Execute(request);

            // Roblox no longer has account PINs and is removing this address: gone means there is no PIN to unlock
            if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Gone) return true;

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                JObject pinInfo = JObject.Parse(response.Content);

                if (!pinInfo["isEnabled"].Value<bool>() || (pinInfo["unlockedUntil"].Type != JTokenType.Null && pinInfo["unlockedUntil"].Value<int>() > 0)) return true;
            }

            if (!Internal) MessageBox.Show("Pin required!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool UnlockPin(string Pin)
        {
            if (Pin == null || Pin.Length != 4)
            {
                MessageBox.Show("The PIN is 4 digits.", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);

                return false;
            }

            if (CheckPin(true))
            {
                MessageBox.Show("The account's settings are already unlocked, or it has no PIN.", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            if (!GetCSRFToken(out string Token))
            {
                MessageBox.Show("Invalid Account Session!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return false;
            }

            RestRequest request = MakeRequest("v1/account/pin/unlock", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("pin", Pin);

            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                JObject pinInfo = JObject.Parse(response.Content);

                if (pinInfo["isEnabled"].Value<bool>() && pinInfo["unlockedUntil"].Value<int>() > 0)
                    PinUnlocked = DateTime.Now.AddSeconds(pinInfo["unlockedUntil"].Value<int>());

                if (PinUnlocked > DateTime.Now)
                {
                    MessageBox.Show("Pin unlocked for 5 minutes", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                    return true;
                }
            }

            MessageBox.Show(RobloxRefusal(response, "The PIN could not be unlocked. Check it and try again."), "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public async Task<string> GetEmailJSON()
        {
            RestRequest DataRequest = MakeRequest("v1/email", Method.Get);

            RestResponse response = await AccountManager.AccountClient.ExecuteAsync(DataRequest);

            return response.Content;
        }

        public async Task<JToken> GetUserInfo()
        {
            RestRequest DataRequest = MakeRequest($"v1/users/{UserID}", Method.Get);

            RestResponse response = await AccountManager.UsersClient.ExecuteAsync(DataRequest);

            if (response.StatusCode == HttpStatusCode.OK && Utilities.TryParseJson(response.Content, out JToken Data))
                return Data;

            return null;
        }

        // Roblox retired www.roblox.com/mobileapi/userinfo (404); the balance now comes from economy.roblox.com
        public async Task<long> GetRobux()
        {
            RestResponse response = await AccountManager.EconClient.ExecuteAsync(MakeRequest($"v1/users/{UserID}/currency", Method.Get));

            if (response.StatusCode == HttpStatusCode.OK && Utilities.TryParseJson(response.Content, out JToken Data))
                return Data?["robux"]?.Value<long?>() ?? 0;

            return 0;
        }

        /// <summary>
        /// Changes who can join this account in games and checks that Roblox applied it. Returns the setting the account has
        /// afterwards, as a place in <see cref="JoinPrivacy.Choices"/>, or -1 when that is not known.
        /// </summary>
        public int SetFollowPrivacy(int Privacy)
        {
            void Tell(string Text, MessageBoxIcon Icon) => JoinPrivacy.Show(Text, MessageBoxButtons.OK, Icon);

            if (Privacy < 0 || Privacy >= JoinPrivacy.Choices.Length) return -1;

            JoinPrivacy.State Before = JoinPrivacy.Read(this);
            int Unchanged = Before?.Join ?? -1;

            if (!CheckPin()) return Unchanged;
            if (!GetCSRFToken(out string Token)) return Unchanged;

            var Wanted = JoinPrivacy.Choices[Privacy];

            string Note = string.Empty;
            bool RaisedOnline = false;

            // Roblox never lets more people join than can see that the account is online
            if (Before?.OnlineTooNarrow(Privacy) == true)
            {
                string Online = JoinPrivacy.Choices[Before.Online].Label;

                if (Before.FirstNeeded(Privacy) is string FirstNeeded)
                {
                    Tell($"Roblox does not let more people join this account than can see that it is online. Its online status is set to \"{Online}\", and this can't be opened up to \"{Wanted.Label}\" yet, so nothing was changed.\n\n{FirstNeeded}", MessageBoxIcon.Error);

                    return Unchanged;
                }

                if (JoinPrivacy.Show($"Roblox does not let more people join this account than can see that it is online, and its online status is set to \"{Online}\".\n\nChange who can see its online status to \"{Wanted.Label}\" as well?", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return Unchanged;

                RestResponse Raised = JoinPrivacy.Send(this, Token, JoinPrivacy.OnlineSetting, Wanted.Online);

                if (!Raised.IsSuccessful)
                {
                    Tell(RobloxRefusal(Raised, $"Roblox did not change who can see the online status ({(int)Raised.StatusCode} {Raised.StatusDescription}), so who can join was left as it was."), MessageBoxIcon.Error);

                    return Unchanged;
                }

                RaisedOnline = true;
            }

            RestResponse response = JoinPrivacy.Send(this, Token, JoinPrivacy.JoinSetting, Wanted.Join);
            JoinPrivacy.State After = response.IsSuccessful ? JoinPrivacy.ReadBack(this, Privacy) : JoinPrivacy.Read(this) ?? Before;
            bool Applied = response.IsSuccessful && After?.Join == Privacy, Refused = !response.IsSuccessful || After?.Join >= 0 && !Applied;

            if (Applied) { } // nothing to explain
            else if (After?.OnlineTooNarrow(Privacy) == true)
                Note += $"\n\nRoblox does not let more people join than can see that the account is online, and its online status is set to \"{JoinPrivacy.Choices[After.Online].Label}\".";
            else if ((After ?? Before)?.WhyNot(Privacy) is string Blocked)
                Note += $"\n\n{Blocked}";

            // The online status was only opened up for this choice: without it, it goes back to what it was
            if (RaisedOnline && Refused)
                Note += JoinPrivacy.Send(this, Token, JoinPrivacy.OnlineSetting, JoinPrivacy.Choices[Before.Online].Online).IsSuccessful
                    ? $"\n\nWho can see its online status was put back to \"{JoinPrivacy.Choices[Before.Online].Label}\"."
                    : $"\n\nWho can see its online status may still be \"{Wanted.Label}\": it could not be put back to \"{JoinPrivacy.Choices[Before.Online].Label}\".";
            else if (RaisedOnline)
                Note += $"\n\nWho can see its online status was changed to \"{Wanted.Label}\".";

            if (!response.IsSuccessful)
                Program.Logger.Warn($"Roblox refused who can join {Username} = {Wanted.Join}: {(int)response.StatusCode} {response.Content}");

            if (!response.IsSuccessful)
                Tell(RobloxRefusal(response, $"Roblox did not change who can join this account ({(int)response.StatusCode} {response.StatusDescription}).{Note}"), MessageBoxIcon.Error);
            else if (After == null || After.Join < 0)
                Tell("Roblox accepted the change, but the app could not check that it was applied. Look at the privacy settings on the Roblox site to be sure." + Note, MessageBoxIcon.Warning);
            else if (After.Join != Privacy)
                Tell($"Roblox accepted the change but did not apply it: this account is still set to \"{JoinPrivacy.Choices[After.Join].Label}\".{Note}", MessageBoxIcon.Error);
            else
                Tell($"Saved. Who can join this account in games: {Wanted.Label}.{Note}", MessageBoxIcon.Information);

            return After?.Join ?? -1;
        }

        public bool ChangePassword(string Current, string New)
        {
            if (!CheckPin()) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("v2/user/passwords/change", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("currentPassword", Current)
                .AddParameter("newPassword", New);

            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                Password = New;

                var SToken = response.Cookies[".ROBLOSECURITY"];

                if (SToken != null)
                {
                    SecurityToken = SToken.Value;
                    AccountManager.SaveAccounts();
                }
                else
                    MessageBox.Show("An error occured while changing passwords, you will need to re-login with your new password!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                MessageBox.Show("Password changed!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            MessageBox.Show("Failed to change password!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool ChangeEmail(string Password, string NewEmail)
        {
            if (!CheckPin()) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("v1/email", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("password", Password)
                .AddParameter("emailAddress", NewEmail);

            RestResponse response = AccountManager.AccountClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                MessageBox.Show("Email changed!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            MessageBox.Show("Failed to change email, maybe your password is incorrect!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool LogOutOfOtherSessions(bool Internal = false)
        {
            if (!CheckPin(Internal)) return false;
            if (!GetCSRFToken(out string Token)) return false;

            // Roblox retired www.roblox.com/authentication/signoutfromallsessionsandreauthenticate (404); this is its replacement
            RestRequest request = MakeRequest("v2/logoutfromallsessionsandreauthenticate", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddJsonBody(new { });

            string Sent = SecurityToken;
            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful)
            {
                // The request's jar always holds the cookie that was sent, so only a different one counts as Roblox's new
                // cookie. The renewal interceptor (CookieRotation) may already have saved it into SecurityToken.
                string Renewed = CookieRotation.CookieIn(request, Sent);

                lock (this)
                    if (Renewed != null && SecurityToken == Sent) SecurityToken = Renewed; // not when it was signed in again, or removed, meanwhile

                if (SecurityToken != Sent) AccountManager.SaveAccounts(true);
                else
                {
                    Program.Logger.Warn($"{Username}: Roblox signed out the other sessions but sent no new cookie, so this one may be signed out too");

                    if (!Internal) MessageBox.Show("Roblox signed out the other sessions but sent no new sign-in cookie, so this account may need to be signed in again.", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                if (!Internal) MessageBox.Show("Signed out of all other sessions!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            if (!Internal) MessageBox.Show("Failed to log out of other sessions!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool TogglePlayerBlocked(string Username, ref bool Unblocked)
        {
            if (!CheckPin()) throw new Exception("Pin is Locked!");
            if (!AccountManager.GetUserID(Username, out long BlockeeID, out _)) throw new Exception($"Failed to obtain UserId of {Username}!");

            RestResponse BlockedResponse = GetBlockedList(out List<string> Blocked);

            if (!BlockedResponse.IsSuccessful) throw new Exception(RobloxRefusal(BlockedResponse, $"Roblox did not give the list of blocked users ({(int)BlockedResponse.StatusCode} {BlockedResponse.StatusDescription})."));

            Unblocked = Blocked.Contains($"{BlockeeID}");

            RestResponse Changed = BlockUserId($"{BlockeeID}", Unblock: Unblocked);

            if (!Changed.IsSuccessful) throw new Exception(RobloxRefusal(Changed, $"Roblox refused it ({(int)Changed.StatusCode} {Changed.StatusDescription})."));

            return true;
        }

        public RestResponse BlockUserId(string UserID, bool SkipPinCheck = false, HttpListenerContext Context = null, bool Unblock = false)
        {
            if (!AccountManager.IsUserId(UserID)) throw new ArgumentException("Invalid UserId"); // goes into the URL path below
            if (Context != null) Context.Response.StatusCode = 401;
            if (!SkipPinCheck && !CheckPin(true)) throw new Exception("Pin Locked");
            if (!GetCSRFToken(out string Token)) throw new Exception("Invalid X-CSRF-Token");

            // Roblox moved blocking from accountsettings.roblox.com (404 now) to apis.roblox.com's user-blocking-api
            RestRequest blockReq = MakeTrackedRequest($"user-blocking-api/v1/users/{UserID}/{(Unblock ? "unblock-user" : "block-user")}", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { });

            RestResponse blockRes = AccountManager.ApisClient.Execute(blockReq);

            Program.Logger.Info($"Block Response for {UserID} | Unblocking: {Unblock}: [{blockRes.StatusCode}] {blockRes.Content}");

            if (Context != null)
                Context.Response.StatusCode = (int)blockRes.StatusCode;

            return blockRes;
        }

        public RestResponse UnblockUserId(string UserID, bool SkipPinCheck = false, HttpListenerContext Context = null) => BlockUserId(UserID, SkipPinCheck, Context, true);

        public bool UnblockEveryone(out string Response)
        {
            if (!CheckPin(true)) { Response = "Pin is Locked"; return false; }

            RestResponse response = GetBlockedList(out List<string> Everyone);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                Task.Run(async () =>
                {
                    foreach (string Blocked in Everyone)
                    {
                        if (!UnblockUserId(Blocked, true).IsSuccessful)
                        {
                            await Task.Delay(20000);

                            UnblockUserId(Blocked, true);

                            if (!CheckPin(true))
                                break;
                        }
                    }
                });

                Response = "Unblocking Everyone";

                return true; 
            }

            Response = "Failed to unblock everyone";

            return false;
        }

        /// <summary>
        /// Everyone this account has blocked. Roblox gives them in pages and refuses a request that does not say which one.
        /// Gives Roblox's last answer; when a page fails that is the failure, and the list is not complete.
        /// </summary>
        public RestResponse GetBlockedList(out List<string> Ids, HttpListenerContext Context = null)
        {
            if (Context != null) Context.Response.StatusCode = 401;

            if (!CheckPin(true)) throw new Exception("Pin is Locked");

            Ids = new List<string>();

            HashSet<string> Seen = new HashSet<string>();
            string Cursor = string.Empty;
            RestResponse response;

            do
            {
                response = AccountManager.ApisClient.Execute(MakeTrackedRequest("user-blocking-api/v1/users/get-blocked-users").AddQueryParameter("cursor", Cursor).AddQueryParameter("count", "50"));

                if (!response.IsSuccessful)
                {
                    Program.Logger.Warn($"{Username}'s blocked users could not be read: {(int)response.StatusCode} {response.Content}");
                    break;
                }

                foreach (string Id in BlockedIds(response.Content))
                    if (!Ids.Contains(Id)) Ids.Add(Id);

                Seen.Add(Cursor);
                Cursor = Utilities.TryParseJson(response.Content ?? string.Empty, out JToken Page) && Page is JObject { } Top && Top["data"] is JObject Data ? Data["cursor"]?.ToString() ?? string.Empty : string.Empty;
            }
            while (!Seen.Contains(Cursor)); // the first page's is empty, so an empty one ends it, and so does one that comes again

            if (Context != null) Context.Response.StatusCode = (int)response.StatusCode;

            return response;
        }

        /// <summary>
        /// The user ids in a blocked-users answer. Roblox's new list isn't documented, so each shape it has used is read:
        /// a list of ids ("blockedUserIds"), or of users ("blockedUsers" / "data", each with "blockedUserId", "userId" or "id").
        /// </summary>
        internal static List<string> BlockedIds(string Content)
        {
            List<string> Ids = new List<string>();

            if (!Utilities.TryParseJson(Content ?? string.Empty, out JToken Answer) || !(Answer is JObject List)) return Ids;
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

        public bool ParseAccessCode(RestResponse response, out string Code)
        {
            Code = "";

            Match match = Regex.Match(response.Content, "Roblox.GameLauncher.joinPrivateGame\\(\\d+\\,\\s*'(\\w+\\-\\w+\\-\\w+\\-\\w+\\-\\w+)'");

            if (match.Success && match.Groups.Count == 2)
            {
                Code = match.Groups[1]?.Value ?? string.Empty;

                return true;
            }

            return false;
        }

        public async Task<string> JoinServer(long PlaceID, string JobID = "", bool FollowUser = false, bool JoinVIP = false, bool Internal = false, bool FromQueue = false, bool Quiet = false, Func<string> Stop = null) // oh god i am not refactoring everything to be async im sorry
        {
            if (Stop?.Invoke() is string Never) return Never; // Stop: only for a rejoin after a crash, which anything else that starts or closes the account ends
            if (!AccountManager.IsListed(this)) return "ERROR: The account was removed"; // while it waited in the launch queue
            if (NeedsLogin) return $"ERROR: {Username}: {NeedsLoginMessage}"; // after the check above: a removed account has no cookie either

            // Only a join started by the launch queue may tell the queue its account has started; a direct one (Servers page,
            // Web API, Account Control, Performance Mode restart) used to cut a running multi-account launch's wait short.
            // FromQueue is passed by the queue itself, never inferred: a click handled while a queued join's dialog is open must not count as queued.
            bool Queued = FromQueue;
            ClosedBySchedule = false;
            int Turn = Queued ? AccountManager.Instance.CurrentLaunchTurn : -1;

            DateTime Asked = DateTime.UtcNow; // Close all Roblox pressed after this means: do not start the game

            if (Stop == null) StartedOrClosedAt = Asked;

            string WhyStopped() => Stop?.Invoke() ?? AccountManager.WhyStopped(Asked);

            Stopwatch Timing = Stopwatch.StartNew(); // logged once Roblox has a window, to show where a slow launch spent its time
            List<string> Steps = new List<string>();
            long Mark = 0;

            void Step(string Name)
            {
                long Now = Timing.ElapsedMilliseconds;
                Steps.Add($"{Name} {Now - Mark} ms");
                Mark = Now;
            }

            EnsureOwnTrackerID();

            CookieRotation.LastLaunch = DateTime.UtcNow; // the automatic sign-in refresh waits while accounts are being launched

            try { ClientSettingsPatcher.PatchSettings(); } catch (Exception Ex) { Program.Logger.Error($"Failed to patch ClientAppSettings: {Ex}"); }
            try { await PerformanceManager.BeforeLaunch(this, PlaceID, JobID, FollowUser, JoinVIP, Stop == null || string.IsNullOrEmpty(JobID)); } catch (Exception Ex) { Program.Logger.Error($"Failed to prepare Performance Mode for launch: {Ex}"); }

            Step("settings");

            if (!GetLaunchToken(out string Token)) return $"ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n{Token}";

            Step("security token");

            string Shuffled = null; // a server the shuffle counted this account into: given back if the launch stops before Roblox starts

            if (AccountManager.ShuffleJobID && !FollowUser && string.IsNullOrEmpty(JobID)) // following: the id is a user's, not a place's
            {
                JobID = Shuffled = await Utilities.GetRandomJobId(PlaceID, AccountManager.General.Get<bool>("ShuffleChoosesLowestServer"));
                Step("shuffle server");
            }

            if (GetAuthTicket(out string Ticket, out string TicketFailure, Token))
            {
                Step("launch ticket");

                if (!string.IsNullOrEmpty(CSRFToken)) Token = CSRFToken; // the ticket request may have been handed a newer token

                if (AccountManager.General.Get<bool>("AutoCloseLastProcess"))
                {
                    try
                    {
                        foreach (Process proc in RobloxClients.Open()) // each is disposed once the loop ends
                        {
                            string TrackerID = RobloxBackground.TrackerOf(proc.Id, proc.GetCommandLine()) ?? string.Empty;

                            if (TrackerID == BrowserTrackerID)
                            {
                                if (Stop == null) StartedOrClosedAt = DateTime.UtcNow; // it may crash as it closes, long after this launch began

                                try // ignore ObjectDisposedExceptions
                                {
                                    RobloxClients.AskToClose(proc);
                                    await Task.Delay(250);
                                    RobloxClients.AskToClose(proc); // Allows Roblox to disconnect from the server so we don't get the "Same account launched" error
                                    await Task.Delay(250);
                                    RobloxBackground.CloseClient(proc); // kills it, unless it is Roblox's background process (see there)
                                }
                                catch { }
                            }
                        }
                    }
                    catch (Exception x) { Program.Logger.Error($"An error occured attempting to close {Username}'s last process(es): {x}"); }
                }

                string LinkCode = LaunchLink.FindLinkCode(JobID);
                string AccessCode = JobID;

                bool KnownLink = false;

                if (!string.IsNullOrEmpty(LinkCode))
                    lock (LinkAccessCodes)
                        if (LinkAccessCodes.TryGetValue((PlaceID, LinkCode), out var Known) && DateTime.UtcNow - Known.Read < LinkAccessCodeAge)
                        {
                            JoinVIP = true;
                            AccessCode = Known.Code;
                            KnownLink = true;
                        }

                if (!string.IsNullOrEmpty(LinkCode) && !KnownLink)
                {
                    bool Parsed = false;

                    RestRequest request = MakeRequest(string.Format("/games/{0}?privateServerLinkCode={1}", PlaceID, LinkCode), Method.Get).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

                    RestResponse response = await AccountManager.MainClient.ExecuteAsync(request);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (ParseAccessCode(response, out string Code))
                        {
                            JoinVIP = true;
                            AccessCode = Code;
                            Parsed = true;
                        }
                    }
                    else if (response.StatusCode == HttpStatusCode.Redirect) // thx wally (p.s. i hate wally)
                    {
                        request = MakeRequest(string.Format("/games/{0}?privateServerLinkCode={1}", PlaceID, LinkCode), Method.Get).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

                        RestResponse result = await AccountManager.Web13Client.ExecuteAsync(request);

                        if (result.StatusCode == HttpStatusCode.OK)
                        {
                            if (ParseAccessCode(result, out string Code)) // the followed page, not the redirect
                            {
                                JoinVIP = true;
                                AccessCode = Code;
                                Parsed = true;
                            }
                        }
                    }

                    // When the page did not spell the access code out, the link code alone is what Roblox's own Play button sends.
                    // Without this the whole link would be passed on as if it were a public server's job id.
                    if (!JoinVIP)
                    {
                        JoinVIP = true;
                        AccessCode = string.Empty;
                    }

                    if (Parsed) lock (LinkAccessCodes) LinkAccessCodes[(PlaceID, LinkCode)] = (AccessCode, DateTime.UtcNow); // only a code the page spelled out is kept
                }

                if (JoinVIP && !(DateTime.UtcNow - PrivateServerInvitesOpenAt < PrivateServerInvitesAge))
                {
                    // Roblox retired www.roblox.com/account/settings/private-server-invite-privacy (404); it is now the
                    // privateServerPrivacy user setting on apis.roblox.com
                    var request = MakeTrackedRequest("user-settings-api/v1/user-settings").AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/my/account");

                    RestResponse result = await AccountManager.ApisClient.ExecuteAsync(request);
                    string Current = result.IsSuccessful && Utilities.TryParseJson(result.Content ?? string.Empty, out JToken Settings) ? Settings?["privateServerPrivacy"]?.Value<string>() : null;

                    if (Current == "AllUsers") PrivateServerInvitesOpenAt = DateTime.UtcNow;

                    if (Current != null && Current != "AllUsers")
                    {
                        if (Quiet) Program.Logger.Warn($"{Username}'s privacy settings may not let it join private servers; nobody is asked during an unattended launch");
                        else Ui.Invoke(() =>
                        {
                            if (Utilities.YesNoPrompt("Flam's Account Manager", "Account Manager has detected your account's privacy settings do not allow you to join private servers.", "Would you like to change this setting to Everyone now?"))
                            {
                                if (!CheckPin(true)) return;

                                var setRequest = MakeTrackedRequest("user-settings-api/v1/user-settings", Method.Post)
                                    .AddHeader("X-CSRF-TOKEN", Token)
                                    .AddHeader("Referer", "https://www.roblox.com/my/account")
                                    .AddJsonBody(new Dictionary<string, string> { ["privateServerPrivacy"] = "AllUsers" });

                                AccountManager.ApisClient.Execute(setRequest);
                            }
                        });
                    }
                }

                await AccountManager.WaitForJoinGap(Queued && Stop == null); // a direct join, or a rejoin, waits a moment if another account's Roblox has just started

                double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

                if (WhyStopped() is string Stopped)
                {
                    Utilities.ReturnShuffledServer(PlaceID, Shuffled);
                    return Stopped;
                }

                Step("close last process / private server");

                // Roblox's background process can take the launch over (see RobloxBackground). First, so an idle one it
                // closes isn't searched for Multi Roblox's names for nothing.
                RobloxBackground.Snapshot Background = await Task.Run(RobloxBackground.BeforeLaunch);

                await AccountManager.MultiRobloxReady; // the set-up started when the window opened, so Ensure below does not time out behind it

                if (!await Task.Run(MultiRoblox.Ensure)) // can scan every handle in the system: keep it off the UI thread
                    Program.Logger.Warn($"{Username}: Multi Roblox is on but could not be set up, so this launch may close the other Roblox clients.");

                // The channel Roblox's installed version came from: launching on another one makes Roblox reinstall.
                string Channel = await RobloxChannel.ForLaunchAsync();

                if (Channel.Length > 0) Program.Logger.Info($"{Username}: launching on Roblox's \"{Channel}\" channel, the one its installed version came from");

                string StoppedLate = null, QuietProblem = null;

                await Task.Run(() => // prevents roblox launcher hanging our main process
                {
                    // Looked at again right before Roblox starts: the steps since the last look can take many seconds
                    if ((StoppedLate = WhyStopped()) != null) return;

                    StartedOrClosedAt = DateTime.UtcNow;

                    try
                    {
                        ProcessStartInfo LaunchInfo = new ProcessStartInfo { UseShellExecute = true }; // roblox-player: is a protocol link, it has to go through the shell

                        if (JoinVIP)
                            LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestPrivateGame&placeId={PlaceID}&accessCode={AccessCode}&linkCode={LinkCode}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+channel:{Channel}+LaunchExp:InApp";
                        else if (FollowUser)
                            LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestFollowUser&userId={PlaceID}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+channel:{Channel}+LaunchExp:InApp";
                        else
                            LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame{(string.IsNullOrEmpty(JobID) ? "" : "Job")}&browserTrackerId={BrowserTrackerID}&placeId={PlaceID}{(string.IsNullOrEmpty(JobID) ? "" : ("&gameId=" + JobID))}&isPlayTogetherGame=false{(AccountManager.IsTeleport ? "&isTeleport=true" : "")}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+channel:{Channel}+LaunchExp:InApp";
                        ClientMonitor.Launched(); // first, so its playtime is counted from the start
                        Process Launcher = Process.Start(LaunchInfo);

                        Step("start Roblox");

                        PerformanceManager.Wake(); // its quick pace, so the new client is limited (and named) as soon as it appears

                        // The roblox-player: link is handled by RobloxPlayerBeta.exe itself, so the process started here is
                        // usually the game, which runs until it is closed. Waiting for it to exit held up every other
                        // account, whatever the join delay was. The next account (with "wait for Roblox" joining) may go
                        // once this one's window is up, or after a minute at most.
                        string Name = Username;

                        _ = Task.Run(() => SignalWhenStarted(Launcher, Turn, Background, this, Window =>
                        {
                            Steps.Add($"{(Window ? "Roblox window" : "Roblox, no window seen")} {Timing.ElapsedMilliseconds - Mark} ms");
                            Program.Logger.Info($"Launch timing for {Name}: {Timing.ElapsedMilliseconds} ms in all ({string.Join(", ", Steps)})");
                        }));
                        _ = Task.Run(AdjustWindowPosition);
                    }
                    catch (Exception x)
                    {
                        // .NET puts the whole link in its message, with the unused launch ticket and the private server's code
                        string Why = x is System.ComponentModel.Win32Exception Refused ? new System.ComponentModel.Win32Exception(Refused.NativeErrorCode).Message : x.Message;

                        if (Quiet) { QuietProblem = $"ERROR: {Why}"; return; } // nobody may be there to close a message

                        Ui.Invoke(() => MessageBox.Show($"ERROR: Failed to launch Roblox! Try re-installing Roblox.\n\n{Why}\n{x.StackTrace}", "Flam's Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error));
                        if (Queued) // a direct join that failed leaves a running launch alone
                        {
                            AccountManager.Instance.CancelLaunching();
                            AccountManager.Instance.NextAccount();
                        }
                    }
                });

                if (StoppedLate != null)
                {
                    Utilities.ReturnShuffledServer(PlaceID, Shuffled);
                    return StoppedLate;
                }

                return QuietProblem ?? "Success";
            }
            else
            {
                Utilities.ReturnShuffledServer(PlaceID, Shuffled);
                return $"ERROR: Roblox would not give {Username} a launch ticket, so the game could not start.\n\nRoblox replied: {TicketFailure}";
            }
        }

        /// <summary>
        /// Gives the account a browser tracker id no other account has. Its Roblox instances are told apart by this id,
        /// so two accounts sharing one (copied or imported account data) had their windows, settings and
        /// "close last process" mixed up.
        /// </summary>
        private void EnsureOwnTrackerID()
        {
            lock (TrackerIDs) ChooseTrackerID();
        }

        private static readonly object TrackerIDs = new object(); // a launch and a settings request at once must not give it two

        private void ChooseTrackerID()
        {
            List<Account> Others;

            try { Others = AccountManager.AccountsList?.Where(Other => !ReferenceEquals(Other, this) && Other.UserID != UserID).ToList() ?? new List<Account>(); }
            catch (InvalidOperationException) { Others = new List<Account>(); }

            if (!string.IsNullOrEmpty(BrowserTrackerID) && !Others.Any(Other => Other.BrowserTrackerID == BrowserTrackerID)) return;

            HashSet<string> Taken = new HashSet<string>(Others.Select(Other => Other.BrowserTrackerID).Where(Id => !string.IsNullOrEmpty(Id)));
            Random r = new Random();
            string Fresh;

            do Fresh = r.Next(100000, 175000).ToString() + r.Next(100000, 900000).ToString();
            while (Taken.Contains(Fresh));

            if (!string.IsNullOrEmpty(BrowserTrackerID)) Program.Logger.Info($"{Username} shared its launch id with another account; it has been given its own");

            BrowserTrackerID = Fresh;

            AccountManager.SaveAccounts();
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
                DateTime Ends = DateTime.Now.AddMinutes(1);

                while (Launcher != null && DateTime.Now < Ends)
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

        public async void AdjustWindowPosition()
        {
            if (WindowArranger.Enabled) // the window layout decides where windows go instead of saved positions
            {
                WindowArranger.ExpectWindow();
                return;
            }

            if (!RobloxWatcher.RememberWindowPositions)
                return;

            if (!(int.TryParse(GetField("Window_Position_X"), out int PosX) && int.TryParse(GetField("Window_Position_Y"), out int PosY) && int.TryParse(GetField("Window_Width"), out int Width) && int.TryParse(GetField("Window_Height"), out int Height)))
                return;

            bool Found = false;
            DateTime Ends = DateTime.Now.AddSeconds(45);

            while (true)
            {
                await Task.Delay(350);

                Process[] Running = Process.GetProcessesByName(RobloxClients.ProcessName);

                try
                {
                    foreach (var process in Running.Reverse())
                    {
                        if (process.MainWindowHandle == IntPtr.Zero) continue;

                        string TrackerID = RobloxBackground.TrackerOf(process.Id, process.GetCommandLine()) ?? string.Empty;

                        if (TrackerID != BrowserTrackerID) continue;

                        Found = true;

                        MoveWindow(process.MainWindowHandle, PosX, PosY, Width, Height, true);

                        break;
                    }
                }
                finally { foreach (Process Each in Running) Each.Dispose(); }

                if (Found) break;

                if (DateTime.Now > Ends) break;
            }
        }

        public string SetServer(long PlaceID, string JobID, out bool Successful)
        {
            Successful = false;

            if (!GetCSRFToken(out string Token)) return $"ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n{Token}";

            if (string.IsNullOrEmpty(Token))
                return "ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)";

            RestRequest request = MakeRequest("v1/join-game-instance", Method.Post).AddHeader("Content-Type", "application/json").AddJsonBody(new { gameId = JobID, placeId = PlaceID });

            RestResponse response = AccountManager.GameJoinClient.Execute(request);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                Successful = true;
                return Regex.IsMatch(response.Content, "\"joinScriptUrl\":[%s+]?null") ? response.Content : "Success";
            }
            else
                return $"Failed {response.StatusCode}: {response.Content} {response.ErrorMessage}";
        }

        public bool SendFriendRequest(string Username)
        {
            if (!AccountManager.GetUserID(Username, out long UserId, out _)) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest friendRequest = MakeRequest($"/v1/users/{UserId}/request-friendship", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Content-Type", "application/json");

            RestResponse friendResponse = AccountManager.FriendsClient.Execute(friendRequest);

            return friendResponse.IsSuccessful && friendResponse.StatusCode == HttpStatusCode.OK;
        }

        public void SetDisplayName(string DisplayName)
        {
            if (!GetCSRFToken(out string Token)) return;

            RestRequest dpRequest = MakeRequest($"/v1/users/{UserID}/display-names", Method.Patch).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { newDisplayName = DisplayName });

            RestResponse dpResponse = AccountManager.UsersClient.Execute(dpRequest);

            if (dpResponse.StatusCode != HttpStatusCode.OK)
                throw new Exception(JObject.Parse(dpResponse.Content)?["errors"]?[0]?["message"].Value<string>() ?? $"Something went wrong\n{dpResponse.StatusCode}: {dpResponse.Content}");
        }

        public void SetAvatar(string AvatarJSONData)
        {
            if (string.IsNullOrEmpty(AvatarJSONData)) return;
            if (!AvatarJSONData.TryParseJson(out JObject Avatar)) return;
            if (Avatar == null) return;
            if (!GetCSRFToken(out string Token)) return;

            RestRequest request;

            if (Avatar.ContainsKey("playerAvatarType"))
            {
                request = MakeRequest("v1/avatar/set-player-avatar-type", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { playerAvatarType = Avatar["playerAvatarType"].Value<string>() });

                AccountManager.AvatarClient.Execute(request);
            }

            JToken ScaleObject = Avatar.ContainsKey("scales") ? Avatar["scales"] : (Avatar.ContainsKey("scale") ? Avatar["scale"] : null);

            if (ScaleObject != null)
            {
                request = MakeRequest("v1/avatar/set-scales", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(ScaleObject.ToString());

                AccountManager.AvatarClient.Execute(request);
            }

            if (Avatar.ContainsKey("bodyColors"))
            {
                request = MakeRequest("v1/avatar/set-body-colors", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(Avatar["bodyColors"].ToString());

                AccountManager.AvatarClient.Execute(request);
            }

            if (Avatar.ContainsKey("assets"))
            {
                request = MakeRequest("v2/avatar/set-wearing-assets", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody($"{{\"assets\":{Avatar["assets"]}}}");

                RestResponse Response = AccountManager.AvatarClient.Execute(request);

                if (Response.IsSuccessful)
                {
                    var ResponseJson = JObject.Parse(Response.Content);

                    if (ResponseJson.ContainsKey("invalidAssetIds"))
                        Ui.Invoke(() => new MissingAssetsDialog(this, ResponseJson["invalidAssetIds"].Select(asset => asset.Value<long>()).ToArray()) { Owner = Ui.ActiveWindow }.Show());
                }
            }
        }

        /// <summary>
        /// Signs another device in with a Quick Log In code, after the user confirms that device.
        /// Returns null when the device was signed in, an empty string when the user declined it, or what went wrong.
        /// </summary>
        public async Task<string> QuickLogIn(string Code)
        {
            Code = Code?.Trim();

            if (string.IsNullOrEmpty(Code) || Code.Length != 6) return "Quick Log In codes are 6 characters long.";
            if (!GetCSRFToken(out string Token)) return "This account's session has expired. Sign in to it again, then try the code.";

            RestClient API = AccountManager.ApisClient;

            // ExecuteAsync, not PostAsync: PostAsync throws on a refusal, and Roblox's own reason is what the user needs to see.
            RestResponse Response = await API.ExecuteAsync(MakeRequest("auth-token-service/v1/login/enterCode", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { code = Code }));

            if (!Response.IsSuccessful || !Response.Content.TryParseJson(out dynamic Info)) return RobloxRefusal(Response, "Roblox did not accept the code. It may have expired: get a new one and try again.");

            if (!Utilities.YesNoPrompt("Quick Log In", "Please confirm you are logging in with this device", $"Device: {Info?.deviceInfo ?? "Unknown"}\nLocation: {Info?.location ?? "Unknown"}"))
                return string.Empty;

            RestResponse Validated = await API.ExecuteAsync(MakeRequest("auth-token-service/v1/login/validateCode", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { code = Code }));

            return Validated.IsSuccessful ? null : RobloxRefusal(Validated, "Roblox did not sign the device in.");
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
            if (Utilities.TryParseJson(Response?.Content ?? string.Empty, out JToken Plain) && Plain?.Type == JTokenType.String && Plain.ToString().Trim() is { Length: > 0 and <= 300 } Said)
                return $"{Fallback}\n\nRoblox said: {Said}";

            return Response?.ErrorException != null && Response.StatusCode == 0 ? $"{Fallback}\n\n{Response.ErrorException.Message}" : Fallback;
        }

        public string GetField(string Name) => Fields.ContainsKey(Name) ? Fields[Name] : string.Empty;
        public void SetField(string Name, string Value) { Fields[Name] = Value; AccountManager.SaveAccounts(); }
        public void RemoveField(string Name) { Fields.Remove(Name); AccountManager.SaveAccounts(); }
    }

    public class AccountJson
    {
        public long UserId { get; set; }
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string UserEmail { get; set; }
        public bool IsEmailVerified { get; set; }
        public int AgeBracket { get; set; }
        public bool UserAbove13 { get; set; }
    }
}