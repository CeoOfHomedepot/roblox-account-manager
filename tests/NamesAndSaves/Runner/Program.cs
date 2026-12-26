using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Layout;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
using RBX_Alt_Manager.UI;
using RBX_Alt_Manager.UI.Theming;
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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for hiding usernames everywhere and for the warning about failed saves. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static MainWindow Shell;
    private static readonly List<string> Asked = new List<string>();
    private static bool AnswerYes;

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

        return Run(Args.Length > 1 ? Path.GetFullPath(Args[1]) : null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string Picture)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMNamesTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        Environment.SetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH", "1");
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\n");

        log4net.Repository.ILoggerRepository Repository = LogManager.GetRepository(typeof(AccountManager).Assembly);
        PatternLayout Pattern = new PatternLayout("%level %message%newline");
        FileAppender LogFile = new FileAppender { File = Path.Combine(Work, "log.txt"), Layout = Pattern, LockingModel = new FileAppender.MinimalLock() };
        LogFile.ActivateOptions();
        BasicConfigurator.Configure(Repository, LogFile);
        Call("HiddenNames", "CoverLogFile", new object[] { Repository.GetAppenders() });

        try
        {
            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            AnswerBoxes();

            Texts();
            LogText();
            Imports();
            OnScreen(Ours);
            Saving(Picture);
            Stores();
        }
        finally
        {
            Repository.Shutdown();
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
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

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true)
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }

        return Until?.Invoke() != false;
    }

    private static Type App(string Name) => typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static readonly Type Main_ = typeof(AccountManager).Assembly.GetTypes().Single(Each => Each.Name == "Program" && Each.GetField("Logger", Any) != null);
    private static ILog Logger => (ILog)Main_.GetField("Logger", Any).GetValue(null);
    private static bool IsClosed => (bool)(Main_.GetField("Closed", Any)?.GetValue(null) ?? Main_.GetProperty("Closed", Any).GetValue(null));
    private static object Call(string Of, string Name, params object[] With) => App(Of).GetMethod(Name, Any).Invoke(null, With);
    private static string Hide(string Text) => (string)Call("HiddenNames", "Hide", Text);
    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);
    private static void Press(object Of, string Handler) => Of.GetType().GetMethod(Handler, Any).Invoke(Of, new object[] { null, null });
    private static Account Make(string Name, long Id, string Alias = "") => new Account { Username = Name, RobloxId = Id, Group = "Default", SignInCookie = "COOKIE-" + Name, SignInWorked = true, Alias = Alias };

    /// <summary>Several that need the Account Control list at the same moment, before anything has read it: each gets all of it.</summary>
    private static void FirstReaders()
    {
        FieldInfo Loaded = typeof(HiveServer).GetField("AccountsLoaded", Any);
        string Before = File.ReadAllText("AccountControlData.json"), Name = AccountManager.ListedAccounts[0].Username;
        List<int> Counts = new List<int>();
        int Told = 0;
        Action Tell = () => Interlocked.Increment(ref Told);

        // Large, so that reading it takes long enough for the others to come in
        File.WriteAllText("AccountControlData.json", "[" + string.Join(",", Enumerable.Repeat($"{{\"Username\":\"{Name}\",\"AutoExecute\":\"{new string('x', 200)}\"}}", 20000)) + "]");
        HiveServer.Accounts.Clear();
        Loaded.SetValue(null, false);
        HiveServer.AccountsChanged += Tell;

        using (Barrier Together = new Barrier(8))
        {
            Thread[] Readers = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                Together.SignalAndWait();
                HiveServer.EnsureLoaded();

                int Found;
                lock (HiveServer.Accounts) Found = HiveServer.Accounts.Count;
                lock (Counts) Counts.Add(Found);
            })).ToArray();

            foreach (Thread Each in Readers) Each.Start();
            foreach (Thread Each in Readers) Each.Join();
        }

        HiveServer.AccountsChanged -= Tell;

        Check("eight first readers at once all get the whole Account Control list: " + string.Join(" ", Counts), Counts.Count == 8 && Counts.All(Count => Count == 20000));
        Check("and it is read once", Told == 1);

        File.WriteAllText("AccountControlData.json", Before);
        HiveServer.Accounts.Clear();
        Loaded.SetValue(null, false);
        HiveServer.EnsureLoaded();
    }

    private static void List(params Account[] All) { AccountManager.ListedAccounts = All.ToList(); AccountManager.RaiseAccountsChanged(); }

    private static void AnswerBoxes()
    {
        DispatcherTimer Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            foreach (MessageDialog Box in (Application.Current?.Windows.OfType<MessageDialog>().ToList() ?? new List<MessageDialog>()))
            {
                Asked.Add(Part<string>(Box, "PlainText"));
                Button[] Row = Part<Panel>(Box, "ButtonRow").Children.OfType<Button>().ToArray();
                (AnswerYes || Row.Length == 1 ? Row.First() : Row.Last()).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
        };
        Timer.Start();
    }

    private static void Texts()
    {
        Account Alpha = Make("Alpha_real", 1), Longer = Make("Alpha_real_2", 2, "Farmer"), Same = Make("Carol_real", 3, "carol_REAL ");
        List(Alpha, Longer, Same);

        Check("usernames shown: the text is left alone", ReferenceEquals(Hide("Alpha_real joined"), "Alpha_real joined"));

        AccountManager.State.HideUsernames = true;
        Check("hidden in a sentence, whatever the capitals: " + Hide("alpha_REAL's game"), Hide("alpha_REAL's game") == "Al****'s game");
        Check("a name inside a longer one: " + Hide("Alpha_real_2 and Alpha_real"), Hide("Alpha_real_2 and Alpha_real") == "Farmer and Al****");
        Check("an alias that is the username doesn't give it away: " + AccountManager.DisplayName(Same), AccountManager.DisplayName(Same) == "Ca****" && (string)Call("WindowNames", "TitleFor", Same) == "Roblox - Ca****");
        Check("nothing to hide, nothing changed", Hide("Roblox is closed") == "Roblox is closed" && Hide(null) == null && Hide("") == "");

        List(Alpha);
        Check("an account that was removed stays hidden: " + Hide("Alpha_real_2 left"), Hide("Alpha_real_2 left") == "Al**** left");
        Alpha.Username = "Renamed_real"; AccountManager.RaiseAccountsChanged();
        Check("so does the old name of one that was renamed: " + Hide("Alpha_real is Renamed_real"), Hide("Alpha_real is Renamed_real") == "Al**** is Re****");
        AccountManager.State.HideUsernames = false;
        Check("shown again when switched off", Hide("Alpha_real_2 left") == "Alpha_real_2 left");

        List(Enumerable.Range(1, 1000).Select(i => Make($"Player_{i}_real", i)).ToArray());
        AccountManager.State.HideUsernames = true;
        string Line = "Launching Player_500_real into a place " + new string('x', 150);
        Hide(Line);
        Stopwatch Time = Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) Hide(Line);
        Console.WriteLine($"One log line with 1,000 accounts: {Time.Elapsed.TotalMilliseconds / 200:0.000} ms");
        Check("quick with 1,000 accounts", Time.Elapsed.TotalMilliseconds / 200 < 5);
        AccountManager.State.HideUsernames = false;
    }

    private static void LogText()
    {
        List(Make("Alpha_real", 1));
        Logger.Info("shown Alpha_real");
        AccountManager.State.HideUsernames = true;
        Logger.Info("hidden Alpha_real");
        Logger.Error("broken", new InvalidOperationException("Alpha_real broke"));
        AccountManager.State.HideUsernames = false;

        string Text = File.ReadAllText("log.txt");
        Check("log.txt: " + Text, Text.Contains("INFO shown Alpha_real") && Text.Contains("INFO hidden Al****") && Text.Contains("InvalidOperationException: Al**** broke") && Text.Split("Alpha_real").Length == 2);
    }

    /// <summary>An alias or description that is too long to save is cut on import, and said to be, instead of being dropped.</summary>
    private static void Imports()
    {
        string Long = new string('a', 50) + "END", LongText = new string('d', 5000) + "END", Emoji = new string('e', 49) + "\U0001F600";
        object[] Entries =
        {
            new { Username = "Longy", UserID = 11, Alias = Long, Description = LongText },
            new { Username = "Exact", UserID = 12, Alias = new string('b', 50), Description = new string('c', 5000) },
            new { Username = "Emoji", UserID = 13, Alias = Emoji, Description = (string)null },
            new { Username = "Empty", UserID = 14, Alias = Long, Description = LongText },
            new { Username = "Taken", UserID = 15, Alias = Long, Description = LongText }
        };
        string Json = Newtonsoft.Json.JsonConvert.SerializeObject(Entries);
        File.WriteAllText("export.json", Json);

        Account Get(string Name) => AccountManager.ListedAccounts.Single(Each => Each.Username == Name);
        string Note(object Shortened) => (string)typeof(Account).GetMethod("ShortenedNote", Any).Invoke(null, new[] { Shortened });

        void New(string From)
        {
            Check(From + ": too long is cut, not dropped", Get("Longy").Alias == new string('a', 50) && Get("Longy").Description == new string('d', 5000));
            Check(From + ": the longest allowed is kept whole", Get("Exact").Alias == new string('b', 50) && Get("Exact").Description == new string('c', 5000));
            Check(From + ": no half emoji", Get("Emoji").Alias == new string('e', 49) && Get("Emoji").Description == "");
            Check(From + ": what was already here stays", Get("Taken").Alias == "mine" && Get("Taken").Description == "my text");
        }

        void Here()
        {
            Account Taken = Make("Taken", 15, "mine");
            Taken.Description = "my text";
            List(Make("Empty", 14), Taken);
        }

        Here();
        int Added = AccountManager.ImportExportedAccounts("export.json", out int Updated, out List<string> Cut, out _);
        New("export");
        Check("export: one already here is filled in, cut as well", Added == 3 && Updated == 1 && Get("Empty").Alias.Length == 50 && Get("Empty").Description.Length == 5000);
        Check("export: each one cut is named: " + string.Join(", ", Cut), string.Join(", ", Cut) == "Longy's alias, Longy's description, Emoji's alias, Empty's alias, Empty's description");
        Check("export: the note: " + Note(Cut), Note(Cut).Contains("Longy's alias") && !Note(Cut).Contains("more") && Note(new List<string>()) == "" && Note(Cut.Append("Sixth's alias").ToList()).Contains("and 1 more"));
        AccountManager.ImportExportedAccounts("export.json", out Updated, out Cut, out _);
        Check("export: a second time changes and says nothing", Updated == 0 && Cut.Count == 0);

        Here();
        File.WriteAllText("export2.json", "[5,{\"username\":\"x\"},{\"UserID\":4242},{\"Username\":\"Dated\",\"UserID\":77,\"Alias\":\"2024-01-01T10:00:00\",\"SecurityToken\":\"COOKIE-D\"}]");
        Check("export: what can't be read is counted", AccountManager.ImportExportedAccounts("export2.json", out Updated, out Cut, out int Skipped) == 1 && Skipped == 3);
        Check("export: an alias like a date, and an account file's cookie", Get("Dated").Alias == "2024-01-01T10:00:00" && Get("Dated").SignInCookie == "COOKIE-D");
        bool Refused = false;
        try { AccountManager.ExportAccounts("accountdata.json", false, out _); } catch (IOException) { Refused = true; }
        Check("export: never over the app's own file", Refused);

        Here();
        Type Source = App("LegacyImport").GetNestedType("ImportedAccount", Any);
        object[] With = { Newtonsoft.Json.JsonConvert.DeserializeObject(Json, typeof(List<>).MakeGenericType(Source)), 0, 0, 0, null };
        Check("original: three added", (int)App("LegacyImport").GetMethod("Add", Any).Invoke(null, With) == 3);
        New("original");
        Check("original: one already here is left alone", Get("Empty").Alias == "");
        Check("original: each one cut is named", string.Join(", ", (List<string>)With[4]) == "Longy's alias, Longy's description, Emoji's alias");
        List();
    }

    /// <summary>Every text, tooltip and title that can be seen in there.</summary>
    private static IEnumerable<string> Seen(DependencyObject Of)
    {
        if (Of is TextBlock Text) yield return Text.Inlines.Count > 0 ? string.Concat(Text.Inlines.OfType<System.Windows.Documents.Run>().Select(Each => Each.Text)) : Text.Text;
        if (Of is TextBox Typed) yield return Typed.Text;
        if (Of is FrameworkElement { ToolTip: string Tip }) yield return Tip;
        if (Of is Window Whole) yield return Whole.Title;

        for (int i = 0; Of is Visual && i < VisualTreeHelper.GetChildrenCount(Of); i++)
            foreach (string Each in Seen(VisualTreeHelper.GetChild(Of, i))) yield return Each;
    }

    private static string[] Real() => Seen(Shell).Where(Each => Each?.Contains("_real", StringComparison.OrdinalIgnoreCase) == true).ToArray();

    private static object Open(AppPage Which) { Shell.Navigate(Which); Pump(250); return typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Shell); }

    private static void OnScreen(Application Ours)
    {
        Account Alpha = Make("Alpha_real", 1), Bravo = Make("Bravo_real", 2, "Farmer"), Gone = Make("Gone_real", 3);
        List(Alpha, Bravo, Gone);
        AccountManager.PickedAccounts = new List<Account> { Alpha };

        Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false, ShowActivated = false };
        typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true);
        Ours.MainWindow = Shell;
        Shell.Show();
        Pump(300);

        ControlledAccount Leader = new ControlledAccount(Alpha), Helper = new ControlledAccount(Bravo);
        lock (HiveServer.Accounts) { HiveServer.Accounts.Add(Leader); HiveServer.Accounts.Add(Helper); }
        typeof(ControlledAccount).GetProperty("LockedBy", Any).SetValue(Helper, "Alpha_real");
        HiveServer.Output.Add(new OutputLine("Alpha_real says hi"));
        HiveServer.Activity.Add("Alpha_real locked Bravo_real.");
        ((IList)typeof(HiveServer).Assembly.GetType("RBX_Alt_Manager.Hive.AppScripts", true).GetProperty("Output", Any)?.GetValue(null) ?? (IList)typeof(HiveServer).Assembly.GetType("RBX_Alt_Manager.Hive.AppScripts", true).GetField("Output", Any).GetValue(null)).Add("print Bravo_real");
        Logger.Info("Alpha_real was launched");
        Call("LiveLog", "Attach");
        Logger.Info("Gone_real was launched");

        AppPage[] All = { AppPage.Dashboard, AppPage.Accounts, AppPage.Servers, AppPage.Performance, AppPage.Control, AppPage.Logs };

        foreach (AppPage Each in All) Open(Each); // built, and seen, with the names showing
        TabControl Tabs = Part<TabControl>(Open(AppPage.Control), "Tabs");

        HiveElement Script(ControlKind Kind) => new HiveElement { Kind = Kind, Id = "E" + Kind, Text = "Farm with Alpha_real" };

        string[] ByTab(bool Select)
        {
            List<string> Found = new List<string>();
            Open(AppPage.Control);
            if (Select) { Part<ListView>(Open(AppPage.Control), "AccountsView").SelectedIndex = 0; Pump(50); }
            if (HiveServer.Elements.Count == 0) { HiveServer.Elements.Add(Script(ControlKind.Button)); HiveServer.Elements.Add(Script(ControlKind.Label)); Pump(50); }
            foreach (TabItem Tab in Tabs.Items) { Tabs.SelectedItem = Tab; Pump(120); Found.AddRange(Real()); }
            return Found.ToArray();
        }

        Check("the test can see names in Account Control", ByTab(true) is var Shown && Shown.Length >= 6 && Shown.Count(Each => Each.StartsWith("Farm with")) >= 2);
        Open(AppPage.Logs);
        Check("and on the Logs page", Real().Length > 0);

        AccountsPage Page = (AccountsPage)Open(AppPage.Accounts);
        Check("and on the Accounts page", Real().Length > 0);
        Part<CheckBox>(Page, "HideUsernamesBox").IsChecked = true;
        Press(Page, "HideUsernames_Click");
        AccountManager.RemoveAccounts(new[] { Gone });

        foreach (AppPage Each in All.Where(Each => Each != AppPage.Control))
        {
            Open(Each);
            Check($"{Each}: no username ({string.Join(" | ", Real())})", Real().Length == 0);
        }

        string[] Left = ByTab(true);
        Check($"Account Control: none on any tab ({string.Join(" | ", Left)})", Left.Length == 0);
        Check("but what they are called instead", Seen(Shell).Any(Each => Each == "Farmer"));

        // Finding
        Page = (AccountsPage)Open(AppPage.Accounts);
        ListView Rows = Part<ListView>(Page, "AccountsView");
        TextBox Search = Part<TextBox>(Page, "SearchBox");
        int Find(string Text) { Search.Text = Text; Pump(60); return Rows.Items.Count; }
        Check("a hidden username can't be found by typing it", Find("Alpha_real") == 0 && Find("Bravo_r") == 0);
        Check("what is shown can", Find("Farmer") == 1 && Find("Al**") == 1);
        Search.Text = "Bravo_r";
        Part<CheckBox>(Page, "HideUsernamesBox").IsChecked = false;
        Press(Page, "HideUsernames_Click"); Pump(60);
        Check("shown again: it can, also with the search typed before", Rows.Items.Count == 1);
        Search.Text = "";
        Part<CheckBox>(Page, "HideUsernamesBox").IsChecked = true;
        Press(Page, "HideUsernames_Click"); Pump(60);

        Asked.Clear();
        RBX_Alt_Manager.MessageBox.Show("ERROR: Alpha_real: Roblox said no");
        Check("a message: " + Asked.FirstOrDefault(), Asked.Single() == "ERROR: Al****: Roblox said no");
        Press(Page, "HideUsernames_Click");
    }

    private static SaveBar Bar => Ui.Descendants<SaveBar>(Shell).Single();
    private static string Says => Bar.IsVisible ? Part<TextBlock>(Bar, "What").Text : null;

    private static void Saving(string Picture)
    {
        AccountManager.State.HideUsernames = false;
        Pump(400);
        AccountManager.FlushAccounts();
        Check("no warning while all is saved: " + Says, Says == null);

        Account First = AccountManager.ListedAccounts[0];
        DateTime Before = File.GetLastWriteTimeUtc("AccountData.json");

        using (new FileStream("AccountData.json", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            First.Alias = "Changed";
            AccountManager.RequestSave(true); AccountManager.FlushAccounts(); Pump(100);
            Check("the accounts can't be saved: " + Says, Says == "Not saved: your accounts");
            Check("with the reason", Part<TextBlock>(Bar, "Why").Text.Split('\n')[0].Length > 10);
            if (Picture != null) { Pump(200); Save(Shell, Picture); }

            Press(Bar, "Retry_Click"); Pump(400);
            Check("tried again too early: still there", Says == "Not saved: your accounts");

            Press(Bar, "Hide_Click"); AccountManager.RequestSave(true); AccountManager.FlushAccounts(); Pump(100);
            Check("put away, it stays away for the same problem", Says == null);

            using (new FileStream("RAMSettings.ini", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                AccountManager.SaveSettings(); Pump(100); // threw before, into whatever was clicked
                Check("something new brings it back: " + Says, Says == "Not saved: your accounts, your settings");
            }

            Asked.Clear(); AnswerYes = false;
            Shell.ExitApp(); Pump(200);
            bool Stayed = Asked.Count == 1;
            Shell.Hide(); Asked.Clear();
            Shell.ExitApp(); Pump(300);
            Check("also when it was hidden next to the clock: it comes up", Stayed && Asked.Count == 1 && Shell.IsVisible && !IsClosed);
            Check("closing asks first, and No keeps it open: " + Asked.FirstOrDefault(), Asked.Count == 1 && Asked[0].StartsWith("Close without saving?") && Shell.IsVisible && !IsClosed);
        }

        Press(Bar, "Retry_Click"); Pump(1500, () => Says == null);
        Check("try again saves both and the warning goes: " + Says, Says == null && File.GetLastWriteTimeUtc("AccountData.json") > Before);
        Check("nothing is asked when all is saved", (bool)typeof(AccountManager).GetMethod("MayClose", Any).Invoke(null, null) && Asked.Count == 1);

        // The other files
        PerformanceStore Performance = new PerformanceStore();
        void One(string File, string Name, Action Change)
        {
            if (!System.IO.File.Exists(File)) Change();
            if (!System.IO.File.Exists(File)) { Check($"{File} is there to test with", false); return; }
            using (new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.None)) { Change(); Pump(100); Check($"{File}: {Says}", Says == "Not saved: " + Name); }
            Press(Bar, "Retry_Click"); Pump(1500, () => Says == null);
            Check($"{File}: saved after all", Says == null);
        }

        One("PerformanceSettings.json", "the performance settings", () => Performance.Save());
        One("AccountControlData.json", "the Account Control list", HiveServer.SaveList);
        FirstReaders();
        One("Widgets.json", "the dashboard", () => typeof(AccountManager).Assembly.GetTypes().Single(Each => Each.Name == "WidgetStore").GetMethod("Write", Any).Invoke(null, null));

        // A theme that could not be saved and is then deleted
        ThemeDefinition Mine = new ThemeDefinition { Name = "Mine" };
        Directory.CreateDirectory("Themes");
        ThemeStore.Save(Mine);
        string ThemeFile = Directory.GetFiles(".", "Mine.json", SearchOption.AllDirectories).Single();
        using (new FileStream(ThemeFile, FileMode.Open, FileAccess.Read, FileShare.None)) { ThemeStore.Save(Mine); Pump(100); Check("a theme: " + Says, Says == "Not saved: the theme \"Mine\""); }
        ThemeStore.Delete(Mine); Pump(100);
        Check("deleted: the warning goes, and it isn't written back", Says == null && !File.Exists(ThemeFile));

        // An account file that could not be read
        typeof(AccountManager).GetField("SavingBlocked", Any).SetValue(null, true);
        AccountManager.RequestSave(true); AccountManager.FlushAccounts(); Pump(100);
        Check("saving is off because the file couldn't be read: told, with nothing to try again", Says == "Not saved: your accounts" && Part<TextBlock>(Bar, "Why").Text.Contains("Restore a backup") && !Part<Button>(Bar, "RetryButton").IsVisible);
        Check("and closing doesn't ask", (bool)typeof(AccountManager).GetMethod("MayClose", Any).Invoke(null, null));
        Call2("AllowSaving"); AccountManager.RequestSave(true); AccountManager.FlushAccounts(); Pump(100);
        Check("a backup was restored: gone", Says == null);

        // Account Control's list while the accounts cannot be read: nobody is in the list, and nobody may be lost from the file
        FieldInfo Read = typeof(HiveServer).GetField("AccountsLoaded", Any);
        string[] InFile() => Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText("AccountControlData.json")).Select(Each => (string)Each["Username"]).ToArray();
        List<Account> Everyone = AccountManager.ListedAccounts;
        List<ControlledAccount> Under = HiveServer.Accounts.ToList();
        void Again() { HiveServer.Accounts.Clear(); Read.SetValue(null, false); HiveServer.EnsureLoaded(); }
        Account Uma = Make("Uma_real", 71), Vic = Make("Vic_real", 72);
        File.WriteAllText("AccountControlData.json", "[{\"Username\":\"Uma_real\",\"AutoExecute\":\"print(1)\",\"PlaceId\":5},{\"Username\":\"Vic_real\"}]");
        AccountManager.ListedAccounts = new List<Account>(); Again();
        int Nobody = HiveServer.Accounts.Count;
        AccountManager.ListedAccounts = new List<Account> { Vic };
        HiveServer.AddAccounts(new[] { Vic });
        Check("without the accounts nobody is under Account Control, and saving keeps them: " + string.Join(" ", InFile()), Nobody == 0 && InFile().OrderBy(Each => Each).SequenceEqual(new[] { "Uma_real", "Vic_real" }));
        AccountManager.ListedAccounts = new List<Account> { Uma, Vic }; Again();
        ControlledAccount Known = HiveServer.Find("Uma_real");
        Check("and once they are back so is what was set", HiveServer.Accounts.Count == 2 && Known?.AutoExecute == "print(1)" && Known.RelaunchPlace == 5);

        // Renamed on Roblox
        PropertyInfo Locked = typeof(ControlledAccount).GetProperty("LockedBy", Any);
        Locked.SetValue(Known, "Vic_real"); Uma.Username = "Uma_new";
        typeof(HiveServer).GetMethod("Relink", Any).Invoke(null, null);
        Check("a renamed account that is in use: its name stays, the file has the new one, and it is found by both", Known.Username == "Uma_real" && InFile().Contains("Uma_new") && HiveServer.Find("Uma_new") == Known && HiveServer.Find("Uma_real") == Known);
        Locked.SetValue(Known, null);
        typeof(HiveServer).GetMethod("Relink", Any).Invoke(null, null);
        Check("then it takes the new name", Known.Username == "Uma_new"); Again();
        Check("and keeps what was set after a start", HiveServer.Find("Uma_new")?.AutoExecute == "print(1)");

        // Read while the accounts could not be, added again and then removed: that is what counts
        AccountManager.ListedAccounts = new List<Account>(); Again();
        AccountManager.ListedAccounts = new List<Account> { Uma, Vic };
        HiveServer.AddAccounts(new[] { Uma }); HiveServer.RemoveAccounts(new[] { HiveServer.Find("Uma_new") });
        Check("removed by the user: it does not come back: " + string.Join(" ", InFile()), InFile().SequenceEqual(new[] { "Vic_real" }));
        AccountManager.ListedAccounts = Everyone; HiveServer.Accounts.Clear(); HiveServer.Accounts.AddRange(Under); HiveServer.SaveList();

        // Old copies of the account file: asked about once, after a good start
        FieldInfo Now = typeof(AccountManager).GetField("KeptCopyNow", Any), Blocked = typeof(AccountManager).GetField("SavingBlocked", Any);
        string[] Copies = { "AccountData.json.password-locked", "AccountData.json.bak", "AccountData.json.old" };
        string[] Offer(bool Yes) { Asked.Clear(); AnswerYes = Yes; Now.SetValue(null, false); Call2("OfferToDeleteOldCopies"); return Asked.ToArray(); } // as at the next start
        int There() => Copies.Count(File.Exists);

        Check("no old copies: nothing asked", Offer(true).Length == 0);
        foreach (string Each in Copies) File.WriteAllText(Each, "old " + Each);
        File.WriteAllText("AccountData.json.backup", "backup");
        Asked.Clear(); Now.SetValue(null, true); Call2("OfferToDeleteOldCopies");
        Check("not in the session that made one", Asked.Count == 0);
        Blocked.SetValue(null, true);
        Check("not while the accounts could not be read", Offer(true).Length == 0 && There() == 3);
        Blocked.SetValue(null, false);
        List<Account> Kept = AccountManager.ListedAccounts; AccountManager.ListedAccounts = new List<Account>();
        Check("not with an empty list", Offer(true).Length == 0 && There() == 3);
        AccountManager.ListedAccounts = Kept;
        string[] First2 = Offer(false);
        Check("asked, naming all three; kept: " + First2.FirstOrDefault(), First2.Length == 1 && Copies.All(First2[0].Contains) && There() == 3);
        Check("only once", Offer(true).Length == 0 && There() == 3);
        File.WriteAllText(Copies[1], "another one");
        FieldInfo Shut = Main_.GetField("Closed", Any); Shut.SetValue(null, true);
        Offer(false); Shut.SetValue(null, false);
        File.SetAttributes(Copies[0], FileAttributes.ReadOnly); // the locked file may have been
        using (new FileStream(Copies[2], FileMode.Open, FileAccess.Read, FileShare.None))
            Check("another copy: asked again, also when the app closed before an answer; one in use is told", Offer(true) is var Two && Two.Length == 2 && Two[1].Contains(Copies[2]) && There() == 1);
        Check("and offered again", Offer(true).Length == 1 && There() == 0);
        Check("the account file and its backup stay", File.Exists("AccountData.json") && File.ReadAllText("AccountData.json.backup") == "backup");

        MessageDialog Safe = new MessageDialog("t", "c", "h", MessageBoxButtons.YesNo, MessageBoxIcon.None, false, "Delete them", "Keep them", true);
        Button[] Both = Part<Panel>(Safe, "ButtonRow").Children.OfType<Button>().ToArray();
        Check("Enter and Escape both keep them", !Both[0].IsDefault && !Both[0].IsCancel && Both[1].IsDefault && Both[1].IsCancel);
        Safe.Close();

        // Windows signs out: does WPF end the app by itself, also if another program then stops the sign-out?
        bool Ended = false;
        Application.Current.Exit += (s, e) => Ended = true;
        MethodInfo Query = typeof(Application).GetMethods(Any).Single(Each => Each.Name == "WmQueryEndSession");
        Query.Invoke(Application.Current, Query.GetParameters().Select(Each => (object)IntPtr.Zero).ToArray());
        try { Pump(500, () => Ended); } catch (InvalidOperationException) { } // no more frames once it has ended
        Check("signing out ends the app", Ended);
    }

    #region What scripts store, when another program is in the way

    private sealed class Store
    {
        private readonly object It;
        private readonly Type Kind = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Hive.HiveStore");

        public Store(string File, int MaxKeys = 100)
        {
            It = Kind.GetConstructors(Any)[0].Invoke(new object[] { Path.GetFullPath(File), "a test's values", MaxKeys, 1024L * 1024 });
            Kind.GetMethod("Load", Any).Invoke(It, null);
        }

        /// <summary>Returns whether it was written down.</summary>
        public bool Set(string Key, string Json)
        {
            object[] Args = { Key, Json, "me", null, null, null, null };

            Check($"{Key} can be set", Kind.GetMethod("Set", Any).Invoke(It, Args) == null);
            return (bool)Args[6];
        }

        public void Save() => Kind.GetMethod("Save", Any).Invoke(It, null);

        public string All => string.Join(" ", ((IEnumerable)Kind.GetMethod("List", Any).Invoke(It, new object[] { null })).Cast<object>().Select(Each =>
        {
            object Entry = Each.GetType().GetProperty("Value").GetValue(Each);
            return $"{Each.GetType().GetProperty("Key").GetValue(Each)}={Entry.GetType().GetField("Json").GetValue(Entry)}";
        }).OrderBy(Each => Each, StringComparer.Ordinal));
    }

    private static FileStream Hold(string File) => new FileStream(File, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static string Line(string Key, string Json, int Version) => Json == null ? $"{{\"Key\":\"{Key}\"}}\n" : $"{{\"Key\":\"{Key}\",\"Json\":\"{Json}\",\"Version\":{Version}}}\n";

    // Each store that is made again on the same file is the app starting again after it was ended without a goodbye
    private static void Stores()
    {
        // The file with all values is in use for a moment at the start
        Store One = new Store("a.json");
        One.Set("gold", "5");
        One.Save();
        using (FileStream Held = Hold("a.json")) { System.Threading.Tasks.Task.Delay(700).ContinueWith(_ => Held.Dispose()); One = new Store("a.json"); }
        Check("a file that is in use for a moment is read once it is free", One.All == "gold=5");

        // ... and for longer: it is not written over
        using (FileStream Held = Hold("a.json"))
        {
            One = new Store("a.json");
            Check("one that stays in use gives no values", One.All == "");
            Check("a new value is written down all the same", One.Set("wood", "1"));
            One.Save();
        }
        Check("while it is in use nothing takes its place", File.ReadAllText("a.json").Contains("gold"));
        One.Save();
        Check("afterwards it is put aside, with everything in it", Directory.GetFiles(".", "a.json.unread-*").Any(Each => File.ReadAllText(Each).Contains("gold")) && !File.ReadAllText("a.json").Contains("gold"));
        Check("and what was new is saved", new Store("a.json").All == "wood=1");

        // Changes that cannot be read at the start
        File.WriteAllText("b.json", "[]");
        File.WriteAllText("b.json.changes-1", Line("gold", "1", 1));
        File.WriteAllText("b.json.changes-2", Line("gold", "2", 2) + Line("iron", "2", 3));
        File.WriteAllText("b.json.changes-3", Line("wood", "3", 4));
        using (FileStream Held = Hold("b.json.changes-2")) One = new Store("b.json");
        Check("changes that cannot be read do not take the others along", One.All == "gold=1 wood=3");
        One.Save();
        Check("they are never thrown away unread", File.Exists("b.json.changes-2.unread") && File.ReadAllText("b.json.changes-2.unread").Contains("iron"));
        Check("nor read as if they were new", new Store("b.json").All == "gold=1 wood=3");

        // Changes that cannot be deleted after a save: an old one must not come back over what is newer
        One = new Store("c.json");
        One.Set("gold", "1");
        One.Set("gone", "1");
        FileStream Reader = new FileStream("c.json.changes-1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        One.Save();
        One.Set("gold", "2");
        One.Set("gone", null);
        One.Save();
        Reader.Dispose();
        Check("an old change does not come back over a newer one", new Store("c.json").All == "gold=2");
        One = new Store("c.json");
        One.Set("gold", "3");
        One.Save();
        Check("what could not be deleted is deleted next time", Directory.GetFiles(".", "c.json.changes-*").Length == 0);

        // Ended after the file was written and before its changes were deleted, with no room left
        File.WriteAllText("d.json", "[{\"Key\":\"X\",\"Json\":\"1\",\"Version\":5},{\"Key\":\"Q\",\"Json\":\"1\",\"Version\":6}]");
        File.WriteAllText("d.json.changes-1", Line("X", null, 0) + Line("P", null, 0) + Line("W", "1", 4) + Line("X", "1", 5) + Line("W", null, 0) + Line("Q", "1", 6));
        Check("nothing is dropped on the way for want of room", new Store("d.json", 2).All == "Q=1 X=1");

        // The disk refuses
        One = new Store("e.json");
        Directory.CreateDirectory("e.json.changes-1");
        Check("a change that cannot be written is said to be so", !One.Set("gold", "1"));
        Directory.Delete("e.json.changes-1");
        One.Save();
        Check("a removal is written down as well", One.Set("gold", null) && new Store("e.json").All == "");
        One.Set("gold", "2");
        Directory.CreateDirectory("e.json.new");
        One.Save();
        One.Set("gold", "3");
        One.Save();
        Check("while the whole file cannot be written, every change stays beside it", new Store("e.json").All == "gold=3");
        Directory.Delete("e.json.new");
    }

    #endregion

    private static void Call2(string Name) => typeof(AccountManager).GetMethod(Name, Any).Invoke(null, null);

    private static void Save(FrameworkElement Of, string File)
    {
        RenderTargetBitmap Drawn = new RenderTargetBitmap((int)Of.ActualWidth, (int)Of.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        Drawn.Render(Of);
        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(Drawn));
        using FileStream To = System.IO.File.Create(File);
        Png.Save(To);
    }
}
