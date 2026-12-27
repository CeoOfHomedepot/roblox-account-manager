using log4net;
using log4net.Appender;
using log4net.Config;
using Microsoft.Win32;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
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
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>What Settings, the account list's menus and the Performance settings window show, and when. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();
    private static readonly List<string> Boxes = new List<string>();
    private static bool Accept;
    private static MainWindow Shell;
    private static string Pictures;
    private static Account Alpha, Bravo;

    [STAThread]
    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        Pictures = Args.Length > 1 ? Directory.CreateDirectory(Args[1]).FullName : null;

        return Run();
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegLoadAppKey(string File, out IntPtr Key, int Access, int Options, int Reserved);
    [DllImport("advapi32.dll")] private static extern int RegOverridePredefKey(IntPtr Key, IntPtr With);
    [DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr Key);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMSettingsTest-" + Guid.NewGuid().ToString("N"));
        foreach (string Old in Directory.GetDirectories(Path.GetTempPath(), "RAMSettingsTest-*")) try { Directory.Delete(Old, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { } // Windows lets go of the throw-away registry only when the test has ended
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        File.WriteAllText("RAMSettings.ini", "[General]\r\nDisableImages=true\r\nCacheWarning=false\r\nShowAccountControl=false\r\nShowAdvancedSettings=false\r\n");

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        IntPtr User = unchecked((IntPtr)(int)0x80000001), Hive = IntPtr.Zero;

        try
        {
            // "Run when Windows starts" is on the page: a throw-away registry stands in for this user's
            const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
            if (RegLoadAppKey(Path.Combine(Work, "user.hive"), out Hive, 0xF003F, 1, 0) != 0 || RegOverridePredefKey(User, Hive) != 0) { Console.WriteLine("FAILED: the throw-away registry could not be used"); return 1; }
            using (RegistryKey Key = Registry.CurrentUser.OpenSubKey(RunKey)) if (Key != null) { Console.WriteLine("FAILED: the throw-away registry is not empty"); return 1; }

            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); // as inside the app: what is awaited comes back to this thread
            AppTheme.Apply(Ours);
            AnswerBoxes();

            Account Made(string Name, long Id, string Group) => new Account { Username = Name, RobloxId = Id, Alias = "", Group = Group, Description = "", LastUse = DateTime.Now };
            Alpha = Made("Alpha_real", 1, "001 My_Mains"); Bravo = Made("Bravo_real", 2, "Farm");
            AccountManager.ListedAccounts = new List<Account> { Alpha, Bravo };
            typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.WatcherControl").GetMethod("Start", Any).Invoke(null, null); // part of the start-up; it is off

            Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 1650, ShowInTaskbar = false, ShowActivated = false };
            typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
            Ours.MainWindow = Shell;
            Shell.Show();
            Pump(300);

            foreach (Action Part in new Action[] { GeneralTab, LaunchingTab, AlertsTab, WatcherTab, Positions, AccountMenu, RenamingGroups, OwnTabs, UniqueGroups, Shuffle, RecentFollows, PerformanceWindow, PlaytimeWindow, Answers })
                try { Part(); }
                catch (Exception x) { Check($"{Part.Method.Name} ended early: {x}", false); }

            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.Contains("Failed to look up") && !Each.RenderedMessage.Contains("Failed to get presence")).Select(Each => Each.RenderedMessage + Each.GetExceptionString()).ToArray();
            Check("nothing went wrong in the app: " + string.Join(" | ", Errors), Errors.Length == 0);

            typeof(MainWindow).GetProperty("Exiting").SetValue(Shell, true);
        }
        finally
        {
            RegOverridePredefKey(User, IntPtr.Zero);
            if (Hive != IntPtr.Zero) RegCloseKey(Hive);
            GC.Collect(); GC.WaitForPendingFinalizers(); // what is still open of the registry
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    #region Tools

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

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

    /// <summary>Every message box is answered: with its first button when Accept is set, else by closing it.</summary>
    private static void AnswerBoxes()
    {
        DispatcherTimer Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            foreach (MessageDialog Box in Application.Current.Windows.OfType<MessageDialog>().ToList())
            {
                Boxes.Add(Box.Title + ": " + typeof(MessageDialog).GetField("PlainText", Any).GetValue(Box));

                if (Accept) Click(Ui.Descendants<Button>(Box).First(Each => Each.IsVisible && Each.IsDefault));
                else Box.Close();
            }
        };
        Timer.Start();
    }

    private static string Asked() { Pump(150); string All = string.Join(" | ", Boxes); Boxes.Clear(); return All; }

    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);
    private static Type Of(string Name) => typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes." + Name);
    private static T Part<T>(string Type, string Name) => (T)Of(Type).GetField(Name, Any).GetValue(null);
    private static T Static<T>(string Type, string Name, bool Method) => (T)Of(Type).GetMethod(Name, Any).Invoke(null, null);
    private static T Static<T>(string Type, string Name) => (T)(Of(Type).GetProperty(Name, Any)?.GetValue(null) ?? Of(Type).GetField(Name, Any).GetValue(null));
    private static bool Remembers => Static<bool>("WatcherControl", "RememberPositions");
    private static AccountsPage Accounts => (AccountsPage)typeof(MainWindow).GetMethod("ShowPage", Any).Invoke(Shell, new object[] { AppPage.Accounts });
    private static SettingsGroup General => AccountManager.General;
    private static SettingsPage Page;

    private static void Click(System.Windows.Controls.Primitives.ButtonBase What)
    {
        if (What is System.Windows.Controls.Primitives.ToggleButton Box) Box.IsChecked = Box.IsChecked != true;
        What.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(30);
    }

    private static StackPanel Open(string Tab)
    {
        Shell.Navigate(AppPage.Settings);
        Page = (SettingsPage)typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Shell);
        typeof(SettingsPage).GetMethod("Open", Any).Invoke(Page, new object[] { Tab, null });
        Pump(120);

        return (StackPanel)((Grid)((ScrollViewer)((TabItem)Part<TabControl>(Page, "Tabs").SelectedItem).Content).Content).Children[0];
    }

    /// <summary>The names of the settings that can be seen, in order.</summary>
    private static List<string> Rows(StackPanel Body) => Ui.Descendants<TextBlock>(Body).Where(Each => Each.IsVisible && Each.Text.Length > 0).Select(Each => Each.Text).ToList();
    private static bool Shows(StackPanel Body, string Title) => Rows(Body).Contains(Title);

    /// <summary>The control beside a setting's name.</summary>
    private static T Beside<T>(StackPanel Body, string Title) where T : FrameworkElement
    {
        for (DependencyObject At = Ui.Descendants<TextBlock>(Body).First(Each => Each.Text == Title); At != null; At = VisualTreeHelper.GetParent(At))
            if (Ui.Descendants<T>(At).FirstOrDefault() is T Found) return Found;

        return null;
    }

    private static void Turn(StackPanel Body, string Title, bool On)
    {
        CheckBox Box = Beside<CheckBox>(Body, Title);

        if (Box.IsChecked != On) Click(Box);
    }

    /// <summary>Drawn from the page itself: Windows paints nothing of a window that is off the screen.</summary>
    private static void Picture(FrameworkElement Of, string Name)
    {
        if (Pictures == null) return;

        Pump(200);

        FrameworkElement Root = Of is Window Whole ? (FrameworkElement)VisualTreeHelper.GetChild(Whole, 0) : Of;
        DrawingVisual Sheet = new DrawingVisual();
        Rect Size = new Rect(0, 0, Root.ActualWidth, Root.ActualHeight);

        using (DrawingContext Draw = Sheet.RenderOpen())
        {
            Draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, Size);
            Draw.DrawRectangle(new VisualBrush(Root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, Size);
        }

        RenderTargetBitmap Map = new RenderTargetBitmap((int)Size.Width, (int)Size.Height, 96, 96, PixelFormats.Pbgra32);
        Map.Render(Sheet);

        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(Map));
        using FileStream To = File.Create(Path.Combine(Pictures, Name + ".png"));
        Png.Save(To);
    }

    #endregion

    private static void GeneralTab()
    {
        StackPanel Body = Open("General");
        string[] Extra = { "Draw the interface with the graphics card", "Reset \"Don't show again\" answers" };

        Check("General: the extra settings are not there", !Extra.Any(Each => Shows(Body, Each)));
        Check("but one that was changed is", Shows(Body, "Do not load images"));
        Picture(Shell, "general");

        // Both kinds of dot in one setting, which keeps what was chosen before
        ComboBox Dots = Beside<ComboBox>(Body, "Status dots");
        Check("Status dots: both to begin with", Dots.SelectedIndex == 0);
        foreach ((int Pick, string Online, string NoUnused) in new[] { (1, "true", "true"), (2, "false", "false"), (3, "false", "true"), (0, "true", "false") })
        {
            Dots.SelectedIndex = Pick;
            Check($"Status dots: choice {Pick}", General.Get("ShowPresence") == Online && General.Get("DisableAgingAlert") == NoUnused);
        }

        Check("no icon settings missing while the icon is on", Shows(Body, "Keep running when the window is closed") && Shows(Body, "Windows notifications"));
        Turn(Body, "Show an icon next to the clock", false);
        Check("without the icon, what needs it is gone", !Shows(Body, "Keep running when the window is closed") && !Shows(Body, "Windows notifications") && !Shows(Body, "Start without opening the window"));
        Turn(Body, "Show an icon next to the clock", true);
        Check("and back with it", Shows(Body, "Keep running when the window is closed") && !Shows(Body, "Start without opening the window"));
        Turn(Body, "Run when Windows starts", true);
        Check("starting hidden needs both", Shows(Body, "Start without opening the window"));
        Turn(Body, "Run when Windows starts", false);

        TabItem Tab(string Name) => Part<TabControl>(Page, "Tabs").Items.OfType<TabItem>().First(Each => (string)Each.Tag == Name);
        Check("the Watcher has its tab, the developer's is hidden", Tab("Watcher").Visibility == Visibility.Visible && Tab("Developer").Visibility != Visibility.Visible);
        Turn(Body, "Show advanced settings", true);
        Check("advanced: the extra settings are there at once", Extra.All(Each => Shows(Body, Each)) && Tab("Developer").Visibility == Visibility.Visible);
        Picture(Shell, "general-advanced");
        StackPanel Launching = Open("Launching");
        Check("also on Launching", Shows(Launching, "Custom ClientAppSettings") || Rows(Launching).Any(Each => Each.Contains("ClientAppSettings")));
        Turn(Open("General"), "Show advanced settings", false);
        Check("and gone again", !Extra.Any(Each => Shows(Body, Each)) && !Rows(Open("Launching")).Any(Each => Each.Contains("ClientAppSettings")));

        // An answer to forget, given while Settings was not open, brings its button; it stays after that
        Shell.Navigate(AppPage.Accounts); Pump(50);
        General.Set("HideRbxAlert", "true");
        Body = Open("General");
        Check("an answer that is not asked for again: the way back shows", Shows(Body, Extra[1]) && !Shows(Body, Extra[0]));
        General.Set("HideRbxAlert", "false");
        Turn(Body, "Show an icon next to the clock", false); Turn(Body, "Show an icon next to the clock", true);
        Check("and doesn't go away by itself", Shows(Body, Extra[1]));

        foreach (string Gone in new[] { "PresenceUpdateRate", "MaxRecentGames", "CacheWarningMB", "TrimMemoryWhenIdle", "BrowserLowMemory" }) Check($"{Gone} is not written any more", !General.Has(Gone));
        Check("no message box came up", Asked() == "");
    }

    private static void LaunchingTab()
    {
        StackPanel Body = Open("Launching");
        Picture(Shell, "launching");

        // One setting for "how long" and "whether at all"
        ComboBox Wait = Beside<ComboBox>(Body, "Wait between accounts");
        NumberBox Seconds = Beside<NumberBox>(Body, "Wait between accounts");
        Check("a wait of some seconds to begin with", Wait.SelectedIndex == 0 && Seconds.IsVisible && Seconds.Value == General.Get<int>("AccountJoinDelay"));
        Wait.SelectedIndex = 1; Pump(30);
        Check("until it has opened: the number still counts for scripts, so it stays", General.Get<bool>("AsyncJoin") && Seconds.IsVisible);
        Wait.SelectedIndex = 0; Pump(30);
        Check("and back", !General.Get<bool>("AsyncJoin") && Seconds.IsVisible);

        const string Pause = "Pause between batches (seconds)";
        NumberBox Batch = Beside<NumberBox>(Body, "Launch in batches of");
        Batch.Value = 0; Pump(30);
        Check("no batches: no pause between them", !Shows(Body, Pause));
        Batch.Value = 5; Pump(30);
        Check("batches: the pause", Shows(Body, Pause) && AccountManager.LaunchBatchSize == 5);
        Batch.Value = 0;

        // Window layout
        ComboBox Layout = Beside<ComboBox>(Body, "Layout");
        string[] Of = { "Window width", "Window height", "Gap between windows (pixels)", "Open windows" };
        string Also() => string.Join(",", Of.Where(Each => Shows(Body, Each)).Select(Each => Each[0] + "" + Each.Length));
        Check("off: nothing else to choose", Also() == "");
        Layout.SelectedIndex = 1; Pump(30);
        Check("remember positions: nothing either", Remembers && Also() == "");
        Layout.SelectedIndex = 2; Pump(30);
        Check("a grid has a size, and positions are no longer remembered: " + Also(), !Remembers && Of.All(Each => Shows(Body, Each)));
        Picture(Shell, "launching-grid");
        Layout.SelectedIndex = 3; Pump(30);
        Check("Screen shows with more than one only", Shows(Body, "Screen") == (Static<System.Collections.IList>("WindowArranger", "Screens", true).Count > 1));
        Check("fit all needs no size", !Shows(Body, Of[0]) && !Shows(Body, Of[1]) && Shows(Body, Of[2]) && Shows(Body, Of[3]));
        Layout.SelectedIndex = 0; Pump(30);
        Check("off again", Also() == "");

        // Only the switch: the thread that presses keys is started with the app, so no window is ever touched here
        const string AntiAfk = "Keep accounts from being kicked for being idle", Every = "Press every (minutes)";
        Check("Anti-AFK off: only its switch", Shows(Body, AntiAfk) && !Shows(Body, Every) && !Shows(Body, "Key to press"));
        Turn(Body, AntiAfk, true);
        Check("on: more to choose", Shows(Body, Every) && Shows(Body, "Key to press") && !Shows(Body, "Let Account Control keep its accounts awake"));
        Picture(Shell, "launching-antiafk");
        Turn(Body, AntiAfk, false);
        Check("off: gone again", !Shows(Body, Every));

        // Something under Advanced that was changed shows the card, also without the advanced settings
        const string Behind = "Keep Roblox from running in the background";
        Check("Advanced is hidden as nothing in it was changed", !Shows(Body, Behind));
        General.Set("ServerRegionFormat", "<country>");
        Shell.Navigate(AppPage.Accounts); Pump(50); Body = Open("Launching");
        Check("a region format of one's own: it is there", Shows(Body, Behind) && Shows(Body, "Region format"));
        General.Set("ServerRegionFormat", AccountManager.DefaultRegionFormat);
        Check("no message box came up", Asked() == "");
    }

    private static void AlertsTab()
    {
        StackPanel Body = Open("Alerts");
        Picture(Shell, "alerts");
        Check("no webhook: no kinds of alert to choose", !Rows(Body).Any(Each => Each.Contains("crash", StringComparison.OrdinalIgnoreCase) && Beside<CheckBox>(Body, Each) != null && !Each.Contains('.')));
        Check("no phone: nothing about phones to set", !Shows(Body, "Phones") && !Shows(Body, "Let paired phones run scripts"));
        Check("no message box came up", Asked() == "");
    }

    private static void WatcherTab()
    {
        StackPanel Body = Open("Watcher");
        int Off = Rows(Body).Count;
        Picture(Shell, "watcher-off");
        string Master = Rows(Body).First(Each => Each.StartsWith("Enable") || Each.StartsWith("Watch"));
        Turn(Body, Master, true);
        int On = Rows(Body).Count;
        Check($"the Watcher's rules show once it is on ({Off} texts, then {On})", Static<bool>("WatcherControl", "Enabled") && On > Off + 4);
        Picture(Shell, "watcher-on");
        Check("nothing about window titles or how often it looks", !Rows(Body).Any(Each => Each.Contains("title", StringComparison.OrdinalIgnoreCase) || Each.Contains("interval", StringComparison.OrdinalIgnoreCase)));
        Turn(Body, Master, false);
        Check("and go with it", Rows(Body).Count == Off);
        Check("no message box came up", Asked() == "");
    }

    private static void Positions()
    {
        // Positions are remembered without the Watcher, which then closes nothing
        void Remember(bool On) => Of("WatcherControl").GetProperty("RememberPositions", Any).SetValue(null, On);
        bool Looks() => Part<DispatcherTimer>("WatcherControl", "ScanTimer").IsEnabled;

        Check("neither: nothing is looked at", !Looks());
        Remember(true);
        Check("only positions: it looks, for positions only", Looks() && Static<bool>("ClientWatcher", "OnlyPositions") && Static<bool>("ClientWatcher", "RememberWindowPositions") && AccountManager.Watcher.Get<bool>("SaveWindowPositions"));
        General.Set("WindowLayout", "Grid"); Remember(true);
        Check("a grid with it, as older versions allowed: its places are not remembered", !Looks());
        General.Set("WindowLayout", "Off"); Remember(true);
        Check("without the grid it looks again", Looks());
        Of("WatcherControl").GetMethod("SetEnabled", Any).Invoke(null, new object[] { true });
        Check("both", Looks() && !Static<bool>("ClientWatcher", "OnlyPositions"));
        Remember(false);
        Check("only the Watcher", Looks() && !Static<bool>("ClientWatcher", "OnlyPositions") && !Static<bool>("ClientWatcher", "RememberWindowPositions"));
        Of("WatcherControl").GetMethod("SetEnabled", Any).Invoke(null, new object[] { false });
        Check("neither again", !Looks());
    }

    private static IEnumerable<string> Items(ItemsControl Of) => Of.Items.OfType<MenuItem>().Where(Each => Each.Visibility == Visibility.Visible).Select(Each => (string)Each.Header);
    private static MenuItem Item(ItemsControl Of, string Header) => Of.Items.OfType<MenuItem>().First(Each => (string)Each.Header == Header);
    private static int Count(ItemsControl Of) => Of.Items.OfType<MenuItem>().Where(Each => Each.Visibility == Visibility.Visible).Sum(Each => 1 + Count(Each));

    private static void AccountMenu()
    {
        Shell.Navigate(AppPage.Accounts); Pump(200);

        ListView List = Part<ListView>(Accounts, "AccountsView");
        ContextMenu Menu = List.ContextMenu;
        void Opening(object From) // what opening the menu does, without a mouse
        {
            ContextMenuEventArgs e = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), Any, null, new object[] { From, true }, null);
            typeof(AccountsPage).GetMethod("AccountsView_ContextMenuOpening", Any).Invoke(Accounts, new object[] { List, e });
            Handled = e.Handled;
        }

        List.SelectedItem = Alpha; Pump(50);
        Opening(List);
        Check("the account menu opens", !Handled);
        Check("rejoining after a crash is on the first level", Items(Menu).Contains("Rejoin if Roblox Crashes"));
        Check("what is elsewhere is gone", !Items(Menu).Concat(Items(Item(Menu, "More"))).Any(Each => Each is "Add Account" or "Open Performance Mode" or "Groups" or "About" or "Sort Alphabetically" or "Dump Details" or "Hide Group"));
        Check("no developer items", !Items(Item(Menu, "More")).Contains("Developer") && !Items(Item(Item(Menu, "More"), "Open Browser")).Contains("URL..."));
        Check("nor Account Control, which is not in use", !Items(Item(Menu, "More")).Contains("Add to Account Control"));
        Console.WriteLine($"  the account menu has {Count(Menu)} items");
        Menu.PlacementTarget = List; Menu.IsOpen = true; Picture(Menu, "menu-account"); Menu.IsOpen = false;

        AccountManager.Developer.Set("DevMode", "true"); General.Set(AccountManager.ShowAccountControlKey, "true");
        Opening(List);
        Check("both once they are turned on, without a restart", Items(Item(Menu, "More")).Contains("Developer") && Items(Item(Menu, "More")).Contains("Add to Account Control") && Items(Item(Item(Menu, "More"), "Open Browser")).Contains("URL..."));
        AccountManager.Developer.Set("DevMode", "false"); General.Set(AccountManager.ShowAccountControlKey, "false");

        // The button beside the search box
        ContextMenu Lists = (ContextMenu)typeof(AccountsPage).GetMethod("ListMenu", Any).Invoke(Accounts, null);
        Check("the list's own menu: " + string.Join(", ", Items(Lists)), Items(Lists).SequenceEqual(new[] { "Sort Alphabetically...", "Hide Group \"My__Mains\"", "Rename Group \"My__Mains\"...", "Move Group \"My__Mains\" to Tab", "Show Groups", "Collapse All Groups", "Expand All Groups", "How groups work" }));
        bool Groups() => Part<bool>(Accounts, "ShowGroups");
        if (!Groups()) { Item(Lists, "Show Groups").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(200); Lists = (ContextMenu)typeof(AccountsPage).GetMethod("ListMenu", Any).Invoke(Accounts, null); }
        Check("groups are on, and ticked", Groups() && Item(Lists, "Show Groups").IsChecked && Item(Lists, "Collapse All Groups").IsEnabled);
        Lists.PlacementTarget = List; Lists.IsOpen = true; Picture(Lists, "menu-list"); Lists.IsOpen = false;
        Picture(Shell, "accounts");

        // A group's heading
        AccountGroup Group = AccountGroups.For("001 My_Mains");
        ContextMenu Heading = (ContextMenu)typeof(AccountsPage).GetMethod("GroupMenu", Any).Invoke(Accounts, new object[] { Group });
        Check("a heading's menu: " + string.Join(", ", Items(Heading)), Items(Heading).First() == "Hide Group \"My__Mains\"" && Items(Heading).Contains("Show Groups"));
        Heading.IsOpen = true; Picture(Heading, "menu-group"); Heading.IsOpen = false;
        TextBlock Title = Ui.Descendants<TextBlock>(List).FirstOrDefault(Each => Each.Text == "My_Mains" && Each.IsVisible);
        Check("the heading is on screen", Title != null);
        if (Title != null) { Opening(Title); Check("right-clicking it opens its menu, not the accounts'", Handled); }
        TextBlock Name = Ui.Descendants<TextBlock>(List).FirstOrDefault(Each => Each.Text == "Alpha_real" && Each.IsVisible);
        if (Name != null) { Opening(Name); Check("an account under it opens the accounts' menu", !Handled); } else Check("the account is on screen", false);

        Heading.Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(200);
        Check("Hide Group hides it", !List.Items.Contains(Alpha) && List.Items.Contains(Bravo));
        HiddenAccounts.UnhideGroups(new[] { "001 My_Mains" }); Pump(200);

        // The same without a heading, for the selected accounts
        ContextMenu Again() => (ContextMenu)typeof(AccountsPage).GetMethod("ListMenu", Any).Invoke(Accounts, null);
        List.SelectedItems.Clear(); Pump(50);
        Check("nothing selected: no group to hide", !Items(Again()).Any(Each => Each.StartsWith("Hide")));
        List.SelectedItems.Add(Alpha); List.SelectedItems.Add(Bravo); Pump(50);
        Item(Again(), "Hide the 2 Groups of the Selected Accounts").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(200);
        Check("both groups are hidden", !List.Items.Contains(Alpha) && !List.Items.Contains(Bravo));
        HiddenAccounts.UnhideGroups(new[] { "001 My_Mains", "Farm" }); Pump(200);
        Check("and back", List.Items.Contains(Alpha) && List.Items.Contains(Bravo));

        Item(Lists, "Collapse All Groups").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(100);
        Check("Collapse All Groups", AccountGroups.For("Farm").IsCollapsed);
        Item(Lists, "Expand All Groups").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(100);
        Check("Expand All Groups", !AccountGroups.For("Farm").IsCollapsed);
        Item(Lists, "How groups work").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check("How groups work", Asked().Contains("right-click a group's name"));
    }

    // Everything kept by a group's name has to go along when it is renamed
    private static void RenamingGroups()
    {
        Shell.Navigate(AppPage.Accounts);
        ListView List = Part<ListView>(Accounts, "AccountsView");
        ComboBox Filter = Part<ComboBox>(Accounts, "GroupFilter");
        Account Gone = new Account { Username = "Gone_real", RobloxId = 3, Alias = "", Group = "Farm", Description = "", LastUse = DateTime.Now };
        AccountManager.ListedAccounts.Add(Gone); AccountManager.RaiseAccountsChanged(); Pump(200);

        string Offered = null;

        // Chooses Rename in the heading's menu and types a name (null: cancels)
        void Rename(string Which, string Typed)
        {
            ContextMenu Heading = (ContextMenu)typeof(AccountsPage).GetMethod("GroupMenu", Any).Invoke(Accounts, new object[] { AccountGroups.For(Which) });
            DispatcherTimer Typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            Typing.Tick += (s, e) =>
            {
                if (Application.Current.Windows.OfType<InputDialog>().FirstOrDefault(Each => Each.IsLoaded) is not InputDialog Box) return;
                Typing.Stop();
                TextBox Line = (TextBox)Box.FindName("Line");
                Offered = Line.Text;
                if (Typed == null) { Box.Close(); return; }
                Line.Text = Typed;
                Click((Button)Box.FindName("Accept"));
            };
            Typing.Start();
            Heading.Items.OfType<MenuItem>().First(Each => ((string)Each.Header).StartsWith("Rename Group")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Typing.Stop(); Pump(200);
        }

        string Json(string Key) => General.Get(Key) ?? "";

        string FarmKey = ScriptSettings.OfGroup("Farm"), CropsKey = ScriptSettings.OfGroup("Crops");
        System.Collections.IDictionary Scripts = (System.Collections.IDictionary)typeof(ScriptSettings).GetMethod("All", Any).Invoke(null, null);
        object Script = Activator.CreateInstance(typeof(ScriptSettings).GetNestedType("Script", Any), true);
        ScriptSetting Speed = new ScriptSetting { Name = "Speed", Text = "Speed", Default = new Newtonsoft.Json.Linq.JValue(1) };
        Script.GetType().GetField("List").SetValue(Script, Newtonsoft.Json.Linq.JArray.Parse("[{\"Name\":\"Speed\",\"Default\":1}]"));
        ((List<ScriptSetting>)Script.GetType().GetField("Settings").GetValue(Script)).Add(Speed);
        Scripts["Demo"] = Script;
        ScriptSettings.Set("Demo", FarmKey, "Speed", 7);
        ScriptSettings.Set("Demo", CropsKey, "Speed", 3); // left from a group that is gone
        Rule Kept = new Rule { Stat = "Gold", When = RuleWhen.Above, Value = "5", For = FarmKey }, Other = new Rule { Stat = "Gold", When = RuleWhen.Above, Value = "5" }, Left = new Rule { Stat = "Gold", When = RuleWhen.Below, Value = "5", For = CropsKey, Then = RuleThen.Close };
        Rules.Replace(null, Left); Rules.Replace(null, Kept); Rules.Replace(null, Other);
        int SpeedOf(string Key) => (int)ScriptSettings.Of("Demo", Key)[0].Value;

        AccountGroups.MoveGroup("Farm", "001 My_Mains", false);
        AccountGroups.For("Farm").IsCollapsed = true;
        AccountManager.RemoveAccounts(new[] { Gone }); Pump(100);
        typeof(AccountsPage).GetField("GroupShown", Any).SetValue(Accounts, "Farm"); AccountManager.RaiseAccountsChanged(); Pump(200);

        Rename("Farm", null); Rename("Farm", "  "); Rename("Farm", " Farm ");
        Check("cancelled, empty or the same: nothing happens", Offered == "Farm" && Bravo.Group == "Farm" && Asked() == "");

        Rename("Farm", " Crops ");
        Check("renamed without a question", Bravo.Group == "Crops" && Asked() == "");
        Check("others are left alone", Alpha.Group == "001 My_Mains");
        Check("still collapsed: " + Json("CollapsedGroups"), AccountGroups.For("Crops").IsCollapsed && Json("CollapsedGroups") == "[\"Crops\"]");
        Check("in its old place: " + Json("GroupOrder"), Json("GroupOrder").StartsWith("[\"Crops\",") && !Json("GroupOrder").Contains("Farm") && AccountGroups.Compare("Crops", "001 My_Mains") < 0);
        Check("the filter stays on it", Part<string>(Accounts, "GroupShown") == "Crops" && Filter.SelectedIndex > 0 && List.Items.Count == 1);
        Check("its script settings went along", SpeedOf(CropsKey) == 7 && SpeedOf(FarmKey) == 1);
        Check("and its rules", Kept.For == CropsKey && Other.For == ScriptSettings.Everyone);
        Check("they stay on, but one left from a group that is gone is switched off", Kept.On && Other.On && !Left.On);
        Check("both on disk", File.ReadAllText("ScriptSettings.json").Contains(CropsKey) && !File.ReadAllText("ScriptSettings.json").Contains(FarmKey) && File.ReadAllText("StatRules.json").Contains(CropsKey) && !File.ReadAllText("StatRules.json").Contains(FarmKey));
        AccountManager.UndoRemove(); Pump(200);
        Check("one that is put back is in the renamed group", Gone.Group == "Crops" && AccountManager.ListedAccounts.Contains(Gone));

        // Hidden
        typeof(AccountsPage).GetField("GroupShown", Any).SetValue(Accounts, null);
        HiddenAccounts.HideGroups(new[] { "Crops" }); Pump(200);
        Rename("Crops", "Farm");
        Check("still hidden: " + Json("HiddenGroups"), HiddenAccounts.IsGroupHidden("Farm") && !HiddenAccounts.IsGroupHidden("Crops") && Json("HiddenGroups") == "[\"Farm\"]" && !List.Items.Contains(Bravo));

        // Into one that exists
        Accept = false; Rename("Farm", "001 My_Mains");
        Check("asks before two groups become one, and No leaves it", Asked().Contains("There already is a group") && Bravo.Group == "Farm");
        Accept = true; Rename("Farm", "001 My_Mains");
        Check("Yes puts them together", Asked().Contains("There already is a group") && Bravo.Group == "001 My_Mains" && Gone.Group == "001 My_Mains");
        Check("what was hidden stays off the main list", HiddenAccounts.IsHidden(Bravo) && !HiddenAccounts.IsHidden(Alpha) && List.Items.Contains(Alpha) && !List.Items.Contains(Bravo));

        // An account without a group is listed under Default
        Gone.Group = null; Gone.Hidden = false; AccountManager.RaiseAccountsChanged(); Pump(100);
        Rename("", "Loose");
        Check("accounts without a group", Offered == "Default" && Gone.Group == "Loose");

        // As it was
        Rules.Replace(Left, null); Rules.Replace(Kept, null); Rules.Replace(Other, null); ScriptSettings.Remove("Demo");
        AccountManager.ListedAccounts.Remove(Gone); Bravo.Group = "Farm"; Bravo.Hidden = false;
        AccountGroups.SetCollapsed(new[] { "Farm", "001 My_Mains" }, false);
        AccountManager.RaiseAccountsChanged(); Pump(200); Asked(); Accept = false;
    }

    /// <summary>Does something that asks for a text, and types each of these in turn (null: cancels).</summary>
    private static void Typing(Action Do, params string[] Texts)
    {
        Queue<string> Left = new Queue<string>(Texts);
        InputDialog Last = null;
        DispatcherTimer Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            if (Application.Current.Windows.OfType<InputDialog>().FirstOrDefault(Each => Each.IsLoaded && Each != Last) is not InputDialog Box) return;
            Last = Box;
            string Typed = Left.Count > 0 ? Left.Dequeue() : null;
            if (Typed == null) { Box.Close(); return; }
            ((TextBox)Box.FindName("Line")).Text = Typed;
            Click((Button)Box.FindName("Accept"));
        };
        Timer.Start();
        Do();
        Timer.Stop(); Pump(200);
        Check("every text was asked for", Left.Count == 0);
    }

    private static Account[] Farmers;
    private static ListView List => Part<ListView>(Accounts, "AccountsView");
    private static WrapPanel Strip => Part<WrapPanel>(Accounts, "TabStrip");
    private static List<RadioButton> Own => Strip.Children.OfType<RadioButton>().Where(Each => Each.Tag is AccountTab).ToList();
    private static string Order => string.Join(",", AccountTabs.All.Select(Each => Each.Name));
    private static AccountTab Tab(string Name) => AccountTabs.All.First(Each => Each.Name == Name);
    private static void OpenTab(string Name) { (Name is "Accounts" or "Hidden" ? Part<RadioButton>(Accounts, Name + "Tab") : Own.First(Each => ((AccountTab)Each.Tag).Name == Name)).IsChecked = true; Pump(150); }
    private static string Listed => string.Join(",", List.Items.Cast<Account>().Select(Each => Each.Username).OrderBy(Each => Each));
    private static void Choose(params Account[] Which) { List.SelectedItems.Clear(); foreach (Account Each in Which) List.SelectedItems.Add(Each); Pump(50); }
    private static object Call(string Method, params object[] With) => typeof(AccountsPage).GetMethod(Method, Any).Invoke(Accounts, With);
    private static void Press(MenuItem What) { What.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(200); }

    // The account menu's Move to Tab, filled as opening the menu does
    private static MenuItem ToTab()
    {
        MenuItem Under = Part<MenuItem>(Accounts, "MoveToTabItem");
        Call("AccountsView_ContextMenuOpening", List, (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), Any, null, new object[] { List, true }, null));
        return Under;
    }

    private static MenuItem GroupToTab(string Group) => ((ContextMenu)Call("GroupMenu", AccountGroups.For(Group))).Items.OfType<MenuItem>().First(Each => ((string)Each.Header).StartsWith("Move Group"));

    private static void NoGroupTwice(string When)
    {
        string[] Names = AccountManager.ListedAccounts.Select(Each => GroupTitleConverter.Title(Each.Group).ToUpperInvariant() + "|" + Each.Group).Distinct().ToArray();
        string[] Twice = Names.GroupBy(Each => Each.Split('|')[0]).Where(Each => Each.Count() > 1).SelectMany(Each => Each).ToArray();
        Check($"{When}: no group twice {string.Join(" ", Twice)}", Twice.Length == 0);
        Check($"{When}: none on two tabs", AccountTabs.All.SelectMany(Each => (HashSet<string>)typeof(AccountTab).GetField("Groups", Any).GetValue(Each)).GroupBy(Each => Each).All(Each => Each.Count() == 1));
    }

    private static void OwnTabs()
    {
        Shell.Navigate(AppPage.Accounts); Pump(200);
        Button Add = Part<Button>(Accounts, "AddTabButton"), Fold = Part<Button>(Accounts, "FoldTabsButton");
        Account New(string Name, long Id, string Group) => new Account { Username = Name, RobloxId = Id, Alias = "", Group = Group, Description = "", LastUse = DateTime.Now };
        HiddenAccounts.UnhideGroups(new[] { "Farm", "Crops" }); // as the renaming left it
        Farmers = new[] { New("F1", 11, "Farm"), New("F2", 12, "Farm"), New("Lone", 13, "Default"), New("Lone2", 14, "Default") };
        AccountManager.ListedAccounts.AddRange(Farmers); AccountManager.RaiseAccountsChanged(); Pump(200);
        (Account F1, Account F2, Account Lone, Account Lone2) = (Farmers[0], Farmers[1], Farmers[2], Farmers[3]);

        Check("no tabs yet: nothing to fold", Own.Count == 0 && Add.IsVisible && !Fold.IsVisible);
        Typing(() => Click(Add), (string)null);
        Check("cancelled", Own.Count == 0);
        Typing(() => Click(Add), "", "hidden", "ACCOUNTS", new string('x', 31), " Mains ");
        string Said = Asked();
        Check("names that can't be used are asked again: " + Said, Said.Contains("Give the tab a name") && Said.Contains("\"hidden\"") && Said.Contains("\"ACCOUNTS\"") && Said.Contains("31 characters"));
        Check("made, and open: " + Order, Order == "Mains" && Own.Single().IsChecked == true && Listed == "" && Part<TextBlock>(Accounts, "EmptyTitle").Text == "This tab is empty" && Fold.IsVisible);
        Typing(() => Click(Add), "mains", "Alts_1"); Typing(() => Click(Add), "Store");
        Check("the same name again is not possible", Order == "Mains,Alts_1,Store" && Asked().Contains("There already is a tab"));
        Picture(Shell, "tabs");

        // Moving
        OpenTab("Accounts"); Choose(F1, F2, Bravo);
        MenuItem Menu = ToTab();
        Check("the tabs are offered: " + string.Join(",", Items(Menu)), Items(Menu).SequenceEqual(new[] { "Mains", "Alts__1", "Store", "New Tab..." }));
        Press(Item(Menu, "Mains"));
        Check("a whole group keeps its name", F1.Group == "Farm" && Bravo.Group == "Farm" && AccountTabs.Of("Farm") == Tab("Mains") && !Listed.Contains("F1"));
        OpenTab("Mains"); Check("and is on the tab: " + Listed, Listed == "Bravo_real,F1,F2");
        Check("saved: " + General.Get("AccountTabs"), General.Get("AccountTabs").Contains("{\"Name\":\"Mains\",\"Groups\":[\"Farm\"]}"));

        Choose(F1); Menu = ToTab();
        Check("where one goes without its group is told, here back to the default one", ((string)Item(Menu, "Accounts").ToolTip).Contains("\"Default\"") && ((string)Item(Menu, "Store").ToolTip).Contains("\"Store\"") && !Items(Menu).Contains("Mains"));
        Press(Item(Menu, "Store"));
        Check("one account goes into the tab's own group", F1.Group == "Store" && AccountTabs.Of("Store") == Tab("Store") && F2.Group == "Farm" && Listed == "Bravo_real,F2");
        OpenTab("Accounts"); Press(Item(GroupToTab("Default"), "Store"));
        Check("the default group stays behind, its accounts go", Lone.Group == "Store" && Lone2.Group == "Store" && AccountTabs.Of("Default") == null && Listed == "Alpha_real");
        NoGroupTwice("moved");

        // A tab called like a group that is elsewhere
        Typing(() => Press(Item(GroupToTab("001 My_Mains"), "New Tab...")), "farm");
        Check("a new tab from the menu, without leaving this one", AccountTabs.Of("001 My_Mains") == Tab("farm") && Part<RadioButton>(Accounts, "AccountsTab").IsChecked == true && Listed == "");
        OpenTab("Store"); Choose(Lone); Press(Item(ToTab(), "farm"));
        Check("Farm is on another tab, so not a second one: " + Lone.Group, Lone.Group == "farm 2" && AccountTabs.Of("Farm") == Tab("Mains"));
        NoGroupTwice("a tab named like a group");

        // Move to Group
        OpenTab("Mains"); Choose(F2);
        Accept = false; Typing(() => Call("MoveToGroup_Click", null, null), "STORE");
        Check("a group on another tab is asked about", Asked().Contains("on the tab \"Store\"") && F2.Group == "Farm");
        Accept = true; Typing(() => Call("MoveToGroup_Click", null, null), "STORE"); Asked();
        Check("and is joined, not made again", F2.Group == "Store" && Listed == "Bravo_real");
        Choose(Bravo); Typing(() => Call("MoveToGroup_Click", null, null), "Fresh");
        Check("a new group is on the tab it was made on", Bravo.Group == "Fresh" && AccountTabs.Of("Fresh") == Tab("Mains") && Listed == "Bravo_real" && AccountTabs.Of("Farm") == null);
        Choose(Bravo); Typing(() => Call("MoveToGroup_Click", null, null), "2 fresh");
        Check("a group moved as a whole may get a number", Bravo.Group == "2 fresh" && AccountTabs.Of("2 fresh") == Tab("Mains") && Listed == "Bravo_real");
        AccountGroups.Rename("2 fresh", "Farm"); Pump(200);
        Check("renaming a group leaves it on its tab", AccountTabs.Of("Farm") == Tab("Mains") && AccountTabs.Of("2 fresh") == null && Listed == "Bravo_real");
        NoGroupTwice("groups");

        // Hidden
        HiddenAccounts.HideGroups(new[] { "Farm" }); Pump(200);
        Check("hidden from its tab", Listed == "");
        OpenTab("Hidden"); Check("only there", Listed == "Bravo_real");
        Choose(Bravo); Menu = ToTab();
        Check("every tab is offered from there", Items(Menu).SequenceEqual(new[] { "Accounts", "Mains", "Alts__1", "Store", "farm", "New Tab..." }));
        Press(Item(Menu, "Alts__1"));
        Check("moving it to a tab shows it there", !HiddenAccounts.IsHidden(Bravo) && AccountTabs.Of(Bravo.Group) == Tab("Alts_1") && Bravo.Group == "Farm");
        HiddenAccounts.HideGroups(new[] { "Farm" }); Pump(100); Accounts.GetType().GetMethod("Reveal", Any).Invoke(Accounts, new object[] { Bravo, false }); Pump(100);
        Check("quick search opens Hidden for it", Part<bool>(Accounts, "ShowingHidden"));
        HiddenAccounts.UnhideGroups(new[] { "Farm" }); Pump(100); Accounts.GetType().GetMethod("Reveal", Any).Invoke(Accounts, new object[] { Bravo, false }); Pump(100);
        Check("or its tab", Own.First(Each => Each.Tag == Tab("Alts_1")).IsChecked == true && List.SelectedItem == Bravo);

        // Removing and undoing
        AccountManager.RemoveAccounts(new[] { Bravo }); Pump(100); AccountTabs.Move(Tab("Store"), 0); Pump(100);
        AccountManager.UndoRemove(); Pump(200);
        Check("one that is put back is on its tab", AccountTabs.Of("Farm") == Tab("Alts_1") && Listed == "Bravo_real");

        // Order
        Check("moved: " + Order, Order == "Store,Mains,Alts_1,farm" && string.Join(",", Own.Select(Each => Each.Content)) == Order);
        Check("the open one stayed open", Own[2].IsChecked == true && Own.Count(Each => Each.IsChecked == true) == 1);
        void Drag(int Which, int To, bool Drop)
        {
            RadioButton Dragged = Own[Which], Over = Own[To];
            typeof(AccountsPage).GetField("DraggedTab", Any).SetValue(Accounts, Dragged); typeof(AccountsPage).GetField("MovingTab", Any).SetValue(Accounts, true);
            Point At = Over.TranslatePoint(new Point(To > Which ? Over.ActualWidth - 2 : 2, 10), Strip);
            Call("DragTabTo", At); Call("DragTabTo", At);
            if (Drop) Call("TabStrip_PreviewMouseLeftButtonUp", Strip, new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
            else Call("ShowTabs");
            Pump(50);
        }
        Drag(0, 3, true); Check("dragged to the right: " + Order, Order == "Mains,Alts_1,farm,Store");
        Drag(3, 1, true); Check("and left: " + Order, Order == "Mains,Store,Alts_1,farm" && General.Get("AccountTabs").IndexOf("Store") < General.Get("AccountTabs").IndexOf("Alts_1"));
        Drag(0, 2, false); Check("cut off: as it was", Order == "Mains,Store,Alts_1,farm" && string.Join(",", Own.Select(Each => Each.Content)) == Order);

        // Its own menu
        ContextMenu Of(string Name) { ContextMenu Made = new ContextMenu(); Call("FillTabMenu", Made, Tab(Name)); return Made; }
        Check("the ends can't go further", !Item(Of("Mains"), "Move Left").IsEnabled && Item(Of("Mains"), "Move Right").IsEnabled && !Item(Of("farm"), "Move Right").IsEnabled);
        Typing(() => Press(Item(Of("farm"), "Rename Tab...")), "Store", "FARM"); Asked();
        Check("renamed: " + Order, Order == "Mains,Store,Alts_1,FARM" && AccountTabs.Of("001 My_Mains") == Tab("FARM"));
        Check("Accounts and Hidden have neither menu nor X", new[] { "AccountsTab", "HiddenTab" }.All(Each => Part<RadioButton>(Accounts, Each).ContextMenu == null && !Ui.Descendants<Button>(Part<RadioButton>(Accounts, Each)).Any()));

        // Folding
        Click(Fold);
        Check("folded: the open one is left", string.Join(",", Own.Where(Each => Each.IsVisible).Select(Each => Each.Content)) == "Alts_1" && !Add.IsVisible && Part<RadioButton>(Accounts, "HiddenTab").IsVisible && General.Get("AccountTabsFolded") == "true");
        Picture(Shell, "tabs-folded");
        OpenTab("Accounts"); Check("and none after leaving it", !Own.Any(Each => Each.IsVisible));
        Accounts.GetType().GetMethod("Reveal", Any).Invoke(Accounts, new object[] { Bravo, false }); Pump(100);
        Check("one that is opened for an account shows", Own.Single(Each => Each.IsVisible).Tag == Tab("Alts_1"));
        Click(Fold); Check("and open again", Own.All(Each => Each.IsVisible) && Add.IsVisible);

        // Read again, as at the next start
        typeof(AccountTabs).GetField("Tabs", Any).SetValue(null, null);
        Check("the same after a restart: " + Order, Order == "Mains,Store,Alts_1,FARM" && AccountTabs.Of("Farm") == Tab("Alts_1"));
        Call("ShowTabs"); Pump(100);

        // Ten at most
        foreach (int Number in Enumerable.Range(5, 6)) AccountTabs.Add("A longer tab name " + Number);
        Pump(100);
        Check("ten, and no more", AccountTabs.All.Count == 10 && !Add.IsEnabled && AccountTabs.Add("Eleven") == null && !Item(ToTab(), "New Tab...").IsEnabled);
        Picture(Shell, "tabs-ten");
        Drag(0, 9, true); Check("dragged over several lines: " + Order, Order.EndsWith(",Mains"));

        // Deleting
        OpenTab("Alts_1"); int Before = AccountManager.ListedAccounts.Count;
        Button Close = Ui.Descendants<Button>(Own.First(Each => Each.IsChecked == true)).Single();
        Check("every tab of one's own has an X", Own.All(Each => Ui.Descendants<Button>(Each).Single().IsVisible));
        Accept = false; Click(Close); Check("asks, and No keeps it", Asked().Contains("No account is deleted") && Order.Contains("Alts_1"));
        Accept = true; Click(Close); Pump(200); Asked();
        Check("deleted: its accounts are on Accounts", !Order.Contains("Alts_1") && Part<RadioButton>(Accounts, "AccountsTab").IsChecked == true && Listed.Contains("Bravo_real") && Bravo.Group == "Farm" && AccountManager.ListedAccounts.Count == Before);
        Accept = false; foreach (AccountTab Each in AccountTabs.All.Where(Each => Each.Name.StartsWith("A longer")).ToList()) Press(Item(Of(Each.Name), "Delete Tab"));
        Check("an empty one goes without a question", AccountTabs.All.Count == 3 && Asked() == "");
        NoGroupTwice("deleted");
    }

    // The same name must not turn up twice, whichever way a group is made
    private static HashSet<string> InUse => AccountManager.ListedAccounts.Select(Each => Each.Group ?? "").ToHashSet();

    private static void UniqueGroups()
    {
        Account New(string Name, long Id, string Group) => new Account { Username = Name, RobloxId = Id, Alias = "", Group = Group, Description = "", LastUse = DateTime.Now, SignInCookie = "x" };

        AccountManager.AddImported(new List<Account> { New("I1", 21, "STORE"), New("I2", 22, "7 store"), New("I3", 23, "Miners"), New("I4", 24, "miners"), New("I5", 25, "") }); Pump(200);
        Check("imported ones join the groups there are", AccountManager.ListedAccounts.Where(Each => Each.Username is "I1" or "I2").All(Each => Each.Group == "Store") && AccountManager.ListedAccounts.Where(Each => Each.Username is "I3" or "I4").All(Each => Each.Group == "Miners"));
        File.WriteAllText("in.json", "[{\"Username\":\"J1\",\"UserID\":31,\"Group\":\"MINERS\"},{\"Username\":\"J2\",\"UserID\":32,\"Group\":\"New\"},{\"Username\":\"J3\",\"UserID\":33,\"Group\":\"new\"},{\"Username\":\"I5\",\"UserID\":25,\"Group\":\"farm\"}]");
        AccountManager.ImportExportedAccounts("in.json", out _, out _, out _); Pump(200);
        Check("from a file too", AccountManager.ListedAccounts.Single(Each => Each.Username == "J1").Group == "Miners" && AccountManager.ListedAccounts.Single(Each => Each.Username == "I5").Group == "Farm");
        NoGroupTwice("imported");

        Accept = true; Typing(() => Call("RenameGroup", "Miners"), "8 NEW"); string Said = Asked();
        Check("renaming into one asks, and joins it: " + Said, Said.Contains("There already is a group \"New\"") && !InUse.Contains("Miners"));
        Typing(() => Call("RenameGroup", "New"), "NEW");
        Check("its own name with other capitals is only a new name", Asked() == "" && InUse.Contains("NEW"));
        Typing(() => Call("RenameGroup", "Store"), "default"); Said = Asked();
        Check("the default group is always there: " + Said, Said.Contains("There already is a group \"Default\"") && InUse.Contains("Default") && !InUse.Contains("default"));
        NoGroupTwice("renamed");

        // The default group with a number in front, then a new account
        AccountGroups.Rename("Default", "001 Default"); Pump(100);
        long Id = 900;
        Account ByCookie() => AccountManager.AddByCookie("_|WARNING:-DO-NOT-SHARE-THIS.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items.|_" + new string('A', 200) + Id, "", "{\"UserId\":" + ++Id + ",\"Name\":\"C" + Id + "\",\"id\":" + Id + ",\"name\":\"C" + Id + "\"}");
        Account Newest = ByCookie();
        Check("an account that is added joins it: " + (Newest?.Group ?? "not added"), Newest?.Group == "001 Default");
        NoGroupTwice("added");

        // Typed another way for a whole group: that group is renamed, on its tab, and stays the only one
        OpenTab("Accounts"); Account M1 = New("M1", 41, "Ores"), M2 = New("M2", 42, "Ores"); AccountManager.AddImported(new List<Account> { M1, M2 });
        AccountTabs.MoveAccounts(new[] { M1, M2 }, AccountTabs.All[0]); Pump(200);
        HiddenAccounts.Hide(new[] { M1, M2 }); OpenTab("Hidden"); Choose(Alpha, M1, M2);
        if (HiddenAccounts.IsHidden(Alpha)) Choose(Alpha, M1, M2); else Choose(M1, M2);
        Typing(() => Call("MoveToGroup_Click", null, null), "5 ORES");
        Check("a whole group typed another way is renamed on its tab", M1.Group == "5 ORES" && M2.Group == "5 ORES" && AccountTabs.Of("5 ORES") == AccountTabs.All[0]);
        Choose(M1); Typing(() => Call("MoveToGroup_Click", null, null), "ores");
        Check("one of it typed another way stays in it", M1.Group == "5 ORES");
        NoGroupTwice("typed");

        // A hidden group that is gone does not hide a new one of its name
        HiddenAccounts.HideGroups(new[] { "5 ORES" }); M1.Group = M2.Group = "Elsewhere"; HiddenAccounts.Unhide(new[] { M1, M2 }); Pump(100);
        OpenTab("Accounts"); Choose(M1); Typing(() => Call("MoveToGroup_Click", null, null), "5 ORES");
        Check("a new group is not hidden for an old one's sake", M1.Group == "5 ORES" && !HiddenAccounts.IsHidden(M1));
        AccountTabs.Add("2026-12-26T10:00:00"); typeof(AccountTabs).GetField("Tabs", Any).SetValue(null, null);
        Check("a name like a date is kept", AccountTabs.All.Any(Each => Each.Name == "2026-12-26T10:00:00"));
        AccountTabs.Delete(Tab("2026-12-26T10:00:00"));

        // Everything at random
        Random Dice = new Random(7);
        string[] Words = { "Farm", "farm", "3 FARM", "Mains", "mains 2", "Default", "", "New", "9new", "Store", "FARM 2", "Accounts" };
        string Wrong = null;
        foreach (string Name in new[] { "Farm", "Mains", "New" }) AccountTabs.Add(Name);
        for (int Turn = 0; Turn < 400 && Wrong == null; Turn++)
        {
            Account[] All = AccountManager.ListedAccounts.ToArray();
            List<Account> Some = All.Where(Each => Dice.Next(4) == 0).ToList();
            AccountTab To = AccountTabs.All.Count == 0 || Dice.Next(4) == 0 ? null : AccountTabs.All[Dice.Next(AccountTabs.All.Count)];
            string Step;
            switch (Dice.Next(6))
            {
                case 0: AccountTabs.MoveAccounts(Some, To); Step = "move"; break;
                case 1: string Word = Words[Dice.Next(Words.Length)]; AccountManager.AddImported(new List<Account> { New("R" + Turn, 1000 + Turn, Word) }); Step = "import " + Word; break;
                case 2: AccountTabs.Rename(To ?? AccountTabs.All[0], Words[Dice.Next(4)]); Step = "rename tab"; break;
                case 3: if (AccountTabs.All.Count > 2) AccountTabs.Delete(AccountTabs.All[0]); Step = "delete tab"; break;
                case 4: AccountTabs.Add(Words[Dice.Next(Words.Length)]); Step = "add tab"; break;
                default: if (Dice.Next(2) == 0) HiddenAccounts.Hide(Some); else HiddenAccounts.Unhide(Some); Step = "hide"; break;
            }
            string[] Groups = AccountManager.ListedAccounts.Select(Each => Each.Group ?? "").Distinct().ToArray();
            if (Groups.Select(Each => GroupTitleConverter.Title(Each).ToUpperInvariant()).Distinct().Count() != Groups.Length) Wrong = $"turn {Turn}, {Step}: {string.Join(" | ", Groups)}";
        }
        Check("400 steps at random, never a name twice: " + Wrong, Wrong == null);
        Pump(300); NoGroupTwice("at random");

        // As it was
        foreach (AccountTab Each in AccountTabs.All.ToList()) AccountTabs.Delete(Each);
        AccountManager.ListedAccounts.RemoveAll(Each => Each != Alpha && Each != Bravo);
        (Alpha.Group, Bravo.Group, Alpha.Hidden, Bravo.Hidden) = ("001 My_Mains", "Farm", false, false);
        Part<RadioButton>(Accounts, "AccountsTab").IsChecked = true;
        AccountManager.RaiseAccountsChanged(); Pump(300); Asked(); Accept = false;
        Check("nothing is left of the tabs", General.Get("AccountTabs") == null && Listed == "Alpha_real,Bravo_real");
    }

    private static bool Handled;

    private static void Shuffle()
    {
        Shell.Navigate(AppPage.Accounts);
        Part<System.Windows.Controls.Primitives.ToggleButton>(Accounts, "MoreLaunchToggle").IsChecked = true; Pump(100);
        CheckBox Emptiest = Ui.Descendants<CheckBox>(Accounts).FirstOrDefault(Each => Each.Content as string == "Shuffle to the emptiest server");
        LaunchState Launch = (LaunchState)Emptiest.DataContext;
        Launch.ShuffleJobId = false; Pump(50);
        Check("not shuffling: nothing about which server", !Emptiest.IsVisible);
        Launch.ShuffleJobId = true; Pump(50);
        Check("shuffling: the choice is there, off", Emptiest.IsVisible && Emptiest.IsChecked == false);
        Picture(Shell, "accounts-more");
        Click(Emptiest);
        Check("and is kept", General.Get<bool>("ShuffleChoosesLowestServer"));
        Click(Emptiest); Launch.ShuffleJobId = false;
        Check("off again", !General.Get<bool>("ShuffleChoosesLowestServer"));
    }

    private static void RecentFollows()
    {
        Shell.Navigate(AppPage.Accounts);
        Part<System.Windows.Controls.Primitives.ToggleButton>(Accounts, "MoreLaunchToggle").IsChecked = true; Pump(100);

        LaunchState Launch = AccountManager.State;
        ComboBox Box = Part<ComboBox>(Accounts, "FollowBox");
        void Followed(string Name) { typeof(LaunchState).GetMethod("AddRecentFollow", Any).Invoke(Launch, new object[] { Name }); Pump(50); }
        string Listed() => string.Join(",", Box.Items.Cast<string>());

        Check("nobody followed yet: an empty list", Box.IsVisible && Box.Items.Count == 0);

        Box.Text = "Typed_name"; Pump(50);
        Check("what is typed is who gets followed", Launch.FollowUser == "Typed_name");

        for (int i = 1; i <= 8; i++) Followed("User" + i);
        Check($"newest first ({Listed()})", Listed() == "User8,User7,User6,User5,User4,User3,User2,User1");
        Check("what was typed stays", Box.Text == "Typed_name" && Launch.FollowUser == "Typed_name");
        Followed("User9");
        Check($"a ninth pushes the oldest out ({Listed()})", Listed() == "User9,User8,User7,User6,User5,User4,User3,User2");
        Followed("user4");
        Check($"somebody followed again moves to the top, once ({Listed()})", Listed() == "user4,User9,User8,User7,User6,User5,User3,User2");

        Box.IsDropDownOpen = true; Pump(200);
        Check("opening the list keeps what was typed", Box.Text == "Typed_name");
        Picture(Shell, "accounts-follow");
        if (Box.Template.FindName("PART_Popup", Box) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement List }) Picture(List, "follow-list");
        Box.IsDropDownOpen = false; Pump(50);

        MouseWheelEventArgs Wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        bool Passed = false; void Up(object s, MouseWheelEventArgs e) => Passed = true;
        ((UIElement)Box.Parent).MouseWheel += Up; Box.RaiseEvent(Wheel); ((UIElement)Box.Parent).MouseWheel -= Up;
        Check("the mouse wheel goes to the page, not to the list", Wheel.Handled && Passed && Box.Text == "Typed_name");

        Followed("Alpha_real");
        string Rows() { Box.IsDropDownOpen = true; Pump(200); string All = string.Join(",", Box.Items.Cast<object>().Select(Each => Ui.Descendants<TextBlock>(Box.ItemContainerGenerator.ContainerFromItem(Each)).First().Text)); Box.IsDropDownOpen = false; Pump(50); return All; }
        Check("names are shown in the list", Rows().StartsWith("Alpha_real,"));
        Launch.HideUsernames = true;
        Check($"an account of the user's own is hidden with Hide usernames on ({Rows()})", !Rows().Contains("Alpha_real") && Rows().Contains("User9"));
        Box.IsDropDownOpen = true; Pump(50); Box.SelectedItem = "Alpha_real"; Box.IsDropDownOpen = false; Pump(50);
        Check("and is still the one that gets followed", Launch.FollowUser == "Alpha_real");
        Launch.HideUsernames = false;

        Box.IsDropDownOpen = true; Pump(50); Box.SelectedItem = "User7"; Box.IsDropDownOpen = false; Pump(50);
        Check("a picked name is who gets followed", Box.Text == "User7" && Launch.FollowUser == "User7");
        Followed("User7");
        Check("following it leaves it in the box", Box.Text == "User7" && Launch.FollowUser == "User7" && Listed().StartsWith("User7,Alpha_real,"));

        Box.IsDropDownOpen = true; Pump(50); Box.SelectedItem = "User7"; Box.IsDropDownOpen = false;
        Box.Text = "Other"; Pump(50);
        Box.IsDropDownOpen = true; Pump(50); Box.SelectedItem = "User7"; Box.IsDropDownOpen = false; Pump(50);
        Check("the same name can be picked again after typing over it", Box.Text == "User7" && Launch.FollowUser == "User7");

        string Before = Listed();
        LaunchState Next = new LaunchState();
        typeof(LaunchState).GetMethod("Load", Any).Invoke(Next, null);
        Check("the list is there after a restart", string.Join(",", Next.RecentFollows) == Before && File.ReadAllText("RAMSettings.ini").Contains("RecentFollows=" + Before));

        Launch.FollowUser = string.Empty; Pump(50);
    }

    private static void PerformanceWindow()
    {
        PerformanceSettingsDialog Shown(PerformanceSettings With, double Top = 400)
        {
            PerformanceSettingsDialog Made = new PerformanceSettingsDialog("Default settings", "Every account without a preset", With, false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = Top, ShowInTaskbar = false, ShowActivated = false };
            Made.Show(); Pump(150);
            return Made;
        }
        int Visible(Window Of) => Ui.Descendants<CheckBox>(Of).Count(Each => Each.IsVisible) + Ui.Descendants<ComboBox>(Of).Count(Each => Each.IsVisible);

        PerformanceSettingsDialog Window = Shown(new PerformanceSettings());
        System.Windows.Controls.Primitives.ToggleButton More = Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle");
        Check($"six options at first ({Visible(Window)})", Visible(Window) == 6 && (string)More.Content == "More options");
        Picture(Window, "performance");
        double Middle = Window.Top + Window.ActualHeight / 2, Small = Window.ActualHeight;
        Click(More); Pump(150);
        Check($"the rest behind More options ({Visible(Window)})", Visible(Window) > 15 && Window.ActualHeight > Small);
        (double Above, double Below) = ((double, double))typeof(PerformanceSettingsDialog).GetMethod("Screen", Any).Invoke(Window, null);
        double Wanted = Math.Max(Above, Math.Min(Middle - Window.ActualHeight / 2, Below - Window.ActualHeight));
        Check($"the window grows from its middle, as far as the screen allows ({Window.Top:0}, {Wanted:0})", Math.Abs(Window.Top - Wanted) < 3);
        Picture(Window, "performance-more");
        Click(More); Pump(100);
        Check("and folds back", Visible(Window) == 6 && Math.Abs(Window.ActualHeight - Small) < 2);
        Window.Close();

        foreach ((string Where, double Top) in new[] { ("top", Above), ("bottom", Below - Small) })
        {
            Window = Shown(new PerformanceSettings(), Top); Click(Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle")); Pump(150);
            Check($"at the {Where} of the screen it stays on it ({Window.Top:0} to {Window.Top + Window.ActualHeight:0} of {Above:0} to {Below:0})", Window.ActualHeight > Small && Window.Top >= Above - 1 && Window.Top + Window.ActualHeight <= Below + 1);
            Window.Close();
        }

        Window = Shown(new PerformanceSettings { LowerTextureQuality = new PerformanceSettings().LowerTextureQuality, TextureQuality = 2 });
        Check("a texture quality counts while it is used: " + Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle").Content, ((string)Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle").Content).Contains("(1 changed") == new PerformanceSettings().LowerTextureQuality);
        Window.Close();
        Window = Shown(new PerformanceSettings { LowerTextureQuality = true, TextureQuality = 2 });
        Check("and with the option on", ((string)Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle").Content).Contains("(1 changed"));
        Window.Close();

        // Something set that is folded away is not silent about it, and is kept
        PerformanceSettings Own = new PerformanceSettings { RestartOnHighRam = true, RestartRamMB = 4321, GraphicsApi = (RobloxGraphicsApi)2, CpuCapEnabled = true, CpuCapPercent = 33 };
        Window = Shown(Own); More = Part<System.Windows.Controls.Primitives.ToggleButton>(Window, "MoreToggle");
        Check("folded options that were changed are counted: " + More.Content, ((string)More.Content).Contains("(2 changed"));
        PerformanceSettings Read = (PerformanceSettings)typeof(PerformanceSettingsDialog).GetMethod("Read", Any).Invoke(Window, null);
        Check("and kept without unfolding", Read.RestartOnHighRam && Read.RestartRamMB == 4321 && (int)Read.GraphicsApi == 2 && Read.CpuCapEnabled && Read.CpuCapPercent == 33);
        Window.Close();
    }

    private static void PlaytimeWindow()
    {
        MethodInfo Reset = typeof(PlaytimeDialog).GetMethod("Reset_Click", Any);
        PlaytimeDialog Made() { PlaytimeDialog New = (PlaytimeDialog)Activator.CreateInstance(typeof(PlaytimeDialog), true); New.WindowStartupLocation = WindowStartupLocation.Manual; New.Left = -6000; New.ShowInTaskbar = false; New.ShowActivated = false; New.Show(); Pump(100); return New; }

        File.WriteAllText("Playtime.json", "{}");
        PlaytimeDialog Window = Made();
        Picture(Window, "playtime");
        Button Button = Ui.Descendants<Button>(Window).First(Each => Each.Content as string == "Reset all...");
        Boxes.Clear();
        Click(Button);
        Check("Reset asks first, and No keeps everything", Boxes.Count == 1 && Boxes[0].Contains("cannot be undone") && Window.IsVisible && File.Exists("Playtime.json"));
        Boxes.Clear(); Accept = true;
        Click(Button);
        Accept = false;
        Check("Yes resets and closes the window: " + string.Join(" | ", Boxes), Boxes.Count == 1 && !Window.IsVisible);
        Boxes.Clear();
        if (Window.IsVisible) Window.Close();
    }

    private static void Answers()
    {
        General.Set("HideRbxAlert", "true");
        int Forgotten = Questions.ForgetAnswers();
        Check("resetting the answers also brings the Multi Roblox message back", Forgotten >= 1 && !General.Get<bool>("HideRbxAlert"));
        Check("and there is nothing left to forget", Questions.ForgetAnswers() == 0);
    }
}
