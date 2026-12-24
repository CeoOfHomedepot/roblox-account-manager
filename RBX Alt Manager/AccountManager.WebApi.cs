using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager
{
    // The optional local web server (Settings > Developer) that lets scripts drive the account manager.
    public sealed partial class AccountManager
    {
        private readonly List<ServerData> AttemptedJoins = new List<ServerData>();

        private string WebServerResponse(object Message, bool Success) => JsonConvert.SerializeObject(new { Success, Message });

        private string SendResponse(HttpListenerContext Context)
        {
            HttpListenerRequest request = Context.Request;

            bool V2 = request.Url.AbsolutePath.StartsWith("/v2/");
            string AbsolutePath = V2 ? request.Url.AbsolutePath.Substring(3) : request.Url.AbsolutePath;

            string Reply(string Response, bool Success = false, int Code = -1, string Raw = null)
            {
                Context.Response.StatusCode = Code > 0 ? Code : (Success ? 200 : 400);

                return V2 ? WebServerResponse(Response, Success) : (Raw ?? Response);
            }

            if (!request.IsLocal && !WebServer.Get<bool>("AllowExternalConnections")) return Reply("External connections are not allowed", false, 401, string.Empty);

            // Web pages in a browser on this PC can send requests to localhost too. Browsers mark those requests with
            // Origin or Sec-Fetch-Site (other than "none", which is the user typing the address); scripts and programs don't.
            if (IsFromWebPage(request)) return Reply("Requests from web pages are not allowed", false, 403, "Forbidden");

            // Only localhost or an IP address: a made-up name pointed at 127.0.0.1 is how a page gets around the browser's own checks (DNS rebinding)
            if (!(request.Url.IsLoopback || request.Url.HostNameType == UriHostNameType.IPv4 || request.Url.HostNameType == UriHostNameType.IPv6)) return Reply("Invalid host", false, 400, "Invalid host");

            if (AbsolutePath == "/favicon.ico") return ""; // always return nothing

            if (AbsolutePath == "/Running") return Reply("Flam's Account Manager is running", true, Raw: "true");

            // Every other request needs the password. It only counts when one of 6+ characters is set; leaving it out never passes.
            if (!PasswordMatches(request.Headers["X-RAM-Password"] ?? request.QueryString["Password"])) return Reply("Invalid Password, make sure your password contains 6 or more characters", false, 401, "Invalid Password");

            if (request.ContentLength64 > MaxBodyLength) return Reply("Request body too large", false, 413, "Too large");

            string Body = ReadBody(request);
            string Method = AbsolutePath.Substring(1);
            string Account = request.QueryString["Account"];

            if (Method == "GetAccounts")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetAccounts` not allowed", false, 401, "Method not allowed");

                string GroupFilter = request.QueryString["Group"];
                string Names = string.Join(",", AccountsList.Where(acc => string.IsNullOrEmpty(GroupFilter) || acc.Group == GroupFilter).Select(acc => acc.Username));

                return Reply(Names, true, Raw: Names);
            }

            if (Method == "GetAccountsJson")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetAccountsJson` not allowed", false, 401, "Method not allowed");

                string GroupFilter = request.QueryString["Group"];
                bool ShowCookies = request.QueryString["IncludeCookies"] == "true" && WebServer.Get<bool>("AllowGetCookie");

                List<object> Objects = new List<object>();

                foreach (Account acc in AccountsList)
                {
                    if (!string.IsNullOrEmpty(GroupFilter) && acc.Group != GroupFilter) continue;

                    object AccountObject = new
                    {
                        acc.Username,
                        acc.UserID,
                        acc.Alias,
                        acc.Description,
                        acc.Group,
                        acc.CSRFToken,
                        LastUsed = acc.LastUse.ToRobloxTick(),
                        Cookie = ShowCookies ? acc.SecurityToken : null,
                        acc.Fields,
                    };

                    Objects.Add(AccountObject);
                }

                return Reply(JsonConvert.SerializeObject(Objects), true);
            }

            if (Method == "ImportCookie")
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `ImportCookie` not allowed", false, 401, "Method not allowed");

                // The cookie goes in the body (POST), so it stays out of URLs and logs; older scripts still send ?Cookie=
                string Cookie = !string.IsNullOrWhiteSpace(Body) ? Body.Trim() : request.QueryString["Cookie"];

                if (string.IsNullOrEmpty(Cookie)) return Reply("[ImportCookie] No cookie was given", false, Raw: "false");

                Account New = AddAccount(Cookie);

                bool Success = New != null;

                return Reply(Success ? "Cookie successfully imported" : "[ImportCookie] An error was encountered importing the cookie", Success, Raw: Success ? "true" : "false");
            }

            // Accounts working together through Account Control: who holds which account, and locking, freeing and
            // launching one for an account. They act on Account Control's own accounts and switches, not on a cookie.
            if (Method == "GetLocks" || Method == "GetQueue" || Method == "LockAccount" || Method == "UnlockAccount" || Method == "LaunchAndLock")
                return HiveRequest(Method, request, Reply);

            if (string.IsNullOrEmpty(Account)) return Reply("Empty Account", false);

            Account account = AccountsList.FirstOrDefault(x => x.Username == Account || x.UserID.ToString() == Account);

            if (account == null || !account.GetCSRFToken(out string Token)) return Reply("Invalid Account, the account's cookie may have expired and resulted in the account being logged out", false, Raw: "Invalid Account");

            if (Method == "GetCookie")
            {
                if (!WebServer.Get<bool>("AllowGetCookie")) return Reply("Method `GetCookie` not allowed", false, 401, "Method not allowed");

                return Reply(account.SecurityToken, true);
            }

            if (Method == "LaunchAccount")
            {
                if (!WebServer.Get<bool>("AllowLaunchAccount")) return Reply("Method `LaunchAccount` not allowed", false, 401, "Method not allowed");

                bool ValidPlaceId = long.TryParse(request.QueryString["PlaceId"], out long PlaceId); if (!ValidPlaceId) return Reply("Invalid PlaceId provided", false, Raw: "Invalid PlaceId");

                string JobID = !string.IsNullOrEmpty(request.QueryString["JobId"]) ? request.QueryString["JobId"] : "";
                string FollowUser = request.QueryString["FollowUser"];
                string JoinVIP = request.QueryString["JoinVIP"];

                // With FollowUser=true, PlaceId is the user id to follow: the same as the FollowUser route
                if (FollowUser == "true") return Reply(FollowAndJoin(account, PlaceId, PlaceId.ToString(), out bool Followed), Followed);

                string Result = JoinAndWait(account, PlaceId, JobID, false, JoinVIP == "true", out bool Launched);

                return Reply(Launched ? $"Launched {Account} to {PlaceId}" : Result, Launched);
            }

            if (Method == "FollowUser") // https://github.com/ic3w0lf22/Roblox-Account-Manager/pull/52
            {
                if (!WebServer.Get<bool>("AllowLaunchAccount")) return Reply("Method `FollowUser` not allowed", false, 401, "Method not allowed");

                string User = request.QueryString["Username"]; if (string.IsNullOrEmpty(User)) return Reply("Invalid Username Parameter", false);

                if (!GetUserID(User, out long UserId, out var Response))
                    return Reply($"[{Response.StatusCode} {Response.StatusDescription}] Failed to get UserId: {Response.Content}", false);

                return Reply(FollowAndJoin(account, UserId, User, out bool Followed), Followed);
            }

            if (Method == "GetCSRFToken") return Reply(Token, true);
            if (Method == "GetAlias") return Reply(account.Alias, true);
            if (Method == "GetDescription") return Reply(account.Description, true);

            if ((Method == "BlockUser" || Method == "UnblockUser") && !IsUserId(request.QueryString["UserId"])) return Reply("Invalid UserId", false, Raw: "Invalid UserId");

            if (Method == "BlockUser" && !string.IsNullOrEmpty(request.QueryString["UserId"]))
                try
                {
                    var Res = account.BlockUserId(request.QueryString["UserId"], Context: Context);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "UnblockUser" && !string.IsNullOrEmpty(request.QueryString["UserId"]))
                try
                {
                    var Res = account.UnblockUserId(request.QueryString["UserId"], Context: Context);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "GetBlockedList") try
                {
                    var Res = account.GetBlockedList(out List<string> Blocked, Context);

                    // Roblox's new block list has another shape: scripts keep getting the old { "blockedUsers": [{ "userId" }] }
                    if (Res.IsSuccessful)
                        return Reply(JsonConvert.SerializeObject(new { blockedUsers = Blocked.Select(Id => new { userId = long.Parse(Id) }) }), true, (int)Res.StatusCode);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "UnblockEveryone" && account.UnblockEveryone(out string UbRes) is bool UbSuccess) return Reply(UbRes, UbSuccess);

            if (Method == "SetServer" && !string.IsNullOrEmpty(request.QueryString["PlaceId"]) && !string.IsNullOrEmpty(request.QueryString["JobId"]))
            {
                if (!long.TryParse(request.QueryString["PlaceId"], out long SetPlaceId)) return Reply("Invalid PlaceId provided", false, Raw: "Invalid PlaceId");

                string RSP = account.SetServer(SetPlaceId, request.QueryString["JobId"], out bool Success);

                return Reply(RSP, Success);
            }

            if (Method == "SetRecommendedServer")
            {
                long RecommendedPlaceId = RBX_Alt_Manager.ServerList.CurrentPlaceID;

                if (!string.IsNullOrEmpty(request.QueryString["PlaceId"]) && !long.TryParse(request.QueryString["PlaceId"], out RecommendedPlaceId)) return Reply("Invalid PlaceId provided", false, Raw: "Invalid PlaceId");

                int attempts = 0;
                string res = "No server with free slots was found";

                // The Servers page's last list only helps when it is for this place; otherwise ask Roblox for one.
                List<ServerData> Candidates = RBX_Alt_Manager.ServerList.CurrentPlaceID == RecommendedPlaceId ? RBX_Alt_Manager.ServerList.servers.ToList() : new List<ServerData>();

                if (Candidates.Count == 0) Candidates = FetchPublicServers(RecommendedPlaceId);

                for (int i = Candidates.Count - 1; i >= 0; i--)
                {
                    if (attempts > 10)
                        return Reply("Too many failed attempts", false);

                    ServerData server = Candidates[i];

                    if (server == null || string.IsNullOrEmpty(server.id) || (server.maxPlayers > 0 && server.playing >= server.maxPlayers)) continue;

                    if (AttemptedJoins.FirstOrDefault(x => x.id == server.id) != null) continue;
                    if (AttemptedJoins.Count > 100) AttemptedJoins.Clear();

                    AttemptedJoins.Add(server);

                    attempts++;

                    res = account.SetServer(RecommendedPlaceId, server.id, out bool iSuccess);

                    if (iSuccess)
                        return Reply(res, iSuccess);
                }

                return Reply(res, false);
            }

            if (Method == "GetField" && !string.IsNullOrEmpty(request.QueryString["Field"])) return Reply(account.GetField(request.QueryString["Field"]), true);

            if (Method == "SetField" && !string.IsNullOrEmpty(request.QueryString["Field"]) && !string.IsNullOrEmpty(request.QueryString["Value"]))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetField` not allowed", false, 401, "Method not allowed");

                account.SetField(request.QueryString["Field"], request.QueryString["Value"]);

                return Reply($"Set Field {request.QueryString["Field"]} to {request.QueryString["Value"]} for {account.Username}", true);
            }
            if (Method == "RemoveField" && !string.IsNullOrEmpty(request.QueryString["Field"]))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `RemoveField` not allowed", false, 401, "Method not allowed");

                account.RemoveField(request.QueryString["Field"]);

                return Reply($"Removed Field {request.QueryString["Field"]} from {account.Username}", true);
            }

            if (Method == "SetAvatar" && Body.TryParseJson(out object _))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetAvatar` not allowed", false, 401, "Method not allowed");

                account.SetAvatar(Body);

                return Reply($"Attempting to set avatar of {account.Username} to {Body}", true);
            }

            if (Method == "SetAlias" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetAlias` not allowed", false, 401, "Method not allowed");

                if (Body.Length > RBX_Alt_Manager.Account.MaxAliasLength) return Reply($"Alias not saved: it is {Body.Length} characters long, {RBX_Alt_Manager.Account.MaxAliasLength} at most", false, Raw: "Alias too long");

                account.Alias = Body;
                account.NotifyChanged();

                return Reply($"Set Alias of {account.Username} to {Body}", true);
            }
            if (Method == "SetDescription" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetDescription` not allowed", false, 401, "Method not allowed");

                if (Body.Length > RBX_Alt_Manager.Account.MaxDescriptionLength) return Reply($"Description not saved: it is {Body.Length} characters long, {RBX_Alt_Manager.Account.MaxDescriptionLength} at most", false, Raw: "Description too long");

                account.Description = Body;
                account.NotifyChanged();

                return Reply($"Set Description of {account.Username} to {Body}", true);
            }
            if (Method == "AppendDescription" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `AppendDescription` not allowed", false, 401, "Method not allowed");

                string Whole = account.Description + Body;

                if (Whole.Length > RBX_Alt_Manager.Account.MaxDescriptionLength) return Reply($"Nothing added: the description would be {Whole.Length} characters long, {RBX_Alt_Manager.Account.MaxDescriptionLength} at most", false, Raw: "Description too long");

                account.Description = Whole;
                account.NotifyChanged();

                return Reply($"Appended Description of {account.Username} with {Body}", true);
            }

            return Reply("404 not found", false, 404);
        }

        /// <summary>
        /// GetLocks lists the accounts that work together and who holds each. LockAccount and LaunchAndLock find a free
        /// shared account by Account (its username), Group, Alias, Description or Match (any of those) and lock it for
        /// Owner; LaunchAndLock also launches it into PlaceId (and JobId). UnlockAccount frees Account: with Owner only when
        /// that account holds it, without Owner whoever holds it.
        /// </summary>
        private string HiveRequest(string Method, HttpListenerRequest Request, Func<string, bool, int, string, string> Reply)
        {
            string Value(string Key) => Request.QueryString[Key];

            if (Method == "GetLocks")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetLocks` not allowed", false, 401, "Method not allowed");

                if (Nexus.TeamLink.AskTheMain is string Main) return Reply(Main, false, -1, "Part of a team"); // every account would look free here

                Nexus.NexusServer.EnsureLoaded();

                return Reply(JsonConvert.SerializeObject(Nexus.NexusServer.Describe(null)), true, -1, null);
            }

            if (Method == "GetQueue")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetQueue` not allowed", false, 401, "Method not allowed");

                if (Nexus.TeamLink.AskTheMain is string Main) return Reply(Main, false, -1, "Part of a team");

                return Reply(JsonConvert.SerializeObject(Nexus.NexusServer.DescribeLine(null)), true, -1, null);
            }

            // Locking, launching and freeing (which closes that account's Roblox) all act on accounts, so they sit behind the same switch as LaunchAccount
            if (!WebServer.Get<bool>("AllowLaunchAccount")) return Reply($"Method `{Method}` not allowed", false, 401, "Method not allowed");

            if (!Nexus.NexusServer.Running) return Reply("Account Control is not running. Start it first.", false, -1, "Account Control is not running");

            if (Nexus.TeamLink.AskTheMain is string Elsewhere) return Reply(Elsewhere, false, -1, "Part of a team");

            Nexus.ControlledAccount Owner = string.IsNullOrEmpty(Value("Owner")) ? null : Nexus.NexusServer.FindInTeam(Value("Owner"));

            if (Method == "UnlockAccount")
            {
                Nexus.ControlledAccount Target = Nexus.NexusServer.FindInTeam(Value("Account") ?? string.Empty);

                if (Target == null || Target.LockedBy == null) return Reply("That account is not locked", false, -1, "Not locked");

                if (string.IsNullOrEmpty(Value("Owner")))
                    Nexus.NexusServer.ForceRelease(new[] { Target });
                else if (Owner == null || Nexus.NexusServer.ReleaseHeldBy(Owner, Target.Username).Count == 0)
                    return Reply($"{Value("Owner")} does not hold {Target.Username}", false, -1, "Not the owner");

                return Reply($"Unlocked {Target.Username}", true, -1, Target.Username);
            }

            if (Owner == null || !Owner.CanUseOthers) return Reply("Owner must be an account in Account Control that has \"Can use other accounts\" turned on", false, -1, "Invalid Owner");

            Nexus.HiveQuery Query = Nexus.HiveQuery.From(Value);
            bool? Online = bool.TryParse(Value("Online"), out bool WantOnline) ? WantOnline : (bool?)null;
            double Seconds = double.TryParse(Value("Seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double Asked) && Asked > 0 && !double.IsInfinity(Asked) ? Asked : 0;

            long PlaceId = 0;

            if (Method == "LaunchAndLock" && (!long.TryParse(Value("PlaceId"), out PlaceId) || PlaceId <= 0)) return Reply("Invalid PlaceId provided", false, -1, "Invalid PlaceId");

            // The same limit on launches per minute as for scripts, checked before anything is locked
            if (Method == "LaunchAndLock" && Nexus.NexusServer.LaunchWait(Owner) is int TooSoon && TooSoon > 0) return Reply(Nexus.NexusServer.TooFast(TooSoon), false, 429, null);

            string Error = Nexus.NexusServer.ClaimSoon(Owner, Query, Online, Seconds, Method == "LaunchAndLock", out Nexus.ControlledAccount Got);

            if (Error != null) return Reply(Error, false, -1, null);

            if (Method == "LaunchAndLock")
            {
                string JobId = Value("JobId") ?? string.Empty;

                // Like LaunchAccount, this answers straight away; a launch that fails frees the account again and says so in the
                // Teamwork tab's activity list. Retries (0 to 5) tries a failed launch again first.
                System.Threading.Tasks.Task<string> Launching = Nexus.NexusServer.LaunchClaimed(Owner, Got, PlaceId, JobId, true, Nexus.NexusServer.ReadRetries(Value("Retries")));

                Launching.ContinueWith(Done => Program.Logger.Error($"Account Control: LaunchAndLock for {Owner.Username} failed: {Done.Exception}"), System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            }

            return Reply(Got.Username, true, -1, null);
        }

        /// <summary>
        /// Starts Roblox for the account and waits until it is started (not until it is in game), so the reply says
        /// whether that worked. The web server answers each request on its own thread pool thread, so waiting here holds
        /// up nothing else.
        /// </summary>
        private static string JoinAndWait(Account account, long PlaceId, string JobId, bool FollowUser, bool JoinVIP, out bool Success)
        {
            string Result;

            account.LaunchedByUserAt = DateTime.UtcNow;

            try { Result = account.JoinServer(PlaceId, JobId, FollowUser, JoinVIP, Quiet: true).GetAwaiter().GetResult() ?? string.Empty; }
            catch (Exception x)
            {
                Program.Logger.Error($"Web API: failed to launch {account.Username}: {x}");

                Result = $"ERROR: {x.Message}";
            }

            Success = Result.Contains("Success"); // as the launch queue reads it (AccountManager.Launch.cs)

            return Result;
        }

        /// <summary>The FollowUser route and LaunchAccount with FollowUser=true: joins the game UserId is in.</summary>
        private static string FollowAndJoin(Account account, long UserId, string Who, out bool Success)
        {
            string Result = JoinAndWait(account, UserId, string.Empty, true, false, out Success);

            return Success ? $"Joining {Who}'s game on {account.Username}" : Result;
        }

        private const int MaxBodyLength = 64 * 1024;

        private static bool IsFromWebPage(HttpListenerRequest Request)
        {
            string FetchSite = Request.Headers["Sec-Fetch-Site"];

            return !string.IsNullOrEmpty(Request.Headers["Origin"]) || (!string.IsNullOrEmpty(FetchSite) && FetchSite != "none");
        }

        /// <summary>Compares against the saved password (read each time, so a change in Settings applies at once) in constant time.</summary>
        private static bool PasswordMatches(string Sent)
        {
            string Saved = WebServer.Get("Password");

            if (string.IsNullOrEmpty(Saved) || Saved.Length < 6 || string.IsNullOrEmpty(Sent)) return false;

            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sent), Encoding.UTF8.GetBytes(Saved));
        }

        /// <summary>Reads at most <see cref="MaxBodyLength"/> characters of the body, even when the sender gave no length.</summary>
        private static string ReadBody(HttpListenerRequest Request)
        {
            if (!Request.HasEntityBody) return string.Empty;

            using StreamReader Reader = new StreamReader(Request.InputStream, Request.ContentEncoding ?? Encoding.UTF8);

            // Read a little at a time: most bodies are tiny, and a buffer of the largest allowed size would be 128 KB per request.
            char[] Buffer = new char[4096];
            StringBuilder Body = new StringBuilder();
            int Read;

            while (Body.Length < MaxBodyLength && (Read = Reader.Read(Buffer, 0, Math.Min(Buffer.Length, MaxBodyLength - Body.Length))) > 0) Body.Append(Buffer, 0, Read);

            return Body.ToString();
        }

        /// <summary>One page of a place's public servers that are not full, or an empty list when Roblox does not answer.</summary>
        private static List<ServerData> FetchPublicServers(long PlaceId)
        {
            try
            {
                if (PlaceId <= 0) return new List<ServerData>();

                return PublicServers.FetchPage(new ServerQuery { PlaceId = PlaceId, SortOrder = "Desc", ExcludeFullGames = true }).Page?.data ?? new List<ServerData>();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not list the servers of place {PlaceId} for the web API: {x.Message}");

                return new List<ServerData>();
            }
        }

        /// <summary>A Roblox user id: digits only, so nothing else can end up in the Roblox URL it is put into.</summary>
        internal static bool IsUserId(string Value) => long.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out long Id) && Id > 0;
    }
}
