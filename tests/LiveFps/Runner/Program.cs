using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

/// <summary>Apart from <see cref="Runner"/>, whose fields need the app's files to be found first.</summary>
internal static class Entry
{
    public static string AppDir;
    public static readonly bool OlderWindows = Environment.GetEnvironmentVariable("RAM_TEST_OLDER_WINDOWS") == "1"; // set by the runner for a copy of itself

    [STAThread]
    private static int Main(string[] Args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            if (!System.IO.File.Exists(File)) return null;
            if (!OlderWindows || Path.GetFileName(File) != "Roblox Account Manager.dll") return Assembly.LoadFrom(File);

            // As on Windows before 11, where this function doesn't exist: its name is changed in the copy in memory
            byte[] App = System.IO.File.ReadAllBytes(File), Name = System.Text.Encoding.ASCII.GetBytes("NtCreateProcessStateChange");
            for (int At; (At = App.AsSpan().IndexOf(Name)) >= 0;) App[At] = (byte)'X';
            return Assembly.Load(App);
        };

        if (Args[0] == "game") { Game.Play(Args); return 0; }

        AppDir = Path.GetFullPath(Args[0]);
        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        return Args.Length > 1 && Args[1] == "app" ? Runner.AsApp(Args) : Runner.Run(Args.Length > 1 ? Args[1] : null);
    }
}

