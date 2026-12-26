using log4net;
using log4net.Appender;
using log4net.Config;
using Microsoft.Win32;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for quick search and the keyboard shortcuts. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();
    private static MainWindow Shell;
    private static readonly List<string> Boxes = new List<string>(); // every message box that came up; each is answered with No
    private static Account Alpha, Bravo, Zed, Secret, InHiddenGroup;

    [STAThread]
    private static int Main(string[] Args)
    {
        if (Args[0] == "-playing") { Console.WriteLine(Playing("(only asking)")); return 0; } // tries that check by itself: nothing is opened or picked

        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Args.Length > 1 ? Path.GetFullPath(Args[1]) : null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string Picture)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMQuickSearchTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\nShowAccountControl=false\r\nShowAdvancedSettings=false\r\nHiddenGroups=[\"Hush\"]\r\n");

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        try
        {
            Ranking();

            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            AnswerBoxes();
            Data();

            Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false };
            typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
            Ours.MainWindow = Shell;
            Shell.Show();
            Pump(300);

            if (Environment.GetEnvironmentVariable("ONLY") == "closing") { ClosingWindows(); Console.WriteLine($"{Passed} passed, {Failed} failed"); return Failed == 0 ? 0 : 1; } // short, for when other programs keep coming to the front

            Allowed();
            Pages();
            Window(Picture);
            Going();
            Dialogs();
            ClosingWindows();
            ListKeys();
            OwnKeys();
            Settings(Work);
            Many();
            Shuffle(int.TryParse(Environment.GetEnvironmentVariable("SHUFFLES"), out int Rounds) ? Rounds : 25);

            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.Contains("Failed to look up display names") && !Each.RenderedMessage.StartsWith("Failed to look up place")).Select(Each => Each.RenderedMessage).ToArray();
            Check("nothing went wrong in the app: " + string.Join(" | ", Errors), Errors.Length == 0);

            typeof(MainWindow).GetProperty("Exiting").SetValue(Shell, true);
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (IOException x) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static bool Pump(int Ms, Func<bool> Until = null)
    {
        Stopwatch Time = Stopwatch.StartNew();

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true) { Idle(); Thread.Sleep(5); }

        return Until?.Invoke() != false;
    }

    private static void Idle()
    {
        DispatcherFrame Frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
        Dispatcher.PushFrame(Frame);
    }

    private static Action<MessageDialog> Meanwhile; // done once while the next message box waits, before it is answered

    private static void AnswerBoxes()
    {
        DispatcherTimer Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            foreach (MessageDialog Box in Application.Current.Windows.OfType<MessageDialog>().ToList())
            {
                Action<MessageDialog> Do = Meanwhile;
                Meanwhile = null;
                Do?.Invoke(Box);
                Boxes.Add(Box.Title + ": " + typeof(MessageDialog).GetField("PlainText", Any).GetValue(Box));
                Box.Close();
            }
        };
        Timer.Start();
    }

    private static string Asked() { Pump(250); string All = string.Join(" | ", Boxes); Boxes.Clear(); return All; }

    private static void Data()
    {
        Account Made(string Name, long Id, string Alias = null, string Group = null, string Description = null) => new Account { Username = Name, RobloxId = Id, Alias = Alias ?? "", Group = Group, Description = Description ?? "", SignInCookie = "made-up" };

        Alpha = Made("Alpha_real", 1, "Farmer", "001 Mains", "first line\r\nsecond line");
        Alpha.DisplayName = "Sunny";
        Bravo = Made("Bravo_real", 2);
        Zed = Made("Zed_real", 3, null, "Folded");
        Secret = Made("Secret_real", 4, "Sec");
        Secret.Hidden = true;
        InHiddenGroup = Made("Quiet_real", 5, null, "Hush");
        AccountManager.ListedAccounts = new List<Account> { Alpha, Bravo, Zed, Secret, InHiddenGroup };

        LaunchPresets.Add(LaunchPresets.Create("Night farm", new[] { Alpha, Secret }, 100, "Grow Things", ""));
        ServerList.AddFavorite(new FavoriteGame(200, "Pets", "") { Place = PlaceInfo.Placeholder(200, "Pets") });
        ServerList.AddFavorite(new FavoriteGame(200, "Pets (VIP)", "VIP:very-secret-code") { Place = PlaceInfo.Placeholder(200, "Pets") });
        lock (AccountManager.LatestGames)
            foreach ((long Place, string Name) in new[] { (300L, "Older Game"), (200L, "Pets"), (400L, "Unknown"), (500L, "Newest Game") })
            {
                RecentGame Each = (RecentGame)RuntimeHelpers.GetUninitializedObject(typeof(RecentGame));
                Each.Place = PlaceInfo.Placeholder(Place, Name);
                AccountManager.LatestGames.Add(Each);
            }
    }

    #region Quick search from outside

    private static Type Q => typeof(QuickSearch);
    private static Type EntryType => Q.GetNestedType("Entry", Any);
    private static string Text(object Entry, string Name) => (string)EntryType.GetProperty(Name).GetValue(Entry);
    private static string[] Titles(IEnumerable Entries, string Kind = null) => Entries.Cast<object>().Where(Each => Kind == null || Text(Each, "Kind") == Kind).Select(Each => Text(Each, "Title")).ToArray();
    private static IList Gathered() => (IList)Q.GetMethod("Gather", Any).Invoke(null, null);
    private static IList Found(object All, string Query) => (IList)Q.GetMethod("Find", Any).Invoke(null, new[] { All, Query });
    private static string[] Search(string Query) => Titles(Found(Gathered(), Query));
    private static QuickSearch Opened => (QuickSearch)Q.GetField("Current", Any).GetValue(null);

    #endregion

    #region Keys

    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] State);

    /// <summary>Presses a key on a control the way Windows would, for this thread only: nothing is typed anywhere else.</summary>
    private static bool Press(UIElement On, Key Pressed, ModifierKeys Held = ModifierKeys.None, bool Repeat = false)
    {
        byte[] State = new byte[256];
        if (Held.HasFlag(ModifierKeys.Control)) State[0x11] = State[0xA2] = 0x80;
        if (Held.HasFlag(ModifierKeys.Alt)) State[0x12] = State[0xA4] = 0x80;
        if (Held.HasFlag(ModifierKeys.Shift)) State[0x10] = State[0xA0] = 0x80;
        SetKeyboardState(State);

        try
        {
            KeyEventArgs Args(RoutedEvent Event)
            {
                KeyEventArgs Made = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(On), Environment.TickCount, Pressed) { RoutedEvent = Event };
                if (Repeat) typeof(KeyEventArgs).GetField("_isRepeat", Any).SetValue(Made, true);
                return Made;
            }

            if (Keyboard.Modifiers != Held) throw new InvalidOperationException("The held keys could not be set");

            KeyEventArgs Down = Args(Keyboard.PreviewKeyDownEvent);
            On.RaiseEvent(Down);
            if (Down.Handled) return true;
            Down = Args(Keyboard.KeyDownEvent);
            On.RaiseEvent(Down);
            return Down.Handled;
        }
        finally { SetKeyboardState(new byte[256]); }
    }

    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);
    private static object OnScreen => typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Shell);
    private static AccountsPage Page => (AccountsPage)typeof(MainWindow).GetMethod("ShowPage", Any).Invoke(Shell, new object[] { AppPage.Accounts });
    private static ListView List => Part<ListView>(Page, "AccountsView");
    private static TextBox SearchBox => Part<TextBox>(Page, "SearchBox");

    #endregion

    private static void Ranking()
    {
        IList All = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(EntryType));

        void Add(string Kind, string Title, string Detail = null, string Keywords = null)
        {
            object Made = Activator.CreateInstance(EntryType);
            EntryType.GetProperty("Kind").SetValue(Made, Kind);
            EntryType.GetProperty("Title").SetValue(Made, Title);
            EntryType.GetProperty("Detail").SetValue(Made, Detail);
            EntryType.GetField("Keywords").SetValue(Made, Keywords);
            if (Kind == "Account") EntryType.GetField("Account").SetValue(Made, new Account());
            All.Add(Made);
        }

        Add("Action", "Close all Roblox", null, "kill");
        Add("Game", "Undercat");
        Add("Game", "The cat game");
        Add("Game", "Catalog");
        Add("Account", "Catalina");
        Add("Game", "Cat");
        Add("Account", "someone", "keeps a cat");
        Add("Account", "someone", null, "caterina");

        string Of(string Query) => string.Join(",", Titles(Found(All, Query)));

        Check("best first: " + Of("cat"), Of("cat") == "Cat,Catalina,Catalog,The cat game,Undercat,someone,someone");
        Check("capitals and spaces around it don't matter", Of("  CAT ") == Of("cat"));
        Check("every word counts, in any order", Of("game the") == "The cat game" && Of("roblox close") == "Close all Roblox" && Of("cat zebra") == "");
        Check("a word that is only searched", Of("kill") == "Close all Roblox");
        Check("a kind", Of("account").StartsWith("Catalina,someone"));
        Check("nothing typed: no accounts or games", Of("") == "Close all Roblox" && Of("   ") == "Close all Roblox");
        Check("a sign in the text is only that", Of("c.t") == "" && Of("(") == "");

        for (int i = 0; i < 200; i++) Add("Account", "Many " + i);
        Check("the list is bounded and keeps its order", Found(All, "many").Count == 50 && Text(Found(All, "many")[0], "Title") == "Many 0" && Text(Found(All, "many")[49], "Title") == "Many 49");
    }

    private static void Allowed()
    {
        IList All = Gathered();
        string Everything = string.Join("\n", All.Cast<object>().Select(Each => string.Join("|", Text(Each, "Kind"), Text(Each, "Title"), Text(Each, "Detail"), EntryType.GetField("Keywords").GetValue(Each))));

        Check("accounts by alias and username, in the list's order: " + string.Join(",", Titles(All, "Account")), Titles(All, "Account").SequenceEqual(new[] { "Farmer (Alpha_real)", "Bravo_real", "Zed_real" }));
        Check("a hidden account and one in a hidden group are nowhere", !Everything.Contains("Secret", StringComparison.OrdinalIgnoreCase) && !Everything.Contains("Quiet_real") && !Everything.Contains("Hush"));
        Check("found by username, alias, display name, group and description", new[] { "alpha", "farmer", "sunny", "mains", "second" }.All(Query => Search(Query).Contains("Farmer (Alpha_real)")));
        Check("a group's order number is not shown, a description is on one line", Everything.Contains("|Mains  ·  first line second line|"));
        Check("a preset says how many accounts, not which", Titles(All, "Preset").SequenceEqual(new[] { "Night farm" }) && Everything.Contains("2 accounts  ·  Grow Things"));
        Check("favorites, then recent games that are not among them, newest first: " + string.Join(",", Titles(All, "Game")), Titles(All, "Game").SequenceEqual(new[] { "Pets", "Pets (VIP)", "Newest Game", "Place 400", "Older Game" }));
        Check("a private server's code is not shown or searched", !Everything.Contains("very-secret-code"));

        AccountManager.State.HideUsernames = true;
        All = Gathered();
        Everything = string.Join("\n", All.Cast<object>().Select(Each => string.Join("|", Text(Each, "Title"), Text(Each, "Detail"), EntryType.GetField("Keywords").GetValue(Each))));
        Check("hidden usernames are neither shown nor searched: " + string.Join(",", Titles(All, "Account")), Titles(All, "Account").SequenceEqual(new[] { "Farmer", "Br****", "Ze****" }) && !Everything.Contains("_real") && !Everything.Contains("Sunny"));
        Check("typing one tells nothing", Search("alpha").Length == 0 && Search("sunny").Length == 0 && Search("bravo").Length == 0);
        AccountManager.State.HideUsernames = false;

        Part<RadioButton>(Page, "HiddenTab").IsChecked = true;
        Check("on the Hidden tab its accounts are found too", Titles(Gathered(), "Account").Contains("Sec (Secret_real)") && Titles(Gathered(), "Account").Contains("Quiet_real"));
        Shell.Navigate(AppPage.Performance);
        Check("but not from another page", Titles(Gathered(), "Account").Length == 3);
        Part<RadioButton>(Page, "AccountsTab").IsChecked = true;
    }

    private static void Pages()
    {
        void Control(bool Shown) => Shell.SetAccountControlShown(Shown);
        string Names() => string.Join(",", Titles(Gathered(), "Page"));
        string Keys() => string.Join(",", Gathered().Cast<object>().Where(Each => Text(Each, "Kind") == "Page").Select(Each => Text(Each, "Detail")));

        Check("a hidden page is not listed: " + Names(), Names() == "Dashboard,Accounts,Servers,Performance,Settings,Logs" && Keys() == "Ctrl+1,Ctrl+2,Ctrl+3,Ctrl+4,Ctrl+5,Ctrl+6");
        Check("nor the hidden Settings tabs", !Titles(Gathered(), "Settings").Contains("Roblox Watcher") && !Titles(Gathered(), "Settings").Contains("Developer"));

        Press(Shell, Key.D1, ModifierKeys.Control); Check("Ctrl+1", OnScreen is DashboardPage);
        Press(Shell, Key.D4, ModifierKeys.Control); Check("Ctrl+4", OnScreen is PerformancePage);
        Press(Shell, Key.NumPad6, ModifierKeys.Control); Check("Ctrl+6 is Logs without Account Control", OnScreen is LogsPage);
        Check("Ctrl+7 is nothing then, and brings no hidden page back", !Press(Shell, Key.D7, ModifierKeys.Control) && OnScreen is LogsPage && Names().Split(',').Length == 6);
        Check("Ctrl+0, Ctrl+Shift+2, Ctrl+Alt+2 (AltGr) and a plain 2 are not shortcuts", !Press(Shell, Key.D0, ModifierKeys.Control) && !Press(Shell, Key.D2, ModifierKeys.Control | ModifierKeys.Shift) && !Press(Shell, Key.D2, ModifierKeys.Control | ModifierKeys.Alt) && !Press(Shell, Key.D2) && OnScreen is LogsPage);

        Control(true);
        Check("shown, it has its number and the others move up: " + Names(), Names() == "Dashboard,Accounts,Servers,Performance,Account Control,Settings,Logs");
        Check("the Developer tab goes with it", Titles(Gathered(), "Settings").Contains("Developer") && !Titles(Gathered(), "Settings").Contains("Roblox Watcher"));
        AccountManager.General.Set("ShowAdvancedSettings", "true");
        Check("advanced settings on: both tabs", Titles(Gathered(), "Settings").Contains("Developer") && Titles(Gathered(), "Settings").Contains("Roblox Watcher"));
        AccountManager.General.Set("ShowAdvancedSettings", "false");
        Press(Shell, Key.D7, ModifierKeys.Control); Check("Ctrl+7", OnScreen is LogsPage);
        Control(false);
        Press(Shell, Key.D2, ModifierKeys.Control); Check("Ctrl+2", OnScreen is AccountsPage);
        Pump(100);
    }

    private static void Window(string Picture)
    {
        Check("nothing is kept before it is opened", Opened == null);
        Shell.Activate();
        Pump(100);
        Check("Ctrl+K opens it", Press(Shell, Key.K, ModifierKeys.Control) && Opened != null);
        Pump(300);

        TextBox Box = Part<TextBox>(Opened, "Box");
        ListBox Results = Part<ListBox>(Opened, "Results");
        QuickSearch First = Opened;

        Check("the box has the keyboard", Box.IsKeyboardFocused);
        Check("pages first, the first one marked", Results.SelectedIndex == 0 && Text(Results.SelectedItem, "Title") == "Dashboard");
        if (Picture != null) Save(Opened, Picture);

        Box.Text = "roblox";
        int Count = Results.Items.Count;
        Press(Box, Key.Up); Check("Up on the first stays", Results.SelectedIndex == 0);
        Press(Box, Key.Down); Check("Down", Results.SelectedIndex == 1);
        for (int i = 0; i < Count + 3; i++) Press(Box, Key.Down);
        Check("Down on the last stays", Count > 2 && Results.SelectedIndex == Count - 1);
        Box.Text = "no such thing";
        Press(Box, Key.Down); Press(Box, Key.Up); Press(Box, Key.Enter);
        Check("nothing found is said, and Enter does nothing", Opened == First && Part<TextBlock>(Opened, "Nothing").IsVisible && Results.Items.Count == 0);
        Box.Text = "farmer";
        Check("typing on starts at the top again", Results.SelectedIndex == 0 && Text(Results.SelectedItem, "Title") == "Farmer (Alpha_real)");
        // Rows are used again for the next results: each must show its own entry, and only the first be marked
        ListBoxItem[] Shown() => Enumerable.Range(0, Results.Items.Count).Select(i => Results.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem).Where(Each => Each != null).ToArray();
        bool Right() { Pump(60); ListBoxItem[] Rows = Shown(); return Rows.Length > 0 && Rows.Select((Row, i) => (Row, i)).All(Each => Each.Row.DataContext == Results.Items[Each.i] && Each.Row.IsSelected == (Each.i == 0) &&
            System.Windows.Automation.AutomationProperties.GetName(Each.Row) == Text(Results.Items[Each.i], "Title") &&
            Ui.Descendants<TextBlock>(Each.Row).Select(Part => Part.Text).SequenceEqual(new[] { "Kind", "Title", "Detail" }.Select(Name => Text(Results.Items[Each.i], Name) ?? ""))); }
        string Wrong = "";
        foreach (string Typed in new[] { "o", "ro", "rob", "r", "", "a", "al", "p", "pets", "zzz", "s" })
        {
            Box.Text = Typed;
            if (Typed != "zzz" && !Right()) Wrong += $" \"{Typed}\"";
            for (int i = 0; i < 3; i++) Press(Box, Key.Down);
        }
        Check("after each letter every row shows its own entry, and only the first is marked:" + Wrong, Wrong == "");
        Box.Text = "farmer";
        Press(Box, Key.Enter, Repeat: true); Check("a held Enter picks nothing", Opened == First);
        typeof(QuickSearch).GetMethod("Open", Any).Invoke(null, new object[] { Shell }); Check("only one at a time", Opened == First);
        Press(Box, Key.Escape); Check("Esc closes it", Opened == null && !First.IsVisible);
        Check("nothing was opened by that", Asked() == "" && OnScreen is AccountsPage);

        Press(Shell, Key.K, ModifierKeys.Control); Pump(150);
        Shell.Activate(); Pump(200);
        Check("a click on the window behind puts it away, and that window is the one in use", Opened == null && Shell.IsActive && Foreground() == "this test");

        Press(Shell, Key.K, ModifierKeys.Control); Pump(150);
        Shell.ShowOrMinimize(); Pump(200);
        Check("the hotkey that hides the app does so with it open", Opened == null && Shell.WindowState == WindowState.Minimized);
        Shell.ShowOrMinimize(); Pump(200);
        Check("and brings the app back", Shell.WindowState == WindowState.Normal && Shell.IsActive);

        Press(Shell, Key.K, ModifierKeys.Control); Pump(150);
        Shell.WindowState = WindowState.Minimized; Shell.Hide(); Pump(200); // as MainWindow.OnClosing does
        Check("so does hiding the app next to the clock", Opened == null);
        Shell.Show(); Shell.WindowState = WindowState.Normal; Pump(200); Shell.Activate(); Pump(100);

        List<WeakReference> Old = new List<WeakReference>();
        List<WeakReference> Rows = new List<WeakReference>(); // everything that was in the list, before and after its rows were used again
        for (int i = 0; i < 5; i++) OpenAndClose(Old, Rows);
        bool Gone(Func<int, bool> Which) => Pump(5000, () => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return !Old.Where((Each, Index) => Which(Index) && Each.IsAlive).Any(); });
        Check("nothing that was found is kept once it is closed", Gone(Index => Index % 2 == 1));
        Check($"nor any of the {Rows.Count} that were shown", Rows.Count > 50 && Pump(5000, () => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return !Rows.Any(Each => Each.IsAlive); }));
        Check("nor the windows, but for the last one", Gone(Index => Index % 2 == 0 && Index < 8));
        if (Old.Any(Each => Each.IsAlive)) Console.WriteLine("Still there: " + string.Join(",", Old.Select((Each, Index) => Each.IsAlive ? Index + Each.Target.GetType().Name : null).Where(Each => Each != null)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenAndClose(List<WeakReference> Old, List<WeakReference> Rows)
    {
        Press(Shell, Key.K, ModifierKeys.Control);
        Pump(60);
        foreach (string Typed in new[] { "real", "pets", "s", "a" })
        {
            Part<TextBox>(Opened, "Box").Text = Typed;
            Pump(40);
            foreach (object Each in Part<ListBox>(Opened, "Results").Items) Rows.Add(new WeakReference(Each));
        }
        Old.Add(new WeakReference(Opened));
        Old.Add(new WeakReference(Part<IList>(Opened, "All")[0]));
        Press(Part<TextBox>(Opened, "Box"), Key.Escape);
        Pump(30);
    }

    /// <summary>Opens it, types, and presses Enter (or Ctrl+Enter).</summary>
    private static void Pick(string Query, bool Ctrl = false)
    {
        Shell.Activate();
        Pump(30); // as between two keys: the focus leaves a page that was just closed
        Press(Shell, Key.K, ModifierKeys.Control);
        bool Came = Opened != null;
        Pump(60);
        if (Opened == null) throw new InvalidOperationException($"Quick search did not stay open for \"{Query}\"; came: {Came}, active: {Shell.IsActive}, in front: {Foreground()}, visible: {Shell.IsVisible}");
        TextBox Box = Part<TextBox>(Opened, "Box");
        Box.Text = Query;
        Press(Box, Key.Enter, Ctrl ? ModifierKeys.Control : ModifierKeys.None);
        Pump(200);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr Window, out int Process);
    private static string Foreground() { GetWindowThreadProcessId(GetForegroundWindow(), out int Id); return Id == Environment.ProcessId ? "this test" : "another program"; }

    // Windows gives the keyboard to nothing here while another program is in front (someone uses the PC): then it is what would have it
    private static int NotInFront;
    private static bool HasKeyboard(ListViewItem Row)
    {
        if (Row.IsKeyboardFocused) return true;
        if (Foreground() == "this test") return false;

        NotInFront++;
        return FocusManager.GetFocusedElement(Shell) == Row;
    }

    private static bool Only(Account Row) => AccountManager.PickedAccounts.Count == 1 && AccountManager.PickedAccount == Row;

    // The question is answered with No. If it ever stopped coming up, the two that ask this would close real games: never with one open
    private static bool Playing(string Skipped)
    {
        Process[] Open = Process.GetProcessesByName("RobloxPlayerBeta");
        foreach (Process Each in Open) Each.Dispose();
        if (Open.Length > 0) Console.WriteLine($"SKIPPED: \"{Skipped}\" was not picked, as {Open.Length} Roblox process(es) are open");
        return Open.Length > 0;
    }

    private static void Going()
    {
        Shell.Navigate(AppPage.Servers);
        Pick("bravo");
        Check("Enter on an account shows and selects it", OnScreen is AccountsPage && Only(Bravo) && Asked() == "");
        Check("and the keyboard is on it", (Keyboard.FocusedElement as ListViewItem)?.DataContext == Bravo);

        AccountGroups.For("Folded").IsCollapsed = true;
        SearchBox.Text = "alpha";
        Pump(50);
        Pick("zed");
        Check("a search and a folded group are opened up for it", Only(Zed) && SearchBox.Text == "" && !AccountGroups.For("Folded").IsCollapsed);

        ComboBox Filter = Part<ComboBox>(Page, "GroupFilter");
        Filter.SelectedIndex = 1;
        Pump(50);
        Check("a group is picked", Part<string>(Page, "GroupShown") != null);
        Pick(Part<string>(Page, "GroupShown") == "Folded" ? "alpha" : "zed");
        Check("a group filter that leaves it out is cleared", Part<string>(Page, "GroupShown") == null && AccountManager.PickedAccounts.Count == 1);

        AccountManager.State.PlaceId = "";
        Pick("bravo", true);
        Check("Ctrl+Enter joins with it, and only it", Only(Bravo) && Asked().Contains("Choose a game first"));

        Pick("pets (vip");
        Check("a favorite goes into the launch panel with its server", AccountManager.State.PlaceId == "200" && AccountManager.State.JobId == "VIP:very-secret-code" && !AccountManager.Progress.Active);
        Pick("newest game");
        Check("a recent game, and no server", AccountManager.State.PlaceId == "500" && AccountManager.State.JobId == "");

        object Running = new object();
        typeof(LaunchProgress).GetMethod("Begin", Any).Invoke(AccountManager.Progress, new object[] { Running, "Launching", 2, null });
        AccountManager.State.PlaceId = "";
        Shell.Navigate(AppPage.Logs);
        Pick("night farm");
        Pick("bravo", true);
        Check("a running launch is not cut short, but shown", Asked() == "" && OnScreen is AccountsPage && AccountManager.Progress.Active);
        Press(List, Key.Enter);
        Check("nor by Enter in the list", Asked() == "");
        typeof(LaunchProgress).GetMethod("End", Any).Invoke(AccountManager.Progress, new object[] { Running, "", "", "", false, null });

        string Said;
        if (!Playing("Close all Roblox"))
        {
            Pick("close all roblox"); Said = Asked(); Check("Close all Roblox asks: " + Said, Said.StartsWith("Close all Roblox: ") && AccountManager.ClosedAllAt == DateTime.MinValue);
        }

        if (!Playing("Panic stop"))
        {
            Pick("panic stop"); Said = Asked(); Check("the panic stop asks: " + Said, Said.StartsWith("Panic stop: ") && !AccountManager.Halted && AccountManager.ClosedAllAt == DateTime.MinValue);
        }

        Pick("keyboard short"); Said = Asked(); Check("the list of shortcuts has the pages as they are now", Said.Contains("Ctrl+5:  Settings") && !Said.Contains("Account Control"));

        List.SelectedItems.Clear();
        Pick("check health"); Check("Check Health with nothing selected says so", Asked().Contains("Select an account first"));
        Pick("presets and"); Check("presets and schedules", Part<RadioButton>(Page, "PresetsTab").IsChecked == true);

        // Removed while the box was open
        Press(Shell, Key.K, ModifierKeys.Control); Pump(60);
        Part<TextBox>(Opened, "Box").Text = "bravo";
        SearchBox.Text = "real";
        AccountManager.ListedAccounts.Remove(Bravo);
        TextBox Box = Part<TextBox>(Opened, "Box");
        Press(Box, Key.Enter, ModifierKeys.Control);
        Check("an account that was removed meanwhile is not joined with", Asked() == "" && AccountManager.PickedAccounts.Count == 0 && SearchBox.Text == "real");
        SearchBox.Clear();
        AccountManager.ListedAccounts.Insert(1, Bravo);
        AccountManager.RaiseAccountsChanged();
        Pump(100);
    }

    /// <summary>A key as it comes from the keyboard, to whatever has the focus: WPF itself finds out that it is held.</summary>
    private static void FromKeyboard(Key Pressed, bool Up = false) => InputManager.Current.ProcessInput(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual((Visual)Keyboard.FocusedElement), Environment.TickCount, Pressed) { RoutedEvent = Up ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent });

    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr Window, int Message, IntPtr Key, IntPtr About);

    /// <summary>Enter as Windows sends it to a window of this test, held since before or pressed just now.</summary>
    private static void FromWindows(Window To, bool Held) => PostMessage(new WindowInteropHelper(To).Handle, 0x100, 0x0D, Held ? 0x401C0001 : 0x001C0001);

    private static void Dialogs()
    {
        // A question that comes up by itself while the search box is open. Seen from inside: until it is answered, nothing else here runs
        Shell.Activate(); Pump(50);
        Press(Shell, Key.K, ModifierKeys.Control); Pump(100);
        bool Waited = false;
        Meanwhile = Box => { Pump(300); Waited = Box.IsVisible && Box.Owner == Shell && Opened == null; };
        System.Threading.Tasks.Task<bool> Answer = System.Threading.Tasks.Task.Run(() => RBX_Alt_Manager.MessageBox.Ask("made-up", "Test", "Restart now?", "Yes", "No"));
        Check("a question that comes up while it is open waits for its answer, and the box is gone", Pump(3000, () => Answer.IsCompleted) && Waited);
        Pump(200);
        Check("and answered, it leaves the app in front", Shell.IsActive && Foreground() == "this test");
        Boxes.Clear();

        // Enter held a little too long, on an entry that asks. A made-up one: the real ones would close every Roblox on this PC if this went wrong
        bool? Said = null;
        bool Held = false;
        Shell.Activate(); Pump(50);
        Press(Shell, Key.K, ModifierKeys.Control); Pump(100);
        object Asks = Activator.CreateInstance(EntryType);
        EntryType.GetProperty("Kind").SetValue(Asks, "Action");
        EntryType.GetProperty("Title").SetValue(Asks, "Asks something");
        EntryType.GetField("Go").SetValue(Asks, (Action)(() => Said = RBX_Alt_Manager.MessageBox.Ask("made-up", "Test", "Sure?", "Yes", "No")));
        Part<IList>(Opened, "All").Add(Asks);
        Part<TextBox>(Opened, "Box").Text = "asks something";
        Meanwhile = Box =>
        {
            Pump(200);
            for (int i = 0; i < 5 && Box.IsVisible; i++) { FromWindows(Box, true); Pump(40); }
            Held = Box.IsVisible;
            if (Held) FromWindows(Box, false); // a new press. WPF was never told that the first was let go, as when that happens in a file dialog
            Pump(100);
        };
        FromKeyboard(Key.Enter);
        Pump(3000, () => Said != null);
        Check("a held Enter does not answer the question it opened", Held);
        Check("pressed again, it does", Said == true);
        if (Keyboard.FocusedElement != null) FromKeyboard(Key.Enter, true);
        Asked();

        // The card that Ctrl+Enter gives the keyboard to is ready just after the message about it has opened
        bool Kept = false;
        AccountManager.State.PlaceId = "";
        Meanwhile = Box =>
        {
            Pump(300);
            Kept = Box.IsKeyboardFocusWithin;
            if (Keyboard.FocusedElement != null) { FromKeyboard(Key.Delete); FromKeyboard(Key.Delete, true); }
            Pump(100);
        };
        Pick("bravo", true);
        string Came = Asked();
        Check("a waiting message keeps the keyboard, and no key gets past it: " + Came, Kept && Came.StartsWith("Flam") && Came.Contains("Choose a game first") && !Came.Contains(" | "));
        Zed.SignInCookie = "";
        Pick("zed", true);
        ReloginDialog Ask = Application.Current.Windows.OfType<ReloginDialog>().FirstOrDefault();
        Check("joining with one that must sign in opens that window, and leaves it the keyboard", Ask?.IsActive == true && Only(Zed));
        Ask?.Close();
        Zed.SignInCookie = "made-up";
        Pump(100);
        List.SelectedItems.Clear();
        List.SelectedItem = Bravo;
        ToggleButton Header = Ui.Descendants<ToggleButton>(List).FirstOrDefault(Each => Each.TemplatedParent is GroupItem);
        bool Was = Header?.IsChecked == true;
        if (Header != null) Press(Header, Key.Enter);
        Check("Enter on a group's name folds it and launches nothing", Header != null && Header.IsChecked != Was && Asked() == "");
        if (Header != null) Header.IsChecked = Was;
    }

    // A window on top of the main one that has shown a message of its own: closed, Windows used to bring another program to the front
    private static void ClosingWindows()
    {
        void Try(string Name, Func<Window> Open)
        {
            bool Tried = false, Back = false;

            for (int i = 0; i < 5 && !Tried; i++) // someone who uses the PC can take the front away in between
            {
                Shell.Activate(); Pump(100);
                Window Opened = Open();
                Pump(150);
                RBX_Alt_Manager.MessageBox.Ask("made-up", "Test", "Sure?", "Yes", "No");
                Pump(150);
                Tried = Opened.IsActive && Foreground() == "this test";
                EventHandler Active = (s, e) => Back = true;
                if (Tried) Shell.Activated += Active;
                Opened.Close();
                Pump(200);
                Shell.Activated -= Active;
            }

            Boxes.Clear();
            Check($"{Name} was in front to be closed", Tried);
            Check($"{Name}, closed after a message of its own, leaves the app in front", Back);
        }

        Try("Customize theme", () => { RBX_Alt_Manager.UI.ThemeEditorWindow.Open(Shell); return Application.Current.Windows.OfType<ThemeEditorWindow>().First(); });
        Try("Sign in again", () => { ReloginDialog.Open(new List<Account> { Zed }); return Application.Current.Windows.OfType<ReloginDialog>().First(); });
    }

    private static void ListKeys()
    {
        List.SelectedItems.Clear();
        Press(List, Key.Enter); Press(List, Key.Delete);
        Check("nothing selected: Enter and Delete do nothing", Asked() == "");

        AccountManager.State.PlaceId = "";
        List.SelectedItem = Bravo;
        Pump(100);
        ListViewItem Row = (ListViewItem)List.ItemContainerGenerator.ContainerFromItem(Bravo);

        Press(Row, Key.Enter); Check("Enter joins", Asked().Contains("Choose a game first"));
        Press(Row, Key.Enter, Repeat: true); Check("a held Enter doesn't", Asked() == "");
        Press(Row, Key.Enter, ModifierKeys.Shift); Check("nor one with Shift", Asked() == "");
        Press(Row, Key.Delete);
        Check("Delete asks, and No keeps it", Asked().StartsWith("Remove Account: Are you sure you want to remove Bravo_real?") && AccountManager.ListedAccounts.Contains(Bravo));
        Button Inside = Ui.Descendants<Button>(Row).First();
        AccountManager.State.PlaceId = "";
        Press(Inside, Key.Enter); Check("Enter on a card's button is the button's, once", Asked().Split('|').Length == 1);

        List.SelectedItems.Add(Alpha);
        Pump(50);
        Press(Row, Key.Delete); Check("Delete with two", Asked().Contains("remove 2 accounts"));
        Press(Row, Key.Enter); Check("Enter with two", Asked().Contains("Choose a game first"));

        // The search box
        Shell.Navigate(AppPage.Logs);
        Press(Shell, Key.F, ModifierKeys.Control); Pump(200);
        Check("Ctrl+F goes to the search box from another page", OnScreen is AccountsPage && SearchBox.IsKeyboardFocused);
        List.SelectedItems.Clear();
        SearchBox.Text = "real";
        AccountGroups.For("001 Mains").IsCollapsed = AccountGroups.For("").IsCollapsed = true;
        Pump(50);
        Press(SearchBox, Key.Down); Pump(100);
        Check("Down goes to the first account that can be seen", Only(Zed) && (Keyboard.FocusedElement as ListViewItem)?.DataContext == Zed);
        AccountGroups.For("001 Mains").IsCollapsed = AccountGroups.For("").IsCollapsed = false;
        Press(SearchBox, Key.Enter); Press(SearchBox, Key.Delete);
        Check("Enter and Delete while typing a search do nothing to the accounts", Asked() == "");
        Check("Esc clears it", Press(SearchBox, Key.Escape) && SearchBox.Text == "");
        Check("Esc in an empty one is left alone", !Press(SearchBox, Key.Escape));
        SearchBox.Text = "nobody at all"; Pump(50); List.SelectedItems.Clear();
        Press(SearchBox, Key.Down); Pump(50); Check("Down without results", AccountManager.PickedAccounts.Count == 0);
        SearchBox.Clear();
        Pump(50);

        Part<Button>(Page, "AddButton").IsEnabled = false;
        Shell.Navigate(AppPage.Logs);
        Press(Shell, Key.N, ModifierKeys.Control); Pump(100);
        Check("Ctrl+N while a sign-in window is being opened opens no second one", OnScreen is AccountsPage && Asked() == "");
        Part<Button>(Page, "AddButton").IsEnabled = true;
    }

    private static void OwnKeys()
    {
        TextBox Alias = Part<TextBox>(Page, "AliasBox");
        List.SelectedItem = Bravo;
        Alias.Text = "abc"; Alias.CaretIndex = 0;
        Press(Alias, Key.Delete);
        Check("Delete in a text box deletes a letter, not an account: " + Alias.Text, Asked() == "" && Alias.Text == "bc");
        Alias.SelectAll();
        Check("Ctrl+A in a text box is its own", Press(Alias, Key.A, ModifierKeys.Control) && AccountManager.PickedAccounts.Count == 1);

        // The script editor, as the Account Control page has it
        LuaEditor Editor = new LuaEditor { Text = "print(1)" };
        Grid Host = (Grid)Page.Content;
        Host.Children.Add(Editor);
        Pump(100);
        Editor.TextArea.Focus();
        foreach (Key Each in new[] { Key.K, Key.F, Key.N, Key.D3 }) Press(Editor.TextArea, Each, ModifierKeys.Control);
        Check("Ctrl keys in the script editor stay there", Opened == null && OnScreen is AccountsPage && !SearchBox.IsKeyboardFocused);
        Editor.TextArea.Caret.Offset = 0;
        Press(Editor.TextArea, Key.Delete); Press(Editor.TextArea, Key.Enter);
        Check("Delete and Enter write in it: " + Editor.Text.Replace("\r\n", "/"), Asked() == "" && Editor.Text.Replace("\r\n", "/") == "/rint(1)");
        Press(Editor.TextArea, Key.Z, ModifierKeys.Control);
        Check("Ctrl+Z still works in it", !Editor.Text.StartsWith("\r\n"));
        Editor.TextArea.Focus();
        byte[] Ctrl = new byte[256];
        Ctrl[0x11] = Ctrl[0xA2] = 0x80;
        SetKeyboardState(Ctrl);
        FromKeyboard(Key.Tab);
        SetKeyboardState(new byte[256]);
        Check("Ctrl+Tab still leaves it", !Editor.IsKeyboardFocusWithin);
        Host.Children.Remove(Editor);

        TextBox Used = new TextBox();
        Used.PreviewKeyDown += (s, e) => e.Handled = true; // as the box in Settings that a new hotkey is pressed in
        Host.Children.Add(Used);
        Pump(50);
        Press(Used, Key.K, ModifierKeys.Control); Press(Used, Key.D1, ModifierKeys.Control);
        Check("keys pressed while choosing a hotkey are not shortcuts", Opened == null && OnScreen is AccountsPage);
        Host.Children.Remove(Used);

        Check("no hotkey that works in any program can be one of these", new[] { Key.K, Key.F, Key.N, Key.D1, Key.D7 }.All(Each => (string)typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.Hotkeys").GetMethod("WhyNot", Any).Invoke(null, new object[] { ModifierKeys.Control, Each }) != null));
    }

    #region Settings, with a registry of its own

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegLoadAppKey(string File, out IntPtr Key, int Access, int Options, int Reserved);
    [DllImport("advapi32.dll")] private static extern int RegOverridePredefKey(IntPtr Key, IntPtr With);
    [DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr Key);

    private static void Settings(string Work)
    {
        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", Value = "Roblox Account Manager";
        IntPtr User = unchecked((IntPtr)(int)0x80000001);

        string Entry() { using RegistryKey Key = Registry.CurrentUser.OpenSubKey(RunKey); return Key?.GetValue(Value) as string; }

        string Before = Entry();

        if (RegLoadAppKey(Path.Combine(Work, "user.hive"), out IntPtr Hive, 0xF003F, 1, 0) != 0 || RegOverridePredefKey(User, Hive) != 0) { Check("the throw-away registry could be used", false); return; }

        try
        {
            if (Entry() != null) { Check("the throw-away registry is empty", false); return; } // still this user's own: the Settings page must not be opened

            foreach ((string Query, string Tab, string Card) in new[]
            {
                ("back up", "General", "Backup"), ("roblox versions", "Launching", "Roblox versions"), ("phone control", "Alerts", "Phone control"),
                ("discord", "Alerts", "Discord alerts"), ("hotkeys", "Alerts", "Hotkeys"), ("appearance", "Appearance", null)
            })
            {
                Shell.Navigate(AppPage.Accounts);
                Pick(Query);
                Pump(200);
                TabItem Open = OnScreen is SettingsPage Shown ? (TabItem)Part<TabControl>(Shown, "Tabs").SelectedItem : null;
                ScrollViewer Scroller = Open?.Content as ScrollViewer;
                TextBlock Title = Card == null || Scroller == null ? null : Ui.Descendants<TextBlock>((DependencyObject)Scroller.Content).FirstOrDefault(Each => Each.Text == Card);
                double At = Title == null ? 0 : Title.TranslatePoint(new Point(), Scroller).Y;

                Check($"\"{Query}\" opens Settings there (at {At:F0} of {Scroller?.ActualHeight:F0})", Open?.Tag as string == Tab && (Card == null || (Title != null && At >= -1 && At < Scroller.ActualHeight - 20)));
            }
        }
        finally { RegOverridePredefKey(User, IntPtr.Zero); RegCloseKey(Hive); }

        Check("this user's own start-up entry was not touched", Entry() == Before);
        Shell.Navigate(AppPage.Accounts);
        Pump(100);
        Check("no message box came up", Asked() == "");
    }

    #endregion

    private static void Many()
    {
        Random Dice = new Random(5);
        List<Account> Lots = new List<Account>();

        for (int i = 0; i < 1000; i++) Lots.Add(new Account { Username = $"Player{Dice.Next(100000, 999999)}x{i}", RobloxId = 1000 + i, Alias = i % 3 == 0 ? "Alias " + i : "", Group = "Group " + i % 8, Description = "Level " + i, SignInCookie = "made-up" });

        AccountManager.ListedAccounts = Lots;
        AccountManager.RaiseAccountsChanged();
        Pump(800);

        double Time(Action Work) { Work(); double Best = double.MaxValue; for (int i = 0; i < 5; i++) { Stopwatch Clock = Stopwatch.StartNew(); Work(); Best = Math.Min(Best, Clock.Elapsed.TotalMilliseconds); } return Best; }

        IList All = Gathered();
        double Gather = Time(() => Gathered()), Find = Time(() => Found(All, "p")), Two = Time(() => Found(All, "level 99"));
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long Held = GC.GetTotalMemory(true); IList More = Gathered(); Held = GC.GetTotalMemory(true) - Held; GC.KeepAlive(More);

        Stopwatch Opening = Stopwatch.StartNew();
        Press(Shell, Key.K, ModifierKeys.Control); Idle();
        double Open = Opening.Elapsed.TotalMilliseconds;
        TextBox Box = Part<TextBox>(Opened, "Box");
        double Slowest = 0;
        foreach (string Typed in new[] { "p", "pl", "pla", "play", "playe", "player", "player9" }) { Stopwatch Clock = Stopwatch.StartNew(); Box.Text = Typed; Idle(); Slowest = Math.Max(Slowest, Clock.Elapsed.TotalMilliseconds); }
        Press(Box, Key.Escape); Pump(100);

        Console.WriteLine($"1000 accounts: gather {Gather:F1} ms ({Held / 1024} KB while open), find {Find:F2} ms (two words {Two:F2}), open and draw {Open:F0} ms, slowest letter typed and drawn {Slowest:F0} ms");
        Check("fast enough with 1000 accounts", Gather < 50 && Find < 20 && Open < 700 && Slowest < 200);

        foreach (int Index in new[] { 999, 3, 500 })
        {
            Pick(Lots[Index].Username);
            Pump(200);
            ListViewItem Row = List.ItemContainerGenerator.ContainerFromItem(Lots[Index]) as ListViewItem;
            Rect At = Row == null ? Rect.Empty : Row.TransformToAncestor(List).TransformBounds(new Rect(Row.RenderSize));
            Check($"cards: account {Index} is scrolled to, on screen and has the keyboard ({At})", Only(Lots[Index]) && Row != null && At.Top >= -1 && At.Bottom <= List.ActualHeight + 1 && HasKeyboard(Row));
        }

        // Changed while another page is open, without a word: the page catches up as it is opened
        Shell.Navigate(AppPage.Logs);
        Account Moved = Lots[400]; // from "Group 0"
        Moved.Group = "Group 7";
        Account Late = new Account { Username = "Latecomer", RobloxId = 5000, Group = "Group 3", SignInCookie = "made-up" };
        AccountManager.ListedAccounts.Insert(0, Late);
        foreach (Account Each in new[] { Moved, Late })
        {
            Shell.Navigate(AppPage.Logs);
            Pick(Each.Username);
            Pump(200);
            ListViewItem Row = List.ItemContainerGenerator.ContainerFromItem(Each) as ListViewItem;
            Rect At = Row == null ? Rect.Empty : Row.TransformToAncestor(List).TransformBounds(new Rect(Row.RenderSize));
            CollectionViewGroup Group = ((ListCollectionView)List.ItemsSource).Groups.Cast<CollectionViewGroup>().First(One => One.Items.Contains(Each));
            Check($"cards: {Each.Username}, new or moved meanwhile, is in its group, on screen and has the keyboard ({At})", Only(Each) && ((AccountGroup)Group.Name).Name == Each.Group && Row != null && At.Top >= -1 && At.Bottom <= List.ActualHeight + 1 && HasKeyboard(Row));
            if (Each == Late) Check("and a new one is in its place in the order", Group.Items.IndexOf(Late) == 0);
        }
        AccountManager.ListedAccounts.Remove(Late);

        Part<RadioButton>(Page, "TableButton").IsChecked = true;
        Pump(200);

        foreach (int Index in new[] { 998, 10 })
        {
            Pick(Lots[Index].Username);
            Pump(200);
            ListViewItem Row = List.ItemContainerGenerator.ContainerFromItem(Lots[Index]) as ListViewItem;
            Rect At = Row == null ? Rect.Empty : Row.TransformToAncestor(List).TransformBounds(new Rect(Row.RenderSize));
            Check($"table: account {Index} too ({At})", Only(Lots[Index]) && Row != null && At.Top >= -1 && At.Bottom <= List.ActualHeight + 1 && HasKeyboard(Row));
        }
    }

    /// <summary>Picks accounts while everything about the list is in a made-up, ever different state: each must end up as the only one selected, marked and on screen.</summary>
    private static void Shuffle(int Rounds)
    {
        Random Dice = new Random(11);
        List<Account> All = new List<Account>();
        void Do(string Name, params object[] With) => typeof(AccountsPage).GetMethod(Name, Any).Invoke(Page, With);

        for (int i = 0; i < 300; i++) All.Add(new Account { Username = "User" + i, RobloxId = 9000 + i, Alias = "Alias " + i, Group = "G" + i % 6, Description = "Level " + i % 10, SignInCookie = "made-up", Hidden = i % 9 == 0 });

        AccountManager.ListedAccounts = All;
        AccountManager.RaiseAccountsChanged();
        Pump(300);

        List<string> Wrong = new List<string>();

        for (int Round = 0; Round < Rounds; Round++)
        {
            List<string> Did = new List<string>();
            bool Chance(int Percent, string What) { if (Dice.Next(100) >= Percent) return false; Did.Add(What); return true; }

            if (Chance(30, "layout")) Part<RadioButton>(Page, Part<bool>(Page, "ShowCards") ? "TableButton" : "CardsButton").IsChecked = true;
            if (Chance(20, "groups")) Do("ToggleGroups_Click", null, null);
            if (Chance(25, "tab")) Part<RadioButton>(Page, Part<bool>(Page, "ShowingHidden") ? "AccountsTab" : "HiddenTab").IsChecked = true;
            if (Chance(20, "sort") && !Part<bool>(Page, "ShowCards")) Do("Header_Click", ((GridViewColumn)Part<GridViewColumn>(Page, "UsernameColumn")).Header, null);
            if (Chance(30, "search")) SearchBox.Text = new[] { "Level 1", "User1", "nobody", "" }[Dice.Next(4)];
            ComboBox Filter = Part<ComboBox>(Page, "GroupFilter");
            if (Chance(30, "filter")) Filter.SelectedIndex = Dice.Next(Filter.Items.Count);
            if (Chance(40, "fold")) for (int i = 0; i < 6; i++) AccountGroups.For("G" + i).IsCollapsed = Dice.Next(3) > 0;
            if (Chance(20, "select all")) List.SelectAll();
            else if (Chance(40, "select some")) for (int i = 0; i < 4 && List.Items.Count > 0; i++) List.SelectedItems.Add(List.Items[Dice.Next(List.Items.Count)]);
            if (Chance(30, "scrolled")) { Pump(30); Ui.Descendants<ScrollViewer>(List).First().ScrollToVerticalOffset(Dice.Next(4000)); }
            Pump(20);
            if (Chance(40, "left")) { Shell.Navigate(AppPage.Logs); Pump(20); }

            List<Account> Now = AccountManager.ListedAccounts;
            if (Chance(20, "new list")) AccountManager.ListedAccounts = Now = new List<Account>(Now);
            Account Row = Now[Dice.Next(Now.Count)];
            if (Chance(25, "regrouped")) Row.Group = "G" + Dice.Next(6);
            if (Chance(15, "hidden or back")) Row.Hidden = !Row.Hidden;
            if (Chance(20, "removed others")) Now.RemoveAll(Each => Each != Row && Dice.Next(60) == 0);
            if (Chance(20, "moved")) { Now.Remove(Row); Now.Insert(Dice.Next(Now.Count), Row); }
            if (Did.Contains("left") || Chance(70, "told")) AccountManager.RaiseAccountsChanged(); // as everything that changes accounts does; on another page nobody hears it
            else if (Did.Any(Each => Each is "regrouped" or "hidden or back" or "removed others" or "moved" or "new list")) AccountManager.RaiseAccountsChanged();

            typeof(AccountsPage).GetMethod("Reveal", Any).Invoke(Page, new object[] { Row, false });
            Pump(120);

            ListView Shown = List;
            ListCollectionView View = (ListCollectionView)Shown.ItemsSource;
            ListViewItem Item = Shown.ItemContainerGenerator.ContainerFromItem(Row) as ListViewItem;
            Rect At = Item == null ? Rect.Empty : Item.TransformToAncestor(Shown).TransformBounds(new Rect(Item.RenderSize));
            List<string> Bad = new List<string>();

            if (!Only(Row) || Shown.SelectedItems.Count != 1 || Shown.SelectedItem != Row) Bad.Add("selection");
            if (Item == null || At.Top < -1 || At.Bottom > Shown.ActualHeight + 1) Bad.Add($"place {At}");
            else if (!HasKeyboard(Item)) Bad.Add($"keyboard (in front: {Foreground()})");
            if (Ui.Descendants<ListViewItem>(Shown).Any(Each => Each.IsVisible && Each.IsSelected != (Each.DataContext == Row))) Bad.Add("marks");
            if (Part<TextBox>(Page, "AliasBox").Text != Row.Alias) Bad.Add("alias box");
            if (View.Groups != null && ((AccountGroup)View.Groups.Cast<CollectionViewGroup>().First(Each => Each.Items.Contains(Row)).Name).Name != Row.Group) Bad.Add("group");
            Account[] Order = View.Cast<Account>().ToArray();
            string Count = Part<TextBlock>(Page, "CountText").Text;
            if (!Count.StartsWith(Order.Length + " ")) Bad.Add($"count \"{Count}\" of {Order.Length}");
            Do("CatchUp"); View.Refresh();
            if (!View.Cast<Account>().SequenceEqual(Order)) Bad.Add("order");
            if (Bad.Count > 0) Wrong.Add($"{Round} ({string.Join(", ", Did)}): {string.Join(", ", Bad)}");
        }

        foreach (string Each in Wrong.Take(12)) Console.WriteLine("  " + Each);
        if (NotInFront > 0) Console.WriteLine($"Another program was in front {NotInFront} times");
        Check($"an account picked in {Rounds} different states of the list is the only one selected, marked, in its place and on screen ({Wrong.Count} wrong)", Wrong.Count == 0);
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr Window, IntPtr Dc, uint Flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr Dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr Dc, int Width, int Height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr Dc, IntPtr What);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr What);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr Dc);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr Window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr Window, IntPtr Dc);

    private static void Save(Window Of, string File)
    {
        IntPtr Screen = GetDC(IntPtr.Zero), Dc = CreateCompatibleDC(Screen);
        double Scale = VisualTreeHelper.GetDpi(Of).DpiScaleX;
        IntPtr Map = CreateCompatibleBitmap(Screen, (int)(Of.ActualWidth * Scale), (int)(Of.ActualHeight * Scale)), Old = SelectObject(Dc, Map);
        PrintWindow(new WindowInteropHelper(Of).Handle, Dc, 2);
        SelectObject(Dc, Old);
        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(Imaging.CreateBitmapSourceFromHBitmap(Map, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions())));
        using (FileStream To = System.IO.File.Create(File)) Png.Save(To);
        DeleteObject(Map); DeleteDC(Dc); ReleaseDC(IntPtr.Zero, Screen);
    }
}
