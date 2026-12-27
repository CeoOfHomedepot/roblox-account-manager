using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI.Theming;
using RBX_Alt_Manager.UI.Widgets;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace RBX_Alt_Manager.UI
{
    public enum AppPage { Dashboard, Accounts, Servers, Performance, Control, Settings, Logs }

    /// <summary>
    /// The app's one window: a sidebar and the page it selects.
    /// A page is only built the first time it is opened, so start-up pays for the Accounts page alone.
    /// </summary>
    public partial class MainWindow : Window
    {
        public static MainWindow Instance { get; private set; }

        private readonly Dictionary<AppPage, UserControl> Pages = new Dictionary<AppPage, UserControl>();
        private readonly Dictionary<AppPage, RadioButton> NavItems;

        static MainWindow() => Ui.ReturnToOwners();

        public MainWindow()
        {
            Instance = this;

            InitializeComponent();

            ThemeEngine.Attach(this); // every window is themed as it loads; doing the main one here as well means it never shows unthemed

            Icon = Ui.AppIcon;
            Logo.Source = Ui.AppIcon;

            new WidgetZone(SidebarWidgets, true); // keeps the sidebar's widgets in step with the user's layout from here on

            NavItems = new Dictionary<AppPage, RadioButton>
            {
                { AppPage.Dashboard, NavDashboard },
                { AppPage.Accounts, NavAccounts },
                { AppPage.Servers, NavServers },
                { AppPage.Performance, NavPerformance },
                { AppPage.Control, NavControl },
                { AppPage.Settings, NavSettings },
                { AppPage.Logs, NavLogs }
            };

            NavControl.Visibility = AccountManager.General.Get<bool>(AccountManager.ShowAccountControlKey) ? Visibility.Visible : Visibility.Collapsed;

            RestoreSize();

            Navigate(StartPage());

            ContentRendered += OnFirstRender;
        }

        private void OnFirstRender(object sender, EventArgs e)
        {
            ContentRendered -= OnFirstRender;
            WasShown = true;

            if (!StartedUp) StartUp();
        }

        /// <summary>
        /// Starts what waits until the app is up: Multi Roblox, hotkeys, schedules, phone control, update checks and the like.
        /// Runs when the window first appears, or straight away when the app starts hidden.
        /// </summary>
        private void StartUp()
        {
            StartedUp = true;

            NavUpdateLog.ToolTip = $"What was added or changed in each version (you have {Updater.Display(Updater.CurrentVersion)})";

            FollowUpdates(); // before the updater starts

            AccountManager.Instance.OnWindowShown();

            Ui.Post(OfferToDeleteOldCopies);

            // The cache is measured shortly after start-up, then every half hour while the app is open.
            System.Windows.Threading.DispatcherTimer CacheTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
            CacheTimer.Tick += (s, e2) => CheckCacheSize();
            CacheTimer.Start();
            Dispatcher.BeginInvoke(new Action(CheckCacheSize), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        /// <summary>From here on the window shows what the updater and early access say, and the membership is asked for by itself.</summary>
        private void FollowUpdates()
        {
            Updater.Changed += () => Ui.Post(() => { GoBackByItself(); ShowUpdateNotice(); OfferRestartForUpdate(); });
            EarlyAccess.Changed += () => Ui.Post(() => { GoBackByItself(); ShowUpdateNotice(); });

            EarlyAccess.Watch();

            ShowUpdateNotice();
        }

        #region Roblox cache

        private const string CacheSnoozeKey = "CacheWarningSnoozedUntil";
        private bool CheckingCache;

        /// <summary>Shows the cache card when the cache is over the size set in Settings, unless it is turned off or was put off with "Not now".</summary>
        public async void CheckCacheSize()
        {
            if (CheckingCache || CacheNotice.Visibility == Visibility.Visible) return;

            SettingsGroup General = AccountManager.General;

            if (!General.Get<bool>("CacheWarning")) return;
            if (DateTime.TryParse(General.Get(CacheSnoozeKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime Until) && DateTime.UtcNow < Until) return;

            long Limit = (long)Math.Max(1, General.Get<double>("CacheWarningMB")) * 1024 * 1024;

            CheckingCache = true;
            try
            {
                long Size = await System.Threading.Tasks.Task.Run(RobloxCache.MeasureCache);

                if (Size < Limit) return;

                CacheNoticeTitle.Text = "Roblox cache is large";
                CacheNoticeText.Text = $"We've noticed your Roblox cache is {RobloxCache.FormatSize(Size)}, larger than normal. Clearing it frees space and may improve performance slightly. Would you like to clear it?";
                CacheNoticeButtons.Visibility = Visibility.Visible;
                CacheNoticeClear.IsEnabled = true;
                CacheNoticeClear.Content = "Clear";
                CacheNotice.Visibility = Visibility.Visible;
            }
            catch (Exception x) { Program.Logger.Error($"Could not measure the Roblox cache: {x.Message}"); }
            finally { CheckingCache = false; }
        }

        /// <summary>
        /// Asks before the Roblox cache is cleared, from this card or from Settings (General, Roblox files), and warns when Roblox is open.
        /// <paramref name="Offered"/> is for this card, which has already asked: then the question only comes up when Roblox is open.
        /// </summary>
        public static bool ConfirmClearCache(bool Offered)
        {
            const string Open = "Roblox is open: files it is using are skipped. Close Roblox first to clear everything.";
            bool Running = RobloxCache.RobloxIsRunning();

            if (Offered && !Running) return true;

            string Question = Offered
                ? Open + "\n\nClear the cache now anyway?"
                : "Delete Roblox's cache (downloaded game assets, sounds and images)?\n\nRoblox downloads them again when needed, so the next game may load slower. " +
                  "Settings, logins and installed versions are kept." + (Running ? "\n\n" + Open : string.Empty);

            return MessageBox.Show(Question, "Clear Roblox cache", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == RBX_Alt_Manager.DialogResult.Yes; // qualified: a window has a DialogResult of its own
        }

        private async void CacheNoticeClear_Click(object sender, RoutedEventArgs e)
        {
            if (!ConfirmClearCache(true)) return;

            CacheNoticeClear.IsEnabled = false;
            CacheNoticeClear.Content = "Clearing...";

            try
            {
                RobloxCache.Result R = await System.Threading.Tasks.Task.Run(RobloxCache.ClearCache);

                Program.Logger.Info($"Clear Roblox cache (sidebar): deleted {R.FilesDeleted} files ({R.BytesFreed} bytes), skipped {R.FilesSkipped}");

                CacheNoticeTitle.Text = "Cache cleared";
                CacheNoticeText.Text = $"Freed {RobloxCache.FormatSize(R.BytesFreed)}." +
                    (R.FilesSkipped > 0 ? $" {R.FilesSkipped} files were in use by Roblox and were kept." : "");
                CacheNoticeButtons.Visibility = Visibility.Collapsed;

                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(6));
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not clear the Roblox cache: {x.Message}");
            }

            CacheNotice.Visibility = Visibility.Collapsed;
        }

        private void CacheNoticeLater_Click(object sender, RoutedEventArgs e)
        {
            AccountManager.General.Set(CacheSnoozeKey, DateTime.UtcNow.AddDays(3).ToString("o", CultureInfo.InvariantCulture));
            AccountManager.SaveSettings();

            CacheNotice.Visibility = Visibility.Collapsed;
        }

        /// <summary>Hides the card, for when the cache was cleared or the warning turned off elsewhere.</summary>
        public void HideCacheNotice()
        {
            if (CacheNoticeButtons.Visibility == Visibility.Visible) CacheNotice.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region Updates

        private void UpdateLog_Click(object sender, RoutedEventArgs e) => UpdateLogDialog.Open();

        /// <summary>The small card above the sidebar's bottom entries. It only appears when there is something to act on.</summary>
        private void ShowUpdateNotice()
        {
            string Title = null, Text = null, Action = Updater.NextStepLabel ?? "See what's new";
            string Version = Updater.Display(Updater.Latest?.Version);

            EarlyPausedShown = EarlyAccess.PausedNotice;

            // Early versions stopped without the user asking for it. Said first, and only until Settings has shown why.
            if (EarlyPausedShown)
            {
                Title = "Early access paused";
                Text = "Open Settings to see why.";
                Action = "Open Settings";
            }
            else if (GoingBack != null)
            {
                long Now = Environment.TickCount64, Left = (GoBackAt - Now + 999) / 1000;

                Title = GoBackTitle;
                Text = GoBackHeldUntil > Now
                    ? $"The app restarts into the public version once launches are done and its other windows are closed, in {((GoBackHeldUntil - Now + 59_999) / 60_000 is > 1 and long Minutes ? $"{Minutes} minutes" : "a minute")} at the latest."
                    : "The app restarts into the public version " + (Left > 90 ? $"in {(Left + 59) / 60} minutes." : Left > 0 ? $"in {Left} seconds." : "now.");

                if (!EarlyAccess.SignedIn && !EarlyAccess.LeftByUser) Text += " Sign in again in Settings to stay.";
            }
            else if (Updater.State == UpdateState.Ready)
            {
                Title = "Update ready";
                Text = "It installs when you exit the app.";
            }
            else if (Updater.State == UpdateState.Available)
            {
                Title = "Update available";
                Text = Updater.Latest?.IsEarly == true ? $"Early version {Version} is available." : $"Version {Version} is available.";
            }
            else if (Updater.JustUpdated)
            {
                Title = "Updated";
                Text = $"You now have {(Updater.IsEarlyBuild ? "early version" : "version")} {Updater.Display(Updater.CurrentVersion)}.";

                if (Updater.IsEarlyBuild) Action = "OK"; // the update log has no notes for an early version, so none are promised
            }

            UpdateNotice.Visibility = Title == null ? Visibility.Collapsed : Visibility.Visible;

            if (Title == null) return;

            UpdateNoticeTitle.Text = Title;
            UpdateNoticeText.Text = Text;
            UpdateNoticeAction.Content = Action;
        }

        private bool EarlyPausedShown; // the card is the "Early access paused" one, so its button opens Settings

        private const int GoBackAfterMs = 60_000, GoBackAgainMs = 10 * 60_000;
        private const int LaunchHoldsMs = 30 * 60_000, WindowHoldsMs = 10 * 60_000; // a message nobody is there to close must not keep the early version for ever

        private System.Windows.Threading.DispatcherTimer GoingBack; // ticks while the app is about to restart into the public version
        private long GoBackAt; // Environment.TickCount64
        private long GoBackHeldUntil; // the time has come, but something is going on that it would cut off: until then at the latest. 0 when not

        // Signed out by the server: the membership may well be there, for example when the same person signed in on one PC too many
        private static string GoBackTitle => EarlyAccess.LeftByUser ? "Going back" : EarlyAccess.SignedIn ? "Early access has ended" : "Signed out of early access";

        // Another window of the app: a dialog, or one that Roblox's sign-in is being typed into. Or the browser with Discord's.
        private bool InUse => ComponentDispatcher.IsThreadModal || EarlyAccess.SigningIn || Application.Current.Windows.OfType<Window>().Any(Each => Each != this && Each.IsVisible);

        /// <summary>
        /// Early access is over and the public version is downloaded: the app restarts into it by itself, after a minute in
        /// which the sidebar card counts down, or at once when the user just turned early access off. It waits for a launch or
        /// an open window, but not for ever. When the membership comes back in that time, nothing happens after all.
        /// </summary>
        private void GoBackByItself()
        {
            if (!Updater.MustRestart)
            {
                GoingBack?.Stop();
                GoingBack = null;

                return;
            }

            if (GoingBack != null) return;

            bool AtOnce = EarlyAccess.JustLeft; // later, when GitHub could not be reached at first, nobody expects it any more

            GoBackAt = Environment.TickCount64 + (AtOnce ? 0 : GoBackAfterMs);
            GoBackHeldUntil = 0;

            GoingBack = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            GoingBack.Tick += (s, e) => GoBackTick();
            GoingBack.Start();

            if (!AtOnce) Notifier.Show(GoBackTitle, () => "The app restarts into the public version.");
        }

        private void GoBackTick()
        {
            if (!Updater.MustRestart) { GoBackByItself(); ShowUpdateNotice(); return; }

            long Now = Environment.TickCount64;

            GoBackHeldUntil = Now < GoBackAt ? 0 : AccountManager.Joining ? GoBackAt + LaunchHoldsMs : InUse ? GoBackAt + WindowHoldsMs : 0;

            if (Now >= GoBackAt && GoBackHeldUntil <= Now)
            {
                GoingBack.Stop(); // closing may ask about something that is not saved

                Updater.RestartToInstall(true);

                if (Program.Closed || Exiting) return;

                GoBackAt = Environment.TickCount64 + GoBackAgainMs; // the user kept the app open to save something
                GoingBack?.Start();
            }

            ShowUpdateNotice();
        }

        private string RestartOfferedFor;

        /// <summary>
        /// Once a new version is downloaded, asks whether to restart into it now. Asked once per version: "Later" leaves it
        /// to install when the app closes, and the sidebar card still offers "Restart now". Not asked while the window is
        /// hidden: then it is when the window is opened again.
        /// </summary>
        private void OfferRestartForUpdate()
        {
            string Ready = Updater.ReadyDescription;

            if (Ready == null || Ready == RestartOfferedFor || !IsVisible || Updater.MustRestart) return;

            RestartOfferedFor = Ready; // set first: the dialog pumps messages, so this can be called again while it is open

            string Text = $"{Ready} has been downloaded. Restart now to install it? The app closes and opens again in a few seconds; your accounts and settings are kept.";

            Text += "\n\nIf you choose Later, it installs when you exit the app.";

            if (MessageBox.Ask(Text, MessageBox.DefaultCaption, "Update ready", "Restart now", "Later", MessageBoxIcon.Information))
                Updater.RestartToInstall();
        }

        private void OfferToDeleteOldCopies() { if (IsVisible && !ComponentDispatcher.IsThreadModal) AccountManager.OfferToDeleteOldCopies(); }

        private async void UpdateNoticeAction_Click(object sender, RoutedEventArgs e)
        {
            if (EarlyPausedShown) ((SettingsPage)ShowPage(AppPage.Settings)).Open("General", SettingsPage.EarlyCard);
            else if (Updater.NextStepLabel != null) await Updater.RunNextStepAsync();
            else if (Updater.IsEarlyBuild && Updater.JustUpdated && Updater.State != UpdateState.Available) Updater.MarkLogSeen();
            else UpdateLogDialog.Open();
        }

        #endregion

        // "-page Servers" on the command line opens straight to that page (handy for shortcuts).
        // Otherwise the app opens on the account list, or on the Dashboard if that is chosen in Settings.
        private static AppPage StartPage()
        {
            string Asked = Environment.GetCommandLineArgs().SkipWhile(Each => !Each.Equals("-page", StringComparison.OrdinalIgnoreCase)).ElementAtOrDefault(1);

            return Enum.TryParse(Asked, true, out AppPage Wanted) ? Wanted : AccountManager.General.Get<bool>("StartOnDashboard") ? AppPage.Dashboard : AppPage.Accounts;
        }

        /// <summary>Opens a page, as if its sidebar entry had been clicked.</summary>
        public void Navigate(AppPage Page)
        {
            // Opening Account Control some other way (Add to Account Control, "-page Control") means it is wanted: it stays in the sidebar from then on.
            if (Page == AppPage.Control) SetAccountControlShown(true);

            NavItems[Page].IsChecked = true;
        }

        /// <summary>Raised with the new value when Account Control is put in or taken out of the sidebar, so Settings' switch can follow.</summary>
        public event Action<bool> AccountControlShownChanged;

        /// <summary>
        /// Puts the Account Control page in the sidebar or takes it out, and saves that. Hiding it only hides the page:
        /// Account Control keeps running if it was started.
        /// </summary>
        public void SetAccountControlShown(bool Shown)
        {
            bool Was = NavControl.Visibility == Visibility.Visible;

            // Its Start and Stop button is on the page: hidden while running, it would carry on with no way to see or stop it.
            if (!Shown && Was && Hive.HiveServer.Running
                && MessageBox.Ask("Account Control is running. Hiding its page doesn't stop it: scripts in your games stay connected.", "Account Control", "Stop Account Control too?", "Stop it", "Keep it running"))
                Hive.HiveServer.Stop();

            if (AccountManager.General.Get<bool>(AccountManager.ShowAccountControlKey) != Shown)
            {
                AccountManager.General.Set(AccountManager.ShowAccountControlKey, Shown ? "true" : "false");
                AccountManager.SaveSettings();
            }

            NavControl.Visibility = Shown ? Visibility.Visible : Visibility.Collapsed;

            if (!Shown && NavControl.IsChecked == true) Navigate(AppPage.Accounts);

            if (Was != Shown) AccountControlShownChanged?.Invoke(Shown);
        }

        #region Hiding next to the clock

        private bool StartedUp, WasShown;

        /// <summary>The state the window was last open in, to go back to from minimized or hidden.</summary>
        private WindowState OpenState = WindowState.Normal;

        /// <summary>True when closing the window must end the app, whatever "Keep running when the window is closed" says.</summary>
        public bool Exiting { get; set; }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);

            if (WindowState != WindowState.Minimized) OpenState = WindowState;
        }

        /// <summary>
        /// Starts the app with only its icon next to the clock. Minimized, so what pauses while the window is minimized
        /// (widgets, the Performance page's tracking) is paused; with a handle, so that Exit can close it like an open one.
        /// </summary>
        public void StartHidden()
        {
            WindowState = WindowState.Minimized;
            new WindowInteropHelper(this).EnsureHandle();
            Dispatcher.BeginInvoke(new Action(StartUp));
        }

        /// <summary>
        /// Puts the window in front, whether it was hidden, minimized or behind others. While a dialog waits for an answer,
        /// that is what comes to the front.
        /// </summary>
        public void BringUp()
        {
            if (Program.Closed) return;

            Window Waiting() => ComponentDispatcher.IsThreadModal ? Application.Current.Windows.OfType<Window>().LastOrDefault(Each => Each != this && Each.IsVisible) : null;

            Window Dialog = Waiting();

            if (Dialog == null)
            {
                if (!IsVisible)
                {
                    Show();
                    Ui.Post(OfferRestartForUpdate); // an update may have been downloaded while nobody could be asked
                    Ui.Post(OfferToDeleteOldCopies);
                }

                if (WindowState == WindowState.Minimized) WindowState = OpenState;

                Activate();

                Dialog = Waiting(); // one that was hidden along with the window is back now
            }

            Dialog?.Activate();
        }

        internal bool SigningOut; // of Windows

        /// <summary>Ends the app, also when closing the window would only hide it.</summary>
        public void ExitApp()
        {
            Exiting = true;
            Close();
        }

        #endregion

        /// <summary>The show or hide hotkey: minimizes the window when it is in front, otherwise puts it there.</summary>
        public void ShowOrMinimize()
        {
            if ((IsActive || QuickSearch.InUse) && WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
            else BringUp();
        }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            foreach (KeyValuePair<AppPage, RadioButton> Item in NavItems)
                if (ReferenceEquals(Item.Value, sender))
                {
                    Show(Item.Key);
                    return;
                }
        }

        private void Show(AppPage Page)
        {
            if (!Pages.TryGetValue(Page, out UserControl Content))
                Pages[Page] = Content = Create(Page);

            PageHost.Content = Content;

            KeepKeyboardFocus();
        }

        /// <summary>The page on screen.</summary>
        internal object OpenPage => PageHost.Content;

        /// <summary>Opens a page, for something that is then done on it.</summary>
        internal UserControl ShowPage(AppPage Page)
        {
            Navigate(Page);

            return Pages[Page];
        }

        #region Keyboard shortcuts

        /// <summary>The pages in the sidebar by their number: the first is Ctrl+1. One that is not shown has none.</summary>
        internal List<(AppPage Page, string Name)> PagesShown() =>
            NavItems.Where(Item => Item.Value.Visibility == Visibility.Visible).Select(Item => (Item.Key, (string)Item.Value.Content)).ToList();

        /// <summary>
        /// The app's own shortcuts, for the keys that whatever has the focus did not use itself. Only plain Ctrl: Ctrl+Alt types
        /// characters on some keyboards. The ones that work in any program are in <see cref="Hotkeys"/>.
        /// </summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (!e.Handled && !e.IsRepeat && Keyboard.Modifiers == ModifierKeys.Control) e.Handled = RunShortcut(e.Key);
        }

        private bool RunShortcut(Key Pressed)
        {
            switch (Pressed)
            {
                case Key.K: QuickSearch.Open(this); return true;
                case Key.F: ((AccountsPage)ShowPage(AppPage.Accounts)).FocusSearch(); return true;
                case Key.N: ((AccountsPage)ShowPage(AppPage.Accounts)).AddAccount(); return true;
            }

            int Number = Pressed >= Key.D1 && Pressed <= Key.D9 ? Pressed - Key.D1 : Pressed >= Key.NumPad1 && Pressed <= Key.NumPad9 ? Pressed - Key.NumPad1 : -1;
            List<(AppPage Page, string Name)> Shown = Number < 0 ? null : PagesShown();

            if (Shown == null || Number >= Shown.Count) return false;

            Navigate(Shown[Number].Page);

            return true;
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);

            KeepKeyboardFocus();
            EarlyAccess.Glance();
        }

        /// <summary>
        /// Keys only reach the window while something in it has the keyboard's focus. Right after start-up, or when what had it
        /// was on a page that was left, nothing has: the window takes it itself.
        /// </summary>
        private void KeepKeyboardFocus() =>
            Dispatcher.BeginInvoke(new Action(() => { if (IsActive && !IsKeyboardFocusWithin) Focus(); }), System.Windows.Threading.DispatcherPriority.Input);

        #endregion

        private static UserControl Create(AppPage Page)
        {
            switch (Page)
            {
                case AppPage.Dashboard: return new DashboardPage();
                case AppPage.Servers: return new ServersPage();
                case AppPage.Performance: return new PerformancePage();
                case AppPage.Control: return new ControlPage();
                case AppPage.Settings: return new SettingsPage();
                case AppPage.Logs: return new LogsPage();
                default: return new AccountsPage();
            }
        }

        private void RestoreSize()
        {
            SettingsGroup General = AccountManager.General;

            if (!General.Has("WindowWidth") || !General.Has("WindowHeight")) return;

            if (double.TryParse(General.Get("WindowWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out double SavedWidth) &&
                double.TryParse(General.Get("WindowHeight"), NumberStyles.Float, CultureInfo.InvariantCulture, out double SavedHeight))
            {
                Width = Math.Max(MinWidth, Math.Min(SavedWidth, SystemParameters.WorkArea.Width));
                Height = Math.Max(MinHeight, Math.Min(SavedHeight, SystemParameters.WorkArea.Height));
            }

            if (General.Get<bool>("WindowMaximized")) WindowState = OpenState = WindowState.Maximized;
        }

        // Asks the user when something would be lost
        private bool MayClose() =>
            (!Pages.TryGetValue(AppPage.Control, out UserControl Control) || ((ControlPage)Control).MayClose()) && AccountManager.MayClose();

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!Exiting && TrayIcon.CloseHides)
            {
                e.Cancel = true;
                WindowState = WindowState.Minimized; // see StartHidden; windows it owns are hidden with it
                Hide();
                return;
            }

            base.OnClosing(e);

            if (e.Cancel) return;

            if (!SigningOut && !MayClose()) // Windows does not wait for an answer
            {
                e.Cancel = true;
                Exiting = false;
                Ui.Post(BringUp); // a window can't be shown while it is closing
                return;
            }

            System.Windows.Input.Keyboard.ClearFocus(); // what is still being typed in a box counts, as when it is left

            SettingsGroup General = AccountManager.General;

            if (WasShown) // or it never had a size of its own
            {
                General.Set("WindowMaximized", OpenState == WindowState.Maximized ? "true" : "false");
                General.Set("WindowWidth", RestoreBounds.Width.ToString("F0", CultureInfo.InvariantCulture));
                General.Set("WindowHeight", RestoreBounds.Height.ToString("F0", CultureInfo.InvariantCulture));
            }

            Program.StopShowRequests();
            TrayIcon.Remove();

            ThemeStore.Flush();
            WidgetStore.Flush();

            try
            {
                AccountManager.Instance.Shutdown();
                AccountManager.SaveSettings();
            }
            catch (Exception x) { Program.Logger.Error($"Closing: the settings could not be saved: {x.Message}"); } // or the app would stay on, hidden and without its icon
        }
    }
}
