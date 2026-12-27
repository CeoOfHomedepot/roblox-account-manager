using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Ctrl+K: one box that finds accounts, presets, favorite and recent games, pages, actions and settings.
    /// What can be found is gathered when it opens and let go of when it closes.
    /// </summary>
    public sealed partial class QuickSearch : Window
    {
        internal sealed class Entry
        {
            public string Title { get; init; }
            public string Detail { get; init; }
            public string Kind { get; init; }
            public string Keywords; // also searched, never shown
            public Account Account; // selected, or joined with, when it is picked
            public Action Go;       // what everything else does
        }

        private const int MostShown = 50;

        private static QuickSearch Current;

        private readonly List<Entry> All = Gather();
        private bool Going;

        private QuickSearch()
        {
            InitializeComponent();

            Icon = Ui.AppIcon;
            Search();
            Box.Focus();
        }

        /// <summary>True while it is open and in use.</summary>
        internal static bool InUse => Current?.IsActive == true;

        public static void Open(Window Over)
        {
            if (Current != null) return;

            Current = new QuickSearch { Owner = Over };
            Current.Show();
        }

        /// <summary>Closes it if it is open; the main window is then the one in use.</summary>
        internal static void PutAway()
        {
            if (Current is { Going: false } Open) Open.Close();
        }

        protected override void OnDeactivated(EventArgs e) // a click anywhere else puts it away, like a menu
        {
            base.OnDeactivated(e);

            // Once the other window has come to the front: closed any sooner, Windows brings another program there instead
            Dispatcher.BeginInvoke(new Action(() => { if (!Going) Close(); }));
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            Going = true;

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            Current = null;

            // WPF holds on to the last window that was closed until the next one: leave nothing that was found in it
            All.Clear();
            Results.Items.Clear();
        }

        private void Box_TextChanged(object sender, TextChangedEventArgs e) => Search();

        private void Search()
        {
            List<Entry> Found = Find(All, Box.Text);

            // Entry by entry: the rows on screen then only change their texts, where a refilled list would build them again at every letter.
            // Not ItemsSource: WPF keeps a view of every list given to that, with all it leads to, for a while.
            ItemCollection Rows = Results.Items;

            while (Rows.Count > Found.Count) Rows.RemoveAt(Rows.Count - 1);

            for (int i = 0; i < Found.Count; i++)
                if (i == Rows.Count) Rows.Add(Found[i]);
                else if (Rows[i] != Found[i]) Rows[i] = Found[i];

            Results.SelectedIndex = 0;
            Nothing.Visibility = Found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (Found.Count > 0) Results.ScrollIntoView(Found[0]);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);

            switch (e.Key)
            {
                case Key.Escape: Close(); break;

                case Key.Down:
                case Key.Up:
                    Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), Math.Min(0, Results.Items.Count - 1), Results.Items.Count - 1);
                    if (Results.SelectedItem != null) Results.ScrollIntoView(Results.SelectedItem);
                    break;

                case Key.Enter:
                    if (!e.IsRepeat && Results.SelectedItem is Entry Picked) Run(Picked, Keyboard.Modifiers == ModifierKeys.Control);
                    break;

                default: return;
            }

            e.Handled = true;
        }

        private void Results_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(Results, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: Entry Picked }) Run(Picked, false);
        }

        private void Run(Entry Picked, bool Join)
        {
            Close(); // first: a dialog that opens now belongs to the main window

            Ui.Post(() =>
            {
                try
                {
                    if (Picked.Account != null) OnAccounts(Page => Page.Reveal(Picked.Account, Join));
                    else Picked.Go();
                }
                catch (Exception x) { Program.Logger.Error($"Quick search: opening the {Picked.Kind} failed: {x}"); }
            });
        }

        #region Finding

        /// <summary>The entries that hold every word, best first. With nothing typed: everything but the accounts and games.</summary>
        internal static List<Entry> Find(List<Entry> All, string Query)
        {
            Query = Query.Trim();

            if (Query.Length == 0) return All.Where(Each => Each.Account == null && Each.Kind != "Game").Take(MostShown).ToList();

            string[] Words = Query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

            return All.Select(Each => (Entry: Each, Points: Score(Each, Query, Words))).Where(Each => Each.Points > 0)
                .OrderByDescending(Each => Each.Points).Take(MostShown).Select(Each => Each.Entry).ToList(); // equal ones keep their order
        }

        // 0: no match. The title being, starting with, having a word that starts with, or holding what was typed, in that order;
        // then the words being anywhere. Between equal titles an account goes first.
        private static int Score(Entry Each, string Query, string[] Words)
        {
            foreach (string Word in Words)
                if (!Has(Each.Title, Word) && !Has(Each.Detail, Word) && !Has(Each.Keywords, Word) && !Has(Each.Kind, Word)) return 0;

            int At = Each.Title.IndexOf(Query, StringComparison.OrdinalIgnoreCase);

            if (At < 0) return 1;

            return (Each.Title.Length == Query.Length ? 8 : At == 0 ? 6 : !char.IsLetterOrDigit(Each.Title[At - 1]) ? 4 : 2) + (Each.Account != null ? 1 : 0);
        }

        private static bool Has(string Text, string Word) => Text != null && Text.Contains(Word, StringComparison.OrdinalIgnoreCase);

        #endregion

        #region What can be found

        internal static List<Entry> Gather()
        {
            List<Entry> Found = new List<Entry>();
            MainWindow Main = MainWindow.Instance;

            void Add(string Kind, string Title, string Detail, string Keywords, Action Go) => Found.Add(new Entry { Kind = Kind, Title = Title, Detail = Detail, Keywords = Keywords, Go = Go });

            foreach ((AppPage Page, string Name) in Main.PagesShown())
                Add("Page", Name, $"Ctrl+{Found.Count + 1}", null, () => Main.Navigate(Page));

            Add("Action", "Add account", "Ctrl+N", "new login sign in", () => OnAccounts(Page => Page.AddAccount()));
            Add("Action", "Check Health / Sign In", "For the selected accounts", "cookie", () => OnAccounts(Page => Page.CheckHealth()));
            Add("Action", "Presets and schedules", "Right-click a preset to launch it by itself at a set time", "timer", () => OnAccounts(Page => Page.ShowPresets()));
            Add("Action", "Playtime", "How long the selected accounts played, or every account", "hours stats time", () => OnAccounts(Page => Page.ShowPlaytime()));
            Add("Action", "Close all Roblox", "Every Roblox window", "kill exit quit", AccountsPage.CloseAllRoblox);
            Add("Action", "Panic stop", "Closes every Roblox and stops launches, scripts and Account Control", "emergency kill", PanicStop);
            Add("Action", "Update log", "What each version added or changed", "changes new", UpdateLogDialog.Open);
            Add("Action", "Keyboard shortcuts", "Every shortcut in the app", "keys help", ShowShortcuts);

            void AddSetting(string Title, string Detail, string Keywords, string Tab, string Card = null)
            {
                if (SettingsPage.TabShown(Tab)) Add("Settings", Title, Detail, Keywords, () => ((SettingsPage)Main.ShowPage(AppPage.Settings)).Open(Tab, Card));
            }

            AddSetting("Appearance", "Themes, colours, fonts and pictures", "colors dark light", "Appearance");
            if (EarlyAccess.Present) AddSetting(SettingsPage.EarlyCard, "Get the next update before it is released", "discord membership updates beta", "General", SettingsPage.EarlyCard);
            AddSetting("Back up or restore", "One encrypted file with your accounts and settings", "backup export password", "General", "Backup");
            AddSetting("Roblox versions", "Which version is used, and old ones to delete", "update downgrade", "Launching", "Roblox versions");
            AddSetting("Hotkeys", "Keys that work in any program", "shortcuts panic", "Alerts", "Hotkeys");
            AddSetting("Discord alerts", "A message when something happens to an account", "webhook", "Alerts", "Discord alerts");
            AddSetting("Phone control", "Use your phone as a remote", "mobile pair qr tailscale", "Alerts", "Phone control");
            AddSetting("Roblox Watcher", "Closes Roblox when it gets stuck or disconnects", "memory", "Watcher");
            AddSetting("Developer", "The local web server for scripts", "api port", "Developer");

            foreach (LaunchPreset Preset in LaunchPresets.Snapshot())
            {
                (string Name, string Detail) = AccountsPage.Describe(Preset);

                Add("Preset", Name, Detail, "launch", () => OnAccounts(Page => { if (!AccountManager.Progress.Active) AccountsPage.RunPreset(Preset); })); // it would cut a running launch short, which that page shows
            }

            // Accounts on the Hidden tab are only found from that tab, and with usernames hidden none is shown or searched
            bool Hidden = Main.OpenPage is AccountsPage { OnHiddenTab: true }, NoNames = AccountManager.State.HideUsernames;

            foreach (Account Row in AccountManager.AccountsSnapshot())
            {
                if (Row == null || (!Hidden && HiddenAccounts.IsHidden(Row))) continue;

                string Group = GroupTitleConverter.Title(Row.Group);

                Found.Add(new Entry
                {
                    Kind = "Account",
                    Account = Row,
                    Title = NoNames || string.IsNullOrWhiteSpace(Row.Alias) ? AccountManager.DisplayName(Row) ?? string.Empty : $"{Row.Alias} ({Row.Username})",
                    Detail = string.IsNullOrWhiteSpace(Row.Description) ? Group : $"{Group}  ·  {Row.Description.ReplaceLineEndings(" ")}",
                    Keywords = NoNames ? null : Row.DisplayName
                });
            }

            HashSet<long> Listed = new HashSet<long>();

            void AddGame(long Place, string Name, string Detail, string PrivateServer) =>
                Add("Game", string.IsNullOrWhiteSpace(Name) ? $"Place {Place}" : Name, $"{Detail}  ·  {Place}", null, () => OnAccounts(Page => Page.UseGame(Place, PrivateServer)));

            foreach (FavoriteGame Each in ServerList.FavoritesSnapshot())
            {
                bool Private = !string.IsNullOrEmpty(Each.PrivateLink);

                if (!Private) Listed.Add(Each.PlaceId);

                AddGame(Each.PlaceId, Each.Title, Private ? "Favorite private server" : "Favorite", Each.PrivateLink);
            }

            foreach (RecentGame Each in AccountManager.RecentGamesNewestFirst())
                if (Listed.Add(Each.Place.PlaceId)) AddGame(Each.Place.PlaceId, Each.HasUnknownName ? null : Each.Place.Name, "Recent", null);

            return Found;
        }

        private static void OnAccounts(Action<AccountsPage> Do) => Do((AccountsPage)MainWindow.Instance.ShowPage(AppPage.Accounts));

        // The hotkey for it doesn't ask. Here it is one wrong Enter away.
        private static void PanicStop()
        {
            if (MessageBox.Ask("Every Roblox is closed at once, and launches, scripts and Account Control are stopped. Nothing is launched again until you launch something yourself.",
                "Panic stop", "Stop everything?", "Stop everything", "Cancel", MessageBoxIcon.Warning)) Hotkeys.PanicStop();
        }

        private static void ShowShortcuts() => MessageBox.Show(
            "Ctrl+K:  quick search\n" +
            "Ctrl+F:  search accounts\n" +
            "Ctrl+N:  add an account\n" +
            string.Join("\n", MainWindow.Instance.PagesShown().Select((Each, Index) => $"Ctrl+{Index + 1}:  {Each.Name}")) +
            "\n\nIn the account list\n" +
            "Enter:  join with the selected accounts\n" +
            "Delete:  remove them (asks first)\n" +
            "Ctrl+A:  select every account\n\n" +
            "In the account search box\n" +
            "↓:  go to the results\n" +
            "Esc:  clear it\n\n" +
            "Keys that work in any program are under Settings, Hotkeys, alerts & phone.",
            "Keyboard shortcuts", MessageBoxButtons.OK, MessageBoxIcon.Information);

        #endregion
    }
}
