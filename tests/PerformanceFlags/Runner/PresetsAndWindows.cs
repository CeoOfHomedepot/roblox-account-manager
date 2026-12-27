using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

/// <summary>An account's preset across unticking it, its chosen cores, its window after Background, and an installer that stays open.</summary>
internal static partial class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string InstallerName = "RobloxPlayerInstaller", DoneLine = "2026-12-26T18:01:26.943Z,1.943897,2874,6,Info [FLog::DesktopInstaller] Installer thread completed successfully\n";

    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    private static void Presets()
    {
        PerformanceStore Store = new PerformanceStore();
        PerformanceSettings Own = new PerformanceSettings { CpuCapPercent = 33 };

        void OffAndOn(long Id) { Store.SetEnabled(Id, false); Store.SetEnabled(Id, true); }

        foreach (bool WithMain in new[] { false, true })
        {
            string When = WithMain ? " with a main account" : "";
            Store = new PerformanceStore();
            if (WithMain) Store.SetMain(1, true);

            foreach (PerformancePreset Each in new[] { PerformancePreset.Custom, PerformancePreset.Balanced, PerformancePreset.Background, PerformancePreset.Default })
            {
                if (Each == PerformancePreset.Custom) Store.SetCustom(2, Own.Clone());
                Store.SetPreset(2, Each);
                Store.SetEnabled(2, false);
                Check(Store.GetPreset(2) == PerformancePreset.Off && Store.GetEffective(2) == null, $"unticked, {Each} is off{When}");
                Check(Store.GetPresetWhenOn(2) == Each, $"it says {Each} comes back{When}");
                Store.SetEnabled(2, false); // "turn off" for several, some of which were off
                Store.Save(); Store = PerformanceStore.Load();
                Store.SetEnabled(2, true);
                Check(Store.GetPreset(2) == Each, $"ticked again after a restart, {Each} is back{When}");
                if (Each == PerformancePreset.Custom) Check(Store.GetEffective(2).CpuCapPercent == 33, $"with its own values{When}");
            }

            Store.SetPreset(3, null);
            OffAndOn(3);
            Check(Store.GetPreset(3) == (WithMain ? PerformancePreset.Background : PerformancePreset.Default) && Store.IsAutomatic(3), $"an automatic account stays automatic{When}");
        }

        PerformanceStore Alone = new PerformanceStore();
        Alone.SetPreset(2, PerformancePreset.Default); Alone.SetEnabled(2, false); Alone.SetEnabled(2, true); Alone.SetPreset(2, null);
        Check(Alone.GetPreset(2) == PerformancePreset.Default, "unticked, ticked and back to automatic, it is still on");
        Alone.SetPreset(3, PerformancePreset.Background); Alone.SetEnabled(3, false);
        Check(Alone.GetSettings(3).MinimizeWindow, "the editor starts from what the page says it would use");

        OffAndOn(1);
        Check(Store.GetPreset(1) == PerformancePreset.Main && Store.IsAutomatic(1), "the main account is main again");

        Store.SetPreset(4, PerformancePreset.Custom); Store.SetEnabled(4, false); Store.SetPreset(4, null);
        Check(Store.GetPreset(4) == PerformancePreset.Background, "back to automatic forgets the preset from before");
        Store.SetPreset(4, PerformancePreset.Custom); Store.SetEnabled(4, false); Store.SetCustom(4, null); Store.SetEnabled(4, true);
        Check(Store.GetPreset(4) != PerformancePreset.Custom, "Custom does not come back without its values");

        Store = new PerformanceStore();
        Store.SetPreset(5, PerformancePreset.Main); Store.SetEnabled(5, false); Store.SetMain(6, true); Store.SetEnabled(5, true);
        Check(Store.GetPreset(5) == PerformancePreset.Background, "ticking an account does not make a second main one");

        Store = new PerformanceStore();
        Store.SetPreset(7, PerformancePreset.Balanced); Store.SetEnabled(7, false);
        Check(!Store.AnyEnabled && Store.Accounts.ContainsKey(7), "an account that is off is remembered but counts as off");
        File.WriteAllText("PerformanceSettings.json", "{\"Accounts\":{\"8\":{\"Enabled\":false,\"Preset\":0,\"BeforeOff\":0},\"9\":{\"BeforeOff\":99}}}");
        Store = PerformanceStore.Load(); Store.SetEnabled(8, true); Store.SetEnabled(9, true);
        Check(Store.IsEnabled(8) && Store.IsEnabled(9), "a damaged file can not keep an account off");
        File.Delete("PerformanceSettings.json");

        MethodInfo Cores = typeof(PerformanceSettingsDialog).GetMethod("StartingCores", Any);
        ulong Start(ulong Saved, ulong All) => (ulong)Cores.Invoke(null, new object[] { Saved, All });
        Check(Start(0b0110, 0xFFFF) == 0b0110, "chosen cores are shown again, limit on or off");
        Check(Start(0, 0xFFFF) == 0xFFFF && Start(0xF0000, 0xFFFF) == 0xFFFF, "all cores when none of this PC's were chosen");
    }

    private static void Windows()
    {
        Exception Went = null;
        Thread Ui = new Thread(() => { try { OnWindow(); } catch (Exception x) { Went = x; } });
        Ui.SetApartmentState(ApartmentState.STA); Ui.Start(); Ui.Join();
        Check(Went == null, "the window checks ran" + (Went == null ? "" : ": " + Went));
    }

    private static void Pump(int Ms)
    {
        System.Windows.Threading.DispatcherFrame Frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.DispatcherTimer Timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Ms) };
        Timer.Tick += (s, e) => { Timer.Stop(); Frame.Continue = false; };
        Timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(Frame);
    }

    private static void OnWindow()
    {
        Type Manager = typeof(PerformanceManager), Kind = Manager.GetNestedType("Instance", Any);
        Window Shown = new Window { Width = 900, Height = 600, ShowActivated = false, Title = "Test" };
        Shown.Show();
        IntPtr Handle = new WindowInteropHelper(Shown).Handle;
        object Running = Activator.CreateInstance(Kind, true);
        Kind.GetField("Window", Any).SetValue(Running, Handle);

        void Pass() { Manager.GetMethod("OpenAgain", Any).Invoke(null, new object[] { Running }); Pump(150); }

        void Apply(PerformanceSettings Wanted)
        {
            if (Wanted == null) Manager.GetMethods(Any).Single(Each => Each.Name == "Evaluate" && Each.GetParameters().Length == 4).Invoke(null, new object[] { Running, DateTime.UtcNow, IntPtr.Zero, null });
            else Manager.GetMethod("ApplyWindowMode", Any).Invoke(null, new object[] { Running, Wanted });
            Pass(); Pump(300); Pass(); Pass();
        }

        PerformanceSettings Background = PerformancePresets.Build(PerformancePreset.Background, 50, true), Custom = new PerformanceSettings();
        IntPtr Front = GetForegroundWindow();

        Apply(Background);
        Check(IsIconic(Handle), "Background minimizes the window");
        Apply(Custom);
        Check(!IsIconic(Handle) && Shown.ActualWidth > 700, $"Custom opens it again at a usable size ({Shown.ActualWidth:0}x{Shown.ActualHeight:0})");
        Check(GetForegroundWindow() != Handle || Front == Handle, "without taking the focus");

        Apply(Background);
        Apply(new PerformanceSettings { WindowSize = PerformanceWindowSize.Custom, WindowWidth = 640, WindowHeight = 480 });
        Check(!IsIconic(Handle) && Math.Abs(Shown.ActualWidth * System.Windows.Media.VisualTreeHelper.GetDpi(Shown).DpiScaleX - 640) < 3, "or at the size its settings ask for");

        Apply(Background); Apply(null);
        Check(!IsIconic(Handle), "turning Performance Mode off opens it too");

        // Roblox gets round to minimizing itself only after the change
        Apply(Background);
        Manager.GetMethod("ApplyWindowMode", Any).Invoke(null, new object[] { Running, Custom }); Pass();
        Shown.WindowState = WindowState.Minimized; Pump(200);
        Pass(); Pump(200);
        Check(!IsIconic(Handle), "one that minimizes itself late is opened all the same");
        Pass(); Pass();

        Apply(Background);
        object Gate = typeof(PerformanceManager).Assembly.GetType("RBX_Alt_Manager.Classes.WindowCapture").GetField("WindowGate", Any).GetValue(null);
        using (ManualResetEventSlim Taken = new ManualResetEventSlim(), Free = new ManualResetEventSlim())
        {
            Task Picture = Task.Run(() => { lock (Gate) { Taken.Set(); Free.Wait(); } });
            Taken.Wait();
            Apply(Custom);
            Check(IsIconic(Handle), "while a picture is taken of it, it is left alone");
            Free.Set(); Picture.Wait();
            Pass(); Pump(200);
            Check(!IsIconic(Handle), "and opened after that");
            Pass(); Pass();
        }

        Apply(Custom);
        Shown.WindowState = WindowState.Minimized; Pump(300);
        Apply(new PerformanceSettings { WindowSize = PerformanceWindowSize.Medium });
        Check(IsIconic(Handle), "a window the player minimized stays minimized");
        Shown.Close();
    }

    private static void Installer()
    {
        Assembly App = typeof(PerformanceManager).Assembly;
        Type Kind = App.GetType("RBX_Alt_Manager.Classes.RobloxInstaller");
        MethodInfo Done = Kind.GetMethod("IsDone", Any, null, new[] { typeof(string), typeof(DateTime), typeof(DateTime) }, null);
        string Logs = Directory.CreateDirectory(Path.Combine(Work, "logs")).FullName;
        DateTime Start = DateTime.UtcNow.AddMinutes(-10);

        bool IsDone(DateTime Now) => (bool)Done.Invoke(null, new object[] { Logs, Start, Now });
        string Log(string Name, double After, string Text, double Written)
        {
            string At = Path.Combine(Logs, $"{InstallerName}_{Name}.log");
            File.WriteAllText(At, Text); File.SetCreationTimeUtc(At, Start.AddSeconds(After)); File.SetLastWriteTimeUtc(At, Start.AddSeconds(Written));
            return At;
        }

        Check(!IsDone(DateTime.UtcNow), "an installer without a log counts as working");
        Log("OLD", -60, DoneLine, -50);
        Check(!IsDone(DateTime.UtcNow), "another installer's older log is not its own");
        string Mine = Log("A", 0.5, "Downloading\n", 3);
        Check(!IsDone(DateTime.UtcNow), "one that is still at it is working");
        Log("B", 4, DoneLine, 6);
        Check(!IsDone(DateTime.UtcNow), "a later installer's log is not its own either");
        Log("A", 0.5, new string('x', 9000) + "\n" + DoneLine, 6);
        Check(!IsDone(Start.AddSeconds(8)), "one that has only just finished gets a moment");
        using (new FileStream(Mine, FileMode.Open, FileAccess.Write, FileShare.Read)) Check(IsDone(Start.AddSeconds(12)), "after that it is done, also while it has its log open");

        if (Process.GetProcessesByName(InstallerName).Length > 0) { Console.WriteLine("SKIP a Roblox installer is open: the check with a stand-in is left out"); return; }

        // A stand-in: this program under the installer's name, with a window
        string Folder = Path.Combine(Work, "standin");
        Directory.CreateDirectory(Folder);
        foreach (string Each in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(Each, Path.Combine(Folder, Path.GetFileName(Each)));
        string Exe = Path.Combine(Folder, InstallerName + ".exe");
        File.Move(Path.Combine(Folder, "Runner.exe"), Exe);

        FieldInfo LogsFolder = App.GetType("RBX_Alt_Manager.Classes.RobloxBackground").GetField("LogsFolder", Any);
        object Real = LogsFolder.GetValue(null);
        LogsFolder.SetValue(null, Logs);

        using Process Open = Process.Start(new ProcessStartInfo(Exe, "--installer") { UseShellExecute = false });
        try
        {
            for (int Try = 0; Try < 100 && Open.MainWindowHandle == IntPtr.Zero; Try++) { Thread.Sleep(100); Open.Refresh(); }

            bool Working() => (bool)Kind.GetMethod("IsWorking", Any).Invoke(null, new object[] { null });
            void Close() => ((Task)Kind.GetMethod("CloseFinished", Any).Invoke(null, null)).Wait();

            Start = Open.StartTime.ToUniversalTime();
            Log("OWN", 0.3, "Downloading\n", 1);
            Check(Working(), "an open installer that is working holds up the launch");
            Close();
            Check(!Open.HasExited, "and is never asked to close");
            Log("OWN", 0.3, DoneLine, -20);
            Check(!Working(), "one that is done does not");
            Check(!(bool)Kind.GetMethod("IsWorking", Any).Invoke(null, new object[] { new[] { Open.Id } }), "nor does it keep a panic stop going");
            Close();
            Check(Open.WaitForExit(3000), "and closes when asked");
        }
        finally
        {
            LogsFolder.SetValue(null, Real);
            if (!Open.HasExited) { Open.Kill(); Open.WaitForExit(); }
        }
    }

    private static int StandIn()
    {
        Thread Ui = new Thread(() => new Application().Run(new Window { Title = "Roblox Installer", Width = 300, Height = 200, ShowActivated = false }));
        Ui.SetApartmentState(ApartmentState.STA); Ui.Start(); Ui.Join();
        return 0;
    }
}
