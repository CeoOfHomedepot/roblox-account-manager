using Microsoft.Win32;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Every setting, grouped into tabs. A setting is saved the moment it is changed.
    /// The rows are built in code, one line per setting, and only for a tab that has actually been opened.
    /// </summary>
    public partial class SettingsPage : UserControl
    {
        internal const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        internal const string RunValueName = "Roblox Account Manager";

        private static SettingsGroup General => AccountManager.General;
        private static SettingsGroup Developer => AccountManager.Developer;
        private static SettingsGroup WebServer => AccountManager.WebServer;
        private static SettingsGroup Watcher => AccountManager.Watcher;

        public SettingsPage()
        {
            InitializeComponent();

            string[] Arguments = Environment.GetCommandLineArgs(); // "-tab Watcher" opens straight to a tab
            int Flag = Array.FindIndex(Arguments, Argument => string.Equals(Argument, "-tab", StringComparison.OrdinalIgnoreCase));

            if (Flag >= 0 && Flag + 1 < Arguments.Length)
                foreach (TabItem Tab in Tabs.Items)
                    if (string.Equals(Tab.Tag as string, Arguments[Flag + 1], StringComparison.OrdinalIgnoreCase))
                    {
                        // Asking for a hidden tab by name means it is wanted: the advanced settings are shown from then on.
                        if (!TabShown(Tab.Tag as string))
                        {
                            General.Set(AccountManager.ShowAdvancedSettingsKey, "true");
                            AccountManager.SaveSettings();
                        }

                        Tabs.SelectedItem = Tab;
                    }

            ShowWhatApplies();
            BuildSelected();

            IsVisibleChanged += (s, e) => { if (IsVisible) ShowWhatApplies(); }; // an answer that can be reset, or a second screen, can have come since

            // Here rather than with the General tab's switch, which may never be built: the page is made once and kept.
            if (MainWindow.Instance != null) MainWindow.Instance.AccountControlShownChanged += Shown => ShowWhatApplies();
            Hive.HiveServer.RunningChanged += () => Ui.Post(ShowWhatApplies);
        }

        // The Developer tab holds the web server password that Account Control needs (so it is there while Account Control is
        // shown or running).
        internal static bool TabShown(string Tab) => Tab != "Developer" || AdvancedShown || AccountControlUsed;

        // A new install starts without them, to keep Settings short
        private static bool AdvancedShown => General.Get<bool>(AccountManager.ShowAdvancedSettingsKey);
        private static bool AccountControlUsed => General.Get<bool>(AccountManager.ShowAccountControlKey) || Hive.HiveServer.Running;

        /// <summary>
        /// For a setting few people need: with the advanced settings, and for whoever has changed it, so nothing works unseen.
        /// Once shown it stays until the app is restarted, or it would go away under the mouse when it is set back.
        /// </summary>
        private static Func<bool> AdvancedOr(Func<bool> Changed)
        {
            bool Was = false;

            return () => (Was |= Changed()) || AdvancedShown;
        }

        private List<Action> Applying; // each shows or hides one row or card

        /// <summary>Shows what can do something now and hides the rest: the Developer tab, and what was added with ShowWhen and ShowCardWhen. Called after every change here.</summary>
        private void ShowWhatApplies()
        {
            if (Tabs != null)
                foreach (TabItem Tab in Tabs.Items)
                    Tab.Visibility = TabShown(Tab.Tag as string) ? Visibility.Visible : Visibility.Collapsed;

            Applying?.ForEach(Each => Each());
        }

        /// <summary>Opens a tab, scrolled to one of its cards if its title is given.</summary>
        internal void Open(string Name, string Card = null)
        {
            TabItem Tab = Tabs.Items.OfType<TabItem>().First(Each => Each.Tag as string == Name);

            Tabs.SelectedItem = Tab;

            Dispatcher.BeginInvoke(new Action(() => // once it has been laid out
            {
                if (!(Tab.Content is ScrollViewer Scroller)) return;

                TextBlock Title = Card == null ? null : ((StackPanel)((Grid)Scroller.Content).Children[0]).Children.OfType<TextBlock>().FirstOrDefault(Each => Each.Text == Card);

                Scroller.ScrollToVerticalOffset(Title == null ? 0 : Title.TranslatePoint(new Point(), (UIElement)Scroller.Content).Y);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource is TabControl) BuildSelected(); // combo boxes inside a tab raise this event too
        }

        private void BuildSelected()
        {
            if (!(Tabs?.SelectedItem is TabItem Tab) || Tab.Content != null) return; // Tabs is still null while the XAML is being read

            StackPanel Body = new StackPanel { Margin = new Thickness(0, 12, 16, 8) };

            switch (Tab.Tag as string)
            {
                case "General": BuildGeneral(Body); break;
                case "Appearance": BuildAppearance(Body); break;
                case "Launching": BuildLaunching(Body); break;
                case "Alerts": BuildHotkeys(Body); BuildAlerts(Body); BuildPhone(Body); break;
                case "Watcher": BuildWatcher(Body); break;
                case "Developer": BuildDeveloper(Body); break;
            }

            Grid Frame = new Grid(); // one column with a maximum width keeps every tab's cards the same width, against the left edge

            Frame.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 780 });
            Frame.Children.Add(Body);

            Tab.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Frame };
        }

        #region Tabs

        private void BuildGeneral(StackPanel Body)
        {
            StackPanel Look = Section(Body, "Account list", "Themes, colours, fonts and background pictures are on the Appearance tab.");

            const string Presence = "ShowPresence", NoAging = "DisableAgingAlert"; // the two kinds of dot, each on or off

            ComboBox Dots = new ComboBox { Width = 190, ItemsSource = new[] { "Online and unused", "Only online", "Only unused", "Off" }, SelectedIndex = (General.Get<bool>(Presence) ? 0 : 2) + (General.Get<bool>(NoAging) ? 1 : 0) };

            Dots.SelectionChanged += (s, e) =>
            {
                General.Set(Presence, Dots.SelectedIndex < 2 ? "true" : "false");
                General.Set(NoAging, Dots.SelectedIndex % 2 == 1 ? "true" : "false");
                AccountManager.SaveSettings();
                AccountManager.RaiseAccountsChanged();
            };
            Row(Look, "Status dots", "Next to each account. Online: whether it is online, in a game or in Studio. Unused: yellow or red once it has not been used for 20 days or more.", Dots);

            ShowWhen(Toggle(Look, "Do not load images", "Game and avatar pictures are not downloaded, which uses less memory.", General, "DisableImages"), AdvancedOr(() => General.Get<bool>("DisableImages")));

            StackPanel Accounts = Section(Body, "Accounts");

            BuildAppPassword(Accounts);

            CheckBox KeepPasswords = Toggle(Accounts, "Save passwords", "Keep the password when an account is added by logging in. Turned off, passwords are never saved. Accounts stay signed in either way.", General, "SavePasswords", On =>
            {
                if (On || !System.Linq.Enumerable.Any(AccountManager.AccountsAndRemoved(), account => !string.IsNullOrEmpty(account.Password))) return;

                if (MessageBox.Show("Also delete the passwords that are already saved?\n\nAccounts stay signed in; only the saved passwords are removed. This cannot be undone.", "Save passwords", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    int Cleared = AccountManager.ForgetPasswords();

                    MessageBox.Show($"Deleted the saved password of {Cleared} account{(Cleared == 1 ? "" : "s")}.", "Save passwords", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            });
            AccountManager.PasswordsAllowed += () => KeepPasswords.IsChecked = true; // the page is built once and kept

            Toggle(Accounts, "Refresh cookies automatically", "Keeps accounts signed in: every few days each account asks Roblox for a fresh sign-in cookie, without signing it out anywhere else. If Roblox ever stops offering this, accounts unused for 20 days are refreshed the old way, which signs them out of their other sessions. New cookies Roblox sends are always saved, with this on or off, so a cookie you copied or exported earlier may stop working after a while.", General, "AutoCookieRefresh",
                On => AccountManager.Instance.SetCookieRefresh(On));

            Toggle(Accounts, "Count playtime", "How long each account has a game open that was launched from this app. To see it or start again from zero, right-click an account, More, Playtime. Kept only on this PC and in backups, also the automatic ones. Turning this off keeps what was counted.", General, Playtime.SettingKey, On => Playtime.SettingChanged());

            BuildBackups(Section(Body, "Backup", "One file with your accounts, settings, themes and scripts that only opens with a password you choose, on this PC or another."));

            StackPanel App = Section(Body, "This app");

            CheckBox Startup = Switch(StartsWithWindows()), CloseToTray = null, StartHidden = null, Notify = null;

            bool Icon() => General.Get<bool>(TrayIcon.ShowKey);

            Toggle(App, "Show an icon next to the clock", "Click it to open the app. Right-click it to launch a preset, show a Roblox window, close all Roblox or exit.", General, TrayIcon.ShowKey, On => TrayIcon.Apply());
            CloseToTray = Toggle(App, "Keep running when the window is closed", "Closing the window only hides it. To quit, right-click the icon next to the clock and choose Exit.", General, TrayIcon.CloseToTrayKey);
            Notify = Toggle(App, "Windows notifications", "While you are not looking at the app: a launch finished or failed, an update is ready, or an account was rejoined, relaunched or closed by the Watcher.", General, Notifier.SettingKey);

            Startup.Click += (s, e) => { Startup.IsChecked = SetStartsWithWindows(Startup.IsChecked == true); ShowWhatApplies(); };
            Row(App, "Run when Windows starts", null, Startup);
            StartHidden = Toggle(App, "Start without opening the window", "When Windows starts the app, only its icon next to the clock shows.", General, TrayIcon.StartHiddenKey);

            ShowWhen(CloseToTray, Icon);
            ShowWhen(Notify, Icon);
            ShowWhen(StartHidden, () => Icon() && Startup.IsChecked == true);

            Toggle(App, "Keep the PC awake while Roblox is open", "Stops Windows from going to sleep by itself while an account is in a game. The screen can still turn off, and closing a laptop's lid or choosing Sleep still works.", General, ClientMonitor.KeepAwakeKey, On => ClientMonitor.LoadSetting());

            if (UserCount.Available)
                Toggle(App, "Count me in the number of people using the app", "Every few minutes the app tells our server a random number made for this alone, and its version. Nothing about you, this PC or your accounts is sent. Turning this off stops it and forgets the number.", General, UserCount.SettingKey, On => UserCount.SettingChanged());

            ShowWhen(Toggle(App, "Draw the interface with the graphics card", "Smoother scrolling and animation, but uses roughly 25 MB more memory. Takes effect the next time the app starts.", General, "HardwareRendering"), AdvancedOr(() => General.Get<bool>("HardwareRendering")));

            Button ResetPrompts = new Button { Content = "Reset" };
            ResetPrompts.Click += (s, e) =>
            {
                int Forgotten = Questions.ForgetAnswers();

                MessageBox.Show(Forgotten == 0 ? "There were no \"Don't show this again\" answers to forget." : $"Forgot {Forgotten} \"Don't show this again\" answer{(Forgotten == 1 ? "" : "s")}. Those questions are asked again next time.",
                    "Reset answers", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Row(App, "Reset \"Don't show again\" answers", "Questions you answered with \"Don't show this again\" ticked, such as whether to close every Roblox window, are asked again.", ResetPrompts);
            ShowWhen(ResetPrompts, AdvancedOr(() => Questions.AnyAnswers));

            BuildRobloxFiles(Section(Body, "Roblox files"));

            StackPanel Advanced = Section(Body, "Advanced", "Extra pages and settings for people who run scripts or want more control. You don't need them to play.");

            Toggle(Advanced, "Show advanced settings", "Adds the Developer tab (a local web server for scripts), and settings on the General and Launching tabs that few people need. The Developer tab also shows while Account Control is in use.",
                General, AccountManager.ShowAdvancedSettingsKey);

            CheckBox ShowControl = Toggle(Advanced, "Show Account Control", "Adds the Account Control page to the sidebar. It is for scripts that run in your games and make accounts work together; you don't need it to play.",
                General, AccountManager.ShowAccountControlKey, On => MainWindow.Instance?.SetAccountControlShown(On));
            if (MainWindow.Instance != null) MainWindow.Instance.AccountControlShownChanged += Shown => ShowControl.IsChecked = Shown;

            BuildUpdates(Section(Body, "Updates"));

            if (EarlyAccess.Present) BuildEarly(Body); // a build without early access has no card (the answer never changes while the app runs)
        }

        /// <summary>Asks for a new password twice, because there is no way back from a mistyped one. Null: cancelled.</summary>
        private static string NewPassword(string Question, string Caption, int Shortest, bool RefuseEasy = false)
        {
            while (true)
            {
                string First = InputDialog.Ask(Question, Caption, Kind: InputKind.Password, AcceptLabel: "Next");

                if (First == null) return null;

                if (First.Length < Shortest) { MessageBox.Show($"Use at least {Shortest} characters.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning); continue; }

                if (RefuseEasy && First != First.Trim()) { MessageBox.Show("The password starts or ends with a space, which is easily forgotten. Leave it out.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning); continue; }

                if (RefuseEasy && AppLock.IsTooEasy(First)) { MessageBox.Show("That password is too easy to guess. A few words that don't belong together work well.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning); continue; }

                string Second = InputDialog.Ask("Type the password again.", Caption, Kind: InputKind.Password);

                if (Second == null) return null;
                if (Second == First) return First;

                MessageBox.Show("The two passwords are not the same.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>The optional password the app asks for when it starts: set, change or remove it.</summary>
        private void BuildAppPassword(StackPanel Rows)
        {
            const string Caption = "App password";

            Button Set = new Button(), Remove = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0) };
            StackPanel Both = new StackPanel { Orientation = Orientation.Horizontal };

            Both.Children.Add(Set);
            Both.Children.Add(Remove);
            Row(Rows, Caption, "Optional. The app asks for it each time it starts, and your account file can't be opened without it. Scheduled launches, alerts and phone control wait until you have entered it.", Both);

            void Show()
            {
                Set.Content = AppLock.On ? "Change..." : "Set...";
                Remove.Visibility = AppLock.On ? Visibility.Visible : Visibility.Collapsed;
            }

            // Whoever finds the app open must not be able to change or remove it
            async Task<bool> KnowsIt()
            {
                for (string Question = "Enter your current app password."; ; Question = "That password is not right. Try again.")
                {
                    string Typed = InputDialog.Ask(Question, Caption, Kind: InputKind.Password, AcceptLabel: "Next");

                    if (Typed == null) return false;
                    if (await Task.Run(() => AppLock.IsRight(Typed))) return true;
                }
            }

            async Task Change(bool Removing)
            {
                Set.IsEnabled = Remove.IsEnabled = false;

                try
                {
                    bool Had = AppLock.On;

                    if (Had && !await KnowsIt()) return;

                    AppLock.Secret New = null;

                    if (!Removing)
                    {
                        string Password = NewPassword($"Choose an app password, at least {AppLock.MinPassword} characters. Use one that is hard to guess.\n\nIt can't be reset. If you forget it, your accounts can only come back from a backup or by signing in again.", Caption, AppLock.MinPassword, RefuseEasy: true);

                        if (Password == null) return;

                        New = await Task.Run(() => AppLock.Make(Password));
                    }

                    bool Done = AccountManager.ChangeLock(New, out string Problem);
                    string Text = !Done ? "The app password was not changed." : Removing ? "The app password is removed. Your accounts are still encrypted for your Windows user."
                        : $"The app password is {(Had ? "changed" : "set")}. The app asks for it the next time it starts.{(Had ? "" : "\n\nIt keeps your account file and its backup from being opened while the app is closed. A harmful program can still reach your accounts while the app is open, or change the app itself. Copies elsewhere are not protected: exported accounts, older versions of the file that Windows or a cloud drive kept, another account manager's files, and the sign-in Roblox itself saves.")}";

                    MessageBox.Show(Problem == null ? Text : $"{Text}\n\n{Problem}", Caption, MessageBoxButtons.OK, Problem == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"The app password could not be changed: {x}");
                    MessageBox.Show($"The app password could not be changed.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { Set.IsEnabled = Remove.IsEnabled = true; Show(); }
            }

            Set.Click += async (s, e) => await Change(false);
            Remove.Click += async (s, e) => await Change(true);

            Show();
        }

        private void BuildBackups(StackPanel Rows)
        {
            const string Caption = "Backup", Filter = "Backup (*.fambackup)|*.fambackup";
            Button Save = new Button { Content = "Back up..." }, Load = new Button { Content = "Restore..." };

            string BackupPassword() => NewPassword($"Choose a password for the backup, at least {Backups.MinPassword} characters.\n\nWithout it nobody can open the backup, not even you. The file holds your accounts' sign-ins, so use one that is hard to guess.", Caption, Backups.MinPassword);

            Save.Click += async (s, e) =>
            {
                string Password = BackupPassword();

                if (Password == null) return;

                SaveFileDialog Picker = new SaveFileDialog { Title = "Save the backup", Filter = Filter, FileName = $"Account backup {DateTime.Now:yyyy-MM-dd}{Backups.Extension}" };

                if (Picker.ShowDialog(Window.GetWindow(this)) != true) return;

                Save.IsEnabled = Load.IsEnabled = false;

                try
                {
                    ThemeStore.Flush();

                    var (Accounts, LeftOut) = await Task.Run(() => Backups.Create(Picker.FileName, Password));

                    MessageBox.Show($"Backed up {Accounts} account{(Accounts == 1 ? "" : "s")} and your settings." + (LeftOut > 0 ? $"\n\n{LeftOut} file{(LeftOut == 1 ? " was" : "s were")} left out (too large or in use), for example a theme's picture." : "") +
                        "\n\nRoblox renews sign-ins now and then, so accounts from an old backup may have to sign in again. Keep a copy somewhere other than this PC.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception x) { Failed("The backup could not be saved.", x); }
                finally { Save.IsEnabled = Load.IsEnabled = true; }
            };

            Load.Click += async (s, e) =>
            {
                OpenFileDialog Picker = new OpenFileDialog { Title = "Choose a backup", Filter = Filter + "|All files (*.*)|*.*" };

                if (Picker.ShowDialog(Window.GetWindow(this)) != true) return;

                Save.IsEnabled = Load.IsEnabled = false;

                try
                {
                    Backups.Opened Found = null;

                    while (Found == null)
                    {
                        string Password = InputDialog.Ask("The password of this backup:", Caption, Kind: InputKind.Password, AcceptLabel: "Open");

                        if (Password == null) return;

                        try { Found = await Task.Run(() => Backups.Open(Picker.FileName, Password)); }
                        catch (System.Security.Cryptography.CryptographicException) { MessageBox.Show("That password does not open this backup. If you are sure it is right, the file is damaged.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                    }

                    using (Found)
                    {
                        int Count = Found.Accounts.Count;

                        if (!MessageBox.Ask("Missing accounts are added, and accounts that are signed out here are signed in again. Nothing you have is replaced.\n\nOnly restore a backup you made yourself.", Caption, $"This backup has {Count} account{(Count == 1 ? "" : "s")}", "Restore", "Cancel")) return;

                        bool Files = Found.Files.Count > 0 && MessageBox.Ask("They replace the ones you have now, the next time the app starts. That includes scheduled launches, your Discord alerts, and Account Control scripts that run by themselves. Settings of the local web server stay as they are.", Caption, "Also bring back the settings, themes and scripts?", "Bring them back", "Accounts only") && await Task.Run(() => Backups.RestoreFilesNextStart(Found)) > 0;

                        AccountManager.AskToKeepPasswords(Found.Accounts.Exists(Each => !string.IsNullOrEmpty(Each.Password)), Caption);

                        var (Added, SignedIn) = Backups.RestoreAccounts(Found);

                        MessageBox.Show($"Added {Added} account{(Added == 1 ? "" : "s")}" + (SignedIn > 0 ? $" and signed in {SignedIn} you already had" : "") + "." + (Files ? "\n\nExit the app and open it again to get your settings, themes and scripts back." : ""), Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
                catch (Exception x) { Failed("The backup could not be restored.", x); }
                finally { Save.IsEnabled = Load.IsEnabled = true; }
            };

            void Failed(string What, Exception x)
            {
                Program.Logger.Error($"{What} {x}");
                MessageBox.Show($"{What}\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            StackPanel Both = new StackPanel { Orientation = Orientation.Horizontal };

            Load.Margin = new Thickness(8, 0, 0, 0);
            Both.Children.Add(Save);
            Both.Children.Add(Load);
            Row(Rows, "Back up or restore", "Restoring adds missing accounts and never replaces one that is signed in.", Both);

            ComboBox Every = new ComboBox { Width = 130, ItemsSource = new[] { "Off", "Every day", "Every week" }, SelectedIndex = (int)Backups.Every };
            TextBlock State = Row(Rows, "Automatic backups", Backups.Status, Every);
            bool Setting = false;

            void Show()
            {
                Setting = true;
                Every.SelectedIndex = (int)Backups.Every;
                State.Text = Backups.Status;
                Setting = false;
            }

            Every.SelectionChanged += async (s, e) =>
            {
                if (Setting) return;

                Backups.Pace Pace = (Backups.Pace)Math.Max(0, Every.SelectedIndex);

                if (Pace == Backups.Pace.Off || Backups.IsSetUp) { Backups.SetPace(Pace); return; }

                Every.IsEnabled = false;

                try
                {
                    string Password = BackupPassword();

                    if (Password == null) return;

                    OpenFolderDialog Picker = new OpenFolderDialog { Title = "Where to keep the automatic backups (another drive is safest)" };

                    if (Picker.ShowDialog(Window.GetWindow(this)) == true) await Task.Run(() => Backups.TurnOn(Pace, Picker.FolderName, Password));
                }
                catch (Exception x) { Failed("Automatic backups could not be turned on.", x); }
                finally { Every.IsEnabled = true; Show(); }
            };

            Backups.Changed += () => Ui.Post(Show); // the page is built once and kept
        }

        private void BuildUpdates(StackPanel Updates)
        {
            Toggle(Updates, "Update automatically", "New versions are downloaded in the background. You are asked whether to restart into them now; otherwise they install when you exit the app. Your accounts and settings are not touched. Turned off, the app still looks for new versions and offers them in the sidebar, but only installs one when you say so.", General, "AutoUpdate",
                On => Updater.SetAutomatic(On));

            // The update log is opened from the sidebar's "Update log" entry, which is always on screen.
            Button Check = new Button(), About = new Button { Content = "About", Margin = new Thickness(0, 0, 8, 0) };
            StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal };

            Buttons.Children.Add(About);
            Buttons.Children.Add(Check);
            About.Click += (s, e) => MessageBox.Show("Flam's Account Manager. Copyright © CeoOfHomedepot 2026. Free to use, all rights reserved.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);

            TextBlock State = Row(Updates, $"Version {Updater.Display(Updater.CurrentVersion)}" + (Updater.IsEarlyBuild ? " (early version)" : string.Empty), string.Empty, Buttons);

            // The button is whatever the next step is: look for an update, install the one that was found, or restart into the one that is ready.
            void Show()
            {
                State.Text = Updater.StatusText;
                State.Visibility = State.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

                Check.IsEnabled = !Updater.IsWorking;
                Check.Content = Updater.NextStepLabel ?? "Check for updates";
            }

            Check.Click += async (s, e) =>
            {
                if (Updater.NextStepLabel != null) await Updater.RunNextStepAsync();
                else await Updater.CheckAsync(false);
            };

            Updater.Changed += () => Ui.Post(Show); // the page is built once and kept, so this is subscribed once

            Show();
        }

        /// <summary>The title of the "Early access" card. Quick search and the sidebar's notice open Settings at it by this name.</summary>
        internal const string EarlyCard = "Early access";

        /// <summary>Early access: one switch that signs in with Discord, and that can be turned off again.</summary>
        private void BuildEarly(StackPanel Body)
        {
            StackPanel Rows = Section(Body, EarlyCard, "Get the next update before it is released. For members with an early access membership. The app learns only your Discord name and whether you have the membership. Nothing about your Roblox accounts is sent. One Discord account works in one copy of the app at a time.");

            CheckBox On = Switch(false);
            Button Step = new Button { Margin = new Thickness(0, 0, 12, 0) }; // "Cancel" while the browser is open, "Sign in again" when the session is over
            StackPanel Both = new StackPanel { Orientation = Orientation.Horizontal };

            Both.Children.Add(Step);
            Both.Children.Add(On);

            TextBlock State = Row(Rows, "Get updates early", string.Empty, Both);

            Button SignOut = new Button { Content = "Sign out" };
            TextBlock Who = Row(Rows, "Discord account", string.Empty, SignOut);

            void Show()
            {
                bool Waiting = EarlyAccess.WaitingForBrowser, Busy = EarlyAccess.SigningIn, Paused = EarlyAccess.Paused;

                On.IsChecked = EarlyAccess.Wanted || (Busy && !EarlyAccess.TurnedOffMeanwhile); // a sign-in that was started is the switch being turned on
                On.IsEnabled = true;                                                            // it can always be turned off

                State.Text = EarlyAccess.StatusText;
                State.Visibility = Visibility.Visible;

                Step.Content = Waiting ? "Cancel" : "Sign in again";
                Step.Visibility = Waiting || Paused ? Visibility.Visible : Visibility.Collapsed;

                // The name is asked for again every time: "hide usernames" may have been changed since
                Who.Text = EarlyAccess.ShownName is string Name ? $"Signed in as {Name}." : "Signed in.";
                Who.Visibility = Visibility.Visible;
                ShowRow(SignOut, EarlyAccess.SignedIn);
            }

            // The sidebar's "Early access paused" has done its job once this card has really
            // been on screen. While it is there, the membership is asked for more often, so that one that was just paid for shows up.
            void Look(bool Moved)
            {
                if (!Rows.IsVisible || (!Moved && !EarlyAccess.PausedNotice)) return;

                Dispatcher.BeginInvoke(new Action(() => // once it has been laid out
                {
                    if (!Rows.IsVisible || !((Body.Parent as FrameworkElement)?.Parent is ScrollViewer Scroller)) return;

                    double Top = Rows.TranslatePoint(new Point(), Scroller).Y;

                    if (Top >= Scroller.ViewportHeight || Top + Rows.ActualHeight <= 0) return;

                    EarlyAccess.NoticeSeen();

                    if (Moved) EarlyAccess.Look();
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }

            On.Click += async (s, e) =>
            {
                if (On.IsChecked == true)
                {
                    // With nobody signed in this opens the browser and comes back when the sign-in is over, one way or the other
                    if (!await EarlyAccess.TurnOnAsync()) { Show(); Warn(); } // the wish stayed off, so the switch goes back

                    return;
                }

                if (EarlyAccess.SigningIn) EarlyAccess.CancelSignIn(); // while the server finishes it, the sign-in stays and only the wish is taken back

                if (!EarlyAccess.Wanted) { Show(); return; }

                if (MayLeave("Turn off early access?", "Turn off")) EarlyAccess.SetWanted(false);

                Show();
            };

            // The Discord account is in use in another copy of the app: that one keeps it
            void Warn()
            {
                if (EarlyAccess.TakeLinkedWarning() is string Text) MessageBox.Show(Text, "Discord account already linked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // An early version only runs with early access. Once that is over anyway, there is nothing left to ask.
            bool MayLeave(string Question, string Yes) => !Updater.IsEarlyBuild || Updater.GoingBack ||
                MessageBox.Ask($"You're on early version {Updater.Display(Updater.CurrentVersion)}. The app then downloads the public version and restarts into it. Things the early version added may be missing afterwards.", EarlyCard, Question, Yes, "Cancel");

            Step.Click += async (s, e) =>
            {
                if (EarlyAccess.WaitingForBrowser) EarlyAccess.CancelSignIn();
                else if (EarlyAccess.Paused && !await EarlyAccess.SignInAsync()) Warn();
            };

            SignOut.Click += async (s, e) =>
            {
                if (!MayLeave("Sign out?", "Sign out")) return;

                SignOut.IsEnabled = false; // the server gets a few seconds to hear about it

                try { await EarlyAccess.SignOutAsync(); }
                finally { SignOut.IsEnabled = true; Show(); }
            };

            // The page is built once and kept, so these are subscribed once
            EarlyAccess.Changed += () => Ui.Post(() => { Show(); Look(false); });
            Updater.Changed += () => Ui.Post(Show);

            // Shown again: names may be hidden now
            Loaded += (s, e) => Show();

            // Left: a sentence about a sign-in that did not happen has been read. One set while another page is open waits for the next visit.
            Unloaded += (s, e) => EarlyAccess.ForgetProblem();

            Rows.IsVisibleChanged += (s, e) => Look(true);
            AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, e) => Look(true)));

            Show();
        }

        /// <summary>The theme list, the most-used adjustments for the theme in use, and the way into the full editor.</summary>
        private void BuildAppearance(StackPanel Body)
        {
            StackPanel Themes = Section(Body, "Theme", "Pick a look. Changing a built-in theme makes your own copy of it, so the originals are always here to go back to.");
            WrapPanel Gallery = new WrapPanel { Margin = new Thickness(-4, 8, -4, 4) };

            Themes.Children.Add(Gallery);

            StackPanel Manage = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 10) };
            Button Rename = null, Delete = null;

            Button Tool(string Label, string Tip, Action Run)
            {
                Button Made = new Button { Content = Label, ToolTip = Tip, Margin = new Thickness(0, 0, 8, 0) };

                Made.Click += (s, e) =>
                {
                    try { Run(); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is Newtonsoft.Json.JsonException || x is InvalidDataException || x is FormatException)
                    {
                        MessageBox.Show($"That did not work.\n\n{x.Message}", "Themes", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };

                Manage.Children.Add(Made);

                return Made;
            }

            Tool("New", "Make a new theme that starts as a copy of the one in use", () =>
            {
                string Name = InputDialog.Ask("Name for the new theme:", "New theme", ThemeStore.UniqueName(ThemeStore.Current.BuiltIn ? "My theme" : ThemeStore.Current.Name + " copy"));

                if (!string.IsNullOrWhiteSpace(Name)) ThemeStore.Duplicate(ThemeStore.Current, Name);
            });

            Rename = Tool("Rename", "Rename the theme in use", () =>
            {
                string Name = InputDialog.Ask("New name:", "Rename theme", ThemeStore.Current.Name);

                if (!string.IsNullOrWhiteSpace(Name) && Name.Trim() != ThemeStore.Current.Name && !ThemeStore.Rename(ThemeStore.Current, Name))
                    MessageBox.Show("There is already a theme with that name.", "Rename theme", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });

            Delete = Tool("Delete", "Delete the theme in use", () =>
            {
                if (MessageBox.Show($"Delete the theme \"{ThemeStore.Current.Name}\"?\n\nThis cannot be undone.", "Delete theme", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    ThemeStore.Delete(ThemeStore.Current);
            });

            Tool("Import...", "Add a theme from a file someone shared with you", () =>
            {
                OpenFileDialog Picker = new OpenFileDialog { Title = "Import a theme", Filter = "Themes (*.ramtheme;*.json)|*.ramtheme;*.json|All files (*.*)|*.*" };

                if (Picker.ShowDialog(Window.GetWindow(this)) == true) ThemeStore.Import(Picker.FileName);
            });

            Tool("Export...", "Save the theme in use, with its pictures, as one file you can share", () =>
            {
                SaveFileDialog Picker = new SaveFileDialog { Title = "Export this theme", Filter = "Theme (*.ramtheme)|*.ramtheme", FileName = ThemeStore.Current.Name + ".ramtheme" };

                if (Picker.ShowDialog(Window.GetWindow(this)) == true)
                {
                    ThemeStore.Flush();
                    ThemeStore.Export(ThemeStore.Current, Picker.FileName);
                }
            });

            Themes.Children.Add(Manage);

            void ShowGallery()
            {
                Gallery.Children.Clear();

                foreach (ThemeDefinition Theme in ThemeStore.All)
                {
                    bool InUse = ReferenceEquals(Theme, ThemeStore.Current);

                    StackPanel Face = new StackPanel { Width = 112 };

                    Face.Children.Add(new Border { Height = 64, Child = ThemeForms.Preview(Theme) });
                    Face.Children.Add(new TextBlock { Text = Theme.Name, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                        FontWeight = InUse ? FontWeights.SemiBold : FontWeights.Normal });

                    Button Tile = new Button { Content = Face, Padding = new Thickness(6, 6, 6, 5), Margin = new Thickness(4), ToolTip = Theme.BuiltIn ? "Built-in theme" : "Your theme" };

                    System.Windows.Automation.AutomationProperties.SetName(Tile, Theme.Name);

                    if (InUse)
                    {
                        Tile.BorderThickness = new Thickness(2);
                        Tile.SetResourceReference(BorderBrushProperty, "AccentFillColorDefaultBrush");
                    }

                    Tile.Click += (s, e) => ThemeStore.Select(Theme);

                    Gallery.Children.Add(Tile);
                }

                Rename.IsEnabled = Delete.IsEnabled = !ThemeStore.Current.BuiltIn;
            }

            // Every adjustment (light/dark, accent, font, size, the window background and each part) is in the theme editor, so it is not repeated here.
            Button Advanced = new Button { Style = Shared("AccentButton"), ToolTip = "Light or dark, accent colour, font and size, the window background, and colours, pictures, borders and fonts for the sidebar, cards, buttons, lists, text, menus, widgets and more",
                Content = "Customize..." };

            Advanced.Click += (s, e) => ThemeEditorWindow.Open(Window.GetWindow(this));
            StackPanel Adjust = Section(Body, "Adjust this theme");

            Row(Adjust, "Customize this theme", "Light or dark, colours, fonts, size, the window background and every part of the interface.", Advanced);

            string[] Modes = { GifPlayer.InUse, GifPlayer.Always, GifPlayer.Never };
            ComboBox Gifs = new ComboBox { Width = 210, ItemsSource = new[] { "While this app is in use", "Always", "Never" }, SelectedIndex = Math.Max(0, Array.IndexOf(Modes, General.Get(GifPlayer.SettingKey))) };

            Gifs.SelectionChanged += (s, e) =>
            {
                if (Gifs.SelectedIndex < 0) return;

                General.Set(GifPlayer.SettingKey, Modes[Gifs.SelectedIndex]);
                AccountManager.SaveSettings();
                GifPlayer.LoadSetting();
            };

            System.Windows.Automation.AutomationProperties.SetName(Gifs, "Play GIFs");
            Row(Adjust, "Play GIFs", "For GIFs in your theme or in a Picture widget. Playing one uses some processor time, so by default it pauses while you are in another window.", Gifs);

            StackPanel Board = Section(Body, "Dashboard");

            Toggle(Board, "Open on the Dashboard", "Start on the widget dashboard instead of the account list.", General, "StartOnDashboard");

            Button OpenBoard = new Button { Content = "Open the Dashboard" };

            OpenBoard.Click += (s, e) => MainWindow.Instance.Navigate(AppPage.Dashboard);
            Row(Board, "Widgets", "Add, remove and arrange widgets with the Customize button on the Dashboard.", OpenBoard);

            ThemeStore.ListChanged += ShowGallery; // this page lives as long as the app, so this never needs removing

            ShowGallery();
        }

        private void BuildVersions(StackPanel Rows)
        {
            const string Caption = "Roblox versions";

            async void Fill()
            {
                Button Again = new Button { Content = "Check again", IsEnabled = false };

                Rows.Children.Clear();
                TextBlock State = Row(Rows, "Newest version", "Looking...", Again);
                Again.Click += (s, e) => Fill();

                try
                {
                    System.Threading.Tasks.Task<Version> Asking = RobloxChannel.LatestAsync();
                    RobloxVersions.Found Found = await System.Threading.Tasks.Task.Run(RobloxVersions.Look);
                    Version Newest = await Asking;
                    RobloxVersions.Installed Used = Found.Versions.Find(Each => Each.Used);

                    State.Text = (Newest == null ? "Roblox could not be asked." : Used?.Number == null ? $"{Newest}." : Used.Number >= Newest ? $"{Newest}. You are up to date." : $"{Newest}. Roblox installs it by itself at the next launch.")
                        + (Found.OtherLauncher == null ? string.Empty : $" {Found.OtherLauncher} opens Roblox on this PC, so it decides which version is used.");

                    foreach (RobloxVersions.Installed Each in Found.Versions)
                    {
                        StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal };
                        string Title = Each.Number == null ? Each.Name : $"Roblox {Each.Number}";

                        if (!Each.Used && Found.OtherLauncher == null)
                            Buttons.Children.Add(Action("Use", $"Use {Title}", () => MessageBox.Ask("Launches from this app and from the Roblox site will use it. If it is older than the version Roblox wants, Roblox updates again at the next launch.", Caption, $"Use {Title}?", "Use it", "Cancel"), () => RobloxVersions.Use(Each.Name)));

                        if (!Each.Used)
                            Buttons.Children.Add(Action("Delete", $"Delete {Title}", () => MessageBox.Ask($"This frees {Megabytes(Each.Size)} and can't be undone." + (Found.OtherLauncher == null ? " Launches use another version, so nothing changes for you." : string.Empty), Caption, $"Delete {Title}?", "Delete", "Cancel", MessageBoxIcon.Warning), () => RobloxVersions.Delete(Each.Name)));

                        Row(Rows, Title, (Each.Used ? "Used for launches  ·  " : string.Empty) + $"{Megabytes(Each.Size)}  ·  {Each.At:d}", Buttons);
                    }

                    if (Found.Leftovers > 0)
                        Row(Rows, "Unfinished updates", $"{Megabytes(Found.LeftoverSize)}  ·  not used by anything",
                            Action("Delete", "Delete unfinished updates", () => MessageBox.Ask($"This frees {Megabytes(Found.LeftoverSize)} and can't be undone. Roblox does not use these files.", Caption, "Delete what unfinished updates left behind?", "Delete", "Cancel", MessageBoxIcon.Warning), RobloxVersions.DeleteLeftovers));
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Could not list the Roblox versions: {x}");
                    State.Text = $"The Roblox versions could not be listed: {x.Message}";
                }

                Again.IsEnabled = true;
            }

            Button Action(string Text, string Name, Func<bool> Ask, Action Work)
            {
                Button Made = new Button { Content = Text, Margin = new Thickness(8, 0, 0, 0) };

                System.Windows.Automation.AutomationProperties.SetName(Made, Name);
                Made.Click += async (s, e) =>
                {
                    if (!Ask()) return;

                    Rows.IsEnabled = false; // one thing at a time

                    try { await System.Threading.Tasks.Task.Run(Work); }
                    catch (Exception x)
                    {
                        Program.Logger.Warn($"{Name} failed: {x.Message}");
                        MessageBox.Show(x.Message, Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }

                    Rows.IsEnabled = true;
                    Fill();
                };

                return Made;
            }

            string Megabytes(long Size) => $"{Math.Max(1, Size / 1024 / 1024):N0} MB";

            Fill();
        }

        private void BuildLaunching(StackPanel Body)
        {
            StackPanel Launch = Section(Body, "Launching accounts");

            Toggle(Launch, "Multi Roblox", "Lets more than one Roblox window be open at the same time, so you can play several accounts at once. Turned off, only one account can be in a game at a time.", General, "EnableMultiRbx", On =>
            {
                bool Works = AccountManager.Instance.UpdateMultiRoblox();

                if (!Works) MessageBox.Show(AccountManager.MultiRobloxBlocked, MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });

            const string UntilOpen = "AsyncJoin";

            NumberBox Delay = NumberFor(General, "AccountJoinDelay", 0, 60, 8);
            ComboBox Wait = new ComboBox { Width = 170, Margin = new Thickness(8, 0, 0, 0), ItemsSource = new[] { "seconds at most", "Until it has opened" }, SelectedIndex = General.Get<bool>(UntilOpen) ? 1 : 0 };
            StackPanel Between = new StackPanel { Orientation = Orientation.Horizontal };

            Wait.SelectionChanged += (s, e) =>
            {
                General.Set(UntilOpen, Wait.SelectedIndex == 1 ? "true" : "false");
                AccountManager.SaveSettings();
            };
            Between.Children.Add(Delay);
            Between.Children.Add(Wait);
            Row(Launch, "Wait between accounts", "When several accounts are launched, the next one starts as soon as the last one's Roblox window has opened, at least 2 seconds later. This is how long to wait for that window: up to this many seconds, or however long it takes. The seconds are also the pause before launches by scripts, schedules and auto rejoin.", Between);

            Number(Launch, "Launch in batches of", "When several accounts are launched, start this many, then pause so they can load before the next batch starts. 0 or 1 launches them all without a pause. With \"same server\" on, a long batched launch gives others time to fill that server.", General, "LaunchBatchSize", 0, 50, 0);
            NumberBox BatchPause = Number(Launch, "Pause between batches (seconds)", "How long each batch gets to load, counted from when its last account has started (and, with a wait between accounts, its Roblox window has opened).", General, "LaunchBatchPause", 5, 600, 30);
            ShowWhen(BatchPause, () => AccountManager.LaunchBatchSize >= 2);

            Toggle(Launch, "Name Roblox windows after their account", "Each Roblox window and its taskbar button show which account it is, for example \"Roblox - Main (Username)\". Turn this off if a macro or other tool can't find your Roblox window.", General, WindowNames.SettingKey,
                On => { WindowNames.LoadSetting(); PerformanceManager.Wake(); });

            Toggle(Launch, "Close the account's old client first", "Launching an account that is already in a game closes its running Roblox client before the new one opens.", General, "AutoCloseLastProcess");

            BuildWindowLayout(Section(Body, "Window layout", "Where each account's Roblox window goes when it opens."));

            BuildAntiAfk(Section(Body, "Anti-AFK", "Roblox disconnects a player after 20 minutes without input. This keeps every open Roblox window in the game while you are away or using other programs."));

            BuildVersions(Section(Body, "Roblox versions", "The versions of Roblox on this PC. Roblox leaves old ones behind when it updates, about 500 MB each."));

            StackPanel Client = Section(Body, "Advanced");

            ShowCardWhen(Client, AdvancedOr(() => !General.Get<bool>(RobloxBackground.SettingKey) || General.Has("CustomClientSettings") || General.Get("ServerRegionFormat") != AccountManager.DefaultRegionFormat));

            Toggle(Client, "Keep Roblox from running in the background", "Roblox can keep running next to the clock after its window closes, and start when Windows starts. It then takes over the next launch, so the manager can lose track of which window is which account. With this on, Roblox's own \"run in the background\" and \"start with Windows\" options are turned off whenever an account is launched, and a hidden Roblox left running is closed first when no other Roblox is open. Turning this off doesn't turn Roblox's options back on: change them in Roblox's own settings.", General, RobloxBackground.SettingKey);
            Text(Client, "Region format", "How a server's region is written in the Servers list. Fields such as <city> and <countryCode> come from ipwho.is, which is asked over https where each game server is.", General, "ServerRegionFormat", 220,
                Comment: "Visit https://ipwho.is to see available format options");

            StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Button Choose = new Button { Content = "Choose file..." };
            Button Clear = new Button { Content = "Clear", Margin = new Thickness(8, 0, 0, 0) };
            Buttons.Children.Add(Choose);
            Buttons.Children.Add(Clear);

            TextBlock State = Row(Client, "Custom ClientAppSettings", null, Buttons);

            void ShowCustom()
            {
                bool Active = General.Has("CustomClientSettings") && File.Exists(General.Get("CustomClientSettings"));

                State.Text = Active ? "In use: " + Path.GetFileName(General.Get("CustomClientSettings")) + "." : "Use your own ClientAppSettings.json for every launch.";
                State.Visibility = Visibility.Visible;
                Clear.IsEnabled = Active;
            }

            Choose.Click += (s, e) =>
            {
                Microsoft.Win32.OpenFileDialog Dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose a ClientAppSettings file", Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*" };

                if (Dialog.ShowDialog(Window.GetWindow(this)) != true) return;

                try
                {
                    string Picked = Path.GetFullPath(Dialog.FileName), Kept = Path.GetFullPath(Path.Combine(Program.DataFolder, "CustomClientAppSettings.json"));

                    if (!File.ReadAllText(Picked).TryParseJson(out Newtonsoft.Json.Linq.JObject Flags) || Flags == null)
                    {
                        MessageBox.Show("This file can't be used: what is in it is not valid JSON.", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    if (!string.Equals(Picked, Kept, StringComparison.OrdinalIgnoreCase)) // a copy, so it stays when the picked one is moved or deleted
                    {
                        AccountManager.AllowReplacing(Kept);
                        File.Copy(Picked, Kept, true);
                        AccountManager.AllowReplacing(Kept); // read-only is copied too, and another file could not be chosen later
                    }

                    General.Set("CustomClientSettings", Kept);
                    AccountManager.SaveSettings();
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Could not use a custom ClientAppSettings file: {x.Message}");
                    MessageBox.Show($"Could not use that file.\n\n{x.Message}", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }

                ShowCustom();
            };

            Clear.Click += (s, e) =>
            {
                General.Remove("CustomClientSettings");
                AccountManager.SaveSettings();

                ShowCustom();
            };

            ShowCustom();
        }

        private void BuildAntiAfk(StackPanel Rows)
        {
            NumberBox Every = null;
            ComboBox Key = null;
            CheckBox Script = null;
            Button Now = null;
            CheckBox On = null;
            TextBlock State = null;

            On = Toggle(Rows, "Keep accounts from being kicked for being idle",
                "Accounts connected to Account Control keep themselves awake from inside the game, without their window being touched. " +
                "Every other Roblox window is made see-through, given focus for about a fifth of a second and pressed, then put back as it was, " +
                "with the window you were using back in front. That only happens after you have left the keyboard and mouse alone for 3 seconds (or, if you never stop, when a window has gone 17 minutes without input), and never while a full-screen program is in front. " +
                "The key presses count as using the PC, so while a Roblox window gets them Windows will not lock, turn the screen off or sleep on its own.",
                General, AntiAfk.SettingKey, Enabled => { AntiAfk.LoadSetting(); ShowStatus(); });

            Every = Number(Rows, "Press every (minutes)", $"Roblox kicks after 20 minutes, so anything up to {AntiAfk.MaxMinutes} works.", General, AntiAfk.MinutesKey, AntiAfk.MinMinutes, AntiAfk.MaxMinutes, AntiAfk.DefaultMinutes,
                Value => AntiAfk.LoadSetting());

            string[] Names = { "Turn the camera a little and back", "Jump" };
            Key = new ComboBox { Width = 230, ItemsSource = Names, SelectedIndex = Enum.TryParse(General.Get(AntiAfk.KeyKey), true, out AntiAfk.NudgeKey Saved) && Enum.IsDefined(Saved) ? (int)Saved : 0 };
            Key.SelectionChanged += (s, e) =>
            {
                General.Set(AntiAfk.KeyKey, ((AntiAfk.NudgeKey)Math.Max(0, Key.SelectedIndex)).ToString());
                AccountManager.SaveSettings();
                AntiAfk.LoadSetting();
            };
            Row(Rows, "Key to press", "The camera uses the left and right arrow keys. Jump uses the space bar.", Key);

            Script = Toggle(Rows, "Let Account Control keep its accounts awake", "Needs the Hive.lua from \"Get Hive.lua\" (Account Control page, Settings tab) made by this version or later. Accounts with an older copy get the key press instead.",
                General, AntiAfk.UseScriptKey, Enabled => AntiAfk.LoadSetting());
            Script.IsChecked = !General.Has(AntiAfk.UseScriptKey) || General.Get<bool>(AntiAfk.UseScriptKey);

            Now = new Button { Content = "Press now" };
            Now.Click += (s, e) => AntiAfk.NudgeNow();
            State = Row(Rows, "Status", null, Now);

            void ShowStatus()
            {
                State.Text = AntiAfk.Status;
                State.Visibility = Visibility.Visible;
            }

            AntiAfk.StatusChanged += () => Dispatcher.BeginInvoke(new Action(ShowStatus)); // this page lives as long as the app

            ShowStatus();

            bool Active() => On.IsChecked == true;

            ShowWhen(Every, Active);
            ShowWhen(Key, Active);
            ShowWhen(Script, () => Active() && AccountControlUsed);
            ShowWhen(Now, Active);
        }

        private void BuildWindowLayout(StackPanel Layout)
        {
            string[] Names = { "Off", "Remember positions", "Grid: fill each row", "Fit all on screen" };

            // The second one is a setting of its own (WatcherControl.RememberPositions): a layout decides where windows go when both are on
            int Now() => WindowArranger.Mode switch { WindowLayoutMode.Grid => 2, WindowLayoutMode.Fit => 3, _ => WatcherControl.RememberPositions ? 1 : 0 };

            ComboBox Mode = new ComboBox { Width = 180, ItemsSource = Names, SelectedIndex = Now() };

            Row(Layout, "Layout", "Remember positions puts each account's window back where it last was. Grid gives every window the same size and puts as many in a row as fit, then starts the next row. Fit all shrinks them so they all fit on the screen together.", Mode);

            NumberBox Width = Number(Layout, "Window width", null, General, "WindowLayoutWidth", 100, 10000, WindowArranger.DefaultWidth);
            NumberBox Height = Number(Layout, "Window height", null, General, "WindowLayoutHeight", 100, 10000, WindowArranger.DefaultHeight);

            NumberBox Screen = Number(Layout, "Screen", "1 is your main screen; the others are numbered left to right.", General, "WindowLayoutScreen", 1, Math.Max(WindowArranger.Screens().Count, WindowArranger.ScreenNumber), 1);
            NumberBox Gap = Number(Layout, "Gap between windows (pixels)", null, General, "WindowLayoutGap", 0, 200, 0);

            Button Arrange = new Button { Content = "Arrange now" };
            Arrange.Click += (s, e) => WindowArranger.ArrangeAll();
            Row(Layout, "Open windows", "Puts every Roblox window that is already open into the layout.", Arrange);

            ShowWhen(Width, () => WindowArranger.Mode == WindowLayoutMode.Grid);
            ShowWhen(Height, () => WindowArranger.Mode == WindowLayoutMode.Grid);
            ShowWhen(Screen, () =>
            {
                int Count = WindowArranger.Screens().Count; // one can be plugged in at any time

                if (Count > Screen.Maximum) Screen.Maximum = Count;

                return WindowArranger.Enabled && Count > 1;
            });
            ShowWhen(Gap, () => WindowArranger.Enabled);
            ShowWhen(Arrange, () => WindowArranger.Enabled);

            Mode.SelectionChanged += (s, e) =>
            {
                bool WasOff = !WindowArranger.Enabled;

                General.Set("WindowLayout", (Mode.SelectedIndex switch { 2 => WindowLayoutMode.Grid, 3 => WindowLayoutMode.Fit, _ => WindowLayoutMode.Off }).ToString());
                WatcherControl.RememberPositions = Mode.SelectedIndex == 1; // saves both

                if (WasOff && WindowArranger.Enabled) WindowArranger.Reset();

                ShowWhatApplies();
            };
        }

        private void BuildHotkeys(StackPanel Body)
        {
            StackPanel Rows = Section(Body, "Hotkeys", "Keys that work in any program, also while you are in a game. Click a box and press the keys; Backspace clears it.");
            Action ShowAll = null;

            void Add(HotkeyAction Action, string Title, string About)
            {
                string Key = Hotkeys.KeyOf(Action);
                TextBox Box = new TextBox { Width = 170, IsReadOnly = true, IsReadOnlyCaretVisible = false, ContextMenu = null, AllowDrop = false, TextAlignment = TextAlignment.Center };

                System.Windows.Automation.AutomationProperties.SetName(Box, Title);
                InputMethod.SetIsInputMethodEnabled(Box, false);

                TextBlock Hint = Row(Rows, Title, About, Box);

                void Show()
                {
                    string Saved = General.Get(Key);

                    Box.Text = Hotkeys.TryParse(Saved, out ModifierKeys Modifiers, out Key Pressed) ? Hotkeys.Format(Modifiers, Pressed) : "Not set";
                    Hint.Text = Hotkeys.IsRefused(Action) ? "Not working: another program, or another hotkey here, already uses these keys. Pick others." : About;
                    Hint.Visibility = Hint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                bool Choosing = false;         // between a click (or Enter) on the box and the new keys being let go
                Key Chosen = System.Windows.Input.Key.None;

                // Not simply while the box has the focus: it can get that back by itself when the window is opened again, and the hotkeys would be off without anyone knowing
                void Begin()
                {
                    if (Choosing) return;

                    Choosing = true;
                    Chosen = System.Windows.Input.Key.None;
                    Hotkeys.Pause(); // so the keys pressed here don't set off a hotkey
                    Box.Text = "Press keys...";
                }

                void End()
                {
                    if (!Choosing) return;

                    Choosing = false;
                    Hotkeys.Apply();
                    ShowAll();
                }

                void Save(string Value)
                {
                    General.Set(Key, Value); // null removes it
                    AccountManager.SaveSettings();
                }

                Box.PreviewMouseLeftButtonUp += (s, e) => { if (Box.IsKeyboardFocused) Begin(); };
                Box.LostKeyboardFocus += (s, e) => End();

                Box.PreviewKeyDown += (s, e) =>
                {
                    Key Pressed = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
                    ModifierKeys Modifiers = Keyboard.Modifiers;

                    if (Pressed == System.Windows.Input.Key.Tab && (Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None) return; // moves on, as in any box
                    if (Pressed == System.Windows.Input.Key.F4 && Modifiers == ModifierKeys.Alt) return;

                    if (!Choosing)
                    {
                        if (Modifiers == ModifierKeys.None && (Pressed == System.Windows.Input.Key.Enter || Pressed == System.Windows.Input.Key.Space)) { e.Handled = true; Begin(); }
                        return;
                    }

                    e.Handled = true;

                    if (Chosen != System.Windows.Input.Key.None || e.IsRepeat) return; // already chosen: waiting for the keys to be let go
                    if (Pressed == System.Windows.Input.Key.Escape) { End(); return; }
                    if (Modifiers == ModifierKeys.None && (Pressed == System.Windows.Input.Key.Back || Pressed == System.Windows.Input.Key.Delete)) { Save(null); End(); return; }

                    string Problem = Hotkeys.WhyNot(Modifiers, Pressed) ?? (Hotkeys.TypesText(Modifiers, Pressed) ? "Those keys type a character" : null);
                    string Text = Hotkeys.Format(Modifiers, Pressed);

                    if (Problem == null && Array.Exists(Hotkeys.Actions, Other => Other != Action && General.Get(Hotkeys.KeyOf(Other)) == Text)) Problem = "Already used above or below";

                    if (Problem != null) { Box.Text = Problem == "Press a key" ? "Press keys..." : Problem; return; }

                    Save(Text);
                    Box.Text = Text;
                    Chosen = Pressed;
                };

                // Set only once the key is up: held down, it could count as the first press of the new hotkey (a panic stop closes every game)
                Box.PreviewKeyUp += (s, e) => { if (Choosing && Chosen != System.Windows.Input.Key.None && Keyboard.IsKeyUp(Chosen)) End(); };

                ShowAll += Show;
            }

            Add(HotkeyAction.PanicStop, "Panic stop", "Closes every Roblox at once, without asking. Also stops accounts still launching, running scripts and Account Control. Nothing is launched again until you launch something yourself.");
            Add(HotkeyAction.LaunchSelected, "Launch selected accounts", "The same as Join on the Accounts page.");
            Add(HotkeyAction.ShowWindow, "Show or hide this window", null);

            ShowAll();
        }

        private void BuildPhone(StackPanel Body)
        {
            const string Title = "Phone control";

            StackPanel Rows = Section(Body, Title, "Use your phone as a remote: see which accounts are in a game, launch presets or accounts, close games, watch Account Control and press the panic stop. The phone never gets cookies or passwords.");

            CheckBox On = Switch(false);
            TextBlock State = Row(Rows, "Let paired phones control the app", string.Empty, On);

            Button Setup = new Button { Content = "Set up..." };
            TextBlock SetupHint = Row(Rows, "Setup", string.Empty, Setup);

            Button Add = new Button { Content = "Add a phone..." };
            TextBlock AddHint = Row(Rows, "Phones", string.Empty, Add);

            CheckBox Scripts = Switch(General.Get<bool>(PhoneApi.ScriptsKey));

            Row(Rows, "Let paired phones run scripts", "Adds running Lua on your accounts, and starting and stopping the scripts that run in this app (Account Control, Scripts), to the phone. Leave it off unless you use it: whoever holds a paired phone can then do with your accounts what a script can.", Scripts);

            Scripts.Click += (s, e) =>
            {
                General.Set(PhoneApi.ScriptsKey, (Scripts.IsChecked == true).ToString().ToLowerInvariant());
                AccountManager.SaveSettings();
            };

            StackPanel List = new StackPanel();

            Rows.Children.Add(List);

            string WallChecked = null; // the firewall rule that was last asked about
            bool? WallThere = null;    // and whether it is there; null while that is not known

            void Show()
            {
                System.Collections.Generic.List<PairedPhone> Phones = PhoneControl.Look(out bool Wanted, out bool Running, out bool Anywhere, out string Address, out string Problem);
                bool Known = PhoneControl.HasSetup;

                On.IsChecked = Wanted;

                State.Text = !Wanted ? "Off. Nothing is listening and it uses no memory." :
                    Problem != null ? Problem :
                    !Running ? "Starting..." :
                    Address != null ? $"On. Paired phones open {Address}" :
                    Anywhere ? "On, but Tailscale was not found on this PC. Install it from tailscale.com and sign in." : "On, but this PC is not connected to a home network.";
                State.Visibility = Visibility.Visible;

                // One line for how it is set up, and what is still missing
                PhoneControl.LookTrusted(out bool Trusted, out string Name, out string Why, out _);

                ShowRow(Add, Known || Phones.Count > 0);
                ShowRow(Scripts, Known || Phones.Count > 0);

                Setup.Content = Known ? "Change..." : "Set up...";
                SetupHint.Text = !Known ? "A few questions, then your phone scans a code. Takes a minute or two." :
                    (Anywhere ? "Anywhere, with Tailscale" : "Home Wi-Fi only") +
                    (!Anywhere ? string.Empty : Name != null ? "  ·  installs on the phone like an app" : Trusted ? "  ·  trusted address: " + (!Running ? "used when it is on" : Why ?? "asking Tailscale...") : "  ·  without a trusted address, so the phone warns once") +
                    (Wanted && WallThere == false && PhoneControl.Supported ? "  ·  the Windows Firewall rule is missing: choose Change" : string.Empty);
                SetupHint.Visibility = Visibility.Visible;

                Add.IsEnabled = Running && Address != null && Phones.Count < PhoneControl.MaxPhones;
                AddHint.Text = Phones.Count == 0 ? "No phone is paired yet." : Phones.Count >= PhoneControl.MaxPhones ? $"{PhoneControl.MaxPhones} phones are paired, which is the most. Remove one to add another." : $"Each phone has its own key. Remove a phone here and it is locked out at once. A phone that is not used for {PhoneControl.UnusedLife.TotalDays:0} days is removed by itself.";
                AddHint.Visibility = Visibility.Visible;

                List.Children.Clear();

                foreach (PairedPhone Each in Phones)
                {
                    Button Remove = new Button { Content = "Remove" };
                    string Id = Each.Id, Name2 = Each.Name;

                    Remove.Click += (s, e) =>
                    {
                        if (MessageBox.Ask($"{Name2} will no longer be able to open the remote page until it is paired again.", Title, $"Remove {Name2}?", "Remove", "Cancel", MessageBoxIcon.Warning)) PhoneControl.Remove(Id);
                    };

                    bool First = List.Children.Count == 0;

                    Row(List, Name2, $"Paired {Each.Added.ToLocalTime():d}  ·  last used {Each.LastSeen.ToLocalTime():g}", Remove);

                    if (First) List.Children.Insert(0, new Border { Style = Shared("Divider"), Margin = new Thickness(0) }); // Row draws the line above every row but a panel's first
                }

                // Whether Windows lets phones through, asked off the interface's thread: it takes a moment to answer
                if (!Wanted) return;

                int Port = PhoneControl.Port;
                string Rule = PhoneFirewall.RuleName(Port, Anywhere);

                if (Rule == WallChecked) return;

                WallChecked = Rule;
                WallThere = null;

                Task.Run(() => PhoneFirewall.Exists(Port, Anywhere)).ContinueWith(Found => Ui.Post(() =>
                {
                    if (Rule != WallChecked) return; // asked about another one since

                    WallThere = Found.Status == TaskStatus.RanToCompletion && Found.Result;

                    Show();
                }));
            }

            void Guide()
            {
                PhoneSetupDialog.Run(Window.GetWindow(this));

                WallChecked = null; // it may have added the rule
                Show();
            }

            On.Click += async (s, e) =>
            {
                bool Wanted = On.IsChecked == true;

                // The first time, turning it on is the guided setup
                if (Wanted && !PhoneControl.HasSetup)
                {
                    On.IsChecked = false;
                    Guide();
                    return;
                }

                // Its firewall rule first, if that has gone missing: Windows would otherwise ask in its own, wider way
                if (Wanted && PhoneControl.Supported)
                {
                    int Port = PhoneControl.Port;
                    bool Far = PhoneControl.Anywhere;

                    On.IsEnabled = false;

                    try { await Task.Run(() => { if (!PhoneFirewall.Exists(Port, Far)) PhoneFirewall.Add(Port, Far); }); }
                    catch (Exception x) { Program.Logger.Error($"Phone control: the firewall rule could not be checked: {x.Message}"); }
                    finally { On.IsEnabled = true; }

                    WallChecked = null;
                }

                PhoneControl.SetOn(Wanted);
                Show();
            };

            Setup.Click += (s, e) => Guide();

            Add.Click += (s, e) =>
            {
                string Added = PhonePairDialog.Ask(Window.GetWindow(this));

                if (Added != null) MessageBox.Show($"{Added} can now open the remote page. Add it to the phone's home screen to find it again.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            PhoneControl.Changed += () => Ui.Post(Show); // the page is built once and kept, so this is subscribed once

            // The address comes from the network, which tells nobody when it changes: looked at again each time this comes on screen
            Rows.IsVisibleChanged += (s, e) => { if (Rows.IsVisible) { WallChecked = null; Show(); } };

            Show();
        }

        private void BuildAlerts(StackPanel Body)
        {
            StackPanel Rows = Section(Body, "Discord alerts", "Sends a message to your own Discord channel when something happens to an account. In Discord: channel settings, Integrations, Webhooks, New Webhook, Copy Webhook URL.");

            StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Button Set = new Button { Content = "Set webhook..." };
            Button Test = new Button { Content = "Send test", Margin = new Thickness(8, 0, 0, 0) };
            Button Remove = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0) };
            Buttons.Children.Add(Set);
            Buttons.Children.Add(Test);
            Buttons.Children.Add(Remove);

            TextBlock State = Row(Rows, "Discord webhook", string.Empty, Buttons);
            bool Testing = false;

            CheckBox[] Kinds =
            {
                Toggle(Rows, "An account crashes", null, AccountManager.Alerts, ClientAlerts.CrashKey, On => ClientAlerts.LoadSetting()),
                Toggle(Rows, "An account is disconnected", "Kicked, connection lost, idle too long or the server closed. Told about 30 seconds later, and only while the Roblox Watcher is on (Watcher tab).", AccountManager.Alerts, ClientAlerts.DisconnectKey, On => ClientAlerts.LoadSetting()),
                Toggle(Rows, "The manager closes or restarts an account", "By the Watcher, or by Performance Mode when it uses too much memory.", AccountManager.Alerts, ClientAlerts.ClosedKey, On => ClientAlerts.LoadSetting()),
                Toggle(Rows, "An account is signed out", "Roblox no longer accepts its cookie, so it needs to sign in again.", AccountManager.Alerts, ClientAlerts.SignedOutKey, On => ClientAlerts.LoadSetting())
            };

            // The one alert this PC can not send itself: our server sends it when the PC stops answering (see PcWatch)
            Action Refresh = null; // Show, once everything it touches exists
            CheckBox Watch = Toggle(Rows, "This PC stops responding", "Turned off, frozen, crashed or without internet. A PC that is gone can't say so, so our server does: while this is on, the server keeps your webhook's address and this PC's name, and nothing else. Turning it off erases them there. Closing the app yourself is not reported; a PC that goes to sleep is.", AccountManager.Alerts, PcWatch.SettingKey, On => { PcWatch.Apply(); Refresh?.Invoke(); });
            NumberBox WatchAfter = Number(Rows, "Minutes without contact", "How long the server waits before it tells you.", AccountManager.Alerts, PcWatch.MinutesKey, PcWatch.LeastMinutes, PcWatch.MostMinutes, PcWatch.DefaultMinutes, Minutes => PcWatch.Apply());
            Button WatchTest = new Button { Content = "Send test" };
            TextBlock WatchState = Row(Rows, "PC watch", PcWatch.Status, WatchTest);
            bool WatchTesting = false;

            WatchTest.Click += async (s, e) =>
            {
                WatchTesting = true;
                Refresh?.Invoke();

                string Failed = "The test could not be sent.";

                try { Failed = await PcWatch.Test(); }
                catch (Exception x) { Program.Logger.Error($"The PC watch test failed: {x.GetType().Name}"); }

                WatchTesting = false;
                Refresh?.Invoke();
                WatchState.Text = Failed ?? "Sent through the server. Check your Discord channel.";
            };
            PcWatch.StatusChanged += () => Ui.Post(() => Refresh?.Invoke());

            void Show()
            {
                bool Has = ClientAlerts.HasWebhook;

                WatchTest.IsEnabled = !WatchTesting;
                WatchState.Text = WatchTesting ? "Sending..." : PcWatch.Status;
                WatchState.Visibility = Visibility.Visible;

                State.Text = Testing ? "Sending..." : ClientAlerts.Status;
                State.Visibility = Visibility.Visible;
                Set.IsEnabled = !Testing;
                Test.IsEnabled = Has && !Testing;
                Remove.IsEnabled = !Testing && AccountManager.Alerts.Has(ClientAlerts.WebhookKey);

                ShowWhatApplies();
            }

            Refresh = Show;

            // Nothing to choose until there is somewhere to send it
            foreach (CheckBox Kind in Kinds) ShowWhen(Kind, () => ClientAlerts.HasWebhook);
            ShowWhen(Watch, () => ClientAlerts.HasWebhook);
            ShowWhen(WatchAfter, () => ClientAlerts.HasWebhook && Watch.IsChecked == true);
            ShowWhen(WatchTest, () => ClientAlerts.HasWebhook && Watch.IsChecked == true);

            Set.Click += (s, e) =>
            {
                string Given = InputDialog.Ask("Paste the webhook URL. Anyone who has it can post to your channel, so it is saved encrypted and never shown again.", "Discord webhook", "", InputKind.Password, "Save");

                if (string.IsNullOrWhiteSpace(Given)) return;

                if (!ClientAlerts.SetWebhook(Given))
                    MessageBox.Show("That is not a Discord webhook URL. It starts with https://discord.com/api/webhooks/", "Discord webhook", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            Test.Click += async (s, e) =>
            {
                Testing = true;
                Show();

                string Failed = "The test could not be sent.";

                try { Failed = await ClientAlerts.Test(); }
                catch (Exception x) { Program.Logger.Error($"The Discord test failed: {x.GetType().Name}"); }

                Testing = false;
                Show();

                if (Failed == null) State.Text = "Sent. Check your Discord channel.";
                else State.Text = Failed;
            };
            Remove.Click += (s, e) => ClientAlerts.SetWebhook(null);

            ClientAlerts.StatusChanged += () => Ui.Post(Show); // the page is built once and kept, so this is subscribed once

            Show();
        }

        private void BuildWatcher(StackPanel Body)
        {
            StackPanel Main = Section(Body, "Roblox Watcher", "Keeps an eye on running Roblox clients through their log files and can close the ones that are stuck or misbehaving.");

            CheckBox Enabled = Switch(WatcherControl.Enabled);
            Enabled.Click += (s, e) =>
            {
                try
                {
                    Enabled.IsChecked = WatcherControl.SetEnabled(Enabled.IsChecked == true);
                    ShowWhatApplies();
                }
                catch (Exception x)
                {
                    Enabled.IsChecked = WatcherControl.Enabled;

                    MessageBox.Show($"Could not start the watcher.\n\n{x.Message}", "Roblox Watcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            Row(Main, "Enable Roblox Watcher", "Reads the log of every open Roblox. The rules for closing one, rejoining after a lost connection and Discord alerts about disconnects need it.", Enabled);

            StackPanel Close = Section(Body, "Close Roblox when");

            Toggle(Close, "The beta home menu is detected", "Closes a client that has dropped out of the game to Roblox's home screen.", Watcher, "ExitOnBeta");
            CheckBox NoConnection = Toggle(Close, "There is no connection to the server", "Closes a client that was kicked, lost its connection or never got into a game, once that has lasted for the time you set.", Watcher, "ExitIfNoConnection", On =>
            {
                if (On && !Watcher.Has("NoConnectionTimeout")) // the timeout only counts once it has been saved
                {
                    Watcher.Set("NoConnectionTimeout", "60");
                    AccountManager.SaveSettings();
                }
            });
            NumberBox After = Number(Close, "Disconnected for (seconds)", "A client that was in a game always gets at least 30 seconds, so a teleport is never mistaken for a lost connection.", Watcher, "NoConnectionTimeout", 10, 3600, 60);
            CheckBox Rejoin = Toggle(Close, "Rejoin after that", "Launches the account again, if it was in a game and has \"Rejoin if Roblox Crashes\" ticked (right-click it). Roblox also disconnects an account that is opened on another device: rejoining would then disconnect that device, up to 3 times in 15 minutes.", Watcher, "RejoinAfterNoConnection");

            ShowWhen(After, () => NoConnection.IsChecked == true);
            ShowWhen(Rejoin, () => NoConnection.IsChecked == true);

            CheckBox LowMemory = Toggle(Close, "Its memory is too low", "A client using very little memory has usually crashed or frozen.", Watcher, "CloseRbxMemory", On => ClientWatcher.CloseIfMemoryLow = On);
            ShowWhen(Number(Close, "Less than (MB)", null, Watcher, "MemoryLowValue", 20, 1000, 200, Value => ClientWatcher.LeastMemoryMB = (int)Value), () => LowMemory.IsChecked == true);

            StackPanel Other = Section(Body, "Other");

            Toggle(Other, "Ignore clients that were already open", "Clients that were running before the account manager started are left alone.", Watcher, "IgnoreExistingProcesses",
                On => ClientWatcher.IgnoreExistingProcesses = On);

            ShowCardWhen(Close, () => WatcherControl.Enabled);
            ShowCardWhen(Other, () => WatcherControl.Enabled);
        }

        /// <summary>Roblox's own log and cache files: on the General tab, since everyone may need to clear the cache, watcher or not.</summary>
        private void BuildRobloxFiles(StackPanel Rows)
        {
            StackPanel LogButtons = new StackPanel { Orientation = Orientation.Horizontal };
            Button Logs = new Button { Content = "Open folder" };
            Button ClearLogs = new Button { Content = "Clear", Margin = new Thickness(8, 0, 0, 0) };
            LogButtons.Children.Add(Logs);
            LogButtons.Children.Add(ClearLogs);

            Logs.Click += (s, e) =>
            {
                string Folder = RobloxCache.LogsFolder;

                if (Directory.Exists(Folder)) Process.Start("explorer.exe", $"\"{Folder}\"");
                else MessageBox.Show("Roblox has not written any logs on this PC yet.", "Roblox logs", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            ClearLogs.Click += (s, e) => RunClear(ClearLogs, "Clear Roblox logs",
                () => MessageBox.Show("Delete Roblox's log files?\n\nLogs of Roblox windows that are still open are kept.", "Clear Roblox logs", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes,
                RobloxCache.ClearLogs, "log files");
            Row(Rows, "Roblox logs", "Roblox's own log files, which the Roblox Watcher reads.", LogButtons);

            // On demand here; the sidebar card offers the same clear by itself once the cache is large. Both ask the same question.
            Button ClearCache = new Button { Content = "Clear" };
            ClearCache.Click += (s, e) => RunClear(ClearCache, "Clear Roblox cache", () => MainWindow.ConfirmClearCache(false), RobloxCache.ClearCache, "cache files");
            Row(Rows, "Roblox cache", "Frees disk space, can fix games that load broken textures or sounds, and may improve performance slightly.", ClearCache);

            Toggle(Rows, "Tell me when the cache is large", "Shows a card in the sidebar offering to clear the cache once it is over 2 GB.", General, "CacheWarning", On =>
            {
                if (On) MainWindow.Instance?.CheckCacheSize();
                else MainWindow.Instance?.HideCacheNotice();
            });
        }

        /// <summary>Asks, then runs a clear on a background thread and says what it freed.</summary>
        private static async void RunClear(Button Source, string Title, Func<bool> Confirm, Func<RobloxCache.Result> Clear, string What)
        {
            if (!Confirm()) return;

            object Content = Source.Content;
            Source.IsEnabled = false;
            Source.Content = "Clearing...";

            try
            {
                RobloxCache.Result R = await System.Threading.Tasks.Task.Run(Clear);

                string Message = R.FilesDeleted == 0 && R.FilesSkipped == 0
                    ? $"There were no {What} to delete."
                    : $"Deleted {R.FilesDeleted} {What}, freeing {RobloxCache.FormatSize(R.BytesFreed)}.";
                if (R.FilesSkipped > 0) Message += $"\n\n{R.FilesSkipped} files are in use and were kept. Close Roblox and clear again to remove them.";

                Program.Logger.Info($"{Title}: deleted {R.FilesDeleted} files ({R.BytesFreed} bytes), skipped {R.FilesSkipped}");
                if (Clear == RobloxCache.ClearCache) MainWindow.Instance?.HideCacheNotice();
                MessageBox.Show(Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception x)
            {
                MessageBox.Show($"That did not work.\n\n{x.Message}", Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                Source.Content = Content;
                Source.IsEnabled = true;
            }
        }

        private void BuildDeveloper(StackPanel Body)
        {
            StackPanel Mode = Section(Body, "Developer");

            Toggle(Mode, "Developer mode", "Adds a Developer menu to the account list's right-click menu, and opening any address with an account's browser.", Developer, "DevMode");

            StackPanel Launch = Section(Body, "Launch options", "These last until the account manager is closed.");

            CheckBox Teleport = Switch(AccountManager.IsTeleport);
            Teleport.Click += (s, e) => AccountManager.IsTeleport = Teleport.IsChecked == true;
            Row(Launch, "Launch as a teleport", "Tells Roblox the join is a teleport from another place.", Teleport);

            StackPanel Server = Section(Body, "Local web server", "Lets other programs on this PC control the account manager. The web server and its port need a restart to change.");

            Toggle(Server, "Enable the web server", null, Developer, "EnableWebServer",
                On => MessageBox.Show("The web server is turned on or off the next time the app starts.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information));
            Number(Server, "Port", null, WebServer, "WebServerPort", 1, 65535, 7963);

            TextBox Password = null;

            Password = Text(Server, "Password", "Every request except /Running must send it, and it also locks Account Control (Hive). At least 6 characters: letters, numbers and spaces only. Do not reuse a real password." + (WebPassword.IsUnreadable ? " The saved one can't be read on this PC or Windows account: set it again." : string.Empty), WebPassword.Value, 220, Value =>
            {
                string Cleaned = Regex.Replace(Value, "[^0-9a-zA-Z ]", string.Empty);

                if (Cleaned == Value)
                {
                    WebPassword.Value = Value.Trim(); // spaces at the ends are lost in a web request. The box keeps them: more may be typed after one
                    return;
                }

                int Caret = Math.Max(0, Password.CaretIndex - (Value.Length - Cleaned.Length));

                Password.Text = Cleaned; // comes straight back through here, clean, and is saved then
                Password.CaretIndex = Math.Min(Caret, Cleaned.Length);
            });

            Toggle(Server, "Allow GetCookie", "Hands out account cookies. Anything that can reach the web server can then take over your accounts.", WebServer, "AllowGetCookie");
            Toggle(Server, "Allow GetAccounts", null, WebServer, "AllowGetAccounts");
            Toggle(Server, "Allow LaunchAccount", null, WebServer, "AllowLaunchAccount");
            Toggle(Server, "Allow account modification methods", null, WebServer, "AllowAccountEditing");
            Toggle(Server, "Allow external connections", "Accept requests from other devices on your network, not just this PC.", WebServer, "AllowExternalConnections",
                On => MessageBox.Show("Restart Flam's Account Manager to apply this.\n\nThe first time, Windows asks once for administrator permission to let the web server listen on its port; the app itself does not run as administrator.", "Flam's Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        #endregion

        #region Row builders

        private Style Shared(string Key) => (Style)FindResource(Key);

        /// <summary>Adds a titled card to a tab and returns the panel its rows go into.</summary>
        private StackPanel Section(StackPanel Body, string Title, string About = null)
        {
            Body.Children.Add(new TextBlock { Text = Title, Style = Shared("SectionTitle"), Margin = new Thickness(2, Body.Children.Count == 0 ? 0 : 20, 0, About == null ? 8 : 2) });

            if (About != null) Body.Children.Add(new TextBlock { Text = About, Style = Shared("Hint"), Margin = new Thickness(2, 0, 0, 8) });

            StackPanel Rows = new StackPanel();

            Body.Children.Add(new Border { Style = Shared("Card"), Padding = new Thickness(16, 4, 16, 4), Child = Rows });

            return Rows;
        }

        /// <summary>Adds one setting: its name and explanation on the left, its control on the right. Returns the explanation's text block.</summary>
        private TextBlock Row(StackPanel Rows, string Title, string About, FrameworkElement Control)
        {
            if (Rows.Children.Count > 0) Rows.Children.Add(new Border { Style = Shared("Divider"), Margin = new Thickness(0) });

            DockPanel Line = new DockPanel { Style = Shared("SettingRow") };

            Control.VerticalAlignment = VerticalAlignment.Center;
            Control.Margin = new Thickness(20, 0, 0, 0);
            DockPanel.SetDock(Control, Dock.Right);
            Line.Children.Add(Control);

            StackPanel Words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 9, 0, 9) };
            TextBlock Hint = new TextBlock { Text = About ?? string.Empty, Style = Shared("Hint"), Margin = new Thickness(0, 1, 0, 0), Visibility = About == null ? Visibility.Collapsed : Visibility.Visible };

            Words.Children.Add(new TextBlock { Text = Title, Style = Shared("FieldLabel"), TextWrapping = TextWrapping.Wrap });
            Words.Children.Add(Hint);
            Line.Children.Add(Words);

            Rows.Children.Add(Line);

            return Hint;
        }

        /// <summary>Shows or hides a setting added with <see cref="Row"/>, with the line above it (so not a card's first setting).</summary>
        private static void ShowRow(FrameworkElement Control, bool Shown)
        {
            UIElement Line = (UIElement)Control.Parent;
            UIElementCollection Rows = ((StackPanel)((FrameworkElement)Line).Parent).Children;

            Line.Visibility = Rows[Rows.IndexOf(Line) - 1].Visibility = Shown ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Shows a setting only while it can do something. Not for a card's first setting.</summary>
        private void ShowWhen(FrameworkElement Control, Func<bool> Applies) => Apply(() => ShowRow(Control, Applies()));

        /// <summary>The same for a whole card, with its title.</summary>
        private void ShowCardWhen(StackPanel Rows, Func<bool> Applies) => Apply(() =>
        {
            Border Card = (Border)Rows.Parent;
            UIElementCollection All = ((StackPanel)Card.Parent).Children;

            Card.Visibility = Applies() ? Visibility.Visible : Visibility.Collapsed;

            for (int i = All.IndexOf(Card) - 1; i >= 0 && All[i] is TextBlock Words; i--) Words.Visibility = Card.Visibility;
        });

        private void Apply(Action Show)
        {
            (Applying ??= new List<Action>()).Add(Show);

            Show();
        }

        // The theme gives a check box room for a caption; a bare one in a row has none.
        private static CheckBox Switch(bool On) => new CheckBox { IsChecked = On, MinWidth = 0, Padding = new Thickness(0) };

        /// <summary>An on/off setting stored as true/false.</summary>
        private CheckBox Toggle(StackPanel Rows, string Title, string About, SettingsGroup Store, string Key, Action<bool> Changed = null)
        {
            CheckBox Box = Switch(Store.Get<bool>(Key));

            Box.Click += (s, e) =>
            {
                bool On = Box.IsChecked == true;

                Store.Set(Key, On ? "true" : "false");
                AccountManager.SaveSettings();

                Changed?.Invoke(On);
                ShowWhatApplies();
            };

            Row(Rows, Title, About, Box);

            return Box;
        }

        private static NumberBox NumberBoxFor(decimal Minimum, decimal Maximum, decimal Value) => new NumberBox { Width = 96, Maximum = Maximum, Minimum = Minimum, Value = Value };

        /// <summary>A whole-number setting. A saved value outside the range is shown clamped but only rewritten when it is changed here.</summary>
        private NumberBox Number(StackPanel Rows, string Title, string About, SettingsGroup Store, string Key, decimal Minimum, decimal Maximum, decimal Fallback, Action<decimal> Changed = null)
        {
            NumberBox Box = NumberFor(Store, Key, Minimum, Maximum, Fallback, Changed);

            Row(Rows, Title, About, Box);

            return Box;
        }

        private NumberBox NumberFor(SettingsGroup Store, string Key, decimal Minimum, decimal Maximum, decimal Fallback, Action<decimal> Changed = null)
        {
            decimal Saved = decimal.TryParse(Store.Get(Key), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal Parsed) ? Parsed : Fallback;

            NumberBox Box = NumberBoxFor(Minimum, Maximum, Saved);

            Box.ValueChanged += (s, e) =>
            {
                Store.Set(Key, Box.Value.ToString(CultureInfo.InvariantCulture));
                AccountManager.SaveSettings();

                Changed?.Invoke(Box.Value);
                ShowWhatApplies();
            };

            return Box;
        }

        /// <summary>A text setting. It takes effect as it is typed, or with WhenDone once Enter is pressed or the box is left, and is written to disk then.</summary>
        private TextBox Text(StackPanel Rows, string Title, string About, SettingsGroup Store, string Key, double Width, Action<string> Changed = null, string Comment = null, bool WhenDone = false) =>
            Text(Rows, Title, About, Store.Get(Key), Width, Value =>
            {
                Store.Set(Key, Value, Comment);

                Changed?.Invoke(Value);
            }, WhenDone);

        // The same for text that is not saved as it is typed
        private TextBox Text(StackPanel Rows, string Title, string About, string Now, double Width, Action<string> Changed, bool WhenDone = false)
        {
            TextBox Box = new TextBox { Width = Width, Text = Now ?? string.Empty };

            void Done()
            {
                if (WhenDone) Changed(Box.Text);

                AccountManager.SaveSettings();
            }

            if (!WhenDone) Box.TextChanged += (s, e) => Changed(Box.Text);
            Box.LostKeyboardFocus += (s, e) => Done();
            Box.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) Done(); };

            Row(Rows, Title, About, Box);

            return Box;
        }

        #endregion

        #region Run at start-up

        /// <summary>What the start-up entry runs: the exe, quoted, with -startup so the app finds its data files next to it.</summary>
        private static string StartupCommand => $"\"{Environment.ProcessPath}\" {Program.StartupFlag}";

        /// <summary>The exe a start-up entry runs, with or without quotes and arguments. Null when there is none in it.</summary>
        internal static string ExeOf(string Entry)
        {
            Entry = Entry.Trim();

            if (Entry.StartsWith('"'))
            {
                int Quote = Entry.IndexOf('"', 1);

                return Quote > 1 ? Entry.Substring(1, Quote - 1) : null;
            }

            int End = Entry.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);

            return End > 0 ? Entry.Substring(0, End + 4) : null;
        }

        /// <summary>
        /// Whether a start-up entry is this copy's, and whether it has to be written again. One that names another copy of the app
        /// is left alone, or opening Settings in a test build or a backup would have that start with Windows from then on. When
        /// the exe it names is gone the app was moved, and the entry follows it here.
        /// </summary>
        /// <param name="IsGone">Whether an exe is certain not to exist any more.</param>
        internal static (bool Ours, bool Rewrite) ReadStartupEntry(string Entry, string ThisExe, string Command, Func<string, bool> IsGone)
        {
            if (string.IsNullOrWhiteSpace(Entry)) return (false, false);

            string Exe = ExeOf(Entry);
            bool Ours = Exe == null || string.Equals(Exe, ThisExe, StringComparison.OrdinalIgnoreCase) || IsGone(Exe);

            return (Ours, Ours && !string.Equals(Entry, Command, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>False when that can't be told: its drive may only be unplugged.</summary>
        private static bool IsGone(string Exe) => Path.IsPathFullyQualified(Exe) && Directory.Exists(Path.GetPathRoot(Exe)) && !File.Exists(Exe);

        private static bool StartsWithWindows()
        {
            try
            {
                string Entry;

                using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(RunKeyPath, false)) Entry = Run?.GetValue(RunValueName) as string;

                (bool Ours, bool Rewrite) = ReadStartupEntry(Entry, Environment.ProcessPath, StartupCommand, IsGone);

                if (Rewrite)
                    try { using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)) Run?.SetValue(RunValueName, StartupCommand); }
                    catch (Exception x) { Program.Logger.Error($"Could not correct the start-up entry: {x.Message}"); }

                return Ours;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not read the start-up entry: {x.Message}");

                return false;
            }
        }

        private static bool SetStartsWithWindows(bool On)
        {
            try
            {
                using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(RunKeyPath, true))
                {
                    if (On) Run.SetValue(RunValueName, StartupCommand);
                    else if (ReadStartupEntry(Run.GetValue(RunValueName) as string, Environment.ProcessPath, StartupCommand, IsGone).Ours) Run.DeleteValue(RunValueName, false);

                    return On;
                }
            }
            catch (Exception x)
            {
                MessageBox.Show($"Could not change the Windows start-up entry.\n\n{x.Message}", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return !On;
            }
        }

        #endregion
    }
}
