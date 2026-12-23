using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>
/// A Debug copy of the whole app limits a stand-in that is named like Roblox, and is closed in every ordinary way (run-tests.ps1 -App).
/// Never with a real Roblox open: the copy would look at it too.
/// </summary>
internal static class WholeApp
{
    private static string Folder;
    private static Process App;

    public static void Run(string Copy, Action<string, bool> Check)
    {
        Folder = Copy;

        void NoRoblox() { if (Process.GetProcessesByName("RobloxPlayerBeta").Length > 0) throw new InvalidOperationException("Roblox is open: close it first."); }

        NoRoblox();

        // The first start encrypts the made-up account file and says so: that message is closed
        File.WriteAllText(Path.Combine(Folder, "AccountData.json"), "[{\"Username\":\"alpha\",\"UserID\":101,\"BrowserTrackerID\":\"9101\"}]");
        File.WriteAllText(Path.Combine(Folder, "PerformanceSettings.json"), "{\"Accounts\":{\"101\":{\"LiveFps\":1}}}");

        try
        {
            Start("CloseToTray=false");
            Check("the app opens with the made-up data", Runner.Soon(() => { if (Tray == IntPtr.Zero) foreach (var Each in Windows()) Post(Each.Window, 0x10); return Up; }, 40000));

            NoRoblox();
            string Named = Path.Combine(Folder, "stand-in"); // this runner's own program under Roblox's name
            Directory.CreateDirectory(Named);
            foreach (string Each in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(Each, Path.Combine(Named, Path.GetFileName(Each)), true);
            File.Copy(Environment.ProcessPath, Path.Combine(Named, "RobloxPlayerBeta.exe"), true);

            foreach (string How in new[] { "its window is closed", "Exit next to the clock, with its window hidden", "Windows signs out", "it is killed" })
            {
                if (App.HasExited) { Start(How.StartsWith("Exit") ? "CloseToTray=true" : "CloseToTray=false"); Runner.Soon(() => Up, 40000); }

                // A new one each time. It has Roblox's title and some memory, or the Watcher of an account manager that is running would close it after 30 seconds
                using Game One = Game.Open(60, 3, "client roblox-player:1+launchmode:play+browsertrackerid:9101", Path.Combine(Named, "RobloxPlayerBeta.exe"));

                bool Limited = Runner.Soon(() => One.Fps(3000) is > 0.3 and < 5, 40000); // the runs are too short to be sure to see one
                Limited &= Runner.Soon(() => Runner.IsPaused(One.Pid));

                if (How == "its window is closed") Post(Main, 0x10);
                else if (How == "it is killed") App.Kill();
                else if (How == "Windows signs out") foreach (var Each in Windows(true)) Post(Each.Window, 0x11); // also the hidden one WPF listens with
                else
                {
                    Post(Main, 0x10);
                    Limited &= Runner.Soon(() => !IsWindowVisible(Main)) && Runner.Soon(() => Runner.IsPaused(One.Pid));
                    PostMessage(Tray, 0x8042, IntPtr.Zero, (IntPtr)(0x10000 | 0x7B)); // a right-click; Exit is the last entry
                    Runner.Soon(() => Windows().Any(Each => Each.Class == "#32768"));
                    PostMessage(Tray, 0x100, (IntPtr)0x26, IntPtr.Zero); PostMessage(Tray, 0x100, (IntPtr)0x0D, IntPtr.Zero);
                }

                bool Ended = App.WaitForExit(20000);
                bool Open = !One.Process.HasExited;
                double Rate = Open ? One.Fps(1200) : 0;
                Check($"the whole app, {How}: limited ({Limited}), then it ends ({Ended}) and the game (open: {Open}) runs ({Rate:0} FPS)", Limited && Ended && Rate > 20 && !Runner.IsPaused(One.Pid));
            }
        }
        finally { if (App != null && !App.HasExited) { App.Kill(); App.WaitForExit(); } }
    }

    private static void Start(string Settings)
    {
        File.WriteAllText(Path.Combine(Folder, "RAMSettings.ini"), "[General]\r\nEnableMultiRbx=false\r\nHideRbxAlert=true\r\nAutoUpdate=false\r\nShowPresence=false\r\nCacheWarning=false\r\nDisableImages=true\r\n" + Settings + "\r\n");
        App = Process.Start(new ProcessStartInfo(Path.Combine(Folder, "Roblox Account Manager.exe")) { WorkingDirectory = Folder, UseShellExecute = false });
    }

    private static List<(IntPtr Window, string Title, string Class)> Windows(bool Hidden = false)
    {
        List<(IntPtr, string, string)> Found = new List<(IntPtr, string, string)>();

        EnumWindows((Window, _) =>
        {
            GetWindowThreadProcessId(Window, out int Pid);

            if (Pid == App.Id)
            {
                StringBuilder Title = new StringBuilder(200), Class = new StringBuilder(200);
                GetWindowText(Window, Title, 200); GetClassName(Window, Class, 200);
                if (Hidden || IsWindowVisible(Window) || Title.ToString() == TrayTitle || Title.ToString() == MainTitle) Found.Add((Window, Title.ToString(), Class.ToString()));
            }

            return true;
        }, IntPtr.Zero);

        return Found;
    }

    private const string MainTitle = "Flam's Account Manager", TrayTitle = "Flam's Account Manager tray";
    private static IntPtr Tray => Windows().FirstOrDefault(Each => Each.Title == TrayTitle).Window;
    private static IntPtr Main => Windows().FirstOrDefault(Each => Each.Title == MainTitle && Each.Class.StartsWith("HwndWrapper") && GetWindow(Each.Window, 4) == IntPtr.Zero && GetWindowLong(Each.Window, -20) != 0x80).Window;
    private static bool Up => Tray != IntPtr.Zero && IsWindowVisible(Main);
    private static void Post(IntPtr Window, uint Message) => PostMessage(Window, Message, IntPtr.Zero, IntPtr.Zero);

    private delegate bool EnumProc(IntPtr Window, IntPtr Param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc Each, IntPtr Param);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr Window, out int Pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr Window, StringBuilder Text, int Max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr Window, StringBuilder Text, int Max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr Window, uint What);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr Window, int What);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr Window, uint Message, IntPtr W, IntPtr L);
}
