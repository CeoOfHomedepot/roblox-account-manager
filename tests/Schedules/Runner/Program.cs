using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Checks for Schedules. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;
    private static readonly List<string> Launched = new List<string>(), Closed = new List<string>();
    private static TaskCompletionSource Hold;
    private static string Fails;
    private static int Refuse;
    private static DateTime Now = new DateTime(2026, 6, 1, 12, 0, 0); // a Monday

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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMScheduleTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        BasicConfigurator.Configure(LogManager.GetRepository(App), new MemoryAppender());

        try
        {
            AccountManager.LoadSettings();
            AccountManager.AccountsList = new List<Account> { new Account { Username = "A", UserID = 1, SecurityToken = "x", BrowserTrackerID = "111" }, new Account { Username = "B", UserID = 2, SecurityToken = "x", BrowserTrackerID = "222" } };

            Times();
            Running();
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

    private static Type S => App.GetType("RBX_Alt_Manager.Classes.Schedules", true);
    private static object Call(string Method, params object[] Args) => S.GetMethods(Any).First(Each => Each.Name == Method && Each.GetParameters().Length == Args.Length).Invoke(null, Args);
    private static void Set(string Field, object Value) => S.GetField(Field, Any).SetValue(null, Value);
    private static object Get(string Field) => S.GetField(Field, Any).GetValue(null);
    private static PresetSchedule Daily(int Hour, int Minute = 0) => new PresetSchedule { On = true, Minute = Hour * 60 + Minute, Days = Enum.GetValues<DayOfWeek>().ToList() };

    private static void Times()
    {
        DateTime? Next(PresetSchedule When, DateTime At) => (DateTime?)Call("NextAt", When, At);

        Check("later today", Next(Daily(18), Now) == Now.Date.AddHours(18));
        Check("tomorrow once it has passed", Next(Daily(9), Now) == Now.Date.AddDays(1).AddHours(9));
        Check("at the minute itself: the next one", Next(Daily(12), Now) == Now.AddDays(1));
        PresetSchedule Mondays = Daily(9); Mondays.Days = new List<DayOfWeek> { DayOfWeek.Monday };
        Check("one day a week, just passed: in a week", Next(Mondays, Now) == new DateTime(2026, 6, 8, 9, 0, 0));
        Check("off", Next(new PresetSchedule { Minute = 1 }, Now) == null && Next(null, Now) == null);
        PresetSchedule Once = new PresetSchedule { On = true, Minute = 18 * 60, Date = Now.Date };
        Check("once", Next(Once, Now) == Now.Date.AddHours(18) && Next(Once, Now.AddDays(1)) == null);
        Check("in words", ((string)Call("Describe", Daily(18))).EndsWith("every day") && (string)Call("Describe", new PresetSchedule()) == "");

        foreach (PresetSchedule Bad in new[] { new PresetSchedule { On = true, Minute = -1 }, new PresetSchedule { On = true, Minute = 1440 } }) Check("a broken time is dropped", Call("Clean", Bad) == null);
        PresetSchedule Odd = (PresetSchedule)Call("Clean", new PresetSchedule { On = true, Minute = 5, Days = new List<DayOfWeek> { (DayOfWeek)9, DayOfWeek.Friday, DayOfWeek.Friday }, CloseAfter = 999999 });
        Check("odd values are put right", Odd.Days.SequenceEqual(new[] { DayOfWeek.Friday }) && Odd.CloseAfter == 1380);
        Check("no days at all in the file", ((PresetSchedule)Call("Clean", new PresetSchedule { Minute = 5, Days = null })).Days.Count == 0);
    }

    /// <summary>Moves the clock and looks, as the timer would. What starts, starts on another thread.</summary>
    private static void At(DateTime Time) { Now = Time; Call("Look", Now, DateTime.UtcNow); Thread.Sleep(150); }

    private static bool Went(params string[] Names) { lock (Launched) { bool Same = Launched.SequenceEqual(Names); Launched.Clear(); return Same; } }

    private static LaunchPreset Add(string Name, PresetSchedule When, params long[] Users)
    {
        LaunchPreset Made = new LaunchPreset { Name = Name, PlaceId = 5, Schedule = When, Accounts = Users.Select(Each => new PresetAccount { UserId = Each }).ToList() };
        LaunchPresets.Add(Made);
        return Made;
    }

    private static void Running()
    {
        Set("StartNow", (Func<LaunchPreset, List<Account>, DateTime, Task<List<Account>>>)(async (Preset, Accounts, Asked) => { if (Refuse-- > 0) return null; lock (Launched) Launched.Add(Preset.Name); if (Hold != null) await Hold.Task; return Accounts.Where(Each => Each.Username != Fails).ToList(); }));
        Set("CloseNow", (Action<List<Account>, DateTime, DateTime>)((Accounts, Since, Until) => { lock (Closed) Closed.Add(string.Join("+", Accounts.Select(Each => Each.Username))); }));
        Set("Started", true);
        Set("LookedAt", Now);

        // The clock here is made up: the real timer may not look on its own
        void Still() { lock (Get("Sync")) { ((Timer)Get("Ticker"))?.Dispose(); Set("Ticker", null); } }

        At(Now);
        Check("nothing scheduled: no timer", Get("Ticker") == null);

        LaunchPreset Evening = Add("evening", Daily(18), 1, 2);
        At(Now);
        Check("a schedule: a timer", Get("Ticker") != null);
        Still();

        At(Now.Date.AddHours(17).AddMinutes(59)); Still();
        Check("not early", Went());
        At(Now.Date.AddHours(18)); Still();
        Check("on time", Went("evening"));
        At(Now.AddSeconds(30)); Still();
        At(Now.AddSeconds(30)); Still();
        Check("once only", Went());
        At(Now.AddMinutes(-20)); Still(); At(Now.Date.AddHours(18).AddMinutes(1)); Still();
        Check("a clock set back does not start it twice", Went());

        DateTime Until = Now.Date.AddDays(1).AddHours(17).AddMinutes(30);
        for (DateTime Time = Now; Time < Until; Time = Time.AddMinutes(55)) At(Time);
        Still();
        Check("nothing during the night", Went());
        At(Now.Date.AddHours(18).AddMinutes(3)); Still();
        Check("a few minutes late still starts", Went("evening"));
        At(Now.Date.AddDays(1).AddHours(17)); Still(); At(Now.Date.AddHours(21)); Still();
        Check("hours late (asleep) is skipped", Went());
        At(Now.Date.AddDays(6)); Still(); Check("days asleep: nothing is caught up on", Went());

        // A look that falls after midnight still sees 23:59
        Evening.Schedule = Daily(23, 59); At(Now.Date.AddHours(23).AddMinutes(58)); Still(); Went();
        At(Now.Date.AddDays(1).AddMinutes(1)); Still();
        Check("over midnight", Went("evening"));

        Evening.Schedule = null;
        LaunchPreset Once = Add("once", new PresetSchedule { On = true, Minute = 60, Date = Now.Date, CloseAfter = 30 }, 1);
        At(Now.Date.AddHours(1)); Still();
        Check("a one-time schedule starts and is off then", Went("once") && Once.Schedule?.On == false);
        Check("that is saved", LaunchPresets.Snapshot().Contains(Once) && File.ReadAllText("LaunchPresets.json").Contains("\"On\": false"));

        // Closing is counted from when the launch was done, on the real clock
        Call("Look", Now, DateTime.UtcNow.AddMinutes(29)); Thread.Sleep(100); Still();
        Check("not closed yet", Closed.Count == 0);
        Call("Look", Now, DateTime.UtcNow.AddMinutes(31)); Thread.Sleep(100); Still();
        Call("Look", Now, DateTime.UtcNow.AddMinutes(32)); Thread.Sleep(100); Still();
        Check("closed once: " + string.Join(",", Closed), Closed.SequenceEqual(new[] { "A" }));

        // Set up just after its time: that time was not missed
        int Waiting() => ((ICollection)Get("ToClose")).Count;
        At(Now.Date.AddDays(1).AddHours(12)); Still();
        PresetSchedule Late = Daily(12, 3); Late.Since = Now.Date.AddHours(12).AddMinutes(5);
        LaunchPreset Fresh = Add("fresh", Late, 1);
        At(Now.Date.AddHours(12).AddMinutes(6)); Still();
        Check("set up after its time: tomorrow", Went());
        At(Now.Date.AddDays(1).AddHours(12)); Still(); At(Now.Date.AddHours(12).AddMinutes(3)); Still();
        Check("and then it starts", Went("fresh"));

        // Only what a schedule started is closed, by the last one that started it
        PresetSchedule Short = Daily(13); Short.CloseAfter = 30; Fails = "B"; Closed.Clear();
        Fresh.Accounts.Add(new PresetAccount { UserId = 2 }); Fresh.Schedule = Short;
        At(Now.Date.AddHours(12).AddMinutes(59)); Still(); At(Now.Date.AddHours(13)); Still(); Went();
        Check("one that could not be started is not closed later", Waiting() == 1);
        LaunchPreset Next = Add("next", Daily(14), 1);
        At(Now.Date.AddHours(13).AddMinutes(59)); Still(); At(Now.Date.AddHours(14)); Still();
        Check("a later start takes the account over", Went("next") && Waiting() == 0);
        Fails = null; Next.Schedule = null;

        At(Now.Date.AddDays(1).AddHours(12).AddMinutes(59)); Still(); At(Now.Date.AddHours(13)); Still(); Went();
        Check("both started: one closing", Waiting() == 1);
        Call("Forget", Fresh);
        Check("turned off: nothing is closed any more", Waiting() == 0);

        // The user's own launch goes first; then the schedule tries again
        Refuse = 1;
        At(Now.Date.AddDays(1).AddHours(12).AddMinutes(59)); Still(); At(Now.Date.AddHours(13)); Still();
        bool Gave = Went(); Thread.Sleep(1300); Still();
        Check("gives way to a running launch, then starts", Gave && Went("fresh"));
        LaunchPresets.Remove(Fresh);
        At(Now.AddMinutes(1)); Still();
        Check("a removed preset closes nothing", Waiting() == 0 && Closed.Count == 0);

        // Launched by hand a moment ago: left alone
        AccountManager.AccountsList[0].LaunchedByUserAt = DateTime.UtcNow;
        Next.Schedule = Daily(15);
        At(Now.Date.AddHours(14).AddMinutes(59)); Still(); At(Now.Date.AddHours(15)); Still();
        Check("an account the user is just launching is left alone", Went());
        AccountManager.AccountsList[0].LaunchedByUserAt = default;
        Next.Schedule = null;

        // Turned off while it waits its turn
        Hold = new TaskCompletionSource(); Next.Schedule = Daily(16); LaunchPreset After = Add("after", Daily(16), 2);
        At(Now.Date.AddHours(15).AddMinutes(59)); Still(); At(Now.Date.AddHours(16)); Still();
        string Running; lock (Launched) Running = Launched.Single();
        (Running == "next" ? After : Next).Schedule = null;
        Hold.SetResult(); Thread.Sleep(300);
        Check("turned off while waiting: not started", Went(Running));
        Next.Schedule = After.Schedule = null;

        // Two at the same time go one after the other
        Hold = new TaskCompletionSource();
        LaunchPreset One = Add("one", Daily(5), 1), Two = Add("two", Daily(5), 2);
        At(Now.Date.AddHours(5)); Still();
        bool First; lock (Launched) First = Launched.Count == 1;
        Hold.SetResult(); Thread.Sleep(300);
        lock (Launched) Launched.Sort();
        Check("two at once wait for each other", First && Went("one", "two"));
        Two.Schedule = null;

        // After the panic stop nothing starts until the user launches something
        FieldInfo Halted = typeof(AccountManager).GetField("halted", Any);
        Halted.SetValue(null, true);
        At(Now.Date.AddDays(1).AddHours(4).AddMinutes(59)); Still(); At(Now.Date.AddHours(5)); Still();
        Check("not after a panic stop", Went() && AccountManager.Halted);
        AccountManager.Resume();

        One.Accounts = new List<PresetAccount> { new PresetAccount { UserId = 77 } };
        At(Now.Date.AddDays(1).AddHours(4).AddMinutes(59)); Still(); At(Now.Date.AddHours(5)); Still();
        Check("accounts that are gone: nothing", Went());
        One.Accounts = new List<PresetAccount> { new PresetAccount { UserId = 1 } };

        Call("Stop");
        At(Now.Date.AddDays(1).AddHours(5));
        Check("stopped: nothing, and no timer", Went() && Get("Ticker") == null && ((ICollection)Get("ToClose")).Count == 0);
    }
}
