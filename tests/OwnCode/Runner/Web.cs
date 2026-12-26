using MoonSharp.Interpreter;
using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>The local web server (Classes\LocalWebServer.cs, AccountManager.WebApi.cs) and RAMAccount.lua. Only talks to this PC.</summary>
internal static partial class Runner
{
    // A launch a script asked for that waits behind others is not started any more once Close all Roblox was used
    private static void WaitingLaunches()
    {
        const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        Type Hive = App.GetType("RBX_Alt_Manager.Hive.HiveServer", true);
        SemaphoreSlim Gate = (SemaphoreSlim)Hive.GetField("LaunchGate", Any).GetValue(null);
        PropertyInfo ClosedAt = typeof(AccountManager).GetProperty("ClosedAllAt", Any);
        object Before = ClosedAt.GetValue(null);

        if (!Gate.Wait(5000)) throw new TimeoutException("LaunchGate was not free");

        Task<string> Launch;

        try
        {
            Launch = (Task<string>)Hive.GetMethod("GatedJoin", Any).Invoke(null, new object[] { null, 1L, "", false, false });
            Thread.Sleep(20);
            ClosedAt.SetValue(null, DateTime.UtcNow);
        }
        finally { Gate.Release(); }

        try { Check("a waiting launch stops when all Roblox was closed", Launch.Wait(5000) && Launch.Result.Contains("Close all Roblox")); }
        finally { ClosedAt.SetValue(null, Before); }
    }

