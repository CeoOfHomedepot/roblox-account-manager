using Newtonsoft.Json.Linq;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

/// <summary>What an account asks Roblox, and how it starts it. Answers are made up and no Roblox is started.</summary>
internal static partial class Runner
{
    private sealed class Site : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string What, string Body, HttpRequestHeaders Headers)> Asked = new();
        public readonly Dictionary<string, Func<HttpResponseMessage>> Answers = new();
        public sealed class HttpRequestHeaders { public string Csrf, Cookie, Referer; }

        public static HttpResponseMessage Say(int Status, string Text = "", params (string Name, string Value)[] Headers)
        {
            HttpResponseMessage Reply = new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Text, Encoding.UTF8, "application/json") };
            foreach ((string Name, string Value) in Headers) Reply.Headers.TryAddWithoutValidation(Name, Value);
            return Reply;
        }

        public void On(string What, int Status, string Text = "", params (string, string)[] Headers) => Answers[What] = () => Say(Status, Text, Headers);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            string One(string Name) => Request.Headers.TryGetValues(Name, out var Values) ? string.Join(";", Values) : null;
            string What = $"{Request.Method} {Request.RequestUri.Host.Replace(".roblox.com", "")}{Request.RequestUri.PathAndQuery}";

            Asked.Enqueue((What, Request.Content == null ? null : await Request.Content.ReadAsStringAsync(Token), new HttpRequestHeaders { Csrf = One("X-CSRF-TOKEN"), Cookie = One("Cookie"), Referer = One("Referer") }));

            HttpResponseMessage Reply = (Answers.TryGetValue(What, out var Answer) ? Answer : () => Say(599, "unexpected"))();
            Reply.RequestMessage = Request;
            return Reply;
        }

        public string[] Take() { string[] All = Asked.Select(Each => Each.What).ToArray(); Asked.Clear(); return All; }
        public (string What, string Body, HttpRequestHeaders Headers) Find(string What) => Asked.LastOrDefault(Each => Each.What == What);
    }

    private const string Ticket_ = "POST auth/v1/authentication-ticket/", PinAddress = "GET auth/v1/account/pin/";

    private static readonly string[] ClientNames = { "MainClient", "AvatarClient", "FriendsClient", "UsersClient", "AuthClient", "EconClient", "AccountClient", "GameJoinClient", "Web13Client", "ApisClient" };

    /// <summary>With every client answered by a made-up Roblox, one signed-in account and the app's boxes caught.</summary>
    private static void WithSite(Action<Site, Account, List<string>> Do)
    {
        Site Fake = new Site();
        object[] Before = ClientNames.Select(Each => typeof(AccountManager).GetField(Each).GetValue(null)).ToArray();
        FieldInfo Boxes = T("JoinPrivacy").GetField("Show", Any);
        object Shown = Boxes.GetValue(null);
        List<string> Told = new List<string>();
        List<Account> Listed = AccountManager.ListedAccounts;
        Account A = new Account { Username = "Tester", RobloxId = 501, SignInWorked = true, SignInCookie = "COOKIE-ONE" };

        Func<string, RBX_Alt_Manager.MessageBoxButtons, RBX_Alt_Manager.MessageBoxIcon, RBX_Alt_Manager.DialogResult> Catch = (Text, Buttons, Icon) => { Told.Add(Text); return RBX_Alt_Manager.DialogResult.Yes; };

        try
        {
            foreach (string Each in ClientNames)
                typeof(AccountManager).GetField(Each).SetValue(null, new RestClient(new RestClientOptions("https://" + (Each == "Web13Client" ? "web" : "www") + ".roblox.com/") { ConfigureMessageHandler = _ => Fake, FollowRedirects = false }));
            Boxes.SetValue(null, Catch);
            AccountManager.ListedAccounts = new List<Account> { A };
            Fake.On(Ticket_, 403, "", ("X-Csrf-Token", "TOKEN-1"));
            Fake.On(PinAddress, 404);

            Do(Fake, A, Told);
        }
        finally
        {
            for (int i = 0; i < ClientNames.Length; i++) typeof(AccountManager).GetField(ClientNames[i]).SetValue(null, Before[i]);
            Boxes.SetValue(null, Shown);
            AccountManager.ListedAccounts = Listed;
            AccountManager.AnySignedIn = null;
        }
    }

    private static string Message(Action Do) { try { Do(); return null; } catch (Exception x) { return x.Message; } }

    private static void SigningIn() => WithSite((Fake, A, Told) =>
    {
        Check("a security token, its header in any case", A.TryFetchToken(out string Token) && Token == "TOKEN-1" && A.RequestToken == "TOKEN-1" && A.LastUse > DateTime.Now.AddMinutes(-1));
        Fake.On(Ticket_, 403);
        Check("no header: none", !A.TryFetchToken(out Token) && Token == "" && A.RequestToken == "");
        Fake.On(Ticket_, 401, "{\"errors\":[]}");
        Check("signed out: " + (A.TryFetchToken(out Token), Token), !A.TryFetchToken(out Token) && Token == "[401 Unauthorized] {\"errors\":[]}");
        Check("not signed in", !new Account().TryFetchToken(out Token) && Token == Account.NeedsLoginMessage);

        // The ticket, with a token Roblox has replaced
        int Times = 0;
        Fake.Answers[Ticket_] = () => ++Times == 1 ? Site.Say(403, "", ("x-csrf-token", "TOKEN-2")) : Site.Say(200, "", ("RBX-Authentication-Ticket", "TICKET"));
        Fake.Take();
        Check("a ticket", A.TryGetTicket(out string Ticket, out string Why, "TOKEN-1") && Ticket == "TICKET" && Why == "" && Times == 2 && A.RequestToken == "TOKEN-2");
        var Sent = Fake.Asked.ToArray();
        Check("sent as the website does", Sent[0].Headers.Csrf == "TOKEN-1" && Sent[1].Headers.Csrf == "TOKEN-2" && Sent[1].Body == "{}" && Sent[1].Headers.Referer == "https://www.roblox.com/" && Sent[1].Headers.Cookie.Contains("COOKIE-ONE"));
        Times = 0;
        Fake.Answers[Ticket_] = () => Site.Say(403, "no", ("x-csrf-token", "TOKEN-" + ++Times + "x"));
        Check("a new token is tried once", !A.TryGetTicket(out Ticket, out Why, "T") && Ticket == "" && Times == 2 && Why.Length > 0 && A.RequestTokenAt == DateTime.MinValue);

        // What the account page gives for a cookie
        foreach ((string Json, bool Good) in new[] { ("{\"UserId\":7,\"Name\":\"N\",\"DisplayName\":\"D\",\"SomethingNew\":{\"a\":1}}", true), ("{}", false), ("null", false), ("[]", false), ("", false), ("<html>", false), ("{\"UserId\":0,\"Name\":\"N\"}", false), ("{\"UserId\":7}", false), ("{\"UserId\":\"7\",\"Name\":5}", false) })
        {
            AccountManager.AnySignedIn = null;
            Fake.On("GET www/my/account/json", 200, Json);
            Account B = Account.FromCookie("COOKIE-NEW");
            Check($"an account from {Json}", B.SignInWorked == Good && AccountManager.AnySignedIn == (Good ? B : null) && (!Good || (B.RobloxId == 7 && B.Username == "N" && B.DisplayName == "D")));
        }

        // Finding a user while the account that asks has a damaged cookie
        AccountManager.AnySignedIn = new Account { SignInCookie = "COOKIE;\r\n" };
        Fake.On("POST users/v1/usernames/users", 200, "{\"data\":[{\"id\":88}]}");
        Check("a user's id, asked without the damaged cookie", AccountManager.FindUserId("Who").Id == 88 && Fake.Find("POST users/v1/usernames/users").Body == "{\"usernames\":[\"Who\"]}" && Fake.Find("POST users/v1/usernames/users").Headers.Cookie == null);
        Fake.On("POST users/v1/usernames/users", 200, "{\"data\":[]}");
        Check("nobody", AccountManager.FindUserId("Who") is (-1, not null));
        Check("a damaged cookie is not added", AccountManager.AddByCookie("COOKIE;\r\n") == null && AccountManager.ListedAccounts.Count == 1);
    });

    private static void AccountSettings() => WithSite((Fake, A, Told) =>
    {
        string Last() => Told.LastOrDefault();

        // The PIN
        foreach ((int Status, string Json, bool Open) in new[] { (404, "", true), (410, "", true), (200, "{\"isEnabled\":false}", true), (200, "{\"isEnabled\":true,\"unlockedUntil\":120}", true), (200, "{\"isEnabled\":true,\"unlockedUntil\":null}", false), (200, "odd", false), (200, "[]", false), (500, "", false) })
        {
            Fake.On(PinAddress, Status, Json); Told.Clear();
            Check($"PIN {Status} {Json}", A.SettingsAreOpen() == Open && (Open ? Told.Count == 0 : Last() == "Pin required!") && A.SettingsAreOpen(true) == Open && Told.Count == (Open ? 0 : 1));
        }
        Check("a PIN has 4 digits", !A.OpenSettings("123") && Last() == "The PIN is 4 digits.");
        const string Unlock = "POST auth/v1/account/pin/unlock";
        Fake.On(Unlock, 200, "{\"isEnabled\":true,\"unlockedUntil\":300}");
        Check("unlocked", A.OpenSettings("1234") && Last() == "Pin unlocked for 5 minutes" && Fake.Find(Unlock).Body == "pin=1234" && A.SettingsOpenUntil > DateTime.Now.AddSeconds(290) && A.SettingsAreOpen());
        A.SettingsOpenUntil = default;
        Fake.On(Unlock, 403, "{\"errors\":[{\"code\":4,\"message\":\"Incorrect PIN\"}]}");
        Check("the wrong PIN: " + Last(), !A.OpenSettings("1234") && Last().Contains("Incorrect PIN"));
        Fake.On(PinAddress, 404);

        // The password
        const string Change = "POST auth/v2/user/passwords/change";
        (string, string) Renewed(string Cookie) => ("Set-Cookie", $".ROBLOSECURITY={Cookie}; domain=.roblox.com; path=/; secure; HttpOnly");

        AccountManager.General.Set("SavePasswords", "true"); A.Password = "old";
        Fake.On(Change, 200, "{}", Renewed("COOKIE-TWO")); Told.Clear();
        Check($"a password with a new cookie: {Last()}", A.ReplacePassword("old", "n&w") && A.SignInCookie == "COOKIE-TWO" && A.Password == "n&w" && string.Join("|", Told) == "Password changed!" && Fake.Find(Change).Body == "currentPassword=old&newPassword=n%26w");
        AccountManager.General.Set("SavePasswords", "false");
        Fake.On(Change, 200, "{}"); Told.Clear();
        Check("a password without a new cookie: said once", A.ReplacePassword("old", "new") && A.SignInCookie == "COOKIE-TWO" && A.Password == "" && Told.Count == 1 && Last().StartsWith("Password changed!") && Last().Contains("signed in again"));
        AccountManager.General.Set("SavePasswords", "true");
        Fake.On(Change, 403, "{\"errors\":[{\"code\":8,\"message\":\"Your current password is wrong\"}]}"); A.Password = "kept"; Told.Clear();
        Check("a refused password", !A.ReplacePassword("x", "y") && A.Password == "kept" && Last().StartsWith("Failed to change password!") && Last().Contains("current password is wrong"));

        // Signing out elsewhere
        const string Out = "POST auth/v2/logoutfromallsessionsandreauthenticate";
        Fake.On(Out, 200, "{}", Renewed("COOKIE-THREE")); Told.Clear();
        Check("signed out elsewhere", A.EndOtherSessions() && A.SignInCookie == "COOKIE-THREE" && string.Join("|", Told) == "Signed out of all other sessions!");
        Fake.On(Out, 200, "{}"); Told.Clear();
        Check("without a new cookie: a warning first", A.EndOtherSessions() && Told.Count == 2 && Told[0].Contains("signed in again"));
        Fake.On(Out, 500); Told.Clear();
        Check("quietly: no box", !A.EndOtherSessions(true) && Told.Count == 0 && !A.EndOtherSessions() && Last() == "Failed to log out of other sessions!");

        // The e-mail address
        const string Mail = "POST accountsettings/v1/email";
        Fake.On(Mail, 200);
        Check("e-mail", A.ReplaceEmail("p", "a@b.c") && Last() == "Email changed!" && Fake.Find(Mail).Body == "password=p&emailAddress=a%40b.c");
        Fake.On(Mail, 400, "{\"errors\":[{\"message\":\"Bad address\"}]}");
        Check("e-mail refused", !A.ReplaceEmail("p", "x") && Last().StartsWith("Failed to change email") && Last().Contains("Bad address"));

        // A server booked ahead
        const string Book = "POST gamejoin/v1/join-game-instance";
        Fake.On(Book, 200, "{\"joinScriptUrl\":\"https://x\"}");
        Check("booked", A.BookServer(5, "job") == (true, "Success") && JToken.DeepEquals(JObject.Parse(Fake.Find(Book).Body), JObject.Parse("{\"gameId\":\"job\",\"placeId\":5}")) && Fake.Find(Book).Headers.Csrf == "TOKEN-1");
        Fake.On(Book, 200, "{\"joinScriptUrl\":null,\"message\":\"full\"}");
        Check("booked, but Roblox says something", A.BookServer(5, "job") == (true, "{\"joinScriptUrl\":null,\"message\":\"full\"}"));
        Fake.On(Book, 200, "{\"joinScriptUrl\":null,\"authenticationTicket\":\"SECRET\",\"message\":\"full\"}");
        Check("without what signs in", A.BookServer(5, "job") == (true, "{\"joinScriptUrl\":null,\"message\":\"full\"}"));
        Fake.On(Book, 400, "bad");
        Check("not booked", A.BookServer(5, "job") is (false, string Refusal) && Refusal.StartsWith("Failed BadRequest: bad"));

        int Tokens(Action Do) { Fake.Take(); Do(); return Fake.Take().Count(Each => Each == Ticket_); }
        A.TryFetchToken(out _);
        Check("a token is used again, also after a full server", Tokens(() => { for (int i = 0; i < 3; i++) A.BookServer(5, "job"); }) == 0);
        Fake.On(Book, 403, "Token Validation Failed");
        Check("a refused token is not", Tokens(() => A.BookServer(5, "job")) == 0 && Tokens(() => A.BookServer(5, "job")) == 1);

        // Friends and names
        Fake.On("POST users/v1/usernames/users", 200, "{\"data\":[{\"id\":88}]}"); Fake.On("POST friends/v1/users/88/request-friendship", 200, "{}");
        Check("a friend request", A.Befriend("Who"));
        Fake.On("POST friends/v1/users/88/request-friendship", 400, "{}");
        Check("a refused one", !A.Befriend("Who"));
        const string Rename = "PATCH users/v1/users/501/display-names";
        Fake.On(Rename, 200, "{}");
        Check("a display name", Message(() => A.ChangeDisplayName("New")) == null && Fake.Find(Rename).Body == "{\"newDisplayName\":\"New\"}");
        Fake.On(Rename, 400, "{\"errors\":[{\"message\":\"Too soon\"}]}");
        Check("Roblox's reason", Message(() => A.ChangeDisplayName("New")) == "Too soon");
        Fake.On(Rename, 502, "<html>");
        Check("no JSON: " + Message(() => A.ChangeDisplayName("New")), Message(() => A.ChangeDisplayName("New")).StartsWith("Something went wrong\n502") && Message(() => A.ChangeDisplayName("New")).Contains("<html>"));

        // An avatar, part by part
        string[] Parts = { "POST www/v1/avatar/set-player-avatar-type", "POST www/v1/avatar/set-scales", "POST www/v1/avatar/set-body-colors", "POST www/v2/avatar/set-wearing-assets" };
        foreach (string Each in Parts) Fake.On(Each, Each.Contains("scales") ? 500 : 200, "{\"invalidAssetIds\":[]}");
        Fake.Take();
        A.WearAvatar("{\"assets\":[{\"id\":3}],\"bodyColors\":{\"c\":2},\"scale\":{\"h\":1},\"playerAvatarType\":\"R15\",\"more\":1}");
        Check("an avatar in order, also after a refusal", Fake.Asked.Select(Each => Each.What).Where(Each => Each != Ticket_).SequenceEqual(Parts));
        Check("each part", Fake.Find(Parts[0]).Body == "{\"playerAvatarType\":\"R15\"}" && Fake.Find(Parts[1]).Body == "{\"h\":1}" && Fake.Find(Parts[2]).Body == "{\"c\":2}" && Fake.Find(Parts[3]).Body == "{\"assets\":[{\"id\":3}]}");
        Fake.Take();
        foreach (string Odd in new[] { "", "null", "[1]", "x", "{}" }) A.WearAvatar(Odd);
        Check("nothing to put on", !Fake.Asked.Any(Each => Each.What.Contains("avatar")));

        // The code of another device. No box can be shown here, so the question is answered with no
        const string Enter = "POST apis/auth-token-service/v1/login/enterCode", Confirm = "POST apis/auth-token-service/v1/login/validateCode";
        Check("a code has 6 characters", A.ApproveDevice(" 12345 ").Result == "Quick Log In codes are 6 characters long.");
        Fake.On(Enter, 400, "{\"message\":\"CodeInvalid\"}");
        Check("a refused code: " + A.ApproveDevice("ABC123").Result, A.ApproveDevice("ABC123").Result.Contains("expired") && A.ApproveDevice("ABC123").Result.Contains("CodeInvalid"));
        Fake.On(Enter, 200, "{\"deviceInfo\":\"PC\",\"location\":\"Here\"}"); Fake.On(Confirm, 200, "{}"); Fake.Take();
        string Filed = Tools.MD5("Quick Log In.Please confirm you are logging in with this device.Device: PC\nLocation: Here");
        AccountManager.Prompts.Set(Filed, "true");
        Check("a saved yes is never used", A.ApproveDevice(" ABC123 ").Result == "" && Fake.Find(Enter).Body == "{\"code\":\"ABC123\"}" && Fake.Find(Confirm).What == null);
        AccountManager.Prompts.Remove(Filed);
        Fake.On(Ticket_, 401);
        A.RequestToken = null;
        Check("signed out", A.ApproveDevice("ABC123").Result.Contains("expired") && Message(() => A.ChangeDisplayName("x")).StartsWith("Invalid Account Session!") && A.BookServer(1, "").Answer.StartsWith("ERROR: Account Session Expired"));
    });

    private static string LinkOf(params object[] With) => (string)typeof(Account).GetMethod("MakeLaunchLink", Any).Invoke(null, With);

    private static void LaunchLinks()
    {
        string Expected(string Inner, string Channel = "") => "roblox-player:1+launchmode:play+gameinfo:TI-CK+launchtime:1700000000123+placelauncherurl:" + Inner + "+browsertrackerid:123456234567+robloxLocale:en_us+gameLocale:en_us+channel:" + Channel + "+LaunchExp:InApp";
        string Make(string Job, bool Private = false, string LinkCode = "", bool Follow = false, bool Teleport = false, string Channel = "") => LinkOf("TI-CK", 1700000000123L, "123456234567", 99L, Job, Private, LinkCode, Follow, Teleport, Channel);
        const string Start = "https%3a%2f%2fassetgame.roblox.com%2fgame%2fPlaceLauncher.ashx%3frequest%3d";

        Check("link: a game", Make("") == Expected(Start + "RequestGame%26browserTrackerId%3d123456234567%26placeId%3d99%26isPlayTogetherGame%3dfalse") && Make(null) == Make(""));
        Check("link: a server", Make("0a-1b") == Expected(Start + "RequestGameJob%26browserTrackerId%3d123456234567%26placeId%3d99%26gameId%3d0a-1b%26isPlayTogetherGame%3dfalse"));
        Check("link: teleport, on a channel", Make("", Teleport: true, Channel: "zbeta") == Expected(Start + "RequestGame%26browserTrackerId%3d123456234567%26placeId%3d99%26isPlayTogetherGame%3dfalse%26isTeleport%3dtrue", "zbeta"));
        Check("link: a private server", Make("a-b-c-d-e", true, "777") == Expected(Start + "RequestPrivateGame%26placeId%3d99%26accessCode%3da-b-c-d-e%26linkCode%3d777"));
        Check("link: only a link code, and private before following", Make("", true, "777", true) == Expected(Start + "RequestPrivateGame%26placeId%3d99%26accessCode%3d%26linkCode%3d777"));
        Check("link: following", Make("", Follow: true) == Expected(Start + "RequestFollowUser%26userId%3d99"));

        string Odd = Make("x&placeId=1+browsertrackerid:9 ");
        string Inner = HttpUtility.UrlDecode(Odd.Split("placelauncherurl:")[1].Split('+')[0]);
        Check("link: an odd job id adds nothing: " + Inner, HttpUtility.ParseQueryString(new Uri(Inner).Query)["placeId"] == "99" && HttpUtility.ParseQueryString(new Uri(Inner).Query)["gameId"] == "x&placeId=1+browsertrackerid:9 " && Odd.Split("+browsertrackerid:").Length == 2);
        Check("Roblox's own reader finds whose it is", (string)T("RobloxCommandLine").GetMethod("GetTrackerId", Any).Invoke(null, new object[] { Odd }) == "123456234567");

        string Read(string Page) => (string)typeof(Account).GetMethod("ReadAccessCode", Any).Invoke(null, new object[] { Page });
        Check("an access code in a page", Read("<a onclick=\"Roblox.GameLauncher.joinPrivateGame(123, '0a1b-22-33-44-5f_', 'x')\">") == "0a1b-22-33-44-5f_");
        Check("none", new[] { null, "", "Roblox.GameLauncher.joinPrivateGame(123, 'a-b-c')", "joinPrivateGame(1, 'a-b-c-d-e')" }.All(Each => Read(Each) == ""));
    }

    private static void Launching() => WithSite((Fake, A, Told) =>
    {
        const string Settings = "GET apis/user-settings-api/v1/user-settings";
        FieldInfo Open = typeof(Account).GetField("OpenLink", Any), Changes = typeof(Account).GetField("ChangesRoblox", Any);
        PropertyInfo Games = typeof(ServerList).GetProperty("GamesClient", Any);
        object OpenBefore = Open.GetValue(null), GamesBefore = Games.GetValue(null);
        object InstanceBefore = AccountManager.Instance;
        string Started = null;
        Exception Fails = null;
        Func<string, Process> Catch = Link => { if (Fails != null) throw Fails; Started = Link; return null; };
        var Codes = (System.Collections.IDictionary)typeof(Account).GetField("LinkAccessCodes", Any).GetValue(null);
        FieldInfo Lists = typeof(ShuffledServers).GetField("Listings", Any);

        string Go(string Job = "", bool Vip = false, bool Follow = false, Func<string> Stop = null, bool Quiet = true)
        {
            Started = null; Fake.Take();
            SetCore("LastRobloxStart", DateTime.MinValue); // no pause between the launches here
            return A.JoinServer(99, Job, Follow, Vip, Quiet: Quiet, Stop: Stop).GetAwaiter().GetResult();
        }
        string Wanted() => Started == null ? null : HttpUtility.UrlDecode(Started.Split("placelauncherurl:")[1].Split('+')[0]).Split("request=")[1];

        try
        {
            // Nothing of the Roblox on this PC is looked at or changed
            foreach (string Each in new[] { "EnableMultiRbx", "AutoCloseLastProcess", "StopRobloxBackground" }) AccountManager.General.Set(Each, "false");
            Open.SetValue(null, Catch); Changes.SetValue(null, false);
            if (AccountManager.Instance == null) typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            void Tickets() => Fake.Answers[Ticket_] = () => Fake.Asked.Last().Headers.Csrf == null ? Site.Say(403, "", ("x-csrf-token", "TOKEN-1")) : Site.Say(200, "", ("rbx-authentication-ticket", "SECRET-TICKET"));
            Tickets();
            Fake.On(Settings, 200, "{\"privateServerPrivacy\":\"AllUsers\"}");

            Check("a game: " + Go("job"), Go("job") == "Success" && Wanted().StartsWith("RequestGameJob&browserTrackerId=" + A.TrackerId) && Started.Contains("+gameinfo:SECRET-TICKET+") && A.TrackerId.Length == 12);
            Check("following", Go(Follow: true) == "Success" && Wanted() == "RequestFollowUser&userId=99");

            // Private servers
            const string Link = "https://www.roblox.com/games/99/x?privateServerLinkCode=777", Page = "GET www/games/99?privateServerLinkCode=777", Older = "GET web/games/99?privateServerLinkCode=777";
            const string Text = "Roblox.GameLauncher.joinPrivateGame(99, 'a-b-c-d-CODE')";
            Fake.On(Page, 404);
            Check("a link without a code: the link code alone", Go(Link) == "Success" && Wanted() == "RequestPrivateGame&placeId=99&accessCode=&linkCode=777" && Codes.Count == 0);
            Fake.On(Page, 302, "", ("Location", "https://web.roblox.com/x")); Fake.On(Older, 200, Text);
            Check("sent on to another address", Go(Link) == "Success" && Wanted() == "RequestPrivateGame&placeId=99&accessCode=a-b-c-d-CODE&linkCode=777" && Fake.Find(Older).Headers.Csrf == "TOKEN-1");
            Check("read once", Go(Link) == "Success" && Wanted().Contains("a-b-c-d-CODE") && Fake.Find(Page).What == null);
            Check("an access code, asked about once in a while", Go("v-i-p", Vip: true) == "Success" && Wanted() == "RequestPrivateGame&placeId=99&accessCode=v-i-p&linkCode=" && Fake.Find(Settings).What == null);
            FieldInfo Asked = typeof(Account).GetField("PrivateServerInvitesOpenAt", Any);
            Asked.SetValue(A, DateTime.MinValue); Fake.On(Settings, 200, "{\"privateServerPrivacy\":\"NoOne\"}");
            Check("not allowed into private servers: goes on, nothing changed", Go("v-i-p", Vip: true) == "Success" && !Fake.Asked.Any(Each => Each.What.StartsWith("POST apis")) && (DateTime)Asked.GetValue(A) == DateTime.MinValue);
            Fake.On(Settings, 500);
            Check("can't be read: goes on", Go("v-i-p", Vip: true) == "Success");

            // A shuffled server is given back on every way out but a start
            Fake.On("GET www/v1/games/99/servers/public?sortOrder=Asc&limit=100", 200, "{\"data\":[{\"id\":\"S1\",\"playing\":1,\"maxPlayers\":10}]}");
            Games.SetValue(null, new RestClient(new RestClientOptions("https://www.roblox.com/") { ConfigureMessageHandler = _ => Fake }));
            ((System.Collections.IDictionary)Lists.GetValue(null)).Clear();
            int Counted() => ((System.Collections.IDictionary)Lists.GetValue(null)).Values.Cast<object>().Sum(Each => ((Dictionary<string, int>)Each.GetType().GetField("Sent").GetValue(Each)).Values.Sum());
            AccountManager.ShuffleJobID = true;

            Check("shuffled: " + Go(), Counted() == 1 && Wanted().Contains("gameId=S1"));

            A.RequestTokenAt = DateTime.Now; Fake.On(Ticket_, 500, "down");
            string Refused = Go();
            Check("no ticket: " + Refused, Refused.StartsWith("ERROR: Roblox would not give Tester a launch ticket, so the game could not start.\n\nRoblox replied: ") && Counted() == 1 && Started == null);
            Tickets();

            int Looks = 0;
            for (int After = 1; After <= 6; After++) // every place where it is looked at, up to the last moment
            {
                Looks = 0;
                Check($"stopped at look {After + 1}", Go(Stop: () => ++Looks > After ? "ERROR: enough" : null) == "ERROR: enough" && Counted() == 1 && Started == null && Looks == After + 1);
            }
            Looks = 0;
            Check("and not at another one", Go(Stop: () => { Looks++; return null; }) == "Success" && Looks == 7 && Counted() == 2);
            ((System.Collections.IDictionary)Lists.GetValue(null)).Clear(); Go();
            Looks = 0;
            Check("stopped before the start", Go(Stop: () => ++Looks > 1 ? "ERROR: enough" : null) == "ERROR: enough" && Counted() == 1 && Started == null);
            Looks = 0;
            Check("stopped at the last moment", Go(Stop: () => ++Looks > 3 ? "ERROR: enough" : null) == "ERROR: enough" && Counted() == 1 && Started == null);
            Looks = 0;
            Check("stopped while it waited to start", Go(Stop: () => ++Looks > 2 ? "ERROR: enough" : null) == "ERROR: enough" && Counted() == 1 && Started == null);

            Looks = 0; Fake.Take();
            Check("stopped before a ticket is asked for", Go(Stop: () => ++Looks > 1 ? "ERROR: enough" : null) == "ERROR: enough" && Counted() == 1 && !Fake.Asked.Any(Each => Each.What == Ticket_ && Each.Headers.Csrf != null));
            Looks = 0;
            Check("removed meanwhile", Go(Stop: () => { if (++Looks == 2) AccountManager.ListedAccounts.Remove(A); return null; }) == "ERROR: The account was removed" && Counted() == 1 && Started == null);
            AccountManager.ListedAccounts.Add(A);

            Fails = new Win32Exception(2, "An error occurred trying to start 'roblox-player:...SECRET-TICKET'");
            string Reason = new Win32Exception(2).Message, Quietly = Go(), Shown = Go(Quiet: false);
            Check("Windows can't start it: " + Quietly, Quietly == "ERROR: " + Reason && Counted() == 1);
            Check("and told: " + Shown, Shown == "ERROR: Failed to launch Roblox! Try re-installing Roblox.\n\n" + Reason && Counted() == 1);
            Fails = new InvalidOperationException("SECRET-TICKET");
            Check("another error", !Go().Contains("SECRET") && Counted() == 1);
            Fails = null;
            AccountManager.ShuffleJobID = false;

            A.RequestToken = null; Fake.On(Ticket_, 401, "out");
            Check("signed out: " + Go("j"), Go("j") == "ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n[401 Unauthorized] out");

            Fake.On(Ticket_, 400, new string('x', 5000));
            Check("a long answer is cut", Go("j").Length < 500);
            A.RequestTokenAt = DateTime.MinValue; Fake.On(Ticket_, 503, "down");
            Check("Roblox is down: not to be added again: " + Go("j"), Go("j").StartsWith("ERROR: Roblox did not answer, or is too busy right now. Try again later.\n[503"));

            // The user's own launch: Cancel stops the account that is on its way, and so does launching it again
            Tickets(); A.RequestTokenAt = DateTime.MinValue;
            FieldInfo Running = typeof(AccountManager).GetField("LauncherToken", Any);
            object RunningBefore = Running.GetValue(AccountManager.Instance);
            string Meanwhile(Action Do)
            {
                Running.SetValue(AccountManager.Instance, new System.Threading.CancellationTokenSource());
                FieldInfo Turns = typeof(AccountManager).GetField("LaunchTurn", Any);
                Turns.SetValue(AccountManager.Instance, (int)Turns.GetValue(AccountManager.Instance) + 1);
                A.RequestTokenAt = DateTime.MinValue; Started = null; SetCore("LastRobloxStart", DateTime.MinValue);
                Fake.Answers[Ticket_] = () => { if (Fake.Asked.Last().Headers.Csrf != null) return Site.Say(200, "", ("rbx-authentication-ticket", "SECRET-TICKET")); Do(); return Site.Say(403, "", ("x-csrf-token", "TOKEN-1")); };
                return A.JoinServer(99, "j", FromQueue: true, Quiet: true).GetAwaiter().GetResult();
            }
            Check("a queued one", Meanwhile(() => { }) == "Success");
            Check("cancelled on its way", Meanwhile(() => AccountManager.Instance.StopLaunching()) == "ERROR: Cancelled" && Started == null);
            Check("cancelled, and a later launch as well", Meanwhile(() => { AccountManager.Instance.StopLaunching(); Running.SetValue(AccountManager.Instance, new System.Threading.CancellationTokenSource()); AccountManager.Instance.StopLaunching(); }) == "ERROR: Cancelled" && Started == null);
            Check("another account launched meanwhile: it still starts", Meanwhile(() => ((System.Threading.CancellationTokenSource)Running.GetValue(AccountManager.Instance)).Cancel()) == "Success");
            PropertyInfo ClosedAt = typeof(AccountManager).GetProperty("ClosedAllAt", Any);
            object ClosedBefore = ClosedAt.GetValue(null);
            DateTime Clicked = DateTime.UtcNow.AddSeconds(-5);
            ClosedAt.SetValue(null, DateTime.UtcNow.AddSeconds(-1));
            Check("asked for before Close all Roblox, called after it", A.JoinServer(99, "j", Quiet: true, Asked: Clicked).GetAwaiter().GetResult() == "ERROR: Stopped by Close all Roblox");
            Tickets();
            Check("asked for after it", A.JoinServer(99, "j", Quiet: true).GetAwaiter().GetResult() == "Success");
            ClosedAt.SetValue(null, ClosedBefore);
            Check("launched again meanwhile", Meanwhile(() => A.LaunchedByUserAt = DateTime.UtcNow).Contains("launched again") && Started == null);

            // Outside the queue: the newer launch starts it
            Tickets(); A.RequestTokenAt = DateTime.MinValue; Started = null; SetCore("LastRobloxStart", DateTime.MinValue);
            Fake.Answers[Ticket_] = () => { A.LaunchedByUserAt = DateTime.UtcNow; return Site.Say(403, "", ("x-csrf-token", "TOKEN-1")); };
            Check("two direct joins at once: one starts", A.JoinServer(99, "j", Quiet: true).GetAwaiter().GetResult() == "Success" && Started == null);

            // A whole launch
            Tickets();
            string DelayBefore = AccountManager.General.Get("AccountJoinDelay");
            AccountManager.General.Set("AccountJoinDelay", "0");
            List<Account> Three = Enumerable.Range(1, 3).Select(i => new Account { Username = "Q" + i, RobloxId = 600 + i, SignInWorked = true, SignInCookie = "COOKIE-Q" + i }).ToList();
            AccountManager.ListedAccounts.AddRange(Three);
            List<string> Links = new List<string>();
            Action<int> Do = null;
            Open.SetValue(null, (Func<string, Process>)(Link => { lock (Links) Links.Add(Link); Do?.Invoke(Links.Count); return null; }));
            List<Account> Scheduled = null;
            string Launch()
            {
                Running.SetValue(AccountManager.Instance, null); Links.Clear(); SetCore("LastRobloxStart", DateTime.MinValue); Fake.Take();
                Task Done = Task.Run(() => (Task)typeof(AccountManager).GetMethod("RunLaunch", Any).Invoke(AccountManager.Instance, new object[] { Three.ToList(), 99L, "job", false, false, false, "Game", DateTime.UtcNow, Scheduled, Scheduled == null, null }));
                if (!Done.Wait(30000)) return "it never ended";
                return string.Join(" ", Links.Select(Link => Three.FindIndex(Each => Link.Contains("browsertrackerid:" + Each.TrackerId)) + 1));
            }
            Scheduled = new List<Account>();
            string ByItself = Launch();
            Check($"a schedule's launch: {ByItself} / {AccountManager.Progress.Title} / {AccountManager.Progress.Status} / {Running.GetValue(AccountManager.Instance) != null}", ByItself == "1 2 3" && Scheduled.SequenceEqual(Three));
            Scheduled = null;
            Check("three accounts: each once, in order: " + Launch() + " / " + AccountManager.Progress.Status, Launch() == "1 2 3" && AccountManager.Progress.Status.StartsWith("All 3 accounts were started"));
            Do = At => { if (At == 2) AccountManager.Instance.StopLaunching(); };
            Check("cancelled at the second: no third", Launch() == "1 2" && AccountManager.Progress.Status.StartsWith("Stopped"));
            Do = At => { if (At == 1) AccountManager.ListedAccounts.Remove(Three[1]); };
            Check("one removed meanwhile: the others go on", Launch() == "1 3" && AccountManager.Progress.Problems.Contains("removed"));
            AccountManager.ListedAccounts.Add(Three[1]);
            Do = null; Fake.Answers[Ticket_] = () => { string Csrf = Fake.Asked.Last().Headers.Csrf; if (Csrf == null && Fake.Asked.Last().Headers.Cookie.Contains("Q2")) Three[1].LaunchedByUserAt = DateTime.UtcNow; return Csrf == null ? Site.Say(403, "", ("x-csrf-token", "TOKEN-1")) : Site.Say(200, "", ("rbx-authentication-ticket", "SECRET-TICKET")); };
            Three.ForEach(Each => Each.RequestTokenAt = DateTime.MinValue);
            Check("one launched by something else: " + Launch() + " / " + AccountManager.Progress.Status, Links.Count == 2 && AccountManager.Progress.Status.Contains("1 launched by something else") && AccountManager.Progress.Problems == "");
            Three.ForEach(Each => AccountManager.ListedAccounts.Remove(Each));
            AccountManager.General.Set("AccountJoinDelay", DelayBefore);
            Open.SetValue(null, Catch); Tickets();

            Running.SetValue(AccountManager.Instance, RunningBefore);

            FieldInfo Closing = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Program").GetField("Closed", Any);
            Closing?.SetValue(null, true);
            Check("the app is closing", Closing != null && Go("j") == "ERROR: The app is closing" && Started == null);
            Closing?.SetValue(null, false);

            string[] Lines = Log.GetEvents().Select(Each => Each.RenderedMessage + Each.GetExceptionString()).ToArray();
            Check("no ticket or access code in the log", !Lines.Any(Each => Each.Contains("SECRET-TICKET") || Each.Contains("d-CODE") || Each.Contains("v-i-p") || Each.Contains("gameinfo")));
            Check("how long it took is there", Until(() => Logged("Tester's Roblox") > 0));

            // The gap between two starts: not inside one launch, which has its own
            object One = new object(), Two = new object();
            long Gap(object Launch) { Stopwatch Waited = Stopwatch.StartNew(); ((Task)typeof(AccountManager).GetMethod("WaitForJoinGap", Any).Invoke(null, new[] { Launch })).Wait(); return Waited.ElapsedMilliseconds; }
            SetCore("LastRobloxStart", DateTime.MinValue);
            Check("the first start waits for nothing, nor the next of the same launch", Gap(One) < 500 && Gap(One) < 500);
            Check("another launch waits", Gap(Two) is > 1000 and < 3000);
            Check("and so does a direct join", Gap(null) is > 1000 and < 3000);
            SetCore("LastRobloxStart", DateTime.UtcNow.AddHours(1));
            Check("a clock that was set back", Gap(null) < 500);

            // Tracker ids
            MethodInfo Own = typeof(Account).GetMethod("EnsureOwnTracker", Any);
            Account Copy = new Account { Username = "Copy", RobloxId = 9, TrackerId = A.TrackerId }, Same = new Account { RobloxId = A.RobloxId, TrackerId = A.TrackerId };
            string Kept = A.TrackerId;
            Tickets();
            A.TrackerId = "1+channel:x&placeId=5";
            Check("a tracker id that is no number never gets into the link", Go("job") == "Success" && !Started.Contains("channel:x") && A.TrackerId.Length == 12);
            A.TrackerId = Kept;

            // Its own place, when several are launched
            Account Placed = new Account();
            (long, string, bool) Target(string Place, string Job, long Given, string GivenJob, bool Vip) { Placed.SavedValues = new Dictionary<string, string> { ["SavedPlaceId"] = Place, ["SavedJobId"] = Job }; return ((long, string, bool))typeof(AccountManager).GetMethod("OwnTarget", Any).Invoke(null, new object[] { Placed, Given, GivenJob, Vip }); }
            Check("no own place: the launch's", Target("", "", 1, "j", true) == (1, "j", true) && Target("1", "", 1, "j", false) == (1, "j", false));
            Check("another place: not that server", Target("2", "", 1, "j", true) == (2, "", false));
            Check("an own server", Target("2", "mine", 1, "j", true) == (2, "mine", false) && Target("", "mine", 1, "", false) == (1, "mine", false) && Target("2", "VIP:code", 1, "", false) == (2, "code", true));
            Check("other links", Target("https://www.roblox.com/experiences/3/x", "mine", 1, "j", true) == (3, "mine", false) && Target("roblox://placeId=4", "", 1, "j", true) == (4, "", false));
            Check("a saved link", Target("https://www.roblox.com/games/2/x", "mine", 1, "j", true) == (2, "mine", false));
            Check("a place nobody knows: neither it nor its server", Target("Some game", "mine", 1, "j", true) == (1, "j", true) && Target("0", "mine", 1, "j", true) == (1, "j", true) && Target("-5", "", 1, "j", true) == (1, "j", true));
            AccountManager.ListedAccounts.AddRange(new[] { Copy, Same });
            Own.Invoke(Copy, null);
            Check("a shared tracker id is replaced", Copy.TrackerId != Kept && Copy.TrackerId.Length == 12 && int.Parse(Copy.TrackerId[..6]) is >= 100000 and < 175000);
            Own.Invoke(A, null); Own.Invoke(Same, null);
            Check("the same account listed twice shares one", A.TrackerId == Kept && Same.TrackerId == Kept);
        }
        finally
        {
            Open.SetValue(null, OpenBefore); Changes.SetValue(null, true); Games.SetValue(null, GamesBefore);
            typeof(AccountManager).GetProperty("Instance").SetValue(null, InstanceBefore);
            AccountManager.ShuffleJobID = false;
            foreach (string Each in new[] { "EnableMultiRbx", "AutoCloseLastProcess", "StopRobloxBackground" }) AccountManager.General.Set(Each, "true");
            Codes.Clear(); ((System.Collections.IDictionary)Lists.GetValue(null)).Clear();
        }
    });
}
