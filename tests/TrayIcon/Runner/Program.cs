using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

/// <summary>Checks for TrayIcon, WindowNames.AccountWindows, and hiding, showing and ending the app. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string Tracker = "990000000001", TrayTitle = "Flam's Account Manager tray";

    private static int Passed, Failed;
    private static Assembly App;

    [STAThread]
    private static int Main(string[] Args)
    {
        if (Args[0] == "-window") // the stand-in for a Roblox game: a window, and a launch id on its command line
        {
            Window Stand = new Window { Title = "Stand-in", Width = 200, Height = 100, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            DispatcherTimer End = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            End.Tick += (s, e) => Stand.Close();
            End.Start();
            new Application().Run(Stand);
            return 0;
        }

        string AppDir = Path.GetFullPath(Args[0]), Copy = Args.Length > 1 ? Path.GetFullPath(Args[1]) : null;

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Copy);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(string Copy)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMTrayTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        BasicConfigurator.Configure(LogManager.GetRepository(App), new MemoryAppender());

        try
        {
            AccountManager.LoadSettings();

            Defaults();
            Menu();
            Windows();
            Signal();
            OnAndOff();
            Pairing();
        }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        if (Copy != null) new CopyOfTheApp(Copy).Run();

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static Type T(string Name) => App.GetType("RBX_Alt_Manager." + Name, true);
    private static bool Until(Func<bool> Done, int Ms = 5000) { for (Stopwatch Clock = Stopwatch.StartNew(); Clock.ElapsedMilliseconds < Ms; Thread.Sleep(50)) if (Done()) return true; return Done(); }

    private static void Defaults()
    {
        Check("the icon is on by default", AccountManager.General.Get("ShowTrayIcon") == "true");
        Check("closing the window quits by default", AccountManager.General.Get("CloseToTray") == "false");
        Check("the window opens at start-up by default", AccountManager.General.Get("StartInTray") == "false");
        // The Settings page itself is not opened here: it would point this PC's own "Run when Windows starts" entry at the test copy
        CheckBox Box = new CheckBox();
        Border Divider = new Border();
        DockPanel Line = new DockPanel { Children = { Box } };
        StackPanel Rows = new StackPanel { Children = { new DockPanel(), Divider, Line } };

        void Show(bool On) => T("UI.SettingsPage").GetMethod("ShowRow", Any).Invoke(null, new object[] { Box, On });

        Show(false);
        Check("a setting that can do nothing is hidden with its line", Line.Visibility == Visibility.Collapsed && Divider.Visibility == Visibility.Collapsed && Rows.Children[0].Visibility == Visibility.Visible);
        Show(true);
        Check("and shown again", Line.Visibility == Visibility.Visible && Divider.Visibility == Visibility.Visible);

        Check("without an icon nothing hides", !(bool)T("UI.TrayIcon").GetProperty("CloseHides", Any).GetValue(null));
    }

    #region The menu and what is in it

    private static List<string> Texts(IntPtr Menu)
    {
        List<string> Found = new List<string>();

        for (int i = 0; i < GetMenuItemCount(Menu); i++)
        {
            StringBuilder Text = new StringBuilder(200);
            GetMenuString(Menu, (uint)i, Text, Text.Capacity, 0x400); // MF_BYPOSITION
            Found.Add(Text.ToString());
        }

        return Found;
    }

    private static List<string> Filled(out IntPtr Root, out List<Action> Commands)
    {
        Root = CreatePopupMenu();
        Commands = new List<Action>();
        T("UI.TrayIcon").GetMethod("Fill", Any).Invoke(null, new object[] { Root, Commands });

        return Texts(Root);
    }

    private static void Menu()
    {
        List<string> Items = Filled(out IntPtr Root, out List<Action> Commands);

        Check("the menu's entries, without an update", Items.SequenceEqual(new[] { "Open", "", "Launch preset", "Show Roblox window", "Close all Roblox", "", "Exit" }));
        Check("no presets is said", Texts(GetSubMenu(Root, 2)).SequenceEqual(new[] { "No presets saved yet" }));
        Check("a note can't be picked", (GetMenuState(GetSubMenu(Root, 2), 0, 0x400) & 1) == 1);
        Check("every entry that does something has its action", Commands.Count == 3 && GetMenuItemID(Root, 0) == 1 && GetMenuItemID(Root, 6) == 3);
        DestroyMenu(Root);

        LaunchPresets.Add(new LaunchPreset { Name = "Cats & dogs", Game = 5 });
        for (int i = 1; i < 40; i++) LaunchPresets.Add(new LaunchPreset { Name = "Preset " + i, Game = 5 });

        Filled(out Root, out Commands);
        List<string> Presets = Texts(GetSubMenu(Root, 2));

        Check("an & in a name is not an access key", Presets[0] == "Cats && dogs");
        Check("the list of presets is bounded", Presets.Count == 30 && Commands.Count == 33);
        DestroyMenu(Root);

        object Launch = new object();
        T("LaunchProgress").GetMethod("Begin", Any).Invoke(AccountManager.Progress, new object[] { Launch, "Launching", 2, null });
        Filled(out Root, out Commands);
        Check("no preset can cut a running launch short", Commands.Count == 3 && Texts(GetSubMenu(Root, 2)).Count == 1);
        DestroyMenu(Root);
        T("LaunchProgress").GetMethod("End", Any).Invoke(AccountManager.Progress, new object[] { Launch, "", "", "", false, null });
    }

    private static List<(string Name, IntPtr Window)> AccountWindows() => (List<(string, IntPtr)>)T("Classes.WindowNames").GetMethod("AccountWindows", Any).Invoke(null, null);

    private static void Windows()
    {
        FieldInfo Name = T("Classes.RobloxBackground").GetField("ProcessName", Any);
        object Real = Name.GetValue(null);

        Name.SetValue(null, "Runner");
        AccountManager.ListedAccounts = new List<Account> { new Account { Username = "alpha_name", Alias = "Bee", TrackerId = Tracker } };

        using Process Stand = Process.Start(new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath(), ArgumentList = { "-window", "-t", "x", "-b", Tracker } });
        using Process Other = Process.Start(new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath(), ArgumentList = { "-window", "-t", "x", "-b", "990000000009" } });

        try
        {
            Check("both stand-ins have a window", Until(() => { Stand.Refresh(); Other.Refresh(); return Stand.MainWindowHandle != IntPtr.Zero && Other.MainWindowHandle != IntPtr.Zero; }));

            List<(string Name, IntPtr Window)> Found = null;
            Check("only the window whose account is known is listed", Until(() => (Found = AccountWindows()).Count == 1) && Found[0].Window == Stand.MainWindowHandle);

            AccountManager.General.Set("HideUsernames", "true");
            Check("hidden usernames stay hidden", AccountWindows().All(Each => !Each.Name.Contains("alpha_name")));
            AccountManager.General.Set("HideUsernames", "false");

            AccountManager.ListedAccounts[0].Hidden = true;
            Check("an account on the Hidden tab is not listed", AccountWindows().Count == 0);
            AccountManager.ListedAccounts[0].Hidden = false;

            Stopwatch Clock = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) AccountWindows();
            Console.WriteLine($"Listing the Roblox windows: {Clock.Elapsed.TotalMilliseconds / 20:F2} ms");
        }
        finally { Stand.Kill(); Other.Kill(); Stand.WaitForExit(); Other.WaitForExit(); Name.SetValue(null, Real); }

        Check("a closed one is not listed", Until(() => AccountWindows().Count == 0));
    }

    #endregion

    private static bool Ask() => (bool)T("Program").GetMethod("AskRunningCopyToShow", Any).Invoke(null, null);

    private static void Signal()
    {
        Check("no running copy: the user is told", !Ask());

        T("Program").GetMethod("ListenForShowRequests", Any).Invoke(null, null);
        Check("a running copy is asked to show itself", Ask());

        T("Program").GetMethod("StopShowRequests", Any).Invoke(null, null);
        // Windows keeps the signal for a few milliseconds after nobody waits for it any more, longer on a busy PC
        Check("a closing copy can't be asked", Until(() => !Ask()));

        // Left signalled, it would run the wait without end
        using EventWaitHandle Foreign = new EventWaitHandle(true, EventResetMode.ManualReset, (string)T("Program").GetField("ShowRequestName", Any).GetRawConstantValue());
        T("Program").GetField("ShowRequestWait", Any).SetValue(null, null);
        T("Program").GetMethod("ListenForShowRequests", Any).Invoke(null, null);
        Check("a signal another program made is not listened to", T("Program").GetField("ShowRequestWait", Any).GetValue(null) == null);
        T("Program").GetMethod("StopShowRequests", Any).Invoke(null, null);
    }

    /// <summary>The setting switched on and off: nothing of the icon may stay behind.</summary>
    private static void OnAndOff()
    {
        using Process Self = Process.GetCurrentProcess();

        (uint Gdi, uint User) After(int Times)
        {
            for (int i = 0; i < Times; i++)
                foreach (string Step in new[] { "Apply", "Remove" }) T("UI.TrayIcon").GetMethod(Step, Any).Invoke(null, null);

            return (GetGuiResources(Self.Handle, 0), GetGuiResources(Self.Handle, 1));
        }

        (uint Gdi, uint User) First = After(5), Last = After(50);
        Console.WriteLine($"Icon on and off 5 times: {First.Gdi} GDI, {First.User} USER; 50 more: {Last.Gdi} GDI, {Last.User} USER");
        Check("switching the icon on and off leaves nothing behind", Last.Gdi <= First.Gdi + 2 && Last.User <= First.User + 2);
    }

    /// <summary>A pairing code must not stay good in a window that was hidden along with the main one.</summary>
    private static void Pairing()
    {
        Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        T("UI.AppTheme").GetMethod("Apply", Any).Invoke(null, new object[] { Ours });

        Window Main = new Window { Width = 300, Height = 200, ShowActivated = false };
        Ours.MainWindow = Main;
        Main.Show();

        Window Dialog = (Window)Activator.CreateInstance(T("UI.PhonePairDialog"), true);
        bool Closed = false;
        Dialog.Owner = Main;
        Dialog.ShowActivated = false;
        Dialog.Closed += (s, e) => Closed = true;
        Dialog.Show();

        void Settle() => Main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        Main.WindowState = WindowState.Minimized;
        Settle();
        Check("minimizing leaves the phone pairing window alone", !Closed);
        Main.WindowState = WindowState.Normal;
        Settle();
        Main.WindowState = WindowState.Minimized; // as MainWindow.OnClosing does
        Main.Hide();
        Settle();
        Check("hiding the app next to the clock ends phone pairing", Closed);

        if (!Closed) Dialog.Close();
        Main.Close();
    }

    /// <summary>Drives a Debug copy of the app from outside, the way Windows and Explorer do.</summary>
    private sealed class CopyOfTheApp
    {
        private readonly string Folder;
        private Process Running;

        public CopyOfTheApp(string Folder) => this.Folder = Folder;

        private void Start(string Settings, params string[] Arguments)
        {
            File.WriteAllText(Path.Combine(Folder, "RAMSettings.ini"), "[General]\r\nEnableMultiRbx=false\r\nHideRbxAlert=true\r\nAutoUpdate=false\r\nShowPresence=false\r\nCacheWarning=false\r\nDisableImages=true\r\nHotkeyShowWindow=Ctrl+Alt+Shift+F11\r\n" + Settings + "\r\n");

            ProcessStartInfo Info = new ProcessStartInfo(Path.Combine(Folder, "Roblox Account Manager.exe")) { WorkingDirectory = Folder, UseShellExecute = false };
            foreach (string Each in Arguments) Info.ArgumentList.Add(Each);
            Running = Process.Start(Info);
        }

        private List<(IntPtr Window, string Title, string Class)> Open()
        {
            List<(IntPtr, string, string)> Found = new List<(IntPtr, string, string)>();

            EnumWindows((Window, _) =>
            {
                GetWindowThreadProcessId(Window, out int Pid);

                if (Pid == Running.Id)
                {
                    StringBuilder Title = new StringBuilder(200), Class = new StringBuilder(200);
                    GetWindowText(Window, Title, 200);
                    GetClassName(Window, Class, 200);
                    Found.Add((Window, Title.ToString(), Class.ToString()));
                }

                return true;
            }, IntPtr.Zero);

            return Found;
        }

        private IntPtr Tray => Open().FirstOrDefault(Each => Each.Title == TrayTitle).Window;
        private IntPtr Main => Open().FirstOrDefault(Each => Each.Title == "Flam's Account Manager" && Each.Class.StartsWith("HwndWrapper") && GetWindow(Each.Window, 4) == IntPtr.Zero && GetWindowLong(Each.Window, -20) != 0x80).Window;
        private bool InTaskbar { get { IconId Id = new IconId { Size = (uint)Marshal.SizeOf<IconId>(), Window = Tray, Id = 1 }; return Shell_NotifyIconGetRect(ref Id, out _) == 0; } } // asks Windows, not the app
        private bool Shown => IsWindowVisible(Main) && !IsIconic(Main);
        private void Icon(int What) => PostMessage(Tray, 0x8042, IntPtr.Zero, (IntPtr)(0x10000 | What));
        private void CloseWindow() => PostMessage(Main, 0x10, IntPtr.Zero, IntPtr.Zero);
        private bool Ended(int Ms = 15000) => Running.WaitForExit(Ms);
        private string Log { get { try { using StreamReader Reader = new StreamReader(new FileStream(Path.Combine(Folder, "log.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); return Reader.ReadToEnd(); } catch (IOException) { return ""; } } }
        private string Saved(string Key)
        {
            try { return File.ReadLines(Path.Combine(Folder, "RAMSettings.ini")).FirstOrDefault(Line => Line.StartsWith(Key + "=", StringComparison.Ordinal))?.Substring(Key.Length + 1); }
            catch (IOException) { return null; } // being written
        }

        /// <summary>The app's start-up work has run: it holds the hotkey it registers there.</summary>
        private static bool StartedUp()
        {
            if (!RegisterHotKey(IntPtr.Zero, 1, 7, 0x7A)) return true;
            UnregisterHotKey(IntPtr.Zero, 1);
            return false;
        }

        private bool MenuOpen => Open().Any(Each => Each.Class == "#32768" && IsWindowVisible(Each.Window));
        private IntPtr Question => Open().FirstOrDefault(Each => Each.Title == "Close all Roblox").Window;

        // Up from nothing chosen is the last entry (Exit), up again the one above it (Close all Roblox)
        private void PickFromTheEnd(int Ups)
        {
            Icon(0x7B);
            Check("a right-click opens the menu", Until(() => MenuOpen));
            for (int i = 0; i < Ups; i++) PostMessage(Tray, 0x100, (IntPtr)0x26, IntPtr.Zero);
            PostMessage(Tray, 0x100, (IntPtr)0x0D, IntPtr.Zero);
        }

        private void PickExit() => PickFromTheEnd(1);

        // The question is only ever closed, which answers No: nothing is closed by these checks
        private void Dialogs()
        {
            PickFromTheEnd(2);
            Check("Close all Roblox asks first, with the window hidden", Until(() => IsWindowVisible(Question)) && !IsWindowVisible(Main));
            Icon(0x7B);
            Thread.Sleep(700);
            Check("no menu while a question waits", !MenuOpen);
            Icon(0x400);
            Thread.Sleep(700);
            Check("nor does the window open under it", IsWindowVisible(Question) && !IsWindowVisible(Main));
            PostMessage(Question, 0x10, IntPtr.Zero, IntPtr.Zero);
            Until(() => Question == IntPtr.Zero);
            Icon(0x400);
            Check("once it is answered the window opens", Until(() => Shown));

            PickFromTheEnd(2);
            Until(() => IsWindowVisible(Question));
            CloseWindow();
            Check("hiding the window takes its question along", Until(() => !IsWindowVisible(Main) && !IsWindowVisible(Question)));
            Icon(0x400);
            Check("and a click brings both back", Until(() => Shown && IsWindowVisible(Question)));
            PostMessage(Question, 0x10, IntPtr.Zero, IntPtr.Zero);
            Until(() => Question == IntPtr.Zero);
        }

        private void Trouble()
        {
            // Account Control can't have its port: that message must be findable, and must not hold up the rest of the start-up work
            TcpListener Taken = new TcpListener(IPAddress.Loopback, 0);
            Taken.Start();
            Start($"StartInTray=true\r\nCloseToTray=true\r\n\r\n[AccountControl]\r\nStartOnLaunch=true\r\nHivePort={((IPEndPoint)Taken.LocalEndpoint).Port}", "-startup");
            IntPtr Message() => Open().FirstOrDefault(Each => Each.Title == "Account Control" && IsWindowVisible(Each.Window)).Window;
            Check("a start-up problem is told with the window hidden", Until(() => Message() != IntPtr.Zero, 30000) && !IsWindowVisible(Main));
            Check("its message has a taskbar button", GetWindow(Message(), 4) == IntPtr.Zero);
            Check("the rest of the start-up work does not wait for the answer", Until(() => Saved("LastSeenVersion") != null) && Message() != IntPtr.Zero);
            PostMessage(Message(), 0x10, IntPtr.Zero, IntPtr.Zero);
            Until(() => Message() == IntPtr.Zero);
            Taken.Stop();

            // The settings file can't be written (an editor, a virus scanner, a full disk)
            using (new FileStream(Path.Combine(Folder, "RAMSettings.ini"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                PickExit();
                Check("Exit also ends the hidden app when its settings can't be saved", Ended());
            }

            if (!Running.HasExited) { Running.Kill(); Running.WaitForExit(); }
        }

        private (int Handles, uint Gdi, uint User) Measure(string When)
        {
            Thread.Sleep(3000);
            Running.Refresh();
            TimeSpan Before = Running.TotalProcessorTime;
            Thread.Sleep(10000);
            Running.Refresh();
            (int Handles, uint Gdi, uint User) Now = (Running.HandleCount, GetGuiResources(Running.Handle, 0), GetGuiResources(Running.Handle, 1));
            Console.WriteLine($"{When}: {(Running.TotalProcessorTime - Before).TotalMilliseconds:F0} ms CPU in 10 s, {Running.PrivateMemorySize64 / 1048576} MB private, {Now.Handles} handles, {Now.Gdi} GDI, {Now.User} USER");

            return Now;
        }

        private void HideAndShow(int Times)
        {
            for (int i = 0; i < Times; i++) { CloseWindow(); Until(() => !IsWindowVisible(Main)); Icon(0x400); Until(() => Shown); }
        }

        public void Run()
        {
            Check("the hotkey used to see the start-up work is free", !StartedUp());

            try
            {
                // The first start encrypts the made-up account file and says so: that message is closed (there is no icon yet then)
                File.WriteAllText(Path.Combine(Folder, "AccountData.json"), "[{\"Username\":\"alpha\",\"UserID\":101}]");
                Start("");
                Check("the made-up data is taken in", Until(() => { if (Tray == IntPtr.Zero) foreach (var Each in Open().Where(Each => IsWindowVisible(Each.Window))) PostMessage(Each.Window, 0x10, IntPtr.Zero, IntPtr.Zero); return Tray != IntPtr.Zero && Shown && StartedUp(); }, 30000));
                CloseWindow();
                Check("by default closing the window quits", Ended());

                Start("CloseToTray=true\r\nWindowWidth=1111\r\nWindowHeight=777\r\nWindowMaximized=true");
                Check("the window opens and the icon is there", Until(() => Shown && Tray != IntPtr.Zero && StartedUp(), 30000) && InTaskbar);
                CloseWindow();
                Check("closing hides it", Until(() => !IsWindowVisible(Main)) && !Running.HasExited);
                Measure("Hidden");
                Icon(0x400);
                Check("a click opens it again", Until(() => Shown));
                Check("and it is maximized as before", Until(() => IsZoomed(Main)));
                CloseWindow();
                Until(() => !IsWindowVisible(Main));
                Icon(0x405);
                Check("so does a click on a notification", Until(() => Shown));
                CloseWindow();
                Until(() => !IsWindowVisible(Main));
                Check("the running copy is reached", Ask());
                Check("opening the app again shows it", Until(() => Shown));
                PostMessage(Tray, RegisterWindowMessage("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(500);
                Check("the taskbar has the icon after it started again", InTaskbar);
                HideAndShow(20); // what is only made once is made by now
                (int Handles, uint Gdi, uint User) First = Measure("Open, after hiding and showing 20 times");
                HideAndShow(60);
                (int Handles, uint Gdi, uint User) Last = Measure("Open, after 60 more");
                Check("hiding and showing leaks nothing", Last.Handles <= First.Handles + 30 && Last.Gdi <= First.Gdi + 3 && Last.User <= First.User + 3);
                CloseWindow();
                Until(() => !IsWindowVisible(Main));
                Dialogs();
                CloseWindow();
                Until(() => !IsWindowVisible(Main));
                PickExit();
                Check("Exit ends the hidden app", Ended());
                Check("with exit code 0", Running.HasExited && Running.ExitCode == 0);
                Check("the size and maximized are saved", Saved("WindowMaximized") == "true" && Saved("WindowWidth") == "1111");
                Check("the hotkey was given back", !StartedUp());

                Start("StartInTray=true\r\nWindowWidth=1111\r\nWindowHeight=777\r\nWindowMaximized=false", "-startup");
                Check("started by Windows: the start-up work runs", Until(() => Tray != IntPtr.Zero && StartedUp(), 30000));
                Check("and the window stays hidden", !IsWindowVisible(Main) && Log.Contains("without opening the window"));
                PickExit();
                Check("Exit ends an app that was never opened", Ended());
                Check("which keeps the saved size", Saved("WindowMaximized") == "false" && Saved("WindowWidth") == "1111");

                Start("StartInTray=true\r\nWindowWidth=1111\r\nWindowHeight=777\r\nWindowMaximized=false", "-startup");
                Until(() => Tray != IntPtr.Zero && StartedUp(), 30000);
                Icon(0x400);
                Check("a click opens a window that started hidden", Until(() => Shown) && !IsZoomed(Main));
                CloseWindow();
                Check("with the setting off, closing the window quits", Ended());

                // Hidden from the start, last closed maximized
                Start("StartInTray=true\r\nWindowWidth=1111\r\nWindowHeight=777\r\nWindowMaximized=true", "-startup");
                Until(() => Tray != IntPtr.Zero && StartedUp(), 30000);
                Icon(0x400);
                Check("a window that started hidden opens maximized if it was", Until(() => Shown && IsZoomed(Main)));
                CloseWindow();
                Ended();
                Check("and keeps its size for later", Saved("WindowMaximized") == "true" && Saved("WindowWidth") == "1111" && Saved("WindowHeight") == "777");

                Trouble();

                Start("StartInTray=true");
                Check("opened by the user: the window opens", Until(() => Shown, 30000));
                CloseWindow();
                Ended();

                Start("ShowTrayIcon=false\r\nCloseToTray=true\r\nStartInTray=true", "-startup");
                Check("without the icon the window always opens", Until(() => Shown, 30000) && Tray == IntPtr.Zero);
                CloseWindow();
                Check("and closing it quits", Ended());

                Start("CloseToTray=true");
                Until(() => Shown && StartedUp(), 30000);
                foreach ((IntPtr Window, _, _) in Open()) PostMessage(Window, 0x11, IntPtr.Zero, IntPtr.Zero);
                Check("signing out of Windows ends the app", Ended());

                Start("StartInTray=true\r\nCloseToTray=true", "-startup");
                Until(() => Tray != IntPtr.Zero && StartedUp(), 30000);
                Icon(0x7B);
                Check("the menu opens for an app that started hidden", Until(() => MenuOpen));
                foreach ((IntPtr Window, _, _) in Open()) PostMessage(Window, 0x11, IntPtr.Zero, IntPtr.Zero);
                Check("signing out ends it with its menu open too", Ended() && Running.ExitCode == 0);

                foreach (string Line in Log.Split('\n').Where(Line => Line.Contains(" ERROR ")).Distinct().Take(10)) Console.WriteLine("log: " + Line.Trim());
            }
            finally { if (Running != null && !Running.HasExited) Running.Kill(); }
        }
    }

    private delegate bool EnumProc(IntPtr Window, IntPtr Param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc Each, IntPtr Param);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr Window, out int Pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr Window, StringBuilder Text, int Max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr Window, StringBuilder Text, int Max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr Window, uint What);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr Window, int What);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr Window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr Window, uint Message, IntPtr W, IntPtr L);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string Name);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr Window, int Id, uint Modifiers, uint Key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr Window, int Id);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr Process, uint Which);
    [StructLayout(LayoutKind.Sequential)] private struct IconId { public uint Size; public IntPtr Window; public uint Id; public Guid Item; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconId Id, out Rect Where);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr Menu);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr Menu);
    [DllImport("user32.dll")] private static extern IntPtr GetSubMenu(IntPtr Menu, int At);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(IntPtr Menu, int At);
    [DllImport("user32.dll")] private static extern uint GetMenuState(IntPtr Menu, uint Item, uint Flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuString(IntPtr Menu, uint Item, StringBuilder Text, int Max, uint Flags);
}