/// <summary>Checks for the live FPS limit. See run-tests.ps1. Also its own stand-ins: "game" counts frames, "app" limits one and is then killed, crashes or exits.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string FileName = "FrameThrottle.json";

    private static int Passed, Failed;
    private static string AppDir => Entry.AppDir;
    private static readonly MemoryAppender Log = new MemoryAppender();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string Extra)
    {
        string Picture = Extra?.StartsWith("-") == false ? Path.GetFullPath(Extra) : null;
        string Work = Path.Combine(Path.GetTempPath(), "RAMLiveFpsTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        OwnName();
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\n");
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        try
        {
            AccountManager.LoadSettings();

            if (Extra == "-measure") { Measure(); return 0; }
            if (Extra == "-settings") { Settings(); return Failed; }
            if (Extra?.StartsWith("-app=") == true) { WholeApp.Run(Path.GetFullPath(Extra.Substring(5)), Check); Console.WriteLine($"\n{Passed} passed, {Failed} failed"); return Failed; }

            if (Entry.OlderWindows)
            {
                Console.WriteLine("\n--- The same app, where Windows only has the older pause ---");
                OneClient(true);
                Closing();
                NeverStaysPaused();
                AfterTheApp();
                return Failed;
            }

            Timing();
            Counting();
            OneClient(false);
            OneClient(true);
            LetRunning();
            Closing();
            NeverStaysPaused();
            Settings();
            if (Picture != null) Draw(Picture);
            Pass();
            AfterTheApp();
            BadFiles();
            OlderWindows();
            StopAll(); // last: it ends the limits for good

            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.StartsWith("FrameThrottle.json could not be read")).Select(Each => Each.RenderedMessage).ToArray();
            Check("nothing went wrong in the app: " + string.Join(" | ", Errors), Errors.Length == 0);
            Check("no name in the log", !Log.GetEvents().Any(Each => !Each.RenderedMessage.StartsWith("Performance Mode applied to") && Each.RenderedMessage.Contains("_real")));
        }
        finally
        {
            Game.CloseAll();
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"\n{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++; else Failed++;
        Console.WriteLine((Ok ? "  ok      " : "  FAILED  ") + What);
    }

    public static bool Soon(Func<bool> What, int Ms = 3000)
    {
        for (long Until = Environment.TickCount64 + Ms; Environment.TickCount64 < Until; Thread.Sleep(3)) if (What()) return true;
        return What();
    }

    #region The app's classes

    private static readonly Type T = Load("FrameThrottle"), CycleType = T.GetNestedType("Cycle", Any), M = Load("PerformanceManager"), I = M.GetNestedType("Instance", Any);
    private static Type Load(string Name) => typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes." + Name, true);

    private static object Call(Type On, string Name, object Target, params object[] With) => On.GetMethod(Name, Any, null, With.Select(Each => Each.GetType()).ToArray(), null).Invoke(Target, With);
    private static string Limit(Game On, int Fps, int Own = 60, bool WhileFocused = false, bool Lifted = false, IntPtr? Window = null) =>
        (string)Call(T, "Set", null, On.Pid, On.StartTime, Window ?? new IntPtr(1), Fps, Own, WhileFocused, Lifted);
    private static void Remove(Game On) => Call(T, "Remove", null, On.Pid);
    private static void LetRun(Game On, int Seconds) => Call(T, "LetRun", null, On.Pid, Seconds);
    public static bool IsPaused(int Pid) => (bool)Call(T, "IsPaused", null, Pid);

    /// <summary>The stand-ins have this runner's name, not Roblox's.</summary>
    private static void Recover(string Name = "Runner") => Call(T, "RecoverLeftovers", null, Name);

    private static IDictionary Clients => (IDictionary)T.GetField("Clients", Any).GetValue(null);
    private static bool Working => T.GetField("Worker", Any).GetValue(null) != null;
    private static object F(object Of, string Name) => Of.GetType().GetField(Name, Any).GetValue(Of);
    private static bool Holding(Game On) => (bool)F(F(Clients[On.Pid], "Cycle"), "Paused");

    /// <summary>As on Windows before 11: paused with NtSuspendProcess, which outlives the app.</summary>
    private static void UseOldPause(int Pid)
    {
        if (Entry.OlderWindows) return; // it is already

        lock (T.GetField("Gate", Any).GetValue(null))
        {
            object Client = Clients[Pid];
            FieldInfo Pause = Client.GetType().GetField("Pause", Any);

            (Pause.GetValue(Client) as IDisposable)?.Dispose();
            Pause.SetValue(Client, null);
            F(Client, "Cycle").GetType().GetField("Paused", Any).SetValue(F(Client, "Cycle"), false); // disposing it resumed the process
        }

        Call(T, "Save", null); // only these are written down
    }

    #endregion

    #region Checks

    private static void Timing()
    {
        Console.WriteLine("\nWhen to pause and resume");

        double Ms = Stopwatch.Frequency / 1000.0;

        foreach ((int Fps, int Own, double Run, double Period) in new[] { (5, 60, 11.67, 200.0), (1, 60, 11.67, 1000), (30, 60, 11.67, 33.33), (59, 60, 11.67, 16.95), (10, 144, 8, 100), (10, 240, 8, 200), (1, 240, 8, 1000), (1, 15, 46.67, 1000), (14, 15, 46.67, 71.43) })
        {
            object Each = New(Fps, Own);
            Check($"{Fps} of {Own} FPS: runs {L(Each, "Run") / Ms:0.0} of {L(Each, "Period") / Ms:0.0} ms", Math.Abs(L(Each, "Run") / Ms - Run) < 0.1 && Math.Abs(L(Each, "Period") / Ms - Period) < 0.1);
        }

        bool Sane = true;
        for (int Fps = 1; Fps <= 60; Fps++)
            for (int Own = 1; Own <= 1000; Own++)
            {
                object Each = New(Fps, Own);
                long Run = L(Each, "Run"), Period = L(Each, "Period");
                Sane &= Fps >= Own ? Period == 0 : Run > 0 && Period > Run && Period <= Stopwatch.Frequency;
            }
        Check("every limit from 1 to 60 and every own rate from 1 to 1000: paused only below its own rate, never for a second or more", Sane);

        // A made-up clock, on which every step comes up to 3 ms late
        object C = New(5, 60);
        Random Late = new Random(7);
        long Now = 1000, Begin = Now, ResumedAt = Now, Shortest = long.MaxValue, Longest = 0, PausedAt = 0;
        int Runs = 0;
        Call(CycleType, "Start", C, Now, 0.0);
        for (int i = 0; i < 4000; i++)
        {
            Now = L(C, "Next") + (long)(Late.NextDouble() * 3 * Ms);
            if ((bool)F(C, "Paused")) { Call(CycleType, "Resuming", C, Now); ResumedAt = Now; Longest = Math.Max(Longest, Now - PausedAt); Runs++; }
            else { Call(CycleType, "Pausing", C, Now, -1); PausedAt = Now; if (i > 0) Shortest = Math.Min(Shortest, Now - ResumedAt); }
        }
        double Rate = Runs / ((Now - Begin) / (double)Stopwatch.Frequency);
        Check($"late steps don't add up: {Rate:0.000} runs a second for 5", Math.Abs(Rate - 5) < 0.01);
        Check("and never shorten a run or stretch a pause past its period", Shortest >= L(C, "Run") && Longest < L(C, "Period") + 3 * Ms);

        long Slept = L(C, "Next") + 3600 * Stopwatch.Frequency; // the PC slept for an hour
        if ((bool)F(C, "Paused")) Call(CycleType, "Resuming", C, Slept); else Call(CycleType, "Pausing", C, Slept, -1);
        Check("after a sleep it goes on from now, without catching up", L(C, "Next") > Slept && L(C, "Next") <= Slept + L(C, "Period"));

        // Where the frames are counted: a run draws none, one or two
        foreach ((int Fps, int Own, double[] Chances) in new[] { (10, 144, new[] { 0.5, 0.5, 0 }), (10, 144, new[] { 0.1, 0.5, 0.4 }), (20, 60, new[] { 0.3, 0.6, 0.1 }), (5, 240, new[] { 0, 0, 1.0 }), (1, 60, new[] { 0.5, 0.4, 0.1 }) })
        {
            (double Got, double Most) = Counted(Fps, Own, Chances);
            Check($"{Fps} of {Own} FPS, runs that draw {string.Join(" / ", Chances)} times 0 / 1 / 2 frames: {Got:0.00} FPS", Math.Abs(Got - Fps) < Fps * 0.03 && Most <= 1000);
        }

        foreach ((int Fps, int Own) in new[] { (10, 144), (10, 60), (30, 60), (5, 240) })
        {
            object Wrong = New(Fps, Own); // everything is counted three times
            long At = 1000;
            Call(CycleType, "Start", Wrong, At, 0.0);
            for (int i = 0; i < 300; i++) { At = L(Wrong, "Next"); Call(CycleType, "Pausing", Wrong, At, 3); At = L(Wrong, "Next"); Call(CycleType, "Resuming", Wrong, At); }
            double Per = 300 / ((At - 1000) / (double)Stopwatch.Frequency) / (1000 / (L(Wrong, "Period") / Ms));
            Check($"{Fps} of {Own} FPS, counted three times too often: {Per:0%} of the runs by time", Per > 0.65);
        }

        foreach ((int Fps, double Run) in new[] { (10, 8.0), (30, 8.0), (45, 11.67) })
        {
            object Known = New(Fps, 60);
            Call(CycleType, "Start", Known, 1000L, 0.0);
            Call(CycleType, "Pausing", Known, L(Known, "Next"), 1);
            long At = L(Known, "Next");
            Call(CycleType, "Resuming", Known, At);
            Check($"{Fps} of 60 FPS, counted: runs {(L(Known, "Next") - At) / Ms:0.0} ms", Math.Abs((L(Known, "Next") - At) / Ms - Run) < 0.1);
        }

        // It draws nothing for a while: short pauses, then no rush to make up for it
        object Slow = New(10, 60);
        long Clock = 1000;
        Call(CycleType, "Start", Slow, Clock, 0.0);
        for (int i = 0; i < 100; i++) { Clock = L(Slow, "Next"); Call(CycleType, "Pausing", Slow, Clock, 0); Clock = L(Slow, "Next"); Call(CycleType, "Resuming", Slow, Clock); }
        long From = Clock;
        for (int i = 0; i < 10; i++) { Clock = L(Slow, "Next"); Call(CycleType, "Pausing", Slow, Clock, 1); Clock = L(Slow, "Next"); Call(CycleType, "Resuming", Slow, Clock); }
        Check($"after drawing nothing for a while it doesn't rush: 10 frames in {(Clock - From) / Ms:0} ms", (Clock - From) / Ms > 850);

        static (double, double) Counted(int Fps, int Own, double[] Chances)
        {
            object C = New(Fps, Own);
            Random Any = new Random(3);
            long Now = 1000, Longest = 0;
            int Frames = 0;
            Call(CycleType, "Start", C, Now, 0.0);
            for (int i = 0; i < 3000; i++)
            {
                double At = Any.NextDouble();
                int Drawn = At < Chances[0] ? 0 : At < Chances[0] + Chances[1] ? 1 : 2;
                Now = L(C, "Next"); Frames += Drawn; Call(CycleType, "Pausing", C, Now, Drawn);
                Longest = Math.Max(Longest, L(C, "Next") - Now);
                Now = L(C, "Next"); Call(CycleType, "Resuming", C, Now);
            }
            return (Frames / ((Now - 1000) / (double)Stopwatch.Frequency), Longest * 1000.0 / Stopwatch.Frequency);
        }

        Call(CycleType, "Start", New(60, 60), 5L, 0.5);
        object Off = New(60, 60);
        Call(CycleType, "Start", Off, 5L, 0.5);
        Check("nothing to do at its own rate or above", L(Off, "Next") == long.MaxValue);

        static object New(int Fps, int Own) { object Each = Activator.CreateInstance(CycleType, true); Call(CycleType, "Set", Each, Fps, Own); return Each; }
        static long L(object Of, string Name) => (long)F(Of, Name);
    }

    /// <summary>Which of Windows' counters is taken for frames, on made-up ones.</summary>
    private static void Counting()
    {
        Console.WriteLine("\nCounting frames");

        Type Kind = Load("FrameCounter");
        uint[][] Engines = null; // per engine: wait, signal, software
        bool Fails = false;
        Func<ulong[]> Cards = () => new[] { 7UL };
        Func<ulong, uint, uint[], bool> Read = (Card, Node, Into) => { if (Fails) throw new InvalidOperationException("made up"); if (Node >= Engines.Length) return false; Engines[Node].CopyTo(Into, 0); return true; };
        object Counter = null;
        void Fresh(uint Start = 0) { Engines = new[] { new[] { Start, Start, Start }, new uint[3], new uint[3] }; Counter = Activator.CreateInstance(Kind, Any, null, new object[] { Cards, Read, null }, null); }
        int Drawn(bool Freed = false) => (int)Call(Kind, "Drawn", Counter, Freed);
        void Frame(uint Times = 1) { for (int i = 0; i < 3; i++) Engines[0][i] += Times; }

        Fresh(uint.MaxValue - 15); // wraps around
        int Known = 0, Right = 0;
        for (int i = 0; i < 300; i++) { uint Now = (uint)(i % 3); Frame(Now); int Got = Drawn(); if (Got >= 0) { Known++; if (Got == Now) Right++; } }
        Check($"0, 1 or 2 a run: right {Right} of {Known} times, known after 10 runs", Known >= 288 && Right == Known);

        Check("a time at full speed doesn't count", Free() && Drawn() == 0);
        bool Free() { Frame(500); return Drawn(true) == -1; }

        Fresh();
        for (int i = 0; i < 30; i++) { Frame(); Engines[1][1] += 2; Drawn(); } // loading: the copy engine is the busiest
        for (int i = 0; i < 220; i++) { Frame(); if (i % 20 == 0) Engines[1][1]++; Drawn(); }
        Frame();
        Check("another engine that was busier while loading is left again", Drawn() == 1);

        Fresh();
        for (int i = 0; i < 100; i++) { Engines[0][0] += 2; Engines[0][1]++; Engines[0][2] += 2; Drawn(); }
        Engines[0][0] += 2; Engines[0][1]++; Engines[0][2] += 2;
        Check("of counters that move once and twice a frame, the first is taken", Drawn() == 1);

        Fresh();
        for (int i = 0; i < 250; i++) { if (i % 10 == 0) Frame(); Drawn(); }
        Check("a very slow client is counted too", Drawn() == 0);

        for (int i = 0; i < 60; i++) Drawn();
        Check("one that draws nothing goes by time", Drawn() == -1);

        Fresh();
        for (int i = 0; i < 250; i++) { Frame(50); Drawn(); }
        Check("something that can't be frames goes by time", Drawn() == -1);

        Engines = Array.Empty<uint[]>();
        Counter = Activator.CreateInstance(Kind, Any, null, new object[] { Cards, Read, null }, null);
        for (int i = 0; i < 30; i++) Drawn();
        Check("nothing to read goes by time", Drawn() == -1);

        // Counting that fails right after the pause
        using Game One = Game.Open(60, 3);
        Fresh(); Fails = true;
        Limit(One, 5);
        lock (T.GetField("Gate", Any).GetValue(null)) Clients[One.Pid].GetType().GetField("Counter", Any).SetValue(Clients[One.Pid], Counter);
        double Fps = One.Fps(1500);
        Check($"counting fails: still limited, by time: {Fps:0.0} FPS", Working && Fps > 2 && Fps < 12 && (bool)F(Clients[One.Pid], "Uncounted"));
        Remove(One);
        Check("and it is never left paused", !IsPaused(One.Pid) && One.Fps(500) > 20);
    }

    private static void OneClient(bool Old)
    {
        Console.WriteLine(Old ? "\nOne stand-in, paused the way of older Windows" : "\nOne stand-in");

        using Game One = Game.Open(60, 3);
        double Free = One.Fps(1000);
        Check($"by itself: {Free:0} FPS", Free > 45);
        Check("nothing runs before the first limit", !Working && !File.Exists(FileName));

        Check("limited", Limit(One, 5) == null && Working);
        if (Old) UseOldPause(One.Pid);
        else Check("the pause ends with the app (Windows 11)" + (F(Clients[One.Pid], "Pause") == null ? ": SKIPPED, not this Windows" : ""), true);
        if (Old) Check("written down", File.ReadAllText(FileName).Contains($"\"Pid\":{One.Pid},"));
        else if (F(Clients[One.Pid], "Pause") != null) Check("so nothing is written down", !File.Exists(FileName));

        double Five = One.Fps(3000);
        Check($"5 FPS: {Five:0.0}", Five >= 3.5 && Five <= 7);
        Limit(One, 20);
        double Twenty = One.Fps(2000);
        Check($"20 FPS: {Twenty:0.0}", Twenty >= 14 && Twenty <= 26);
        Limit(One, 1);
        double Single = One.Fps(5000);
        Check($"1 FPS: {Single:0.0}", Single >= 0.6 && Single <= 2.2);

        Check("held at 1 FPS", Soon(() => Holding(One)) && Soon(() => IsPaused(One.Pid)));
        Limit(One, 1, Lifted: true);
        Check("lifted while paused: runs at once", !IsPaused(One.Pid) && One.Fps(500) > 20);
        Check("and the thread ends", Soon(() => !Working));

        Limit(One, 1);
        Check("back on", Soon(() => IsPaused(One.Pid)));
        Limit(One, 60);
        Check("a limit it doesn't reach: runs, and the thread ends", !IsPaused(One.Pid) && One.Fps(500) > 20 && Soon(() => !Working));

        Limit(One, 1);
        Check("paused again", Soon(() => IsPaused(One.Pid)));
        Remove(One);
        Check("switched off while paused: runs, nothing left behind", !IsPaused(One.Pid) && One.Fps(500) > 20 && Clients.Count == 0 && !File.Exists(FileName) && Soon(() => !Working));

        if (Old)
        {
            Directory.CreateDirectory(FileName + ".tmp"); // so the file can't be written
            Limit(One, 1);
            UseOldPause(One.Pid);
            if (Entry.OlderWindows) Check("the file can't be written: not limited, never paused, and it says why", Limit(One, 1).StartsWith("FrameThrottle.json can't be written") && !Working && One.Fps(1500) > 20);
            else Check("the file can't be written: with Windows 11's pause it is limited all the same", Soon(() => Holding(One)));
            Remove(One);
            Directory.Delete(FileName + ".tmp");
            Log.Clear();
            Soon(() => !Working);
        }

        Check("a process with another start time is never touched", Limit(new Game(One.Pid, One.StartTime.AddSeconds(-1)), 1) == "it has closed" && !Working);
        Thread.Sleep(50);
        Check("nor written down", !File.Exists(FileName) && One.Fps(300) > 20);
        Remove(One);
    }

    private static void LetRunning()
    {
        Console.WriteLine("\nRunning when something needs it");

        using Game One = Game.Open(60, 3), Two = Game.Open(60, 3);
        Limit(One, 1, Window: new IntPtr(11)); Limit(Two, 1, Window: new IntPtr(22));

        Check("two at once", Soon(() => Holding(One) && Holding(Two)));
        LetRun(One, 1);
        Check("one is let run at once, the other stays limited", !IsPaused(One.Pid) && One.Fps(600) > 20 && Two.Fps(600) < 10);
        Check("and is limited again by itself", Soon(() => Holding(One)));

        Soon(() => Holding(Two));
        Call(T, "LetRun", null, new IntPtr(22), 1);
        Check("also asked for by its window", !IsPaused(Two.Pid));
        Soon(() => Holding(One) && Holding(Two));
        Call(T, "LetAllRun", null, 1);
        Check("and all of them (sign-out)", !IsPaused(One.Pid) && !IsPaused(Two.Pid));

        // The window in front, whichever it is: only read, never touched
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        IntPtr Front = GetForegroundWindow();
        Thread.Sleep(1100);
        if (Front == IntPtr.Zero) Console.WriteLine("  SKIPPED: a window in use (nothing is in front)");
        else
        {
            Limit(One, 5, Window: Front);
            long Before = One.Frames;
            Stopwatch Took = Stopwatch.StartNew();
            bool Same = !Soon(() => GetForegroundWindow() != Front, 1500); // watched all along: another window may come and go
            double InFront = (One.Frames - Before) / Took.Elapsed.TotalSeconds;
            if (!Same) Console.WriteLine("  SKIPPED: a window in use (another one came to the front)");
            else
            {
                Check($"not paused while its window is in front, before any pass noticed: {InFront:0} FPS", InFront > 30);
                Limit(Two, 5, WhileFocused: true, Window: Front);
                Check("unless the limit is kept there", Two.Fps(1500) < 15);
            }
        }

        Remove(One); Remove(Two);
    }

    private static void Closing()
    {
        Console.WriteLine("\nClosing");

        foreach (bool Old in new[] { false, true })
        {
            using Game One = Game.Open(60, 3, "window");
            Limit(One, 1, Window: One.Window);
            if (Old) UseOldPause(One.Pid);
            Soon(() => Holding(One));
            Stopwatch Took = Stopwatch.StartNew();
            Call(Load("RobloxClients"), "AskToClose", null, One.Process);
            Check($"asked to close while paused{(Old ? ", older Windows" : "")}: closes itself after {Took.ElapsedMilliseconds} ms", One.Process.WaitForExit(700) && One.Process.ExitCode == 7);
            Remove(One);
            Check("nothing left", Clients.Count == 0 && Soon(() => !Working));
        }

        using (Game One = Game.Open(60, 3))
        {
            Limit(One, 1);
            Soon(() => Holding(One));
            Check("CloseClient on a paused one", (bool)Call(Load("RobloxBackground"), "CloseClient", null, One.Process) && One.Process.WaitForExit(700));
            Remove(One);
        }

        foreach (bool Old in new[] { false, true })
        {
            using Game One = Game.Open(60, 3);
            Limit(One, 1);
            if (Old) UseOldPause(One.Pid);
            Soon(() => Holding(One));
            One.Process.Kill(); // as the panic stop, Close all and Account Control do, without letting it run first
            Check($"one that is killed while paused dies at once{(Old ? ", older Windows" : "")}", One.Process.WaitForExit(700));
            Check("the limit ends by itself", Soon(() => !Working));
            Remove(One);
        }

        using (Game One = Game.Open(60, 3))
        {
            Limit(One, 1);
            Soon(() => Holding(One));
            LetRun(One, 60);
            Remove(One);
            Check("the last limit goes: the thread ends at once, not when the 60 seconds are over", Soon(() => !Working, 100));
        }

        using (Game One = Game.Open(60, 3, "window"))
        {
            Limit(One, 1, Window: One.Window);
            bool Set = true;
            for (int i = 0; i < 3; i++) { Soon(() => Holding(One)); Set &= (bool)Call(Load("WindowNames"), "SetTitle", null, One.Window, $"Stand-in {i}"); }
            Check("its title can be set while paused, 3 of 3", Set);

            [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr Window);
            Limit(One, 2, Window: One.Window); Limit(One, 1, Window: One.Window);
            Thread.Sleep(2000);
            bool Hung = false;
            for (int i = 0; i < 70; i++) { Hung |= IsHungAppWindow(One.Window); Thread.Sleep(100); }
            Check("at 1 FPS for 9 seconds Windows never calls it \"not responding\"", !Hung);

            One.Process.Refresh();
            long Before = One.Process.WorkingSet64;
            Soon(() => Holding(One));
            One.Process.Refresh();
            Check($"its memory reads the same while paused ({One.Process.WorkingSet64 >> 20} MB)", Math.Abs(One.Process.WorkingSet64 - Before) < 5 << 20);
            Remove(One);
        }
    }

    /// <summary>What can go wrong inside the limit itself, or around it.</summary>
    private static void NeverStaysPaused()
    {
        Console.WriteLine("\nNever left paused");

        // Killed at any moment, by whatever closes it, while its limit pauses it as often as it can
        foreach (bool Old in new[] { false, true })
        {
            List<Game> Many = Enumerable.Range(0, 12).Select(i => Game.Open(240, 1, "threads")).ToList();
            foreach (Game Each in Many) { Limit(Each, 60, 240); if (Old) UseOldPause(Each.Pid); }
            Random When = new Random(3);
            int Gone = 0;
            foreach (Game Each in Many) { Thread.Sleep(When.Next(20)); Each.Process.Kill(); }
            foreach (Game Each in Many) { if (Each.Process.WaitForExit(1500)) Gone++; Remove(Each); Each.Dispose(); }
            Check($"{Many.Count} killed at random moments{(Old ? ", older Windows" : "")}: {Gone} gone", Gone == Many.Count && Clients.Count == 0 && Soon(() => !Working));
        }

        using (Game One = Game.Open(60, 3))
        {
            Limit(One, 1); UseOldPause(One.Pid);
            One.Process.Kill();
            Check("closed while limited: Windows refuses the next pause", Soon(() => F(Clients[One.Pid], "Error") != null));
            Remove(One);
            Check("and it is out of the file", !File.Exists(FileName));
        }

        // An administrator may pause anything, whatever its permissions say (GitHub's PCs run the tests as one)
        if (new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            Console.WriteLine("  SKIPPED: one Windows lets nobody pause (run as administrator)");
        else using (Game One = Game.Open(60, 3, "refuse"))
        {
            string Why = Limit(One, 1);
            Check($"one Windows lets nobody pause: left alone, not written down ({Why})", Why != null && !Working && !File.Exists(FileName) && One.Fps(1200) > 20);
            Check("and not tried again", Limit(One, 1) == Why && Limit(One, 5) == Why);
            Remove(One);
        }

        using (Game One = Game.Open(60, 3), Two = Game.Open(60, 3))
        {
            Limit(One, 1); Limit(Two, 1);
            Soon(() => Holding(One) && Holding(Two));
            ((IDisposable)T.GetField("Timer", Any).GetValue(null)).Dispose(); // Windows takes its timer away
            Check("the thread fails: every one runs and it ends", Soon(() => !Working) && !IsPaused(One.Pid) && !IsPaused(Two.Pid) && One.Fps(1200) > 20 && Two.Fps(300) > 20);
            Check("its status says so", Limit(One, 1) == "it stopped because of an error");
            Remove(One); Remove(Two);
            Limit(One, 1);
            Check("off and on again starts it again", Soon(() => IsPaused(One.Pid)));
            Remove(One);
        }

        using (Game One = Game.Open(60, 3), Two = Game.Open(60, 3))
        {
            // A pause that doesn't return: whoever makes it has the lock
            Limit(One, 1); Limit(Two, 1);
            Soon(() => Holding(One) && Holding(Two));
            using ManualResetEventSlim Held = new ManualResetEventSlim(), Free = new ManualResetEventSlim();
            Thread Hanging = new Thread(() => { lock (T.GetField("Gate", Any).GetValue(null)) { Held.Set(); Free.Wait(); } });
            Hanging.Start(); Held.Wait();
            Stopwatch Took = Stopwatch.StartNew();
            LetRun(One, 1);
            long First = Took.ElapsedMilliseconds;
            string Why = Limit(One, 5);
            Remove(Two);
            Check($"a pause hangs: nobody waits for ever (first {First} ms, then {Took.ElapsedMilliseconds - First} ms for two more; \"{Why}\")", First < 2500 && Took.ElapsedMilliseconds - First < 500 && Why == "pausing it hangs");
            Free.Set(); Hanging.Join();
            Check("once it returns, every one runs and the limits end", Soon(() => !Working) && !IsPaused(One.Pid) && !IsPaused(Two.Pid) && One.Fps(1200) > 20 && Two.Fps(300) > 20);
            Remove(One); Remove(Two);
            Limit(One, 1);
            Check("and can be started again", Soon(() => IsPaused(One.Pid)));
            Remove(One);
            Log.Clear();
        }
    }

    /// <summary>The same checks where Windows doesn't have Windows 11's pause, in a copy of this runner.</summary>
    private static void OlderWindows()
    {
        ProcessStartInfo Start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { AppDir } };
        Start.Environment["RAM_TEST_OLDER_WINDOWS"] = "1";
        using Process Copy = Process.Start(Start);

        for (string Line; (Line = Copy.StandardOutput.ReadLine()) != null;)
        {
            if (Line.StartsWith("  ok ")) Passed++;
            if (Line.StartsWith("  FAILED")) Failed++;
            if (!Line.EndsWith(" failed")) Console.WriteLine(Line);
        }

        Copy.WaitForExit();
        Check("the older pause was checked to the end", Copy.ExitCode == 0);
    }

    private static PerformanceStore NewStore()
    {
        PerformanceStore Made = PerformanceStore.Load();
        M.GetProperty("Store").SetValue(null, Made);
        return Made;
    }

    private static void Settings()
    {
        Console.WriteLine("\nSettings");

        PerformanceStore Store = NewStore();
        Check("off by default", !Store.AnyLiveFps && Store.GetLiveFps(1, out bool Kept) == null && !Kept);

        Store.SetLiveFps(1, 5, false);
        Check("on, with Performance Mode off", Store.AnyLiveFps && Store.GetLiveFps(1, out _) == 5 && !Store.AnyEnabled && Store.GetEffective(1) == null);
        Store.SetPreset(1, PerformancePreset.Balanced); Store.SetPreset(1, null);
        Check("a preset put on and off leaves it", Store.GetLiveFps(1, out _) == 5);
        Store.SetLiveFps(2, 500, true);
        Check("kept between 1 and 60", Store.GetLiveFps(2, out bool Two) == 60 && Two);
        Store.Save();
        File.WriteAllText("PerformanceSettings.json", File.ReadAllText("PerformanceSettings.json").Replace("\"LiveFps\": 5", "\"LiveFps\": -3"));
        Store = NewStore();
        Check("saved and read back, a wrong number is off instead of 1 FPS", Store.GetLiveFps(1, out _) == null && Store.GetLiveFps(2, out Two) == 60 && Two);
        Store.SetLiveFps(1, null, false); Store.SetLiveFps(2, null, true);
        Check("off leaves nothing behind", !Store.AnyLiveFps && Store.Accounts.Count == 0);

        Account A = NewAccount(1), B = NewAccount(2);
        PerformanceCardModel Card = new PerformanceCardModel();
        Card.Show(new[] { A, B });
        Check("the card starts off", Card.IsLiveFpsOn == false && !Card.LiveFpsWhileFocused);
        Card.IsLiveFpsOn = true; Card.LiveFpsValue = 3; Card.LiveFpsWhileFocused = true;
        Check("the card sets both accounts", Store.GetLiveFps(1, out bool One) == 3 && One && Store.GetLiveFps(2, out Two) == 3 && Two);
        Card.LiveFpsValue = 4;
        Check("a new number keeps the tick", Card.LiveFpsWhileFocused && Card.LiveFpsValue == 4);
        Card.IsLiveFpsOn = false;
        Check("off, and it remembers the number", !Store.AnyLiveFps && Card.LiveFpsValue == 4 && !Card.LiveFpsWhileFocused);

        // Only one of the two has a limit
        Store.SetLiveFps(2, 20, false); Card.Refresh(true);
        Check($"some of them limited: half ticked, and it says so ({Card.Note})", Card.IsLiveFpsOn == null && Card.AnyLiveFps && Card.LiveFpsValue == 20 && Card.Note.EndsWith("on for 1 of 2, at 20 FPS."));
        Card.LiveFpsValue = 30; Card.LiveFpsWhileFocused = true;
        Check("the number and the tick then change only that one", Store.GetLiveFps(1, out _) == null && Store.GetLiveFps(2, out Two) == 30 && Two && Card.LiveFpsWhileFocused);

        // The card itself, with its boxes
        Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        typeof(PerformanceCard).Assembly.GetType("RBX_Alt_Manager.UI.AppTheme").GetMethod("Apply", Any).Invoke(null, new object[] { Ours });
        PerformanceCard Drawn = new PerformanceCard { Width = 290, Height = 640 };
        Drawn.Show(new[] { A, B });
        Drawn.Measure(new Size(290, 640)); Drawn.Arrange(new Rect(0, 0, 290, 640)); Drawn.UpdateLayout();
        NumberBox Box = Find<NumberBox>(Drawn).Single();
        CheckBox Tick = Find<CheckBox>(Drawn).Single(Each => (string)Each.Content == "Live FPS limit");
        TextBlock Warning = Find<TextBlock>(Drawn).Single(Each => Each.Text.StartsWith("Pauses Roblox"));
        Check("some of them limited: the box, the half tick and the warning show", Box.IsEnabled && Tick.IsChecked == null && Warning.Visibility == Visibility.Visible);
        typeof(CheckBox).GetMethod("OnToggle", Any).Invoke(Tick, null); // a click
        Check("a click then turns it off for all", !Store.AnyLiveFps);
        Drawn.Show(new[] { A }); Drawn.UpdateLayout();
        Check("off: the box waits for the tick, no warning", !Box.IsEnabled && Tick.IsChecked == false && Warning.Visibility == Visibility.Collapsed);
        typeof(CheckBox).GetMethod("OnToggle", Any).Invoke(Tick, null);
        Check("a click turns it on, with the last number", Store.GetLiveFps(1, out _) == 30 && Store.GetLiveFps(2, out _) == null);
        Store.SetLiveFps(1, 5, false); Drawn.Show(new[] { A });
        foreach ((string Typed, int Expected) in new[] { ("7", 7), ("0", 1), ("-5", 1), ("61", 60), ("99999999999999999999", 60), ("2.4", 2), ("7.5", 7), ("9", 9), ("", 9), ("-", 9), ("3,5", 0) })
        {
            Box.Text = Typed;
            typeof(NumberBox).GetMethod("Commit", Any).Invoke(Box, null); // as Enter does, or leaving it
            int? Saved = Store.GetLiveFps(1, out _);
            Check($"typed \"{Typed}\": shows {Box.Text}, saved {Saved}", Box.Text == Saved.ToString() && (Expected == 0 || Saved == Expected));
        }
        Store.SetLiveFps(1, null, false);
        Store.Save();

        static IEnumerable<X> Find<X>(DependencyObject In) where X : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(In); i++)
            {
                DependencyObject Each = VisualTreeHelper.GetChild(In, i);
                if (Each is X Hit) yield return Hit;
                foreach (X Deeper in Find<X>(Each)) yield return Deeper;
            }
        }
    }

    /// <summary>The Performance card with the limit on, as it looks in the sidebar.</summary>
    private static void Draw(string To)
    {
        PerformanceManager.Store.SetLiveFps(1, 5, false);
        PerformanceCard Card = new PerformanceCard { Width = 290, Height = 640 };
        Card.Show(new[] { NewAccount(1) });
        Card.Measure(new Size(290, 640)); Card.Arrange(new Rect(0, 0, 290, 640)); Card.UpdateLayout();
        Application.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

        RenderTargetBitmap Drawn = new RenderTargetBitmap(290, 640, 96, 96, PixelFormats.Pbgra32);
        DrawingVisual Behind = new DrawingVisual();
        using (DrawingContext Paint = Behind.RenderOpen()) Paint.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, 290, 640));
        Drawn.Render(Behind); Drawn.Render(Card);
        PngBitmapEncoder Png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(Drawn) } };
        using (FileStream Out = File.Create(To)) Png.Save(Out);
        PerformanceManager.Store.SetLiveFps(1, null, false);
    }

    private static Account NewAccount(long Id)
    {
        Account Made = new Account { RobloxId = Id, Username = $"Player{Id}_real", TrackerId = (9000 + Id).ToString(), SignInWorked = true };
        return Made;
    }

    /// <summary>What Performance Mode's pass decides, on a stand-in it is told is a game.</summary>
    private static void Pass()
    {
        Console.WriteLine("\nPerformance Mode's pass");

        typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));
        PerformanceStore Store = NewStore();
        Account Owner = NewAccount(5);
        AccountManager.ListedAccounts = new List<Account> { Owner };
        IDictionary Instances = (IDictionary)M.GetField("Instances", Any).GetValue(null);

        using Game One = Game.Open(60, 3, "window");
        object Of = Activator.CreateInstance(I, true);
        void Put(string Name, object Value) => I.GetField(Name, Any).SetValue(Of, Value);
        Put("Pid", One.Pid); Put("StartTime", One.StartTime); Put("AgeFrom", One.StartTime); Put("Account", Owner); Put("GameClient", true); Put("Window", One.Window);
        Instances[One.Pid] = Of;

        string Look(double Age = 60, IntPtr Focused = default)
        {
            Put("Status", "Off");
            M.GetMethod("LimitFps", Any).Invoke(null, new object[] { Of, One.StartTime.AddSeconds(Age), Focused });
            return (string)I.GetField("Status", Any).GetValue(Of);
        }
        bool Limited() => Clients.Contains(One.Pid);

        Check("no limit set: nothing", Look() == "Off" && !Limited());
        Store.SetLiveFps(5, 1, false);
        Check("not in its first 20 seconds: " + Look(12.5), Look(12.5) == "Off · live 1 FPS limit starts in 8s" && !Limited());
        Check("then it starts", Look(20.1) == "Off · live limit about 1 FPS" && Limited() && Soon(() => IsPaused(One.Pid)));
        Check("lifts while its window is in use", Look(60, One.Window).EndsWith("lifted while the window is in use") && !IsPaused(One.Pid));
        Store.SetLiveFps(5, 1, true);
        Check("stays when asked to", Look(60, One.Window).EndsWith("about 1 FPS") && Soon(() => IsPaused(One.Pid)));

        AccountManager.ListedAccounts.Clear();
        Check("account removed: runs", Look() == "Off" && !Limited() && !IsPaused(One.Pid));
        AccountManager.ListedAccounts.Add(Owner);
        Check("removal undone: limited again", Look().EndsWith("about 1 FPS") && Soon(() => IsPaused(One.Pid)));

        Put("GameClient", false);
        Check("not a game client: never", Look() == "Off" && !Limited() && !IsPaused(One.Pid));
        Put("GameClient", true); Put("Window", IntPtr.Zero);
        Check("no window yet: waits", Look().EndsWith("once the game has a window") && !Limited());
        Put("Window", One.Window);

        Put("LaunchSignature", "10|1|x"); Store.SetLiveFps(5, 30, false);
        Check("launched with a 10 FPS cap, limit 30: the lower one counts", Look().EndsWith("not needed (it runs at 10 FPS or less)") && Soon(() => !Working));
        Store.SetLiveFps(5, 2, false);
        Check("and with limit 2 that one does", Look().EndsWith("about 2 FPS") && Soon(() => IsPaused(One.Pid)));

        Put("Restarting", true);
        Remove(One); // as Restart does
        Look();
        Check("being restarted: not put back on", !Limited() && !IsPaused(One.Pid));
        Put("Restarting", false);

        Look(); Soon(() => IsPaused(One.Pid));
        Store.SetLiveFps(5, null, false);
        Check("switched off: runs", Look() == "Off" && !Limited() && !IsPaused(One.Pid));

        Store.SetLiveFps(5, 1, false); Look(); Soon(() => IsPaused(One.Pid));
        Store.SetLiveFps(5, null, false);
        Load("WindowNames").GetField("StartupCleanup", Any).SetValue(null, false); // the pass must not get as far as looking for Roblox
        // Never without this: it would look at every open Roblox, also a real one
        if (Store.AnyLiveFps || Store.AnyEnabled || Store.MuteUsed || (bool)Load("WindowNames").GetProperty("Enabled", Any).GetValue(null) || (bool)Load("WindowNames").GetProperty("AnyApplied", Any).GetValue(null) || PerformanceManager.UiOpen) throw new InvalidOperationException("The pass would look for Roblox");
        M.GetMethod("Tick", Any).Invoke(null, null); // nothing is wanted any more: everything is let go
        Check("the last setting switched off: the next pass lets it go", Instances.Count == 0 && !Limited() && !IsPaused(One.Pid));

        // Presets and the main account, through the whole of the pass's decision
        MethodInfo Decide = M.GetMethods(Any).Single(Each => Each.Name == "Evaluate" && Each.GetParameters().Length == 3);
        void Whole() => Decide.Invoke(null, new object[] { Of, One.StartTime.AddSeconds(60), IntPtr.Zero });
        Put("LaunchSignature", null);
        Instances[One.Pid] = Of;
        Store.SetLiveFps(5, 1, false);
        string At(double Age, IntPtr Focused) { Decide.Invoke(null, new object[] { Of, One.StartTime.AddSeconds(Age), Focused }); return (string)I.GetField("Status", Any).GetValue(Of); }
        const string InUse = "lifted while the window is in use";
        Check("in use, then something else in front for a moment: still lifted", At(60, One.Window).EndsWith(InUse) && At(61.5, IntPtr.Zero).EndsWith(InUse) && !IsPaused(One.Pid));
        Check("for longer: limited again", At(63.5, IntPtr.Zero).EndsWith("about 1 FPS") && Soon(() => IsPaused(One.Pid)));
        Put("LastInFront", default(DateTime));
        bool Stays = true;
        foreach (Action Change in new Action[] { () => Store.SetPreset(5, PerformancePreset.Balanced), () => Store.SetPreset(5, PerformancePreset.Background), () => Store.SetMain(5, true), () => Store.SetMain(6, true), () => Store.SetMain(6, false), () => Store.SetPreset(5, PerformancePreset.Off) })
        {
            Change(); Whole();
            Stays &= Limited() && Soon(() => IsPaused(One.Pid));
            long Shown = One.Frames; // counted by the game itself: looking whether it is paused misses most of the 12 ms a second it runs
            Stays &= Soon(() => One.Frames > Shown) && Soon(() => IsPaused(One.Pid));
        }
        Check("a preset or the main account changes while paused: the limit goes on, pausing and resuming", Stays);
        Soon(() => IsPaused(One.Pid));
        Store.SetLiveFps(5, null, false); Whole();
        Check("switched off after that: runs", !Limited() && !IsPaused(One.Pid) && One.Fps(1200) > 20);

        // Account Control waits for its script: under a low limit it would never get to load
        Store.SetLiveFps(5, 1, false);
        Type Server = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Hive.HiveServer", true), Controlled = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Hive.ControlledAccount", true);
        object Under = RuntimeHelpers.GetUninitializedObject(Controlled);
        Controlled.GetField("Listing", Any).SetValue(Under, Owner);
        Controlled.GetField("_AutoRelaunch", Any).SetValue(Under, true);
        FieldInfo Status = Controlled.GetField("_IsOnline", Any);
        Status.SetValue(Under, false);
        IList All = (IList)Server.GetField("Accounts", Any).GetValue(null);
        All.Add(Under);
        Check("Account Control off: limited", Look().EndsWith("about 1 FPS") && Limited());
        Server.GetProperty("Running").SetValue(null, true);
        Check("on, waiting for its script: runs", Look().EndsWith("starts once its script has connected") && !Limited() && !IsPaused(One.Pid));
        Check("but not for ever", Look(181).EndsWith("about 1 FPS") && Limited());
        Remove(One);
        Status.SetValue(Under, true);
        Check("connected: limited", Look().EndsWith("about 1 FPS") && Limited());
        Status.SetValue(Under, false);
        Controlled.GetField("LastSign", Any).SetValue(Under, One.Process.StartTime.AddSeconds(200)); // Look counts from its start
        Check("a teleport long after its start (the script is gone for a moment): runs until it is back", Look(300).EndsWith("starts once its script has connected") && !Limited() && !IsPaused(One.Pid));
        Check("but not for ever either", Look(381).EndsWith("about 1 FPS") && Limited());
        Server.GetProperty("Running").SetValue(null, false);
        All.Clear();
        Remove(One);
        Store.SetLiveFps(5, null, false);

        // Roblox's background process, playing a launch that was handed to it
        Type Background = Load("RobloxBackground"), Adoption = Background.GetNestedType("Adoption", Any);
        IDictionary Adopted = (IDictionary)Background.GetField("Adoptions", Any).GetValue(null);
        object Handed = RuntimeHelpers.GetUninitializedObject(Adoption);
        foreach ((string Name, object Value) in new (string, object)[] { ("Process", Process.GetProcessById(One.Pid)), ("AccountId", 5L), ("Tracker", "9005"), ("At", DateTime.Now) })
        {
            if (Adoption.GetField(Name, Any) is FieldInfo Field) Field.SetValue(Handed, Value);
            else Adoption.GetProperty(Name, Any).SetValue(Handed, Value);
        }
        Adopted[One.Pid] = Handed;
        Instances[One.Pid] = Of;
        Store.SetLiveFps(5, 1, false);
        Check("Roblox's background process: never, not even while it plays", Look() == "Off" && !Limited());
        Adopted.Clear();

        // The Watcher closes one that never joined a game, 90 seconds after its start and more
        using (Game Loading = Game.Open(60, 3))
        using (FileStream Written = File.Create("made-up.log"))
        {
            Type Watched = Load("WatchedClient"), Watcher = Load("ClientWatcher");
            object Its = RuntimeHelpers.GetUninitializedObject(Watched);
            void Set(string Name, object Value) => Watched.GetField(Name, Any).SetValue(Its, Value);
            Set("Client", Loading.Process); Set("Log", Written); Set("Reading", new object()); Set("LostGame", Activator.CreateInstance(Load("LostGameDetector"), true));
            Set("OutSince", DateTime.UtcNow.AddSeconds(50)); // its start plus 90
            System.Timers.Timer Reads = (System.Timers.Timer)Watcher.GetProperty("ReadTimer", Any).GetValue(null);
            Reads.Start();
            void Watch() { Set("LastRead", Environment.TickCount64); Watched.GetMethod("CheckConnection", Any).Invoke(Its, null); }

            Limit(Loading, 1);
            Soon(() => Holding(Loading));
            Set("OutSince", null); Watch();
            Check("the Watcher: in a game, stays limited", (long)F(Clients[Loading.Pid], "RunUntil") == 0 && Soon(() => IsPaused(Loading.Pid))); // a limited one runs for a moment each second as well
            Set("OutSince", DateTime.UtcNow.AddSeconds(50)); Watch();
            Check("not in its first game yet: runs, so it can load", !IsPaused(Loading.Pid) && Loading.Fps(1200) > 20);
            Reads.Stop();
            Remove(Loading);
        }

        using (Game Frozen = Game.Open(60, 3, "hang"))
        {
            Put("Pid", Frozen.Pid); Put("StartTime", Frozen.StartTime); Put("Window", Frozen.Window);
            Instances.Clear(); Instances[Frozen.Pid] = Of;
            [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr Window);
            M.GetMethod("LimitFps", Any).Invoke(null, new object[] { Of, Frozen.StartTime.AddSeconds(60), IntPtr.Zero });
            bool Hung = Soon(() => IsHungAppWindow(Frozen.Window), 9000);
            M.GetMethod("LimitFps", Any).Invoke(null, new object[] { Of, Frozen.StartTime.AddSeconds(60), IntPtr.Zero });
            Check("one Windows calls \"not responding\" is let run to catch up", Hung && !IsPaused(Frozen.Pid) && Frozen.Fps(1500) > 20);
            Remove(Frozen);
        }

        Instances.Clear();
    }

    /// <summary>Another copy of the app limits a stand-in, and ends in every way there is while that one is paused.</summary>
    private static void AfterTheApp()
    {
        Console.WriteLine("\nThe app ends while it holds one paused");

        // Two copies of the app (two folders, or a test build next to the real one): each lets it run about 12 ms a second, hardly ever at the same moment
        using (Game One = Game.Open(60, 3))
        using (Process First = StartApp("wait", One, false))
        {
            bool Was = First.StandardOutput.ReadLine() == "paused";
            string Why = Limit(One, 1);
            double Rate = One.Fps(5000);
            Check($"another copy of the app already limits it: this one doesn't ({Why}), {Rate:0.0} FPS", Was && Why == "another copy of the app is limiting Roblox" && !Working && Rate > 0.5);
            First.Kill(); First.WaitForExit();
            Recover();
            Check("that one is killed: it runs", !IsPaused(One.Pid) && One.Fps(1200) > 20);
            Check("and this one takes over at its next pass", Limit(One, 1) == null && Soon(() => IsPaused(One.Pid)));
            Remove(One);
            Soon(() => !Working);
        }

        foreach ((string How, bool Old) in new[] { ("exit", false), ("exit", true), ("crash", false), ("crash", true), ("kill", false), ("kill", true), ("hang", false), ("hang", true), ("frozen", false) })
        {
            if (Entry.OlderWindows && !Old) continue;

            using Game One = Game.Open(60, 3);
            using Process App = StartApp(How, One, Old);
            string Said = App.StandardOutput.ReadLine();
            bool Was = Said == "paused";
            if (How == "kill") { Was &= IsPaused(One.Pid); App.Kill(); }
            if (How == "frozen") { Freeze(App.Handle); Was &= Soon(() => IsPaused(App.Id)); App.Kill(); } // by another program, then ended with Task Manager
            App.StandardError.ReadToEndAsync();
            Was &= App.WaitForExit(10000);
            Thread.Sleep(50);

            string Name = $"{How}{(Old ? ", older Windows" : "")}";

            if ((How == "kill" || How == "hang") && Old)
            {
                Check($"{Name}: it is left paused, and written down ({Said})", Was && IsPaused(One.Pid) && File.Exists(FileName));

                string Written = File.ReadAllText(FileName);
                File.WriteAllText(FileName, Written.Replace("\"Created\":", "\"Created\":1"));
                Recover();
                Check("another start time in the file: not touched, and the file goes", IsPaused(One.Pid) && !File.Exists(FileName));

                File.WriteAllText(FileName, Written);
                Recover("RobloxPlayerBeta");
                Check("a program that is not called Roblox: not touched, whatever the file says", IsPaused(One.Pid) && !File.Exists(FileName));

                File.WriteAllText(FileName, Written);
                Recover();
                Check("the next start resumes it, and the file goes", !IsPaused(One.Pid) && One.Fps(500) > 20 && !File.Exists(FileName));
            }
            else
            {
                Check($"{Name}: it runs again at once ({Said})", Was && !IsPaused(One.Pid) && One.Fps(500) > 20);
                Check("and there is no file", !File.Exists(FileName));
                Recover();
                Check("the next start finds nothing to do", !File.Exists(FileName) && One.Fps(300) > 20);
            }
        }
    }

    private static Process StartApp(string How, Game On, bool Old) => Process.Start(new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { AppDir, "app", How, On.Pid.ToString(), Old ? "old" : "new" } });

    // Only one copy of the app on a PC limits Roblox. These copies agree on that among themselves, and not with the one the user may be playing with
    private static void OwnName()
    {
        const string Kept = "RAMLiveFpsTestName"; // the copies started from here get it too

        if (Environment.GetEnvironmentVariable(Kept) == null) Environment.SetEnvironmentVariable(Kept, "RAMLiveFpsTest-" + Guid.NewGuid().ToString("N"));

        T.GetField("OnlyCopyName", Any).SetValue(null, Environment.GetEnvironmentVariable(Kept));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int AsApp(string[] Args)
    {
        OwnName();

        string How = Args[2];
        using Process Target = Process.GetProcessById(int.Parse(Args[3]));
        Game One = new Game(Target.Id, Target.StartTime.ToUniversalTime());

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);
        if (How == "exit") AppDomain.CurrentDomain.ProcessExit += (s, e) => M.GetMethod("Shutdown").Invoke(null, null); // as PerformanceManager.Start does, which would also start looking for Roblox

        Limit(One, 1);
        if (Args[4] == "old") UseOldPause(One.Pid);
        Console.WriteLine(Soon(() => Holding(One)) ? "paused" : "never paused");

        if (How == "exit") Environment.Exit(0);
        if (How == "hang") // exits, while a pause doesn't return
        {
            using ManualResetEventSlim Held = new ManualResetEventSlim();
            new Thread(() =>
            {
                object Gate = T.GetField("Gate", Any).GetValue(null);

                // It runs for a moment every second: hanging just then would leave it running, and there would be nothing to check
                for (Monitor.Enter(Gate); !IsPaused(One.Pid); Monitor.Enter(Gate)) { Monitor.Exit(Gate); Thread.Sleep(20); }

                Held.Set();
                Thread.Sleep(Timeout.Infinite);
            }) { IsBackground = true }.Start();
            Held.Wait();
            M.GetMethod("Shutdown").Invoke(null, null);
            Environment.Exit(0);
        }
        if (How == "crash") new Thread(() => throw new InvalidOperationException("made up for the test")).Start();

        Thread.Sleep(15000);
        return 0;
    }

    [DllImport("ntdll.dll", EntryPoint = "NtSuspendProcess")] private static extern int Freeze(IntPtr Process);

    private static void BadFiles()
    {
        Console.WriteLine("\nA damaged file");

        foreach (string Text in new[] { "", "null", "{", "[null]", "[{\"Pid\":4,\"Created\":0}]", "[{\"Pid\":-1}]", "{\"Pid\":1}", "[{\"Pid\":\"x\"}]", "[{\"Pid\":99999999999999999999}]", "[{\"Pid\":4,\"Created\":99999999999999999999}]" })
        {
            File.WriteAllText(FileName, Text);
            Exception Threw = null;
            try { Recover(); } catch (Exception x) { Threw = x; }
            Check($"\"{Text}\": nothing happens, and it goes", Threw == null && !File.Exists(FileName));
        }
    }

    private static void StopAll()
    {
        Console.WriteLine("\nThe app closes");

        using Game One = Game.Open(60, 3), Two = Game.Open(60, 3);
        Limit(One, 1); Limit(Two, 1);
        Soon(() => Holding(One) && Holding(Two));
        M.GetMethod("Shutdown").Invoke(null, null);
        Check("every one runs, and nothing is left", !IsPaused(One.Pid) && !IsPaused(Two.Pid) && Clients.Count == 0 && !File.Exists(FileName) && Soon(() => !Working));
        Check("a pass that was still going can't start one", Limit(One, 1) == "the app is closing" && Clients.Count == 0 && One.Fps(300) > 20);
    }

    #endregion

    private static void Measure()
    {
        Process Self = Process.GetCurrentProcess();
        List<Game> Open = Enumerable.Range(0, 20).Select(i => Game.Open(60, 2, "threads")).ToList();
        Thread.Sleep(2000);

        Console.WriteLine($"20 stand-ins with about {Process.GetProcessById(Open[0].Pid).Threads.Count} threads each, 5 seconds a line. Processor time of the app is in percent of one core.");

        foreach (int Fps in new[] { 0, 1, 5, 10, 30 })
            foreach (bool Old in Fps == 0 ? new[] { false } : new[] { false, true })
            {
                if (Fps > 0) foreach (Game Each in Open) { Limit(Each, Fps); if (Old) UseOldPause(Each.Pid); }
                Thread.Sleep(1500);
                Self.Refresh();
                TimeSpan Before = Self.TotalProcessorTime;
                long Allocated = GC.GetTotalAllocatedBytes(true);
                long[] Frames = Open.Select(Each => Each.Frames).ToArray();
                double Games = Open.Sum(Each => { Each.Process.Refresh(); return Each.Process.TotalProcessorTime.TotalMilliseconds; });
                Stopwatch Took = Stopwatch.StartNew();
                Thread.Sleep(5000);
                double Seconds = Took.Elapsed.TotalSeconds;
                Self.Refresh();
                double Cost = (Self.TotalProcessorTime - Before).TotalMilliseconds / Seconds / 10;
                long Bytes = GC.GetTotalAllocatedBytes(true) - Allocated;
                double[] Rates = Open.Select((Each, i) => (Each.Frames - Frames[i]) / Seconds).ToArray();
                double GamesNow = Open.Sum(Each => { Each.Process.Refresh(); return Each.Process.TotalProcessorTime.TotalMilliseconds; });
                Console.WriteLine($"{(Fps == 0 ? "no limit" : Fps + " FPS"),-9}{(Old ? "older Windows" : ""),-14} app {Cost,5:0.00}%  {Bytes / 1024.0 / Seconds,6:0.0} KB/s  stand-ins {(GamesNow - Games) / Seconds / 10,6:0}%  real FPS {Rates.Min():0.0} to {Rates.Max():0.0}, average {Rates.Average():0.0}");
                foreach (Game Each in Open) Remove(Each);
            }

        Game.CloseAll();
    }
}

