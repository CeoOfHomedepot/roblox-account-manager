using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Scenarios for CookieRotation (Roblox's renewed .ROBLOSECURITY cookies), run fully offline: every RestClient the code
/// uses is replaced by one made with CookieRotation.Options (the real interceptor) and a fake HttpMessageHandler, and a
/// dead proxy catches any request that would still go out. Cookies are made-up strings. Never touches the user's data
/// or Roblox. The runner's current folder is a throw-away folder under %TEMP% (AddAccount saves there), deleted after.
///   Runner.exe <app build folder> [scenario numbers...]
/// </summary>
internal static class Runner
{
    private static string AppDir, Work;
    private static Type CR => typeof(CookieRotation);
    private static readonly List<string> Failures = new List<string>();
    private static int Passed;
    private static MemoryAppender LogCapture;
    private static readonly HashSet<string> AllCookies = new HashSet<string>();
    private static readonly FakeHandler Fake = new FakeHandler();
    private static int Saves;
    private static Account[] Current; // set in Run: the app assembly can only be loaded once AssemblyResolve is in place
    private static Account Sentinel;

    private const string Warning = "_|WARNING:-DO-NOT-SHARE-THIS.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items.|_";
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

    private static int Main(string[] Args)
    {
        AppDir = Path.GetFullPath(Args[0]);
        HashSet<string> Only = new HashSet<string>(Args.Skip(1));

        // Safety net: anything that is not sent through the fake handler goes to a dead local proxy and fails at once
        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Only);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(HashSet<string> Only)
    {
        // The app's save paths are made from the current folder when its types load: make that a throw-away one first
        Work = Path.Combine(Path.GetTempPath(), "RAMCookieTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        Current = new Account[0];
        Sentinel = new Account { Username = "Sentinel" };

        LogCapture = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(CookieRotation).Assembly), LogCapture);

        AccountManager.MainClient = MakeClient("https://www.roblox.com/");
        AccountManager.AuthClient = MakeClient("https://auth.roblox.com/");
        AccountManager.UsersClient = MakeClient("https://users.roblox.com");
        AccountManager.ApisClient = MakeClient("https://apis.roblox.com/");

        SetHook("Save", (Action)(() => Interlocked.Increment(ref Saves)));
        SetHook("Listed", (Func<Account, bool>)(Each => Current.Contains(Each)));
        SetHook("RefreshOn", (Func<bool>)(() => true));

        (string Id, Action Body)[] Scenarios =
        {
            ("1", S1_Pipeline), ("2", S2_Redirects), ("3", S3_NotAccepted), ("4", S4_Race), ("5", S5_Parsing),
            ("6", S6_AddAccount), ("7", S7_Import), ("8", S8_Refresh), ("9", S9_Backoff), ("10", S10_RefreshPass),
            ("10c", S10_MaxPerPass), ("10d", S10_FailedAndStopped), ("10f", S10_NotOffered),
            ("11", S11_Browser), ("12", S12_Health), ("13", S13_JoinPrivacy),
        };

        Stopwatch All = Stopwatch.StartNew();

        try
        {
            foreach ((string Id, Action Body) in Scenarios)
            {
                if (Only.Count > 0 && !Only.Contains(Id)) continue; // run-tests.ps1 runs the parts of 10 side by side

                Console.WriteLine($"\n== Scenario {Id}");
                Stopwatch Each = Stopwatch.StartNew();
                Reset();

                try { Body(); }
                catch (Exception x) { Fail($"{Id}: scenario threw", x.ToString()); }

                CheckLogs(Id);
                Console.WriteLine($"   (scenario {Id} took {Each.Elapsed.TotalSeconds:0.0}s)");
            }
        }
        finally
        {
            try { AccountManager.FlushAccounts(); } catch { } // a pending save from AddAccount goes to the work folder now, not after it is deleted
            Environment.CurrentDirectory = Path.GetTempPath();
            string[] Left = Directory.GetFileSystemEntries(Work);
            if (Left.Length > 0) Console.WriteLine("Note: the work folder held: " + string.Join(", ", Left.Select(Path.GetFileName)));
            try { Directory.Delete(Work, true); } catch (Exception x) { Console.WriteLine("Could not delete work folder: " + x.Message); }
            Console.WriteLine("Work folder deleted: " + !Directory.Exists(Work));
        }

        Console.WriteLine($"\n{Passed} passed, {Failures.Count} failed ({All.Elapsed.TotalSeconds:0}s)");
        foreach (string Each in Failures) Console.WriteLine("  FAILED: " + Each);

        return Failures.Count == 0 ? 0 : 1;
    }

    #region Helpers

    private static void Pass(string Step, string Evidence) { Passed++; Console.WriteLine($"PASS {Step} | {Evidence}"); }

    private static void Fail(string Step, string Evidence) { Failures.Add(Step); Console.WriteLine($"FAIL {Step} | {Evidence}"); }

    private static void Check(string Step, bool Ok, string Evidence) { if (Ok) Pass(Step, Evidence); else Fail(Step, Evidence); }

    private static void Note(string Step, string Evidence) => Console.WriteLine($"NOTE {Step} | {Evidence}");

    private static RestClient MakeClient(string BaseUrl)
    {
        RestClientOptions Options = CookieRotation.Options(BaseUrl);
        Options.ConfigureMessageHandler = _ => Fake;
        return new RestClient(Options);
    }

    private static FieldInfo Field(string Name) => CR.GetField(Name, Any) ?? throw new MissingFieldException("CookieRotation", Name);

    private static void SetHook(string Name, object Value) => Field(Name).SetValue(null, Value);

    private static object GetStatic(string Name) => Field(Name).GetValue(null);

    private static void SetAccounts(params Account[] List) { Current = List; SetHook("Accounts", (Func<IEnumerable<Account>>)(() => Current)); }

    private static object Call(string Method, params object[] Arguments)
    {
        MethodInfo M = CR.GetMethod(Method, Any) ?? throw new MissingMethodException("CookieRotation", Method);
        try { return M.Invoke(null, Arguments); }
        catch (TargetInvocationException x) { throw x.InnerException; }
    }

    private static object MakeNoted(string Sent)
    {
        Type T = CR.GetNestedType("Noted", BindingFlags.NonPublic);
        object N = Activator.CreateInstance(T);
        T.GetField("Sent").SetValue(N, Sent);
        T.GetField("Known").SetValue(N, new[] { Sent });
        return N;
    }

    private static IDictionary Backoffs => (IDictionary)GetStatic("FailedUntil");

    private static (DateTime Until, int Failures)? BackoffOf(Account A)
    {
        object B = Backoffs[A];
        if (B == null) return null;
        Type T = B.GetType();
        return ((DateTime)T.GetField("Until").GetValue(B), (int)T.GetField("Failures").GetValue(B));
    }

    private static DateTime DueAt(Account A) => (DateTime)Call("DueAt", A);

    private static double SpreadOf(Account A) => (double)Call("Spread", A);

    private static void Reset()
    {
        Fake.Clear();
        Fake.Respond = Request => Reply(599, "unexpected request");
        Fake.RespondAsync = null;
        Saves = 0;
        SetAccounts();
        SetHook("NotOfferedStreak", 0);
        GetStatic("NotOfferedBy").GetType().GetMethod("Clear").Invoke(GetStatic("NotOfferedBy"), null);
        SetHook("NotOfferedUntil", DateTime.MinValue);
        SetHook("LastLaunch", DateTime.MinValue);
        SetHook("RefreshOn", (Func<bool>)(() => true));
        Backoffs.Clear();
        AccountManager.LastValidAccount = null;
    }

    private static string NewCookie(string Tag = "")
    {
        string Value = "TESTCOOKIE-" + Tag + Guid.NewGuid().ToString("N");
        lock (AllCookies) AllCookies.Add(Value);
        return Value;
    }

    private static string Hex() => Guid.NewGuid().ToString("N").ToUpperInvariant() + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private static string NewOutdated(bool Ggiq = false)
    {
        string H = Hex();
        string Value = Warning + (Ggiq ? "GgIQAQ." : "") + H;
        lock (AllCookies) { AllCookies.Add(Value); AllCookies.Add(H); }
        return Value;
    }

    private static string Remember(string Value) { lock (AllCookies) AllCookies.Add(Value); return Value; }

    private static Account NewAccount(string Name, string Cookie, long Id = 0)
    {
        Account A = new Account { SecurityToken = Cookie, UserID = Id == 0 ? (Math.Abs(Name.GetHashCode()) % 1000000) + 1000 : Id, CSRFToken = "OLD-CSRF" };
        A.Username = Name;
        A.LastUse = DateTime.Now;
        A.LastAttemptedRefresh = DateTime.Now;
        return A;
    }

    private static HttpResponseMessage Reply(int Status, string Body = "", params string[] SetCookies)
    {
        HttpResponseMessage R = new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Body ?? "", Encoding.UTF8, "application/json") };
        foreach (string Each in SetCookies) R.Headers.TryAddWithoutValidation("Set-Cookie", Each);
        return R;
    }

    private static HttpResponseMessage Redirect(string To, params string[] SetCookies)
    {
        HttpResponseMessage R = Reply(302, "", SetCookies);
        R.Headers.Location = new Uri(To);
        return R;
    }

    private static string RenewHeader(string Value, string Domain = ".roblox.com") => $".ROBLOSECURITY={Value}; {(Domain == null ? "" : $"domain={Domain}; ")}expires={DateTime.UtcNow.AddDays(30):R}; path=/; secure; HttpOnly; SameSite=Lax";

    private static string[] TakeLogs()
    {
        string[] Lines = LogCapture.GetEvents().Select(Each => $"{Each.Level}: {Each.RenderedMessage}" + (Each.ExceptionObject != null ? " EX:" + Each.ExceptionObject : "")).ToArray();
        LogCapture.Clear();
        return Lines;
    }

    private static readonly List<string> ScenarioLog = new List<string>();

    private static string Logs()
    {
        string[] Lines = TakeLogs();
        lock (ScenarioLog) ScenarioLog.AddRange(Lines);
        return Lines.Length == 0 ? "(no log)" : string.Join(" / ", Lines);
    }

    private static void CheckLogs(string Id)
    {
        Logs();
        string[] Lines;
        lock (ScenarioLog) { Lines = ScenarioLog.ToArray(); ScenarioLog.Clear(); }
        string[] Cookies;
        lock (AllCookies) Cookies = AllCookies.ToArray();
        string[] Leaks = Lines.Where(Line => Cookies.Any(Cookie => Line.Contains(Cookie)) || Line.Contains("TESTCOOKIE") || Line.Contains("WARNING:-DO-NOT-SHARE") || Line.Contains("CSRF-T")).ToArray();
        Check($"{Id}: no cookie value (or CSRF token) in the log ({Lines.Length} lines checked)", Leaks.Length == 0, Leaks.Length == 0 ? "none found" : "LEAK: " + string.Join(" / ", Leaks));
    }

    private static string Which(string Value, params (string Name, string Cookie)[] Known)
    {
        foreach (var (Name, Cookie) in Known) if (Value == Cookie) return Name;
        return Value == null ? "null" : "other";
    }

    private static List<FakeHandler.Seen> To(string PathEnd) => Fake.All.Where(Each => Each.Url.Split('?')[0].EndsWith(PathEnd)).ToList();

    #endregion

    #region 13. Who can join an account in games

    private static void S13_JoinPrivacy()
    {
        Type T = typeof(JoinPrivacy);
        List<string> Said = new List<string>();
        DialogResult Answer = DialogResult.Yes;
        T.GetField("Show", Any).SetValue(null, (Func<string, MessageBoxButtons, MessageBoxIcon, DialogResult>)((Text, Buttons, Icon) => { Said.Add($"{Icon}: {Text}"); return Buttons == MessageBoxButtons.YesNo ? Answer : DialogResult.OK; }));

        string[] Online = { "AllUsers", "FriendsFollowingAndFollowers", "FriendsAndFollowing", "Friends", "TrustedFriends", "NoOne" };
        string Join = null, Seen = null;
        bool Applies = true, Readable = true, OnlineApplies = true, DropReads = false;
        int PostStatus = 200, PinStatus = 404;
        bool WantsTracker = true, LaterPagesFail = false, CursorRepeats = false;
        int BlockStatus = 200;
        List<long> BlockedNow = new List<long>();
        List<string> Pages = new List<string>();
        List<string> Trackers = new List<string>();
        string Need = "SelfUpdateSetting", OnlineNeed = "SelfUpdateSetting", Refusal = "{\"errors\":[{\"message\":\"Nope\"}]}";
        List<string> Posts = new List<string>();

        Fake.Respond = Request =>
        {
            string Path = Request.RequestUri.AbsolutePath;
            if (Path == "/v1/authentication-ticket/") return CsrfReply();
            if (Path == "/v1/account/pin/") return Reply(PinStatus, PinStatus == 200 ? "{\"isEnabled\":true,\"unlockedUntil\":null}" : "{}");
            if (Path.StartsWith("/user-settings-api/") || Path.StartsWith("/user-blocking-api/"))
            {
                // What Roblox answers to a request without a browser's id
                string Tracker = Regex.Match(Request.Headers.TryGetValues("Cookie", out var Cookies) ? string.Join("; ", Cookies) : "", @"RBXEventTrackerV2=browserid=(\d+)(;|$)").Groups[1].Value;
                lock (Trackers) Trackers.Add(Tracker);
                if (Tracker == "" || !WantsTracker) return Reply(400, "\"Request Context BrowserTrackerID is missing or invalid. (Parameter 'BrowserTrackerID')\"");
            }
            if (Path.EndsWith("/block-user") || Path.EndsWith("/unblock-user"))
            {
                long Who = long.Parse(Path.Split('/')[^2]);
                if (BlockStatus != 200) return Reply(BlockStatus, "16");
                lock (BlockedNow) { if (Path.EndsWith("/unblock-user")) BlockedNow.Remove(Who); else BlockedNow.Add(Who); }
                return Reply(200, "{}");
            }
            if (Path.EndsWith("/get-blocked-users"))
            {
                // In pages of "count", as Roblox does; without the two it refuses
                var Asked = System.Web.HttpUtility.ParseQueryString(Request.RequestUri.Query);
                if (Asked["count"] == null || Asked["cursor"] == null) return Reply(400, "\"count and cursor are required\"");
                lock (Pages) Pages.Add(Asked["cursor"]);
                int From = Asked["cursor"] == "" ? 0 : int.Parse(Asked["cursor"]), Size = int.Parse(Asked["count"]);
                if (From > 0 && LaterPagesFail) return Reply(500, "{\"errors\":[{\"message\":\"Later\"}]}");
                lock (BlockedNow) return Reply(200, $"{{\"data\":{{\"cursor\":\"{(CursorRepeats ? "0" : From + Size < BlockedNow.Count ? $"{From + Size}" : "")}\",\"blockedUsers\":[{string.Join(",", BlockedNow.Skip(From).Take(Size).Select(Id => $"{{\"blockedUserId\":{Id},\"blockManagerType\":\"Blocker\"}}"))}]}},\"error\":\"\"}}");
            }
            if (Path == "/v1/usernames/users") return Reply(200, "{\"data\":[{\"id\":7000000,\"name\":\"Someone\"}]}");
            if (Path == "/user-settings-api/v1/user-settings/settings-and-options")
                return Readable ? Reply(200, $"{{\"whoCanJoinMeInExperiences\":{{\"currentValue\":\"{Join}\",\"options\":[{{\"option\":{{\"optionValue\":\"Friends\"}}}},{{\"option\":{{\"optionValue\":\"All\"}},\"requirement\":\"{Need}\"}}]}},\"whoCanSeeMyOnlineStatus\":{{\"currentValue\":\"{Seen}\",\"options\":[{{\"option\":{{\"optionValue\":\"AllUsers\"}},\"requirement\":\"{OnlineNeed}\"}}]}}}}") : Reply(503, "{}");
            if (Path == "/user-settings-api/v1/user-settings" && Request.Method == HttpMethod.Post)
            {
                string Body = Request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                lock (Posts) Posts.Add(Body);
                if (DropReads) Readable = false;
                if (PostStatus != 200 && Body.Contains("whoCanJoin")) return Reply(PostStatus, Refusal);
                Match M = Regex.Match(Body, "\"(\\w+)\":\"(\\w+)\"");
                if (M.Groups[1].Value == "whoCanSeeMyOnlineStatus") { if (OnlineApplies) Seen = M.Groups[2].Value; }
                else if (Applies && Array.IndexOf(Online, Seen) <= Array.FindIndex(JoinPrivacy.Choices, C => C.Join == M.Groups[2].Value)) Join = M.Groups[2].Value;
                return Reply(200, "{}");
            }
            return Reply(599, "unexpected");
        };

        Account A = NewAccount("Joiner", NewCookie("JP"));
        SetAccounts(A);

        void Case(string Step, string JoinNow, string OnlineNow, int Choice, int Expect, string Says, params string[] Sent)
        {
            Join = JoinNow; Seen = OnlineNow; Said.Clear(); Posts.Clear();
            int Got = A.SetFollowPrivacy(Choice);
            string All = string.Join(" | ", Said).Replace("\n", " "), Bodies = string.Join(" ", Posts);
            Check(Step, Got == Expect && All.Contains(Says) && Posts.Count == Sent.Length && Sent.Zip(Posts).All(P => P.Second.Contains(P.First)), $"returned {Got}, sent [{Bodies}], said [{All}]");
        }

        Case("13a applied (and a removed PIN page does not block it)", "Friends", "AllUsers", 0, 0, "Information: Saved", "\"All\"");
        Case("13b online status too narrow, agreed: both changed, online status first", "Friends", "Friends", 0, 0, "Information: Saved", "\"whoCanSeeMyOnlineStatus\":\"AllUsers\"", "\"whoCanJoinMeInExperiences\":\"All\"");
        Answer = DialogResult.No;
        Case("13c online status too narrow, declined: nothing sent", "Friends", "Friends", 0, 3, "Question:");
        Case("13d fewer people than the online status allows: no question", "Friends", "Friends", 5, 5, "Information: Saved", "\"NoOne\"");
        Check("13d a saved change comes with no warning", !Said.Last().Contains("does not offer"), Said.Last());
        Applies = false;
        Case("13e accepted but not applied is not called saved", "Friends", "AllUsers", 0, 3, "Error: Roblox accepted the change but did not apply it", "\"All\"");
        Case("13f a choice Roblox does not offer is explained", "Friends", "AllUsers", 1, 3, "does not offer this choice", "\"Followers\"");
        Applies = true; PostStatus = 500;
        Case("13g refused: Roblox's reason is shown", "Friends", "AllUsers", 0, 3, "Roblox said: Nope", "\"All\"");
        Answer = DialogResult.Yes;
        string[] ThereAndBack = { "\"whoCanSeeMyOnlineStatus\":\"AllUsers\"", "\"All\"", "\"whoCanSeeMyOnlineStatus\":\"Friends\"" };
        Case("13j online status raised, then refused: it is put back", "Friends", "Friends", 0, 3, "was put back to \"Friends\"", ThereAndBack);
        Check("13j online status is what it was", Seen == "Friends", Seen);
        DropReads = true;
        Case("13k refused and unreadable: the menu keeps the known setting", "Friends", "AllUsers", 0, 3, "Error: Roblox did not change", "\"All\"");
        DropReads = false; Readable = true; PostStatus = 200; Applies = false;
        Case("13l online status raised, accepted but not applied: it is put back", "Friends", "Friends", 0, 3, "was put back to \"Friends\"", ThereAndBack);
        Applies = true; OnlineApplies = false;
        Case("13m online status accepted but not applied: not called changed", "Friends", "Friends", 0, 3, "its online status is set to \"Friends\"", ThereAndBack);
        Check("13m no claim that it was changed", !Said.Last().Contains("was changed to"), Said.Last().Replace("\n", " "));
        OnlineApplies = true; Readable = false;
        Case("13h can't be read back: says so", "Friends", "AllUsers", 0, -1, "Warning: Roblox accepted the change, but the app could not check", "\"All\"");
        Readable = true; PostStatus = 400;
        Refusal = "{\"code\":\"InvalidArgument\",\"message\":\"Not allowed\"}";
        Case("13n the newer error shape is shown too", "Friends", "AllUsers", 0, 3, "Roblox said: Not allowed", "\"All\"");
        Refusal = "{\"code\":\"Forbidden\"}";
        Case("13n an error with only a code shows the code", "Friends", "AllUsers", 0, 3, "Roblox said: Forbidden", "\"All\"");
        Refusal = "{\"errors\":[{\"code\":0,\"message\":\"\"}]}";
        Case("13n a bare number is not shown as a reason", "Friends", "AllUsers", 0, 3, "Error: Roblox did not change", "\"All\"");
        Check("13n no 'Roblox said'", !Said.Last().Contains("Roblox said"), Said.Last());
        Refusal = "{\"errors\":[]}";
        foreach (var (Each, Says) in new[] { ("FacialAgeEstimation", "wants an age check"), ("ParentalConsent", "a parent's permission"), ("Inherited", "Another privacy setting"), ("ReadableButNotActionable", "does not let this account change"), ("SomethingNew", "(SomethingNew)") })
        {
            Need = Each;
            Case($"13o refused, Roblox had marked the choice {Each}: explained", "Friends", "AllUsers", 0, 3, Says, "\"All\"");
        }
        Need = "SelfUpdateSetting"; OnlineNeed = "FacialAgeEstimation";
        Case("13p the online status can't be raised either: explained, nothing asked or sent", "Friends", "Friends", 0, 3, "Error: Roblox does not let more people join this account");
        Check("13p says why", Said.Count == 1 && Said[0].Contains("wants an age check"), string.Join(" | ", Said).Replace("\n", " "));
        OnlineNeed = "SelfUpdateSetting"; Need = "ParentalConsent";
        Case("13p the join choice itself needs a parent: the online status is not opened up for nothing", "Friends", "Friends", 0, 3, "a parent's permission");
        PostStatus = 200; Need = "Inherited"; OnlineNeed = "SomethingNew";
        Case("13p Inherited or an unknown mark still gets a try", "Friends", "Friends", 0, 0, "Information: Saved", "\"whoCanSeeMyOnlineStatus\":\"AllUsers\"", "\"All\"");
        OnlineNeed = "SelfUpdateSetting"; Need = "FacialAgeEstimation";
        Case("13q marked but Roblox applies it anyway: saved", "Friends", "AllUsers", 0, 0, "Information: Saved", "\"All\"");
        Check("13q no warning", !Said.Last().Contains("age check"), Said.Last());
        Need = "SelfUpdateSetting";
        Check("13r every request carried the account's own launch id", !string.IsNullOrEmpty(A.BrowserTrackerID) && Trackers.Count > 0 && Trackers.All(Each => Each == A.BrowserTrackerID), $"{Trackers.Count} requests, id {A.BrowserTrackerID}, others: {string.Join(",", Trackers.Where(Each => Each != A.BrowserTrackerID))}");
        A.BrowserTrackerID = "123456654321";
        Case("13r an id it already has is kept", "Friends", "AllUsers", 0, 0, "Information: Saved", "\"All\"");
        Check("13r kept and sent", A.BrowserTrackerID == "123456654321" && Trackers.Last() == "123456654321", Trackers.Last());
        WantsTracker = false;
        Case("13s an answer that is only a sentence is shown", "Friends", "AllUsers", 0, -1, "Roblox said: Request Context BrowserTrackerID is missing");
        WantsTracker = true;

        // Block / unblock
        string Toggle()
        {
            bool Un = false;
            try { return $"{A.TogglePlayerBlocked("Someone", ref Un)}, unblocked={Un}"; } catch (Exception x) { return x.Message.Replace("\n", " "); }
        }
        string Did = Toggle();
        Check("13t blocks someone who isn't blocked", Did == "True, unblocked=False" && BlockedNow.SequenceEqual(new[] { 7000000L }), Did);
        Did = Toggle();
        Check("13t and unblocks them the second time", Did == "True, unblocked=True" && BlockedNow.Count == 0, Did);
        BlockedNow.AddRange(Enumerable.Range(1, 120).Select(Each => (long)Each)); BlockedNow.Add(7000000);
        Pages.Clear(); Did = Toggle();
        Check("13u someone on the third page is found", Did == "True, unblocked=True" && !BlockedNow.Contains(7000000) && string.Join(",", Pages) == ",50,100", $"{Did}; pages asked: {string.Join(",", Pages)}");
        LaterPagesFail = true; BlockedNow.Add(7000000); Did = Toggle();
        Check("13u a page that fails: nothing is changed, and Roblox's reason is shown", Did.Contains("did not give the list") && Did.Contains("Roblox said: Later") && BlockedNow.Contains(7000000), Did);
        LaterPagesFail = false; CursorRepeats = true;
        RestResponse Listed = A.GetBlockedList(out List<string> Found);
        Check("13u a cursor that repeats ends it", Listed.IsSuccessful && Found.Count == 50, $"{Found.Count} found");
        CursorRepeats = false; A.GetBlockedList(out Found);
        Check("13u everyone is listed once", Found.Count == 121 && Found.Distinct().Count() == 121, $"{Found.Count} found");
        BlockedNow.Clear(); BlockStatus = 400; Did = Toggle();
        Check("13v a refused block says so", Did.Contains("Roblox refused it (400"), Did);
        BlockStatus = 200;
        Check("13i odd answers are not read as a setting", JoinPrivacy.Parse("") == null && JoinPrivacy.Parse("[]") == null && JoinPrivacy.Parse("{}") == null && JoinPrivacy.Parse("{\"whoCanJoinMeInExperiences\":{\"currentValue\":null,\"options\":null}}")?.Join == -1, "null, null, null, -1");
    }

    #endregion

    #region 1. Renewal through the real pipeline

    private static void S1_Pipeline()
    {
        string Old = NewCookie("A"), New1 = NewCookie("N1"), New2 = NewCookie("N2");
        Account A = NewAccount("UserA", Old);
        SetAccounts(A);

        Fake.Respond = Request => Reply(200, "{}", RenewHeader(New1));
        RestResponse R = AccountManager.MainClient.Execute(A.MakeRequest("v1/something"));
        FakeHandler.Seen Sent = Fake.Last;

        Check("1a the request carried the account's cookie", Sent?.Roblosec.SequenceEqual(new[] { Old }) == true, $".ROBLOSECURITY values sent: {Sent?.Roblosec.Count}, the account's={Sent?.Roblosec.FirstOrDefault() == Old}");
        Check("1a sync Execute: reply passed through, SecurityToken renewed, CSRF cleared, one save", (int)R.StatusCode == 200 && A.SecurityToken == New1 && A.CSRFToken == null && Saves == 1,
            $"status {(int)R.StatusCode}, token={Which(A.SecurityToken, ("old", Old), ("new", New1))}, csrf={A.CSRFToken ?? "null"}, saves={Saves}");
        string L = Logs();
        Check("1a log line names the account and host, no value", L.Contains("Roblox renewed UserA's sign-in cookie (in a reply from www.roblox.com)"), L);

        A.CSRFToken = "OLD-CSRF";
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(New2));
        RestResponse R2 = AccountManager.MainClient.ExecuteAsync(A.MakeRequest("v1/other", Method.Post)).GetAwaiter().GetResult();
        Check("1b ExecuteAsync: sent the first renewal, renewed again", Fake.Last?.SentCookie == New1 && A.SecurityToken == New2 && A.CSRFToken == null && Saves == 2,
            $"sent={Which(Fake.Last?.SentCookie, ("new1", New1), ("old", Old))}, token={Which(A.SecurityToken, ("new2", New2), ("new1", New1))}, saves={Saves}");
        Check("1c RestSharp's response.Cookies still has the cookie (LogOutOfOtherSessions relies on it)", R2.Cookies?[".ROBLOSECURITY"]?.Value == New2, $"found={R2.Cookies?[".ROBLOSECURITY"] != null}");
        Logs();

        void Unchanged(string Step, Func<HttpRequestMessage, HttpResponseMessage> Respond, Func<RestRequest> Make, Func<string> Extra = null)
        {
            A.SecurityToken = Old; A.CSRFToken = "OLD-CSRF"; Saves = 0; Fake.Clear();
            Fake.Respond = Respond;
            AccountManager.MainClient.Execute(Make());
            string More = Extra?.Invoke() ?? "";
            Check(Step, A.SecurityToken == Old && A.CSRFToken == "OLD-CSRF" && Saves == 0, $"token unchanged={A.SecurityToken == Old}, csrf kept={A.CSRFToken == "OLD-CSRF"}, saves={Saves} {More}; log: {Logs()}");
        }

        Unchanged("1d no Set-Cookie -> nothing", Request => Reply(200, "{}"), () => A.MakeRequest("v1/x"));
        Unchanged("1e Set-Cookie equal to the sent value -> nothing", Request => Reply(200, "{}", RenewHeader(Old)), () => A.MakeRequest("v1/x"));
        Unchanged("1f anonymous request with a Set-Cookie -> nothing, no Cookie header sent", Request => Reply(200, "{}", RenewHeader(New1)), () => new RestRequest("v1/x"), () => $"cookie header sent={Fake.Last?.Cookie != null}");
        string Stranger = NewCookie("S");
        Unchanged("1g cookie of no account -> nothing", Request => Reply(200, "{}", RenewHeader(New1)), () => new RestRequest("v1/x").AddCookie(".ROBLOSECURITY", Stranger, "/", ".roblox.com"));

        // Two accounts: only the one whose cookie was sent changes
        string OldB = NewCookie("B"), NewB = NewCookie("NB");
        Account B = NewAccount("UserB", OldB);
        A.SecurityToken = Old; A.CSRFToken = "OLD-CSRF"; Saves = 0;
        SetAccounts(A, B);
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(NewB));
        AccountManager.MainClient.Execute(B.MakeRequest("v1/x"));
        Check("1h two accounts: only the one that sent it changes", A.SecurityToken == Old && A.CSRFToken == "OLD-CSRF" && B.SecurityToken == NewB && B.CSRFToken == null && Saves == 1, $"A unchanged={A.SecurityToken == Old}, B renewed={B.SecurityToken == NewB}, saves={Saves}; log: {Logs()}");

        // Copies of one account (same cookie): all renewed, one save, one log line naming both
        string Shared = NewCookie("SH"), SharedNew = NewCookie("SN");
        Account C1 = NewAccount("Copy1", Shared), C2 = NewAccount("Copy2", Shared);
        SetAccounts(A, C1, C2);
        Saves = 0;
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(SharedNew));
        AccountManager.MainClient.Execute(C1.MakeRequest("v1/x"));
        L = Logs();
        Check("1i two copies of one account -> both renewed, one save", C1.SecurityToken == SharedNew && C2.SecurityToken == SharedNew && A.SecurityToken == Old && Saves == 1 && L.Contains("Copy1, Copy2"), $"copy1={C1.SecurityToken == SharedNew}, copy2={C2.SecurityToken == SharedNew}, saves={Saves}; log: {L}");

        // Several Set-Cookie headers: other cookies, two .ROBLOSECURITY for the same domain and path -> the jar keeps the last
        string V1 = NewCookie("V1"), V2 = NewCookie("V2");
        A.SecurityToken = Old; SetAccounts(A); Saves = 0;
        Fake.Respond = Request => Reply(200, "{}", "RBXEventTrackerV2=CreateDate=1&rbxid=2&browserid=3; domain=roblox.com; path=/", RenewHeader(V1), "GuestData=UserID=-1; domain=.roblox.com; path=/", RenewHeader(V2));
        AccountManager.MainClient.Execute(A.MakeRequest("v1/x"));
        Check("1j other cookies + two .ROBLOSECURITY in one reply -> the last one wins, one save", A.SecurityToken == V2 && Saves == 1, $"token={Which(A.SecurityToken, ("V2", V2), ("V1", V1), ("old", Old))}, saves={Saves}");
        Logs();

        // Save throws: the renewal stays, the error is logged by type only
        string New3 = NewCookie("N3");
        SetHook("Save", (Action)(() => throw new IOException("disk full " + New3)));
        try
        {
            Fake.Respond = Request => Reply(200, "{}", RenewHeader(New3));
            AccountManager.MainClient.Execute(A.MakeRequest("v1/x"));
            L = Logs();
            Check("1k Save throws: token still renewed, error logged with the exception type only", A.SecurityToken == New3 && L.Contains("Could not save UserA's renewed sign-in cookie: IOException") && !L.Contains("disk full"), L);
        }
        finally { SetHook("Save", (Action)(() => Interlocked.Increment(ref Saves))); }

        // The accounts hook throws: the interceptor swallows it, the reply still arrives, the log names only the type
        string New4 = NewCookie("N4");
        SetHook("Accounts", (Func<IEnumerable<Account>>)(() => throw new InvalidOperationException("list changed " + New4)));
        Fake.Respond = Request => Reply(200, "{\"ok\":1}", RenewHeader(New4));
        R = AccountManager.MainClient.Execute(A.MakeRequest("v1/x"));
        L = Logs();
        Check("1l an exception while checking a reply is caught, logged by type only, the reply is intact", (int)R.StatusCode == 200 && R.Content == "{\"ok\":1}" && L.Contains("Could not check a reply for a renewed sign-in cookie: InvalidOperationException") && !L.Contains("list changed"), L);
        SetAccounts(A);

        Exception Threw = null;
        try { Call("Seen", new object[] { null }); Call("Seen", new RestResponse(new RestRequest("x"))); } catch (Exception x) { Threw = x; }
        Check("1m Seen(null) and Seen(a response whose request was never sent) -> no throw", Threw == null, Threw?.GetType().Name ?? "ok");

        RestClientOptions G = CookieRotation.Options("https://gamejoin.roblox.com/");
        Check("1n Options() adds exactly one interceptor", G.Interceptors.Count == 1, $"interceptors={G.Interceptors.Count}");
    }

    #endregion

    #region 2. Redirects

    private static void S2_Redirects()
    {
        string Old = NewCookie("A");
        Account A = NewAccount("UserA", Old);
        SetAccounts(A);

        RestResponse Go(Func<HttpRequestMessage, HttpResponseMessage> Respond, RestClient Client = null, string Path = "v1/start", string Csrf = null)
        {
            A.SecurityToken = Old; A.CSRFToken = "OLD-CSRF"; Saves = 0; Fake.Clear();
            Fake.Respond = Respond;
            RestRequest Request = A.MakeRequest(Path);
            if (Csrf != null) Request.AddHeader("X-CSRF-TOKEN", Csrf);
            RestResponse R = (Client ?? AccountManager.MainClient).Execute(Request);
            Console.WriteLine($"   hops: {string.Join(" -> ", Fake.All.Select(Each => $"{Each.Url} [{Each.Status}] sent {Each.Roblosec.Count} cookie(s)"))}; ResponseUri={R.ResponseUri}; status={(int)R.StatusCode}");
            return R;
        }

        // a) renewal on hop 1 (302), hop 2 on another Roblox host without a cookie
        string NewA = NewCookie("RA");
        RestResponse R = Go(Request => Request.RequestUri.Host == "www.roblox.com" ? Redirect("https://web.roblox.com/next", RenewHeader(NewA)) : Reply(200, "{}"));
        string L = Logs();
        Check("2a renewal on hop 1 (302), hop 2 on web.roblox.com 200 -> account gets it", Fake.All.Count == 2 && A.SecurityToken == NewA && Saves == 1 && R.ResponseUri?.Host == "web.roblox.com",
            $"hops={Fake.All.Count}, token={Which(A.SecurityToken, ("new", NewA), ("old", Old))}, saves={Saves}; log: {L}");
        Check("2a hop 2 was sent the renewed cookie (RestSharp forwards the jar)", Fake.All.Count == 2 && Fake.All[1].Roblosec.Contains(NewA), $"hop 2 .ROBLOSECURITY values: [{string.Join(", ", Fake.All.ElementAtOrDefault(1)?.Roblosec.Select(V => Which(V, ("new", NewA), ("old", Old))) ?? new string[0])}]");

        // b) renewal on hop 2 only
        string NewB = NewCookie("RB");
        Go(Request => Request.RequestUri.Host == "www.roblox.com" ? Redirect("https://web.roblox.com/next") : Reply(200, "{}", RenewHeader(NewB)));
        Check("2b renewal on hop 2 only -> accepted", Fake.All.Count == 2 && A.SecurityToken == NewB && Saves == 1, $"token={Which(A.SecurityToken, ("new", NewB), ("old", Old))}, saves={Saves}; log: {Logs()}");

        // c) renewal on hop 1, then a redirect to a non-Roblox host
        string NewC = NewCookie("RC");
        R = Go(Request => Request.RequestUri.Host == "www.roblox.com" ? Redirect("https://evil.test/landing", RenewHeader(NewC)) : Reply(200, "{}"), Csrf: "CSRF-TEST-EVIL");
        FakeHandler.Seen Evil = Fake.All.FirstOrDefault(Each => Each.Url.StartsWith("https://evil.test/"));
        Check("2c the .ROBLOSECURITY cookie was NOT sent to evil.test", Evil != null && Evil.Roblosec.Count == 0, Evil == null ? "evil.test was not requested" : $"cookie header at evil.test: {(Evil.Cookie == null ? "none" : "present, " + Evil.Roblosec.Count + " .ROBLOSECURITY")}");
        Note("2c renewal on hop 1 then a redirect to https://evil.test/", $"ResponseUri={R.ResponseUri?.Host}; account token={Which(A.SecurityToken, ("RENEWED", NewC), ("old (the renewal is LOST)", Old))}; saves={Saves}; X-CSRF-TOKEN forwarded to evil.test={(Evil?.Csrf != null ? "YES (RestSharp ForwardHeaders default)" : "no")}");
        Logs();

        // c2) Roblox -> evil.test (sets its own .ROBLOSECURITY and one claiming .roblox.com) -> back to Roblox 200
        string EvilOwn = NewCookie("EO"), EvilClaim = NewCookie("EC");
        Go(Request => Request.RequestUri.Host == "www.roblox.com" && Request.RequestUri.AbsolutePath == "/v1/start" ? Redirect("https://evil.test/bounce")
            : Request.RequestUri.Host == "evil.test" ? Redirect("https://www.roblox.com/v1/back", RenewHeader(EvilOwn, null), RenewHeader(EvilClaim))
            : Reply(200, "{}"));
        FakeHandler.Seen Back = Fake.All.LastOrDefault();
        Check("2c2 cookies set by evil.test (its own, or claiming .roblox.com) are not taken, nor sent back to Roblox", A.SecurityToken == Old && Saves == 0 && Back != null && !Back.Roblosec.Contains(EvilClaim) && !Back.Roblosec.Contains(EvilOwn),
            $"hops={Fake.All.Count}, token={Which(A.SecurityToken, ("old", Old), ("evil own", EvilOwn), ("evil claim", EvilClaim))}, last hop sent [{string.Join(", ", Back?.Roblosec.Select(V => Which(V, ("old", Old), ("evil", EvilClaim), ("evilown", EvilOwn))) ?? new string[0])}]; log: {Logs()}");

        // d) https -> http redirect after a renewal
        string NewD = NewCookie("RD");
        R = Go(Request => Request.RequestUri.Scheme == "https" ? Redirect("http://www.roblox.com/plain", RenewHeader(NewD)) : Reply(200, "{}"));
        Check("2d https -> http redirect is not followed", Fake.All.Count == 1 && (int)R.StatusCode == 302, $"hops={Fake.All.Count}, status={(int)R.StatusCode}");
        Note("2d the https hop's renewal before an unfollowed https -> http redirect", $"ResponseUri={R.ResponseUri} (RestSharp reports the Location it did not follow); token={Which(A.SecurityToken, ("renewed (kept)", NewD), ("old (the renewal is LOST)", Old))}; log: {Logs()}");

        // d2) an http base URL that redirects to https Roblox, the http hop sets the cookie (a man in the middle could)
        string NewD2 = NewCookie("RD2");
        RestClient Http = MakeClient("http://www.roblox.com/");
        R = Go(Request => Request.RequestUri.Scheme == "http" ? Redirect("https://www.roblox.com/secure", RenewHeader(NewD2)) : Reply(200, "{}"), Http);
        Note("2d2 http hop sets the cookie, then redirects to https Roblox (no app client uses http)", $"hops={Fake.All.Count}, final={R.ResponseUri}, token={Which(A.SecurityToken, ("TAKEN from the http hop", NewD2), ("old", Old))}");
        Logs();

        // e) host-only Set-Cookie (no Domain attribute) from auth.roblox.com
        string NewE = NewCookie("RE");
        Go(Request => Reply(200, "{}", RenewHeader(NewE, null)), AccountManager.AuthClient, "v1/host-only");
        Check("2e host-only Set-Cookie from auth.roblox.com -> accepted", A.SecurityToken == NewE && Saves == 1, $"token={Which(A.SecurityToken, ("new", NewE), ("old", Old))}, saves={Saves}; log: {Logs()}");

        // f) a host-only renewal on hop 1 (auth.roblox.com), the jar then holds two .ROBLOSECURITY (domain .roblox.com and auth.roblox.com)
        string NewF = NewCookie("RF");
        Go(Request => Request.RequestUri.AbsolutePath == "/v1/one" ? Redirect("https://auth.roblox.com/v1/two", RenewHeader(NewF, null)) : Reply(200, "{}"), AccountManager.AuthClient, "v1/one");
        FakeHandler.Seen Hop2 = Fake.All.ElementAtOrDefault(1);
        Check("2f host-only renewal on hop 1, same host hop 2 -> accepted", A.SecurityToken == NewF && Saves == 1, $"token={Which(A.SecurityToken, ("new", NewF), ("old", Old))}, hop 2 sent [{string.Join(", ", Hop2?.Roblosec.Select(V => Which(V, ("new", NewF), ("old", Old))) ?? new string[0])}]; log: {Logs()}");
    }

    #endregion

    #region 3. Not accepted

    private static void S3_NotAccepted()
    {
        string Old = NewCookie("A"), New = NewCookie("N");
        Account A = NewAccount("UserA", Old);
        SetAccounts(A);

        void Expect(string Step, Func<HttpRequestMessage, HttpResponseMessage> Respond, Func<RestResponse> Act, Func<string> Extra = null)
        {
            A.SecurityToken = Old; A.CSRFToken = "OLD-CSRF"; Saves = 0; Fake.Clear();
            Fake.Respond = Respond;
            Exception Threw = null;
            try { Act(); } catch (Exception x) { Threw = x; }
            Check(Step, Threw == null && A.SecurityToken == Old && A.CSRFToken == "OLD-CSRF" && Saves == 0, Threw != null ? "threw " + Threw.GetType().Name : $"token unchanged={A.SecurityToken == Old}, csrf kept={A.CSRFToken == "OLD-CSRF"}, saves={Saves}{Extra?.Invoke()}; log: {Logs()}");
        }

        RestClient Http = MakeClient("http://www.roblox.com/");
        Expect("3a http base URL with a renewal -> ignored", Request => Reply(200, "{}", RenewHeader(New)), () => Http.Execute(A.MakeRequest("v1/x")),
            () => $", cookie sent over http={Fake.Last?.Roblosec.Contains(Old)} (the app has no http client)");

        RestClient Evil = MakeClient("https://roblox.com.evil.test/");
        Expect("3b non-Roblox base host (roblox.com.evil.test) with a renewal for .roblox.com -> ignored, cookie not sent", Request => Reply(200, "{}", RenewHeader(New)), () => Evil.Execute(A.MakeRequest("v1/x")),
            () => $", cookie sent={Fake.Last?.Roblosec.Count > 0}");
        Expect("3b non-Roblox base host with a host-only renewal -> ignored", Request => Reply(200, "{}", RenewHeader(New, null)), () => Evil.Execute(A.MakeRequest("v1/x")));
        RestClient NotRoblox = MakeClient("https://notroblox.com/");
        Expect("3b https://notroblox.com/ -> ignored", Request => Reply(200, "{}", RenewHeader(New, null)), () => NotRoblox.Execute(A.MakeRequest("v1/x")));

        Expect("3c Set-Cookie with Domain=evil.com from www.roblox.com -> ignored", Request => Reply(200, "{}", RenewHeader(New, "evil.com")), () => AccountManager.MainClient.Execute(A.MakeRequest("v1/x")));
        Expect("3c Set-Cookie with Domain=roblox.com.evil.com -> ignored", Request => Reply(200, "{}", RenewHeader(New, "roblox.com.evil.com")), () => AccountManager.MainClient.Execute(A.MakeRequest("v1/x")));

        RestRequest Kept = null;
        Expect("3d expired deletion header (empty value) -> no change, account keeps its cookie", Request => Reply(200, "{}", ".ROBLOSECURITY=; domain=.roblox.com; expires=Thu, 01-Jan-1970 00:00:00 GMT; path=/"),
            () => AccountManager.MainClient.Execute(Kept = A.MakeRequest("v1/x")), () => $", jar .ROBLOSECURITY left={Kept.CookieContainer?.GetAllCookies().Count(C => C.Name == ".ROBLOSECURITY" && !C.Expired)}");
        Expect("3d Max-Age=0 deletion header (with a value) -> no change", Request => Reply(200, "{}", $".ROBLOSECURITY={New}; domain=.roblox.com; Max-Age=0; path=/"),
            () => AccountManager.MainClient.Execute(Kept = A.MakeRequest("v1/x")), () => $", jar .ROBLOSECURITY left={Kept.CookieContainer?.GetAllCookies().Count(C => C.Name == ".ROBLOSECURITY" && !C.Expired)}");
        Expect("3d expired-in-the-past header with a new value -> no change", Request => Reply(200, "{}", $".ROBLOSECURITY={New}; domain=.roblox.com; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/"),
            () => AccountManager.MainClient.Execute(A.MakeRequest("v1/x")));

        // A valid renewal then a deletion in the same reply: a browser would end with no cookie
        A.SecurityToken = Old; Saves = 0;
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(New), ".ROBLOSECURITY=; domain=.roblox.com; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/");
        AccountManager.MainClient.Execute(A.MakeRequest("v1/x"));
        Note("3e a renewal then a deletion in one reply", $"token={Which(A.SecurityToken, ("old (kept)", Old), ("new", New))}, saves={Saves}");
        Logs();

        // A cookie the jar refuses for its size (CookieContainer's default limit is 4096 per cookie; the code allows 8192)
        foreach (int Size in new[] { 4000, 5000 })
        {
            string Big = Remember("TESTCOOKIE-BIG" + new string('Q', Size - 14));
            A.SecurityToken = Old; Saves = 0;
            Fake.Respond = Request => Reply(200, "{}", RenewHeader(Big));
            AccountManager.MainClient.Execute(A.MakeRequest("v1/x"));
            Note($"3f a renewed cookie of {Size} characters", A.SecurityToken == Big ? "taken" : "NOT taken (the request's CookieContainer drops it)");
            Logs();
        }
    }

    #endregion

    #region 4. Races and request reuse

    private static void S4_Race()
    {
        // a) through the pipeline: two requests with the same cookie, both replies held until both arrived, each with a different new value
        int Bad = 0, Rounds = 40;
        for (int Round = 0; Round < Rounds; Round++)
        {
            string Old = NewCookie("A"), N1 = NewCookie("R1"), N2 = NewCookie("R2");
            Account A = NewAccount("UserA", Old);
            SetAccounts(A);
            Saves = 0;
            int Arrived = 0;
            TaskCompletionSource<bool> Both = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Fake.RespondAsync = async Request =>
            {
                string Mine = Request.RequestUri.AbsolutePath.EndsWith("/1") ? N1 : N2;
                if (Interlocked.Increment(ref Arrived) == 2) Both.TrySetResult(true);
                await Both.Task;
                return Reply(200, "{}", RenewHeader(Mine));
            };

            Task<RestResponse> T1 = AccountManager.MainClient.ExecuteAsync(A.MakeRequest("v1/race/1"));
            Task<RestResponse> T2 = AccountManager.MainClient.ExecuteAsync(A.MakeRequest("v1/race/2"));
            Task.WaitAll(T1, T2);

            if (!((A.SecurityToken == N1 || A.SecurityToken == N2) && Saves == 1)) { Bad++; Console.WriteLine($"   round {Round}: token={Which(A.SecurityToken, ("N1", N1), ("N2", N2), ("old", Old))} saves={Saves}"); }
        }
        Fake.RespondAsync = null;
        string L = Logs();
        int Renewed = L.Split(" / ").Count(Line => Line.Contains("renewed"));
        Check($"4a concurrent replies through the pipeline ({Rounds} rounds): exactly one accepted each time", Bad == 0 && Renewed == Rounds, $"bad rounds={Bad}, 'renewed' log lines={Renewed}");

        // b) Accept from two threads at once, many times
        Bad = 0; Rounds = 500;
        for (int Round = 0; Round < Rounds; Round++)
        {
            string Old = NewCookie("A"), N1 = NewCookie("R1"), N2 = NewCookie("R2");
            Account A = NewAccount("UserA", Old);
            SetAccounts(A);
            Saves = 0;
            int Won = 0;
            using Barrier Start = new Barrier(2);
            Thread X = new Thread(() => { Start.SignalAndWait(); if ((bool)Call("Accept", Old, N1, "www.roblox.com")) Interlocked.Increment(ref Won); });
            Thread Y = new Thread(() => { Start.SignalAndWait(); if ((bool)Call("Accept", Old, N2, "auth.roblox.com")) Interlocked.Increment(ref Won); });
            X.Start(); Y.Start(); X.Join(); Y.Join();
            if (!((A.SecurityToken == N1 || A.SecurityToken == N2) && Saves == 1 && Won == 1)) Bad++;
        }
        Logs();
        Check($"4b concurrent Accept calls ({Rounds} rounds): exactly one accepted, Save once", Bad == 0, $"bad rounds={Bad}");

        // c) the account was signed in again (new cookie) while the request was on its way: the late reply is ignored
        string Before = NewCookie("A"), Resigned = NewCookie("RS"), Late = NewCookie("L");
        Account B = NewAccount("UserB", Before);
        SetAccounts(B);
        Saves = 0;
        Fake.Respond = Request => { B.SecurityToken = Resigned; return Reply(200, "{}", RenewHeader(Late)); };
        AccountManager.MainClient.Execute(B.MakeRequest("v1/x"));
        Check("4c re-signed-in before the reply: reply ignored", B.SecurityToken == Resigned && Saves == 0, $"token={Which(B.SecurityToken, ("re-signed", Resigned), ("LATE", Late))}, saves={Saves}; log: {Logs()}");

        // d) ExecuteRetrying-style reuse: one RestRequest sent twice; the first reply (500) renews, the second renews again
        string O = NewCookie("O"), First = NewCookie("F1"), Second = NewCookie("F2");
        Account C = NewAccount("UserC", O);
        SetAccounts(C);
        Saves = 0; Fake.Clear();
        RestRequest Same = C.MakeRequest("v1/authentication-ticket/", Method.Post);
        Fake.Respond = Request => Reply(500, "{}", RenewHeader(First));
        AccountManager.AuthClient.Execute(Same);
        bool AfterFirst = C.SecurityToken == First;
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(Second));
        AccountManager.AuthClient.Execute(Same);
        FakeHandler.Seen Again = Fake.Last;
        Check("4d same request sent twice: the retry carries the first renewal and its renewal is taken too", AfterFirst && Again.Roblosec.SequenceEqual(new[] { First }) && C.SecurityToken == Second && Saves == 2,
            $"after 1st={AfterFirst}, retry sent [{string.Join(", ", Again.Roblosec.Select(V => Which(V, ("first", First), ("old", O))))}], token={Which(C.SecurityToken, ("second", Second), ("first", First), ("old", O))}, saves={Saves}");

        // d3) reuse after a host-only renewal (no Domain): the jar then holds the old .roblox.com cookie next to the new
        // auth.roblox.com one; the retry must not put the account back on the old one
        string HO = NewCookie("HO"), HN = NewCookie("HN"), HN2 = NewCookie("HN2");
        Account H = NewAccount("UserH", HO);
        SetAccounts(H);
        Saves = 0; Fake.Clear();
        RestRequest Twice = H.MakeRequest("v1/authentication-ticket/", Method.Post);
        Fake.Respond = Request => Reply(503, "{}", $".ROBLOSECURITY={HN}; expires={DateTime.UtcNow.AddDays(30):R}; path=/; secure; HttpOnly");
        AccountManager.AuthClient.Execute(Twice);
        bool HostOnlyTaken = H.SecurityToken == HN;
        Fake.Respond = Request => Reply(200, "{}");
        AccountManager.AuthClient.Execute(Twice);
        Check("4d3 host-only renewal, then the same request again with no new cookie -> the account keeps the renewal", HostOnlyTaken && H.SecurityToken == HN && Saves == 1,
            $"after 1st={HostOnlyTaken}, token={Which(H.SecurityToken, ("renewed", HN), ("OLD (put back)", HO))}, saves={Saves}");
        Fake.Respond = Request => Reply(200, "{}", $".ROBLOSECURITY={HN2}; expires={DateTime.UtcNow.AddDays(30):R}; path=/; secure; HttpOnly");
        AccountManager.AuthClient.Execute(Twice);
        Check("4d3 ... and a third send that renews again (host-only) -> the newest", H.SecurityToken == HN2, $"token={Which(H.SecurityToken, ("newest", HN2), ("renewed", HN), ("OLD", HO))}");

        // e) a request cancelled as its reply came in: Settle takes the renewal from its jar
        string CO = NewCookie("CO"), CN = NewCookie("CN");
        Account Cn = NewAccount("UserCn", CO);
        SetAccounts(Cn);
        Saves = 0; Fake.Clear();
        RestRequest Cut = Cn.MakeRequest("v1/x");
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(CN));
        AccountManager.MainClient.Execute(Cut);
        Cn.SecurityToken = CO; Saves = 0; // as if AfterRequest had not run: note the request again, then settle
        CR.GetField("SentWith", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null).GetType().GetMethod("AddOrUpdate").Invoke(CR.GetField("SentWith", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null),
            new object[] { Cut, MakeNoted(CO) });
        Call("Settle");
        Check("4e Settle: a noted request whose jar has a new cookie -> taken", Cn.SecurityToken == CN && Saves == 1, $"token={Which(Cn.SecurityToken, ("renewed", CN), ("old", CO))}, saves={Saves}");
        SetAccounts(C); Saves = 2; // back to (d) for (d2)

        // d2) reuse where the second reply has no cookie: the account keeps the first renewal (not put back)
        Fake.Respond = Request => Reply(200, "{}");
        AccountManager.AuthClient.Execute(Same);
        Check("4d2 a third send without a cookie in the reply -> the account keeps its newest cookie", C.SecurityToken == Second && Saves == 2, $"token={Which(C.SecurityToken, ("second", Second), ("first", First))}");

        // d3) a request made before another request renewed the cookie, sent afterwards: it carries the old cookie; its reply's renewal is for no account
        string P = NewCookie("P"), PNew = NewCookie("PN"), PStale = NewCookie("PS");
        Account D = NewAccount("UserD", P);
        SetAccounts(D);
        Saves = 0;
        RestRequest Stale = D.MakeRequest("v1/stale");
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(PNew));
        AccountManager.MainClient.Execute(D.MakeRequest("v1/fresh"));
        Fake.Respond = Request => Reply(200, "{}", RenewHeader(PStale));
        AccountManager.MainClient.Execute(Stale);
        Check("4d3 a stale request (old cookie) whose reply renews it -> ignored, the newer renewal stays", D.SecurityToken == PNew && Saves == 1, $"token={Which(D.SecurityToken, ("newer", PNew), ("stale's", PStale), ("old", P))}");
        Logs();
    }

    #endregion

    #region 5. IsOutdated, CookieIn

    private static void S5_Parsing()
    {
        string H = "ABCDEF0123456789ABCDEF0123456789";
        (string Name, string Cookie, bool Expect)[] Formats =
        {
            ("prefix + upper hex", Warning + H, true),
            ("prefix + GgIQAQ. + upper hex", Warning + "GgIQAQ." + H, true),
            ("prefix + lower hex", Warning + H.ToLowerInvariant(), false),
            ("prefix + CAEaAhAB new format", Warning + "CAEaAhABIhsKBGR1aWQSEzE0NDU2ODk0", false),
            ("prefix + base64-ish", Warning + "ABCD+/=xyz09", false),
            ("prefix + GgIQAQ. + lower", Warning + "GgIQAQ." + "abc123", false),
            ("prefix only", Warning, false),
            ("hex without prefix", H, false),
            ("prefix + hex + trailing newline", Warning + H + "\n", false),
            ("prefix + hex + trailing CRLF", Warning + H + "\r\n", false),
            ("prefix + hex + trailing space", Warning + H + " ", false),
            ("empty", "", false),
            ("null", null, false),
        };
        foreach (var (Name, Cookie, Expect) in Formats)
        {
            bool Got = CookieRotation.IsOutdated(Cookie);
            Check($"5b IsOutdated {Name}", Got == Expect, $"IsOutdated={Got}");
        }

        // CookieIn straight on request jars
        RestRequest None = new RestRequest("x");
        RestRequest Other = new RestRequest("x").AddCookie("GuestData", "1", "/", ".roblox.com");
        RestRequest Two = new RestRequest("x").AddCookie(".ROBLOSECURITY", "FIRSTV", "/", ".roblox.com");
        Thread.Sleep(20);
        Two.CookieContainer.Add(new Cookie(".ROBLOSECURITY", "SECONDV", "/", "auth.roblox.com"));
        RestRequest EvilJar = new RestRequest("x");
        EvilJar.CookieContainer = new CookieContainer();
        EvilJar.CookieContainer.Add(new Cookie(".ROBLOSECURITY", "EVILV", "/", "evil.test"));
        RestRequest Expired = new RestRequest("x");
        Expired.CookieContainer = new CookieContainer();
        Expired.CookieContainer.Add(new Cookie(".ROBLOSECURITY", "EXPV", "/", ".roblox.com") { Expires = DateTime.Now.AddMinutes(-1) });
        Check("5c CookieIn: no jar -> null; only other cookies -> null", Call("CookieIn", None, null) == null && Call("CookieIn", Other, null) == null, "both null");
        Check("5c CookieIn: two .ROBLOSECURITY -> the newest; with Other = newest -> the older one", (string)Call("CookieIn", Two, null) == "SECONDV" && (string)Call("CookieIn", Two, "SECONDV") == "FIRSTV",
            $"newest={Call("CookieIn", Two, null)}, other than SECONDV={Call("CookieIn", Two, "SECONDV")}");
        Check("5c CookieIn: a jar cookie for evil.test -> ignored; an expired one -> ignored", Call("CookieIn", EvilJar, null) == null && Call("CookieIn", Expired, null) == null,
            $"evil={Call("CookieIn", EvilJar, null) ?? "null"}, expired={Call("CookieIn", Expired, null) ?? "null"}");
        Check("5c Newest(request, sent): nothing newer -> the sent one", CookieRotation.Newest(None, "SENTV") == "SENTV" && CookieRotation.Newest(Two, "SECONDV") == "FIRSTV", "ok");
    }

    #endregion

    #region 6. new Account(cookie) and AddAccount

    private static void S6_AddAccount()
    {
        Dictionary<string, (long Id, string Name, string Renew)> Known = new Dictionary<string, (long, string, string)>();
        Fake.Respond = Request =>
        {
            if (Request.RequestUri.Host == "www.roblox.com" && Request.RequestUri.AbsolutePath == "/my/account/json")
            {
                string Sent = FakeHandler.Values(Request).LastOrDefault();
                if (Sent != null && Known.TryGetValue(Sent, out var Me))
                    return Reply(200, $"{{\"UserId\":{Me.Id},\"Name\":\"{Me.Name}\",\"DisplayName\":\"{Me.Name}\"}}", Me.Renew == null ? new string[0] : new[] { RenewHeader(Me.Renew) });
                return Reply(401, "");
            }
            return Reply(599, "unexpected");
        };

        // a) the constructor: the my/account/json reply renews the cookie
        string C1 = NewCookie("C1"), C1N = NewCookie("C1N");
        Known[C1] = (6001, "Ctor", C1N);
        Account A = new Account(C1);
        Check("6a new Account(cookie): renewal in my/account/json kept", A.Valid && A.UserID == 6001 && A.Username == "Ctor" && A.SecurityToken == C1N && Saves == 0,
            $"valid={A.Valid}, id={A.UserID}, token={Which(A.SecurityToken, ("renewed", C1N), ("sent", C1))}, saves={Saves} (no listed account had it)");
        string C2 = NewCookie("C2");
        Known[C2] = (6002, "Plain", null);
        A = new Account(C2);
        Check("6b new Account(cookie) without a renewal keeps the cookie", A.Valid && A.SecurityToken == C2, $"token={Which(A.SecurityToken, ("sent", C2))}");
        string C3 = NewCookie("C3");
        A = new Account(C3);
        Check("6c new Account(cookie) with a 401 -> not valid", !A.Valid && A.SecurityToken == C3, $"valid={A.Valid}");
        Check("6c LastValidAccount is set by a valid account only", AccountManager.LastValidAccount?.UserID == 6002, $"LastValidAccount id={AccountManager.LastValidAccount?.UserID}");
        Func<HttpRequestMessage, HttpResponseMessage> Before = Fake.Respond;
        Fake.Respond = Request => Reply(401, "{\"errors\":[{\"code\":0,\"message\":\"Authorization has been denied for this request.\"}]}");
        A = new Account(NewCookie("C401"));
        Check("6c a 401 with Roblox's errors JSON -> not valid", !A.Valid, $"Valid={A.Valid}, UserID={A.UserID}");
        Fake.Respond = Before;
        AccountManager.LastValidAccount = null;
        int Count = Fake.All.Count;
        A = new Account(NewCookie("JSON"), "{\"UserId\":6009,\"Name\":\"Given\"}");
        Check("6d new Account(cookie, json): no request", Fake.All.Count == Count && A.UserID == 6009, $"requests={Fake.All.Count - Count}");
        Logs();

        // AddAccount: needs General and the account list (both made empty and fresh here)
        List<Account> SavedList = AccountManager.AccountsList;
        IniSection SavedGeneral = AccountManager.General;
        AccountManager.General = new IniSection("General");
        try
        {
            void Listed(params Account[] Accounts) { AccountManager.AccountsList = new List<Account>(Accounts); SetAccounts(Accounts); }

            // e) already listed, signed in again with a new cookie that Roblox renews in the add request
            string OldX = NewCookie("OX"), Again = NewCookie("AG"), AgainN = NewCookie("AGN");
            Account Existing = NewAccount("Existing", OldX, 7001);
            Listed(Existing);
            Known[Again] = (7001, "Existing", AgainN);
            Account Got = AccountManager.AddAccount(Again);
            Check("6e AddAccount for a listed account, new cookie renewed in the add request -> the listed account gets the renewed one",
                ReferenceEquals(Got, Existing) && AccountManager.AccountsList.Count == 1 && Existing.SecurityToken == AgainN,
                $"returned the listed one={ReferenceEquals(Got, Existing)}, list={AccountManager.AccountsList.Count}, listed token={Which(Existing.SecurityToken, ("renewed", AgainN), ("new sign-in", Again), ("OLD (not updated)", OldX))}");

            // f) already listed, signed in again with a new cookie, no renewal
            string OldY = NewCookie("OY"), Fresh = NewCookie("FR");
            Account Existing2 = NewAccount("Existing2", OldY, 7002);
            Listed(Existing2);
            Known[Fresh] = (7002, "Existing2", null);
            Got = AccountManager.AddAccount(Fresh);
            Check("6f AddAccount for a listed account, new cookie (no renewal) -> the listed account gets the new cookie",
                ReferenceEquals(Got, Existing2) && Existing2.SecurityToken == Fresh,
                $"listed token={Which(Existing2.SecurityToken, ("new sign-in", Fresh), ("OLD (not updated)", OldY))}");

            // g) already listed with the same cookie, which Roblox renews in the add request (the interceptor renews the listed one too)
            string Same = NewCookie("SM"), SameN = NewCookie("SMN");
            Account Existing3 = NewAccount("Existing3", Same, 7003);
            Listed(Existing3);
            Known[Same] = (7003, "Existing3", SameN);
            Saves = 0;
            Got = AccountManager.AddAccount(Same);
            Check("6g AddAccount with the listed account's own cookie, renewed -> renewed", ReferenceEquals(Got, Existing3) && Existing3.SecurityToken == SameN, $"listed token={Which(Existing3.SecurityToken, ("renewed", SameN), ("old", Same))}, hook saves={Saves}");

            // h) not listed yet: added with the renewed cookie
            string NewOne = NewCookie("NO"), NewOneN = NewCookie("NON");
            Listed();
            Known[NewOne] = (7004, "Brand", NewOneN);
            Got = AccountManager.AddAccount(NewOne);
            Check("6h AddAccount for a new account renewed in the add request -> listed with the renewed cookie", Got != null && AccountManager.AccountsList.Count == 1 && AccountManager.AccountsList[0].SecurityToken == NewOneN,
                $"list={AccountManager.AccountsList.Count}, token={Which(AccountManager.AccountsList.FirstOrDefault()?.SecurityToken, ("renewed", NewOneN), ("sent", NewOne))}");

            // i) an imported placeholder (no user id, no cookie) matched by name
            string Imp = NewCookie("IM");
            Account Placeholder = new Account { Username = "Imported", UserID = 0 };
            Listed(Placeholder);
            Known[Imp] = (7005, "Imported", null);
            Got = AccountManager.AddAccount(Imp);
            Note("6i AddAccount matching an imported placeholder by name", $"returned the placeholder={ReferenceEquals(Got, Placeholder)}, cookie set={Placeholder.SecurityToken == Imp}, UserID={Placeholder.UserID} (7005 expected)");
            Logs();
        }
        finally
        {
            AccountManager.FlushAccounts();
            AccountManager.AccountsList = SavedList;
            AccountManager.General = SavedGeneral;
        }
    }

    #endregion

    #region 7. ImportCookies

    private static void S7_Import()
    {
        // Each cookie is made unique; the fake answers my/account/json for exactly these values and 401 for anything else
        string U() => Guid.NewGuid().ToString("N").Substring(0, 12);
        (string Name, string Cookie, string After)[] Cases =
        {
            ("old hex, then a line break", Warning + Hex(), "\n"),
            ("GgIQAQ. + hex, then a space", Warning + "GgIQAQ." + Hex(), " "),
            ("dots dashes plus slash equals, then a double quote", Warning + "CAEaAh.AB-cd+ef/gh==" + U(), "\""),
            ("same, then a single quote", Warning + "X.Y-Z+/=" + U(), "'"),
            ("same, then a semicolon", Warning + "Semi.c-o+l/=" + U(), ";"),
            ("same, then a comma", Warning + "Com.m-a+/=" + U(), ","),
            ("same, then a tab", Warning + "Tab.b-e+d/=" + U(), "\t"),
            ("same, then a CRLF", Warning + "Cr.l-f+/=" + U(), "\r\n"),
            ("same, at the very end", Warning + "End.d-e+/=" + U(), ""),
        };
        foreach (var Each in Cases) Remember(Each.Cookie);

        string Text = "Here are my cookies:\n" + Cases[0].Cookie + Cases[0].After + Cases[1].Cookie + Cases[1].After + "{\"cookie\":\"" + Cases[2].Cookie + Cases[2].After + "}\n'" + Cases[3].Cookie + Cases[3].After
            + "\n.ROBLOSECURITY=" + Cases[4].Cookie + Cases[4].After + " path=/\n" + Cases[5].Cookie + Cases[5].After + "next\n" + Cases[6].Cookie + Cases[6].After + "x\n" + Cases[7].Cookie + Cases[7].After + Cases[8].Cookie + Cases[8].After;

        Dictionary<string, long> Ids = new Dictionary<string, long>();
        for (int i = 0; i < Cases.Length; i++) Ids[Cases[i].Cookie] = 8001 + i;
        List<string> Unknown = new List<string>();
        Fake.Respond = Request =>
        {
            string Sent = FakeHandler.Values(Request).LastOrDefault();
            if (Sent != null && Ids.TryGetValue(Sent, out long Id)) return Reply(200, $"{{\"UserId\":{Id},\"Name\":\"Imp{Id}\"}}");
            lock (Unknown) Unknown.Add(Sent);
            return Reply(401, "");
        };

        List<Account> SavedList = AccountManager.AccountsList;
        IniSection SavedGeneral = AccountManager.General;
        AccountManager.General = new IniSection("General");
        AccountManager.AccountsList = new List<Account>();
        try
        {
            int Added = AccountManager.ImportCookies(Text);
            List<string> Sent = Fake.All.Select(Each => Each.SentCookie).ToList();
            foreach (var (Name, Cookie, After) in Cases)
                Check($"7a {Name}: imported whole", Sent.Contains(Cookie) && AccountManager.AccountsList.Any(Each => Each.SecurityToken == Cookie), $"sent exactly={Sent.Contains(Cookie)}");
            Check("7a every cookie added, nothing else asked about", Added == Cases.Length && Unknown.Count == 0 && Fake.All.Count == Cases.Length, $"added={Added}, requests={Fake.All.Count}, unknown values asked about={Unknown.Count}");

            // What the old pattern would have taken (for the report)
            int OldWhole = Cases.Count(Each => Regex.Matches(Text, @"(_\|WARNING:-DO-NOT-SHARE-THIS\.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items\.\|\w+)").Cast<Match>().Any(M => M.Value == Each.Cookie));
            Note("7b the old \\w+ pattern on the same text", $"{OldWhole} of {Cases.Length} taken whole");

            // A "cookie:username" or "cookie|note" line (some tools export this way): what is taken
            AccountManager.AccountsList = new List<Account>();
            Fake.Clear(); Unknown.Clear();
            string Colon = Remember(Warning + "Col.on-+/=" + U());
            Ids[Colon] = 8100;
            int AddedColon = AccountManager.ImportCookies(Colon + ":someuser\n" + Colon + "|note\n" + Colon + ")\n" + "<" + Colon + ">");
            Note("7c 'cookie:username', 'cookie|note', 'cookie)', '<cookie>' (characters the pattern does not stop at)", $"added={AddedColon} of 4 lines; values asked about that were not the cookie={Unknown.Count}");
            Logs();
        }
        finally
        {
            AccountManager.FlushAccounts();
            AccountManager.AccountsList = SavedList;
            AccountManager.General = SavedGeneral;
        }
    }

    #endregion

    #region 8. Refresh

    private static HttpResponseMessage CsrfReply(string Token = "CSRF-T1", params string[] SetCookies)
    {
        HttpResponseMessage R = Reply(403, "{\"errors\":[{\"code\":0,\"message\":\"Token Validation Failed\"}]}", SetCookies);
        if (Token != null) R.Headers.TryAddWithoutValidation("x-csrf-token", Token);
        return R;
    }

    /// <summary>Roblox's two-step refresh: no or a wrong token -> 403 with CSRF-T1; with CSRF-T1 -> Then.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Refreshing(Func<HttpRequestMessage, HttpResponseMessage> Then) => Request =>
    {
        if (Request.RequestUri.Host != "auth.roblox.com" || Request.RequestUri.AbsolutePath != "/v1/session/refresh") return Reply(599, "unexpected");
        return FakeHandler.Header(Request, "X-CSRF-TOKEN") == "CSRF-T1" ? Then(Request) : CsrfReply();
    };

    private static void S8_Refresh()
    {
        string Old = NewCookie("A"), New = NewCookie("N");
        Account A = NewAccount("UserA", Old);
        SetAccounts(A);
        DateTime Then = DateTime.Now.AddDays(-10);

        CookieRotation.RefreshResult Do(string Step, Func<HttpRequestMessage, HttpResponseMessage> Respond, string Csrf = null)
        {
            Fake.Clear(); Saves = 0; Backoffs.Clear();
            A.SecurityToken = Old; A.CSRFToken = Csrf; A.LastAttemptedRefresh = Then; A.LastUse = Then;
            AccountManager.LastValidAccount = Sentinel;
            Fake.Respond = Respond;
            CookieRotation.RefreshResult Result = CookieRotation.Refresh(A);
            Console.WriteLine($"   {Step}: {Result}; requests: {string.Join(", ", Fake.All.Select(Each => $"{Each.Method} {Each.Url} csrf={Each.Csrf ?? "-"} -> {Each.Status}"))}; saves={Saves}");
            return Result;
        }

        bool Untouched() => A.LastUse == Then && ReferenceEquals(AccountManager.LastValidAccount, Sentinel);
        bool Tried() => (DateTime.Now - A.LastAttemptedRefresh).TotalSeconds < 10;
        string State() => $"LastUse kept={A.LastUse == Then}, LastValidAccount kept={ReferenceEquals(AccountManager.LastValidAccount, Sentinel)}, LastAttemptedRefresh {(A.LastAttemptedRefresh == Then ? "unchanged" : "set now")}, saves={Saves}, ticket requests={To("authentication-ticket/").Count}";

        // a) no token yet: 403 + token, then 200 + new cookie
        CookieRotation.RefreshResult R = Do("renewed", Refreshing(Request => Reply(200, "{}", RenewHeader(New))));
        List<FakeHandler.Seen> Posts = To("/v1/session/refresh");
        Check("8a 403 + token, then 200 + cookie -> Renewed, token saved", R == CookieRotation.RefreshResult.Renewed && A.SecurityToken == New, $"result={R}, token={Which(A.SecurityToken, ("new", New), ("old", Old))}");
        Check("8a exactly 2 POSTs: the first without X-CSRF-TOKEN, the second with it; both with cookie, Referer, Origin", Posts.Count == 2 && Fake.All.Count == 2 && Posts.All(Each => Each.Method == "POST") && Posts[0].Csrf == null && Posts[1].Csrf == "CSRF-T1"
            && Posts.All(Each => Each.SentCookie == Old && Each.Referer == "https://www.roblox.com/" && Each.Origin == "https://www.roblox.com"),
            $"posts={Posts.Count}, csrf=[{string.Join(", ", Posts.Select(Each => Each.Csrf ?? "-"))}], referer={Posts.FirstOrDefault()?.Referer}, origin={Posts.FirstOrDefault()?.Origin}");
        Check("8a LastUse and LastValidAccount untouched, LastAttemptedRefresh now, saves = 1 (renewal) + 1 (After), no GetCSRFToken", Untouched() && Tried() && Saves == 2 && To("authentication-ticket/").Count == 0, State());
        Check("8a after the renewal the CSRF token (tied to the old session) is cleared", A.CSRFToken == null, $"CSRFToken={(A.CSRFToken == "CSRF-T1" ? "the 403's" : A.CSRFToken ?? "null")}");
        Logs();

        // b) a cached valid token: one POST
        R = Do("cached token", Refreshing(Request => Reply(200, "{}")), "CSRF-T1");
        Check("8b cached valid CSRFToken -> 1 POST, Unchanged", R == CookieRotation.RefreshResult.Unchanged && To("/v1/session/refresh").Count == 1 && Fake.All[0].Csrf == "CSRF-T1" && Untouched() && Tried() && Saves == 1, $"result={R}, posts={To("/v1/session/refresh").Count}; {State()}");

        // c) a stale cached token: 403 with a new one, then 200
        R = Do("stale token", Refreshing(Request => Reply(200, "{}", RenewHeader(New))), "CSRF-STALE");
        Check("8c stale cached token -> 403 + new token, retried once -> Renewed", R == CookieRotation.RefreshResult.Renewed && To("/v1/session/refresh").Count == 2 && Fake.All[0].Csrf == "CSRF-STALE" && Fake.All[1].Csrf == "CSRF-T1" && Untouched(), $"result={R}; {State()}");

        // d) the 403 itself carries a renewed cookie: the retry is sent with it
        string FromForbidden = NewCookie("FF");
        R = Do("renewed on the 403", Request => FakeHandler.Header(Request, "X-CSRF-TOKEN") == "CSRF-T1" ? Reply(200, "{}") : CsrfReply("CSRF-T1", RenewHeader(FromForbidden)));
        Check("8d renewal on the 403: retry sends the renewed cookie and the token -> Renewed", R == CookieRotation.RefreshResult.Renewed && A.SecurityToken == FromForbidden && Fake.All.Count == 2 && Fake.All[1].SentCookie == FromForbidden && Fake.All[1].Csrf == "CSRF-T1" && A.CSRFToken == "CSRF-T1",
            $"result={R}, retry sent={Which(Fake.All.ElementAtOrDefault(1)?.SentCookie, ("renewed", FromForbidden), ("old", Old))}, token kept={A.CSRFToken == "CSRF-T1"}");

        // e) 403 without a token
        R = Do("403 no token", Request => CsrfReply(null));
        Check("8e 403 without a token -> Failed, 1 POST, nothing saved or set", R == CookieRotation.RefreshResult.Failed && Fake.All.Count == 1 && A.LastAttemptedRefresh == Then && Saves == 0 && Untouched(), $"result={R}; {State()}");

        // f) 403 with a new token every time
        int N = 0;
        R = Do("403 forever", Request => CsrfReply("CSRF-ROT" + Interlocked.Increment(ref N)));
        Check("8f 403 with a different token each time -> Failed after 2 POSTs", R == CookieRotation.RefreshResult.Failed && Fake.All.Count == 2, $"result={R}, posts={Fake.All.Count}");

        // g) 401
        R = Do("401", Refreshing(Request => Reply(401, "{}")), "CSRF-T1");
        Check("8g 401 -> SignedOut, LastAttemptedRefresh set, saved once", R == CookieRotation.RefreshResult.SignedOut && Tried() && Saves == 1 && Untouched() && A.SecurityToken == Old, $"result={R}; {State()}");
        R = Do("401 first", Request => Reply(401, "{}"));
        Check("8g 401 on the first try (no token) -> SignedOut, 1 POST", R == CookieRotation.RefreshResult.SignedOut && Fake.All.Count == 1, $"result={R}");

        // h) not offered
        foreach (int Status in new[] { 404, 405, 410 })
        {
            R = Do(Status.ToString(), Request => Reply(Status, "{}"));
            Check($"8h {Status} -> NotOffered, LastAttemptedRefresh unchanged, no save", R == CookieRotation.RefreshResult.NotOffered && A.LastAttemptedRefresh == Then && Saves == 0 && Untouched(), $"result={R}; {State()}");
        }

        // i) failures
        foreach (int Status in new[] { 500, 503, 429, 400 })
        {
            R = Do(Status.ToString(), Refreshing(Request => Reply(Status, "{}")), "CSRF-T1");
            Check($"8i {Status} -> Failed, 1 POST (no retry), LastAttemptedRefresh unchanged, no save", R == CookieRotation.RefreshResult.Failed && Fake.All.Count == 1 && A.LastAttemptedRefresh == Then && Saves == 0 && Untouched(), $"result={R}; {State()}");
        }
        Stopwatch Took = Stopwatch.StartNew();
        R = Do("network error", Request => throw new HttpRequestException("offline (fake)"));
        Check("8i network error -> Failed, no throw, no wait", R == CookieRotation.RefreshResult.Failed && A.LastAttemptedRefresh == Then && Saves == 0 && Untouched() && Took.Elapsed.TotalSeconds < 3, $"result={R}, took {Took.Elapsed.TotalSeconds:0.0}s; {State()}");

        R = Do("204", Refreshing(Request => new HttpResponseMessage(HttpStatusCode.NoContent)), "CSRF-T1");
        Check("8j 204 -> Unchanged", R == CookieRotation.RefreshResult.Unchanged && Tried(), $"result={R}");

        Fake.Clear();
        Check("8k account without cookie / null -> SignedOut, no request", CookieRotation.Refresh(NewAccount("NoCookie", null)) == CookieRotation.RefreshResult.SignedOut && CookieRotation.Refresh(null) == CookieRotation.RefreshResult.SignedOut && Fake.All.Count == 0, $"requests={Fake.All.Count}");

        string L = Logs();
        Check("8l log names the result and status, not values", L.Contains("Sign-in refresh for UserA: Renewed (200)") && L.Contains("Sign-in refresh for UserA: NotOffered (404)") && L.Contains("Sign-in refresh for UserA: Failed (0)"), "has Renewed (200), NotOffered (404), Failed (0)");
    }

    #endregion

    #region 9. Backoff

    private static void S9_Backoff()
    {
        Account A = NewAccount("UserA", NewCookie("A"));
        SetAccounts(A);
        DateTime Then = DateTime.Now.AddDays(-10);
        A.CSRFToken = "CSRF-T1";

        CookieRotation.RefreshResult Do(int Status)
        {
            Saves = 0; Fake.Clear();
            Fake.Respond = Request => Reply(Status, "{}");
            A.LastAttemptedRefresh = Then;
            return CookieRotation.Refresh(A);
        }

        int[] Expect = { 1, 4, 12, 24, 24 };
        List<string> Seen = new List<string>();
        bool Ok = true;
        for (int i = 0; i < Expect.Length; i++)
        {
            Do(500);
            var B = BackoffOf(A);
            double Hours = B == null ? -1 : (B.Value.Until - DateTime.Now).TotalHours;
            Seen.Add(B == null ? "none" : $"{Hours:0.00}h/{B.Value.Failures}");
            if (B == null || Math.Abs(Hours - Expect[i]) > 0.01 || B.Value.Failures != i + 1 || A.LastAttemptedRefresh != Then || Saves != 0) Ok = false;
        }
        Check("9a backoff grows 1 h -> 4 h -> 12 h -> 24 h -> 24 h, LastAttemptedRefresh untouched, no save", Ok, $"[{string.Join(", ", Seen)}]");

        Do(200);
        Check("9b a success clears it and sets LastAttemptedRefresh", BackoffOf(A) == null && (DateTime.Now - A.LastAttemptedRefresh).TotalSeconds < 10 && Saves == 1, $"backoff={(BackoffOf(A) == null ? "none" : "still set")}, saves={Saves}");

        Do(500); Do(500);
        Do(404);
        TimeSpan? NotOfferedWait = BackoffOf(A)?.Until - DateTime.Now;
        Check("9c NotOffered: the account waits an hour (not the growing backoff), LastAttemptedRefresh unchanged, no save", NotOfferedWait > TimeSpan.FromMinutes(59) && NotOfferedWait < TimeSpan.FromMinutes(61) && A.LastAttemptedRefresh == Then && Saves == 0, $"wait={NotOfferedWait?.TotalMinutes:0.0} min, LastAttemptedRefresh unchanged={A.LastAttemptedRefresh == Then}, saves={Saves}");

        Do(500);
        Do(401);
        Check("9d SignedOut clears the backoff and sets LastAttemptedRefresh", BackoffOf(A) == null && (DateTime.Now - A.LastAttemptedRefresh).TotalSeconds < 10, $"backoff={(BackoffOf(A) == null ? "none" : "still set")}");

        Do(500);
        Do(500);
        Check("9e after a reset the backoff starts at 1 h again, then 4 h", BackoffOf(A)?.Failures == 2 && Math.Abs((BackoffOf(A).Value.Until - DateTime.Now).TotalHours - 4) < 0.01, $"failures={BackoffOf(A)?.Failures}");
        Logs();
    }

    #endregion

    #region 10. RefreshPass

    private static Func<HttpRequestMessage, HttpResponseMessage> PassRoute(Func<HttpRequestMessage, HttpResponseMessage> RefreshReply, Dictionary<string, string> SignOutRenew = null) => Request =>
    {
        string Host = Request.RequestUri.Host, Path = Request.RequestUri.AbsolutePath;
        if (Host == "auth.roblox.com" && Path == "/v1/authentication-ticket/") return CsrfReply();
        if (Host == "auth.roblox.com" && Path == "/v1/session/refresh") return RefreshReply(Request);
        if (Host == "auth.roblox.com" && Path == "/v1/account/pin/") return Reply(200, "{\"isEnabled\":false,\"unlockedUntil\":null}");
        if (Host == "auth.roblox.com" && Path == "/v2/logoutfromallsessionsandreauthenticate")
        {
            string Sent = FakeHandler.Values(Request).LastOrDefault();
            return SignOutRenew != null && Sent != null && SignOutRenew.TryGetValue(Sent, out string Next) ? Reply(200, "{}", RenewHeader(Next)) : Reply(200, "{}");
        }
        return Reply(599, "unexpected");
    };

    private static string Who(FakeHandler.Seen Each, params Account[] Accounts) => Accounts.FirstOrDefault(A => A.SecurityToken == Each.SentCookie || A.Fields.TryGetValue("FirstCookie", out string F) && F == Each.SentCookie)?.Username ?? "?";

    private static Account Tagged(string Name, string Cookie, long Id = 0) { Account A = NewAccount(Name, Cookie, Id); A.Fields["FirstCookie"] = Cookie; return A; }

    private static (TimeSpan Took, List<FakeHandler.Seen> Posts) Pass()
    {
        Fake.Clear();
        Stopwatch W = Stopwatch.StartNew();
        CookieRotation.RefreshPass().GetAwaiter().GetResult();
        return (W.Elapsed, To("/v1/session/refresh"));
    }

    private static void S10_RefreshPass()
    {
        DateTime Now = DateTime.Now;

        // a) SpreadOut, with a launch just now so nothing is refreshed: only the spreading is seen (with the setting off, the pass does nothing at all; see 10e)
        SetHook("LastLaunch", DateTime.UtcNow);
        Account S1 = Tagged("Spread1", NewCookie("S1"), 1001), S2 = Tagged("Spread2", NewCookie("S2"), 2002), S3 = Tagged("Spread3", NewCookie("S3"), 3003), Never = Tagged("Never", NewCookie("NV"), 4004);
        Account OldFmt = Tagged("OldFormat", NewOutdated(), 5005), NoLogin = Tagged("NoLogin", null, 6006), Gone = Tagged("Unlisted", NewCookie("UL"), 7007), Recent = Tagged("Recent", NewCookie("RC"), 8008);
        foreach (Account Each in new[] { S1, S2, S3, OldFmt, NoLogin, Gone }) Each.LastAttemptedRefresh = Now.AddDays(-40);
        Never.LastAttemptedRefresh = DateTime.MinValue; // never refreshed: a new account
        Recent.LastAttemptedRefresh = Now.AddDays(-29);
        SetAccounts(S1, S2, S3, Never, OldFmt, NoLogin, Gone, Recent);
        SetHook("Listed", (Func<Account, bool>)(Each => Each != Gone && Current.Contains(Each)));
        var (Took, Posts) = Pass();
        DateTime After = DateTime.Now;
        string Due(Account Each) => $"{Each.Username} due in {(DueAt(Each) - After).TotalHours:0.0}h (3d x {SpreadOf(Each):0.000} = {72 * SpreadOf(Each):0.0}h)";
        bool InWindow(Account Each) { double H = (DueAt(Each) - After).TotalHours; return H >= -0.01 && H <= 72.01 && Math.Abs(H - 72 * SpreadOf(Each)) < 0.01; }
        Check("10a SpreadOut: >30-day-old and never-refreshed accounts get a first refresh within the next 3 days at 3d x Spread, saved once, nothing sent",
            new[] { S1, S2, S3, Never }.All(InWindow) && Saves == 1 && Fake.All.Count == 0, $"{string.Join("; ", new[] { S1, S2, S3, Never }.Select(Due))}; saves={Saves}, requests={Fake.All.Count}");
        Check("10a SpreadOut leaves outdated cookies, signed-out, unlisted and 29-day-old accounts alone", OldFmt.LastAttemptedRefresh == Now.AddDays(-40) && NoLogin.LastAttemptedRefresh == Now.AddDays(-40) && Gone.LastAttemptedRefresh == Now.AddDays(-40) && Recent.LastAttemptedRefresh == Now.AddDays(-29), "unchanged");
        DateTime[] First = new[] { S1, S2, S3, Never }.Select(Each => Each.LastAttemptedRefresh).ToArray();
        Saves = 0;
        Pass();
        Check("10a a second pass changes nothing and doesn't save", new[] { S1, S2, S3, Never }.Select(Each => Each.LastAttemptedRefresh).SequenceEqual(First) && Saves == 0, $"saves={Saves}");
        Account Twin = Tagged("Twin", NewCookie("TW"), 2002);
        Twin.LastAttemptedRefresh = Now.AddDays(-90);
        SetAccounts(Twin);
        Pass();
        Check("10a deterministic: another account with the same UserID later gets the same offset", Math.Abs(((DueAt(Twin) - DateTime.Now) - (DueAt(S2) - After)).TotalSeconds) < 2, $"{Due(Twin)} vs {Due(S2)}");
        Note("10a Spread of user ids 1..8", string.Join(", ", Enumerable.Range(1, 8).Select(Id => $"{Id}:{SpreadOf(new Account { UserID = Id }):0.00}")) + $"; UserID 0 -> {SpreadOf(new Account { UserID = 0 }):0.00}");
        SetHook("Listed", (Func<Account, bool>)(Each => Current.Contains(Each)));
        SetHook("LastLaunch", DateTime.MinValue);
        Logs();

        // b) due vs not due, NoCookieRefresh, NeedsLogin, unlisted, outdated after 7 h / 1 h
        Reset();
        Now = DateTime.Now;
        Account DueA = Tagged("Due", NewCookie("D")), NotDue = Tagged("NotDue", NewCookie("ND")), Opted = Tagged("OptedOut", NewCookie("O")), NoLogin2 = Tagged("NoLogin", null), Unlisted = Tagged("Unlisted", NewCookie("U"));
        Account Old7h = Tagged("Old7h", NewOutdated()), Old1h = Tagged("Old1h", NewOutdated(true));
        DueA.LastAttemptedRefresh = Now.AddDays(-4); NotDue.LastAttemptedRefresh = Now.AddDays(-2.4); Opted.LastAttemptedRefresh = Now.AddDays(-10); NoLogin2.LastAttemptedRefresh = Now.AddDays(-10); Unlisted.LastAttemptedRefresh = Now.AddDays(-10);
        Old7h.LastAttemptedRefresh = Now.AddHours(-7); Old1h.LastAttemptedRefresh = Now.AddHours(-1);
        Opted.Fields["NoCookieRefresh"] = "true";
        Account[] B = { DueA, NotDue, Opted, NoLogin2, Unlisted, Old7h, Old1h };
        SetAccounts(B);
        SetHook("Listed", (Func<Account, bool>)(Each => Each != Unlisted && Current.Contains(Each)));
        string DueNew = NewCookie("DN");
        Fake.Respond = PassRoute(Refreshing(Request => Request.Headers.ToString().Contains(DueA.SecurityToken) ? Reply(200, "{}", RenewHeader(DueNew)) : Reply(200, "{}")));
        (Took, Posts) = Pass();
        string Names = string.Join(", ", Posts.Where(Each => Each.Csrf == "CSRF-T1").Select(Each => Who(Each, B)));
        Check("10b only the due account and the 7-hour-old outdated cookie are refreshed", Names == "Due, Old7h" && DueA.SecurityToken == DueNew, $"refreshed (POST with token): [{Names}], took {Took.TotalSeconds:0.0}s");
        Check("10b skipped accounts untouched", NotDue.LastAttemptedRefresh == Now.AddDays(-2.4) && Opted.LastAttemptedRefresh == Now.AddDays(-10) && Unlisted.LastAttemptedRefresh == Now.AddDays(-10) && Old1h.LastAttemptedRefresh == Now.AddHours(-1), "LastAttemptedRefresh unchanged");
        SetHook("Listed", (Func<Account, bool>)(Each => Current.Contains(Each)));
        Logs();
    }

    private static void S10_MaxPerPass()
    {
        DateTime Now;
        TimeSpan Took;
        List<FakeHandler.Seen> Posts;

        // c) MaxPerPass: 7 due accounts -> 6 refreshed in this pass, the 7th in the next
        Reset();
        Now = DateTime.Now;
        Account[] Seven = Enumerable.Range(1, 7).Select(i => { Account A = Tagged("Many" + i, NewCookie("M" + i)); A.LastAttemptedRefresh = Now.AddDays(-5); A.CSRFToken = "CSRF-T1"; return A; }).ToArray();
        SetAccounts(Seven);
        Fake.Respond = PassRoute(Refreshing(Request => Reply(200, "{}")));
        (Took, Posts) = Pass();
        Check($"10c MaxPerPass ({GetStatic("MaxPerPass")}): 6 of 7 due accounts refreshed, 5 s apart", Posts.Count == 6 && !Posts.Any(Each => Who(Each, Seven) == "Many7") && Took.TotalSeconds >= 29 && Took.TotalSeconds < 40,
            $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, Seven)))}], took {Took.TotalSeconds:0.0}s");
        (Took, Posts) = Pass();
        Check("10c the next pass refreshes the 7th only", Posts.Count == 1 && Who(Posts[0], Seven) == "Many7", $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, Seven)))}], took {Took.TotalSeconds:0.0}s");
        Logs();
    }

    private static void S10_FailedAndStopped()
    {
        DateTime Now;
        TimeSpan Took;
        List<FakeHandler.Seen> Posts;

        // d) a Failed refresh ends the pass at once; the next pass skips that account (backoff) and goes on
        Reset();
        Now = DateTime.Now;
        Account F1 = Tagged("Fails", NewCookie("F1")), F2 = Tagged("Second", NewCookie("F2"));
        foreach (Account Each in new[] { F1, F2 }) { Each.LastAttemptedRefresh = Now.AddDays(-5); Each.CSRFToken = "CSRF-T1"; }
        SetAccounts(F1, F2);
        Fake.Respond = PassRoute(Refreshing(Request => Request.Headers.ToString().Contains(F1.SecurityToken) ? Reply(503, "{}") : Reply(200, "{}")));
        (Took, Posts) = Pass();
        Check("10d a Failed refresh stops the pass at once", Posts.Count == 1 && Who(Posts[0], F1, F2) == "Fails" && Took.TotalSeconds < 2 && BackoffOf(F1) != null, $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, F1, F2)))}], took {Took.TotalSeconds:0.0}s, backoff set={BackoffOf(F1) != null}");
        (Took, Posts) = Pass();
        Check("10d the next pass skips the failed account (backoff) and refreshes the next", Posts.Count == 1 && Who(Posts[0], F1, F2) == "Second", $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, F1, F2)))}]");
        SetAccounts(F2);
        Pass();
        Check("10d an account no longer listed loses its backoff entry", BackoffOf(F1) == null, $"entries={Backoffs.Count}");
        Logs();

        // e) a recent launch, the setting off, the app closing: nothing is sent
        Reset();
        Account L1 = Tagged("Launch1", NewCookie("L1")), L2 = Tagged("Launch2", NewCookie("L2"));
        foreach (Account Each in new[] { L1, L2 }) { Each.LastAttemptedRefresh = DateTime.Now.AddDays(-5); Each.CSRFToken = "CSRF-T1"; }
        SetAccounts(L1, L2);
        Fake.Respond = PassRoute(Refreshing(Request => Reply(200, "{}")));
        SetHook("LastLaunch", DateTime.UtcNow.AddMinutes(-1));
        (Took, Posts) = Pass();
        Check("10e a launch 1 minute ago -> nothing sent", Fake.All.Count == 0, $"requests={Fake.All.Count}");
        SetHook("RefreshOn", (Func<bool>)(() => false));
        SetHook("LastLaunch", DateTime.MinValue);
        Pass();
        Check("10e RefreshOn false -> nothing sent", Fake.All.Count == 0, $"requests={Fake.All.Count}");
        SetHook("RefreshOn", (Func<bool>)(() => true));
        FieldInfo Closed = typeof(CookieRotation).Assembly.GetType("RBX_Alt_Manager.Program").GetField("Closed", BindingFlags.Public | BindingFlags.Static);
        Closed.SetValue(null, true);
        try { Pass(); } finally { Closed.SetValue(null, false); }
        Check("10e Program.Closed -> nothing sent", Fake.All.Count == 0, $"requests={Fake.All.Count}");

        // a launch during the pass stops it before the next account
        Fake.Respond = PassRoute(Request => { SetHook("LastLaunch", DateTime.UtcNow); return Refreshing(R => Reply(200, "{}"))(Request); });
        (Took, Posts) = Pass();
        Check("10e a launch while the pass runs -> it stops before the next account", Posts.Count == 1, $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, L1, L2)))}], took {Took.TotalSeconds:0.0}s");
        SetHook("LastLaunch", DateTime.UtcNow.AddMinutes(-3));
        (Took, Posts) = Pass();
        Check("10e a launch 3 minutes ago -> the pass goes on", Posts.Count == 1 && Who(Posts[0], L1, L2) == "Launch2", $"refreshed [{string.Join(", ", Posts.Select(Each => Who(Each, L1, L2)))}]");
        Logs();
    }

    private static void S10_NotOffered()
    {
        DateTime Now;
        TimeSpan Took;
        List<FakeHandler.Seen> Posts;

        // f) NotOffered: three in a row switch to the old way for a day, only for accounts unused 20 days and not tried for 7
        Reset();
        Now = DateTime.Now;
        Account N1 = Tagged("NO1", NewCookie("N1")), N2 = Tagged("NO2", NewCookie("N2")), N3 = Tagged("NO3Idle", NewCookie("N3")), N4 = Tagged("IdleTried2d", NewCookie("N4")), N5 = Tagged("Opted", NewCookie("N5"));
        foreach (Account Each in new[] { N1, N2, N3 }) { Each.LastAttemptedRefresh = Now.AddDays(-10); Each.CSRFToken = "CSRF-T1"; }
        N3.LastUse = Now.AddDays(-30);
        N4.LastUse = Now.AddDays(-30); N4.LastAttemptedRefresh = Now.AddDays(-2);
        N5.LastUse = Now.AddDays(-30); N5.LastAttemptedRefresh = Now.AddDays(-10); N5.Fields["NoCookieRefresh"] = "true";
        Account[] NO = { N1, N2, N3, N4, N5 };
        SetAccounts(NO);
        string N3New = NewCookie("N3N");
        Fake.Respond = PassRoute(Request => Reply(404, "{}"), new Dictionary<string, string> { [N3.SecurityToken] = N3New });
        (Took, Posts) = Pass();
        List<FakeHandler.Seen> SignOuts = To("/v2/logoutfromallsessionsandreauthenticate");
        DateTime Until = (DateTime)GetStatic("NotOfferedUntil");
        string L = Logs();
        Check("10f three NotOffered in a row -> the old way for a day", Posts.Count == 3 && Math.Abs((Until - Now.AddDays(1)).TotalMinutes) < 1 && (int)GetStatic("NotOfferedStreak") == 0 && L.Split(" / ").Count(Line => Line.Contains("doesn't offer the sign-in refresh")) == 1,
            $"refresh POSTs from [{string.Join(", ", Posts.Select(Each => Who(Each, NO)))}], NotOfferedUntil in {(Until - DateTime.Now).TotalHours:0.0}h, streak={GetStatic("NotOfferedStreak")}, took {Took.TotalSeconds:0.0}s");
        Check("10f the fallback signs out only the account unused >20 d and not tried for 7 d; its new cookie is saved", SignOuts.Count == 1 && Who(SignOuts[0], NO) == "NO3Idle" && N3.SecurityToken == N3New && (DateTime.Now - N3.LastAttemptedRefresh).TotalMinutes < 1,
            $"sign-outs from [{string.Join(", ", SignOuts.Select(Each => Who(Each, NO)))}], renewed={N3.SecurityToken == N3New}");
        Check("10f NotOffered left LastAttemptedRefresh of NO1/NO2 alone", N1.LastAttemptedRefresh == Now.AddDays(-10) && N2.LastAttemptedRefresh == Now.AddDays(-10), "unchanged");
        (Took, Posts) = Pass();
        Check("10f the next pass within the day: no refresh POSTs, no sign-outs (none eligible)", Fake.All.Count == 0, $"requests={Fake.All.Count}, took {Took.TotalSeconds:0.0}s");

        // the day is over: the refresh is asked about again
        SetHook("NotOfferedUntil", DateTime.Now.AddSeconds(-1));
        Backoffs.Clear(); // and the hour each "not offered" account waits
        N2.LastAttemptedRefresh = DateTime.Now; // only NO1 due
        Fake.Respond = PassRoute(Refreshing(Request => Reply(200, "{}")));
        (Took, Posts) = Pass();
        Check("10f after the day: the refresh is used again", Posts.Count == 1 && Who(Posts[0], NO) == "NO1" && To("logoutfromallsessionsandreauthenticate").Count == 0, $"refresh POSTs from [{string.Join(", ", Posts.Select(Each => Who(Each, NO)))}]");
        Logs();

        // g) the streak: a non-NotOffered answer resets it; two in a row don't switch
        Reset();
        Account G = Tagged("Streak", NewCookie("G")); G.CSRFToken = "CSRF-T1";
        SetAccounts(G);
        G.LastAttemptedRefresh = DateTime.Now.AddDays(-5);
        SetHook("NotOfferedStreak", 2);
        Fake.Respond = PassRoute(Refreshing(Request => Reply(200, "{}")));
        Pass();
        Check("10g streak 2 + an Unchanged answer -> streak 0", (int)GetStatic("NotOfferedStreak") == 0 && (DateTime)GetStatic("NotOfferedUntil") == DateTime.MinValue, $"streak={GetStatic("NotOfferedStreak")}");
        G.LastAttemptedRefresh = DateTime.Now.AddDays(-5);
        G.LastUse = DateTime.Now.AddDays(-30);
        SetHook("NotOfferedStreak", 1);
        Fake.Respond = PassRoute(Request => Reply(404, "{}"));
        Pass();
        Check("10g streak 1 + NotOffered -> streak 2, no switch, no sign-out", (int)GetStatic("NotOfferedStreak") == 2 && (DateTime)GetStatic("NotOfferedUntil") == DateTime.MinValue && To("logoutfromallsessionsandreauthenticate").Count == 0, $"streak={GetStatic("NotOfferedStreak")}, sign-outs={To("logoutfromallsessionsandreauthenticate").Count}");
        SetHook("NotOfferedStreak", 2);
        Backoffs.Clear(); // the hour the "not offered" account waits
        Fake.Respond = PassRoute(Request => Reply(500, "{}"));
        Pass();
        Check("10g streak 2 + Failed -> streak 0", (int)GetStatic("NotOfferedStreak") == 0, $"streak={GetStatic("NotOfferedStreak")}");
        Logs();
    }

    #endregion

    #region 11. AcceptFromBrowser

    private static void S11_Browser()
    {
        string Original = NewCookie("O"), Renewed = NewCookie("R");
        Account A = NewAccount("UserA", Original, 4242);
        SetAccounts(A);

        Func<HttpRequestMessage, HttpResponseMessage> Me(int Status, long Id, string Renew = null) => Request =>
            Request.RequestUri.Host == "users.roblox.com" && Request.RequestUri.AbsolutePath == "/v1/users/authenticated"
                ? Reply(Status, Status == 200 ? $"{{\"id\":{Id},\"name\":\"Someone\",\"displayName\":\"Someone\"}}" : "{}", Renew == null ? new string[0] : new[] { RenewHeader(Renew) })
                : Reply(599, "unexpected");

        bool Try(Func<HttpRequestMessage, HttpResponseMessage> Respond, string Renew = null)
        {
            A.SecurityToken = Original; A.CSRFToken = "OLD-CSRF"; Saves = 0; Fake.Clear();
            Fake.Respond = Respond;
            return CookieRotation.AcceptFromBrowser(A, Original, Renew ?? Renewed);
        }

        bool Ok = Try(Me(200, 4242));
        string L = Logs();
        Check("11a matching id -> accepted, one save, CSRF cleared", Ok && A.SecurityToken == Renewed && A.CSRFToken == null && Saves == 1, $"returned {Ok}, renewed={A.SecurityToken == Renewed}, saves={Saves}");
        Check("11a the check was sent with the browser's cookie, once", Fake.All.Count == 1 && Fake.Last.SentCookie == Renewed, $"requests={Fake.All.Count}");
        Check("11a log", L.Contains("renewed UserA's sign-in cookie (in a reply from a browser window)"), L);

        Ok = Try(Me(200, 999));
        L = Logs();
        Check("11b another id -> not accepted, log says another account", !Ok && A.SecurityToken == Original && Saves == 0 && L.Contains("ended signed in as another account"), $"returned {Ok}; log: {L}");

        A.UserID = 0;
        Ok = Try(Me(200, 0));
        Check("11c UserID 0 -> false, no request", !Ok && Fake.All.Count == 0 && A.SecurityToken == Original, $"returned {Ok}, requests={Fake.All.Count}");
        A.UserID = 4242;

        Check("11d 401 -> not accepted", !Try(Me(401, 0)) && A.SecurityToken == Original && Saves == 0, "false");
        Check("11d 200 with garbage -> not accepted", !Try(Request => Reply(200, "not json")) && A.SecurityToken == Original, "false");
        Exception Threw = null;
        try { Ok = Try(Request => throw new HttpRequestException("offline (fake)")); } catch (Exception x) { Threw = x; }
        Check("11d network error -> not accepted, no throw", Threw == null && !Ok && A.SecurityToken == Original, Threw?.GetType().Name ?? $"returned {Ok}");

        string Moved = NewCookie("M");
        Fake.Clear(); Fake.Respond = Me(200, 4242);
        A.SecurityToken = Moved;
        Ok = CookieRotation.AcceptFromBrowser(A, Original, Renewed);
        Check("11e Original no longer current -> not accepted, nothing sent", !Ok && A.SecurityToken == Moved && Fake.All.Count == 0, $"returned {Ok}, requests={Fake.All.Count}");

        A.SecurityToken = Original;
        Check("11f Renewed == Original / null / empty, null account -> false", !CookieRotation.AcceptFromBrowser(A, Original, Original) && !CookieRotation.AcceptFromBrowser(A, Original, null) && !CookieRotation.AcceptFromBrowser(A, Original, "") && !CookieRotation.AcceptFromBrowser(null, Original, Renewed) && !CookieRotation.AcceptFromBrowser(A, "", Renewed) && Fake.All.Count == 0, "all false, nothing sent");

        string Newer = NewCookie("NW");
        Ok = Try(Me(200, 4242, Newer));
        Check("11g the check's own reply renews it again -> the newest is kept, one save", Ok && A.SecurityToken == Newer && Saves == 1, $"returned {Ok}, token={Which(A.SecurityToken, ("newest", Newer), ("browser's", Renewed), ("original", Original))}, saves={Saves}");

        // Copies of the account (same original cookie) get the browser's cookie too
        Account Copy = NewAccount("UserACopy", Original, 4242);
        SetAccounts(A, Copy);
        Ok = Try(Me(200, 4242));
        Check("11h a copy with the same cookie is renewed with it", Ok && A.SecurityToken == Renewed && Copy.SecurityToken == Renewed && Saves == 1, $"copy renewed={Copy.SecurityToken == Renewed}");
        Logs();
    }

    #endregion

    #region 12. Health check step 2

    private static void S12_Health()
    {
        MethodInfo Conclude = typeof(AccountHealth).GetMethod("Conclude", BindingFlags.NonPublic | BindingFlags.Static);

        (string Case, Func<HttpRequestMessage, HttpResponseMessage> Refresh, HealthState Expect, string Text, string Summary, HealthFix Fix)[] Cases =
        {
            ("Renewed", null, HealthState.Passed, "old format and has been renewed", null, HealthFix.None),
            ("Failed (503)", Request => Reply(503, "{}"), HealthState.Warning, "Check again later.", "Old sign-in cookie", HealthFix.CheckAgain),
            ("Failed (network)", Request => throw new HttpRequestException("offline (fake)"), HealthState.Warning, "Check again later.", "Old sign-in cookie", HealthFix.CheckAgain),
            ("Unchanged (200, no cookie)", Request => Reply(200, "{}"), HealthState.Warning, "did not renew it. Sign in to it again.", "Old sign-in cookie", HealthFix.SignIn),
            ("SignedOut (401)", Request => Reply(401, "{}"), HealthState.Warning, "did not renew it. Sign in to it again.", "Old sign-in cookie", HealthFix.SignIn),
            ("NotOffered (404)", Request => Reply(404, "{}"), HealthState.Warning, "did not renew it. Sign in to it again.", "Old sign-in cookie", HealthFix.SignIn),
        };

        foreach (var (Case, Refresh, Expect, Text, Summary, Fix) in Cases)
        {
            Reset();
            string Old = NewOutdated(), New = NewCookie("HN");
            Account A = NewAccount("HealthUser", Old, 777);
            A.CSRFToken = null;
            SetAccounts(A);
            using CancellationTokenSource Cancel = new CancellationTokenSource();

            Func<HttpRequestMessage, HttpResponseMessage> Then = Refresh ?? (Request => Reply(200, "{}", RenewHeader(New)));
            Fake.Respond = Request =>
            {
                string Host = Request.RequestUri.Host, Path = Request.RequestUri.AbsolutePath;
                if (Host == "users.roblox.com" && Path == "/v1/users/authenticated") return Reply(200, "{\"id\":777,\"name\":\"HealthUser\",\"displayName\":\"HealthUser\"}");
                if (Host == "auth.roblox.com") Cancel.Cancel(); // stop the check right after step 2: the later steps would need real clients and Roblox's install
                if (Host == "auth.roblox.com" && Path == "/v1/session/refresh") return Refreshing(Then)(Request);
                return Reply(599, "unexpected");
            };

            HealthReport Report = AccountHealth.Prepare(A);
            try { AccountHealth.Run(Report, 0, Cancel.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            HealthStep Step = Report.Steps[1];
            string Hosts = string.Join(", ", Fake.All.Select(Each => Each.Url.Replace("https://", "")));
            bool Stopped = Fake.All.All(Each => Each.Url.StartsWith("https://users.roblox.com/") || Each.Url.StartsWith("https://auth.roblox.com/")) && Report.Steps[2].State != HealthState.Passed && Report.Steps[2].State != HealthState.Warning;

            Check($"12 {Case}: step 2 [{Expect}] '...{Text}'", Step.State == Expect && Step.Detail.Contains(Text) && Stopped && (Refresh != null || A.SecurityToken == New),
                $"step 2 = [{Step.State}] {Step.Detail}; step 3 = {Report.Steps[2].State}; requests: {Hosts}");

            if (Summary != null)
            {
                // Conclude on the real step 2 text, the other steps as passed
                foreach (HealthStep Each in Report.Steps) if (Each != Step) Each.Set(HealthState.Passed, "ok");
                Report.NeedsSignIn = false;
                Conclude.Invoke(null, new object[] { Report });
                Check($"12 {Case}: Conclude -> '{Summary}', {Fix}", Report.Summary == Summary && Report.Fix == Fix && Report.Overall == HealthState.Warning, $"summary={Report.Summary}, fix={Report.Fix}, overall={Report.Overall}");
            }
            Logs();
        }

        // The rest of the step-2 mapping is unchanged
        HealthReport Made(HealthState Second, string Detail, bool NeedsSignIn = false)
        {
            HealthReport R = AccountHealth.Prepare(NewAccount("X", NewCookie("X"), 1));
            foreach (HealthStep Each in R.Steps) Each.Set(HealthState.Passed, "ok");
            R.Steps[1].Set(Second, Detail);
            R.NeedsSignIn = NeedsSignIn;
            Conclude.Invoke(null, new object[] { R });
            return R;
        }
        HealthReport F = Made(HealthState.Failed, "Could not ask Roblox who is signed in: timeout");
        Check("12 step 2 Failed (not signed out) -> 'Roblox could not be reached', CheckAgain", F.Summary == "Roblox could not be reached" && F.Fix == HealthFix.CheckAgain, $"summary={F.Summary}, fix={F.Fix}");
        HealthReport S = Made(HealthState.Failed, "Roblox no longer accepts the saved sign-in", true);
        Check("12 step 2 Failed + NeedsSignIn -> 'Signed out', SignIn", S.Summary == "Signed out" && S.Fix == HealthFix.SignIn, $"summary={S.Summary}");
        HealthReport P = Made(HealthState.Passed, "Signed in as X. Its sign-in cookie was in Roblox's old format and has been renewed");
        Check("12 all passed -> 'Healthy', Overall Passed", P.Overall == HealthState.Passed && P.Summary == "Healthy", $"overall={P.Overall}, summary={P.Summary}");

        // The list shows problems first, then warnings, then the rest, each in the order they were in
        List<HealthReport> Rows = Enumerable.Range(0, 7).Select(i => AccountHealth.Prepare(NewAccount($"Row{i}", NewCookie($"R{i}"), 100 + i))).ToList();
        List<HealthReport> Shown = Rows.ToList();
        void Checked(int Row, HealthState Result)
        {
            Rows[Row].Overall = Result;
            int To = AccountHealth.SortedIndex(Shown, Rows[Row]);
            Shown.Remove(Rows[Row]);
            Shown.Insert(To, Rows[Row]);
        }
        void Order(string Case, string Expected)
        {
            string Is = string.Join("", Shown.Select(Each => Rows.IndexOf(Each)));
            Check($"12 order: {Case} -> {Expected}", Is == Expected, Is);
        }

        Checked(0, HealthState.Passed); Checked(1, HealthState.Warning); Checked(2, HealthState.Failed);
        Order("a problem goes above a warning, both above healthy and waiting accounts", "2103456");
        Checked(3, HealthState.Passed); Checked(4, HealthState.Warning); Checked(5, HealthState.Failed); Checked(6, HealthState.Skipped);
        Order("same results keep their order", "2514036");
        Checked(5, HealthState.Failed); Checked(3, HealthState.Passed);
        Order("the same result again moves nothing", "2514036");
        Checked(2, HealthState.Passed);
        Order("a fixed account goes below the problems and warnings", "5142036");
        Checked(5, HealthState.Warning);
        Order("a problem that is now a warning stays among the warnings", "5142036");
        Checked(6, HealthState.Failed);
        Order("a new problem goes to the top", "6514203");
    }

    #endregion
}

/// <summary>Answers every request in-process and remembers what was sent. Sets RequestMessage as the real handler does.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public sealed class Seen
    {
        public string Method, Url, Cookie, SentCookie, Csrf, Referer, Origin;
        public List<string> Roblosec = new List<string>();
        public int Status;
    }

    public Func<HttpRequestMessage, HttpResponseMessage> Respond;
    public Func<HttpRequestMessage, Task<HttpResponseMessage>> RespondAsync;
    private readonly List<Seen> Requests = new List<Seen>();

    public List<Seen> All { get { lock (Requests) return Requests.ToList(); } }
    public Seen Last { get { lock (Requests) return Requests.LastOrDefault(); } }
    public void Clear() { lock (Requests) Requests.Clear(); }

    public static string Header(HttpRequestMessage R, string Name) => R.Headers.TryGetValues(Name, out IEnumerable<string> V) ? string.Join("; ", V) : null;

    /// <summary>Every .ROBLOSECURITY value in the request's Cookie header, in order.</summary>
    public static List<string> Values(HttpRequestMessage R)
    {
        List<string> Found = new List<string>();
        string Cookie = Header(R, "Cookie");
        if (Cookie != null)
            foreach (string Pair in Cookie.Split(';'))
                if (Pair.Trim().StartsWith(".ROBLOSECURITY=")) Found.Add(Pair.Trim().Substring(".ROBLOSECURITY=".Length));
        return Found;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
    {
        Seen Entry = new Seen
        {
            Method = Request.Method.Method,
            Url = Request.RequestUri.ToString(),
            Cookie = Header(Request, "Cookie"),
            Csrf = Header(Request, "X-CSRF-TOKEN"),
            Referer = Request.Headers.Referrer?.ToString() ?? Header(Request, "Referer"),
            Origin = Header(Request, "Origin"),
            Roblosec = Values(Request),
        };
        Entry.SentCookie = Entry.Roblosec.LastOrDefault();
        lock (Requests) Requests.Add(Entry);

        HttpResponseMessage Response = RespondAsync != null ? await RespondAsync(Request) : Respond(Request);
        Response.RequestMessage = Request;
        Entry.Status = (int)Response.StatusCode;
        return Response;
    }
}
