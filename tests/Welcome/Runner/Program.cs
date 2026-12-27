using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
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
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for the welcome. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();
    private static readonly List<string> Boxes = new List<string>(); // every message box that came up; each is closed
    private static MainWindow Shell;
    private static string Pictures;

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

        return Run(Args.Length > 1 ? Path.GetFullPath(Args[1]) : null); // the fields need the app's log4net, so none is touched before this
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string PicturesTo)
    {
        Pictures = PicturesTo;
        string Work = Path.Combine(Path.GetTempPath(), "RAMWelcomeTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        try
        {
            WhoSeesIt();

            File.Delete("RAMSettings.ini");
            AccountManager.LoadSettings(); // as at the very first start
            AccountManager.General.Set("ShowPresence", "false");
            AccountManager.General.Set("DisableImages", "true");
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            CloseBoxes();
            typeof(AccountManager).GetField("ApisClient", Any).SetValue(null, new RestSharp.RestClient("http://127.0.0.1:9/")); // answers nothing

            Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false };
            typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
            Ours.MainWindow = Shell;
            Shell.Show();
            Settle();

            // As the app runs its own code: what waits for something comes back to the window's thread
            foreach (Action Each in new Action[] { FirstLook, Skipping, AllSteps, Undoing, SigningIn, Several, OtherWays, () => Transfer(Work), Popular, Sizes }) Dispatcher.CurrentDispatcher.Invoke(Each);

            // GitHub's PCs have no graphics card for the PC check to look at
            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.Contains("Failed to look up") && !Each.RenderedMessage.StartsWith("PC check: could not look at ")).Select(Each => Each.RenderedMessage).ToArray();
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

    // ---- What is checked ----

    private static void WhoSeesIt()
    {
        bool After(string Ini, int Accounts = 0)
        {
            File.Delete("RAMSettings.ini");
            if (Ini != null) File.WriteAllText("RAMSettings.ini", Ini);
            AccountManager.LoadSettings();
            AccountManager.ListedAccounts = Enumerable.Range(1, Accounts).Select(Id => Made("Old" + Id, Id)).ToList();
            Call("AccountsLoaded");
            bool Shown = Step != "None";
            AccountManager.ListedAccounts = new List<Account>();
            return Shown;
        }

        Check("a new install gets the welcome", After(null));
        Check("somebody who already used the app does not", !After("[General]\r\nShowPresence=false\r\n"));
        Check("also not without any account", !After("[General]\r\nImportOffered=true\r\n"));
        Check("a first start with accounts brought along does not", !After(null, 2));
        Check("halfway through, it goes on at the next start", After("[General]\r\nShowWelcome=true\r\n", 1));
        Check("once over it stays away", !After("[General]\r\nShowWelcome=false\r\n"));

        string Merged = (string)typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.Backups", true).GetMethod("MergeSettings", Any).Invoke(null, new object[] { System.Text.Encoding.UTF8.GetBytes("[General]\r\nShowWelcome=true\r\nTheme=Light\r\n") });
        Check("a backup made halfway through does not bring it back", Merged.Contains("ShowWelcome=false") && !Merged.Contains("ShowWelcome=true") && Merged.Contains("Theme=Light"));
    }

    private static void FirstLook()
    {
        Check("the welcome is in place of the page", Whole && !Everyday.IsVisible);
        Check("the welcome knows that it is on screen", (bool)Own("WelcomePage").GetType().GetProperty("OnScreen", Any).GetValue(null));
        Check("nothing is pointed at", Ring == null);
        Check("no transfer is offered while no original was found", !In<Border>("WelcomePage", "TransferOffer").IsVisible);

        // The sign-in window can't be opened here: the button only has to lead to the same thing as the page's own
        Button Add = In<Button>("WelcomePage", "AddButton");
        Part("AddButton").IsEnabled = false; Settle();
        Check("its Add account is off while a sign-in window is being opened", !Add.IsEnabled);
        Part("AddButton").IsEnabled = true; Settle();
        Check("and on again after", Add.IsEnabled);

        Press(In<Button>("WelcomePage", "MoreButton")); Settle();
        ContextMenu Menu = Part("AddMenuButton").ContextMenu;
        Check("the other ways to add open under its button", Menu.IsOpen && ReferenceEquals(Menu.PlacementTarget, In<Button>("WelcomePage", "MoreButton")) && Menu.Items.OfType<MenuItem>().Any(Each => ((string)Each.Header).Contains("original")));
        Menu.IsOpen = false; Settle();

        Picture("1-welcome");
    }

    private static void Skipping()
    {
        Press(In<Button>("WelcomePage", "SkipButton")); Settle();
        Check("skipping shows the page", !Whole && Everyday.IsVisible && Step == "None" && !StepsShown && Ring == null);
        Check("nothing of the welcome is kept", Own("WelcomePage") == null && Own("WelcomeSteps") == null);
        Check("and it listens to nothing any more: " + Listening(), Listening() == "");
        Check("and is remembered", File.ReadAllText("RAMSettings.ini").Contains("ShowWelcome=false"));
        Check("with the words an empty list always had", ((TextBlock)Part("EmptyTitle")).Text == "No accounts yet" && Part("EmptyState").IsVisible);

        Fill(Made("Later", 9)); Settle();
        Check("an account added later starts nothing", Step == "None" && !StepsShown && AccountManager.PickedAccounts.Count == 0);

        Fresh(false);
        Check("for somebody who is not new nothing of it is made", Own("WelcomePage") == null && Own("WelcomeSteps") == null && Everyday.IsVisible && Listening() == "");
    }

    /// <summary>What still calls the welcome's part of the Accounts page.</summary>
    private static string Listening()
    {
        IEnumerable<Delegate> To(Type Of, string Name, object From = null) => ((Delegate)Of.GetField(Name, Any).GetValue(From))?.GetInvocationList() ?? Array.Empty<Delegate>();

        return string.Join(", ", To(Logic, "Changed").Concat(To(typeof(AccountManager), "UndoChanged")).Concat(To(typeof(LaunchProgress), "PropertyChanged", AccountManager.Progress)).Where(Each => Each.Target is AccountsPage).Select(Each => Each.Method.Name));
    }

    private static void AllSteps()
    {
        Fresh();
        Check("fresh again", Whole);

        Fill(Made("Sunny", 1)); Settle();
        Check("with an account the page is there, with the steps beside it", !Whole && Everyday.IsVisible && StepsShown && Step == "ChooseGame");
        Check("the account is selected already", AccountManager.PickedAccounts.Count == 1);
        Check("the first step is ticked off, the second is explained", Ticked("AddBadge") && !Ticked("GameBadge") && In<StackPanel>("WelcomeSteps", "GameHint").IsVisible && !In<TextBlock>("WelcomeSteps", "JoinHint").IsVisible);
        Check("the game box is pointed at", Around("PlaceBox"));
        Picture("2-choose-a-game");

        ((RadioButton)Part("FavoritesTab")).IsChecked = true; Settle();
        Check("no line is left behind when the box is not on screen", Ring is not { IsVisible: true });
        ((RadioButton)Part("LaunchTab")).IsChecked = true; Settle();
        Check("and it is back with the box", Around("PlaceBox") && Ring.IsVisible);

        AccountManager.State.PlaceId = "1"; Pump(150); // on purpose shorter than the wait
        Check("typing is waited for", !Ticked("GameBadge"));
        AccountManager.State.PlaceId = "1818"; Settle();
        Check("with a game it is time to join", Step == "Join" && Ticked("GameBadge") && Around("JoinButton"));
        Check("and it says that the account is selected", In<TextBlock>("WelcomeSteps", "JoinHint").Text.StartsWith("Your account is selected"));
        Picture("3-press-join");

        ListView List = (ListView)Part("AccountsView");
        List.SelectedItems.Clear(); Settle();
        Check("nothing selected: the list is pointed at", Around("AccountsView") && In<TextBlock>("WelcomeSteps", "JoinHint").Text.StartsWith("Click an account") && List.SelectedItems.Count == 0);

        Shell.Navigate(AppPage.Performance); Settle();
        Check("nothing is left on another page", Ring == null);
        Shell.Navigate(AppPage.Accounts); Settle();
        Check("back on the page it goes on", Step == "Join" && Around("AccountsView"));

        List.SelectedIndex = 0; Settle();
        object Launch = new object();
        void Progress(string Name, params object[] With) => typeof(LaunchProgress).GetMethod(Name, Any).Invoke(AccountManager.Progress, With);
        Thread Begins = new Thread(() => Progress("Begin", Launch, "Launching Sunny", 1, null)); Begins.Start(); Begins.Join(); Settle();
        Check("while Roblox is starting it says so, and nothing asks for another press", In<TextBlock>("WelcomeSteps", "JoinTitle").Text == "Starting Roblox" && Ring == null && Step == "Join");
        Progress("End", Launch, "Cancelled", "", "", false, null); Settle();
        Check("not started after all: Join is pointed at again", In<TextBlock>("WelcomeSteps", "JoinTitle").Text == "Press Join" && Around("JoinButton"));
        AccountManager.Progress.Dismiss(); Settle();

        Thread Other = new Thread(() => Call("RobloxStarted")); Other.Start(); Other.Join(); Settle(); // launches run on other threads
        Check("a launch ends it with the last words", Step == "Done" && In<StackPanel>("WelcomeSteps", "DonePanel").IsVisible && !In<StackPanel>("WelcomeSteps", "StepsPanel").IsVisible && Ring == null);
        Check("which will not be there at the next start", File.ReadAllText("RAMSettings.ini").Contains("ShowWelcome=false"));
        Picture("4-all-set");

        Call("RobloxStarted"); Settle();
        Press(In<Button>("WelcomeSteps", "DoneButton")); Settle();
        Check("Done puts it away", Step == "None" && !StepsShown);
        Call("RobloxStarted"); Settle();
        Check("and the next launch does not bring it back", Step == "None" && !StepsShown);
    }

    private static void Undoing()
    {
        Fresh();
        Account Only = Made("Oops", 3);
        Fill(Only); Settle();

        AccountManager.RemoveAccounts(new List<Account> { Only }); Settle();
        Check("removing the only account leaves the page, where it can be undone", !Whole && Part("Undo").IsVisible && Around("AddButton") && !Ticked("AddBadge"));

        AccountManager.UndoRemove(); Settle();
        Check("undone: on to the game", !Whole && Step == "ChooseGame" && Ticked("AddBadge") && AccountManager.ListedAccounts.Count == 1);

        AccountManager.RemoveAccounts(new List<Account> { Only }); Settle();
        typeof(AccountManager).GetMethod("ForgetRemoved", Any).Invoke(null, null); Settle();
        Check("not undone: the welcome is back", Whole);
    }

    private static void SigningIn()
    {
        Fresh();
        Account A = Made("NoCookieA", 11), B = Made("NoCookieB", 12);
        A.SignInCookie = B.SignInCookie = null;
        Fill(A, B); Settle();
        Check("only accounts that are not signed in: that comes first", Step == "SignIn" && Around("SignInBanner") && In<TextBlock>("WelcomeSteps", "AddTitle").Text == "Sign in" && !Ticked("AddBadge"));
        Picture("5-sign-in");

        A.SignInCookie = "made-up"; AccountManager.RaiseAccountsChanged(); Settle();
        Check("one of them signed in is enough to go on", Step == "ChooseGame" && Ticked("AddBadge"));

        AccountManager.State.PlaceId = "1818"; Settle();
        ListView List = (ListView)Part("AccountsView");
        List.SelectedItem = B; Settle();
        Check("with the other one selected, signing in is what it says and points at", In<TextBlock>("WelcomeSteps", "JoinHint").Text.Contains("not signed in") && Around("SignInBanner"));
        List.SelectedItem = A; Settle();
        Check("and Join again with the one that is", In<TextBlock>("WelcomeSteps", "JoinHint").Text.StartsWith("Your account is selected") && Around("JoinButton"));
    }

    private static void Several()
    {
        Fresh();
        Fill(Enumerable.Range(20, 5).Select(Id => Made("Farm" + Id, Id)).ToArray()); Settle();
        Check("of several accounts none is chosen for the user", AccountManager.PickedAccounts.Count == 0 && Step == "ChooseGame");

        AccountManager.State.PlaceId = "1818"; Settle();
        ListView List = (ListView)Part("AccountsView");
        List.SelectAll(); Settle();
        Check("with several selected the button says Launch, and so do the steps", ((Button)Part("JoinButton")).Content.ToString().StartsWith("Launch 5") && In<TextBlock>("WelcomeSteps", "JoinTitle").Text == "Press Launch" && Around("JoinButton"));

        ((TextBox)Part("SearchBox")).Text = "nobody"; Settle();
        Check("a search without a match does not bring the welcome", !Whole && Everyday.IsVisible);
        List.SelectedItems.Clear(); Settle();
        ((TextBox)Part("SearchBox")).Text = "Farm21"; Settle();
        Check("a search that leaves one account does not select it", List.Items.Count == 1 && AccountManager.PickedAccounts.Count == 0);
        ((TextBox)Part("SearchBox")).Text = ""; Settle();

        Fresh();
        Account Stays = Made("Stays", 27), Goes = Made("Goes", 28);
        Fill(Stays, Goes); Settle();
        AccountManager.RemoveAccounts(new List<Account> { Goes }); Settle();
        Check("nor is the one that is left after removing the other", AccountManager.ListedAccounts.Count == 1 && AccountManager.PickedAccounts.Count == 0);
        AccountManager.UndoRemove(); Settle();
    }

    private static void OtherWays()
    {
        Fresh();
        AccountManager.State.PlaceId = "1818"; Settle();
        Check("a game chosen first still needs an account", Whole);
        Fill(Made("Second", 31)); Settle();
        Check("and then only Join is left", Step == "Join" && Around("JoinButton") && AccountManager.PickedAccounts.Count == 1);
        Press(In<Button>("WelcomeSteps", "SkipButton")); Settle();
        Check("the steps can be skipped halfway", Step == "None" && !StepsShown && Ring == null && File.ReadAllText("RAMSettings.ini").Contains("ShowWelcome=false"));
    }

    private static void Transfer(string Work)
    {
        string Theirs = Path.Combine(Work, "original");
        Directory.CreateDirectory(Theirs);
        File.WriteAllText(Path.Combine(Theirs, "AccountData.json"), "[{\"Username\":\"Moved_one\",\"UserID\":501,\"SecurityToken\":\"made-up-1\",\"Alias\":\"One\"},{\"Username\":\"Moved_two\",\"UserID\":502,\"SecurityToken\":\"made-up-2\"}]");

        Fresh();
        Boxes.Clear();
        Check("an original that was found is offered in the welcome", (bool)Call("Offer", Theirs));
        Settle();
        Check("with a button, without a question in front of it", In<Border>("WelcomePage", "TransferOffer").IsVisible && Boxes.Count == 0);
        Check("closed without an answer, it is offered again at the next start", File.ReadAllText("RAMSettings.ini").Contains("ImportOffered=false"));
        Picture("6-transfer");

        Press(In<Button>("WelcomePage", "TransferButton"));
        Pump(5000, () => AccountManager.ListedAccounts.Count == 2 && Boxes.Count > 0); Settle();
        Check("one press transfers them; only the result is told: " + string.Join(" | ", Boxes), AccountManager.ListedAccounts.Count == 2 && AccountManager.ListedAccounts.All(Each => !Each.NeedsLogin) && Boxes.Count == 1);
        Check("and it goes on with the game", !Whole && Step == "ChooseGame");
        Check("theirs is as it was", File.ReadAllText(Path.Combine(Theirs, "AccountData.json")).Contains("Moved_two") && Directory.GetFiles(Theirs).Length == 1);

        Check("with an account it is not offered there any more", !(bool)Call("Offer", Theirs));
        Fresh();
        Shell.Navigate(AppPage.Performance); Settle();
        Check("nor from another page: then the question comes, as before", !(bool)Call("Offer", Theirs));
        Shell.Navigate(AppPage.Accounts); Settle();
        Press(In<Button>("WelcomePage", "SkipButton")); Settle();
        Check("nor after it was skipped, also not at the next start", !(bool)Call("Offer", Theirs) && File.ReadAllText("RAMSettings.ini").Contains("ImportOffered=true"));
    }

    private static void Popular()
    {
        Fresh();
        Fill(Made("Player", 41)); Settle();
        ((RadioButton)Part("FavoritesTab")).IsChecked = true; Settle();
        Press(In<Button>("WelcomeSteps", "PopularButton")); Settle();
        ServersPage Servers = Shell.OpenPageOf<ServersPage>();
        Check("popular games open on the Servers page", Servers != null && ((TabItem)Servers.FindName("TabGames")).IsSelected);

        System.Collections.IList Games = (System.Collections.IList)typeof(ServersPage).GetField("Games", Any).GetValue(Servers);
        object Tile = Activator.CreateInstance(typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.UI.ThumbTile"), true);
        Tile.GetType().GetProperty("TargetId").SetValue(Tile, 920587237L); Tile.GetType().GetProperty("Name").SetValue(Tile, "Made-up game");
        ListView Tiles = (ListView)Servers.FindName("GamesTiles");
        void ClickIt()
        {
            Games.Clear(); Games.Add(Tile); Settle();
            UIElement Row = (UIElement)Tiles.ItemContainerGenerator.ContainerFromIndex(0);
            Row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent });
            Settle();
        }

        ClickIt();
        Check("the second half of a double click lands on nothing", !Page.IsHitTestVisible);
        Pump(3000, () => Page.IsHitTestVisible);
        Check("the page can be clicked right after", Page.IsHitTestVisible);
        Check($"a click on a game comes back with it, ready to join (place {AccountManager.State.PlaceId}, {Step}, {typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Shell).GetType().Name}, around {(Ring?.AdornedElement as FrameworkElement)?.Name})", Shell.OpenPageOf<AccountsPage>() != null && AccountManager.State.PlaceId == "920587237" && Step == "Join" && Around("JoinButton"));

        Shell.Navigate(AppPage.Servers); Settle();
        ClickIt();
        Check("without having been sent there a click stays on that page, as always", Shell.OpenPageOf<ServersPage>() != null);
        Shell.Navigate(AppPage.Accounts); Settle();
    }

    private static void Sizes()
    {
        Shell.Width = 900; Shell.Height = 540;
        Fresh();
        ScrollViewer Around_ = Below<ScrollViewer>(Own("WelcomePage")).First();
        Button Add = In<Button>("WelcomePage", "AddButton");
        Point At = Add.TranslatePoint(new Point(0, 0), Around_);
        Check($"in the smallest window Add account can be seen without scrolling ({At.Y:0} of {Around_.ViewportHeight:0})", At.Y >= 0 && At.Y + Add.ActualHeight <= Around_.ViewportHeight);
        Picture("7-small-welcome");

        Fill(Made("Tiny", 51)); AccountManager.State.PlaceId = "1818"; Settle();
        Button Join = (Button)Part("JoinButton");
        ScrollViewer Column = Above<ScrollViewer>(Join);
        Point Where = Join.TranslatePoint(new Point(0, 0), Column);
        Check($"and so can Join when it is its turn ({Where.Y:0} of {Column.ViewportHeight:0})", Where.Y >= 0 && Where.Y + Join.ActualHeight <= Column.ViewportHeight);
        Picture("8-small-join");
        Shell.Width = 1160; Shell.Height = 760;

        if (Pictures == null) return;

        AppTheme.Set("Light"); Settle();
        Fresh(); Picture("9-light-welcome");
        Fill(Made("Daylight", 61)); Settle(); Picture("10-light-game");
    }

    // ---- Helpers ----

    private static readonly Type Logic = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.Welcome", true);

    private static object Call(string Name, params object[] With) => Logic.GetMethod(Name, Any).Invoke(null, With);
    private static string Step => Logic.GetProperty("Step", Any).GetValue(null).ToString();

    private static AccountsPage Page => ((Dictionary<AppPage, UserControl>)typeof(MainWindow).GetField("Pages", Any).GetValue(Shell)).TryGetValue(AppPage.Accounts, out UserControl Made) ? (AccountsPage)Made : null;
    private static T OpenPageOf<T>(this MainWindow Window) where T : class => typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Window) as T;
    private static FrameworkElement Part(string Name) => (FrameworkElement)Page.FindName(Name);
    /// <summary>The welcome's own parts, which are only there while there is one.</summary>
    private static UserControl Own(string Control) => (UserControl)typeof(AccountsPage).GetField(Control, Any).GetValue(Page);
    private static T In<T>(string Control, string Name) where T : FrameworkElement => (T)Own(Control).FindName(Name);
    private static bool StepsShown => Own("WelcomeSteps")?.IsVisible == true;
    private static FrameworkElement Everyday => Part("Everyday");
    private static bool Whole => Own("WelcomePage")?.IsVisible == true;
    private static bool Ticked(string Badge) => ((UIElement)In<UserControl>("WelcomeSteps", Badge).FindName("Tick")).Visibility == Visibility.Visible;

    /// <summary>The line that is really drawn somewhere on the page, not what the page believes; more than one would be a leftover.</summary>
    private static Adorner Ring
    {
        get
        {
            List<Adorner> All = Below<Adorner>(Shell).Where(Each => Each.GetType().Name == "GuideRing").ToList();
            if (All.Count > 1) Check("never two lines at once", false);
            return All.FirstOrDefault();
        }
    }

    private static bool Around(string Name) => ReferenceEquals(Ring?.AdornedElement, Part(Name));

    private static Account Made(string Name, long Id) => new Account { Username = Name, RobloxId = Id, Alias = "", Group = "Default", Description = "", SignInCookie = "made-up" };

    private static void Fill(params Account[] All)
    {
        AccountManager.ListedAccounts = All.ToList();
        AccountManager.RaiseAccountsChanged();
    }

    /// <summary>As at the very first start.</summary>
    private static void Fresh(bool New = true)
    {
        typeof(AccountManager).GetMethod("ForgetRemoved", Any).Invoke(null, null);
        Logic.GetField("Launched", Any).SetValue(null, false);
        AccountManager.General.Set("ShowWelcome", New ? "true" : "false");
        AccountManager.SaveSettings();
        AccountManager.State.PlaceId = AccountManager.State.JobId = "";
        AccountManager.PickedAccounts = new List<Account>();
        AccountManager.PickedAccount = null;
        AccountManager.ListedAccounts = new List<Account>();

        AppPage Else = Shell.OpenPageOf<ServersPage>() != null ? AppPage.Performance : AppPage.Servers;
        Shell.Navigate(Else); Settle();
        ((System.Collections.IDictionary)typeof(MainWindow).GetField("Pages", Any).GetValue(Shell)).Remove(AppPage.Accounts);
        Shell.Navigate(AppPage.Accounts); Settle();
    }

    private static void Press(Button One) => One.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, One));

    private static IEnumerable<T> Below<T>(DependencyObject From) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(From); i++)
        {
            DependencyObject Each = VisualTreeHelper.GetChild(From, i);
            if (Each is T Found) yield return Found;
            foreach (T Deeper in Below<T>(Each)) yield return Deeper;
        }
    }

    private static T Above<T>(DependencyObject From) where T : DependencyObject
    {
        while (From != null && From is not T) From = VisualTreeHelper.GetParent(From);
        return (T)From;
    }

    private static void Picture(string Name)
    {
        if (Pictures == null) return;

        Pump(4000, () => Ring?.HasAnimatedProperties != true); // the line has stopped blinking
        Directory.CreateDirectory(Pictures);
        FrameworkElement Content = (FrameworkElement)VisualTreeHelper.GetChild(Shell, 0);
        RenderTargetBitmap Image = new RenderTargetBitmap((int)(Content.ActualWidth * 1.5), (int)(Content.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        DrawingVisual Behind = new DrawingVisual();
        using (DrawingContext Draw = Behind.RenderOpen()) Draw.DrawRectangle(Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.Black, null, new Rect(0, 0, Content.ActualWidth, Content.ActualHeight));
        Image.Render(Behind);
        Image.Render(Content);
        PngBitmapEncoder Encoder = new PngBitmapEncoder();
        Encoder.Frames.Add(BitmapFrame.Create(Image));
        using FileStream To = File.Create(Path.Combine(Pictures, Name + ".png"));
        Encoder.Save(To);
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static void Pump(int Ms, Func<bool> Until = null)
    {
        Stopwatch Time = Stopwatch.StartNew();

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true)
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }
    }

    /// <summary>Until the page has caught up: what was queued has run, and typing is no longer waited for.</summary>
    private static void Settle()
    {
        DispatcherTimer Typing = Page == null ? null : (DispatcherTimer)typeof(AccountsPage).GetField("WelcomeSettle", Any).GetValue(Page);

        Pump(80);
        Pump(3000, () => Typing?.IsEnabled != true);
        Pump(60);
    }

    private static void CloseBoxes()
    {
        DispatcherTimer Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            foreach (MessageDialog Box in Application.Current.Windows.OfType<MessageDialog>().ToList())
            {
                Boxes.Add(Box.Title + ": " + typeof(MessageDialog).GetField("PlainText", Any).GetValue(Box));
                Box.Close();
            }
        };
        Timer.Start();
    }
}
