using log4net;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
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
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

/// <summary>Checks for Notifier and everything that sends a notification. See run-tests.ps1.</summary>
internal static partial class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;
    private static bool Icon = true, Front, Taskbar = true;
    private static int Tries;
    private static readonly List<string> Shown = new List<string>(); // "title: text"
    private static Account A, B, C, Hidden;

    [STAThread]
    private static int Main(string[] Args)
    {
        if (Args[0] == "-window") return new Application().Run(new Window { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Width = 200, Height = 100, ShowActivated = false }); // a stand-in, see AutoClose

        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        Environment.SetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH", "flaky"); // Account Control's launches: the first for each account fails, later ones work

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Args.Contains("-show"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(bool Show)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMNotifyTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        BasicConfigurator.Configure(LogManager.GetRepository(App));
        LogManager.GetRepository(App).Threshold = log4net.Core.Level.Off;

        try
        {
            AccountManager.LoadSettings();
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; // its dispatcher is the interface thread here

            A = new Account { Username = "Alpha_real", RobloxId = 1, Alias = "Al" };
            B = new Account { Username = "Bravo_real", RobloxId = 2 };
            C = new Account { Username = "Charlie_real", RobloxId = 3 };
            Hidden = new Account { Username = "Secret_real", RobloxId = 4, Alias = "Sec", Hidden = true };
            AccountManager.ListedAccounts = new List<Account> { A, B, C, Hidden };

            Check("on by default", AccountManager.General.Get("Notifications") == "true");
            Check("without the icon it is off", !(bool)N.GetProperty("On", Any).GetValue(null));

            if (Show) Real();

            N.GetField("HasIcon", Any).SetValue(null, (Func<bool>)(() => Icon));
            N.GetField("Looking", Any).SetValue(null, (Func<bool>)(() => Front));
            N.GetField("Put", Any).SetValue(null, (Func<string, string, bool>)((Title, Text) => { Tries++; if (Taskbar) Shown.Add(Title + ": " + Text); return Taskbar; }));

            When();
            Spacing();
            Names();
            Launches();
            Rejoins();
            Watcher();
            WatcherLook();
            WatcherRules();
            Relaunches();
            RelaunchLoop();
            RelaunchWho();
            AutoClose();
            Scheduled();
            Overlapping();
            Box();
            Update();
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

    private static Type N => App.GetType("RBX_Alt_Manager.UI.Notifier", true);
    private static Type T(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static object Call(Type Class, string Method, params object[] Args) => Class.GetMethod(Method, Any).Invoke(null, Args);
    private static void Set(Type Class, string Name, object Value) => Class.GetField(Name, Any).SetValue(null, Value);
    private static void Show(string Text, string Kind = null) => Call(N, "Show", "T", (Func<string>)(() => Text), Kind);
    private static void Option(string Key, bool On) => AccountManager.General.Set(Key, On ? "true" : "false");
    private static IDictionary Recent => (IDictionary)N.GetField("Recent", Any).GetValue(null);

    /// <summary>Lets the interface thread work until something is so, or for a while.</summary>
    private static bool Pump(int Ms, Func<bool> Until = null)
    {
        Stopwatch Time = Stopwatch.StartNew();

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true)
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }

        return Until?.Invoke() != false;
    }

    /// <summary>What was shown since the last time. Kinds start over.</summary>
    private static string Taken(int Ms = 60)
    {
        Pump(Ms);
        string All = string.Join(" | ", Shown).Replace("\n", " / ");
        Shown.Clear();
        foreach (object Each in Recent.Values) ((DispatcherTimer)Each.GetType().GetField("Timer").GetValue(Each)).Stop();
        Recent.Clear();
        return All;
    }

    private static void When()
    {
        Show("x"); Check("shown", Taken() == "T: x");
        Task.Run(() => Show("x")).Wait(); Check("from another thread", Taken() == "T: x");

        Front = true; Show("x", "k"); Check("not while the app is in front, and nothing is kept", Taken() == "" && Recent.Count == 0); Front = false;
        Icon = false; Show("x", "k"); Check("not without the icon", Taken() == "" && Recent.Count == 0); Icon = true;
        Option("Notifications", false); Show("x", "k"); Check("not when off", Taken() == "" && Recent.Count == 0); Option("Notifications", true);

        Show("x"); Option("Notifications", false); Check("turned off just before it was due", Taken() == ""); Option("Notifications", true);
        AccountManager.General.Set("Notifications", "maybe"); Show("x"); Check("a setting that can't be read is off", Taken() == ""); Option("Notifications", true);

        // A message box about the same thing opens first; if it is in front, it is enough
        Show("x"); Dispatcher.CurrentDispatcher.BeginInvoke(() => Front = true);
        Check("not when a box about it opened in front", Taken() == ""); Front = false;

        Check("no window of this program is in front now", !(bool)Call(N, "InFront"));
    }

    private static void Spacing()
    {
        Set(N, "Gap", TimeSpan.FromMilliseconds(250));

        Show("1", "k"); Show("2", "k"); Show("3", "k"); Show("4", "k"); Show("other", "k2"); Show("bad"); Show("bad");
        Pump(80);
        Check("the first at once, the same kind waits, others and failures do not", string.Join(",", Shown) == "T: 1,T: other,T: bad,T: bad");
        Shown.Clear();
        Pump(600, () => Shown.Count > 0);
        Check("then the newest, with how many more", string.Join(",", Shown) == "T: 4\n+2 more like this");
        Shown.Clear();
        Show("5", "k"); Pump(60);
        Check("the space starts over after that one", Shown.Count == 0);
        Pump(600, () => Shown.Count > 0);
        Check("one held back: no count", string.Join(",", Shown) == "T: 5");
        Pump(700, () => Recent.Count == 0);
        Check("nothing is kept once it is quiet", Recent.Count == 0);
        Shown.Clear();
        Show("6", "k"); Check("and the next is at once", Taken() == "T: 6");

        Show("1", "k"); Show("2", "k"); Pump(60); Shown.Clear(); Front = true; Pump(600, () => Recent.Count == 0);
        Check("held back, then the app was opened: dropped", Shown.Count == 0 && Recent.Count == 0); Front = false;
        Show("1", "k"); Show("2", "k"); Pump(60); Shown.Clear(); Option("Notifications", false); Pump(600, () => Recent.Count == 0);
        Check("held back, then turned off: dropped, no timer left", Shown.Count == 0 && Recent.Count == 0); Option("Notifications", true);

        Taskbar = false; Tries = 0; Show("bad 1"); Show("bad 2"); Show("7", "k"); Pump(100); Check("Explorer hangs: it is tried once, each try can take seconds", Tries == 2);
        Pump(500); Check("Explorer hangs or restarts: nothing is lost", Shown.Count == 0 && Recent.Count == 2);
        Taskbar = true; Pump(600, () => Shown.Count == 2);
        Check("and it comes once the taskbar is back: " + string.Join(",", Shown), string.Join(",", Shown.OrderBy(Each => Each)) == "T: 7,T: bad 2\n+1 more problems"); Pump(1000, () => Recent.Count == 0);
        Check("nothing is kept then", Recent.Count == 0 && Shown.Count == 2); Shown.Clear();
        Taskbar = false; Show("8", "k"); Pump(60); Option("Notifications", false); Pump(600, () => Recent.Count == 0);
        Check("turned off while the taskbar is away: dropped", Recent.Count == 0); Option("Notifications", true); Taskbar = true;

        Show("1", "k"); Show("2", "k"); Pump(60); Shown.Clear(); Icon = false; Pump(600, () => Recent.Count == 0);
        Check("held back, then the icon was switched off: dropped", Shown.Count == 0 && Recent.Count == 0); Icon = true;
        FieldInfo Closing = App.GetType("RBX_Alt_Manager.Program", true).GetField("Closed", Any);
        Show("1", "k"); Show("2", "k"); Pump(60); Shown.Clear(); Closing.SetValue(null, true); Pump(600, () => Recent.Count == 0);
        Check("held back, then the app is closing: dropped", Shown.Count == 0 && Recent.Count == 0); Closing.SetValue(null, false);

        for (int i = 0; i < 1000; i++) Show("many", "k");
        Pump(100); Check("a thousand at once: one entry", Recent.Count == 1);
        Check("counted: ", Taken(400).EndsWith("+998 more like this"));

        for (int i = 1; i <= 12; i++) Show("bad " + i);
        Pump(100); Check("many failures together: five at once, the rest wait", Shown.Count == 5 && Shown[4] == "T: bad 5" && Recent.Count == 1);
        Shown.Clear(); Pump(600, () => Shown.Count > 0);
        Check("then the newest, with how many more", string.Join(",", Shown) == "T: bad 12\n+6 more problems");
        Shown.Clear(); Show("bad 13"); Pump(60); Check("a flood that goes on stays spaced out", Shown.Count == 0);
        Pump(1000, () => Recent.Count == 0); Check("until it is quiet: nothing kept, and the next is at once", string.Join(",", Shown) == "T: bad 13" && Recent.Count == 0);
        Shown.Clear(); Show("bad 14"); Check("at once again", Taken() == "T: bad 14");

        Set(N, "Gap", TimeSpan.FromSeconds(30));
    }

    private static string NameOf(Account Who) => (string)Call(N, "NameOf", Who);
    private static string NamesOf(params Account[] Who) => (string)Call(N, "NamesOf", (object)Who);

    private static void Names()
    {
        Check("a name", NameOf(B) == "Bravo_real" && NameOf(null) == "An account");
        Check("not one on the Hidden tab", NameOf(Hidden) == "An account");
        Check("several", NamesOf(A, B) == "Alpha_real, Bravo_real" && NamesOf(A, B, C, A, B) == "Alpha_real, Bravo_real, Charlie_real and 2 more");
        Check("hidden ones are only counted", NamesOf(Hidden, A) == "Alpha_real and 1 more" && NamesOf(Hidden) == "1 account" && NamesOf(Hidden, Hidden) == "2 accounts");

        Option("HideUsernames", true);
        Check("usernames hidden: alias or mask", NameOf(A) == "Al" && NameOf(B) == "Br****" && NamesOf(A, B, Hidden) == "Al, Br**** and 1 more");
        Option("HideUsernames", false);
    }

    private static AccountManager Manager;

    /// <summary>The real launch. None of the accounts is signed in, so each fails before anything is asked or started.</summary>
    private static string Launch(Account[] Who, bool Scheduled = false, bool Remote = false, Func<string> Stop = null, DateTime? Asked = null)
    {
        Task Done = Task.Run(() => (Task)typeof(AccountManager).GetMethod("RunLaunch", Any).Invoke(Manager, new object[] { Who.ToList(), 100L, "VIP-SECRET-CODE", false, true, false, "Game", Asked ?? DateTime.UtcNow, Scheduled || Stop != null ? new List<Account>() : null, Remote, Stop }));
        Pump(15000, () => Done.IsCompleted);
        Done.GetAwaiter().GetResult();
        return Taken();
    }

    private static void Launches()
    {
        Manager = (AccountManager)RuntimeHelpers.GetUninitializedObject(typeof(AccountManager));
        typeof(AccountManager).GetField("LaunchLock", Any).SetValue(Manager, new object());

        string Said = Launch(new[] { A, B });
        Check("a launch that failed: " + Said, Said == "Launch failed: 0 of 2 accounts were started. / Not started: Alpha_real, Bravo_real. / Open the app to see why.");
        Said = Launch(new[] { A }, Scheduled: true);
        Check("a schedule's: " + Said, Said == "Scheduled launch failed: Alpha_real could not be started. / Open the app to see why.");
        Said = Launch(new[] { Hidden }, Remote: true);
        Check("a phone's, hidden account: " + Said, Said == "Launch from your phone failed: An account could not be started. / Open the app to see why.");
        Said = Launch(new[] { Hidden, B });
        Check("one of them hidden: " + Said, Said.Contains("Not started: Bravo_real and 1 more.") && !Said.Contains("Sec"));
        Option("HideUsernames", true);
        Said = Launch(new[] { A, B, Hidden });
        Check("usernames hidden: " + Said, !Said.Contains("real") && !Said.Contains("Sec") && Said.Contains("Al, Br**** and 1 more"));
        Option("HideUsernames", false);
        Check("a rejoin's launch says nothing here", Launch(new[] { A }, Stop: () => null) == "");

        Front = true; Check("nothing while the app is in front", Launch(new[] { A, B }) == ""); Front = false;

        Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow.AddSeconds(5)); Set(typeof(AccountManager), "halted", true);
        Check("the panic stop: nothing", Launch(new[] { A, B }) == "" && Launch(new[] { A }, Scheduled: true) == "");
        Set(typeof(AccountManager), "halted", false); Set(typeof(AccountManager), "PanicAt", DateTime.MinValue);
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow.AddSeconds(5));
        Check("Close all Roblox: nothing", Launch(new[] { A, B }, Asked: DateTime.UtcNow) == "");
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.MinValue);

        string Over(Account[] Who, Account[] Not, bool Scheduled = false, bool Remote = false)
        {
            Call(typeof(AccountManager), "NotifyOutcome", Who.ToList(), Not.ToList(), Who.Length - Not.Length, Not.Length > 0, Scheduled, Remote);
            return Taken();
        }

        Check("one account the user launched and that started: nothing", Over(new[] { A }, new Account[0]) == "");
        Check("several", Over(new[] { A, B }, new Account[0]) == "Launch finished: All 2 accounts were started.");
        Check("a schedule's one", Over(new[] { A }, new Account[0], Scheduled: true) == "Scheduled launch finished: Alpha_real was started.");
        Check("a phone's one, hidden", Over(new[] { Hidden }, new Account[0], Remote: true) == "Launch from your phone finished: An account was started.");
        Check("some failed", Over(new[] { A, B, C }, new[] { C }) == "Launch finished with problems: 2 of 3 accounts were started. / Not started: Charlie_real. / Open the app to see why.");
    }

    private static Type R => T("AutoRejoin");

    private static void Rejoins()
    {
        A.SignInCookie = "x"; A.AutoRejoin = true; Hidden.SignInCookie = "x"; Hidden.AutoRejoin = true;

        bool? Answer = true;
        FieldInfo Start = R.GetField("StartNow", Any);
        Type Join = T("PerformanceManager").GetNestedType("JoinInfo", Any);
        Answers = () => Answer;
        Start.SetValue(null, typeof(Runner).GetMethod(nameof(Take), Any).MakeGenericMethod(Join).CreateDelegate(Start.FieldType));
        Set(R, "Wait", TimeSpan.FromMilliseconds(100));
        Set(R, "WhereIs", (Func<Account, Task<UserWhereabouts>>)(_ => Task.FromResult<UserWhereabouts>(null)));
        Set(R, "CanJoin", (Func<long, string, Account, Task<bool?>>)((_, _, _) => Task.FromResult<bool?>(true)));
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(() => Task.FromResult(true)));
        ICollection<long> Waiting = (ICollection<long>)R.GetField("Waiting", Any).GetValue(null);

        string Crash(Account Who)
        {
            Call(R, "Crashed", Who, 0xC0000005u, DateTime.UtcNow);
            Pump(8000, () => Waiting.Count == 0);
            return Taken();
        }

        string Said = Crash(A);
        Check("nowhere to go back to: " + Said, Said.StartsWith("Not rejoined: Alpha_real crashed (0xC0000005), not rejoined: it was not launched"));

        foreach (long User in new[] { 1L, 4L })
        {
            object Made = Activator.CreateInstance(Join, true);
            Join.GetField("Place", Any).SetValue(Made, 100L); Join.GetField("JobID", Any).SetValue(Made, "VIP-SECRET-CODE"); Join.GetField("JoinVIP", Any).SetValue(Made, true);
            ((IDictionary)T("PerformanceManager").GetField("LastJoins", Any).GetValue(null))[User] = Made;
        }

        Said = Crash(A);
        Check("rejoining is told, that it worked is not: " + Said, Said == "Rejoining: Alpha_real crashed (0xC0000005), rejoining in 0.1 seconds.");
        Said = Crash(Hidden);
        Check("a hidden account: " + Said, Said == "Rejoining: An account crashed (0xC0000005), rejoining in 0.1 seconds.");

        Answer = false;
        LaunchProgress Card = AccountManager.Progress;
        object Owner = new object();
        typeof(LaunchProgress).GetMethod("Begin", Any).Invoke(Card, new object[] { Owner, "x", 1, null });
        typeof(LaunchProgress).GetMethod("End", Any).Invoke(Card, new object[] { Owner, "Stopped", "", "", false, null });
        Said = Crash(A);
        Check("cancelled on the card: no failure is told: " + Said, Said.StartsWith("Rejoining: ") && !Said.Contains("|"));
        typeof(LaunchProgress).GetMethod("Begin", Any).Invoke(Card, new object[] { Owner, "x", 1, null });
        typeof(LaunchProgress).GetMethod("End", Any).Invoke(Card, new object[] { Owner, "x", "Alpha_real: bad", "", false, null });
        Said = Crash(A);
        Check("it failed: " + Said, Said.EndsWith(" | Not rejoined: Alpha_real could not be rejoined."));
        Answer = true;
        Set(R, "CanJoin", (Func<long, string, Account, Task<bool?>>)((_, _, _) => throw new InvalidOperationException("x")));
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(() => throw new InvalidOperationException("x")));
        Said = Crash(A);
        Check("something went wrong on the way: told, as it was said to be rejoining: " + Said, Said.EndsWith(" | Not rejoined: Alpha_real could not be rejoined."));
        Set(R, "CanJoin", (Func<long, string, Account, Task<bool?>>)((_, _, _) => Task.FromResult<bool?>(true)));
        Set(R, "RobloxAnswers", (Func<Task<bool>>)(() => Task.FromResult(true)));

        Crash(A); Crash(A);
        Said = Crash(A);
        Check("the limit: " + Said, Said == "Not rejoined: Alpha_real crashed (0xC0000005) again, left closed: it was already rejoined 3 times in 15 minutes.");
        ((IDictionary)R.GetField("Done", Any).GetValue(null)).Clear();

        Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow); Set(typeof(AccountManager), "halted", true);
        Check("the panic stop: nothing", Crash(A) == "");
        Set(typeof(AccountManager), "halted", false); Set(typeof(AccountManager), "PanicAt", DateTime.MinValue);
        A.StartedOrClosedAt = DateTime.UtcNow;
        Check("closed or restarted by the app: nothing", Crash(A) == "");
        A.StartedOrClosedAt = default;
        A.AutoRejoin = false;
        Check("not ticked: nothing", Crash(A) == "");
        A.AutoRejoin = true;

        Check("the Watcher closed one that rejoins: told there", (bool)Call(R, "LostGame", A) && Pump(8000, () => Waiting.Count == 0) && Taken().StartsWith("Rejoining: Alpha_real lost its game and was closed by the Watcher"));
        A.StartedOrClosedAt = DateTime.UtcNow;
        Check("one that does not: told by the Watcher itself", !(bool)Call(R, "LostGame", A) && !(bool)Call(R, "LostGame", (object)null) && Taken() == "");
        A.StartedOrClosedAt = default;
    }

    private static Func<bool?> Answers;
    private static Task<bool?> Take<TJoin>(Account Owner, TJoin Join, DateTime EndedAt, Func<string> Stop) => Task.FromResult(Answers());

    private static void Watcher()
    {
        using Process Stand = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause & rem -b 990000000001") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });

        try
        {
            string Closed(bool Notify = true)
            {
                Action<bool> Tell = (Action<bool>)Call(T("ClientAlerts"), "PrepareClosed", Stand.Id, "Low Memory (1 < 200)");
                Tell?.Invoke(Notify);
                return Tell == null ? "off" : Taken();
            }

            A.TrackerId = "990000000001";
            string Said = Closed();
            Check("the Watcher closed one: " + Said, Said == "Closed by the Roblox Watcher: Alpha_real: Low Memory (1 < 200)");
            Check("not when the rejoin tells it", Closed(false) == "");
            A.Hidden = true; Said = Closed(); A.Hidden = false;
            Check("a hidden account: " + Said, Said == "Closed by the Roblox Watcher: An account: Low Memory (1 < 200)");
            A.TrackerId = "990000000009";
            Said = Closed();
            Check("nobody's: " + Said, Said == "Closed by the Roblox Watcher: A Roblox client: Low Memory (1 < 200)");
            Option("Notifications", false);
            Check("off, and no Discord alert: nothing is looked up", Closed() == "off");
            Option("Notifications", true);

            Call(T("ClientAlerts"), "ClosedByManager", A, "is being restarted: it used too much memory");
            Check("Performance Mode's restart and a schedule's closing: nothing", Taken() == "");
        }
        finally { Stand.Kill(true); }
    }

    private static void Relaunches()
    {
        ControlledAccount Target = new ControlledAccount(B);

        string Told(bool Started, DateTime? Asked = null)
        {
            Call(typeof(HiveServer), "TellRelaunched", Target, Started, "stopped answering", Asked ?? DateTime.UtcNow);
            return Taken();
        }

        Check("relaunched", Told(true) == "Account Control: Bravo_real stopped answering and was launched again.");
        Check("again without having been in a game: told once", Told(true) == "");
        Check("it could not be", Told(false) == "Account Control: Bravo_real stopped answering and could not be launched again.");
        Check("told once too", Told(false) == "");
        Target.RelaunchTold = null;
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow);
        Check("stopped by Close all Roblox: nothing, and not remembered", Told(false, DateTime.UtcNow.AddSeconds(-1)) == "" && Target.RelaunchTold == null);
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.MinValue);
        Front = true;
        Check("not shown while the app is in front", Told(false) == ""); Front = false;
        Check("so it is told once the user is not looking", Told(false).Contains("could not be"));
        Target.RelaunchTold = null; Option("Notifications", false);
        Check("nor counted as told while they are off", Told(false) == ""); Option("Notifications", true);
        Check("on again", Told(false).Contains("could not be"));
        Check("not saved", !Newtonsoft.Json.JsonConvert.SerializeObject(Target).Contains("RelaunchTold"));
    }

    /// <summary>
    /// A real look of the Watcher at a stand-in named like Roblox, with both of its rules broken. It would close real ones too, so it is left out while one is open.
    /// </summary>
    private static void WatcherLook()
    {
        if (Process.GetProcessesByName("RobloxPlayerBeta").Length > 0) { Console.WriteLine("SKIPPED: a look of the Watcher (Roblox is open)"); return; }

        Type Look = T("ClientWatcher"), Background = T("RobloxBackground"), Adopted = Background.GetNestedType("Adoption", Any);
        string Exe = Path.Combine(Environment.CurrentDirectory, "RobloxPlayerBeta.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Exe);

        foreach (bool Discord in new[] { false, true })
        {
            using Process Stand = Process.Start(new ProcessStartInfo(Exe, "/c pause & rem -t x -j x -b 990000000001") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });

            try
            {
                A.TrackerId = "990000000001";

                object Playing = Activator.CreateInstance(Adopted, true); // as if it had been playing for a minute
                void Put(string Name, object Value) => Adopted.GetField(Name).SetValue(Playing, Value);
                Put("Process", Process.GetProcessById(Stand.Id)); Put("Tracker", A.TrackerId); Put("AccountId", 1L); Put("At", DateTime.Now.AddMinutes(-1)); Put("NextWindowCheck", DateTime.MaxValue);
                ((IDictionary)Background.GetField("Adoptions", Any).GetValue(null))[Stand.Id] = Playing;

                if (Discord) { Set(T("ClientAlerts"), "Target", new Uri("https://discord.com/x")); Set(T("ClientAlerts"), "OnClosed", true); Set(T("ClientAlerts"), "Sending", true); } // "sending": they only pile up
                Set(Look, "CloseIfMemoryLow", true); Set(Look, "LeastMemoryMB", 100000); Set(Look, "CloseIfWindowTitle", true);
                Set(T("RobloxClients"), "CheckedAt", long.MinValue / 2); // list again now
                Call(Look, "LookAtAll");
                Pump(60);

                int Held = Recent.Values.Cast<object>().Sum(Each => (int)Each.GetType().GetField("Held").GetValue(Each));
                string Said = Taken();
                Check($"low on memory and a wrong title: closed and told once ({Held} more): {Said}", Stand.WaitForExit(2000) && Held == 0 && Said.StartsWith("Closed by the Roblox Watcher: Alpha_real: Low Memory (") && !Said.Contains(" | "));

                if (!Discord) continue;

                var Sent = (Queue<(string Line, byte[] Picture, bool Script)>)T("ClientAlerts").GetField("Waiting", Any).GetValue(null);
                Check("Discord is told the same, once: " + string.Join(" | ", Sent.Select(Each => Each.Line)), Sent.Count == 1 && Sent.Peek().Line.Contains("Low Memory"));
                Sent.Clear();
            }
            finally
            {
                Set(Look, "CloseIfMemoryLow", false); Set(Look, "CloseIfWindowTitle", false);
                Set(T("ClientAlerts"), "OnClosed", false); Set(T("ClientAlerts"), "Target", null); Set(T("ClientAlerts"), "Sending", false);
                if (!Stand.HasExited) Stand.Kill(true);
                Stand.WaitForExit(2000);
            }
        }
    }

    /// <summary>Auto Relaunch's own loop, with launches that only pretend.</summary>
    private static void RelaunchLoop()
    {
        Type S = typeof(HiveServer);
        List<ControlledAccount> List = (List<ControlledAccount>)S.GetField("Accounts", Any).GetValue(null);
        ControlledAccount Target = new ControlledAccount(C) { AutoRelaunch = true, RelaunchPlace = 5 }, Fine = new ControlledAccount(B) { AutoRelaunch = true };
        PropertyInfo Running = S.GetProperty("Running", Any);

        AccountManager.AccountControl.Set("InternetCheck", "false"); AccountManager.AccountControl.Set("UsePresence", "false");
        List.Clear(); List.Add(Fine); List.Add(Target);
        Running.SetValue(null, true);

        string Tick(bool Silent = true)
        {
            Fine.LastSign = DateTime.Now;
            Target.LastSign = Silent ? DateTime.Now.AddDays(-1) : DateTime.Now;
            Call(S, "RelaunchTick");
            Pump(5000, () => (int)S.GetField("RelaunchBusy", Any).GetValue(null) == 0);
            return Taken();
        }

        try
        {
            Check("it still answers: nothing", Tick(false) == "");
            string Said = Tick();
            Check("the loop, a launch that fails: " + Said, Said == "Account Control: Charlie_real stopped answering and could not be launched again.");
            Said = Tick();
            Check("the loop, one that works: " + Said, Said == "Account Control: Charlie_real stopped answering and was launched again.");
            Check("the loop, the same again: nothing", Tick() == "");
            Target.RelaunchTold = null; // as when it connects
            Check("after it was in a game: told again", Tick().EndsWith("was launched again."));
        }
        finally { Running.SetValue(null, false); List.Clear(); }
    }

    private sealed class Whereabouts : HttpMessageHandler
    {
        public string Says; // null: Roblox does not answer
        public int Asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Stopping)
        {
            Asked++;

            return Task.FromResult(new HttpResponseMessage(Says == null ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) { Content = new StringContent(Says ?? "") });
        }
    }

    /// <summary>Which account Auto Relaunch launches, and above all which not: a second launch takes an account out of its game.</summary>
    private static void RelaunchWho()
    {
        Type S = typeof(HiveServer);
        List<ControlledAccount> List = (List<ControlledAccount>)S.GetField("Accounts", Any).GetValue(null);
        ControlledAccount One = new ControlledAccount(B) { AutoRelaunch = true, RelaunchPlace = 5 }, Two = new ControlledAccount(C) { AutoRelaunch = true, RelaunchPlace = 5 };
        PropertyInfo Running = S.GetProperty("Running", Any);
        DateTime Long = DateTime.Now.AddDays(-1);

        void Fresh() // both have been away for a day
        {
            Set(S, "Anew", DateTime.MinValue);

            foreach (ControlledAccount Each in List)
            {
                Each.LastSign = Long; Each.LastRelaunch = DateTime.MinValue; Each.ScriptRelaunchDelay = null; Each.RelaunchPlace = 5; Each.RelaunchTold = null; foreach ((string Name, object To) in new (string, object)[] { ("AskAgainAt", 0L), ("PlaceMissed", false) }) typeof(ControlledAccount).GetField(Name, Any | BindingFlags.Instance).SetValue(Each, To);
                Each.Listing.StartedOrClosedAt = Each.Listing.LaunchedByUserAt = DateTime.MinValue; Each.Listing.Presence = null;
                typeof(ControlledAccount).GetField("_IsOnline", Any).SetValue(Each, false);
            }
        }

        string Tick() // who was launched
        {
            DateTime[] Before = List.Select(Each => Each.LastRelaunch).ToArray();
            Call(S, "RelaunchTick");
            Pump(5000, () => (int)S.GetField("RelaunchBusy", Any).GetValue(null) == 0);
            Taken();
            return string.Join(",", List.Where((Each, i) => Each.LastRelaunch != Before[i]).Select(Each => Each.Username.Split('_')[0]));
        }

        void Online(ControlledAccount Who, double Silent) { typeof(ControlledAccount).GetField("_IsOnline", Any).SetValue(Who, true); Who.LastSign = DateTime.Now.AddSeconds(-Silent); }

        List.Clear(); List.Add(One); List.Add(Two);
        Running.SetValue(null, true);

        try
        {
            Fresh();
            Check("one at a time", Tick() == "Bravo");
            Check("then the next", Tick() == "Charlie");
            Check("and both have time to load", Tick() == "" && One.LastSign > DateTime.Now.AddSeconds(-10));

            One.LastSign = Two.LastSign = Long;
            Two.LastRelaunch = DateTime.Now.AddHours(-1);
            Check("the one that was launched the longest ago comes first", Tick() == "Charlie");

            Fresh(); B.StartedOrClosedAt = DateTime.UtcNow.AddSeconds(-20);
            Check("not one that was launched otherwise a moment ago", Tick() == "Charlie" && Tick() == "");
            B.StartedOrClosedAt = DateTime.UtcNow.AddMinutes(-5);
            Check("but once it had the time to load", Tick() == "Bravo");

            Fresh(); C.LaunchedByUserAt = DateTime.UtcNow.AddSeconds(-20);
            Check("nor one that the user has just asked for", Tick() == "Bravo" && Tick() == "");

            Fresh(); One.ScriptRelaunchDelay = Two.ScriptRelaunchDelay = 1; Online(One, 3); Online(Two, 3);
            Check("a late ping is no silence, however short the delay a script asked for", Tick() == "");
            Online(One, 20);
            Check("one that stays silent is", Tick() == "Bravo");

            Fresh(); One.ScriptRelaunchDelay = Two.ScriptRelaunchDelay = 1; One.LastSign = Two.LastSign = DateTime.Now.AddSeconds(-20);
            Set(S, "Anew", DateTime.Now.AddSeconds(-20));
            Check("one that was not heard since Account Control started may still connect", Tick() == "");
            Set(S, "Anew", DateTime.Now.AddSeconds(-25));
            Check("one that went away since is launched after its delay", Tick() == "Bravo");

            Fresh(); One.RelaunchPlace = Two.RelaunchPlace = 0;
            Check("without a place there is nowhere to go", Tick() == "" && One.RelaunchTold == null);

            Fresh(); typeof(ControlledAccount).GetField("Launching", Any).SetValue(One, true); typeof(ControlledAccount).GetField("Launching", Any).SetValue(Two, true);
            Check("not while something else launches it", Tick() == "");
            typeof(ControlledAccount).GetField("Launching", Any).SetValue(One, false); typeof(ControlledAccount).GetField("Launching", Any).SetValue(Two, false);

            Fresh(); Set(S, "Ahead", (double)S.GetField("Ahead", Any).GetValue(null) - 240); One.LastRelaunch = DateTime.Now.AddHours(1);
            Tick(); // launching one would set its last ping to now
            Check("the PC slept: they start anew", new[] { One, Two }.All(Each => Each.LastSign > DateTime.Now.AddSeconds(-30) && Each.LastSign < DateTime.Now.AddSeconds(-15)) && One.LastRelaunch <= DateTime.Now);

            // By what Roblox says
            if (!Tools.IsOnline()) { Console.WriteLine("SKIPPED: relaunching by presence (Windows says it is offline)"); return; }

            RestSharp.RestClient Before = RBX_Alt_Manager.Classes.Whereabouts.Client;
            Whereabouts Roblox = new Whereabouts();
            RBX_Alt_Manager.Classes.Whereabouts.Client = new RestSharp.RestClient(new HttpClient(Roblox), new RestSharp.RestClientOptions("https://presence.roblox.com/"));
            AccountManager.AccountControl.Set("UsePresence", "true");
            string Says(int OfB, int OfC) => $"{{\"userPresences\":[{{\"userId\":2,\"userPresenceType\":{OfB}}},{{\"userId\":3,\"userPresenceType\":{OfC}}}]}}";

            try
            {
                Fresh(); Roblox.Says = Says(2, 0);
                Check("by presence: only the one that is in no game", Tick() == "Charlie" && B.Presence?.Doing == UserActivity.InGame && Roblox.Asked == 1);
                Check("one that is in its game is not asked about at every tick", Tick() == "" && Roblox.Asked == 1);
                Check("which has time to load", Tick() == "");

                Fresh(); B.Presence = C.Presence = new UserWhereabouts { Doing = UserActivity.Offline };
                Roblox.Says = null;
                Check("Roblox does not answer: what it said before does not count", Tick() == "");
                Roblox.Says = "{\"userPresences\":[{\"userId\":3,\"userPresenceType\":1}]}";
                Check("nor for the one it leaves out", Tick() == "Charlie" && Tick() == "");

                Fresh(); Roblox.Says = Says(0, 0); Roblox.Asked = 0; Online(One, 1); Online(Two, 1);
                Check("one whose script answers is in its game, whatever Roblox says, and it is not even asked", Tick() == "" && Roblox.Asked == 0);
            }
            finally { AccountManager.AccountControl.Set("UsePresence", "false"); RBX_Alt_Manager.Classes.Whereabouts.Client = Before; }
        }
        finally { Running.SetValue(null, false); Fresh(); List.Clear(); }
    }

    /// <summary>Auto close, with programs of this test in place of Roblox: it is handed those, and never looks for others.</summary>
    private static void AutoClose()
    {
        Type Background = T("RobloxBackground"), Adopted = Background.GetNestedType("Adoption", Any);
        IDictionary Adoptions = (IDictionary)Background.GetField("Adoptions", Any).GetValue(null);
        List<Process> Stands = new List<Process>();

        Process Stand(bool Window)
        {
            Process Made = Process.Start(new ProcessStartInfo(Window ? Environment.ProcessPath : Path.Combine(Environment.SystemDirectory, "cmd.exe"), Window ? "-window" : "/c pause") { CreateNoWindow = true, RedirectStandardInput = !Window, RedirectStandardOutput = !Window, UseShellExecute = false });
            Stands.Add(Made);
            return Made;
        }

        void Age(Process Of, int Minutes)
        {
            object Playing = Activator.CreateInstance(Adopted, true);
            void Put(string Name, object Value) => Adopted.GetField(Name).SetValue(Playing, Value);
            Put("Process", Process.GetProcessById(Of.Id)); Put("Tracker", "990000000009"); Put("AccountId", 9L); Put("At", DateTime.Now.AddMinutes(-Minutes)); Put("NextWindowCheck", DateTime.MaxValue);
            Adoptions[Of.Id] = Playing;
        }

        void Close(params Process[] Open) => Call(typeof(HiveServer), "CloseSome", Open.ToList());
        void Option(string Key, int Value) => AccountManager.AccountControl.Set(Key, Value.ToString());

        try
        {
            Option("AutoCloseType", 0); Option("AutoCloseInterval", 5); Option("MaxInstances", 1);
            Process Young = Stand(false), Old = Stand(false);
            Age(Old, 6); Age(Young, 4);
            Close(Young, Old);
            Check("auto close: the one that is older than the interval, and only that", Old.WaitForExit(3000) && !Young.WaitForExit(300));

            Option("AutoCloseType", 1);
            Close(Young);
            Check("auto close: all at once", Young.WaitForExit(3000));

            Option("AutoCloseType", 0); Option("AutoCloseInterval", 60);
            Process First = Stand(true), Second = Stand(true), Third = Stand(true), Bare = Stand(false);
            bool Up = Pump(20000, () => new[] { First, Second, Third }.All(Each => { Each.Refresh(); return Each.MainWindowHandle != IntPtr.Zero; }));
            Check("the stand-ins have their windows", Up);
            Age(First, 30); Age(Second, 10); Age(Third, 20);
            Option("MaxInstances", 2);
            Close(Third, First, Second, Bare);
            Check("more than there may be: the newest goes, and what has no window is not counted", Second.WaitForExit(3000) && !First.HasExited && !Third.HasExited && !Bare.HasExited);
        }
        finally
        {
            foreach (Process Each in Stands) { Adoptions.Remove(Each.Id); if (!Each.HasExited) Each.Kill(true); Each.WaitForExit(3000); Each.Dispose(); }
            Option("AutoCloseInterval", 20); Option("MaxInstances", 25);
        }
    }

    /// <summary>A schedule that is due, through its real path; only the launching itself pretends, or is the real one that fails.</summary>
    private static void Scheduled()
    {
        PresetSchedule When = new PresetSchedule { On = true, Minute = 60, Days = Enum.GetValues<DayOfWeek>().ToList() };
        LaunchPreset Preset = new LaunchPreset { Name = "Alpha_real's farm", Game = 5, Schedule = When, Accounts = { new PresetAccount { Id = 77 } } };
        LaunchPresets.Add(Preset);

        string Due(Action Meanwhile = null)
        {
            Task Done = Task.Run(() => (Task)Call(T("Schedules"), "Run", Preset, When));
            if (Meanwhile != null) { Thread.Sleep(200); Meanwhile(); }
            Check("the schedule ends", Pump(15000, () => Done.IsCompleted));
            return Taken();
        }

        string Said = Due();
        Check("a schedule without accounts, no preset name: " + Said, Said == "Scheduled launch failed: It did not start: none of its accounts are in the list any more.");

        Set(typeof(AccountManager), "PanicAt", DateTime.UtcNow); Set(typeof(AccountManager), "halted", true);
        Check("the panic stop: nothing", Due() == "");
        Set(typeof(AccountManager), "halted", false); Set(typeof(AccountManager), "PanicAt", DateTime.MinValue);

        PresetSchedule Kept = Preset.Schedule; Preset.Schedule = null;
        Check("turned off since: nothing", Due() == ""); Preset.Schedule = Kept;

        LaunchProgress Card = AccountManager.Progress; object Owner = new object();
        typeof(LaunchProgress).GetMethod("Begin", Any).Invoke(Card, new object[] { Owner, "x", 1, null });
        Said = Due(() => { Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.UtcNow.AddSeconds(1)); typeof(LaunchProgress).GetMethod("End", Any).Invoke(Card, new object[] { Owner, "x", "", "", true, null }); });
        Check("Close all Roblox while it waits for another launch: nothing: " + Said, Said == "");
        Set(typeof(AccountManager), "<ClosedAllAt>k__BackingField", DateTime.MinValue);

        // The real launch from here on; every account fails, as none is signed in
        FieldInfo One = typeof(AccountManager).GetFields(Any).Single(Each => Each.FieldType == typeof(AccountManager) && Each.IsStatic);
        object Before = One.GetValue(null); One.SetValue(null, Manager);
        Preset.Accounts.Clear(); Preset.Accounts.Add(new PresetAccount { Id = 2 }); Preset.Accounts.Add(new PresetAccount { Id = 4 });
        B.TrackerId = Hidden.TrackerId = null; Hidden.SignInCookie = null;

        try
        {
            Said = Due();
            Check("due, every account fails: told once: " + Said, Said == "Scheduled launch failed: 0 of 2 accounts were started. / Not started: Bravo_real and 1 more. / Open the app to see why.");
        }
        finally { One.SetValue(null, Before); LaunchPresets.Remove(Preset); }
    }

    /// <summary>Launches that get in each other's way: each one that ran to its end is told once, the others not at all.</summary>
    private static void Overlapping()
    {
        Task<bool> Begin(Account[] Who, bool Scheduled = false, bool Remote = false) =>
            Task.Run(() => (Task<bool>)typeof(AccountManager).GetMethod("RunLaunch", Any).Invoke(Manager, new object[] { Who.ToList(), 100L, "", false, false, false, "Game", DateTime.UtcNow, Scheduled ? new List<Account>() : null, Remote, null }));

        A.SignInCookie = null; // not signed in: it fails at once

        // A schedule's launch asks this thread for each name, so it stands still for as long as this does not let it go on
        Task<bool> First = Begin(new[] { A, B }, Scheduled: true); Thread.Sleep(150);
        Task<bool> Phone = Begin(new[] { C }, Remote: true); Phone.Wait(5000);
        Check("a phone's launch gives way to a running one", !Phone.Result);
        Task<bool> Second = Begin(new[] { B, C }); Second.Wait(5000);
        Pump(5000, () => First.IsCompleted);
        string Said = Taken();
        Check("a schedule's, replaced by one at the PC: only the last is told: " + Said, Said.StartsWith("Launch failed: 0 of 2") && !Said.Contains(" | "));

        First = Begin(new[] { A, B }, Scheduled: true); Thread.Sleep(150);
        Manager.StopLaunching();
        Pump(5000, () => First.IsCompleted);
        Check("Cancel: nothing", Taken() == "");

        First = Begin(new[] { A, B }); First.Wait(5000); Phone = Begin(new[] { C }, Remote: true); Phone.Wait(5000);
        Said = Taken();
        Check("one after the other: both: " + Said, Said.StartsWith("Launch failed: ") && Said.Contains(" | Launch from your phone failed: Charlie_real "));
    }

    /// <summary>One account that fails at the PC gets a message box. The notification only comes too when that box is not in front.</summary>
    private static void Box()
    {
        foreach (string Key in new[] { "Glyph", "SubtitleTextBlockStyle", "BodyTextBlockStyle" }) Application.Current.Resources[Key] = new Style(typeof(System.Windows.Controls.TextBlock));

        FieldInfo Looking = N.GetField("Looking", Any);
        object Before = Looking.GetValue(null);
        bool Seen = false, OnTop = true;

        Looking.SetValue(null, (Func<bool>)(() => OnTop && Application.Current.Dispatcher.CheckAccess() && Application.Current.Windows.Count > 0));

        DispatcherTimer Ok = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(60) };
        Ok.Tick += (s, e) => { foreach (Window Each in Application.Current.Windows.Cast<Window>().ToList()) { Seen = true; Each.Close(); } };
        Ok.Start();

        // This thread waits for work here as it does in the app, instead of looking every few milliseconds: what is queued first is done first
        string Alone()
        {
            DispatcherFrame Frame = new DispatcherFrame();
            _ = Task.Run(() => (Task)typeof(AccountManager).GetMethod("RunLaunch", Any).Invoke(Manager, new object[] { new List<Account> { C }, 100L, "", false, false, false, "Game", DateTime.UtcNow, null, false, null })).ContinueWith(_ => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            return Taken();
        }

        int Both = 0;

        for (int i = 0; i < 20; i++) { Seen = false; if (Alone() != "" || !Seen) Both++; }

        Check($"its box is in front: no notification as well ({Both} of 20 went wrong)", Both == 0);
        OnTop = false;
        Check("its box is behind other windows: the notification too, once", Alone() == "Launch failed: Charlie_real could not be started. / Open the app to see why.");

        // The app itself ends a launch when Roblox's hand-off is stuck
        Call(T("RobloxBackground"), "ReportStuck", C);
        string Said = Taken(400);
        Check("Roblox's hand-off is stuck, box behind other windows: told once: " + Said, Said.StartsWith("Launch stopped: ") && !Said.Contains(" | "));
        Call(T("RobloxBackground"), "ReportStuck", C); Check("the next account that crashes the same way: nothing", Taken(200) == "");
        Call(T("RobloxBackground"), "AllClosed"); OnTop = true; Call(T("RobloxBackground"), "ReportStuck", C); Check("its box is in front: no notification", Taken(400) == "");
        Call(T("RobloxBackground"), "AllClosed");

        Ok.Stop();
        Looking.SetValue(null, Before);
    }

    private static void Update()
    {
        FieldInfo Staged = typeof(Updater).GetField("Staged", Any);

        string Ready(string Version) { Staged.SetValue(null, new ReleaseInfo { Version = new Version(Version) }); Call(typeof(Updater), "SetReady"); return Taken(); }

        Check("an update", Ready("9.1.0") == "Update ready: Version 9.1.0 is ready. It installs when you exit the app.");
        Check("told once", Ready("9.1.0") == "");
        Check("a newer one is told", Ready("9.2.0").Contains("9.2.0"));
        Front = true; Check("ready while the user looks at the app: it asks to restart itself", Ready("9.3.0") == ""); Front = false;
        Check("so a later check says nothing, whatever was answered", Ready("9.3.0") == "");
        Staged.SetValue(null, null);
    }

    /// <summary>Windows itself: the icon is added, shows one, and says that it did.</summary>
    private static void Real()
    {
        Type Tray = App.GetType("RBX_Alt_Manager.UI.TrayIcon", true);
        List<int> Heard = new List<int>();

        Call(Tray, "Apply");

        try
        {
            HwndSource Source = (HwndSource)Tray.GetField("Source", Any).GetValue(Tray.GetField("Current", Any).GetValue(null));
            Source.AddHook((IntPtr Window, int Message, IntPtr W, IntPtr L, ref bool Handled) => { if (Message == 0x8042) Heard.Add((int)L & 0xFFFF); return IntPtr.Zero; });

            Check("the icon is there, so they are on", (bool)N.GetProperty("On", Any).GetValue(null));
            Call(N, "Show", "Notification test", (Func<string>)(() => "This is a check of the account manager. " + new string('x', 400)), null);
            Check("Windows says it showed it (0x402), also one that is too long; it said: " + string.Join(",", Heard.Select(Each => Each.ToString("X"))), Pump(10000, () => Heard.Contains(0x402)));
        }
        finally { Call(Tray, "Remove"); }
    }
}
