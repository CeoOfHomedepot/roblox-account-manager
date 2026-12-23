using log4net;
using log4net.Appender;
using log4net.Config;
using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

/// <summary>Checks for AutoRejoin and what calls and cancels it. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const uint Crash = 0xC0000005;

    private static int Passed, Failed;
    private static Assembly App;
    private static Account A, B;
    private static readonly List<string> Launched = new List<string>();
    private static Func<string> LastStop;
    private static bool?[] Answers = Array.Empty<bool?>(); // what the next launches say; true once they are used up
    private static UserPresence Seen;
    private static bool? Joinable, Followable;  // what Roblox's join service says
    private static bool Online = true;
    private static Func<Account, Func<string>, Task<bool?>> Racing;
    private static readonly List<string> AskedFor = new List<string>();

    [STAThread] // for the menu
    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMRejoinTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        MemoryAppender Log = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(App), Log);

        try
        {
            AccountManager.LoadSettings();
            T("Playtime").GetProperty("On", Any).SetValue(null, false); // it looks at the open games too
            Prepare();

            Saved();
            Decision();
            Limit();
            Cancelling();
            Waiting();
            Server();
            Queue();
            Monitor();
            Watcher();
            Menu();

            Check("nothing failed inside: " + string.Join(" | ", Log.GetEvents().Where(Each => Each.RenderedMessage.StartsWith("Rejoining")).Select(Each => Each.RenderedMessage)), !Log.GetEvents().Any(Each => Each.RenderedMessage.StartsWith("Rejoining")));
        }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static Type T(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static object Call(string Class, string Method, params object[] Args) => T(Class).GetMethod(Method, Any).Invoke(null, Args);
    private static object Field(string Class, string Name) => T(Class).GetField(Name, Any).GetValue(null);
    private static void Set(Type Class, string Name, object Value) => Class.GetField(Name, Any).SetValue(null, Value);
    private static Type R => T("AutoRejoin");
    private static int Pending => ((ICollection<long>)Field("AutoRejoin", "Waiting")).Count;

    private static void Prepare()
    {
        A = new Account { Username = "A", UserID = 1, SecurityToken = "x", BrowserTrackerID = "990000000001", AutoRejoin = true };
        B = new Account { Username = "B", UserID = 2, SecurityToken = "x", BrowserTrackerID = "990000000002" };
        AccountManager.AccountsList = new List<Account> { A, B };

        Set(R, "Wait", TimeSpan.FromMilliseconds(120));

        // The launch's own types are internal: a method with the same shape is made to fit
        FieldInfo Start = R.GetField("StartNow", Any);
        Type Join = T("PerformanceManager").GetNestedType("JoinInfo", Any);
        Start.SetValue(null, typeof(Runner).GetMethod(nameof(Take), Any).MakeGenericMethod(Join).CreateDelegate(Start.FieldType));
        Set(R, "WhereIs", (Func<Account, Task<UserPresence>>)(_ => Task.FromResult(Seen)));
        Set(R, "CanJoin", (Func<long, string, Account, Task<bool?>>)((Place, Job, _) => { AskedFor.Add($"{Place} {Job}"); return Task.FromResult(Job == "dead" ? false : Joinable); }));
        Set(R, "CanFollow", (Func<long, Account, Task<bool?>>)((_, _) => Task.FromResult(Followable)));
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(() => Task.FromResult(Online)));

        Went(1, 100, "job"); Went(2, 100, "job");
    }

    private static Task<bool?> Take<TJoin>(Account Owner, TJoin Join, DateTime EndedAt, Func<string> Stop)
    {
        object Of(string Name) => typeof(TJoin).GetField(Name, Any).GetValue(Join);

        if (Racing != null) return Racing(Owner, Stop);

        lock (Launched)
        {
            LastStop = Stop;
            bool? Answer = Answers.Length > 0 ? Answers[0] : true;
            Answers = Answers.Skip(1).ToArray();
            if (Answer != null) Launched.Add($"{Owner.Username} {Of("PlaceID")} {Of("JobID")}{((bool)Of("FollowUser") ? " follow" : "")}{((bool)Of("JoinVIP") ? " vip" : "")}");
            return Task.FromResult(Answer);
        }
    }

    /// <summary>The account was launched there from the app.</summary>
    private static void Went(long User, long Place, string Job, bool Follow = false, bool Vip = false)
    {
        Type Join = T("PerformanceManager").GetNestedType("JoinInfo", Any);
        object Made = Activator.CreateInstance(Join, true);
        Join.GetField("PlaceID", Any).SetValue(Made, Place); Join.GetField("JobID", Any).SetValue(Made, Job); Join.GetField("FollowUser", Any).SetValue(Made, Follow); Join.GetField("JoinVIP", Any).SetValue(Made, Vip);
        ((IDictionary)Field("PerformanceManager", "LastJoins"))[User] = Made;
    }

    private static void Crashed(Account Who, DateTime? At = null) => Call("AutoRejoin", "Crashed", Who, Crash, At ?? DateTime.UtcNow);

    /// <summary>Waits until no rejoin is waiting and gives the launches there were since the last time.</summary>
    private static string Result()
    {
        SpinWait.SpinUntil(() => Pending == 0, 8000);
        lock (Launched) { string All = string.Join(", ", Launched); Launched.Clear(); return All; }
    }

    private static void Fresh()
    {
        ((IDictionary)Field("AutoRejoin", "Done")).Clear();
        A.StartedOrClosedAt = A.LaunchedByUserAt = A.LaunchedByScheduleAt = default;
        A.AutoRejoin = true;
        A.ClosedBySchedule = false;
        Set(R, "CancelledTicks", 0L);
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.MinValue);
        Set(typeof(AccountManager), "PanicAt", DateTime.MinValue);
        Set(typeof(AccountManager), "halted", false);
    }

    private static void Saved()
    {
        Check("off is not written to the account file", !JsonConvert.SerializeObject(B).Contains("AutoRejoin") && !JsonConvert.DeserializeObject<Account>("{}").AutoRejoin);
        Check("on is kept", JsonConvert.DeserializeObject<Account>(JsonConvert.SerializeObject(A)).AutoRejoin);
        Check("times are not written", !JsonConvert.SerializeObject(A).Contains("StartedOrClosedAt"));
    }

    private static void Decision()
    {
        Crashed(A);
        Check("not at once", Launched.Count == 0 && Pending == 1);
        Check("a crash: back into the same server", Result() == "A 100 job");

        Crashed(B); Crashed(null);
        Check("not ticked, or nobody's: nothing", Result() == "");

        Fresh();
        Crashed(A); Crashed(A); Call("AutoRejoin", "LostGame", A);
        Check("noticed more than once: one launch", Result() == "A 100 job");

        Fresh();
        Call("AutoRejoin", "LostGame", A);
        Check("closed by the Watcher after losing its game: back", Result() == "A 100 job");

        Fresh();
        A.StartedOrClosedAt = DateTime.UtcNow.AddSeconds(-10); Crashed(A);
        Check("crashed while the app was starting or closing it: nothing", Result() == "");
        Fresh();
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow.AddSeconds(-1)); Crashed(A);
        Check("ended a moment after Close all Roblox: nothing", Result() == "");
        Fresh();
        Call("AutoRejoin", "CancelAll"); Thread.Sleep(20); Call("AutoRejoin", "LostGame", A);
        Check("ended a moment after Account Control's Close Roblox: nothing", Result() == "");

        Fresh();
        A.StartedOrClosedAt = DateTime.UtcNow.AddSeconds(-40); Crashed(A);
        Check("crashed later: back", Result() == "A 100 job");

        Fresh();
        ((IDictionary)Field("PerformanceManager", "LastJoins")).Remove(1L);
        Crashed(A);
        Check("not launched from the app: nowhere to go", Result() == "");
        Went(1, 100, "job");
    }

    private static void Limit()
    {
        Fresh();
        Answers = new bool?[] { false };
        Crashed(A); Result();
        for (int i = 0; i < 3; i++) { Crashed(A); Check($"rejoin {i + 1} of 3 (one that did not start is not counted)", Result() == "A 100 job"); }
        Crashed(A);
        Check("the fourth in 15 minutes is left closed", Result() == "");

        B.AutoRejoin = true; Crashed(B);
        Check("another account has its own three", Result() == "B 100 job");
        B.AutoRejoin = false;

        Queue<DateTime> Times = ((Dictionary<long, Queue<DateTime>>)Field("AutoRejoin", "Done"))[1];
        Check("no more than three times are kept", Times.Count == 3);
        Times.Dequeue(); DateTime[] Rest = Times.ToArray(); Times.Clear();
        Times.Enqueue(DateTime.UtcNow.AddMinutes(-15.1)); foreach (DateTime Each in Rest) Times.Enqueue(Each);
        Crashed(A);
        Check("once the first is 15 minutes ago: one more", Result() == "A 100 job");
        Crashed(A);
        Check("and only one", Result() == "");
    }

    private static void Cancelling()
    {
        void Cancels(string What, Action Do, Action Undo = null)
        {
            Fresh();
            Crashed(A);
            Do();
            Check(What + ": not rejoined", Result() == "");
            Undo?.Invoke();

            // The same while the launch is already on its way: JoinServer asks again right before it starts Roblox
            Fresh();
            Crashed(A); Result();
            Func<string> Stop = LastStop;
            bool Before = Stop() == null;
            Do();
            Check(What + ": stopped on its way", Before && Stop()?.StartsWith("ERROR: ") == true);
            Undo?.Invoke();
        }

        // Only what these set: they would close the Roblox that is open on this PC
        Cancels("panic stop", () => { Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow); Set(typeof(AccountManager), "halted", true); });
        Cancels("panic stop, then allowed again", () => { Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow); Set(typeof(AccountManager), "halted", true); AccountManager.Resume(); });
        Cancels("Close all Roblox", () => Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow));
        Cancels("Account Control's Close Roblox", () => Call("AutoRejoin", "CancelAll"));

        // The real ones: no Roblox carries these launch ids
        Cancels("closed from the phone", () => Call("PhoneApi", "CloseGame", A));
        Cancels("its schedule ended", () => Call("Schedules", "Close", new List<Account> { A }, DateTime.UtcNow, DateTime.UtcNow));

        Cancels("a script in Account Control closed it", () => NexusServer.CloseClient(A));

        Cancels("unticked", () => A.AutoRejoin = false);
        Cancels("removed", () => AccountManager.AccountsList.Remove(A), () => AccountManager.AccountsList.Insert(0, A));
        Cancels("the user launched it", () => A.LaunchedByUserAt = DateTime.UtcNow);
        Cancels("the app is closing", () => Program_Closed(true), () => Program_Closed(false));

        ControlledAccount Held = new ControlledAccount(A);
        lock (NexusServer.Accounts) NexusServer.Accounts.Add(Held);
        void Running(bool On) => typeof(NexusServer).GetProperty("Running", Any).SetValue(null, On);

        Fresh(); Running(true); Crashed(A);
        Check("in Account Control without Auto relaunch: rejoined", Result() == "A 100 job");
        Running(false);
        Cancels("Account Control's Auto relaunch", () => { Held.AutoRelaunch = true; Running(true); }, () => { Held.AutoRelaunch = false; Running(false); });
        Held.AutoRelaunch = true; Fresh(); Crashed(A);
        Check("Auto relaunch on, but Account Control stopped: rejoined", Result() == "A 100 job");
        lock (NexusServer.Accounts) NexusServer.Accounts.Clear();

        Fresh();
        Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow); Set(typeof(AccountManager), "halted", true);
        Thread.Sleep(5); Crashed(A);
        Check("a crash during a panic stop: nothing", Result() == "");

        Fresh();
        A.LaunchedByUserAt = DateTime.UtcNow.AddHours(-2); A.LaunchedByScheduleAt = DateTime.UtcNow.AddHours(-1); Crashed(A);
        Check("launched long before the crash: rejoined", Result() == "A 100 job");
    }

    private static void Program_Closed(bool On)
    {
        Type Class = T("Program", "RBX_Alt_Manager.");
        if (Class.GetField("Closed", Any) is FieldInfo Plain) Plain.SetValue(null, On);
        else Class.GetProperty("Closed", Any).SetValue(null, On);
    }

    private static Type T(string Name, string Space) => App.GetType(Space + Name) ?? T(Name);

    private static void Waiting()
    {
        Fresh();
        object Other = new object();
        void Card(string Name, params object[] Args) => typeof(LaunchProgress).GetMethod(Name, Any).Invoke(AccountManager.Progress, Args);

        Card("Begin", Other, "x", 1, null);
        Crashed(A); Thread.Sleep(600);
        Check("waits while a launch is running", Launched.Count == 0 && Pending == 1);
        Card("End", Other, "x", "", "", false, null);
        Check("then it goes", Result() == "A 100 job");

        Answers = new bool?[] { null };
        Crashed(A);
        Check("another launch got in first: tried again", Result() == "A 100 job");

        Fresh();
        Online = false;
        Crashed(A); Thread.Sleep(600);
        Check("waits while Roblox can't be reached", Launched.Count == 0 && Pending == 1);
        Online = true;
        Check("and goes once it can", Result() == "A 100 job");
        Online = false;
        Crashed(A); Thread.Sleep(300); A.LaunchedByUserAt = DateTime.UtcNow;
        Check("launched by the user meanwhile: gives way, still offline", Result() == "" && Pending == 0);
        Online = true;

        Together();
    }

    /// <summary>Twenty that crash together: one at a time, each once.</summary>
    private static void Together()
    {
        Fresh();
        List<Account> Many = Enumerable.Range(100, 20).Select(Id => new Account { Username = "M" + Id, UserID = Id, SecurityToken = "x", AutoRejoin = true }).ToList();
        AccountManager.AccountsList.AddRange(Many);
        foreach (Account Each in Many) Went(Each.UserID, 100, "job");

        int Now = 0, Most = 0;
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(async () => { Most = Math.Max(Most, Interlocked.Increment(ref Now)); await Task.Delay(20); Interlocked.Decrement(ref Now); return true; }));
        foreach (Account Each in Many) Crashed(Each);
        string[] All = Result().Split(", ");
        Check($"twenty together: each once ({All.Length}, {All.Distinct().Count()} different), one at a time ({Most})", All.Length == 20 && All.Distinct().Count() == 20 && Most == 1);

        // One that is not wanted any more leaves the line, so its next crash is not missed
        Online = false;
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(() => Task.FromResult(Online)));
        ((IDictionary)Field("AutoRejoin", "Done")).Clear();
        Crashed(Many[0]); Thread.Sleep(300); Crashed(Many[1]); Thread.Sleep(300);
        Many[1].AutoRejoin = false;
        Check("unticked while in line: leaves it", SpinWait.SpinUntil(() => Pending == 1, 3000));
        Online = true;
        Check("the one ahead still goes", Result() == "M100 100 job");

        // Something else launches each of them at a random moment around its rejoin: never both, if that came first
        ((IDictionary)Field("AutoRejoin", "Done")).Clear();
        foreach (Account Each in Many) { Each.AutoRejoin = true; Each.StartedOrClosedAt = default; }
        Dictionary<long, DateTime> Rejoined = new Dictionary<long, DateTime>(), Other = new Dictionary<long, DateTime>();
        Random Dice = new Random(7);
        int Gave = 0;

        Racing = async (Who, Stop) => // as JoinServer: asked when it begins, and right before Roblox starts
        {
            if (Stop() != null) { Gave++; return false; }
            await Task.Delay(15);
            if (Stop() != null) { Gave++; return false; }
            lock (Rejoined) Rejoined[Who.UserID] = DateTime.UtcNow;
            return true;
        };

        foreach (Account Each in Many)
        {
            Crashed(Each);
            int After = Dice.Next(0, 700);
            _ = Task.Run(async () => { await Task.Delay(After); lock (Rejoined) { Other[Each.UserID] = DateTime.UtcNow; Each.StartedOrClosedAt = DateTime.UtcNow; } });
        }

        Result();
        SpinWait.SpinUntil(() => { lock (Rejoined) return Other.Count == Many.Count; }, 3000);
        Racing = null;
        int Twice = Rejoined.Count(Each => Each.Value > Other[Each.Key].AddMilliseconds(1));
        Check($"launched by something else around then: never on top of it ({Rejoined.Count} rejoined first, {Many.Count - Rejoined.Count} gave way, {Gave} of them on their way, {Twice} twice)", Twice == 0 && Rejoined.Count > 0 && Rejoined.Count < Many.Count);
        AccountManager.AccountsList.RemoveAll(Many.Contains);
    }

    private static void Server()
    {
        Fresh();
        Went(1, 100, "");
        Seen = new UserPresence { userPresenceType = UserPresenceType.InGame, placeId = 100, gameId = "seen" };
        Crashed(A);
        Check("no server was chosen: the one Roblox says it was in", Result() == "A 100 seen");
        Seen.placeId = 101; Crashed(A);
        Check("it says another place: the place it was launched into", Result() == "A 100 ");
        Seen = null; Crashed(A);
        Check("it says nothing: the same", Result() == "A 100 ");

        Fresh();
        Went(1, 55, "", Follow: true); Crashed(A);
        Check("followed someone: follows again", Result() == "A 55  follow");
        UserPresence Mine = new UserPresence { userPresenceType = UserPresenceType.InGame, placeId = 100, rootPlaceId = 100, gameId = "seen" };
        Seen = Mine; Joinable = true; Followable = true; Crashed(A);
        Check("whom it followed is in a game: follows again, not its own server", Result() == "A 55  follow");
        Fresh();
        Followable = false; Crashed(A);
        Check("whom it followed is gone (crashed too): its own server", Result() == "A 100 seen");
        Joinable = false; Crashed(A);
        Check("and that one can't be joined: follows", Result() == "A 55  follow");
        Joinable = true; Mine.rootPlaceId = 7; Crashed(A);
        Check("nor one in another place of the game", Result() == "A 55  follow");
        Mine.rootPlaceId = 100;

        Fresh();
        Went(1, 100, "chosen"); Crashed(A);
        Check("a chosen server, but it was in another by then: that one", Result() == "A 100 seen");
        Mine.gameId = "dead"; Crashed(A);
        Check("the server it was in has shut down: another of that game", Result() == "A 100 ");
        Seen = null; Went(1, 100, "dead"); Crashed(A);
        Check("the chosen server has shut down: the same", Result() == "A 100 ");
        Fresh();
        Joinable = null; Went(1, 100, "job"); Crashed(A);
        Check("Roblox can't be asked: the chosen one", Result() == "A 100 job");

        AskedFor.Clear();
        const string Link = "https://www.roblox.com/games/100?privateServerLinkCode=123";
        Went(1, 100, Link); Crashed(A);
        Check("a private server's link: again, and not looked for", Result() == "A 100 " + Link && AskedFor.Count == 0);
        Fresh();
        Went(1, 100, "code", Vip: true); Crashed(A);
        Check("private server: again", Result() == "A 100 code vip" && AskedFor.Count == 0);
        Went(1, 100, "job");
    }

    /// <summary>The real launch queue, with an account that is not signed in: JoinServer then ends before it does anything.</summary>
    private static void Queue()
    {
        AccountManager Manager = (AccountManager)RuntimeHelpers.GetUninitializedObject(typeof(AccountManager));
        typeof(AccountManager).GetField("LaunchLock", Any).SetValue(Manager, new object());
        FieldInfo Token = typeof(AccountManager).GetField("LauncherToken", Any);
        Account Bare = new Account { Username = "Bare", UserID = 3 };
        AccountManager.AccountsList.Add(Bare); // one that is not in the list is refused as removed
        object Join = Call("PerformanceManager", "LastJoin", 1L);

        bool? Rejoin(Func<string> Stop) => ((Task<bool?>)typeof(AccountManager).GetMethod("LaunchRejoin", Any).Invoke(Manager, new object[] { Bare, Join, DateTime.UtcNow, Stop })).GetAwaiter().GetResult();

        Check("could not be started: said so, no message box", Rejoin(() => null) == false && AccountManager.Progress.Problems.Length > 0);
        Check("it is not a schedule's or the user's launch: a schedule still closes it", Bare.LaunchedByScheduleAt == default && Bare.LaunchedByUserAt == default);

        LaunchProgress Card = AccountManager.Progress;
        bool Names(string Name) => (Card.Title + Card.Status + Card.Problems + Card.ProblemDetails + Card.PhoneTitle + Card.PhoneProblems).Contains(Name);
        Check("the card names it", Names("Bare"));
        Bare.Hidden = true; Rejoin(() => null);
        Check("not one on the Hidden tab: " + Card.Title + " / " + Card.Problems, !Names("Bare") && Card.Problems.Length > 0);

        // A phone's launch goes the user's way through the same code: named as before
        ((Task<bool>)typeof(AccountManager).GetMethod("RunLaunch", Any).Invoke(Manager, new object[] { new List<Account> { Bare }, 100L, "", false, false, false, "Game", DateTime.UtcNow, null, true, null })).GetAwaiter().GetResult();
        Check("a launch someone asked for still names it: " + Card.Title + " / " + Card.Problems, Card.Title == "Launching Bare into Game" && Card.Problems.StartsWith("Bare: This account is not signed in yet") && Card.PhoneProblems == "Not started: Bare. The PC shows why.");

        Bare.Hidden = false; AccountManager.General.Set("HideUsernames", "true"); Rejoin(() => null);
        Check("nor its real name while usernames are hidden: " + Card.Problems, !Names("Bare") && Card.Problems.Length > 0);
        AccountManager.General.Set("HideUsernames", "false");

        using CancellationTokenSource Other = new CancellationTokenSource();
        Token.SetValue(Manager, Other);
        Check("another launch is running: gives way", Rejoin(() => null) == null && !Other.IsCancellationRequested);
        Token.SetValue(Manager, null);

        AccountManager.AccountsList.Remove(Bare);

        // Stopped at JoinServer's first look, so nothing is asked or started
        Bare.SecurityToken = "x";
        Check("Cancel on the card: stopped, not failed", Rejoin(() => { Manager.CancelLaunching(); return "ERROR: x"; }) == false && Card.Status.StartsWith("Stopped") && Card.Problems == "");
        Check("made unneeded on its way: the same", Rejoin(() => "ERROR: x") == false && Card.Status.StartsWith("Stopped") && Card.Problems == "");

        using CancellationTokenSource Newer = new CancellationTokenSource();
        Check("the user launched something else meanwhile: tried again after it", Rejoin(() => { Manager.CancelLaunching(); Token.SetValue(Manager, Newer); return "ERROR: x"; }) == null && !Newer.IsCancellationRequested);
        Token.SetValue(Manager, null);

        FieldInfo Phone = typeof(AccountManager).GetField("RemoteWaiting", Any);
        Phone.SetValue(Manager, true);
        Check("a phone's launch is on its way: gives way", Rejoin(() => "ERROR: x") == null && Token.GetValue(Manager) == null);
        Phone.SetValue(Manager, false);

        B.ClosedBySchedule = true;
        Check("a stopped rejoin ends before it touches the account", B.JoinServer(100, Stop: () => "ERROR: stopped").GetAwaiter().GetResult() == "ERROR: stopped" && B.ClosedBySchedule && B.StartedOrClosedAt == default);
        B.ClosedBySchedule = false;
    }

    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr Handle, uint Code);

    private static Process Stand(string Arguments = "") => Process.Start(new ProcessStartInfo("cmd.exe", "/c pause & rem " + Arguments) { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });

    /// <summary>Stand-ins that end with an exit code, put into ClientMonitor's list by hand: nothing here looks like Roblox to a manager that is running.</summary>
    private static void Monitor()
    {
        Type Game = T("ClientMonitor").GetNestedType("Game", Any);
        IDictionary Games = (IDictionary)Field("ClientMonitor", "Games");

        string Ends(uint Code)
        {
            using Process Each = Stand();
            object Made = Activator.CreateInstance(Game, true);
            Game.GetField("Handle", Any).SetValue(Made, Call("ClientMonitor", "OpenProcess", 0x101000u, false, Each.Id));
            Game.GetField("Owner", Any).SetValue(Made, A);
            Games[Each.Id] = Made;
            TerminateProcess(Each.Handle, Code);
            Each.WaitForExit();
            Call("ClientMonitor", "NoticeEnded");
            return Result();
        }

        Fresh();
        Check("exit code of a crash: rejoined", Ends(Crash) == "A 100 job");
        foreach (uint Code in new[] { 0u, 1u, uint.MaxValue, 0xC000013Au }) Check($"exit code {Code:X}: left closed", Ends(Code) == "");
        A.ClosedBySchedule = true;
        Check("crashed while a schedule was closing it: left closed", Ends(Crash) == "");
        Fresh();

        // A process id that went to another program before its handle was opened: let go of, whatever that program ends with
        using (Process Each = Stand())
        {
            object Made = Activator.CreateInstance(Game, true);
            Game.GetField("Handle", Any).SetValue(Made, Call("ClientMonitor", "OpenProcess", 0x101000u, false, Each.Id));
            Game.GetField("Owner", Any).SetValue(Made, A);
            Games[Each.Id] = Made;
            Call("ClientMonitor", "Look", true);
            Check("not Roblox after all: let go of", !Games.Contains(Each.Id));
            TerminateProcess(Each.Handle, Crash);
            Each.WaitForExit();
            Call("ClientMonitor", "NoticeEnded");
            Check("and its crash is nothing", Result() == "");
        }

        // The time it ended counts, not the time that was noticed (up to 5 seconds later)
        using (Process Each = Stand())
        {
            object Made = Activator.CreateInstance(Game, true);
            Game.GetField("Handle", Any).SetValue(Made, Call("ClientMonitor", "OpenProcess", 0x101000u, false, Each.Id));
            Game.GetField("Owner", Any).SetValue(Made, A);
            Games[Each.Id] = Made;
            TerminateProcess(Each.Handle, Crash);
            Each.WaitForExit();
            Thread.Sleep(50);
            Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow);
            Call("ClientMonitor", "NoticeEnded");
            Check("closed all between the crash and noticing it: left closed", Result() == "");
        }

        // The timer only runs while an account has it on
        object Ticker() => Field("ClientMonitor", "Ticker");
        A.AutoRejoin = false;
        Call("ClientMonitor", "Start");
        Check("nobody ticked: no timer", Ticker() == null);
        A.AutoRejoin = true;
        Call("ClientMonitor", "LoadSetting");
        Check("ticked: it looks", Ticker() != null);
        A.AutoRejoin = false;
        Call("ClientMonitor", "LoadSetting");
        Check("unticked: nothing is held", SpinWait.SpinUntil(() => !(bool)Field("ClientMonitor", "Busy") && Games.Count == 0, 5000));
        Call("ClientMonitor", "Stop");
    }

    /// <summary>The Watcher's real closing code, on a stand-in with the account's launch id and a log written here.</summary>
    private static void Watcher()
    {
        AccountManager.Watcher.Set("ExitIfNoConnection", "true");
        AccountManager.Watcher.Set("NoConnectionTimeout", "1");

        const string At = "2026-01-01T00:00:00.000Z,1.000000,9e08,6 ";
        const string Join = At + "[FLog::Output] ! Joining game '12345678-1234-1234-1234-123456789012' place 1 at 1.1.1.1", Gone = At + "[DFLog::NetworkClient] Client:Disconnect";
        Type Class = T("RobloxProcess");
        System.Timers.Timer Reads = (System.Timers.Timer)T("RobloxWatcher").GetProperty("ReadTimer", Any).GetValue(null);
        Reads.Enabled = true;

        string Closes(params string[] Lines)
        {
            Fresh();
            using Process Each = Stand("-b " + A.BrowserTrackerID);
            File.WriteAllLines("stand-in.log", Lines);

            object Client = RuntimeHelpers.GetUninitializedObject(Class); // its constructor would look for a real log
            void Put(string Name, object Value) => Class.GetField(Name, Any).SetValue(Client, Value);
            object Detector = Activator.CreateInstance(T("LostGameDetector"), true);
            Put("RbxProcess", Process.GetProcessById(Each.Id)); Put("Reading", new object()); Put("LostGame", Detector); Put("DisconnectedTime", DateTime.Now.AddSeconds(90));
            using FileStream Stream = new FileStream("stand-in.log", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Put("LogStream", Stream);

            Class.GetMethod("ReadLogFile", Any).Invoke(Client, new object[] { null, EventArgs.Empty });
            FieldInfo LostAt = Detector.GetType().GetField("LostAt", Any);
            if (LostAt.GetValue(Detector) is DateTime Since) LostAt.SetValue(Detector, Since.AddSeconds(-40));
            else Put("DisconnectedTime", DateTime.Now.AddSeconds(-500));
            for (int i = 0; i < 2; i++) Class.GetMethod("CheckConnection", Any).Invoke(Client, null); // looked at again before it is gone

            bool Closed = Each.WaitForExit(1000);
            if (!Closed) { Each.Kill(true); Each.WaitForExit(); }
            return (Closed ? "closed: " : "open: ") + Result();
        }

        Check("lost its game, closed by the Watcher: stays closed unless that is turned on", Closes(Join, Gone) == "closed: ");
        AccountManager.Watcher.Set("RejoinAfterNoConnection", "true");
        Check("turned on: rejoined once", Closes(Join, Gone) == "closed: A 100 job");
        Check("never got into a game: closed only", Closes(At + "[FLog::Network] x") == "closed: ");
        Check("in its game: stays", Closes(Join) == "open: ");
        Reads.Enabled = false;
    }

    /// <summary>The Accounts page's right-click entries. The page is built but never shown, so it fetches nothing.</summary>
    private static void Menu()
    {
        Account Hidden = new Account { Username = "Secret_one", UserID = 4, Hidden = true, Presence = new UserPresence { userPresenceType = UserPresenceType.InGame } };
        AccountManager.AccountsList.Add(Hidden);
        A.AutoRejoin = false;
        B.Username = "B_2";
        B.Presence = new UserPresence { userPresenceType = UserPresenceType.InGame };
        B.AutoRejoin = true;

        System.Windows.Application Ours = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        App.GetType("RBX_Alt_Manager.UI.AppTheme", true).GetMethod("Apply", Any).Invoke(null, new object[] { Ours });

        Type Class = App.GetType("RBX_Alt_Manager.UI.AccountsPage", true);
        object Page = Activator.CreateInstance(Class, true);
        MenuItem Item(string Name) => (MenuItem)Class.GetField(Name, Any).GetValue(Page);
        MenuItem Games = Item("JoinGameOfItem"), Tick = Item("AutoRejoinItem");

        void Open(params Account[] Picked)
        {
            AccountManager.SelectedAccounts = Picked.ToList();
            Class.GetMethod("FillRejoinItems", Any).Invoke(Page, null);
        }

        string Named() => string.Join(", ", Games.Items.Cast<MenuItem>().Where(Each => Each.IsEnabled).Select(Each => Each.Header));

        Open(A);
        Check("the accounts in a game are listed, not one on the Hidden tab: " + Named(), Named() == "B__2" && !Tick.IsChecked);
        Open(B);
        Check("not the selected one itself", Named() == "" && Games.Items.Count == 1 && Tick.IsChecked);
        Open(A, B);
        Check("ticked for some", !Tick.IsChecked && ((string)Tick.Header).EndsWith("(on for 1 of 2)"));
        Open();
        Check("nothing selected: greyed out", !Games.IsEnabled && !Tick.IsEnabled);

        void Click() => Class.GetMethod("AutoRejoin_Click", Any).Invoke(Page, new object[] { null, null });
        Open(A, B); Click();
        Check("a click turns it on for all", A.AutoRejoin && B.AutoRejoin);
        Click();
        Check("and off", !A.AutoRejoin && !B.AutoRejoin);

        Class.GetField("ShowingHidden", Any).SetValue(Page, true);
        Open(A);
        Check("the Hidden tab lists its own", Named() == "Secret__one");
    }
}
