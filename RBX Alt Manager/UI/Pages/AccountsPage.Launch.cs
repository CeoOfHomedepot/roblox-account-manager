using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    // The launch card beside the account list: the game that is set (with its picture), pasted links,
    // the favorite games, the launch presets, joining a friend, and the progress of a running launch.
    public partial class AccountsPage
    {
        private const string FilledStar = "", EmptyStar = "";

        private readonly ThumbTile CurrentGame = new ThumbTile();
        private readonly ObservableCollection<ThumbTile> FavoriteRows = new ObservableCollection<ThumbTile>();
        private readonly ObservableCollection<ThumbTile> PresetRows = new ObservableCollection<ThumbTile>();

        // Each has at most one request running; starting another or leaving the page cancels it.
        private CancellationTokenSource CurrentGameWork, FavoriteRowsWork, PresetRowsWork, LinkWork;

        private int CurrentGamePending, FavoriteRowsPending, PresetRowsPending;
        private int IconPixels = 48;
        private long CurrentPlace; // the place shown at the top of the Launch tab; 0 while there is none

        private void InitializeLaunchCard()
        {
            CurrentGamePanel.DataContext = CurrentGame;
            FavoritesList.ItemsSource = FavoriteRows;
            PresetsList.ItemsSource = PresetRows;
        }

        private void LaunchCardLoaded()
        {
            AccountManager.State.PropertyChanged += LaunchState_Changed;
            ServerList.FavoritesChanged += QueueFavoriteRows;
            LaunchPresets.Changed += QueuePresetRows;

            IconPixels = (int)Math.Min(150, Math.Ceiling(48 * VisualTreeHelper.GetDpi(this).DpiScaleX));

            ShowCurrentGame();
            ShowOpenLaunchTab();
            ShowMoreLaunchOptions();
        }

        private const string MoreLaunchKey = "LaunchMoreOptions";

        /// <summary>
        /// Opens More options when it was left open, or when it holds something that will be used (a server or a user to
        /// follow), so nothing that affects the next launch is ever folded away out of sight.
        /// </summary>
        private void ShowMoreLaunchOptions()
        {
            LaunchState State = AccountManager.State;

            if (AccountManager.General.Get<bool>(MoreLaunchKey) || !string.IsNullOrWhiteSpace(State.JobId) || !string.IsNullOrWhiteSpace(State.FollowUser)
                || State.ShuffleJobId || !State.SameServer)
                OpenMoreLaunchOptions();
        }

        private bool OpeningMoreByCode;

        /// <summary>Opens More options without remembering it: opening it because something was filled in isn't the user's choice.</summary>
        private void OpenMoreLaunchOptions()
        {
            OpeningMoreByCode = true;
            try { MoreLaunchToggle.IsChecked = true; }
            finally { OpeningMoreByCode = false; }
        }

        // A click, the keyboard or a screen reader: all the user's choice, so it is remembered.
        private void MoreLaunchToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (OpeningMoreByCode || AccountManager.General == null) return;

            AccountManager.General.Set(MoreLaunchKey, MoreLaunchToggle.IsChecked == true ? "true" : "false");
            AccountManager.SaveSettings();
        }

        private void LaunchCardUnloaded()
        {
            AccountManager.State.PropertyChanged -= LaunchState_Changed;
            ServerList.FavoritesChanged -= QueueFavoriteRows;
            LaunchPresets.Changed -= QueuePresetRows;

            CurrentGameWork?.Cancel();
            FavoriteRowsWork?.Cancel();
            PresetRowsWork?.Cancel();
            LinkWork?.Cancel();
        }

        private static CancellationTokenSource Restart(ref CancellationTokenSource Work)
        {
            Work?.Cancel();

            return Work = new CancellationTokenSource();
        }

        private static string Plural(int Count, string Noun) => $"{Count:N0} {Noun}{(Count == 1 ? "" : "s")}";

        /// <summary>True for what the Job ID box holds when it leads to a private server rather than a public one.</summary>
        private static bool IsPrivateServer(string JobText) => LaunchLink.IsPrivateServerText(JobText);

        // A click on the play button inside a row is the button's business, not the row's.
        private static bool OnButton(object Source)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !(Current is ListViewItem))
            {
                if (Current is ButtonBase) return true;

                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);
            }

            return false;
        }

        #region Tabs

        private void LaunchTab_Checked(object sender, RoutedEventArgs e)
        {
            if (PresetsPanel == null) return; // the first tab is ticked while the page is still being built

            LaunchPanel.Visibility = LaunchTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            FavoritesPanel.Visibility = FavoritesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PresetsPanel.Visibility = PresetsTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            if (IsLoaded) ShowOpenLaunchTab();
        }

        // The lists are only filled while their tab is open.
        private void ShowOpenLaunchTab()
        {
            if (FavoritesTab.IsChecked == true) ShowFavoriteRows();
            else if (PresetsTab.IsChecked == true) ShowPresetRows();
        }

        private void LaunchList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (((ListView)sender).SelectedItem == null) e.Handled = true; // the menu only makes sense on a row
        }

        // The play button of a favorite or a preset.
        private void LaunchRow_Click(object sender, RoutedEventArgs e) => LaunchRow((sender as FrameworkElement)?.DataContext as ThumbTile);

        private void LaunchList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!OnButton(e.OriginalSource)) LaunchRow(RowAt(e.OriginalSource)?.DataContext as ThumbTile);
        }

        private void LaunchRow(ThumbTile Row)
        {
            if (Row?.Favorite != null) LaunchFavorite(Row.Favorite);
            else if (Row?.Preset != null) RunPreset(Row.Preset);
        }

        #endregion

        #region Progress

        private void LaunchProgressAction_Click(object sender, RoutedEventArgs e)
        {
            if (AccountManager.Progress.Active) AccountManager.Instance.StopLaunching();
            else AccountManager.Progress.Dismiss();
        }

        #endregion

        #region Current game

        // The place's name arrives from whichever thread looked it up, and typing changes the id on every key.
        private void LaunchState_Changed(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LaunchState.JobId) || e.PropertyName == nameof(LaunchState.FollowUser)
                || e.PropertyName == nameof(LaunchState.ShuffleJobId) || e.PropertyName == nameof(LaunchState.SameServer))
                Ui.Post(() => { if (IsLoaded) ShowMoreLaunchOptions(); });
            else if (e.PropertyName == nameof(LaunchState.RecentFollows))
                Ui.Post(() => { if (IsLoaded) ShowRecentFollows(); });
            else if (e.PropertyName == nameof(LaunchState.PlaceId))
                Ui.Post(() => { WelcomeSettle.Stop(); if (IsLoaded && WelcomePage != null) WelcomeSettle.Start(); });

            if (e.PropertyName != nameof(LaunchState.PlaceId) && e.PropertyName != nameof(LaunchState.PlaceName) && e.PropertyName != nameof(LaunchState.JobId) && e.PropertyName != nameof(LaunchState.ShuffleJobId)) return;

            if (Interlocked.Exchange(ref CurrentGamePending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref CurrentGamePending, 0);

                if (IsLoaded) ShowCurrentGame();
            });
        }

        /// <summary>Shows the game in the launch panel by picture and name. The id and the kind of server go on the line below.</summary>
        private void ShowCurrentGame()
        {
            LaunchState State = AccountManager.State;
            string Job = (State.JobId ?? string.Empty).Trim();

            if (!State.TryGetPlace(out long PlaceId) || PlaceId <= 0)
            {
                CurrentPlace = 0;
                CurrentGameWork?.Cancel();

                CurrentGame.PictureId = 0;
                CurrentGame.Image = null;
                CurrentGame.Name = "No game chosen";
                CurrentGame.Detail = "Paste a game link below";
            }
            else
            {
                // The looked-up name belongs to a typed id; a recent game picked from the list is named by the list.
                string Name = long.TryParse((State.PlaceId ?? string.Empty).Trim(), out _) ? State.PlaceName : (State.PlaceId ?? string.Empty).Trim();

                if (string.IsNullOrEmpty(Name) || LaunchLink.LooksLikeLink(Name)) Name = KnownName(PlaceId);

                string Server = Job.Length == 0 ? (State.ShuffleJobId ? "random server" : null) : IsPrivateServer(Job) ? "private server" : "chosen server";

                CurrentGame.Name = string.IsNullOrEmpty(Name) ? $"Place {PlaceId}" : Name;
                CurrentGame.Detail = $"Place {PlaceId}" + (Server == null ? "" : "  ·  " + Server);

                if (PlaceId != CurrentPlace)
                {
                    CurrentPlace = PlaceId;

                    CurrentGame.Image = null;
                    CurrentGame.PictureId = PlaceId;

                    LoadCurrentIcon();
                }
            }

            ShowFavoriteStar();
        }

        // A name this app already has for a place, while Roblox has not answered (or will not).
        private static string KnownName(long PlaceId)
        {
            FavoriteGame Favorite = ServerList.FavoritesSnapshot().FirstOrDefault(Each => Each.PlaceId == PlaceId && string.IsNullOrEmpty(Each.PrivateLink));

            if (Favorite != null) return Favorite.Title;

            lock (AccountManager.LatestGames)
                return AccountManager.LatestGames.FirstOrDefault(Each => Each?.Place?.PlaceId == PlaceId)?.Place?.Name;
        }

        // The picture is fetched a moment after the place stops changing, so typing an id does not ask for one per digit.
        private async void LoadCurrentIcon()
        {
            CancellationTokenSource Work = Restart(ref CurrentGameWork);

            try
            {
                await Task.Delay(450, Work.Token);
                await TileImages.Load(new[] { CurrentGame }, TileImages.PlaceIcons, IconPixels, Work.Token);
            }
            catch (OperationCanceledException) { }
        }

        #endregion

        #region Favorites

        // The favorite that is exactly what the Launch tab holds: the same game, and the same private server if there is one.
        private FavoriteGame CurrentFavorite() => ServerList.FindFavorite(CurrentPlace, AccountManager.State.JobId);

        private void ShowFavoriteStar()
        {
            bool Saved = CurrentFavorite() != null;

            FavoriteStar.Content = Saved ? FilledStar : EmptyStar;
            FavoriteStar.IsEnabled = CurrentPlace > 0;
            FavoriteStar.ToolTip = Saved ? "A favorite. Click to remove it from the favorites." : "Add this game to the favorites";
        }

        private async void FavoriteStar_Click(object sender, RoutedEventArgs e)
        {
            if (CurrentFavorite() is FavoriteGame Saved) ServerList.RemoveFavorite(Saved);
            else await AddCurrentFavorite();
        }

        private async void FavoriteAddCurrent_Click(object sender, RoutedEventArgs e) => await AddCurrentFavorite();

        private async Task AddCurrentFavorite()
        {
            const string Caption = "Favorites";

            if (CurrentPlace <= 0)
            {
                MessageBox.Show("Choose a game on the Launch tab first: type its place ID or paste its link.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (CurrentFavorite() != null)
            {
                MessageBox.Show($"{CurrentGame.Name} is already a favorite.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // The same add the Servers page's Favorites tab uses, so both save a favorite the same way.
            await ServerList.AddFavoriteAsync(CurrentPlace, AccountManager.State.JobId, CurrentGame.Name);
        }

        // Favorites can change from any thread; one redraw covers a burst, and the list is only drawn while its tab is open.
        private void QueueFavoriteRows()
        {
            if (Interlocked.Exchange(ref FavoriteRowsPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref FavoriteRowsPending, 0);

                if (!IsLoaded) return;

                ShowFavoriteStar();

                if (FavoritesTab.IsChecked == true) ShowFavoriteRows();
            });
        }

        private void ShowFavoriteRows()
        {
            // Rows that are already there keep their pictures.
            Dictionary<FavoriteGame, ThumbTile> Existing = FavoriteRows.Where(Row => Row.Favorite != null).ToDictionary(Row => Row.Favorite);

            FavoriteRows.Clear();

            foreach (FavoriteGame Favorite in ServerList.FavoritesSnapshot())
            {
                if (!Existing.TryGetValue(Favorite, out ThumbTile Row))
                    Row = new ThumbTile { TargetId = Favorite.PlaceId, PictureId = Favorite.PlaceId, Favorite = Favorite, ButtonHint = "Launch the selected accounts into this game" };

                Row.Name = Favorite.Title;
                Row.Detail = string.IsNullOrEmpty(Favorite.PrivateLink) ? null : "Private server";

                FavoriteRows.Add(Row);
            }

            FavoritesList.Visibility = FavoriteRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            FavoritesNote.Text = FavoriteRows.Count == 0
                ? "No favorites yet. Set a game on the Launch tab, then save it with the button below or the star next to its name."
                : "The play button launches the selected accounts into a game. Click a game to put it on the Launch tab.";

            _ = TileImages.Load(FavoriteRows.ToList(), TileImages.PlaceIcons, IconPixels, Restart(ref FavoriteRowsWork).Token);
        }

        private void FavoritesList_Click(object sender, MouseButtonEventArgs e)
        {
            if (OnButton(e.OriginalSource) || !(RowAt(e.OriginalSource)?.DataContext is ThumbTile Row) || Row.Favorite == null) return;

            Use(Row.Favorite);
        }

        private static void Use(FavoriteGame Favorite) => ServerList.UseFavorite(Favorite);

        /// <summary>One click: every selected account goes into the favorite.</summary>
        private void LaunchFavorite(FavoriteGame Favorite)
        {
            if (!NeedSelection()) return;

            Use(Favorite); // the Launch tab shows where they went

            AccountManager.Instance.Launch(Selected.ToList(), Favorite.PlaceId, Favorite.PrivateLink, Favorite.Title);
        }

        private FavoriteGame MenuFavorite => (FavoritesList.SelectedItem as ThumbTile)?.Favorite;

        private void FavoriteLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (MenuFavorite is FavoriteGame Favorite) LaunchFavorite(Favorite);
        }

        private void FavoriteRename_Click(object sender, RoutedEventArgs e)
        {
            if (!(MenuFavorite is FavoriteGame Favorite)) return;

            if (ServerList.RenameFavorite(Favorite, InputDialog.Ask("Name", "Rename favorite", Favorite.Title))) ShowFavoriteRows();
        }

        private void FavoriteRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!(MenuFavorite is FavoriteGame Favorite)) return;

            if (MessageBox.Show($"Remove {Favorite.Title} from the favorites?", "Remove Favorite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                ServerList.RemoveFavorite(Favorite);
        }

        private void FavoriteCopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (MenuFavorite is FavoriteGame Favorite) Ui.Copy(ServerList.FavoriteLink(Favorite));
        }

        private void FavoriteCopyId_Click(object sender, RoutedEventArgs e)
        {
            if (MenuFavorite is FavoriteGame Favorite) Ui.Copy(Favorite.PlaceId.ToString());
        }

        #endregion

        #region Presets

        private void QueuePresetRows()
        {
            if (Interlocked.Exchange(ref PresetRowsPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref PresetRowsPending, 0);

                if (IsLoaded && PresetsTab.IsChecked == true) ShowPresetRows();
            });
        }

        private void ShowPresetRows()
        {
            Dictionary<LaunchPreset, ThumbTile> Existing = PresetRows.Where(Row => Row.Preset != null).ToDictionary(Row => Row.Preset);

            PresetRows.Clear();

            foreach (LaunchPreset Preset in LaunchPresets.Snapshot())
            {
                if (!Existing.TryGetValue(Preset, out ThumbTile Row))
                    Row = new ThumbTile { Preset = Preset, ButtonHint = "Launch this preset's accounts into its game" };

                if (Row.PictureId != Preset.Game) // new, or the preset was pointed at another game
                {
                    Row.TargetId = Row.PictureId = Preset.Game;
                    Row.Image = null;
                }

                (Row.Name, Row.Detail) = Describe(Preset);

                PresetRows.Add(Row);
            }

            PresetsList.Visibility = PresetRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            PresetsNote.Text = PresetRows.Count == 0
                ? "No presets yet. Select the accounts, set the game and server on the Launch tab, then save them together with the button below."
                : "The play button launches a preset's accounts into its game, whatever is selected. Right-click a preset to launch it by itself at a set time.";

            _ = TileImages.Load(PresetRows.ToList(), TileImages.PlaceIcons, IconPixels, Restart(ref PresetRowsWork).Token);
        }

        /// <summary>A preset's name, and when it starts by itself, how many accounts it has and where they go.</summary>
        internal static (string Name, string Detail) Describe(LaunchPreset Preset)
        {
            string Server = LaunchPresets.ServerNote(Preset.JobId), When = Schedules.Describe(Preset.Schedule);

            return (string.IsNullOrWhiteSpace(Preset.Name) ? "Preset" : Preset.Name,
                (When.Length == 0 ? "" : When + "  ·  ") + Plural(Preset.Accounts.Count, "account") + "  ·  " + (string.IsNullOrEmpty(Preset.PlaceName) ? $"Place {Preset.Game}" : Preset.PlaceName) + (Server.Length == 0 ? "" : "  ·  " + Server));
        }

        private LaunchPreset MenuPreset => (PresetsList.SelectedItem as ThumbTile)?.Preset;

        /// <summary>One click: the preset's own accounts go into its game and server, whatever is selected in the list. Also used by the tray icon's menu.</summary>
        internal static void RunPreset(LaunchPreset Preset)
        {
            const string Caption = "Launch Preset";

            List<Account> Found = LaunchPresets.AccountsOf(Preset, out int Missing);

            if (Found.Count == 0)
            {
                MessageBox.Show("None of this preset's accounts are in the account list any more.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (Missing > 0 && !MessageBox.Ask($"{Plural(Missing, "account")} of this preset {(Missing == 1 ? "is" : "are")} no longer in the account list.", Caption, $"Launch the other {Found.Count}?", "Launch", "Cancel", MessageBoxIcon.Warning))
                return;

            AccountManager.Instance.Launch(Found, Preset.Game, Preset.JobId, string.IsNullOrEmpty(Preset.PlaceName) ? null : Preset.PlaceName);
        }

        private void PresetLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (MenuPreset is LaunchPreset Preset) RunPreset(Preset);
        }

        // What a preset would hold if it were saved now, or false after saying what is still missing.
        private bool TryGetPresetParts(string Caption, out List<Account> Accounts, out string GameName, out string Job)
        {
            Accounts = Selected.ToList();
            GameName = CurrentGame.Name == $"Place {CurrentPlace}" ? string.Empty : CurrentGame.Name;
            Job = (AccountManager.State.JobId ?? string.Empty).Trim();

            if (Accounts.Count == 0)
            {
                MessageBox.Show("Select the accounts the preset should launch first.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            if (CurrentPlace <= 0)
            {
                MessageBox.Show("Choose the preset's game on the Launch tab first: type its place ID or paste its link.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            return true;
        }

        private void PresetSave_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Save Preset";

            if (!TryGetPresetParts(Caption, out List<Account> Accounts, out string GameName, out string Job)) return;

            string Server = LaunchPresets.ServerNote(Job);
            string Summary = $"{Plural(Accounts.Count, "account")} into {(GameName.Length == 0 ? $"place {CurrentPlace}" : GameName)}" + (Server.Length == 0 ? "" : $" ({Server.ToLowerInvariant()})");
            string Name = InputDialog.Ask($"This preset launches {Summary}.\n\nName", Caption, GameName.Length == 0 ? $"Place {CurrentPlace}" : GameName, AcceptLabel: "Save");

            if (string.IsNullOrWhiteSpace(Name)) return;

            LaunchPresets.Add(LaunchPresets.Create(Name.Trim(), Accounts, CurrentPlace, GameName, Job));

            if (PresetsTab.IsChecked != true) PresetsTab.IsChecked = true;
        }

        private void PresetSelect_Click(object sender, RoutedEventArgs e)
        {
            if (!(MenuPreset is LaunchPreset Preset)) return;

            List<Account> Found = LaunchPresets.AccountsOf(Preset, out _);

            AccountsView.SelectedItems.Clear();

            foreach (Account Each in Found)
                if (View.Contains(Each)) AccountsView.SelectedItems.Add(Each); // only the ones this tab and search show

            // After the selection: selecting a single account fills in the place that account has saved.
            AccountManager.State.PlaceId = Preset.Game.ToString();
            AccountManager.State.JobId = Preset.JobId ?? string.Empty;

            LaunchTab.IsChecked = true;
        }

        private void PresetSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (MenuPreset is LaunchPreset Preset) ScheduleDialog.ShowFor(Preset, Window.GetWindow(this));
        }

        private void PresetRename_Click(object sender, RoutedEventArgs e)
        {
            if (!(MenuPreset is LaunchPreset Preset)) return;

            string NewName = InputDialog.Ask("Name", "Rename preset", Preset.Name);

            if (string.IsNullOrWhiteSpace(NewName)) return;

            Preset.Name = NewName.Trim();

            LaunchPresets.Save();
        }

        private void PresetReplace_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Replace Preset";

            if (!(MenuPreset is LaunchPreset Preset) || !TryGetPresetParts(Caption, out List<Account> Accounts, out string GameName, out string Job)) return;

            if (!MessageBox.Ask($"It will launch {Plural(Accounts.Count, "account")} into {(GameName.Length == 0 ? $"place {CurrentPlace}" : GameName)} instead of what it holds now.", Caption, $"Replace what \"{Preset.Name}\" launches?", "Replace", "Cancel", MessageBoxIcon.Question))
                return;

            LaunchPreset Fresh = LaunchPresets.Create(Preset.Name, Accounts, CurrentPlace, GameName, Job);

            Preset.Accounts = Fresh.Accounts;
            Preset.Game = Fresh.Game;
            Preset.PlaceName = Fresh.PlaceName;
            Preset.JobId = Fresh.JobId;

            LaunchPresets.Save();
        }

        private void PresetRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!(MenuPreset is LaunchPreset Preset)) return;

            if (MessageBox.Show($"Remove the preset \"{Preset.Name}\"?", "Remove Preset", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                LaunchPresets.Remove(Preset);
        }

        #endregion

        #region Links

        private void ShowLinkNote(string Text, bool Problem = false)
        {
            LinkNote.Text = Text ?? string.Empty;
            LinkNote.Visibility = string.IsNullOrEmpty(Text) ? Visibility.Collapsed : Visibility.Visible;
            LinkNote.SetResourceReference(TextBlock.ForegroundProperty, Problem ? "SystemFillColorCriticalBrush" : "Ram.Hint.Foreground");
        }

        private async void PasteLink_Click(object sender, RoutedEventArgs e)
        {
            LaunchLink Link = LaunchLink.Parse(Ui.ClipboardText());

            if (Link == null)
            {
                string Typed = InputDialog.Ask("The clipboard holds no Roblox link. Paste one here: a game, a server, a private server, a share link or a profile.", "Join by Link", AcceptLabel: "Use link");

                if (string.IsNullOrWhiteSpace(Typed)) return;

                Link = LaunchLink.Parse(Typed);

                if (Link == null)
                {
                    ShowLinkNote("That is not a Roblox link this app can read.", true);
                    return;
                }
            }

            await ApplyLink(Link);
        }

        // A link pasted straight into the Place or Job ID box is taken apart the same way. Anything else is pasted as it is.
        private void LaunchBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            string Text = (e.DataObject.GetData(DataFormats.UnicodeText) ?? e.DataObject.GetData(DataFormats.Text)) as string;

            if (!LaunchLink.LooksLikeLink(Text) || !(LaunchLink.Parse(Text) is LaunchLink Link)) return;

            e.CancelCommand();

            Dispatcher.BeginInvoke(new Action(async () => await ApplyLink(Link))); // once the box is done with the paste
        }

        /// <summary>Fills the launch panel in from a link, and says what the link turned out to be.</summary>
        private async Task ApplyLink(LaunchLink Link)
        {
            CancellationTokenSource Work = Restart(ref LinkWork);
            LaunchState State = AccountManager.State;

            PasteLinkButton.IsEnabled = false;

            try
            {
                if (Link.Kind == LaunchLinkKind.Share)
                {
                    ShowLinkNote("Asking Roblox where the share link leads…");

                    // Roblox answers any signed-in account; a selected one if there is one.
                    Account Viewer = Selected.FirstOrDefault(Each => !Each.NeedsLogin);

                    if (Viewer == null && AccountManager.AnySignedIn != null && !AccountManager.AnySignedIn.NeedsLogin) Viewer = AccountManager.AnySignedIn;

                    Viewer ??= AccountManager.ListedAccounts.ToArray().FirstOrDefault(Each => Each != null && !Each.NeedsLogin);

                    (LaunchLink Resolved, string Problem) = await Link.ResolveAsync(Viewer, Work.Token);

                    if (Work.IsCancellationRequested) return;

                    if (Resolved == null)
                    {
                        ShowLinkNote(Problem, true);
                        return;
                    }

                    Link = Resolved;
                }

                if (Link.Kind == LaunchLinkKind.User)
                {
                    string Username = await Friends.GetUsername(Link.UserId, Work.Token);

                    if (Work.IsCancellationRequested) return;

                    if (string.IsNullOrEmpty(Username))
                    {
                        ShowLinkNote("That profile could not be found.", true);
                        return;
                    }

                    State.FollowUser = Username;

                    LaunchTab.IsChecked = true;
                    OpenMoreLaunchOptions(); // the Follow box is under More options (also when the name was there already)
                    ShowLinkNote($"Profile link: {Username} is in the Follow box below. Press Follow to join their game.");

                    return;
                }

                if (Link.PlaceId > 0) State.PlaceId = Link.PlaceId.ToString(); // a bare job id keeps the game that is set

                State.JobId = Link.JobText;

                LaunchTab.IsChecked = true;
                if (!string.IsNullOrWhiteSpace(Link.JobText)) OpenMoreLaunchOptions(); // the server is shown under More options

                ShowLinkNote(
                    Link.Kind == LaunchLinkKind.PrivateServer ? "Private server link: the game and its private server are set. Press Join." :
                    Link.Kind == LaunchLinkKind.Server && Link.PlaceId > 0 ? "Server link: the game and that server are set. Press Join." :
                    Link.Kind == LaunchLinkKind.Server ? "Job ID: that server is set for the game above. Press Join." :
                    "Game link: the game is set. Press Join.");
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not read a pasted link: {x.Message}");

                ShowLinkNote($"The link could not be opened: {x.Message}", true);
            }
            finally
            {
                if (ReferenceEquals(LinkWork, Work)) PasteLinkButton.IsEnabled = true;
            }
        }

        #endregion

        #region Friends

        private void JoinFriend_Click(object sender, RoutedEventArgs e)
        {
            if (NeedSelection()) JoinFriendDialog.ShowFor(Window.GetWindow(this), Selected.ToList());
        }

        #endregion
    }
}
