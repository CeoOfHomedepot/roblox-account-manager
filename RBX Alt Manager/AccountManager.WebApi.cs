using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    // The optional local web server (Settings > Developer) that lets scripts drive the account manager. The listener itself is
    // Classes/LocalWebServer.cs; WEB-SERVER-API.md is the guide to every address below.
    public sealed partial class AccountManager
    {
        /// <summary>One request while it is answered: its values, and how its answers are written.</summary>
        private sealed class WebCall
        {
            private const string JsonPrefix = "/v2/";

            private readonly NameValueCollection Values;
            private readonly bool AsJson;

            public WebCall(HttpListenerRequest Request)
            {
                string Path = Request.Url?.AbsolutePath ?? "/";

                // Not the listener's own list: that is read in an encoding the caller picks with its headers, and fails on one that .NET
                // does not know. An address is always utf-8
                Values = System.Web.HttpUtility.ParseQueryString(Request.Url?.Query ?? string.Empty);

                AsJson = Path.StartsWith(JsonPrefix, StringComparison.Ordinal);
                Method = Path.Substring(AsJson ? JsonPrefix.Length : 1);
            }

            public string Method { get; }
            public string Body { get; set; } = string.Empty;

            /// <summary>When it came in (UTC). A launch may wait for minutes after this, and one that was stopped meanwhile must not start.</summary>
            public DateTime Asked { get; } = DateTime.UtcNow;

            /// <summary>A value from the address, whatever the capitals of its name, or null.</summary>
            public string Value(string Name) => Values[Name];

            /// <summary>A value that has to be there: false when it is missing or empty.</summary>
            public bool Has(string Name, out string Value) => !string.IsNullOrEmpty(Value = Values[Name]);

            /// <summary>
            /// An answer. Plain is what an address without /v2/ gets when that is shorter than Message. Without a Status it is
            /// 200 or 400, by Success.
            /// </summary>
            public WebReply Reply(string Message, bool Success, int Status = -1, string Plain = null)
            {
                Message ??= string.Empty;

                return new WebReply(Status > 0 ? Status : Success ? 200 : 400, AsJson ? JsonConvert.SerializeObject(new { Success, Message }) : Plain ?? Message);
            }

            public WebReply Worked(string Message, string Plain = null) => Reply(Message, true, Plain: Plain);
            public WebReply Failed(string Message, string Plain = null) => Reply(Message, false, Plain: Plain);
            public WebReply NotFound() => Reply("404 not found", false, 404);
            public WebReply NotAllowed() => Reply($"Method `{Method}` not allowed", false, 401, "Method not allowed");
            public WebReply BadPlace() => Failed("Invalid PlaceId provided", "Invalid PlaceId");
            public WebReply BadAccount() => Failed("Invalid Account, the account's cookie may have expired and resulted in the account being logged out", "Invalid Account");
            public WebReply TooLarge() => Reply("Request body too large", false, 413, "Too large");
            public WebReply TooMany(string Of) => Reply($"Too many {Of} are waiting, try again later", false, 503, "Too many requests");
        }

        // Launches have places of their own: Roblox is started once in two seconds at most, so a burst of them waits for minutes, and
        // would keep everything else waiting. All of them together leave some of the places of the server free, for the quick answers,
        // and launches alone leave 200 more free, or a long burst of them would have everything else refused. Few launches at once: after
        // its first wait a launch goes on on a shared thread, and holds that while it asks Roblox for its ticket
        private static readonly SemaphoreSlim RouteRoom = new SemaphoreSlim(200), LaunchRoom = new SemaphoreSlim(16);
        private const int MostRoutes = LocalWebServer.MostAtOnce - 50;
        private const int MostLaunches = MostRoutes - 200;
        private static int Routes, Launches; // that wait or are being answered; Routes counts the launches as well

        /// <summary>Answers one request to the web server. Several run at the same time, on any thread.</summary>
        private static async Task<WebReply> AnswerWebRequest(HttpListenerRequest Request)
        {
            WebCall Call = new WebCall(Request);

            try
            {
                if (!Request.IsLocal && !Allowed("AllowExternalConnections")) return Call.Reply("External connections are not allowed", false, 401, string.Empty);
                if (IsFromWebPage(Request)) return Call.Reply("Requests from web pages are not allowed", false, 403, "Forbidden");

                // DNS rebinding: a web page can point a name of its own at this PC, and the browser then treats the web server as
                // part of that page's site. The Host header still holds the name, so only localhost and addresses are answered.
                if (!IsNoName(Request.Url)) return Call.Failed("Invalid host");

                if (Call.Method == "favicon.ico") return new WebReply(200, string.Empty);
                if (Call.Method == "Running") return Call.Worked("Flam's Account Manager is running", "true");

                if (!Guesses.Allows(Request, Request.Headers["X-RAM-Password"] ?? Call.Value("Password"))) return Call.Reply("Invalid Password, make sure your password contains 6 or more characters", false, 401, "Invalid Password");

                if (Request.HasEntityBody)
                {
                    if (Request.ContentLength64 > MaxBodyLength) return Call.TooLarge();

                    (BodyResult Result, string Body) = await ReadBody(Request).ConfigureAwait(false);

                    if (Result == BodyResult.Lost) return WebReply.HangUp;
                    if (Result == BodyResult.TooLarge) return Call.TooLarge();

                    Call.Body = Body;
                }

                switch (Call.Method) // these are ready at once
                {
                    case "GetAccounts": return WebRoutes.GetAccounts(Call);
                    case "GetAccountsJson": return WebRoutes.GetAccountsJson(Call);
                    case "GetLocks": case "GetQueue": return HiveRequest(Call);
                }

                if (!(Call.Method is "LaunchAccount" or "FollowUser")) return await InTurn(Call, false).ConfigureAwait(false);

                try
                {
                    // Before it counts as a route, so launches that are refused take nothing from the others either
                    return Interlocked.Increment(ref Launches) > MostLaunches ? Call.TooMany("launches") : await InTurn(Call, true).ConfigureAwait(false);
                }
                finally { Interlocked.Decrement(ref Launches); }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Web API: {Call.Method} failed: {(HoldsCookie(x) ? CookieProblem : x)}"); // the method only: the rest of the address can hold a password

                return Call.Reply("Internal error", false, 500);
            }
        }

        /// <summary>
        /// Route, once there is a place for it. It holds a thread while it waits for Roblox, which takes seconds without a connection,
        /// so it gets one of its own: many at once would otherwise use up the threads that the whole app shares.
        /// </summary>
        private static async Task<WebReply> InTurn(WebCall Call, bool Launch)
        {
            SemaphoreSlim Places = Launch ? LaunchRoom : RouteRoom;

            try
            {
                if (Interlocked.Increment(ref Routes) > MostRoutes) return Call.TooMany("requests");

                await Places.WaitAsync().ConfigureAwait(false);

                try
                {
                    // Looked at here too, not only in JoinAndWait: a whole line that was stopped is then gone at once, without asking Roblox anything
                    if (Launch && Allowed("AllowLaunchAccount") && WhyStopped(Call.Asked) is string Stopped) return Call.Failed(Stopped);

                    return await Task.Factory.StartNew(() => Route(Call), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().ConfigureAwait(false);
                }
                finally { Places.Release(); }
            }
            finally { Interlocked.Decrement(ref Routes); }
        }

        /// <summary>The answers that may have to wait for something. On a thread of its own.</summary>
        private static async Task<WebReply> Route(WebCall Call)
        {
            switch (Call.Method)
            {
                case "ImportCookie": return WebRoutes.ImportCookie(Call);
                case "LockAccount": case "UnlockAccount": case "LaunchAndLock": return HiveRequest(Call);
            }

            if (!Call.Has("Account", out string Wanted)) return Call.Failed("Empty Account");

            if (!(FindForWeb(Wanted) is Account Account) || !Account.TryFetchToken(out string Token)) return Call.BadAccount();

            return Call.Method switch
            {
                "GetCookie" => WebRoutes.GetCookie(Call, Account),
                "GetCSRFToken" => Call.Worked(Token),
                "LaunchAccount" => await WebRoutes.LaunchAccount(Call, Account, Wanted).ConfigureAwait(false),
                "FollowUser" => await WebRoutes.FollowUser(Call, Account).ConfigureAwait(false),
                "SetServer" => WebRoutes.SetServer(Call, Account),
                "SetRecommendedServer" => WebRoutes.SetRecommendedServer(Call, Account),
                "GetAlias" => Call.Worked(Account.Alias),
                "SetAlias" => WebRoutes.SetAlias(Call, Account),
                "GetDescription" => Call.Worked(Account.Description),
                "SetDescription" => WebRoutes.SetDescription(Call, Account),
                "AppendDescription" => WebRoutes.AppendDescription(Call, Account),
                "GetField" => Call.Has("Field", out string Field) ? Call.Worked(Account.GetField(Field)) : Call.NotFound(),
                "SetField" => WebRoutes.SetField(Call, Account),
                "RemoveField" => WebRoutes.RemoveField(Call, Account),
                "BlockUser" => WebRoutes.Block(Call, Account, false),
                "UnblockUser" => WebRoutes.Block(Call, Account, true),
                "GetBlockedList" => WebRoutes.GetBlockedList(Call, Account),
                "UnblockEveryone" => WebRoutes.UnblockEveryone(Call, Account),
                "SetAvatar" => WebRoutes.SetAvatar(Call, Account),
                _ => Call.NotFound()
            };
        }

        private static bool Allowed(string Switch) => WebServer.Get<bool>(Switch);

        private const string CookieProblem = "the account's saved cookie is not a valid one";

        /// <summary>Whether an error's text may hold an account's cookie: .NET quotes a cookie it refuses. Account hides that itself; this is for any other way it could come.</summary>
        private static bool HoldsCookie(Exception x)
        {
            for (; x != null; x = x.InnerException) if (x is CookieException) return true;

            return false;
        }

        /// <summary>The account with exactly this username, otherwise the one with this user id, or null.</summary>
        private static Account FindForWeb(string Wanted)
        {
            Account[] Accounts = AccountsSnapshot();

            foreach (Account Each in Accounts) if (Each != null && Each.Username == Wanted) return Each;

            // The id has to be written as it is shown, so 0102 is not account 102
            if (!long.TryParse(Wanted, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long Id) || Id.ToString(CultureInfo.InvariantCulture) != Wanted) return null;

            return Array.Find(Accounts, Each => Each != null && Each.RobloxId == Id);
        }

        private static class WebRoutes
        {
            private const int MostServerTries = 11;

            private static readonly RecentIds TriedServers = new RecentIds(100);
            private static readonly object DescriptionLock = new object();

            private static bool ReadPlace(string Text, out long PlaceId) => long.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out PlaceId);

            #region Lists and cookies

            private static IEnumerable<Account> InGroup(WebCall Call) =>
                AccountsSnapshot().Where(Call.Has("Group", out string Group) ? Each => Each != null && Each.Group == Group : Each => Each != null);

            public static WebReply GetAccounts(WebCall Call) =>
                Allowed("AllowGetAccounts") ? Call.Worked(string.Join(",", InGroup(Call).Select(Each => Each.Username))) : Call.NotAllowed();

            public static WebReply GetAccountsJson(WebCall Call)
            {
                if (!Allowed("AllowGetAccounts")) return Call.NotAllowed();

                bool WithCookies = Call.Value("IncludeCookies") == "true" && Allowed("AllowGetCookie");

                return Call.Worked(JsonConvert.SerializeObject(InGroup(Call).Select(Each => new
                {
                    Each.Username,
                    UserID = Each.RobloxId,
                    Each.Alias,
                    Each.Description,
                    Each.Group,
                    CSRFToken = Each.RequestToken,
                    LastUsed = Each.LastUse.ToRobloxTick(),
                    Cookie = WithCookies ? Each.SignInCookie : null,
                    Fields = Each.SavedValues
                })));
            }

            public static WebReply GetCookie(WebCall Call, Account Account)
            {
                if (!Allowed("AllowGetCookie")) return Call.NotAllowed();

                string Cookie = Account.SignInCookie;

                return string.IsNullOrEmpty(Cookie) ? Call.BadAccount() : Call.Worked(Cookie); // empty when the account was removed while Roblox was asked
            }

            public static WebReply ImportCookie(WebCall Call)
            {
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();

                string Cookie = Call.Body.Trim();

                if (Cookie.Length == 0) Cookie = Call.Value("Cookie")?.Trim(); // puts the cookie in the address: only for old scripts

                if (string.IsNullOrEmpty(Cookie)) return Call.Failed("[ImportCookie] No cookie was given", "false");

                return AddByCookie(Cookie) == null ? Call.Failed("[ImportCookie] An error was encountered importing the cookie", "false") : Call.Worked("Cookie successfully imported", "true");
            }

            #endregion

            #region Launching and servers

            public static async Task<WebReply> LaunchAccount(WebCall Call, Account Account, string Wanted)
            {
                if (!Allowed("AllowLaunchAccount")) return Call.NotAllowed();
                if (!ReadPlace(Call.Value("PlaceId"), out long PlaceId)) return Call.BadPlace();

                (bool Success, string Result) = Call.Value("FollowUser") == "true"
                    ? await FollowAndJoin(Call, Account, PlaceId, PlaceId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) // the user's id stands in the place's spot
                    : await JoinAndWait(Call, Account, PlaceId, Call.Value("JobId") ?? string.Empty, false, Call.Value("JoinVIP") == "true", $"Launched {Wanted} to {PlaceId}").ConfigureAwait(false);

                return Call.Reply(Result, Success);
            }

            public static async Task<WebReply> FollowUser(WebCall Call, Account Account)
            {
                if (!Allowed("AllowLaunchAccount")) return Call.NotAllowed();
                if (!Call.Has("Username", out string Username)) return Call.Failed("Invalid Username Parameter");

                (long UserId, RestResponse Response) = FindUserId(Username);

                if (UserId < 0) return Call.Failed($"[{Response?.StatusCode} {Response?.StatusDescription}] Failed to get UserId: {Response?.Content}");

                (bool Success, string Result) = await FollowAndJoin(Call, Account, UserId, Username).ConfigureAwait(false);

                return Call.Reply(Result, Success);
            }

            public static WebReply SetServer(WebCall Call, Account Account)
            {
                if (!Call.Has("PlaceId", out string Place) || !Call.Has("JobId", out string JobId)) return Call.NotFound();
                if (!ReadPlace(Place, out long PlaceId)) return Call.BadPlace();

                string Result = PutInServer(Account, PlaceId, JobId, out bool Success);

                return Call.Reply(Result, Success);
            }

            /// <summary>
            /// Account.BookServer, without a sign-in ticket in what Roblox answered: that has a field for one, and it is not for a caller
            /// who may only choose a server.
            /// </summary>
            private static string PutInServer(Account Account, long PlaceId, string JobId, out bool Success)
            {
                (Success, string Answer) = Account.BookServer(PlaceId, JobId);

                return Regex.Replace(Answer, "(\"authenticationTicket\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*(?:\"|\\\\?$)", "$1null", RegexOptions.IgnoreCase); // $: an answer that was cut off
            }

            public static WebReply SetRecommendedServer(WebCall Call, Account Account)
            {
                long PlaceId = ServerList.ListedPlace;

                if (Call.Has("PlaceId", out string Place) && !ReadPlace(Place, out PlaceId)) return Call.BadPlace();

                List<GameServer> Servers = ListedServers(PlaceId) ?? FetchPublicServers(PlaceId);
                string Last = "No server with free slots was found";
                int Tries = 0;
                bool StartedOver = false;

                Servers.RemoveAll(Each => string.IsNullOrEmpty(Each?.JobId) || (Each.Slots > 0 && Each.PlayerCount >= Each.Slots));

                for (int i = Servers.Count - 1; i >= 0; i--)
                {
                    GameServer Server = Servers[i];

                    if (Tries == MostServerTries)
                    {
                        if (TriedServers.Contains(Server.JobId)) continue;

                        return Call.Failed("Too many failed attempts");
                    }

                    if (!TriedServers.Add(Server.JobId) && !StartedOver) // another request may have just taken it
                    {
                        // A small game has fewer servers than are remembered. Once all were tried, they are tried again
                        if (i == 0 && Tries == 0)
                        {
                            TriedServers.Clear();
                            StartedOver = true;
                            i = Servers.Count;
                        }

                        continue;
                    }

                    Tries++;
                    Last = PutInServer(Account, PlaceId, Server.JobId, out bool Success);

                    if (Success) return Call.Worked(Last);
                }

                return Call.Failed(Last);
            }

            /// <summary>
            /// The public servers the Servers page holds, when they are this place's. Null when there are none, and when the page is
            /// changing them at this moment. The user's private servers are on that page too, and are not for this.
            /// </summary>
            private static List<GameServer> ListedServers(long PlaceId)
            {
                if (ServerList.ListedPlace != PlaceId) return null;

                try
                {
                    List<GameServer> Listed = ServerList.Listed.ToArray().Where(Each => Each != null && !Each.IsPrivate).ToList();

                    return Listed.Count > 0 && ServerList.ListedPlace == PlaceId ? Listed : null;
                }
                catch (ArgumentException) { return null; } // it grew while it was copied
            }

            #endregion

            #region Alias, description, fields and avatar

            public static WebReply SetAlias(WebCall Call, Account Account)
            {
                if (Call.Body.Length == 0) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();
                if (Call.Body.Length > Account.MaxAliasLength) return Call.Failed($"Alias not saved: it is {Call.Body.Length} characters long, {Account.MaxAliasLength} at most", "Alias too long");

                Account.Alias = Call.Body;
                Account.NotifyChanged();

                return Call.Worked($"Set Alias of {Account.Username} to {Call.Body}");
            }

            public static WebReply SetDescription(WebCall Call, Account Account)
            {
                if (Call.Body.Length == 0) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();
                if (Call.Body.Length > Account.MaxDescriptionLength) return Call.Failed($"Description not saved: it is {Call.Body.Length} characters long, {Account.MaxDescriptionLength} at most", "Description too long");

                lock (DescriptionLock) Account.Description = Call.Body;

                Account.NotifyChanged();

                return Call.Worked($"Set Description of {Account.Username} to {Call.Body}");
            }

            public static WebReply AppendDescription(WebCall Call, Account Account)
            {
                if (Call.Body.Length == 0) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();

                lock (DescriptionLock) // two at once would otherwise lose one of the texts
                {
                    string Old = Account.Description ?? string.Empty;
                    int Length = Old.Length + Call.Body.Length;

                    if (Length > Account.MaxDescriptionLength) return Call.Failed($"Nothing added: the description would be {Length} characters long, {Account.MaxDescriptionLength} at most", "Description too long");

                    Account.Description = Old + Call.Body;
                }

                Account.NotifyChanged();

                return Call.Worked($"Appended Description of {Account.Username} with {Call.Body}");
            }

            public static WebReply SetField(WebCall Call, Account Account)
            {
                if (!Call.Has("Field", out string Field) || !Call.Has("Value", out string Value)) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();

                Account.SetField(Field, Value);

                return Call.Worked($"Set Field {Field} to {Value} for {Account.Username}");
            }

            public static WebReply RemoveField(WebCall Call, Account Account)
            {
                if (!Call.Has("Field", out string Field)) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();

                Account.RemoveField(Field);

                return Call.Worked($"Removed Field {Field} from {Account.Username}");
            }

            public static WebReply SetAvatar(WebCall Call, Account Account)
            {
                if (!Call.Body.TryParseJson(out object _)) return Call.NotFound();
                if (!Allowed("AllowAccountEditing")) return Call.NotAllowed();

                Account.WearAvatar(Call.Body);

                return Call.Worked($"Attempting to set avatar of {Account.Username} to {Call.Body}");
            }

            #endregion

            #region Blocking

            public static WebReply Block(WebCall Call, Account Account, bool Unblock)
            {
                string UserId = Call.Value("UserId");

                if (!IsUserId(UserId)) return Call.Failed("Invalid UserId");

                try { return FromRoblox(Call, Account.SetBlocked(UserId, !Unblock)); }
                catch (Exception x) { return Broke(Call, x); }
            }

            public static WebReply GetBlockedList(WebCall Call, Account Account)
            {
                try
                {
                    RestResponse Response = Account.GetBlockedList(out List<string> Ids);

                    // Roblox answers in another shape now; scripts still expect the one it had before
                    return Response.IsSuccessful
                        ? Call.Reply(JsonConvert.SerializeObject(new { blockedUsers = Ids.Select(Id => new { userId = long.Parse(Id, CultureInfo.InvariantCulture) }) }), true, (int)Response.StatusCode)
                        : FromRoblox(Call, Response);
                }
                catch (Exception x) { return Broke(Call, x); }
            }

            public static WebReply UnblockEveryone(WebCall Call, Account Account)
            {
                (bool Success, string Result) = Account.StartUnblockingAll();

                return Call.Reply(Result, Success);
            }

            // Roblox's own answer. Without a connection there is no status, and it counts as any other failure
            private static WebReply FromRoblox(WebCall Call, RestResponse Response) => Call.Reply(Response.Content, Response.IsSuccessful, (int)Response.StatusCode);

            private static WebReply Broke(WebCall Call, Exception x) => Call.Reply(HoldsCookie(x) ? CookieProblem : x.Message, false, 500);

            #endregion
        }

        /// <summary>The last few ids it was given, for several threads at once. The oldest makes room for a new one.</summary>
        private sealed class RecentIds
        {
            private readonly HashSet<string> Known;
            private readonly Queue<string> Order;
            private readonly int Most;

            public RecentIds(int Most)
            {
                this.Most = Most;
                Known = new HashSet<string>(Most);
                Order = new Queue<string>(Most);
            }

            public bool Contains(string Id) { lock (Known) return Known.Contains(Id); }

            public void Clear() { lock (Known) { Known.Clear(); Order.Clear(); } }

            /// <summary>False when it is one of them already.</summary>
            public bool Add(string Id)
            {
                lock (Known)
                {
                    if (Known.Contains(Id)) return false;
                    if (Order.Count == Most) Known.Remove(Order.Dequeue());

                    Known.Add(Id);
                    Order.Enqueue(Id);

                    return true;
                }
            }
        }

        /// <summary>
        /// GetLocks lists the accounts that work together and who holds each. LockAccount and LaunchAndLock find a free
        /// shared account by Account (its username), Group, Alias, Description or Match (any of those) and lock it for
        /// Owner; LaunchAndLock also launches it into PlaceId (and JobId). UnlockAccount frees Account: with Owner only when
        /// that account holds it, without Owner whoever holds it.
        /// </summary>
        private static WebReply HiveRequest(WebCall Call)
        {
            string Method = Call.Method;
            string Value(string Key) => Call.Value(Key);
            WebReply Reply(string Message, bool Success, int Status, string Plain) => Call.Reply(Message, Success, Status, Plain);

            if (Method == "GetLocks")
            {
                if (!Allowed("AllowGetAccounts")) return Call.NotAllowed();

                if (Hive.TeamLink.AskTheMain is string Main) return Reply(Main, false, -1, "Part of a team"); // every account would look free here

                Hive.HiveServer.EnsureLoaded();

                return Reply(JsonConvert.SerializeObject(Hive.HiveServer.Describe(null)), true, -1, null);
            }

            if (Method == "GetQueue")
            {
                if (!Allowed("AllowGetAccounts")) return Call.NotAllowed();

                if (Hive.TeamLink.AskTheMain is string Main) return Reply(Main, false, -1, "Part of a team");

                return Reply(JsonConvert.SerializeObject(Hive.HiveServer.DescribeLine(null)), true, -1, null);
            }

            // Locking, launching and freeing (which closes that account's Roblox) all act on accounts, so they sit behind the same switch as LaunchAccount
            if (!Allowed("AllowLaunchAccount")) return Call.NotAllowed();

            if (!Hive.HiveServer.Running) return Reply("Account Control is not running. Start it first.", false, -1, "Account Control is not running");

            if (Hive.TeamLink.AskTheMain is string Elsewhere) return Reply(Elsewhere, false, -1, "Part of a team");

            Hive.ControlledAccount Owner = string.IsNullOrEmpty(Value("Owner")) ? null : Hive.HiveServer.FindInTeam(Value("Owner"));

            if (Method == "UnlockAccount")
            {
                Hive.ControlledAccount Target = Hive.HiveServer.FindInTeam(Value("Account") ?? string.Empty);

                if (Target == null || Target.LockedBy == null) return Reply("That account is not locked", false, -1, "Not locked");

                if (string.IsNullOrEmpty(Value("Owner")))
                    Hive.HiveServer.ForceRelease(new[] { Target });
                else if (Owner == null || Hive.HiveServer.ReleaseHeldBy(Owner, Target.Username).Count == 0)
                    return Reply($"{Value("Owner")} does not hold {Target.Username}", false, -1, "Not the owner");

                return Reply($"Unlocked {Target.Username}", true, -1, Target.Username);
            }

            if (Owner == null || !Owner.CanUseOthers) return Reply("Owner must be an account in Account Control that has \"Can use other accounts\" turned on", false, -1, "Invalid Owner");

            Hive.HiveQuery Query = Hive.HiveQuery.From(Value);
            bool? Online = bool.TryParse(Value("Online"), out bool WantOnline) ? WantOnline : (bool?)null;
            double Seconds = double.TryParse(Value("Seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Asked) && Asked > 0 && !double.IsInfinity(Asked) ? Asked : 0;

            long PlaceId = 0;

            if (Method == "LaunchAndLock" && (!long.TryParse(Value("PlaceId"), out PlaceId) || PlaceId <= 0)) return Call.BadPlace();

            Func<Hive.ControlledAccount, Task<string>> Launch = null;

            if (Method == "LaunchAndLock")
            {
                string JobId = Value("JobId") ?? string.Empty;
                int Retries = Hive.HiveServer.ReadRetries(Value("Retries"));

                // Like LaunchAccount, this answers straight away; a launch that fails frees the account again and says so in the
                // Teamwork tab's activity list. Retries (0 to 5) tries a failed launch again first.
                Launch = Account => Hive.HiveServer.LaunchClaimed(Owner, Account, PlaceId, JobId, true, Retries);
            }

            string Error = Hive.HiveServer.ClaimSoon(Owner, Query, Online, Seconds, Launch != null, out Hive.ControlledAccount Got, Launch);

            // The same limit on launches per minute as for scripts
            if (Error != null) return Reply(Error, false, Error.StartsWith(Hive.HiveServer.TooManyLaunches) ? 429 : -1, null);

            return Reply(Got.Username, true, -1, null);
        }

        /// <summary>
        /// Starts Roblox for the account and waits until it is started (not until it is in game), so the reply says
        /// whether that worked: Worked when it did, otherwise what went wrong, or what stopped it since it was asked for.
        /// </summary>
        private static async Task<(bool Success, string Result)> JoinAndWait(WebCall Call, Account account, long PlaceId, string JobId, bool FollowUser, bool JoinVIP, string Worked)
        {
            // JoinServer looks only at what was stopped after it began, and the request may have waited long before that
            if (WhyStopped(Call.Asked) is string Stopped) return (false, Stopped);

            string Result;

            account.LaunchedByUserAt = DateTime.UtcNow;

            try { Result = await account.JoinServer(PlaceId, JobId, FollowUser, JoinVIP, Quiet: true, Asked: Call.Asked).ConfigureAwait(false) ?? string.Empty; }
            catch (Exception x)
            {
                bool Secret = HoldsCookie(x);

                Program.Logger.Error($"Web API: failed to launch {account.Username}: {(Secret ? CookieProblem : x)}");

                Result = $"ERROR: {(Secret ? CookieProblem : x.Message)}";
            }

            return Result == "Success" ? (true, Worked) : (false, Result);
        }

        /// <summary>The FollowUser route and LaunchAccount with FollowUser=true: joins the game UserId is in.</summary>
        private static Task<(bool Success, string Result)> FollowAndJoin(WebCall Call, Account account, long UserId, string Who) =>
            JoinAndWait(Call, account, UserId, string.Empty, true, false, $"Joining {Who}'s game on {account.Username}");

        private const int MaxBodyLength = 64 * 1024; // in bytes

        private static readonly TimeSpan BodyTime = TimeSpan.FromSeconds(30);

        /// <summary>Whether this address names its PC as localhost or with an IP address.</summary>
        private static bool IsNoName(Uri Address) => Address != null && (Address.IsLoopback || Address.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6);

        private static bool IsFromWebPage(HttpListenerRequest Request)
        {
            string FetchSite = Request.Headers["Sec-Fetch-Site"];

            return !string.IsNullOrEmpty(Request.Headers["Origin"]) || (!string.IsNullOrEmpty(FetchSite) && FetchSite != "none");
        }

        private static readonly PasswordGuesses Guesses = new PasswordGuesses();

        /// <summary>
        /// Checks passwords and counts the wrong ones, as a short password could otherwise be found by trying them all: thousands
        /// fit in a second. After too many in a minute even the right one is refused until the minute is over, or a guesser would
        /// still see which one it is. The same wrong one again tells a guesser nothing and does not count, so a script with an old
        /// password does not lock out the others. This PC may be wrong far more often: all its scripts count as one sender.
        /// </summary>
        private sealed class PasswordGuesses
        {
            private const int MostFromThisPC = 3000, MostFromOthers = 30;
            private const long Minute = 60000;

            private readonly Dictionary<IPAddress, HashSet<int>> Wrong = new Dictionary<IPAddress, HashSet<int>>(); // hashes: the passwords themselves are not kept
            private long Since;

            public bool Allows(HttpListenerRequest Request, string Sent) =>
                !string.IsNullOrEmpty(Sent) && Allows(Request.RemoteEndPoint.Address, Request.IsLocal, Sent.GetHashCode(), PasswordMatches(Sent), Environment.TickCount64);

            private bool Allows(IPAddress From, bool ThisPC, int Guess, bool Right, long Now)
            {
                bool Loopback = IPAddress.IsLoopback(From); // 127.0.0.2 asking 127.0.0.1 is this PC as well

                // A sender with many addresses counts as one: all of 127.x.x.x, and a device's whole IPv6 network. This PC's address in
                // the network has a count of its own: a web page can make the browser ask there, and must not lock out localhost
                if (Loopback) From = IPAddress.Loopback;
                else if (!ThisPC && From.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !From.IsIPv4MappedToIPv6)
                {
                    byte[] Network = From.GetAddressBytes();

                    Array.Clear(Network, 8, 8);
                    From = new IPAddress(Network);
                }

                int Most = ThisPC || Loopback ? MostFromThisPC : MostFromOthers, Count;

                lock (Wrong)
                {
                    if (Now - Since >= Minute) { Wrong.Clear(); Since = Now; }

                    Wrong.TryGetValue(From, out HashSet<int> Tried);

                    if (Tried?.Count >= Most) return false;
                    if (Right) return true;

                    if (Tried == null) Wrong[From] = Tried = new HashSet<int>();
                    if (!Tried.Add(Guess)) return false;

                    Count = Tried.Count;
                }

                if (Count == Most) Program.Logger.Warn($"Web API: too many wrong passwords from {From}. It is refused for up to a minute");

                return false;
            }
        }

        /// <summary>Compares against the saved password (read each time, so a change in Settings applies at once) in constant time.</summary>
        private static bool PasswordMatches(string Sent)
        {
            string Saved = WebPassword.Value;

            if (string.IsNullOrEmpty(Saved) || Saved.Length < 6 || string.IsNullOrEmpty(Sent)) return false;

            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sent), Encoding.UTF8.GetBytes(Saved));
        }

        private enum BodyResult { Read, TooLarge, Lost }

        /// <summary>
        /// The body as text, of at most <see cref="MaxBodyLength"/> bytes, also when the sender did not say how long it is.
        /// Lost: the sender hung up, or took longer than <see cref="BodyTime"/>.
        /// </summary>
        private static async Task<(BodyResult Result, string Body)> ReadBody(HttpListenerRequest Request)
        {
            Encoding Encoding;

            try { Encoding = Request.ContentEncoding ?? Encoding.UTF8; }
            catch (NotSupportedException) { Encoding = Encoding.UTF8; } // utf-7, which .NET no longer reads

            byte[] Buffer = ArrayPool<byte>.Shared.Rent(4096);
            int Length = 0;

            using (CancellationTokenSource TooLate = new CancellationTokenSource(BodyTime))
            {
                try
                {
                    while (true)
                    {
                        if (Length > MaxBodyLength) break;

                        if (Length == Buffer.Length) // most bodies are tiny, so it starts small
                        {
                            byte[] Larger = ArrayPool<byte>.Shared.Rent(Length * 2);

                            Buffer.AsSpan(0, Length).CopyTo(Larger);
                            ArrayPool<byte>.Shared.Return(Buffer, clearArray: true);
                            Buffer = Larger;
                        }

                        Task<int> Reading = Request.InputStream.ReadAsync(Buffer, Length, Math.Min(Buffer.Length, MaxBodyLength + 1) - Length);

                        _ = Reading.ContinueWith(Each => Each.Exception, TaskContinuationOptions.OnlyOnFaulted); // it fails after it was given up on, with nobody left to look

                        int Read = await Reading.WaitAsync(TooLate.Token).ConfigureAwait(false);

                        if (Read == 0) break;

                        Length += Read;
                    }
                }
                catch (Exception x) when (x is OperationCanceledException || x is HttpListenerException || x is IOException || x is ObjectDisposedException)
                {
                    return (BodyResult.Lost, null); // the buffer is not given back: Windows may still be writing to it
                }
            }

            string Body = null;

            if (Length <= MaxBodyLength)
            {
                using StreamReader Reader = new StreamReader(new MemoryStream(Buffer, 0, Length), Encoding); // also sees a mark at the start that says how it is written

                Body = Reader.ReadToEnd();
            }

            ArrayPool<byte>.Shared.Return(Buffer, clearArray: true); // it can hold a cookie

            return Body == null ? (BodyResult.TooLarge, null) : (BodyResult.Read, Body);
        }

        /// <summary>One page of a place's public servers that are not full, or an empty list when Roblox does not answer.</summary>
        private static List<GameServer> FetchPublicServers(long PlaceId)
        {
            try
            {
                if (PlaceId <= 0) return new List<GameServer>();

                return PublicServers.FetchPage(new ServerQuery { PlaceId = PlaceId, SortOrder = "Desc", ExcludeFullGames = true }).Page?.Servers ?? new List<GameServer>();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not list the servers of place {PlaceId} for the web API: {x.Message}");

                return new List<GameServer>();
            }
        }

        /// <summary>A Roblox user id: digits only, so nothing else can end up in the Roblox URL it is put into.</summary>
        internal static bool IsUserId(string Value) => Value != null && !Value.Contains('\0') /* .NET lets these through at the end */ && long.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out long Id) && Id > 0;
    }
}