/// <summary>A stand-in for a game: draws "frames" at its own rate, as an engine does (a late one at once, the next a full frame later).</summary>
internal sealed class Game : IDisposable
{
    private static readonly List<Game> All = new List<Game>();

    public readonly int Pid;
    public readonly DateTime StartTime;
    public readonly Process Process;
    public IntPtr Window { get; private set; }
    private readonly MemoryMappedFile Shared;
    private readonly MemoryMappedViewAccessor View;

    public Game(int Pid, DateTime StartTime) { this.Pid = Pid; this.StartTime = StartTime; }

    private Game(string Arguments, string Program)
    {
        string Name = "RAMLiveFps" + Guid.NewGuid().ToString("N");
        Shared = MemoryMappedFile.CreateNew(Name, 64);
        View = Shared.CreateViewAccessor();
        Process = Process.Start(new ProcessStartInfo(Program ?? Environment.ProcessPath, $"game {Name} {Environment.ProcessId} {Arguments}") { UseShellExecute = false });
        Pid = Process.Id;
        StartTime = Process.StartTime.ToUniversalTime();
        All.Add(this);
    }

    public static Game Open(int Fps, int WorkMs, string Extra = "", string Program = null)
    {
        Game Opened = new Game($"{Fps} {WorkMs} {Extra}", Program);
        Runner.Soon(() => Opened.Frames > 5, 8000);
        Opened.Window = (IntPtr)Opened.View.ReadInt64(8);
        return Opened;
    }

