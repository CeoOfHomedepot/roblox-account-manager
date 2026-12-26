using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for the PC check and what came with it. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();

    [STAThread]
    private static int Main(string[] Args)
    {
        if (Args[0] == "-spin") { for (int At = 1; At < 4; At++) new Thread(() => { while (true) { } }) { IsBackground = true }.Start(); Thread.Sleep(30000); return 0; } // a busy stand-in, see Caps

        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Args.Length > 1 && Args[1] == "-look" ? Look() : Args.Length > 1 && Args[1] == "-thispc" ? ThisPc(Args.Contains("-admin")) : Args.Length > 1 && Args[1] == "-admin" ? SamePageFile() : Args.Length > 2 && Args[1] == "-live" ? Live(int.Parse(Args[2]), Args.Contains("-tuning")) : Run(Args.Length > 1 ? Path.GetFullPath(Args[1]) : null);
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Look()
    {
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(PcCheck).Assembly), Log);
        typeof(PcCheck).GetField("FileName", Any).SetValue(null, Path.Combine(Path.GetTempPath(), "RAMPcCheckLook-" + Guid.NewGuid().ToString("N")));

        foreach (PcItem Each in PcCheck.Look()) Console.WriteLine($"[{Each.State}] {Each.Title} ({Each.Gain}): {Each.Found}");

        Console.WriteLine($"Graphics memory: {PcCheck.Pc.GraphicsMemory()} MB; board: {PcCheck.Pc.Board()}; battery: {PcCheck.Pc.HasBattery}");
        foreach (log4net.Core.LoggingEvent Each in Log.GetEvents()) Console.WriteLine("log: " + Each.RenderedMessage);
        return 0;
    }

    /// <summary>This PC, with a second graphics card made up, so its choice can be tried too.</summary>
    private sealed class TwoCards : PcSystem
    {
        public override List<PcGraphics> Graphics() { List<PcGraphics> All = base.Graphics(); All.Add(new PcGraphics { Name = "Intel(R) UHD Graphics 630", Id = "PCI" }); return All; }
        public override List<string> RobloxPrograms() => new List<string> { @"C:\RAM test\RobloxPlayerBeta.exe" };
    }

    /// <summary>
    /// The estimate, measuring and automatic tuning on the Roblox windows that are open now: exactly as many as said, so none
    /// that is not meant to be part of it is touched. Knows them only by their launch id: no account data is read.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Live(int Expected, bool OnlyTuning)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPcCheckLive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        typeof(PcCheck).GetField("FileName", Any).SetValue(null, Path.Combine(Work, "PcFixes.json"));
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(PcCheck).Assembly), Log);
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\n");
        AccountManager.LoadSettings();

        Type M = typeof(PerformanceManager), Clients = typeof(PcCheck).Assembly.GetType("RBX_Alt_Manager.Classes.RobloxClients"), Back = typeof(PcCheck).Assembly.GetType("RBX_Alt_Manager.Classes.RobloxBackground");
        Dictionary<int, string> Lines = (Dictionary<int, string>)Clients.GetMethod("CommandLines", Any).Invoke(null, new object[] { "RobloxPlayerBeta" });
        List<int> Pids = Lines.Where(Each => (bool)Back.GetMethod("IsGameClient", Any).Invoke(null, new object[] { Each.Key, Each.Value })).Select(Each => Each.Key).OrderBy(Each => Each).ToList();
        Console.WriteLine($"{Pids.Count} games open");
        if (Pids.Count != Expected || Expected < 2) { Console.WriteLine($"Expected {Expected}: nothing was touched."); return 1; }

        AccountManager.ListedAccounts = Pids.Select((Pid, At) => new Account { Username = "Game" + (At + 1), RobloxId = At + 1, Alias = "", Description = "", SignInCookie = "made-up", TrackerId = (string)Back.GetMethod("TrackerOf", Any).Invoke(null, new object[] { Pid, Lines[Pid] }) }).ToList();
        File.WriteAllText("PerformanceSettings.json", "{\"StartDelayUpdated\":true,\"FastFlagsAdded\":true,\"PausedLightingRemoved\":true,\"LeftoverFlagsCleaned\":true}");
        PerformanceManager.Start();
        PerformanceStore Store = PerformanceManager.Store;
        PerformanceManager.UiOpen = true;

        long Mask(int Pid) { using Process Of = Process.GetProcessById(Pid); return (long)Of.ProcessorAffinity; }
        double Cpu(IEnumerable<int> Of, int Ms) { List<int> All = Of.ToList(); double Sum() => All.Sum(Pid => { using Process One = Process.GetProcessById(Pid); return One.TotalProcessorTime.TotalMilliseconds; }); double Start = Sum(); Stopwatch Time = Stopwatch.StartNew(); Thread.Sleep(Ms); return (Sum() - Start) / Time.ElapsedMilliseconds * 100 / Environment.ProcessorCount; }
        void Say(string Title, RoomEstimate Room) => Console.WriteLine($"{Title}: {Room.Running} running, {Room.More} more ({Room.Most} until memory is out), first out: {Room.Limit}; measured {Room.Measured}; each {Room.Each.Processor:0.0}% CPU, {Room.Each.Ram:0} MB RAM, {Room.Each.Reserved:0} MB reserved, {Room.Each.Video:0} MB video; PC {Room.Processor:0}% busy, {Room.FreeRam:0} MB free, {Room.RoomToReserve:0} MB to reserve");
        List<long> Before = Pids.Select(Mask).ToList();
        Console.WriteLine("cores before: " + string.Join(" ", Before.Select(Each => Each.ToString("X"))));

        try
        {
            Thread.Sleep(5000);
            Check("every game is matched", PerformanceManager.Snapshot().Count(Each => !Each.Unmatched) == Expected);

            PerformanceSettings None() => new PerformanceSettings { Priority = ProcessPriorityClass.Normal, GpuPriority = GpuPriorityLevel.Normal, LowMemoryPriority = false, LowIoPriority = false, CpuCapEnabled = false, PauseWhileFocused = false, TrimRam = false, EfficiencyMode = false, LowGraphicsOnLaunch = false, FpsCapOnLaunch = false };
            void Unlimited(IEnumerable<int> Of) { foreach (int Id in Of) { Store.SetCustom(Id, None()); Store.SetPreset(Id, PerformancePreset.Custom); } PerformanceManager.SettingsChanged(); }
            string Masks() => string.Join(" ", Pids.Select(Each => Mask(Each).ToString("X")));

            if (!OnlyTuning)
            {
                // No limits, then with
                Unlimited(Enumerable.Range(1, Expected)); // another manager's limits come off too, all but a cap it put on
                Thread.Sleep(8000);
                RoomEstimate Free = PcRoom.Estimate(4000);
                Say("No limits", Free);
                Console.WriteLine("  cores " + Masks());
                foreach (int Id in Enumerable.Range(1, Expected)) { Store.SetPreset(Id, null); Store.SetCustom(Id, null); }

                Store.SetMain(1, true);
                PerformanceManager.SettingsChanged();
                Thread.Sleep(8000);
                foreach (PerformanceInstanceInfo Each in PerformanceManager.Snapshot()) Console.WriteLine($"  game {Each.AccountId}: {Each.Status}; held back {Each.Limited}; as set {Each.AsSet}; {Each.CpuPercent:0.0}% CPU, {Each.RamMB} MB");
                Check("background games are on their few cores, the main one on the others: " + Masks(), Mask(Pids[0]) == 0xFFF && Pids.Skip(1).All(Each => Mask(Each) == 0xF000));
                RoomEstimate Held = PcRoom.Estimate(4000);
                Say("Main + background", Held);
                Check("background games cost less than unlimited ones", Held.Each.Processor < Free.Each.Processor && Held.Each.Ram <= Free.Each.Ram);

                System.Threading.Tasks.Task<Savings> Measuring = SavingsTest.Run(Text => Console.WriteLine("  " + Text), CancellationToken.None);
                Thread.Sleep((int)typeof(SavingsTest).GetField("FirstSeconds", Any).GetValue(null) * 1000 + 6000);
                Check("while measuring without, all cores are back", Pids.Skip(1).All(Each => Mask(Each) == 0xFFFF) && Mask(Pids[0]) == 0xFFF);
                Savings Found = Measuring.GetAwaiter().GetResult();
                Thread.Sleep(3000);
                Check("afterwards the limits are back", Pids.Skip(1).All(Each => Mask(Each) == 0xF000));
                Console.WriteLine($"Savings of {Found.Accounts}: CPU {Found.ProcessorWithout:0.0}% -> {Found.ProcessorWith:0.0}%, RAM {Found.RamWithout:0} -> {Found.RamWith:0} MB, card {Found.CardWithout:0.0}% -> {Found.CardWith:0.0}%");
            }
            else Store.SetMain(1, true);

            // Automatic tuning: background games without limits of their own, on a PC this test keeps full for a moment
            Store.AutoTune = true;
            Unlimited(Enumerable.Range(2, Expected - 1));
            PerformanceManager.SettingsChanged();
            Thread.Sleep(6000);
            double Loose = Cpu(Pids.Skip(1), 4000);
            bool Burn = true;
            // One more busy thread at a time until the PC is just full, as a main game that wants more and more: all at once would leave the background games nothing to give up
            void Busier() => new Thread(() => { while (Volatile.Read(ref Burn)) { } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
            int Burning = 0;
            int Highest = 0;
            for (int At = 0; At < 45 && Highest < 3; At++) {
                if (PerformanceManager.TuneLoad.Processor < 95 && Burning < Environment.ProcessorCount && At % 2 == 0) { Busier(); Burning++; if (At == 0) for (; Burning < 6; Burning++) Busier(); }
                Thread.Sleep(1000);
                Highest = Math.Max(Highest, PerformanceManager.TuneStep);
                if (At % 3 == 0) Console.WriteLine($"  {At} s: {Burning} busy threads, watching {PerformanceManager.TuneWatching}, processor {PerformanceManager.TuneLoad.Processor:0}%, games {string.Join(" ", PerformanceManager.Snapshot().OrderBy(Each => Each.AccountId).Select(Each => $"{Each.CpuPercent:0.0}"))}, step {PerformanceManager.TuneStep}");
            }
            Console.WriteLine($"PC full (processor {PerformanceManager.TuneLoad.Processor:0}%, card {PerformanceManager.TuneLoad.Card:0.0}%): step {PerformanceManager.TuneStep}, background games used {Loose:0.0}% before");
            foreach (PerformanceInstanceInfo Each in PerformanceManager.Snapshot()) Console.WriteLine($"  game {Each.AccountId}: {Each.Status}");
            Volatile.Write(ref Burn, false);
            Thread.Sleep(1500);
            double Tight = Cpu(Pids.Skip(1), 4000);
            Console.WriteLine($"Background games {Loose:0.0}% before, {Tight:0.0}% at step {PerformanceManager.TuneStep}");
            Check(Loose >= 8 ? "a full PC holds background games back" : "too little to win: nothing is held back", Loose >= 8 ? Highest > 0 && Tight < Loose : Highest == 0);
            Check("the main game is never held back", !PerformanceManager.Snapshot().First(Each => Each.AccountId == 1).Status.Contains("held back"));
            Store.AutoTune = false;
            PerformanceManager.SettingsChanged();
            Thread.Sleep(4000);
            Check("off gives it all back", PerformanceManager.TuneStep == 0 && !PerformanceManager.Snapshot().Any(Each => Each.Status.Contains("held back")));
        }
        finally
        {
            Store.AutoTune = false;
            Store.MainUserID = null;
            Store.Accounts.Clear();
            PerformanceManager.SettingsChanged();
            Thread.Sleep(4000);
            foreach ((int Pid, long Old) in Pids.Zip(Before)) try { using Process Of = Process.GetProcessById(Pid); if ((long)Of.ProcessorAffinity != Old) Of.ProcessorAffinity = (IntPtr)Old; } catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
        }

        foreach (log4net.Core.LoggingEvent Each in Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Warn)) Console.WriteLine("log: " + Each.RenderedMessage);
        Console.WriteLine($"{Passed} passed, {Failed} failed");
        Environment.CurrentDirectory = Path.GetTempPath();
        return Failed == 0 ? 0 : 1;
    }

    /// <summary>Writes the page file setting this PC already has, through the administrator prompt.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SamePageFile()
    {
        PcSystem Real = new PcSystem();
        string[] Files = Real.PageFiles();
        bool Written = Real.SetPageFiles(Files);
        Console.WriteLine($"{(Written ? "Written" : "NOT written")}; now {string.Join(";", Real.PageFiles())}, was {string.Join(";", Files)}");
        return Written && Real.PageFiles().SequenceEqual(Files) ? 0 : 1;
    }

    /// <summary>Real fixes and undos on this PC. Each setting is noted first and put back at the end, whatever happens.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThisPc(bool Admin)
    {
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(PcCheck).Assembly), Log);
        Records = Path.Combine(Path.GetTempPath(), "RAMPcCheckThisPc-" + Guid.NewGuid().ToString("N") + ".json");
        typeof(PcCheck).GetField("FileName", Any).SetValue(null, Records);

        PcSystem Real = PcCheck.Pc = new TwoCards();
        string Key = Recording.Split('|')[0], Name = Recording.Split('|')[1], GpuKey = Gpu.TrimEnd('|'), Program = Real.RobloxPrograms()[0];
        object Recorded = Real.UserValue(Key, Name), Any1 = Real.UserValue(Key, "AppCaptureEnabled"), Choice = Real.UserValue(GpuKey, Program);
        Guid? Plan = Real.PowerPlan(), Mode = Real.PowerMode();
        List<PcScreen> Screens = Real.Screens();
        string[] Files = Real.PageFiles();
        string State() => $"plan {Real.PowerPlan()}, mode {Real.PowerMode()}, recording {Real.UserValue(Key, Name) ?? "none"}/{Real.UserValue(Key, "AppCaptureEnabled") ?? "none"}, graphics {Real.UserValue(GpuKey, Program) ?? "none"}, screens {string.Join(" ", Real.Screens().Select(Each => $"{Each.Hz}/{Each.BestHz}"))}, page file {string.Join(";", Real.PageFiles())}";
        string Before = State();
        Console.WriteLine("Before: " + Before);

        void Try(string Id, Action MakeBad, Func<bool> Good, Func<bool> Bad)
        {
            MakeBad();
            Check(Id + ": found", Item(Id).State == PcState.Problem);
            string Wrong = PcCheck.Apply(Id);
            Check($"{Id}: fixed {Wrong}", Wrong == null && Good() && Item(Id).State == PcState.Fixed);
            Reload();
            Wrong = PcCheck.Undo(Id);
            Check($"{Id}: undone {Wrong}", Wrong == null && Bad());
            Console.WriteLine($"{Id} tried");
        }

        try
        {
            Try("recording", () => { Real.SetUserValue(Key, Name, 1); Real.SetUserValue(Key, "AppCaptureEnabled", 1); }, () => (int)Real.UserValue(Key, Name) == 0, () => (int)Real.UserValue(Key, Name) == 1);
            Try("graphics", () => { }, () => (string)Real.UserValue(GpuKey, Program) == "GpuPreference=2;", () => Real.UserValue(GpuKey, Program) == null);
            Try("power", () => Check("power saver can be set", Real.SetPowerPlan(Saver)), () => Real.PowerPlan() == Balanced, () => Real.PowerPlan() == Saver);
            Real.SetPowerPlan(Balanced);
            if (Real.SetPowerMode(new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"))) Try("power", () => { }, () => Real.PowerMode() == Guid.Empty, () => Real.PowerMode() != Guid.Empty);

            if (Screens.Any(Each => Each.BestHz > Each.Hz + 2))
                Try("refresh", () => { }, () => { Thread.Sleep(2500); PcCheck.KeepScreens(); return Real.Screens().All(Each => Each.Hz >= Each.BestHz - 2); }, () => { Thread.Sleep(1500); return Real.Screens().Select(Each => Each.Hz).SequenceEqual(Screens.Select(Each => Each.Hz)); });

            if (Admin) Check("the page file setting is written as administrator (the same value again)", Real.SetPageFiles(Files));
        }
        finally
        {
            Real.SetUserValue(Key, Name, Recorded);
            Real.SetUserValue(Key, "AppCaptureEnabled", Any1);
            Real.SetUserValue(GpuKey, Program, Choice);
            if (Mode != null) Real.SetPowerMode(Mode.Value);
            if (Plan != null) Real.SetPowerPlan(Plan.Value);
            foreach (PcScreen Each in Screens) if (Real.Screens().FirstOrDefault(Now => Now.Id == Each.Id) is PcScreen Now2 && Math.Abs(Now2.Hz - Each.Hz) > 1) Real.SetScreen(Each.Id, Each.Hz, true);
            File.Delete(Records);
        }

        string After = State();
        Console.WriteLine("After:  " + After);
        Check("everything is as it was", After == Before);
        foreach (log4net.Core.LoggingEvent Each in Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error)) Console.WriteLine("log: " + Each.RenderedMessage);
        Console.WriteLine($"{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    /// <summary>A PC that only exists here.</summary>
    private sealed class FakePc : PcSystem
    {
        public string[] Files = { @"?:\pagefile.sys" };
        public Guid Plan = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), Mode = Guid.Empty;
        public Dictionary<string, object> Values = new Dictionary<string, object>();
        public List<PcGraphics> Cards = new List<PcGraphics> { new PcGraphics { Name = "NVIDIA GeForce RTX 2070", Id = @"PCI\VEN_10DE", DriverDate = DateTime.Now.AddDays(-20) } };
        public List<PcScreen> Shown = new List<PcScreen> { new PcScreen { Id = "one", Output = "1", Name = "One", Width = 1920, Height = 1080, Hz = 144, BestHz = 144 } };
        public List<PcMemoryStick> Memories = new List<PcMemoryStick> { Stick(3200, 1600), Stick(3200, 1600) };
        public List<string> Programs = new List<string> { @"C:\v1\RobloxPlayerBeta.exe" };
        public long Free = 200000, Total = 1000000, Ram = 32000;
        public DateTime Booted = DateTime.UtcNow.AddHours(-5);
        public bool Refuse, Battery, Unplugged, HalfScreens;
        public int Writes, Kept;

        public static PcMemoryStick Stick(int Rated, int Running, int Type = 26) => new PcMemoryStick { Megabytes = 8192, Rated = Rated, Running = Running, Type = Type };

        public override PcMemory Memory() => new PcMemory { TotalRam = Ram, FreeRam = Ram / 2, CommitLimit = Ram + 8000, CommitUsed = Ram / 2 };
        public override string[] PageFiles() => Files;
        public override bool SetPageFiles(string[] New) { if (Refuse) return false; Writes++; Files = New; return true; }
        public override string SystemDrive => @"C:\";
        public override (long Free, long Total)? Space(string Drive) => (Free, Total);
        public override DateTime StartedAt => Booted;
        public override Guid? PowerPlan() => Plan;
        public override bool SetPowerPlan(Guid New) { if (Refuse) return false; Writes++; Plan = New; return true; }
        public override Guid? PowerMode() => Mode;
        public override bool SetPowerMode(Guid New) { Writes++; Mode = New; return true; }
        public override bool HasBattery => Battery;
        public override bool OnBattery => Unplugged;
        public override object UserValue(string Key, string Name) => Values.GetValueOrDefault(Key + "|" + Name);
        public override bool SetUserValue(string Key, string Name, object Value) { if (Refuse) return false; Writes++; if (Value == null) Values.Remove(Key + "|" + Name); else Values[Key + "|" + Name] = Value; return true; }
        public override List<PcGraphics> Graphics() => Cards;
        public override long GraphicsMemory() => 8192;
        public override List<PcMemoryStick> Sticks() => Memories;
        public override string Board() => "ASUSTeK COMPUTER INC. TEST BOARD";
        public override List<string> RobloxPrograms() => Programs;
        public override List<PcScreen> Screens() => Shown.Select(Each => new PcScreen { Id = Each.Id, Output = Each.Output, Name = Each.Name, Width = Each.Width, Height = Each.Height, Main = Each.Main, Hz = Each.Hz, BestHz = Each.BestHz }).ToList();
        public override string ScreenName(string Id) => Id == "two" ? null : "Name-" + Id;
        public override bool SetScreen(string Id, int Hz, bool Keep)
        {
            if (HalfScreens && Id != "one") return false;
            Writes++;
            if (Keep) Kept++;
            Shown.First(Each => Each.Id == Id).Hz = Hz;
            return true;
        }
    }

    private const string Recording = @"Software\Microsoft\Windows\CurrentVersion\GameDVR|HistoricalCaptureEnabled", Gpu = @"Software\Microsoft\DirectX\UserGpuPreferences|";
    private static readonly Guid Saver = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static string Records;
    private static FakePc Pc;

    private static FakePc Fresh()
    {
        if (File.Exists(Records)) File.Delete(Records);
        Reload();
        PcCheck.Pc = Pc = new FakePc();
        return Pc;
    }

    /// <summary>As after closing and opening the app.</summary>
    private static void Reload() => typeof(PcCheck).GetField("Loaded", Any).SetValue(null, null);

    private static PcItem Item(string Id) => PcCheck.Look().First(Each => Each.Id == Id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string Pictures)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPcCheckTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        Records = Path.Combine(Work, "PcFixes.json");
        typeof(PcCheck).GetField("FileName", Any).SetValue(null, Records);
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(PcCheck).Assembly), Log);

        try
        {
            PageFiles();
            PowerAndRecording();
            Graphics();
            Screens();
            Hardware();
            Damage();
            Room();
            Tuning();
            Caps();
            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.Contains("(expected)") && !Each.RenderedMessage.StartsWith("Could not read the PC fixes")).Select(Each => Each.RenderedMessage).ToArray();
            Check("no unexpected errors: " + string.Join(" | ", Errors), Errors.Length == 0);
            Pages(Pictures);
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (IOException x) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void PageFiles()
    {
        Fresh();
        Check("a managed page file is good", Item("pagefile").State == PcState.Good && !Item("pagefile").CanFix);
        Check("a good PC has no problems: " + string.Join(", ", PcCheck.Look().Where(Each => Each.State != PcState.Good).Select(Each => Each.Id)), PcCheck.Look().All(Each => Each.State == PcState.Good));
        Check("every item says what it is and how it helps", PcCheck.Look().All(Each => Each.What?.Length > 20 && Each.Helps?.Length > 20 && Each.Found?.Length > 5));

        Pc.Files = new string[0];
        PcItem None = Item("pagefile");
        Check("no page file is a high gain", None.State == PcState.Problem && None.Gain == PcGain.High && None.CanFix);
        Check("problems come first", PcCheck.Look()[0].Id == "pagefile");
        Check("it can be fixed", PcCheck.Apply("pagefile") == null && Pc.Files.SequenceEqual(new[] { @"?:\pagefile.sys" }));
        PcItem Now = Item("pagefile");
        Check("then it is fixed, undoable and wants a restart", Now.State == PcState.Fixed && Now.CanUndo && Now.RestartWindows && !Now.CanFix);
        Reload();
        Check("that is remembered after closing the app", Item("pagefile").CanUndo);
        Check("undo gives no page file again", PcCheck.Undo("pagefile") == null && Pc.Files.Length == 0);
        Check("undone before a restart needs none", !Item("pagefile").RestartWindows && !Item("pagefile").CanUndo);

        PcCheck.Apply("pagefile");
        Pc.Booted = DateTime.UtcNow.AddMinutes(1);
        Check("after a restart nothing is asked", !Item("pagefile").RestartWindows);
        PcCheck.Undo("pagefile");
        Pc.Booted = DateTime.UtcNow.AddHours(-1);
        Check("undone after a restart needs another", Item("pagefile").RestartWindows);

        Fresh().Files = new[] { @"C:\pagefile.sys 1024 2048", @"D:\pagefile.sys 512 1024" };
        Check("a small one is a problem", Item("pagefile").State == PcState.Problem);
        Pc.Refuse = true;
        Check("refusing the administrator prompt changes nothing", PcCheck.Apply("pagefile") != null && Pc.Files.Length == 2 && !Item("pagefile").CanUndo && !Item("pagefile").RestartWindows);
        Pc.Refuse = false;
        PcCheck.Apply("pagefile");
        Pc.Refuse = true;
        Check("refusing the undo keeps it undoable", PcCheck.Undo("pagefile") != null && Item("pagefile").CanUndo);
        Pc.Refuse = false;
        Check("undo brings both lines back", PcCheck.Undo("pagefile") == null && Pc.Files.SequenceEqual(new[] { @"C:\pagefile.sys 1024 2048", @"D:\pagefile.sys 512 1024" }));

        PcCheck.Apply("pagefile");
        Pc.Files = new[] { @"C:\pagefile.sys 9000 9000" };
        Check("what the user changed since is theirs", PcCheck.Undo("pagefile") != null && Pc.Files[0].EndsWith("9000 9000") && !Item("pagefile").CanUndo);

        Fresh().Files = new[] { @"E:\swap\mine.sys 100 100" };
        Check("an unknown setup is left alone", !Item("pagefile").CanFix && PcCheck.Apply("pagefile") != null && Pc.Writes == 0);

        Fresh().Files = new string[0];
        PcCheck.Apply("pagefile");
        int Before = Pc.Writes;
        string Text = File.ReadAllText(Records);
        foreach (string Bad in new[] { @"C:\\pagefile.sys\"" /f & calc.exe", @"C:\\pagefile.sys 1 1\r", @"C:\\Windows\\x.dll", "" })
        {
            File.WriteAllText(Records, Text.Replace("\"Old\": \"\"", $"\"Old\": {(Bad == "" ? "null" : "\"" + Bad + "\"")}"));
            Reload();
            PcCheck.Undo("pagefile");
            Check("a tampered record is never written as administrator: " + Bad, Pc.Writes == Before);
        }
    }

    private static void PowerAndRecording()
    {
        Fresh().Plan = Saver;
        Pc.Mode = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        Pc.Battery = true;
        Check("power saver is a problem, with a word about the battery", Item("power").State == PcState.Problem && Item("power").Note.Contains("battery"));
        Check("fixing it changes plan and mode", PcCheck.Apply("power") == null && Pc.Plan == Balanced && Pc.Mode == Guid.Empty);
        Check("undo puts both back", PcCheck.Undo("power") == null && Pc.Plan == Saver && Pc.Mode != Guid.Empty);

        Fresh().Mode = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        Pc.Battery = Pc.Unplugged = true;
        PcCheck.Apply("power");
        Pc.Unplugged = false;
        int Then = Pc.Writes;
        Check("the battery's power mode is not undone on the mains", PcCheck.Undo("power").Contains("battery") && Pc.Writes == Then && Item("power").CanUndo);
        Pc.Unplugged = true;
        Check("but on the battery", PcCheck.Undo("power") == null && Pc.Mode != Guid.Empty);

        Fresh().Values[Recording] = 1;
        Check("recording is found", Item("recording").State == PcState.Problem);
        Check("fixing turns it off", PcCheck.Apply("recording") == null && (int)Pc.Values[Recording] == 0 && Item("recording").State == PcState.Fixed);
        Pc.Values[Recording] = 1;
        Check("turned on again by the user: a problem again, and still undoable", Item("recording").State == PcState.Problem && Item("recording").CanUndo);
        Check("fixing twice keeps the way back", PcCheck.Apply("recording") == null && PcCheck.Undo("recording") == null && (int)Pc.Values[Recording] == 1);
        Pc.Refuse = true;
        Check("Windows refusing is said", PcCheck.Apply("recording") != null && !Item("recording").CanUndo);

        // Nothing is changed when the way back can't be saved
        Fresh().Values[Recording] = 1;
        Directory.CreateDirectory(Records + ".tmp");
        Check("no fix without a saved way back", PcCheck.Apply("recording") != null && (int)Pc.Values[Recording] == 1);
        Directory.Delete(Records + ".tmp");
        Log.Clear();
    }

    private static void Graphics()
    {
        Fresh().Cards.Insert(0, new PcGraphics { Name = "Intel(R) UHD Graphics 630", Id = @"PCI\VEN_8086", DriverDate = DateTime.Now });
        Pc.Values[Gpu + Pc.Programs[0]] = "SwapEffectUpgradeEnable=1;";
        Check("two cards and no choice is a problem", Item("graphics").State == PcState.Problem && Item("graphics").CanFix);
        PcCheck.KeepGraphics();
        Check("without the fix a launch changes nothing", Pc.Writes == 0);
        Check("the fix keeps the other options", PcCheck.Apply("graphics") == null && (string)Pc.Values[Gpu + Pc.Programs[0]] == "SwapEffectUpgradeEnable=1;GpuPreference=2;");
        Pc.Programs = new List<string> { @"C:\v1\RobloxPlayerBeta.exe", @"C:\v2\RobloxPlayerBeta.exe" };
        PcCheck.KeepGraphics();
        Check("an updated Roblox gets it too", (string)Pc.Values[Gpu + Pc.Programs[1]] == "GpuPreference=2;" && Item("graphics").State == PcState.Fixed);
        int Writes = Pc.Writes;
        Pc.Values[Gpu + Pc.Programs[1]] = "GpuPreference=1;";
        PcCheck.KeepGraphics();
        Check("the user's own later choice stays", Pc.Writes == Writes);
        Pc.Values[Gpu + Pc.Programs[1]] = "GpuPreference=2;";
        Check("undo takes all of it back", PcCheck.Undo("graphics") == null && (string)Pc.Values[Gpu + Pc.Programs[0]] == "SwapEffectUpgradeEnable=1;" && !Pc.Values.ContainsKey(Gpu + Pc.Programs[1]));

        Fresh().Cards = new List<PcGraphics> { new PcGraphics { Name = "Intel(R) UHD Graphics 630", Id = "PCI" } };
        Check("one weak card: nothing to choose", Item("graphics").State == PcState.Good);
        foreach ((string Name, bool Own) in new[] { ("AMD Radeon RX 6600", true), ("AMD Radeon(TM) Graphics", false), ("Intel(R) Arc(TM) A770 Graphics", true), ("Intel(R) Arc(TM) Graphics", false), ("NVIDIA GeForce GTX 1050", true) })
            Check("own card: " + Name, new PcGraphics { Name = Name }.Separate == Own);
    }

    private static void Screens()
    {
        Fresh().Shown = new List<PcScreen> { new PcScreen { Id = "one", Main = true, Hz = 60, BestHz = 144, Width = 1, Height = 1 }, new PcScreen { Id = "two", Hz = 59, BestHz = 60 }, new PcScreen { Id = "three", Hz = 60, BestHz = 75 } };
        Check("slow screens are found", Item("refresh").State == PcState.Problem);
        Check("each slow screen is named, the good one is not: " + Item("refresh").Found, Item("refresh").Found.Contains("Your main screen (Name-one) runs at 60 Hz") && Item("refresh").Found.Contains("Your other screen (Name-three)") && !Item("refresh").Found.Contains("59"));
        Check("only a try at first", PcCheck.Apply("refresh") == null && Pc.Shown[0].Hz == 144 && Pc.Shown[1].Hz == 59 && Pc.Shown[2].Hz == 75 && Pc.Kept == 0);
        Check("kept when it looks right", PcCheck.KeepScreens() == null && Pc.Kept == 2);
        Check("undo", PcCheck.Undo("refresh") == null && Pc.Shown[0].Hz == 60 && Pc.Shown[2].Hz == 60);
        PcCheck.Apply("refresh");
        PcCheck.KeepScreens();
        PcScreen Later = new PcScreen { Id = "four", Hz = 60, BestHz = 120 };
        Pc.Shown.Add(Later);
        Check("a new rate that looks wrong goes back alone", PcCheck.Apply("refresh") == null && Later.Hz == 120 && PcCheck.DeclineScreens() == null && Later.Hz == 60 && Pc.Shown[0].Hz == 144 && Pc.Shown[2].Hz == 75);
        Pc.Shown.Remove(Later);
        Check("and the ones from before keep their undo", Item("refresh").CanUndo);
        PcScreen Away = Pc.Shown[2];
        Pc.Shown.Remove(Away);
        Check("a screen that is unplugged keeps its undo", PcCheck.Undo("refresh") != null && Pc.Shown[0].Hz == 60 && Item("refresh").CanUndo);
        Pc.Shown.Add(Away);
        Check("and can be put back later", PcCheck.Undo("refresh") == null && Away.Hz == 60);
        Pc.HalfScreens = true;
        Check("when one screen refuses, the other goes back", PcCheck.Apply("refresh") != null && Pc.Shown[0].Hz == 60 && !Item("refresh").CanUndo);
    }

    private static void Hardware()
    {
        Fresh().Memories = new List<PcMemoryStick> { FakePc.Stick(3200, 2133) };
        PcItem Speed = Item("memoryspeed"), One = Item("memorysticks");
        Check("slow memory has a guide and no button", Speed.State == PcState.Problem && Speed.Guide.Count > 4 && !Speed.CanFix && Speed.Guide.Any(Each => Each.Contains("DOCP")));
        Check("one stick has a guide", One.State == PcState.Problem && One.Guide.Count > 3 && !One.CanFix);
        Pc.Memories = new List<PcMemoryStick> { FakePc.Stick(2400, 2400), FakePc.Stick(2400, 1200) };
        Check("a standard speed is a low gain", Item("memoryspeed").Gain == PcGain.Low && Item("memoryspeed").State == PcState.Problem);
        Pc.Memories = new List<PcMemoryStick> { FakePc.Stick(3200, 3200), FakePc.Stick(3600, 3200) };
        Check("mixed sticks run at the slowest", Item("memoryspeed").State == PcState.Good);
        Pc.Memories = new List<PcMemoryStick> { FakePc.Stick(4800, 2400, 34), FakePc.Stick(4800, 2400, 34) };
        Check("DDR5 at its real clock", Item("memoryspeed").Found.Contains("4800"));
        Pc.Battery = true;
        Check("no hint about standard speed on a laptop", Item("memoryspeed").State == PcState.Good);
        Pc.Memories.Clear();
        Check("nothing listed is unknown, not a crash", Item("memoryspeed").State == PcState.Unknown);
        Log.Clear();

        Fresh().Cards[0].DriverDate = DateTime.Now.AddYears(-3);
        Check("an old driver opens the maker's page", Item("driver").State == PcState.Problem && Item("driver").Link.Contains("nvidia.com") && Item("driver").Found.Contains("years") && !Item("driver").CanFix);
        Pc.Cards = new List<PcGraphics> { new PcGraphics { Name = "Microsoft Basic Display Adapter", Id = @"PCI\VEN_1002&DEV_1" } };
        Check("no driver at all is a high gain", Item("driver").Gain == PcGain.High && Item("driver").Link.Contains("amd.com"));
        Pc.Free = 4000;
        Check("a full drive", Item("drive").State == PcState.Problem && Item("drive").Gain == PcGain.High && Item("drive").Link != null);
        Check("guides and links are never applied", PcCheck.Apply("drive") != null && PcCheck.Undo("memoryspeed") != null && Pc.Writes == 0);
    }

    private static void Damage()
    {
        Fresh();
        foreach (string Text in new[] { "", "{", "null", "[]", "{\"Fixes\":null}", "{\"Fixes\":{\"power\":null,\"recording\":{\"Changes\":[null]}}}" })
        {
            File.WriteAllText(Records, Text);
            Reload();
            Check("a damaged record does no harm: " + Text, PcCheck.Look().Count == 9 && !Item("power").CanUndo && !Item("recording").CanUndo);
        }
        File.WriteAllText(Records, "{\"Fixes\":{\"recording\":{\"Changes\":[{\"Kind\":\"number\",\"Target\":\"Software\\\\Evil|Run\",\"Old\":\"1\",\"New\":null}]}}}");
        Reload();
        PcCheck.Undo("recording");
        Check("a record can't point anywhere else", Pc.Writes == 0);
    }

    private static object Call(Type On, string Name, params object[] With) => On.GetMethod(Name, Any).Invoke(null, With);

    private static void Room()
    {
        Type R = typeof(PcRoom);
        ulong All = 0xFFFF;
        RobloxCost Cost(PerformanceSettings Of, int? Live = null, RoomTuning By = null) => (RobloxCost)Call(R, "Tuned", Call(R, "Typical", Of, Live, 16, All), By, Of);

        PerformanceSettings Shares = null;
        PerformanceSettings Plain = new PerformanceSettings { FpsCapOnLaunch = false, CpuCapEnabled = false, TrimRam = false, LowGraphicsOnLaunch = false, LimitCores = false, LowerTextureQuality = false, MinimizeWindow = false };
        PerformanceSettings With(Action<PerformanceSettings> Do) { PerformanceSettings Made = Plain.Clone(); Do(Made); return Made; }

        RobloxCost Off = Cost(null);
        Check("an FPS cap costs less processor", Cost(With(S => { S.FpsCapOnLaunch = true; S.FpsCap = 10; })).Processor < Off.Processor / 1.8);
        Check("so does the live FPS limit", Cost(null, 5).Processor < Off.Processor / 2);
        Check("a processor cap holds, also after measuring", Cost(With(S => { S.CpuCapEnabled = true; S.CpuCapPercent = 1; }), null, new RoomTuning { Processor = 4 }).Processor <= 1);
        Check("lower graphics take less memory", Cost(With(S => S.LowGraphicsOnLaunch = true)).Ram < Off.Ram);
        Check("freeing memory takes less RAM but reserves as much", Cost(With(S => S.TrimRam = true)).Ram < Off.Ram && Cost(With(S => S.TrimRam = true)).Reserved == Off.Reserved);
        Check("a memory limit holds", Cost(With(S => { S.HardRamLimit = true; S.HardRamLimitMB = 1000; })).Reserved == 1000);
        Check("sharing cores counts on those cores", Cost(With(S => { S.LimitCores = true; S.CoreMask = All; })).Shared > 0 && Off.Shared == 0);
        Check("cores picked by hand don't count on the background ones", Cost(Shares = With(S => { S.LimitCores = true; S.CoreMask = 0xF; })).Shared == 0 && Cost(Shares).Processor <= 25);
        Check("measured numbers move the estimate", Math.Abs(Cost(null, null, new RoomTuning { Ram = 2 }).Ram - 2 * Off.Ram) < 1);

        object Free = Activator.CreateInstance(R.GetNestedType("Room", Any));
        void Set(string Name, object Value) => Free.GetType().GetField(Name).SetValue(Free, Value);
        Set("Processor", 50.0); Set("Ram", 10000.0); Set("Reserved", 20000.0); Set("Shared", 100.0); Set("Video", 1000.0);
        (int More, int Most, string Limit) Count(RobloxCost Each) => ((int, int, string))Call(R, "Count", Free, Each);
        Check("the first thing to run out counts", Count(new RobloxCost { Processor = 5, Ram = 500, Reserved = 1000, Video = 200 }) == (5, 20, "graphics memory"));
        Set("Video", null);
        Check("no graphics numbers: left out", Count(new RobloxCost { Processor = 5, Ram = 500, Reserved = 1000, Video = 200 }).More == 10);
        Set("Processor", -5.0);
        Check("a full PC has no room", Count(new RobloxCost { Processor = 5, Ram = 500, Reserved = 1000 }).More == 0);

        int? Many(double Room, params double[] Costs) => (int?)Call(R, "HowMany", Room, Costs.ToList());
        Check("fits", Many(3000, 1000, 1000, 1000) == null && Many(-5) == null);
        Check("does not fit", Many(2500, 1000, 1000, 1000) == 2 && Many(-1, 1000) == 0);

        Fresh().Files = new[] { @"C:\pagefile.sys 8000 20000" };
        long Growth(FakePc Of) => (long)Call(typeof(PcCheck), "PageFileGrowth", Of.Memory());
        Check("a fixed page file grows to its largest size", Growth(Pc) == 12000);
        Pc.Free = 13240;
        Check("but not beyond the drive", Growth(Pc) == 3000);
        Pc.Files = new string[0];
        Check("none can't grow", Growth(Pc) == 0);
        Fresh();
        Check("one Windows manages: three times the RAM, at most an eighth of the drive", Growth(Pc) == 96000 - 8000);
        Pc.Files = new string[0];
        PcCheck.Apply("pagefile");
        Check("a page file that waits for a restart is no room yet", Growth(Pc) == 0);
        Pc.Booted = DateTime.UtcNow.AddMinutes(1);
        Check("after it, it is", Growth(Pc) > 0);

        object Held = typeof(PcCheck).GetField("Sync", Any).GetValue(null);
        using (var Has = new System.Threading.ManualResetEventSlim())
        using (var Done = new System.Threading.ManualResetEventSlim())
        {
            var Fix = System.Threading.Tasks.Task.Run(() => { lock (Held) { Has.Set(); Done.Wait(10000); } });
            Has.Wait();
            var Asked = System.Threading.Tasks.Task.Run(() => Growth(Pc));
            Check("a launch does not wait for a fix that waits for the administrator", Asked.Wait(3000) && Asked.Result == 0);
            Done.Set();
            Fix.Wait();
        }
    }

    private static void Tuning()
    {
        Type T = typeof(PcCheck).Assembly.GetType("RBX_Alt_Manager.Classes.AutoTune");
        object Tune = Activator.CreateInstance(T, true);
        DateTime Now = DateTime.UtcNow;
        int Step() => (int)T.GetProperty("Step").GetValue(Tune);
        int Changes = 0;
        void Go(double Seconds, Func<double> Load) { for (double At = 0; At < Seconds; At += 1.5) { Now = Now.AddSeconds(1.5); if ((bool)T.GetMethod("Feed").Invoke(Tune, new object[] { Now, Load(), 20.0 })) Changes++; } }

        Go(120, () => 60);
        Check("room: nothing happens", Step() == 0 && Changes == 0);
        Go(3, () => 100);
        Go(20, () => 60);
        Check("one busy moment does nothing", Changes == 0);
        Go(12, () => 98);
        Check("a full PC takes one step", Step() == 1);
        Go(60, () => 98);
        Check("up to three steps", Step() == 3);
        Go(200, () => 80);
        Check("in between it holds", Step() == 3);
        Go(40, () => 40);
        Check("room gives one step back", Step() == 2);
        Go(120, () => 40);
        Check("until all is back", Step() == 0);

        // A PC that is full without step 1 and roomy with it must not go up and down all the time
        Changes = 0;
        Go(1800, () => Step() == 0 ? 97 : 55);
        Check($"it doesn't swing: {Changes} changes in half an hour", Changes <= 16);

        double Counts(double Load, double Others) => (double)T.GetMethod("Counts").Invoke(null, new object[] { Load, Others });
        Check("a card the main account fills by itself is no reason", Counts(99, 2) == 80 && Counts(99, 30) == 99 && Counts(40, 0) == 40);

        int Cap(int At, int Cores) => (int)T.GetMethod("CapAt").Invoke(null, new object[] { At, Cores });
        Check("caps get lower and never zero", Cap(1, 16) == 5 && Cap(2, 16) == 3 && Cap(3, 16) == 2 && Cap(3, 64) == 1 && Cap(1, 2) == 38);
        PerformanceSettings Tight(PerformanceSettings Of) => (PerformanceSettings)T.GetMethod("Tighten").Invoke(null, new object[] { Of, 1, 16 });
        PerformanceSettings Loose = new PerformanceSettings { CpuCapEnabled = false }, Low = new PerformanceSettings { CpuCapEnabled = true, CpuCapPercent = 2 };
        Check("the account's own settings are not touched", Tight(Loose).CpuCapPercent == 5 && Tight(Loose).CpuCapEnabled && !Loose.CpuCapEnabled);
        Check("a lower cap of its own stays", ReferenceEquals(Tight(Low), Low));
    }

    /// <summary>What a step really leaves a busy program, and that all of it comes back.</summary>
    private static void Caps()
    {
        Type L = typeof(PcCheck).Assembly.GetType("RBX_Alt_Manager.Classes.PerformanceLimiter"), T = typeof(PcCheck).Assembly.GetType("RBX_Alt_Manager.Classes.AutoTune");
        using Process Busy = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "-spin") { UseShellExecute = false, CreateNoWindow = true });

        try
        {
            object[] With = { Busy.Id, null };
            object Limiter = L.GetMethod("Open", Any).Invoke(null, With);
            PerformanceSettings Own = new PerformanceSettings { Priority = ProcessPriorityClass.Normal, CpuCapEnabled = false, EfficiencyMode = false, LimitCores = false };
            double Used() { Thread.Sleep(700); Busy.Refresh(); TimeSpan Start = Busy.TotalProcessorTime; Stopwatch Time = Stopwatch.StartNew(); Thread.Sleep(1500); Busy.Refresh(); return (Busy.TotalProcessorTime - Start).TotalMilliseconds / Time.ElapsedMilliseconds * 100 / Environment.ProcessorCount; }
            double At(int Step) { L.GetMethod("Apply").Invoke(Limiter, new[] { T.GetMethod("Tighten").Invoke(null, new object[] { Own, Step, Environment.ProcessorCount }) }); return Used(); }
            int Cap(int Step) => (int)T.GetMethod("CapAt").Invoke(null, new object[] { Step, Environment.ProcessorCount });

            double One = At(1), Three = At(3), None = At(0);
            Console.WriteLine($"A busy program at step 1: {One:0.0}% (cap {Cap(1)}%), step 3: {Three:0.0}% (cap {Cap(3)}%), given back: {None:0.0}%");
            Check("step 1 leaves about its cap", One > Cap(1) * 0.6 && One < Cap(1) * 1.4);
            Check("step 3 leaves about its cap", Three > Cap(3) * 0.6 && Three < Cap(3) * 1.4);
            Check("and all of it comes back", None > One * 1.5);
        }
        finally { Busy.Kill(); }
    }

    #region The page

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

    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);

    private static IEnumerable<T> Inside<T>(DependencyObject Of) where T : DependencyObject
    {
        for (int At = 0; At < VisualTreeHelper.GetChildrenCount(Of); At++)
        {
            DependencyObject Child = VisualTreeHelper.GetChild(Of, At);
            if (Child is T Found) yield return Found;
            foreach (T Deeper in Inside<T>(Child)) yield return Deeper;
        }
    }

    private static void Draw(FrameworkElement Of, string Folder, string Name)
    {
        if (Folder == null) return;
        Directory.CreateDirectory(Folder);
        RenderTargetBitmap Drawn = new RenderTargetBitmap((int)Of.ActualWidth, (int)Of.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        DrawingVisual Back = new DrawingVisual();
        using (DrawingContext On = Back.RenderOpen()) { On.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, Of.ActualWidth, Of.ActualHeight)); On.DrawRectangle(new VisualBrush(Of) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, Of.ActualWidth, Of.ActualHeight)); }
        Drawn.Render(Back);
        PngBitmapEncoder Encoder = new PngBitmapEncoder();
        Encoder.Frames.Add(BitmapFrame.Create(Drawn));
        using FileStream Out = File.Create(Path.Combine(Folder, Name + ".png"));
        Encoder.Save(Out);
    }

    private static void Pages(string Pictures)
    {
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\n");
        AccountManager.LoadSettings();
        typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));
        Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); // as inside the app, where every click comes from the dispatcher
        AppTheme.Apply(Ours);
        AccountManager.ListedAccounts = Enumerable.Range(1, 7).Select(Each => new Account { Username = "Made_up" + Each, RobloxId = Each, Alias = "", Description = "", SignInCookie = "made-up" }).ToList();
        PerformanceStore Store = new PerformanceStore { MainUserID = 1 };
        typeof(PerformanceManager).GetProperty("Store", Any).SetValue(null, Store);

        Fresh().Files = new string[0];
        Pc.Plan = Saver;
        Pc.Values[Recording] = 1;
        Pc.Shown[0].Hz = 60;
        Pc.Memories = new List<PcMemoryStick> { FakePc.Stick(3200, 2133), FakePc.Stick(3200, 2133) };
        Store.LastSavings = new Savings { At = DateTime.UtcNow, Accounts = 5, ProcessorWith = 6.2, ProcessorWithout = 14.8, RamWith = 1900, RamWithout = 4100, Pc = "16 cores, 32000 MB", CardWith = 11, CardWithout = 24 };

        PerformancePage Page = new PerformancePage { Margin = new Thickness(20) };
        Window Shell = new Window { Content = Page, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1000, Height = 1500, ShowInTaskbar = false, ShowActivated = false };
        Shell.Show();
        Pump(600);

        TabControl Tabs = Part<TabControl>(Page, "Tabs");
        Check("three tabs, the accounts first", Tabs.Items.Count == 3 && Tabs.SelectedIndex == 0);
        Draw(Shell.Content as FrameworkElement, Pictures, "accounts");

        Tabs.SelectedIndex = 1;
        PcCheckView View = Part<PcCheckView>(Page, "PcView");
        Button Again = Part<Button>(View, "AgainButton");
        Pump(500);
        Check("it checks by itself", Pump(20000, () => Again.IsEnabled));
        ItemsControl Shown = Part<ItemsControl>(View, "ItemList");
        Pump(300);

        List<Button> Buttons(string Text) => Inside<Button>(Shown).Where(Each => Each.IsVisible && Each.Content as string == Text).ToList();
        PcRow Row(string Id) => Shown.Items.Cast<PcRow>().First(Each => Each.Id == Id);
        Check($"nine items, four with Fix now ({Buttons("Fix now").Count})", Shown.Items.Count == 9 && Buttons("Fix now").Count == 4);
        Check("no undo yet", Buttons("Undo").Count == 0);
        Check("the estimate is there: " + Part<TextBlock>(View, "RoomTitle").Text + " | " + Part<TextBlock>(View, "RoomText").Text, Part<TextBlock>(View, "RoomTitle").Text != "Looking at your PC…" && Part<ItemsControl>(View, "KindList").Items.Count == 2);

        void Press(Button On) { On.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(300); Pump(20000, () => Again.IsEnabled); Pump(300); }

        Press(Buttons("Show me how").Single());
        Check("the guide unfolds", Buttons("Hide the steps").Count == 1);
        Press(Buttons("Fix now").First(Each => ((PcRow)Each.DataContext).Id == "power"));
        Check("Fix now fixes and offers Undo", Pc.Plan == Balanced && Row("power").CanUndo && Row("power").Result == "Done." && Buttons("Undo").Count == 1);
        Check("the guide is still open", Buttons("Hide the steps").Count == 1);
        Press(Buttons("Fix now").First(Each => ((PcRow)Each.DataContext).Id == "pagefile"));
        Check("a restart is asked for", Row("pagefile").Restart != null);
        Draw(Shell.Content as FrameworkElement, Pictures, "pc-check");
        Press(Buttons("Undo").First(Each => ((PcRow)Each.DataContext).Id == "power"));
        Check("Undo undoes", Pc.Plan == Saver && !Row("power").CanUndo);

        typeof(PcCheckView).GetField("KeepSeconds", Any).SetValue(null, 2);
        Press(Buttons("Fix now").First(Each => ((PcRow)Each.DataContext).Id == "refresh"));
        Check("no answer about the screen puts it back: " + Row("refresh").Result, Pc.Shown[0].Hz == 60 && !Row("refresh").CanUndo && Row("refresh").Result.Contains("went back"));

        Tabs.SelectedIndex = 2;
        Pump(600);
        TuningView Tune = Part<TuningView>(Page, "TuneView");
        Check("automatic tuning starts off", Part<CheckBox>(Tune, "TuneBox").IsChecked == false && Part<TextBlock>(Tune, "TuneText").Text == "Off.");
        Draw(Shell.Content as FrameworkElement, Pictures, "tuning");
        Part<Button>(Tune, "MeasureButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(3000, () => Part<TextBlock>(Tune, "ErrorText").IsVisible);
        Check("nothing running: measuring says so", Part<TextBlock>(Tune, "ErrorText").Text.StartsWith("No running account") || Process.GetProcessesByName("RobloxPlayerBeta").Length > 0);
        Shell.Close();
    }

    #endregion
}
