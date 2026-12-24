using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The account list, the launch panel and everything that acts on the selected accounts.</summary>
    public partial class AccountsPage : UserControl
    {
        private const string DragFormat = "RAM.Accounts";
        private const string GroupDragFormat = "RAM.AccountGroup";

        private readonly AccountOrder Order = new AccountOrder();
        private readonly DispatcherTimer PresenceTimer, PresenceSettle;

        private ListCollectionView View;
        private List<Account> ViewSource; // the list instance View was built over; the manager swaps it when loading or sorting
        private bool ShowGroups;
        private bool ShowCards; // the list is drawn as cards, or as the table
        private string GroupShown; // the group picked in the filter; null shows every group
        private bool ShowingHidden; // the tab that is open: the accounts that were hidden (see HiddenAccounts), or all the others
        private AccountGroup MenuGroup; // the group whose header the context menu was opened on, if it was opened on one
        private bool FillingGroupFilter, DeselectingUnseen;
        private int RefreshPending, RecentPending;

        private Point? DragOrigin;
        private Account DeferredSelect;
        private System.Windows.Controls.Primitives.ToggleButton DraggedHeader; // the group header pressed, when the drag would move a whole group
        private IDataObject ActiveDrag; // what is being dragged out of this list, while it is
        private DropMarkerAdorner DropMarker;
        private readonly DispatcherTimer AutoScrollTimer;
        private double AutoScrollPending; // rows scrolled by part, while the table scrolls a whole row at a time

        public AccountsPage()
        {
            InitializeComponent();

            IniSection General = AccountManager.General;

            ShowGroups = !General.Exists("ShowGroups") || General.Get<bool>("ShowGroups");
            ShowCards = !General.Exists(LayoutSetting) || General.Get(LayoutSetting) != "Table";

            HideUsernamesBox.IsChecked = AccountManager.State.HideUsernames;
            ApplyHideUsernames();

            DeveloperMenu.Visibility = AccountManager.Developer.Get<bool>("DevMode") ? Visibility.Visible : Visibility.Collapsed;

            PresenceTimer = new DispatcherTimer(DispatcherPriority.Background);
            PresenceTimer.Tick += async (s, e) => { ApplyPresenceUpdateRate(); await UpdatePresence(); };

            // Presence is only fetched for the rows on screen, a moment after scrolling stops.
            PresenceSettle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3.5) };
            PresenceSettle.Tick += async (s, e) => { PresenceSettle.Stop(); await UpdatePresence(); };

            AutoScrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
            AutoScrollTimer.Tick += AutoScroll_Tick;

            (ShowCards ? CardsButton : TableButton).IsChecked = true;

            if (ShowCards) ApplyLayout(); // the page is written as the table

            RebuildView();
            InitializeLaunchCard();

            Undo.Fits = Gone => Gone.All(OnThisTab); // the other tab never lets on what was on this one
            Undo.Undone += Back => Ui.Post(() => SelectAgain(Back)); // after the refresh that is already on its way

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += (s, e) => { if (IsVisible) PresenceSettle.Start(); }; // no presence is fetched while the window is hidden next to the clock
        }

        // The page only listens to the manager while it is on screen; it catches up when it is shown again.
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AccountManager.AccountsChanged += QueueRefresh;
            AccountManager.RecentGamesChanged += QueueRecentGames;
            AccountGroups.Changed += GroupCollapseChanged;

            RefreshView();
            ShowRecentGames();
            LaunchCardLoaded();

            ApplyPresenceUpdateRate();
            PresenceTimer.Start();

            PresenceSettle.Interval = TimeSpan.FromSeconds(1.5);
            PresenceSettle.Start();
        }

        /// <summary>
        /// Takes up "Presence refresh (minutes)" from Settings. Read when the page is shown and at every refresh, so a change
        /// applies without a restart; Settings may also call it straight after a change. Setting the same interval again
        /// leaves the timer's countdown alone.
        /// </summary>
        public void ApplyPresenceUpdateRate()
        {
            TimeSpan Rate = TimeSpan.FromMinutes(Math.Max(1, AccountManager.General.Get<int>("PresenceUpdateRate")));

            if (PresenceTimer.Interval != Rate) PresenceTimer.Interval = Rate; // a new interval starts the countdown again
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            AccountManager.AccountsChanged -= QueueRefresh;
            AccountManager.RecentGamesChanged -= QueueRecentGames;
            AccountGroups.Changed -= GroupCollapseChanged;

            LaunchCardUnloaded();

            PresenceTimer.Stop();
            PresenceSettle.Stop();
        }

        #region List

        // The manager reports changes from any thread and often in bursts (importing 50 cookies); one redraw covers them all.
        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref RefreshPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RefreshPending, 0);

                RefreshView();
            });
        }

        private void RefreshView()
        {
            if (!ReferenceEquals(AccountManager.AccountsList, ViewSource))
                RebuildView();
            else
                try
                {
                    Order.Rebuild(ViewSource);

                    if (!ShowMatching()) View.Refresh(); // sorted again (a replacement already was)
                }
                catch (Exception x) when (x is InvalidOperationException || x is ArgumentException) { QueueRefresh(); } // the list changed on another thread mid-read; go again

            DeselectUnseen(); // an account may have been moved into a collapsed group, or to the other tab
            if (AccountsView.SelectedItems.Count != AccountManager.SelectedAccounts.Count) AccountsView_SelectionChanged(AccountsView, null); // removed and put back while this page was not looking: still selected here
            UpdateGroupFilter();
            UpdateSummary();
            Undo.Refresh(); // the group of a removed account may have been hidden since
        }

        private void RebuildView()
        {
            ViewSource = AccountManager.AccountsList;

            Order.Rebuild(ViewSource);

            // The view shows the page's own list, so it is made once; a new list from the manager only changes what is in it
            if (View == null)
            {
                View = new ListCollectionView(Shown);

                ApplyGrouping();

                AccountsView.ItemsSource = View;
            }

            try
            {
                if (!ShowMatching()) View.Refresh();
            }
            catch (Exception x) when (x is InvalidOperationException || x is ArgumentException) { QueueRefresh(); }

            UpdateGroupFilter();
            UpdateSummary();
        }

        // The accounts this tab, group and search show, which the view sorts and groups. Typing in the search, picking a
        // group or switching tabs only adds and takes away the accounts that changed, so the cards of the others stay as
        // they are; a filter on the view itself rebuilt every card (and every group) at each keystroke.
        private readonly ShownAccounts Shown = new ShownAccounts();

        /// <summary>More changes than this at once are made as one replacement: each single one costs the list some work of its own.</summary>
        private const int MostSingleChanges = 60;

        /// <summary>Groups and sorting: when the view is made, and when groups are switched on or off.</summary>
        private void ApplyGrouping()
        {
            using (View.DeferRefresh())
            {
                View.GroupDescriptions.Clear();

                if (ShowGroups) View.GroupDescriptions.Add(new AccountGroupDescription());

                Order.GroupFirst = ShowGroups;

                View.CustomSort = Order;
            }
        }

        /// <summary>The tab, the group picked and the search: which accounts are shown.</summary>
        private void ApplyViewSettings()
        {
            try { ShowMatching(); }
            catch (Exception x) when (x is InvalidOperationException || x is ArgumentException) { QueueRefresh(); } // the list changed on another thread mid-read; go again
        }

        /// <summary>Brings Shown up to date. True if it was refilled as a whole (which also sorts it again).</summary>
        private bool ShowMatching()
        {
            string Search = SearchBox.Text.Trim();
            string Group = GroupShown;
            bool Hidden = ShowingHidden;

            List<Account> Wanted = new List<Account>();

            foreach (Account Row in ViewSource.ToArray()) // a copy: the manager may change the list on another thread
                if (Row != null && HiddenAccounts.IsHidden(Row) == Hidden && (Group == null || GroupOf(Row) == Group) && (Search.Length == 0 || Matches(Row, Search)))
                    Wanted.Add(Row);

            HashSet<Account> Want = new HashSet<Account>(Wanted, ReferenceEqualityComparer.Instance);
            HashSet<Account> Have = new HashSet<Account>(Shown, ReferenceEqualityComparer.Instance);

            int Changes = Shown.Count(Row => !Want.Contains(Row)) + Wanted.Count(Row => !Have.Contains(Row));

            if (Changes == 0) return false;

            // Many changes, an account listed twice, or a column sort (a sorted value may have changed since, which only a
            // full sort puts right): all of it again, as before
            if (Changes > MostSingleChanges || Want.Count != Wanted.Count || Order.Column != null) { Shown.ReplaceAll(Wanted); return true; }

            bool LostSelected = false;

            DeselectingUnseen = true; // one selection update at the end, not one for each account taken away

            try
            {
                for (int i = Shown.Count - 1; i >= 0; i--)
                    if (!Want.Contains(Shown[i]))
                    {
                        LostSelected |= AccountsView.SelectedItems.Contains(Shown[i]);

                        Shown.RemoveAt(i);
                    }
            }
            finally { DeselectingUnseen = false; }

            foreach (Account Row in Wanted)
                if (!Have.Contains(Row)) Shown.Add(Row); // the view puts it in its place in the order

            if (LostSelected) AccountsView_SelectionChanged(AccountsView, null);

            return false;
        }

        /// <summary>An ObservableCollection that can also be refilled with one notice instead of one for each account.</summary>
        private sealed class ShownAccounts : System.Collections.ObjectModel.ObservableCollection<Account>
        {
            public void ReplaceAll(List<Account> With)
            {
                CheckReentrancy();

                Items.Clear();

                foreach (Account Row in With) Items.Add(Row);

                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
            }
        }

        #region Cards or table

        // The same list is drawn two ways: as cards (the templates are in the page's resources), or as the table (its GridView).
        // Everything else about it stays as it is: the selection, groups, tabs, dragging and the right-click menu work in both.

        private const string LayoutSetting = "AccountLayout"; // in [General]: "Cards" or "Table"

        private void Layout_Checked(object sender, RoutedEventArgs e)
        {
            bool Cards = ReferenceEquals(sender, CardsButton);

            if (View == null || Cards == ShowCards) return; // ticked while the page is still being built

            ShowCards = Cards;

            AccountManager.General.Set(LayoutSetting, Cards ? "Cards" : "Table");
            AccountManager.SaveSettings();

            ApplyLayout();
        }

        private void ApplyLayout()
        {
            if (ShowCards) ClearColumnSort(); // the cards have no column headers to undo a sort with

            List<Account> Kept = AccountsView.SelectedItems.OfType<Account>().ToList();

            DeselectingUnseen = true; // the same accounts are selected afterwards, so nothing needs telling in between

            try
            {
                AccountsView.ItemsSource = null; // the rows are built again from nothing, in the other layout
                ((System.Windows.Controls.Primitives.IItemContainerGenerator)AccountsView.ItemContainerGenerator).RemoveAll(); // and no card kept for reuse turns up as a table row

                if (ShowCards)
                {
                    AccountsView.View = null;
                    AccountsView.ItemContainerStyle = (Style)FindResource("AccountCardItem");
                    AccountsView.ItemTemplate = (DataTemplate)FindResource("AccountCard");
                    AccountsView.ItemsPanel = (ItemsPanelTemplate)FindResource("AccountCardPanel");
                }
                else
                {
                    AccountsView.ItemTemplate = null;
                    AccountsView.ClearValue(ItemsControl.ItemsPanelProperty);
                    AccountsView.ItemContainerStyle = (Style)FindResource("GridRow");
                    AccountsView.View = Columns;
                }

                // The card panel leaves out the cards that are off screen by itself, and needs the list to scroll by pixel around it.
                VirtualizingPanel.SetIsVirtualizingWhenGrouping(AccountsView, !ShowCards);
                ScrollViewer.SetCanContentScroll(AccountsView, !ShowCards);

                AccountsView.ItemsSource = View;

                if (View != null)
                    foreach (Account Row in Kept)
                        if (View.Contains(Row)) AccountsView.SelectedItems.Add(Row);
            }
            finally { DeselectingUnseen = false; }

            if (!ShowCards && IsLoaded) FitColumns();
        }

        // The button on a card: join with that account alone, or sign in to it when it has no cookie yet.
        private void CardAction_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is Account Target) JoinOnly(Target);
        }

        private void JoinOnly(Account Target)
        {
            // Selecting it first is what clicking its card would do: the Launch panel takes the place saved on the account, if it has one.
            if (AccountsView.SelectedItems.Count != 1 || !ReferenceEquals(AccountsView.SelectedItem, Target))
            {
                AccountsView.SelectedItems.Clear();
                AccountsView.SelectedItem = Target;
            }

            if (Target.NeedsLogin) ReloginDialog.Open(new List<Account> { Target });
            else if (ReferenceEquals(AccountManager.SelectedAccount, Target)) AccountManager.Instance.JoinServer();
        }

        // A click on a card's button is the button's alone: it must not start a drag, hold back the selection or count as a double-click on the card.
        private static bool OnButton(object Source, ListViewItem Row)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !ReferenceEquals(Current, Row) && !(Current is System.Windows.Controls.Primitives.ButtonBase))
                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);

            return Current is System.Windows.Controls.Primitives.ButtonBase;
        }

        #endregion

        #region Tabs

        // The list is two lists in one: the Accounts tab holds everything that is not hidden, the Hidden tab the rest.
        // What is on the other tab is treated as not there at all: it is not counted, searched, offered in the group filter or selected.

        private bool OnThisTab(Account Row) => Row != null && HiddenAccounts.IsHidden(Row) == ShowingHidden;

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            bool Hidden = ReferenceEquals(sender, HiddenTab);

            if (View == null || Hidden == ShowingHidden) return; // the first tab is ticked while the page is still being built

            ShowingHidden = Hidden;
            GroupShown = null;

            AccountsView.SelectedItems.Clear(); // nothing stays selected that is no longer on screen

            ApplyViewSettings();
            UpdateGroupFilter();
            UpdateSummary();
            Undo.Refresh();
        }

        // The group whose header was clicked, or null when the click was on an account or on nothing.
        private static AccountGroup GroupHeaderAt(object Source)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !(Current is ListViewItem) && !(Current is GroupItem))
                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);

            return ((Current as GroupItem)?.DataContext as CollectionViewGroup)?.Name as AccountGroup;
        }

        // The groups "Hide Group" acts on: the one whose header was right-clicked, otherwise those of the selected accounts.
        private List<string> MenuGroups() => MenuGroup != null ? new List<string> { MenuGroup.Name } : Selected.Select(GroupOf).Distinct().ToList();

        private void HideAccount_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Targets = Selected.ToList();

            if (Targets.Count == 0) return;

            if (ShowingHidden) HiddenAccounts.Unhide(Targets);
            else HiddenAccounts.Hide(Targets);
        }

        private void HideGroup_Click(object sender, RoutedEventArgs e)
        {
            List<string> Names = MenuGroups();

            if (Names.Count == 0) return;

            if (ShowingHidden) HiddenAccounts.UnhideGroups(Names);
            else HiddenAccounts.HideGroups(Names);
        }

        #endregion

        #region Group filter

        /// <summary>An entry in the group filter. Name is the group as stored on the accounts; null stands for "All groups".</summary>
        private sealed class GroupChoice
        {
            public string Name { get; set; }
            public string Title { get; set; }
        }

        private static string GroupOf(Account Row) => Row.Group ?? string.Empty;

        // Keeps the filter's list in step with the groups that exist. It is only rebuilt when a group appears, disappears or is renamed.
        private void UpdateGroupFilter()
        {
            List<string> Names;

            try { Names = ViewSource.Where(OnThisTab).Select(GroupOf).Distinct().OrderBy(Name => Name, Comparer<string>.Create(AccountGroups.Compare)).ToList(); } // same order as the list
            catch (InvalidOperationException) { return; } // the list changed on another thread mid-read; the refresh that follows comes back here

            bool Vanished = GroupShown != null && !Names.Contains(GroupShown); // the group being shown was emptied, renamed or removed

            if (Vanished) GroupShown = null;

            bool Same = GroupFilter.Items.Count == Names.Count + 1;

            for (int i = 0; Same && i < Names.Count; i++)
                Same = ((GroupChoice)GroupFilter.Items[i + 1]).Name == Names[i];

            FillingGroupFilter = true;

            try
            {
                if (!Same)
                {
                    GroupFilter.Items.Clear();
                    GroupFilter.Items.Add(new GroupChoice { Name = null, Title = "All groups" });

                    foreach (string Name in Names)
                        GroupFilter.Items.Add(new GroupChoice { Name = Name, Title = GroupTitleConverter.Title(Name) });
                }

                int Wanted = GroupShown == null ? 0 : Names.IndexOf(GroupShown) + 1;

                if (GroupFilter.SelectedIndex != Wanted) GroupFilter.SelectedIndex = Wanted;
            }
            finally { FillingGroupFilter = false; }

            GroupFilter.Visibility = Names.Count > 1 ? Visibility.Visible : Visibility.Collapsed; // nothing to choose between with a single group

            if (Vanished) ApplyViewSettings(); // back to showing every group
        }

        private void GroupFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FillingGroupFilter || View == null) return;

            GroupShown = (GroupFilter.SelectedItem as GroupChoice)?.Name;

            ApplyViewSettings();
            UpdateSummary();
        }

        #endregion

        #region Collapsed groups

        // A group is collapsed from its header in the list (see ListGroupItem in Theme.xaml); AccountGroups keeps and saves which ones are.

        private void GroupCollapseChanged(AccountGroup Group)
        {
            if (Group.IsCollapsed && ShowGroups) DeselectUnseen();
        }

        // Remove, Join and the rest act on the selection, so an account that cannot be seen must not stay in it.
        // Select-all and shift-click ranges would otherwise pick up the accounts inside collapsed groups,
        // and an account that was just hidden or shown again has left for the other tab.
        private void DeselectUnseen()
        {
            if (DeselectingUnseen || AccountsView.SelectedItems.Count == 0) return;

            List<Account> Unseen = AccountsView.SelectedItems.OfType<Account>().Where(Row => !OnThisTab(Row) || (ShowGroups && AccountGroups.For(Row.Group).IsCollapsed)).ToList();

            if (Unseen.Count == 0) return;

            DeselectingUnseen = true; // one selection update for all of them instead of one each

            try
            {
                foreach (Account Row in Unseen)
                    AccountsView.SelectedItems.Remove(Row);
            }
            finally { DeselectingUnseen = false; }

            AccountsView_SelectionChanged(AccountsView, null);
        }

        /// <summary>Accounts that were put back are selected, as they were when they were removed, unless others have been since.</summary>
        private void SelectAgain(List<Account> Back)
        {
            if (AccountsView.SelectedItems.Count > 0) return;

            SetSelectedItems(AccountsView, View.Cast<Account>().Where(new HashSet<Account>(Back).Contains));
        }

        // The list's own way to select many at once, open to derived classes only: adding them one by one took 0.3 s for 1000 and 15 s for 4000
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method)]
        private static extern bool SetSelectedItems(ListBox List, System.Collections.IEnumerable Items);

        private void SetAllGroupsCollapsed(bool Collapse)
        {
            try { AccountGroups.SetCollapsed(ViewSource.Where(OnThisTab).Select(GroupOf).Distinct().ToList(), Collapse); }
            catch (InvalidOperationException) { } // the list changed on another thread mid-read
        }

        private void CollapseAllGroups_Click(object sender, RoutedEventArgs e) => SetAllGroupsCollapsed(true);
        private void ExpandAllGroups_Click(object sender, RoutedEventArgs e) => SetAllGroupsCollapsed(false);

        #endregion

        // With usernames hidden only what is shown can be found
        private static bool Matches(Account Row, string Search) =>
            (AccountManager.State.HideUsernames ? Contains(DisplayName(Row), Search) : Contains(Row.Username, Search) || Contains(Row.DisplayName, Search) || Contains(Row.Alias, Search)) || Contains(Row.Description, Search) || Contains(Row.Group, Search);

        private static bool Contains(string Text, string Search) => Text != null && Text.IndexOf(Search, StringComparison.OrdinalIgnoreCase) >= 0;

        private void UpdateSummary()
        {
            int Total = View.Count, Shown = View.Count, Selected = AccountsView.SelectedItems.Count, Waiting = 0;

            // Only this tab's accounts count: a total that included the other tab would give away how many are hidden.
            try
            {
                Total = ViewSource.Count(OnThisTab);
                Waiting = ViewSource.Count(Account => OnThisTab(Account) && Account.NeedsLogin);
            }
            catch (InvalidOperationException) { } // edited on another thread mid-count; the next refresh corrects it

            CountText.Text = (Shown == Total ? $"{Total} account{(Total == 1 ? "" : "s")}" : $"{Shown} of {Total} accounts") + (Selected > 1 ? $"  ·  {Selected} selected" : "");
            ExportButton.IsEnabled = AccountManager.AccountsList.Count > 0; // Export saves every account, hidden ones too

            SignInBanner.Visibility = Waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
            SignInBannerText.Text = Waiting == 1 ? "1 account is not signed in yet." : $"{Waiting} accounts are not signed in yet.";

            EmptyState.Visibility = Shown == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = Total > 0 ? "No matching accounts" : ShowingHidden ? "Nothing is hidden" : ViewSource.Count == 0 ? "No accounts yet" : "No accounts here";
            EmptyHint.Text = Total > 0 ? (GroupShown != null && SearchBox.Text.Trim().Length == 0 ? "This group is empty." : "Nothing matches the search.")
                : ShowingHidden ? "Right-click an account or a group's name and choose Hide to keep it off the main list."
                : "Add one with the button above, or drop a cookie here.";
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (View == null) return;

            ApplyViewSettings();
            UpdateSummary();
        }

        private void Header_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is GridViewColumnHeader Header) || !(Header.Tag is string Column)) return;

            // Click cycles a column through ascending, descending and back to the saved order.
            if (Order.Column != Column) { Order.Column = Column; Order.Descending = false; }
            else if (!Order.Descending) Order.Descending = true;
            else Order.Column = null;

            ShowSortArrows();

            View.Refresh();
        }

        // The arrow on the header of the column the list is sorted by. UsernameColumn is included while it is out of the table.
        private void ShowSortArrows()
        {
            foreach (GridViewColumn Each in Columns.Columns.Concat(Columns.Columns.Contains(UsernameColumn) ? Enumerable.Empty<GridViewColumn>() : new[] { UsernameColumn }))
                if (Each.Header is GridViewColumnHeader Other && Other.Tag is string Name)
                {
                    string Title = ((string)Other.Content).TrimEnd(' ', '▲', '▼');

                    Other.Content = Name == Order.Column ? $"{Title} {(Order.Descending ? '▼' : '▲')}" : Title;
                }
        }

        /// <summary>
        /// Goes back to the saved order when the header that set a sort is no longer there to undo it:
        /// on the cards, or when hiding usernames takes the Username column away.
        /// </summary>
        private void ClearColumnSort(string OnlyColumn = null)
        {
            if (Order.Column == null || (OnlyColumn != null && Order.Column != OnlyColumn)) return;

            Order.Column = null;
            Order.Descending = false;

            ShowSortArrows();

            View?.Refresh();
        }

        // The description column takes whatever width the other columns leave.
        private void AccountsView_SizeChanged(object sender, SizeChangedEventArgs e) => FitColumns();

        private void FitColumns()
        {
            if (ShowCards) return; // the table is not on screen

            double Others = Columns.Columns.Where(Each => Each != DescriptionColumn).Sum(Each => Each.ActualWidth);
            double Free = AccountsView.ActualWidth - Others - SystemParameters.VerticalScrollBarWidth - 14;

            if (Free > 0) DescriptionColumn.Width = Math.Max(120, Free);
        }

        private void HideUsernames_Click(object sender, RoutedEventArgs e)
        {
            AccountManager.State.HideUsernames = HideUsernamesBox.IsChecked == true;
            AccountManager.SaveSettings();

            ApplyHideUsernames();
            if (SearchBox.Text.Trim().Length > 0) { ApplyViewSettings(); UpdateSummary(); } // a hidden name must not be found any more
            ShowSelection();
        }

        private void ApplyHideUsernames()
        {
            bool Hide = AccountManager.State.HideUsernames, Present = Columns.Columns.Contains(UsernameColumn);

            if (Hide && Present)
            {
                Columns.Columns.Remove(UsernameColumn);
                ClearColumnSort("Username"); // its header, the only way to undo the sort, has gone with it
            }
            else if (!Hide && !Present) Columns.Columns.Insert(0, UsernameColumn);

            if (IsLoaded) FitColumns();
        }

        /// <summary>What to call an account on screen: its username, or its alias (or a masked name) while usernames are hidden.</summary>
        private static string DisplayName(Account Named) => AccountManager.DisplayName(Named);

        #endregion

        #region Selection

        private List<Account> Selected => AccountManager.SelectedAccounts;

        private void AccountsView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DeselectingUnseen) return; // DeselectUnseen comes back here once it is done

            if (e != null && e.AddedItems.Count > 0 && ShowGroups && e.AddedItems.OfType<Account>().Any(Row => AccountGroups.For(Row.Group).IsCollapsed))
            {
                DeselectUnseen();
                return;
            }

            List<Account> Chosen = AccountsView.SelectedItems.Cast<Account>().ToList();

            Chosen.Sort(Order.ByPosition); // keep list order no matter what order the rows were clicked in

            AccountManager.SelectedAccounts = Chosen;
            AccountManager.SelectedAccount = Chosen.Count == 1 ? Chosen[0] : null;

            ShowSelection();
            UpdateSummary();

            Account Single = AccountManager.SelectedAccount;

            // With nothing selected the boxes are emptied, so an account that was just hidden, or was left behind on the Hidden tab,
            // does not leave its alias and description on screen.
            if (Chosen.Count == 0) AliasBox.Text = DescriptionBox.Text = string.Empty;

            if (Single == null) return;

            AliasBox.Text = Single.Alias;
            DescriptionBox.Text = Single.Description;

            if (!string.IsNullOrEmpty(Single.GetField("SavedPlaceId"))) AccountManager.State.PlaceId = Single.GetField("SavedPlaceId");
            if (!string.IsNullOrEmpty(Single.GetField("SavedJobId"))) AccountManager.State.JobId = Single.GetField("SavedJobId");
        }

        private void ShowSelection()
        {
            SelectionTitle.Text = Selected.Count == 0 ? "No account selected" : Selected.Count == 1 ? DisplayName(Selected[0]) : $"{Selected.Count} accounts selected";
            JoinButton.Content = Selected.Count > 1 ? $"Launch {Selected.Count} accounts" : "Join";
            RemoveButton.IsEnabled = Selected.Count > 0; // greyed out until there is something to remove

            PerformanceCard.Show(Selected);
        }

        private bool NeedSelection()
        {
            if (Selected.Count > 0) return true;

            MessageBox.Show("Select an account first.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);

            return false;
        }

        private void AccountsView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ListViewItem Row = RowAt(e.OriginalSource);

            if (Row == null || OnButton(e.OriginalSource, Row)) return;

            AliasBox.Focus(); // double-click a row to edit it
            AliasBox.SelectAll();
        }

        private void AccountsView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            MenuGroup = ShowGroups ? GroupHeaderAt(e.OriginalSource) : null;

            List<string> Groups = MenuGroups();

            // An underscore in a menu header marks an access key, so one in a group's name is doubled to show as itself.
            string Named = Groups.Count == 1 ? $" \"{GroupTitleConverter.Title(Groups[0]).Replace("_", "__")}\"" : "";

            HideAccountItem.Header = (ShowingHidden ? "Unhide " : "Hide ") + (Selected.Count > 1 ? $"{Selected.Count} Accounts" : "Account");
            HideAccountItem.IsEnabled = Selected.Count > 0;
            HideAccountItem.ToolTip = ShowingHidden ? "Puts the selected accounts back on the main list" : "Moves the selected accounts to the Hidden tab, off this list";

            HideGroupItem.Header = (ShowingHidden ? "Unhide " : "Hide ") + (Groups.Count > 1 ? $"{Groups.Count} Groups" : "Group" + Named);
            HideGroupItem.IsEnabled = Groups.Count > 0;
            HideGroupItem.ToolTip = ShowingHidden ? "Puts every account of the group back on the main list" : "Moves the whole group to the Hidden tab, with any account added to it later";

            FillRejoinItems();

            ToggleGroupsItem.IsChecked = ShowGroups;
            CollapseAllGroupsItem.IsEnabled = ExpandAllGroupsItem.IsEnabled = ShowGroups;

            // Read each time: the page is kept between visits, so Developer mode turned on in Settings shows without a restart.
            DeveloperMenu.Visibility = AccountManager.Developer.Get<bool>("DevMode") ? Visibility.Visible : Visibility.Collapsed;
        }

        #endregion

        #region Presence

        private void AccountsView_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange == 0) return;

            PresenceSettle.Stop();
            PresenceSettle.Interval = TimeSpan.FromSeconds(3.5);
            PresenceSettle.Start();
        }

        private async Task UpdatePresence()
        {
            if (!AccountManager.General.Get<bool>("ShowPresence")) return;

            long[] Visible = Ui.Descendants<ListViewItem>(AccountsView).Where(Row => Row.IsVisible).Select(Row => Row.DataContext).OfType<Account>().Select(Row => Row.UserID).Distinct().Take(100).ToArray();

            if (Visible.Length == 0) return;

            try { await Presence.UpdatePresence(Visible); }
            catch (Exception x) { Program.Logger.Error($"Failed to update presence: {x.Message}"); }
        }

        #endregion

        #region Drag and drop

        private static ListViewItem RowAt(object Source)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !(Current is ListViewItem))
                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);

            return Current as ListViewItem;
        }

        // The group header (the toggle at the top of a group) a press or a drag is over, if any.
        private static System.Windows.Controls.Primitives.ToggleButton HeaderAt(object Source)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !(Current is ListViewItem) && !(Current is GroupItem))
            {
                if (Current is System.Windows.Controls.Primitives.ToggleButton Toggle && Toggle.TemplatedParent is GroupItem) return Toggle;

                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);
            }

            return null;
        }

        private static string GroupNameOf(FrameworkElement Element) => ((Element?.DataContext as CollectionViewGroup)?.Name as AccountGroup)?.Name;

        private void AccountsView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DragOrigin = null;
            DeferredSelect = null;
            DraggedHeader = null;

            ListViewItem Row = RowAt(e.OriginalSource);

            if (Row == null)
            {
                // A group's header: dragging it moves the whole group. A click without a drag still collapses or expands it.
                var Header = ShowGroups ? HeaderAt(e.OriginalSource) : null;

                if (Header != null && GroupNameOf(Header) != null && e.ClickCount == 1)
                {
                    DragOrigin = e.GetPosition(AccountsView);
                    DraggedHeader = Header;
                }

                return; // otherwise the scroll bar or empty space
            }

            if (OnButton(e.OriginalSource, Row)) return; // a card's button

            DragOrigin = e.GetPosition(AccountsView);

            // Pressing on one of several selected rows would normally drop the others straight away, which makes dragging a group impossible.
            // Hold the selection until the button comes back up without a drag.
            if (Row.IsSelected && AccountsView.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
            {
                DeferredSelect = Row.DataContext as Account;
                e.Handled = true;
            }
        }

        private void AccountsView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (DeferredSelect != null)
            {
                Account Only = DeferredSelect;

                AccountsView.SelectedItems.Clear();
                AccountsView.SelectedItem = Only;
            }

            DragOrigin = null;
            DeferredSelect = null;
            DraggedHeader = null;
        }

        private void AccountsView_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (DragOrigin == null || e.LeftButton != MouseButtonState.Pressed) return;

            Vector Moved = e.GetPosition(AccountsView) - DragOrigin.Value;

            if (Math.Abs(Moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(Moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            DataObject Data = null;

            if (DraggedHeader != null)
            {
                string Group = GroupNameOf(DraggedHeader);

                // Taking the mouse away from the header first means letting go does not also collapse or expand it.
                DraggedHeader.ReleaseMouseCapture();

                if (Group != null) Data = new DataObject(GroupDragFormat, Group);
            }
            else
            {
                List<Account> Dragged = Selected.ToList();

                if (Dragged.Count > 0) Data = new DataObject(DragFormat, Dragged);
            }

            DragOrigin = null;
            DeferredSelect = null;
            DraggedHeader = null;

            if (Data == null) return;

            ActiveDrag = Data;
            AutoScrollPending = 0;
            AutoScrollTimer.Start();

            try { DragDrop.DoDragDrop(AccountsView, Data, DragDropEffects.Move); }
            finally
            {
                AutoScrollTimer.Stop();
                ActiveDrag = null;
                ShowDropMarker(null);
            }
        }

        #region Where a drag would land

        private enum DropKind { None, Before, After, IntoGroup }

        private sealed class DropPlan
        {
            public DropKind Kind;
            public Account Target; // the account the dragged ones go next to
            public string Group; // the group they go into, or the group a dragged group goes next to
            public Point From, To; // the line drawn where they will land
            public Rect Box; // or the outline drawn round a group's header, for IntoGroup
        }

        private static readonly DropPlan NoDrop = new DropPlan { Kind = DropKind.None };

        private Rect BoundsOf(FrameworkElement Element) => Element.TransformToAncestor(AccountsView).TransformBounds(new Rect(Element.RenderSize));

        // The part of the list the rows scroll in, in the list's own coordinates.
        private Rect Viewport()
        {
            ScrollViewer Scroller = ListScroller();

            if (Scroller == null) return new Rect(AccountsView.RenderSize);

            Rect Outer = Scroller.TransformToAncestor(AccountsView).TransformBounds(new Rect(Scroller.RenderSize));

            // The table's column headers sit above the rows, inside the scroller.
            if (!ShowCards && Ui.Descendants<GridViewHeaderRowPresenter>(Scroller).FirstOrDefault() is GridViewHeaderRowPresenter Headers && Headers.IsVisible)
            {
                double Top = Headers.TransformToAncestor(AccountsView).TransformBounds(new Rect(Headers.RenderSize)).Bottom;

                if (Top > Outer.Top && Top < Outer.Bottom) Outer = new Rect(Outer.Left, Top, Outer.Width, Outer.Bottom - Top);
            }

            return Outer;
        }

        private static double DistanceTo(Rect Box, Point At)
        {
            double X = Math.Max(Math.Max(Box.Left - At.X, 0), At.X - Box.Right);
            double Y = Math.Max(Math.Max(Box.Top - At.Y, 0), At.Y - Box.Bottom);

            return X * X + Y * Y;
        }

        private DropPlan PlanDrop(Point At, IDataObject Data)
        {
            if (View == null || Data == null) return NoDrop;

            Rect Shown = Viewport();

            if (Data.GetDataPresent(GroupDragFormat)) return PlanGroupDrop(At, Data.GetData(GroupDragFormat) as string, Shown);
            if (!(Data.GetData(DragFormat) is List<Account> Dragged) || Dragged.Count == 0) return NoDrop;

            // Over a group's header: into that group, at its top.
            if (ShowGroups && HeaderAt(AccountsView.InputHitTest(At)) is FrameworkElement Header && GroupNameOf(Header) is string Into)
            {
                CollectionViewGroup Group = View.Groups?.OfType<CollectionViewGroup>().FirstOrDefault(Each => (Each.Name as AccountGroup)?.Name == Into);
                Account First = Group?.Items.OfType<Account>().FirstOrDefault(Row => !Dragged.Contains(Row));

                if (First == null && Dragged.All(Row => GroupOf(Row) == Into)) return NoDrop; // the whole group is what is being dragged

                return new DropPlan { Kind = DropKind.IntoGroup, Target = First, Group = Into, Box = BoundsOf(Header) };
            }

            // Otherwise next to the account nearest the pointer: rows above or below it, cards to its left or right.
            ListViewItem Nearest = null;
            Rect NearestBox = Rect.Empty;
            double Best = double.MaxValue;

            foreach (ListViewItem Row in Ui.Descendants<ListViewItem>(AccountsView))
            {
                if (!Row.IsVisible || !(Row.DataContext is Account)) continue;

                Rect Box = BoundsOf(Row);

                if (!Box.IntersectsWith(Shown)) continue;

                double Distance = DistanceTo(Box, At);

                if (Distance < Best) { Best = Distance; Nearest = Row; NearestBox = Box; }
            }

            if (Nearest == null || !(Nearest.DataContext is Account Target) || Dragged.Contains(Target)) return NoDrop;

            DropPlan Plan = new DropPlan { Target = Target, Group = GroupOf(Target) };

            if (ShowCards)
            {
                Plan.Kind = At.X < NearestBox.Left + NearestBox.Width / 2 ? DropKind.Before : DropKind.After;

                double X = Plan.Kind == DropKind.Before ? NearestBox.Left - 2 : NearestBox.Right + 2;

                Plan.From = new Point(X, NearestBox.Top + 4);
                Plan.To = new Point(X, NearestBox.Bottom - 4);
            }
            else
            {
                Plan.Kind = At.Y < NearestBox.Top + NearestBox.Height / 2 ? DropKind.Before : DropKind.After;

                double Y = Plan.Kind == DropKind.Before ? NearestBox.Top : NearestBox.Bottom;

                Plan.From = new Point(NearestBox.Left + 4, Y);
                Plan.To = new Point(Math.Min(NearestBox.Right, Shown.Right) - 4, Y);
            }

            return Plan;
        }

        // A dragged group goes before the group under the pointer when it is being moved up, after it when moved down.
        private DropPlan PlanGroupDrop(Point At, string Dragged, Rect Shown)
        {
            if (Dragged == null || !ShowGroups) return NoDrop;

            GroupItem Nearest = null;
            Rect NearestBox = Rect.Empty;
            double Best = double.MaxValue;

            foreach (GroupItem Group in Ui.Descendants<GroupItem>(AccountsView))
            {
                if (!Group.IsVisible || GroupNameOf(Group) == null) continue;

                Rect Box = BoundsOf(Group);

                if (!Box.IntersectsWith(Shown)) continue;

                double Distance = At.Y < Box.Top ? Box.Top - At.Y : At.Y > Box.Bottom ? At.Y - Box.Bottom : 0;

                if (Distance < Best) { Best = Distance; Nearest = Group; NearestBox = Box; }
            }

            string Target = GroupNameOf(Nearest);

            if (Target == null || Target == Dragged) return NoDrop;

            bool After = AccountGroups.Compare(Dragged, Target) < 0;

            // The far edge of a long group may be off screen: the line is kept where it can be seen.
            double Y = After ? Math.Min(NearestBox.Bottom, Shown.Bottom - 2) : Math.Max(NearestBox.Top + 4, Shown.Top + 2);

            return new DropPlan
            {
                Kind = After ? DropKind.After : DropKind.Before,
                Group = Target,
                From = new Point(NearestBox.Left + 6, Y),
                To = new Point(Math.Min(NearestBox.Right, Shown.Right) - 6, Y)
            };
        }

        private void ShowDropMarker(DropPlan Plan)
        {
            if (DropMarker == null)
            {
                if (Plan == null || Plan.Kind == DropKind.None) return;

                AdornerLayer Layer = AdornerLayer.GetAdornerLayer(AccountsView);

                if (Layer == null) return;

                DropMarker = new DropMarkerAdorner(AccountsView);
                Layer.Add(DropMarker);
            }

            if (Plan == null || Plan.Kind == DropKind.None) DropMarker.Hide();
            else if (Plan.Kind == DropKind.IntoGroup) DropMarker.ShowBox(Plan.Box, Viewport());
            else DropMarker.ShowLine(Plan.From, Plan.To, Viewport());
        }

        #endregion

        #region Scrolling while dragging

        // Holding a drag near the top or bottom of the list scrolls it, faster the closer to (or further past) the edge.

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint Point);

        private struct NativePoint { public int X, Y; }

        private ScrollViewer CachedScroller;

        private ScrollViewer ListScroller()
        {
            if (CachedScroller == null || !CachedScroller.IsDescendantOf(AccountsView))
                CachedScroller = Ui.Descendants<ScrollViewer>(AccountsView).FirstOrDefault();

            return CachedScroller;
        }

        private void AutoScroll_Tick(object sender, EventArgs e)
        {
            if (ActiveDrag == null || !IsLoaded || !GetCursorPos(out NativePoint Cursor)) return;

            ScrollViewer Scroller = ListScroller();

            if (Scroller == null || PresentationSource.FromVisual(AccountsView) == null) return;

            Point At = AccountsView.PointFromScreen(new Point(Cursor.X, Cursor.Y));
            Rect Shown = Viewport();

            if (At.X < Shown.Left - 300 || At.X > Shown.Right + 300) { AutoScrollPending = 0; return; } // far off to the side: the drag is going elsewhere

            double Zone = Math.Min(80, Shown.Height / 4), Depth = 0;

            if (At.Y < Shown.Top + Zone) Depth = -(Shown.Top + Zone - At.Y) / Zone;
            else if (At.Y > Shown.Bottom - Zone) Depth = (At.Y - (Shown.Bottom - Zone)) / Zone;

            if (Depth == 0) { AutoScrollPending = 0; return; }

            // It keeps going however far above or below the list the pointer goes; past the edge it only stops getting faster.
            Depth = Math.Max(-3, Math.Min(3, Depth));

            double Pixels = Math.Sign(Depth) * (20 + 60 * Math.Abs(Depth) * Math.Abs(Depth)); // per tick (30 ms): about 2700 pixels a second at the edge, up to about 18000 far past it
            double Before = Scroller.VerticalOffset;

            if (Scroller.CanContentScroll)
            {
                // The table scrolls a row at a time: whole rows are let through as the pixels add up.
                double RowHeight = Ui.Descendants<ListViewItem>(AccountsView).FirstOrDefault(Row => Row.IsVisible)?.ActualHeight ?? 30;

                AutoScrollPending += Pixels / Math.Max(RowHeight, 16);

                int Rows = (int)AutoScrollPending;

                if (Rows == 0) return;

                AutoScrollPending -= Rows;
                Scroller.ScrollToVerticalOffset(Before + Rows);
            }
            else Scroller.ScrollToVerticalOffset(Before + Pixels);

            // The rows moved under a pointer that did not: show where the drop would now land.
            Scroller.UpdateLayout();

            if (Scroller.VerticalOffset != Before) ShowDropMarker(PlanDrop(At, ActiveDrag));
        }

        #endregion

        private void AccountsView_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DragFormat) || e.Data.GetDataPresent(GroupDragFormat))
            {
                DropPlan Plan = PlanDrop(e.GetPosition(AccountsView), e.Data);

                e.Effects = Plan.Kind == DropKind.None ? DragDropEffects.None : DragDropEffects.Move;

                ShowDropMarker(Plan);
            }
            else e.Effects = e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text) ? DragDropEffects.Copy : DragDropEffects.None;

            e.Handled = true;
        }

        private void AccountsView_DragLeave(object sender, DragEventArgs e)
        {
            // Raised too when the pointer only passes from one row to the next; the marker goes only once it has left the list.
            if (!new Rect(AccountsView.RenderSize).Contains(e.GetPosition(AccountsView))) ShowDropMarker(null);
        }

        private void AccountsView_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;

            DropPlan Plan = e.Data.GetDataPresent(DragFormat) || e.Data.GetDataPresent(GroupDragFormat) ? PlanDrop(e.GetPosition(AccountsView), e.Data) : NoDrop;

            ShowDropMarker(null);

            if (e.Data.GetData(GroupDragFormat) is string DraggedGroup)
            {
                if (Plan.Kind != DropKind.None && AccountGroups.MoveGroup(DraggedGroup, Plan.Group, Plan.Kind == DropKind.After))
                {
                    View?.Refresh();
                    UpdateGroupFilter();
                }

                return;
            }

            if (e.Data.GetData(DragFormat) is List<Account> Dragged)
            {
                switch (Plan.Kind)
                {
                    case DropKind.Before:
                    case DropKind.After:
                        AccountManager.MoveAccounts(Dragged, Plan.Target, Plan.Kind == DropKind.After);
                        break;

                    case DropKind.IntoGroup:
                        if (Plan.Target != null) AccountManager.MoveAccounts(Dragged, Plan.Target);
                        else AccountManager.MoveAccountsToGroup(Dragged, Plan.Group);
                        break;

                    default: return;
                }

                if (ShowingHidden) HiddenAccounts.KeepHidden(Dragged); // leaving a hidden group for one that is not must not put them on the main list

                return;
            }

            string Text = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) as string;

            if (!string.IsNullOrEmpty(Text))
                Task.Run(() => AccountManager.ImportCookies(Text)); // text dropped from elsewhere: import any cookies in it
        }

        #endregion

        #region Adding and removing

        private async void Add_Click(object sender, RoutedEventArgs e)
        {
            AddButton.IsEnabled = false;

            try { await new AccountBrowser().Login(); }
            catch (Exception x)
            {
                Program.Logger.Error($"[Add_Click] An error was encountered attempting to login: {x}");

                MessageBox.Show($"The login browser could not be opened.\n\n{x.Message}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { AddButton.IsEnabled = true; }
        }

        // Every account on this tab that is waiting for it. The other tab's are left alone: a sign-in window shows the account's name.
        private void SignInAll_Click(object sender, RoutedEventArgs e) => ReloginDialog.Open(AccountManager.AccountsList.Where(Account => OnThisTab(Account) && Account.NeedsLogin).ToList());

        private void AddMenu_Click(object sender, RoutedEventArgs e)
        {
            ContextMenu Menu = AddMenuButton.ContextMenu;

            Menu.PlacementTarget = AddMenuButton;
            Menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            Menu.IsOpen = true;
        }

        private async void AddUserPass_Click(object sender, RoutedEventArgs e)
        {
            string Combos = InputDialog.Ask("Separate the accounts with new lines.\nEach line must be in user:pass form.", "Import by User:Pass", Kind: InputKind.Block, AcceptLabel: "Log in");

            if (string.IsNullOrWhiteSpace(Combos)) return;

            List<(string Username, string Password)> ComboList = LoginCombo.ParseList(Combos);

            var Size = new System.Numerics.Vector2(455, 485);

            if (ComboList.Count == 0) return;

            if (!AccountBrowser.IsRuntimeAvailable(out _)) { await new AccountBrowser().LaunchBrowser(); return; } // says what is missing, once rather than per line

            AccountBrowser.CreateGrid(Size);

            // Two browsers at a time: the next one opens only once one of them has signed in (it then closes itself) or was closed.
            // Login alone returns as soon as the form is submitted, which let every window open at once.
            async Task SignIn(int Index, string Username, string Password)
            {
                try { await new AccountBrowser() { Index = Index, Size = Size }.LoginAndWait(Username, Password); }
                catch (Exception x) { Program.Logger.Error($"[AddUserPass_Click] A login browser failed: {x.Message}"); } // never the combo: it holds the password
            }

            List<Task> Open = new List<Task>();

            for (int i = 0; i < ComboList.Count; i++)
            {
                if (Open.Count >= 2) Open.Remove(await Task.WhenAny(Open));

                Open.Add(SignIn(i, ComboList[i].Username, ComboList[i].Password));
            }

            await Task.WhenAll(Open);
        }

        private async void AddCookies_Click(object sender, RoutedEventArgs e)
        {
            string Pasted = InputDialog.Ask("Paste one .ROBLOSECURITY cookie per line.", "Import Cookies", Kind: InputKind.Block, AcceptLabel: "Import");

            if (string.IsNullOrWhiteSpace(Pasted)) return;

            string[] Cookies = Pasted.Split('\n').Select(Line => Line.Trim()).Where(Line => Line.Length > 0).ToArray();
            int Added = await Task.Run(() => Cookies.Count(Cookie => AccountManager.AddAccount(Cookie) != null)); // each one is a web request

            MessageBox.Show(Added == Cookies.Length ? $"Added {Added} account{(Added == 1 ? "" : "s")}." : $"Added {Added} of {Cookies.Length}. The rest were rejected by Roblox: expired or incomplete cookies.",
                "Import Cookies", MessageBoxButtons.OK, Added == Cookies.Length ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private void ImportExport_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Import Accounts";

            Microsoft.Win32.OpenFileDialog Dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = Caption,
                DefaultExt = ".json",
                Filter = "Accounts exported by this app (*.json)|*.json"
            };

            if (Dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            try
            {
                int Added = AccountManager.ImportExportedAccounts(Dialog.FileName, out int Updated, out List<string> Shortened);
                string Note = Account.ShortenedNote(Shortened);

                MessageBox.Show(Added == 0 && Updated == 0
                        ? "Every account in the file is already here, with nothing missing."
                        : $"Added {Added} account{(Added == 1 ? "" : "s")} and updated {Updated}." + (Note.Length > 0 ? $"\n\n{Note}" : ""),
                    Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception x) when (x is System.IO.InvalidDataException || x is System.IO.IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not import accounts: {x.Message}"); // never what was in the file

                MessageBox.Show($"The file could not be imported.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void AddCustom_Click(object sender, RoutedEventArgs e)
        {
            int Count = 1;

            if (Keyboard.Modifiers == ModifierKeys.Shift && !int.TryParse(InputDialog.Ask("Amount (limited to 15)", "Launch Browser", "1"), out Count))
                return;

            if (!Uri.TryCreate(InputDialog.Ask("URL", "Launch Browser", "https://roblox.com/"), UriKind.Absolute, out Uri Link)) return;

            string Script = InputDialog.Ask("JavaScript to run once the page has loaded (optional)", "Launch Browser", Kind: InputKind.Block) ?? string.Empty;

            var Size = new System.Numerics.Vector2(550, 440);

            AccountBrowser.CreateGrid(Size);

            for (int i = 0; i < Math.Min(Math.Max(Count, 1), 15); i++)
            {
                var Browser = new AccountBrowser() { Size = Size, Index = i };

                _ = Browser.LaunchBrowser(Url: Link.ToString(), Script: Script, PostNavigation: b => b.LoginTask());
            }
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Removing = Selected.ToList();

            if (Removing.Count == 0) return;

            string Question = Removing.Count > 1 ? $"Are you sure you want to remove {Removing.Count} accounts?" : $"Are you sure you want to remove {DisplayName(Removing[0])}?";

            if (MessageBox.Show(Question, Removing.Count > 1 ? "Remove Accounts" : "Remove Account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                AccountManager.RemoveAccounts(Removing);
        }

        // Every account in the list, the Hidden tab's included: the file is a copy of the whole list, not of what is on screen.
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Export Accounts";

            if (AccountManager.AccountsList.Count == 0)
            {
                MessageBox.Show("There are no accounts to export yet.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!MessageBox.Ask("The file holds each account's cookie as plain text. Anyone who gets the file can use those accounts without a password.\n\nKeep it somewhere safe, never send it to anyone, and delete it once you are done with it.",
                    Caption, "Export every account with its cookie?", "Choose where to save", "Cancel", MessageBoxIcon.Warning))
                return;

            Microsoft.Win32.SaveFileDialog Dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Caption,
                FileName = "Accounts",
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                Filter = "Accounts with their details and cookies (*.json)|*.json|Cookies only, one per line (*.txt)|*.txt"
            };

            if (Dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            bool CookiesOnly = string.Equals(System.IO.Path.GetExtension(Dialog.FileName), ".txt", StringComparison.OrdinalIgnoreCase);

            try
            {
                int Written = AccountManager.ExportAccounts(Dialog.FileName, CookiesOnly, out int WithoutCookie);

                string Result = $"Saved {Written} account{(Written == 1 ? "" : "s")} to {System.IO.Path.GetFileName(Dialog.FileName)}.";

                if (WithoutCookie > 0)
                    Result += $"\n\n{WithoutCookie} account{(WithoutCookie == 1 ? " is" : "s are")} not signed in and {(WithoutCookie == 1 ? "has" : "have")} no cookie, so "
                        + (CookiesOnly ? $"{(WithoutCookie == 1 ? "it was" : "they were")} left out." : $"{(WithoutCookie == 1 ? "it is" : "they are")} in the file without one.");

                MessageBox.Show(Result, Caption, MessageBoxButtons.OK, WithoutCookie > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            catch (Exception x) when (x is System.IO.IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not export the accounts: {x.Message}"); // the message names the file, never what was in it

                MessageBox.Show($"The file could not be saved.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SortAlphabetically_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to sort every account alphabetically?\nThis replaces the order you arranged them in.", MessageBox.DefaultCaption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                AccountManager.SortAccountsAlphabetically();
        }

        #endregion

        #region Launch panel

        private void ShowRecentGames()
        {
            string Typed = AccountManager.State.PlaceId; // replacing the list must not wipe what is in the box

            PlaceBox.ItemsSource = AccountManager.RecentGamesNewestFirst().Select(AccountManager.RecentGameLabel).Where(Label => !string.IsNullOrEmpty(Label)).Distinct().ToList();

            AccountManager.State.PlaceId = Typed;
            PlaceBox.Text = Typed;
        }

        private void QueueRecentGames()
        {
            if (Interlocked.Exchange(ref RecentPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RecentPending, 0);

                ShowRecentGames();
            });
        }

        private void SelectAllOnFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // Lets a click followed by Ctrl+V replace the whole value. Deferred, because the click itself places the caret afterwards.
            if (sender is TextBox Box) Dispatcher.BeginInvoke(new Action(Box.SelectAll), DispatcherPriority.Input);
        }

        private void Join_Click(object sender, RoutedEventArgs e)
        {
            if (NeedSelection()) AccountManager.Instance.JoinServer();
        }

        private void CloseAllRoblox_Click(object sender, RoutedEventArgs e) => CloseAllRoblox();

        /// <summary>Asks first. Also used by the tray icon's menu.</summary>
        internal static void CloseAllRoblox()
        {
            if (!Utilities.YesNoPrompt("Close all Roblox", "Close every Roblox window?", "Every Roblox client is closed, including ones still loading, and accounts waiting to launch are not started.", true, false)) return;

            AccountManager.Instance.CloseAllRoblox();
        }

        private async void Follow_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            FollowButton.IsEnabled = false;

            try { await AccountManager.Instance.FollowUser(); }
            finally { FollowButton.IsEnabled = true; }
        }

        private void SaveToAccount_Click(object sender, RoutedEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                List<Account> HasSaved = AccountManager.AccountsList.Where(account => account.Fields.ContainsKey("SavedPlaceId") || account.Fields.ContainsKey("SavedJobId")).ToList();

                if (HasSaved.Count > 0 && MessageBox.Show($"Are you sure you want to remove the saved place from {HasSaved.Count} account{(HasSaved.Count == 1 ? "" : "s")}?", MessageBox.DefaultCaption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    foreach (Account account in HasSaved)
                    {
                        account.RemoveField("SavedPlaceId");
                        account.RemoveField("SavedJobId");
                    }

                return;
            }

            if (!NeedSelection()) return;

            string PlaceId = AccountManager.CurrentPlaceId, JobId = AccountManager.CurrentJobId;

            foreach (Account account in Selected)
            {
                if (string.IsNullOrEmpty(PlaceId) && string.IsNullOrEmpty(JobId))
                {
                    account.RemoveField("SavedPlaceId");
                    account.RemoveField("SavedJobId");

                    continue;
                }

                string SavedPlace = PlaceId;

                if (JobId.Contains("privateServerLinkCode"))
                    SavedPlace = LaunchLink.FindGamesPlaceText(JobId, SlashAfter: true) ?? SavedPlace;

                account.SetField("SavedPlaceId", SavedPlace);
                account.SetField("SavedJobId", JobId);
            }
        }

        #endregion

        #region Selected accounts

        private void SetAlias_Click(object sender, RoutedEventArgs e)
        {
            foreach (Account account in Selected)
                account.Alias = AliasBox.Text;

            ShowSelection();
        }

        private void SetDescription_Click(object sender, RoutedEventArgs e)
        {
            foreach (Account account in Selected)
                account.Description = DescriptionBox.Text;
        }

        private void CopyLines(Func<Account, string> Line, bool Secret = false)
        {
            if (Selected.Count == 0) return;

            string Text = string.Join("\n", Selected.Select(Line));

            if (Secret) Ui.CopySecret(Text); else Ui.Copy(Text);
        }

        private void CopyUsername_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.Username);
        private void CopyPassword_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.Password, Secret: true);
        private void CopyCombo_Click(object sender, RoutedEventArgs e) => CopyLines(account => $"{account.Username}:{account.Password}", Secret: true);
        private void CopyProfile_Click(object sender, RoutedEventArgs e) => CopyLines(account => $"https://www.roblox.com/users/{account.UserID}/profile");
        private void CopyUserId_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.UserID.ToString());
        private void CopySecurityToken_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.SecurityToken, Secret: true);
        private void CopyGroup_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.Group);

        private void MoveToGroup_Click(object sender, RoutedEventArgs e)
        {
            if (Selected.Count == 0) return;

            string GroupName = InputDialog.Ask("Group name", "Move Account to Group", Selected[0].Group);

            if (GroupName == null) return; // cancelled
            if (string.IsNullOrWhiteSpace(GroupName)) GroupName = "Default";

            foreach (Account account in Selected)
                account.Group = GroupName.Trim();

            if (ShowingHidden) HiddenAccounts.KeepHidden(Selected); // leaving a hidden group for one that is not must not put them on the main list

            AccountManager.RaiseAccountsChanged();
            AccountManager.SaveAccounts();
        }

        private void ToggleGroups_Click(object sender, RoutedEventArgs e)
        {
            ShowGroups = !ShowGroups;

            AccountManager.General.Set("ShowGroups", ShowGroups ? "true" : "false");
            AccountManager.SaveSettings();

            ApplyGrouping();
            ApplyViewSettings();
            DeselectUnseen(); // groups that were collapsed before are collapsed again
        }

        private void GroupsHelp_Click(object sender, RoutedEventArgs e) =>
            MessageBox.Show("Groups can be sorted by naming them a number then whatever you want.\nFor example: You can put Group Apple on top by naming it '001 Apple' or '1Apple'.\nThe numbers will be hidden from the name but will be correctly sorted depending on the number.\nAccounts can also be dragged into groups.\n\nClick a group's name in the list to collapse it to just its name. It stays collapsed, also after a restart, until you click it again.\n\nRight-click a group's name and choose Hide Group to move the whole group to the Hidden tab, for when you share your screen. Unhide it from there the same way.", "Groups", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void About_Click(object sender, RoutedEventArgs e) =>
            MessageBox.Show("Flam's Account Manager, based on Roblox Account Manager by ic3w0lf, under the GNU GPLv3 license.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void CheckHealth_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            AccountHealthDialog.Open(Selected.ToList(), Window.GetWindow(this));
        }

        private async void ShowRobloxWindow_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            // With several selected, each is brought forward in list order, so the last one ends up on top.
            List<Account> Showing = Selected.ToList();
            List<string> NotRunning = new List<string>();

            foreach (Account Owner in Showing)
            {
                IntPtr Window = await Task.Run(() => WindowNames.FindWindow(Owner, Candidate => PerformanceManager.IsWindowOfOtherAccount(Candidate, Owner.UserID)));

                if (!WindowNames.BringToFront(Window)) NotRunning.Add(PerformanceActions.DisplayName(Owner));
            }

            if (NotRunning.Count > 0)
                MessageBox.Show(NotRunning.Count == Showing.Count && Showing.Count == 1
                    ? $"{NotRunning[0]} has no Roblox window open."
                    : $"No Roblox window is open for {string.Join(", ", NotRunning.Take(6))}{(NotRunning.Count > 6 ? $" and {NotRunning.Count - 6} more" : "")}.",
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenBrowser_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            foreach (Account account in Selected)
                new AccountBrowser(account);
        }

        private void OpenBrowserUrl_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            if (Uri.TryCreate(InputDialog.Ask("URL", "Open Browser"), UriKind.Absolute, out Uri Link))
                foreach (Account account in Selected)
                    new AccountBrowser(account, Link.ToString(), string.Empty);
        }

        private void OpenBrowserUrlScript_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            if (!Utilities.YesNoPrompt("Warning", "Your accounts may be at risk using this feature", "Do not paste in javascript unless you know what it does, your account's cookies can easily be logged through javascript.\n\nPress Yes to continue", true)) return;

            if (!Uri.TryCreate(InputDialog.Ask("URL", "Open Browser"), UriKind.Absolute, out Uri Link)) return;

            string Script = InputDialog.Ask("JavaScript", "Open Browser", Kind: InputKind.Block);

            if (Script == null) return;

            foreach (Account account in Selected)
                new AccountBrowser(account, Link.ToString(), Script);
        }

        private void OpenBrowserJoinGroup_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            if (Uri.TryCreate(InputDialog.Ask("Group link", "Join Group"), UriKind.Absolute, out Uri Link))
                foreach (Account account in Selected)
                    new AccountBrowser(account, Link.ToString(), PostNavigation: Browser => Browser.WaitAndClick("#group-join-button", 12000));
        }

        private void Utilities_Click(object sender, RoutedEventArgs e)
        {
            if (AccountManager.SelectedAccount == null)
            {
                MessageBox.Show("Select a single account first.", "Account Utilities", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            AccountUtilitiesDialog.ShowFor(Window.GetWindow(this));
        }

        private async void QuickLogIn_Click(object sender, RoutedEventArgs e)
        {
            // A code signs one device in to one account, so it is never guessed which of several selected accounts was meant.
            if (Selected.Count != 1)
            {
                MessageBox.Show(Selected.Count == 0 ? "Select the account to log in with first." : "Quick Log In works with one account at a time. Select only the account the code is for.",
                    "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Account Target = Selected[0];

            if (!Utilities.YesNoPrompt("Quick Log In", "Only enter codes that you requested\nNever enter another user's code", "Do you understand?", SaveIfNo: false))
                return;

            // The code is asked for once: a 6-character code on the clipboard is filled in, to check and accept.
            string Copied = Ui.ClipboardText()?.Trim();
            string Code = InputDialog.Ask($"The Quick Log In code for {DisplayName(Target)}", "Quick Log In", Copied != null && Copied.Length == 6 ? Copied : "")?.Trim();

            if (string.IsNullOrEmpty(Code)) return;

            if (Code.Length != 6) { MessageBox.Show("Quick Log In codes are 6 characters long.", "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }

            string Problem;

            try { Problem = await Target.QuickLogIn(Code); }
            catch (Exception x)
            {
                Program.Logger.Error($"Quick Log In failed: {x.Message}");

                Problem = $"Quick Log In failed.\n\n{x.Message}";
            }

            if (Problem == null)
                MessageBox.Show($"The device is now logged in as {DisplayName(Target)}.", "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else if (Problem.Length > 0) // empty: the device was declined, which needs no message
                MessageBox.Show(Problem, "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void DumpDetails_Click(object sender, RoutedEventArgs e) => AccountManager.DumpDetails(Selected);

        private void ViewFields_Click(object sender, RoutedEventArgs e)
        {
            if (AccountManager.SelectedAccount != null) AccountFieldsDialog.ShowFor(AccountManager.SelectedAccount, Window.GetWindow(this));
        }

        private async void CopyAuthTicket_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Targets = Selected.ToList();

            if (Targets.Count == 0) return;

            // Fetching a ticket is a web request per account.
            List<string> Tickets = await Task.Run(() => Targets.Select(account => account.GetAuthTicket(out string Ticket) ? (Targets.Count == 1 ? Ticket : $"{account.Username}:{Ticket}") : null).Where(Line => Line != null).ToList());

            if (Tickets.Count > 0) Ui.CopySecret(string.Join("\n", Tickets));
        }

        private void PerformanceOpen_Click(object sender, RoutedEventArgs e) => MainWindow.Instance.Navigate(AppPage.Performance);

        private void AddToControl_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            if (NexusServer.AddAndStart(Selected.ToList()) < 0) return;

            MainWindow.Instance.Navigate(AppPage.Control);
        }

        #endregion

        /// <summary>
        /// Orders the list: by group when groups are shown, then by the clicked column if any, then by the saved order.
        /// </summary>
        private sealed class AccountOrder : IComparer
        {
            private readonly Dictionary<Account, int> Position = new Dictionary<Account, int>();

            public bool GroupFirst, Descending;
            public string Column;

            public void Rebuild(List<Account> Source)
            {
                Position.Clear();

                Account[] Snapshot = Source.ToArray();

                for (int i = 0; i < Snapshot.Length; i++)
                    if (Snapshot[i] != null) Position[Snapshot[i]] = i;
            }

            private int PositionOf(Account Row) => Row != null && Position.TryGetValue(Row, out int Index) ? Index : int.MaxValue;

            public int ByPosition(Account Left, Account Right) => PositionOf(Left).CompareTo(PositionOf(Right));

            public int Compare(object X, object Y)
            {
                Account Left = X as Account, Right = Y as Account;

                if (Left == null || Right == null) return Left == Right ? 0 : Left == null ? -1 : 1;

                int Result;

                if (GroupFirst && (Result = AccountGroups.Compare(Left.Group, Right.Group)) != 0) return Result;

                if (Column != null)
                {
                    switch (Column)
                    {
                        case "Alias": Result = string.Compare(Left.Alias, Right.Alias, StringComparison.CurrentCultureIgnoreCase); break;
                        case "Description": Result = string.Compare(Left.Description, Right.Description, StringComparison.CurrentCultureIgnoreCase); break;
                        case "LastUse": Result = Left.LastUse.CompareTo(Right.LastUse); break;
                        default: Result = string.Compare(Left.Username, Right.Username, StringComparison.CurrentCultureIgnoreCase); break;
                    }

                    if (Result != 0) return Descending ? -Result : Result;
                }

                return ByPosition(Left, Right);
            }
        }
    }
}