    public long Frames => View.ReadInt64(0);
    public double Fps(int Ms) { long Before = Frames; Stopwatch Took = Stopwatch.StartNew(); Thread.Sleep(Ms); return (Frames - Before) / Took.Elapsed.TotalSeconds; }

    public void Dispose()
    {
        if (Process == null) return;
        try { if (!Process.HasExited) { Process.Kill(); Process.WaitForExit(2000); } } catch (InvalidOperationException) { }
        All.Remove(this);
        Process.Dispose(); View.Dispose(); Shared.Dispose();
    }

    public static void CloseAll() { foreach (Game Each in All.ToArray()) Each.Dispose(); }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetKernelObjectSecurity(IntPtr Handle, int What, byte[] Descriptor);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint Ms);

    private sealed class Quiet : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override System.Windows.Forms.CreateParams CreateParams { get { System.Windows.Forms.CreateParams Made = base.CreateParams; Made.ExStyle |= 0x08000000 | 0x80; return Made; } } // never takes the focus, not in the taskbar
        protected override void OnFormClosed(System.Windows.Forms.FormClosedEventArgs e) => Environment.Exit(7);
    }

    public static void Play(string[] Args)
    {
        using MemoryMappedFile Shared = MemoryMappedFile.OpenExisting(Args[1]);
        using MemoryMappedViewAccessor View = Shared.CreateViewAccessor();
        using Process Parent = Process.GetProcessById(int.Parse(Args[2]));
        double Frame = Stopwatch.Frequency / double.Parse(Args[3]), Busy = Stopwatch.Frequency / 1000.0 * double.Parse(Args[4]);
        string Extra = Args.Length > 5 ? Args[5] : "";

        timeBeginPeriod(1);

        if (Extra == "threads") for (int i = 0; i < 90; i++) new Thread(() => Thread.Sleep(Timeout.Infinite), 128 * 1024) { IsBackground = true }.Start();

        if (Extra == "refuse") // nobody may pause it, nor change its rights
        {
            byte[] Rights = new byte[256];
            RawSecurityDescriptor Made = new RawSecurityDescriptor("D:(A;;0x101001;;;WD)"); // end it, wait for it, ask its times
            Made.GetBinaryForm(Rights, 0);
            if (!SetKernelObjectSecurity(Process.GetCurrentProcess().Handle, 4, Rights)) return;
        }

        Quiet Window = null;
        if (Extra == "window") Window = Show(View);
        byte[] Memory = Extra == "client" ? GC.AllocateUninitializedArray<byte>(400 << 20) : null;
        if (Memory != null) { Array.Fill(Memory, (byte)1); Window = Show(View); Window.Text = "Roblox"; }
        if (Extra == "hang") new Thread(() => { Show(View); Thread.Sleep(Timeout.Infinite); }) { IsBackground = true }.Start(); // a window nobody answers for

        long Until = Environment.TickCount64 + 120_000;

        while (Environment.TickCount64 < Until && !Parent.WaitForExit(0))
        {
            long Began = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - Began < Busy) Thread.SpinWait(50);
            if (Window != null) System.Windows.Forms.Application.DoEvents();
            View.Write(0, View.ReadInt64(0) + 1);
            while (Stopwatch.GetTimestamp() - Began < Frame) Thread.Sleep(1);
        }
    }

    private static Quiet Show(MemoryMappedViewAccessor View)
    {
        Quiet Made = new Quiet { Text = "Stand-in", Width = 200, Height = 120, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Left = 20, Top = 20 };
        Made.Show();
        View.Write(8, (long)Made.Handle);
        return Made;
    }
}