    private static readonly HttpClient Local = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };

    private static object Held(object Of, string Name) => Of.GetType().GetField(Name, Any).GetValue(Of);

    /// <summary>A free port, so nothing of a running account manager is touched.</summary>
    private static int FreePort()
    {
        TcpListener Finder = new TcpListener(IPAddress.Loopback, 0);
        Finder.Start();
        int Port = ((IPEndPoint)Finder.LocalEndpoint).Port;
        Finder.Stop();
        return Port;
    }

    // The app's reply type is internal, so its function is made for that type while running
    private static async Task<TReply> Replying<TReply>(Func<HttpListenerRequest, Task<(int Status, string Text)>> Answer, HttpListenerRequest Request)
    {
        (int Status, string Text) = await Answer(Request);
        return (TReply)Activator.CreateInstance(typeof(TReply), Status, Text);
    }

    private static object Serve(Func<HttpListenerRequest, Task<(int Status, string Text)>> Answer, params string[] Prefixes)
    {
        Type Reply = T("WebReply");
        MethodInfo Made = typeof(Runner).GetMethod(nameof(Replying), Any).MakeGenericMethod(Reply);
        Delegate Function = Made.CreateDelegate(typeof(Func<,>).MakeGenericType(typeof(HttpListenerRequest), typeof(Task<>).MakeGenericType(Reply)), Answer);

        try { return Activator.CreateInstance(T("LocalWebServer"), Function, Prefixes); }
        catch (TargetInvocationException x) { throw x.InnerException; }
    }

    private static void StopServer(object Server) => Server.GetType().GetMethod("ShutDown").Invoke(Server, null);

    private static string HeaderText(string Text) => (string)T("LocalWebServer").GetMethod("HeaderText", Any).Invoke(null, new object[] { Text });

    private static (int Status, string Body, string Problem, string Kind) Fetch(string Url, HttpMethod Method = null, HttpContent Body = null, bool Chunked = false, params (string, string)[] Headers)
    {
        using HttpRequestMessage Request = new HttpRequestMessage(Method ?? (Body == null ? HttpMethod.Get : HttpMethod.Post), Url) { Content = Body };
        if (Chunked) Request.Headers.TransferEncodingChunked = true;
        foreach ((string Name, string Value) in Headers) Request.Headers.TryAddWithoutValidation(Name, Value);
        using HttpResponseMessage Reply = Local.Send(Request);
        return ((int)Reply.StatusCode, new StreamReader(Reply.Content.ReadAsStream()).ReadToEnd(), Reply.Headers.TryGetValues("ws-error", out var Problem) ? string.Join("|", Problem) : null, Reply.Content.Headers.ContentType?.ToString());
    }

    private static void WebListener()
    {
        Check("a header on one line", HeaderText(" \r\na\r\nb\tc\0 ") == "a  b c" && HeaderText("") == "" && HeaderText("\n\r") == "");
        Check("a long one is cut", HeaderText(new string('x', 5000)).Length == 1024);
        Check("letters a header cannot hold", HeaderText("caf\u00e9 \u010a\u010d \ud83d\ude00 \u0085.") == "caf\u00e9 ?? ??  .");

        int Port = FreePort(), Other = FreePort(), Errors;
        string Here = $"http://localhost:{Port}/", There = $"http://localhost:{Other}/";
        int Answering = 0, Most = 0;
        TaskCompletionSource Go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(int, string)> Answer(HttpListenerRequest Request)
        {
            string Path = Request.Url.AbsolutePath;

            if (Path == "/throws") throw new InvalidOperationException("no");
            if (Path == "/later") { await Task.Yield(); throw new InvalidOperationException("no"); }
            if (Path == "/hang") return (0, null);
            if (Path == "/big") return (200, new string('b', 3_000_000));
            if (Path.StartsWith("/status")) return (int.Parse(Path.Substring(7)), "ab\u00e9\r\nX-Other: 1\u010aX-More: 1");
            if (Path == "/wait")
            {
                int Now = Interlocked.Increment(ref Answering);
                lock (Go) Most = Math.Max(Most, Now);
                await Go.Task;
                Interlocked.Decrement(ref Answering);
            }

            return (200, "yes \u00e9");
        }

        object Second = Serve(Answer, There);
        Check("a taken address is refused", Throws(() => Serve(Answer, Here, There)) == "HttpListenerException");
        object Server = Serve(Answer, Here);
        Check("and gives back the others it had", Fetch(Here) == (200, "yes \u00e9", null, "text/plain; charset=utf-8"));
        StopServer(Second);

        Check("a function that throws", Fetch(Here + "throws") == (500, "Internal error", "Internal error", "text/plain; charset=utf-8") && Fetch(Here + "later").Status == 500);
        Check("HEAD has no body", Fetch(Here, HttpMethod.Head) == (200, "", null, "text/plain; charset=utf-8") && Fetch(Here + "status404", HttpMethod.Head).Status == 404);
        Check("statuses without a body", Fetch(Here + "status204").Body == "" && Fetch(Here + "status304").Status == 304 && Fetch(Here + "status7").Status == 500);
        var Refused = Fetch(Here + "status404");
        Check("a message cannot add headers: " + Refused.Problem, Refused.Status == 404 && Refused.Problem == "ab\u00e9  X-Other: 1?X-More: 1");
        Check("no answer closes the connection", Throws(() => Fetch(Here + "hang")) == "HttpRequestException");

        Task<int>[] Many = Enumerable.Range(0, 60).Select(_ => Task.Factory.StartNew(() => Fetch(Here + "wait").Status, TaskCreationOptions.LongRunning)).ToArray(); // not on the threads the server needs
        Check("many are answered at the same time", Until(() => Volatile.Read(ref Answering) == 60, 15000));
        Go.SetResult();
        Check("all of them", Task.WaitAll(Many, 15000) && Many.All(Each => Each.Result == 200) && Most == 60);

        // Callers that go away: in the middle of the answer, before it, and in the middle of the request
        for (int i = 0; i < 60; i++) // a place that was not given back would show in the count
        {
            using TcpClient Caller = new TcpClient("localhost", Port);
            Caller.Client.LingerState = new LingerOption(true, 0);
            Caller.GetStream().Write(Encoding.ASCII.GetBytes(i % 3 == 0 ? $"GET /big HTTP/1.1\r\nHost: localhost:{Port}\r\n\r\n" : i % 3 == 1 ? $"GET / HTTP/1.1\r\nHost: localhost:{Port}\r\n\r\n" : "GET / HT"));
        }
        SemaphoreSlim Room = (SemaphoreSlim)Held(Server, "Room");
        Check("callers that hang up leave nothing behind", Until(() => Room.CurrentCount == 499, 15000));
        Check("and it still answers", Fetch(Here).Status == 200 && Fetch(Here + "big").Body.Length == 3_000_000);

        // A caller that asks for a long answer and does not read it
        Server.GetType().GetField("SendTime", Any).SetValue(Server, TimeSpan.FromSeconds(1));
        using (TcpClient Paused = new TcpClient { ReceiveBufferSize = 1024 })
        {
            Paused.Connect("localhost", Port);
            Paused.GetStream().Write(Encoding.ASCII.GetBytes($"GET /big HTTP/1.1\r\nHost: localhost:{Port}\r\n\r\n"));
            Check("a caller that stops reading is served", Until(() => Room.CurrentCount == 498));
            Check("and is given up on", Until(() => Room.CurrentCount == 499));
        }

        Thread.Sleep(1500); // what the checks above left to clean up is not the server's
        TimeSpan Before = Process.GetCurrentProcess().TotalProcessorTime;
        Thread.Sleep(1000);
        double Used = (Process.GetCurrentProcess().TotalProcessorTime - Before).TotalMilliseconds;
        Check($"nothing runs while it waits: {Used} ms", Used < 300);

        Errors = Log.GetEvents().Length;
        StopServer(Server); StopServer(Server);
        Thread.Sleep(700);
        Check("a stop is not an error in the log", Log.GetEvents().Length == Errors);
        Server = Serve(Answer, Here);
        Check("the address is free again", Fetch(Here).Status == 200);
        StopServer(Server);
    }

    /// <summary>Roblox on a slow day: gives a security token only once Go is done.</summary>
    private sealed class SlowSite : HttpMessageHandler
    {
        public readonly TaskCompletionSource Go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            Interlocked.Increment(ref Asked);
            await Go.Task.WaitAsync(Token);
            HttpResponseMessage Reply = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}"), RequestMessage = Request };
            Reply.Headers.Add("x-csrf-token", "TOK");
            return Reply;
        }
    }

    /// <summary>Takes places away. With a time limit: one that was never given back must be a failure, not a test that hangs.</summary>
    private static void TakePlaces(SemaphoreSlim Of, int Count)
    {
        for (int i = 0; i < Count; i++) if (!Of.Wait(5000)) throw new TimeoutException("A place was not given back");
    }

    /// <summary>Roblox taking accounts into servers: remembers which were asked for.</summary>
    private sealed class JoinSite : HttpMessageHandler
    {
        public readonly List<string> Asked = new List<string>();
        public bool Refuses;
        public string Answer = "{\"joinScriptUrl\":\"x\"}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            string Body = await Request.Content.ReadAsStringAsync(Token);
            lock (Asked) Asked.Add((string)Newtonsoft.Json.Linq.JObject.Parse(Body)["gameId"]);
            return new HttpResponseMessage(Refuses ? HttpStatusCode.Forbidden : HttpStatusCode.OK) { Content = new StringContent(Answer), RequestMessage = Request };
        }
    }

    // The counters themselves, so a test can change them in one step while callers come and go
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "Routes")] private static extern ref int Routes(AccountManager Of);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "Launches")] private static extern ref int Launches(AccountManager Of);

    /// <summary>
    /// Launches that were stopped while they waited. Everything is only marked as closed: the real thing would close the user's
    /// games. None can start Roblox, also when the stop does not work: 103 has no cookie, and ann is off the list by then.
    /// </summary>
    private static void StoppedLaunches(string Here, (string, string) Key, SemaphoreSlim Places)
    {
        const string Closed = "ERROR: Stopped by Close all Roblox", Panic = "ERROR: Stopped by the panic stop. Launch an account in the manager to allow launches again.";

        PropertyInfo ClosedAt = typeof(AccountManager).GetProperty("ClosedAllAt", Any);
        FieldInfo Halted = typeof(AccountManager).GetField("halted", Any), PanicAt = typeof(AccountManager).GetField("PanicAt", Any);
        object WasClosed = ClosedAt.GetValue(null), WasHalted = Halted.GetValue(null), WasPanic = PanicAt.GetValue(null);
        List<Account> All = AccountManager.ListedAccounts;
        RestClient SignIn = AccountManager.AuthClient;
        Account Signless = All[0];

        Task<(int Status, string Body, string, string)> Ask(string What) => Task.Factory.StartNew(() => Fetch(Here + What, Headers: Key), TaskCreationOptions.LongRunning);
        void CloseAll() => ClosedAt.SetValue(null, DateTime.UtcNow);

        // Asks while every place is taken, and gives the places back once Stop is done
        void Waiting(string What, string Path, Action Stop, Func<string, bool> Right)
        {
            TakePlaces(Places, 16);
            Task<(int Status, string Body, string, string)> Asked = Ask(Path);
            bool Waits = Until(() => Volatile.Read(ref Launches(null)) == 1);
            Stop();
            Places.Release(16);
            var Got = Asked.Result;
            Check($"{What}: {Got.Status} {Got.Body}", Waits && Got.Status == 400 && Right(Got.Body));
        }

        const string Launch = "LaunchAccount?Account=103&PlaceId=5";
        bool Reached(string Body) => Body.StartsWith("ERROR: 103: "); // as far as JoinServer, which sees that it is signed out

        AccountManager.WebServer.Set("AllowLaunchAccount", "true");

        try
        {
            Check("the account of these checks cannot launch", Signless.NeedsLogin);
            Waiting("a launch that nothing stops goes on", Launch, () => { }, Reached);
            Waiting("closed while a launch waited", Launch, CloseAll, Body => Body == Closed);
            Waiting("with /v2/", "v2/" + Launch, CloseAll, Body => Body == JsonConvert.SerializeObject(new { Success = false, Message = Closed }));
            Waiting("following a user", "FollowUser?Account=103", CloseAll, Body => Body == Closed);
            Waiting("asked for after everything was closed", Launch, () => { }, Reached);
            Waiting("the panic stop", Launch, () => Halted.SetValue(null, true), Body => Body == Panic);
            Waiting("the panic stop that is over again", Launch, () => { Halted.SetValue(null, true); AccountManager.Resume(); }, Body => Body == Panic);
            Waiting("asked for after the panic stop", Launch, () => { }, Reached);

            // Stopped after its turn came, while Roblox was still asked for a security token
            foreach (string Path in new[] { "LaunchAccount?Account=ann&PlaceId=5", "LaunchAccount?Account=ann&PlaceId=5&FollowUser=true" })
            {
                SlowSite Slow = new SlowSite();
                AccountManager.AuthClient = new RestClient(new RestClientOptions("https://auth.roblox.com/") { ConfigureMessageHandler = _ => Slow });
                Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", null);
                Task<(int Status, string Body, string, string)> Asked = Ask(Path);
                bool Asks = Until(() => Volatile.Read(ref Slow.Asked) == 1);
                AccountManager.ListedAccounts = new List<Account> { Signless };
                CloseAll();
                Slow.Go.SetResult();
                var Got = Asked.Result;
                Check($"closed while Roblox was asked: {Got.Status} {Got.Body}", Asks && Got.Status == 400 && Got.Body == Closed);
                AccountManager.ListedAccounts = All;
            }

            Check("a stopped launch does not count as one", All[1].LaunchedByUserAt == default && All.All(Each => Each.StartedOrClosedAt == default));
        }
        finally
        {
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", "1");
            AccountManager.WebServer.Set("AllowLaunchAccount", "false");
            AccountManager.AuthClient = SignIn;
            AccountManager.ListedAccounts = All;
            ClosedAt.SetValue(null, WasClosed);
            Halted.SetValue(null, WasHalted);
            PanicAt.SetValue(null, WasPanic);
        }
    }

    /// <summary>More launches than may wait: those are refused, and nothing else is.</summary>
    private static void ManyLaunches(string Here, (string, string) Key, SemaphoreSlim Places)
    {
        int Limit(string Name) => (int)typeof(AccountManager).GetField(Name, Any).GetRawConstantValue();
        int Most = Limit("MostLaunches"), Others = Limit("MostRoutes") - Most;
        Check($"places that launches cannot use: {Others}", Most >= 40 && Others >= 150);

        TakePlaces(Places, 16);
        Interlocked.Add(ref Routes(null), Most - 5); // stand for as many launches that wait
        Interlocked.Add(ref Launches(null), Most - 5);
        Task<(int Status, string Body, string, string)>[] Asked = Enumerable.Range(0, 15).Select(_ => Task.Factory.StartNew(() => Fetch(Here + "LaunchAccount?Account=103&PlaceId=x", Headers: Key), TaskCreationOptions.LongRunning)).ToArray(); // the switch is off
        bool Refused = Until(() => Asked.Count(Each => Each.IsCompleted) == 10);
        Check("launches over their limit are refused", Refused && Asked.Where(Each => Each.IsCompleted).All(Each => Each.Result.Status == 503 && Each.Result.Body == "Too many requests"));
        Check("and take no place of the others", Until(() => Volatile.Read(ref Launches(null)) == Most) && Volatile.Read(ref Routes(null)) == Most);

        Interlocked.Add(ref Routes(null), Others - 1); // the others have all but one of their places in use
        Check("the last place of the others is still theirs", Fetch(Here + "GetAlias?Account=ann", Headers: Key).Status == 200);
        Interlocked.Add(ref Routes(null), 1 - Others);

        Interlocked.Add(ref Launches(null), 5 - Most);
        Interlocked.Add(ref Routes(null), 5 - Most);
        Places.Release(16);
        Check("those that fitted have their turn", Task.WaitAll(Asked, 15000) && Asked.Count(Each => Each.Result.Status == 401) == 5);
        Check("and every place is free again", Until(() => Places.CurrentCount == 16 && Volatile.Read(ref Launches(null)) == 0 && Volatile.Read(ref Routes(null)) == 0));
    }

    private static void WebAnswers()
    {
        const string Password = "own code 1";

        SettingsGroup Was = AccountManager.WebServer;
        List<Account> Had = AccountManager.ListedAccounts;
        RestClient SignIn = AccountManager.AuthClient;
        RestClient Joins = AccountManager.GameJoinClient;
        IReadOnlyList<GameServer> Listed = ServerList.Listed;
        long ListedPlace = ServerList.ListedPlace;
        AccountManager.WebServer = new SettingsGroup("WebServer");
        AccountManager.WebServer.Set("Password", Password);

        // Signed in as far as the Debug build is concerned, without asking Roblox
        Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", "1");
        AccountManager.ListedAccounts = new List<Account> { new Account { Username = "103", RobloxId = 7 }, new Account { Username = "ann", RobloxId = 103, SignInCookie = "COOKIE" } };

        int Port = FreePort();
        string Here = $"http://localhost:{Port}/";
        MethodInfo Answer = typeof(AccountManager).GetMethod("AnswerWebRequest", Any);
        object Server = Activator.CreateInstance(T("LocalWebServer"), Answer.CreateDelegate(typeof(Func<,>).MakeGenericType(typeof(HttpListenerRequest), Answer.ReturnType)), new[] { Here });
        (string, string) Key = ("X-RAM-Password", Password);

        void Say(string What, (int Status, string Body, string, string) Got, int Status, string Body) => Check($"{What}: {Got.Status} {Got.Body}", Got.Status == Status && Got.Body == Body);

        try
        {
            Say("a username goes before a user id", Fetch(Here + "GetField?Account=103&Field=x", Headers: Key), 200, "");
            Say("a cookie with its switch off", Fetch(Here + "GetCookie?Account=ann", Headers: Key), 401, "Method not allowed");
            Say("an unknown address without a password", Fetch(Here + "Nothing"), 401, "Invalid Password");

            StringContent Long(int Length) => new StringContent(new string('w', Length));
            Say("too long in pieces", Fetch(Here + "GetAccounts", Body: Long(65537), Chunked: true, Headers: Key), 413, "Too large");
            Say("just short enough in pieces", Fetch(Here + "SetAlias?Account=ann", Body: Long(65536), Chunked: true, Headers: Key), 401, "Method not allowed");
            Say("too long with /v2/", Fetch(Here + "v2/x", Body: Long(70000), Chunked: true, Headers: Key), 413, "{\"Success\":false,\"Message\":\"Request body too large\"}");

            AccountManager.WebServer.Set("AllowAccountEditing", "true");
            ByteArrayContent Odd = new ByteArrayContent(Encoding.ASCII.GetBytes("odd"));
            Odd.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-7");
            var Strange = Fetch(Here + "SetAlias?Account=ann", Body: Odd, Headers: Key);
            Check($"a body in utf-7 is read as utf-8: {Strange}", Strange.Status == 200 && AccountManager.ListedAccounts[1].Alias == "odd");

            Say("the address is utf-8, whatever the body is", Fetch(Here + "SetField?Account=ann&Field=odd&Value=%C3%A9", Body: new StringContent("x", Encoding.Latin1), Headers: Key), 200, "Set Field odd to \u00e9 for ann");
            Say("also with a body in utf-16", Fetch(Here + "RemoveField?Account=ann&Field=odd", HttpMethod.Post, new StringContent("x", Encoding.Unicode), Headers: Key), 200, "Removed Field odd from ann");
            MethodInfo UserId = typeof(AccountManager).GetMethod("IsUserId", Any);
            Check("user ids", new[] { "1", "9007199254740993" }.All(Each => (bool)UserId.Invoke(null, new object[] { Each })) && new[] { null, "", "0", "-1", " 1", "1\0", "1\0\0", "a" }.All(Each => !(bool)UserId.Invoke(null, new object[] { Each })));

            Task[] Adding = Enumerable.Range(0, 40).Select(i => Task.Factory.StartNew(() => { Fetch(Here + "AppendDescription?Account=ann", Body: new StringContent("."), Headers: Key); Fetch($"{Here}SetField?Account=ann&Field=f{i}&Value={i}", Headers: Key); }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(Adding);
            Check("changes at the same time are all kept", AccountManager.ListedAccounts[1].Description.Length == 40 && AccountManager.ListedAccounts[1].SavedValues.Count == 40);

            // Many that wait for Roblox at once leave the threads that the rest of the app needs alone
            SlowSite Slow = new SlowSite();
            SemaphoreSlim Places = (SemaphoreSlim)typeof(AccountManager).GetField("RouteRoom", Any).GetValue(null);
            TakePlaces(Places, 180); // stand for as many more that wait
            AccountManager.AuthClient = new RestClient(new RestClientOptions("https://auth.roblox.com/") { ConfigureMessageHandler = _ => Slow });
            AccountManager.ListedAccounts[1].SignInWorked = true;
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", null);
            Thread[] Asking = Enumerable.Range(0, 30).Select(_ => new Thread(() => { try { Fetch(Here + "GetAlias?Account=ann", Headers: Key); } catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException) { } })).ToArray();
            foreach (Thread Each in Asking) Each.Start();
            bool AllAsk = Until(() => Volatile.Read(ref Slow.Asked) == 20, 15000);
            Stopwatch Waited = Stopwatch.StartNew();
            using (ManualResetEventSlim Ran = new ManualResetEventSlim()) { ThreadPool.UnsafeQueueUserWorkItem(_ => Ran.Set(), null); Ran.Wait(); }
            Check($"a slow Roblox holds up nothing else: {Waited.ElapsedMilliseconds} ms", AllAsk && Waited.ElapsedMilliseconds < 300);
            ThreadPool.GetMaxThreads(out int Threads, out _);
            ThreadPool.GetAvailableThreads(out int Free, out _);
            Check($"none of them holds a shared thread: {Threads - Free}", Threads - Free < 15);
            Say("quick answers still get through", Fetch(Here + "Running"), 200, "true");
            Interlocked.Add(ref Routes(null), 450); // in one step: some of the callers above may only just arrive
            Say("too many that wait", Fetch(Here + "GetAlias?Account=ann", Headers: Key), 503, "Too many requests");
            Interlocked.Add(ref Routes(null), -450);
            Slow.Go.SetResult();
            foreach (Thread Each in Asking) Each.Join();
            Places.Release(180);
            Check("every place is given back", Until(() => Places.CurrentCount == 200));
            Say("and still answers", Fetch(Here + "GetCSRFToken?Account=ann", Headers: Key), 200, "TOK");
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", "1");

            // Launches waiting for their turn hold up nothing else
            SemaphoreSlim LaunchPlaces = (SemaphoreSlim)typeof(AccountManager).GetField("LaunchRoom", Any).GetValue(null);
            TakePlaces(LaunchPlaces, 16);
            Task<(int, string, string, string)> Launch = Task.Factory.StartNew(() => Fetch(Here + "LaunchAccount?Account=ann&PlaceId=x", Headers: Key), TaskCreationOptions.LongRunning);
            Check("other routes do not wait for launches", Fetch(Here + "GetAlias?Account=ann", Headers: Key).Status == 200 && !Launch.Wait(300));
            LaunchPlaces.Release(16);
            Say("a launch whose turn it is", Launch.Result, 401, "Method not allowed");
            TakePlaces(LaunchPlaces, 16);
            Launch = Task.Factory.StartNew(() => Fetch(Here + "FollowUser?Account=ann&Username=x", Headers: Key), TaskCreationOptions.LongRunning);
            Check("following is launching", !Launch.Wait(300));
            LaunchPlaces.Release(16);
            Say("and has its turn", Launch.Result, 401, "Method not allowed");
            Check("nothing is counted twice", Until(() => LaunchPlaces.CurrentCount == 16 && Volatile.Read(ref Routes(null)) == 0 && Volatile.Read(ref Launches(null)) == 0));
            StoppedLaunches(Here, Key, LaunchPlaces);
            ManyLaunches(Here, Key, LaunchPlaces);

            // Cookies stay inside: in the list with their switch off, and one that is damaged
            AccountManager.WebServer.Set("AllowGetAccounts", "true");
            var Everyone = Fetch(Here + "GetAccountsJson?IncludeCookies=true", Headers: Key);
            Check("no cookies in the list with their switch off", Everyone.Status == 200 && Everyone.Body.Contains("ann") && !Everyone.Body.Contains("COOKIE"));
            AccountManager.WebServer.Set("AllowGetAccounts", "false");
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", null);
            Account Damaged = new Account { Username = "odd", RobloxId = 9, SignInCookie = "HIDDEN;,x" };
            AccountManager.ListedAccounts.Add(Damaged);
            var Refused = Fetch(Here + "GetAlias?Account=odd", Headers: Key);
            Check($"a damaged cookie is in no answer and no log: {Refused.Status}", Refused.Status == 500 && !Refused.Body.Contains("HIDDEN") && Logged("the account's saved cookie is not a valid one") == 1 && Logged("HIDDEN") == 0);
            AccountManager.ListedAccounts.Remove(Damaged);
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", "1");

            // Windows itself refuses other names while the server only listens on localhost, so this one is asked directly
            MethodInfo NoName = typeof(AccountManager).GetMethod("IsNoName", Any);
            bool Host(string Name) => (bool)NoName.Invoke(null, new object[] { new Uri($"http://{Name}:7963/") });
            Check("hosts that are answered", new[] { "localhost", "127.0.0.1", "[::1]", "192.168.1.20", "[fe80::1]" }.All(Host) && !new[] { "example.test", "127.0.0.1.example.test", "my-pc", "localhost.example.test" }.Any(Host));

            // Something that breaks inside: the caller is told no more than that, and the log has no part of the address
            AccountManager.ListedAccounts[1].SavedValues = null;
            var Broke = Fetch($"{Here}v2/GetField?Account=ann&Field=x&Password=SECRET", Headers: Key);
            Say("something breaks", Broke, 500, "{\"Success\":false,\"Message\":\"Internal error\"}");
            Check("the log says which, without the address", Logged("Web API: GetField failed") == 1 && Logged("SECRET") == 0);

            // The cookie of an account that is removed while Roblox is asked
            AccountManager.WebServer.Set("AllowGetCookie", "true");
            Say("a cookie", Fetch(Here + "GetCookie?Account=ann", Headers: Key), 200, "COOKIE");
            Say("no cookie is not a cookie", Fetch(Here + "GetCookie?Account=7", Headers: Key), 400, "Invalid Account");

            // Picking a server: only public ones with room, and a game with few servers is not used up
            JoinSite Joined = new JoinSite();
            AccountManager.GameJoinClient = new RestClient(new RestClientOptions("https://gamejoin.roblox.com/") { ConfigureMessageHandler = _ => Joined });
            GameServer Room(string Id, int Playing = 1, string Type = null) => new GameServer { JobId = Id, PlayerCount = Playing, Slots = 10, IsPrivate = Type == "VIP" };
            ServerList.ListedPlace = 55;
            ServerList.Listed = new List<GameServer> { Room("a"), Room("b"), Room("full", 10), Room(null), Room("c"), Room("mine", 0, "VIP") };
            bool AllJoined = Enumerable.Range(0, 7).All(_ => Fetch(Here + "SetRecommendedServer?Account=ann", Headers: Key).Status == 200);
            Check("servers are taken in turn: " + string.Join(",", Joined.Asked), AllJoined && string.Join(",", Joined.Asked) == "c,b,a,c,b,a,c");
            Joined.Answer = "{\"joinScriptUrl\":null,\"authenticationTicket\": \"a\\\"b\",\"message\":\"m\"}";
            Say("a sign-in ticket is not passed on", Fetch(Here + "SetServer?Account=ann&PlaceId=5&JobId=j", Headers: Key), 200, "{\"joinScriptUrl\":null,\"message\":\"m\"}");
            Joined.Answer = "{\"joinScriptUrl\":null,\"AuthenticationTicket\":\"cut o";
            Say("nor one that was cut off", Fetch(Here + "SetServer?Account=ann&PlaceId=5&JobId=j", Headers: Key), 200, "{\"joinScriptUrl\":null,\"AuthenticationTicket\":null");
            Joined.Asked.Clear();
            Joined.Refuses = true;
            ServerList.Listed = Enumerable.Range(0, 30).Select(i => Room("r" + i)).ToList();
            Say("servers that all refuse", Fetch(Here + "SetRecommendedServer?Account=ann&PlaceId=55", Headers: Key), 400, "Too many failed attempts");
            Check("eleven tries", Joined.Asked.Count == 11 && Joined.Asked.Distinct().Count() == 11);

            // An old phone's header must not decide how the address is read
            Say("a header that names an encoding", Fetch(Here + "Running", Headers: new[] { ("User-Agent", "UPx"), ("x-up-devcap-post-charset", "utf-7") }), 200, "true");

            // Slow and silent callers
            List<TcpClient> Silent = Enumerable.Range(0, 30).Select(_ => new TcpClient("localhost", Port)).ToList();
            foreach (TcpClient Each in Silent) Each.GetStream().Write(Encoding.ASCII.GetBytes($"POST /SetAlias?Account=ann HTTP/1.1\r\nHost: localhost:{Port}\r\nContent-Length: 50\r\n\r\nabc"));
            Check("callers without the password hold nothing up", Fetch(Here + "Running").Body == "true");
            foreach (TcpClient Each in Silent) Each.Dispose();

            // Passwords being guessed: the right one is refused too, but only for who guesses, and only until the minute is over
            Type Guard = typeof(AccountManager).GetNestedType("PasswordGuesses", Any);
            object Guesses = Activator.CreateInstance(Guard, true);
            MethodInfo Allows = Guard.GetMethods(Any).Single(Each => Each.Name == "Allows" && Each.GetParameters().Length == 5);
            int Guess = 0;
            bool Try(string From, bool ThisPC, bool Right, long Now, bool Same = false) => (bool)Allows.Invoke(Guesses, new object[] { IPAddress.Parse(From), ThisPC, Same ? -1 : Interlocked.Increment(ref Guess), Right, Now });
            for (int i = 0; i < 5000; i++) { Try("127.0.0.1", true, false, 100000, true); Try("192.0.2.3", false, false, 100000, true); }
            Check("a script with an old password locks nobody out", Try("127.0.0.1", true, true, 100000) && Try("192.0.2.3", false, true, 100000));
            Parallel.For(0, 29, _ => Try("192.0.2.1", false, false, 100000));
            bool Before = Try("192.0.2.1", false, true, 100000), Wrong = Try("192.0.2.1", false, false, 100000);
            Check("guessing passwords", Before && !Wrong && !Try("192.0.2.1", false, true, 159999) && Try("192.0.2.2", false, true, 159999) && Try("192.0.2.1", false, true, 160000));
            for (int i = 0; i < 30; i++) Try("2001:db8::" + (i + 1), false, false, 160000);
            Check("from many addresses of one network", !Try("2001:db8::99", false, true, 160000) && Try("2001:db8:0:1::1", false, true, 160000));
            for (int i = 0; i < 40; i++) Try("2001:db8:0:2::1", true, false, 160000);
            Check("this PC's wrong ones do not count for its network", Try("2001:db8:0:2::2", false, true, 160000));
            for (int i = 0; i < 2999; i++) Try("127.0.0." + (1 + i % 9), i % 2 == 0, false, 160000);
            Check("this PC may be wrong more often, whichever of its addresses is used", Try("::1", true, true, 160000) && !Try("::1", true, false, 160000) && !Try("127.0.0.77", false, true, 160000) && Try("192.0.2.9", false, true, 160000));
            for (int i = 0; i < 3000; i++) Try("192.0.2.8", true, false, 230000);
            Check("this PC's address in the network does not lock out localhost", !Try("192.0.2.8", true, true, 230000) && Try("127.0.0.1", true, true, 230000));

            using (HttpResponseMessage Kept = Local.Send(new HttpRequestMessage(HttpMethod.Get, Here + "Running"))) Check("answers are not kept by a browser", Kept.Headers.CacheControl?.NoStore == true);

            Type Recent = typeof(AccountManager).GetNestedType("RecentIds", Any);
            object Ids = Activator.CreateInstance(Recent, 100);
            bool Add(string Id) => (bool)Recent.GetMethod("Add").Invoke(Ids, new object[] { Id });
            bool First = Add("0"), Again = Add("0");
            int Taken = 0;
            Parallel.For(0, 2000, i => { if (Add($"{1 + i % 50}")) Interlocked.Increment(ref Taken); });
            for (int i = 0; i < 1000; i++) Add("n" + i);
            Check("servers tried recently", First && !Again && Taken == 50 && Add("0") && !Add("n999") && ((HashSet<string>)Held(Ids, "Known")).Count == 100 && ((Queue<string>)Held(Ids, "Order")).Count == 100);
        }
        finally
        {
            StopServer(Server);
            Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", null);
            AccountManager.WebServer = Was;
            AccountManager.AuthClient = SignIn;
            AccountManager.GameJoinClient = Joins;
            ServerList.Listed = Listed;
            ServerList.ListedPlace = ListedPlace;
            AccountManager.ListedAccounts = Had;
        }
    }

    /// <summary>RAMAccount.lua with a stand-in for the HTTP function: what it asks for, and what it makes of the answers.</summary>
    private static void LuaModule()
    {
        string Folder = Path.GetDirectoryName(App.Location);
        while (Folder != null && !File.Exists(Path.Combine(Folder, "RAMAccount.lua"))) Folder = Path.GetDirectoryName(Folder);

        string Source = File.ReadAllText(Path.Combine(Folder, "RAMAccount.lua"));
        Check("no links in it", !Source.Contains("https://") && !Source.Contains("github", StringComparison.OrdinalIgnoreCase));

        Script Lua = new Script(CoreModules.Preset_Complete);
        Lua.Globals["encode"] = (Func<string, string>)Uri.EscapeDataString;
        Lua.Globals["source"] = Source;
        Lua.DoString(@"
            Status, Answer = 200, 'ok'
            local http = { UrlEncode = function(_, s) assert(type(s) == 'string') return encode(s) end, JSONDecode = function(_, s) return { decoded = s } end, JSONEncode = function(_, t) return 'json:' .. t.a end }
            game = { GetService = function(_, name) assert(name == 'HttpService') return http end }
            function request(o) Last = o if Status == 'error' then error('offline') end return { StatusCode = Status, Body = Answer } end
            Account, Settings = load(source, 'RAMAccount.lua')()
            Settings:SetPassword('a pass')
            Alt = Account.new('My Alt')");

        // What was asked: the method, the address with its values in order, and the body
        string Asked(string Code)
        {
            Lua.Globals["Result"] = Lua.DoString(Code);
            Table Last = (Table)Lua.Globals["Last"];
            string[] Address = ((string)Last["Url"]).Split('?');
            return $"{Last["Method"]} {Address[0].Replace("http://localhost:7963", "")} {(Address.Length > 1 ? string.Join("&", Address[1].Split('&').OrderBy(Each => Each, StringComparer.Ordinal)) : "")} {Last["Body"]}".Trim();
        }

        void Asks(string Code, string Wanted) { string Got = Asked(Code); Check($"{Code}: {Got}", Got == Wanted); }

        Asks("return Alt:GetCSRFToken()", "GET /GetCSRFToken Account=My%20Alt");
        Check("the answer and the password", (string)Lua.Globals["Result"] == "ok" && (string)Lua.DoString("return Last.Headers['X-RAM-Password']").String == "a pass");
        Asks("Alt:BlockUser(1)", "GET /BlockUser Account=My%20Alt&UserId=1");
        Asks("Alt:UnblockUser({ UserId = 5 })", "GET /UnblockUser Account=My%20Alt&UserId=5");
        Asks("Alt:BlockUser('77')", "GET /BlockUser Account=My%20Alt&UserId=77");
        Asks("Alt:GetBlockedList()", "GET /GetBlockedList Account=My%20Alt");
        Asks("Alt:UnblockEveryone()", "GET /UnblockEveryone Account=My%20Alt");
        Asks("Alt:GetAlias()", "GET /GetAlias Account=My%20Alt");
        Asks("Alt:GetDescription()", "GET /GetDescription Account=My%20Alt");
        Asks("Alt:SetAlias('a & b')", "POST /SetAlias Account=My%20Alt a & b");
        Asks("Alt:SetDescription('d')", "POST /SetDescription Account=My%20Alt d");
        Asks("Alt:AppendDescription('d')", "POST /AppendDescription Account=My%20Alt d");
        Asks("Alt:GetField('Level')", "GET /GetField Account=My%20Alt&Field=Level");
        Asks("Alt:SetField('a&b', 12)", "GET /SetField Account=My%20Alt&Field=a%26b&Value=12");
        Asks("Alt:SetField('n', 1.5)", "GET /SetField Account=My%20Alt&Field=n&Value=1.5");
        Asks("Alt:RemoveField('Level')", "GET /RemoveField Account=My%20Alt&Field=Level");
        Asks("Alt:SetServer(123456789012345, 'job')", "GET /SetServer Account=My%20Alt&JobId=job&PlaceId=123456789012345");
        Asks("Alt:SetRecommendedServer()", "GET /SetRecommendedServer Account=My%20Alt");
        Asks("Alt:SetRecommendedServer(5)", "GET /SetRecommendedServer Account=My%20Alt&PlaceId=5");
        Asks("Account:ImportCookie('c')", "POST /ImportCookie  c");
        Asks("Alt:GetCookie()", "GET /GetCookie Account=My%20Alt");
        Asks("Alt:LaunchAccount(4924922222)", "GET /LaunchAccount Account=My%20Alt&PlaceId=4924922222");
        Asks("Alt:LaunchAccount(1, 'j', true, true)", "GET /LaunchAccount Account=My%20Alt&FollowUser=true&JobId=j&JoinVIP=true&PlaceId=1");
        Asks("Alt:FollowUser('Bob')", "GET /FollowUser Account=My%20Alt&Username=Bob");
        Asks("Alt:SetAvatar({ a = 1 })", "POST /SetAvatar Account=My%20Alt json:1");
        Asks("Alt:SetAvatar('{}')", "POST /SetAvatar Account=My%20Alt {}");
        Asks("Alt:LockAccount('Bob')", "GET /LockAccount Account=Bob&Owner=My%20Alt");
        Asks("Alt:LockAccount()", "GET /LockAccount Owner=My%20Alt");
        Asks("Alt:LockAccount(Alt)", "GET /LockAccount Account=My%20Alt&Owner=My%20Alt");
        Asks("Alt:LockAccount({ Group = 'g', Alias = 'a', Description = 'd', Match = 'm', All = true, Online = false, Seconds = 60, Retries = 2 })", "GET /LockAccount Alias=a&All=true&Description=d&Group=g&Match=m&Online=false&Owner=My%20Alt&Retries=2&Seconds=60");
        Asks("Alt:LaunchAndLock({ Username = 'Bob' }, 5, 'j')", "GET /LaunchAndLock Account=Bob&JobId=j&Owner=My%20Alt&PlaceId=5");
        Asks("Alt:UnlockAccount('Bob')", "GET /UnlockAccount Account=Bob&Owner=My%20Alt");
        Check("no owner is not a forced unlock", Lua.DoString("Last = nil return Account:UnlockAccount('Bob') == false and Account.new('', true):UnlockAccount('Bob') == false and Last == nil").Boolean);
        Asks("Account.ForceUnlock('Bob')", "GET /UnlockAccount Account=Bob");
        Asks("Account.GetAccountsJson('g', true)", "GET /GetAccountsJson Group=g&IncludeCookies=true");
        Asks("Account.GetAccountsJson()", "GET /GetAccountsJson");
        Asks("return Account.GetLocks().decoded", "GET /GetLocks");
        Check("lists are decoded", (string)Lua.Globals["Result"] == "ok");
        Asks("Account.GetQueue()", "GET /GetQueue");

        Lua.Globals["Answer"] = "a,b";
        Asks("local n = Account.GetAccounts('g') return #n .. n[1] .. n[2]", "GET /GetAccounts Group=g");
        Check("names", (string)Lua.Globals["Result"] == "2ab");
        Lua.Globals["Answer"] = "";
        Check("no names, and an empty alias", Lua.DoString("return #Account.GetAccounts() == 0 and Alt:GetAlias() == ''").Boolean);

        foreach (string Wrong in new[] { "Account:GetAccounts('g')", "Alt:GetAccounts()", "Account:GetAccountsJson('g')" })
            Check("a colon where a dot belongs: " + Wrong, Lua.DoString($"local ok, why = pcall(function() return {Wrong} end) return not ok and why:find('Use a dot') ~= nil").Boolean);

        foreach (string Refusal in new[] { "400", "404", "'error'" })
            Check("refused: " + Refusal, Lua.DoString($"Status = {Refusal} return Account.new('x') == false and Alt:GetAlias() == false and Account.GetAccounts() == false and Account.GetLocks() == false and Account.new('x', true).Username == 'x'").Boolean);

        Lua.DoString("Status = 200 Settings:SetPort(8000) Settings:SetPassword('b')");
        Check("the settings are read each time", Lua.DoString("Alt:GetAlias() return Last.Url:sub(1, 30) .. Last.Headers['X-RAM-Password']").String == "http://localhost:8000/GetAliasb");
    }
}
