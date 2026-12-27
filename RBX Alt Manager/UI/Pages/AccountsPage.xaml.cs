using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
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
        private bool ShowingHidden; // the Hidden tab is open: the accounts that were hidden (see HiddenAccounts). For the other tabs see ShowingTab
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

            SettingsGroup General = AccountManager.General;

            ShowGroups = !General.Has("ShowGroups") || General.Get<bool>("ShowGroups");
            ShowCards = !General.Has(LayoutSetting) || General.Get(LayoutSetting) != "Table";

            HideUsernamesBox.IsChecked = AccountManager.State.HideUsernames;
            ApplyHideUsernames();

            PresenceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(5) };
            PresenceTimer.Tick += async (s, e) => await AskPresence();

            // Presence is only fetched for the rows on screen, a moment after scrolling stops.
            PresenceSettle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3.5) };
            PresenceSettle.Tick += async (s, e) => { PresenceSettle.Stop(); await AskPresence(); };

            AutoScrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
            AutoScrollTimer.Tick += AutoScroll_Tick;

            (ShowCards ? CardsButton : TableButton).IsChecked = true;

            if (ShowCards) ApplyLayout(); // the page is written as the table

            RebuildView();
            InitializeLaunchCard();
            InitializeWelcome();
            ShowTabs();

            Undo.Fits = Gone => Gone.All(Row => HiddenAccounts.IsHidden(Row) == ShowingHidden); // the Hidden tab and the others never let on what was on one another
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
            AccountTabs.Changed += ShowTabs;
            WelcomeLoaded();

            ShowTabs();
            CatchUp();
            ShowRecentGames();
            ShowRecentFollows();
            LaunchCardLoaded();

            PresenceTimer.Start();

            PresenceSettle.Interval = TimeSpan.FromSeconds(1.5);
            PresenceSettle.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            AccountManager.AccountsChanged -= QueueRefresh;
            AccountManager.RecentGamesChanged -= QueueRecentGames;
            AccountGroups.Changed -= GroupCollapseChanged;
            AccountTabs.Changed -= ShowTabs;
            EndTabDrag();

            LaunchCardUnloaded();
            WelcomeUnloaded();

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

                CatchUp();
            });
        }

        private void CatchUp()
        {
            if (!ReferenceEquals(AccountManager.ListedAccounts, ViewSource))
                RebuildView();
            else
                try
                {
                    Order.Rebuild(ViewSource);

                    if (!ShowMatching()) View.Refresh(); // sorted again (a replacement already was)
                }
                catch (Exception x) when (x is InvalidOperationException || x is ArgumentException) { QueueRefresh(); } // the list changed on another thread mid-read; go again

            DeselectUnseen(); // an account may have been moved into a collapsed group, or to the other tab
            if (AccountsView.SelectedItems.Count != AccountManager.PickedAccounts.Count) AccountsView_SelectionChanged(AccountsView, null); // removed and put back while this page was not looking: still selected here
            UpdateGroupFilter();
            UpdateSummary();
            Undo.Refresh(); // the group of a removed account may have been hidden since
        }

        private void RebuildView()
        {
            ViewSource = AccountManager.ListedAccounts;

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

            List<Account> Wanted = new List<Account>();

            foreach (Account Row in ViewSource.ToArray()) // a copy: the manager may change the list on another thread
                if (OnThisTab(Row) && (Group == null || GroupOf(Row) == Group) && (Search.Length == 0 || Matches(Row, Search)))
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
                    SetSelectedItems(AccountsView, View.Cast<Account>().Where(new HashSet<Account>(Kept).Contains));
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
            else if (ReferenceEquals(AccountManager.PickedAccount, Target)) AccountManager.Instance.JoinServer();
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

        // The tabs themselves are in AccountsPage.Tabs.cs.

        // The group whose header was clicked, or null when the click was on an account or on nothing.
        private static AccountGroup GroupHeaderAt(object Source)
        {
            DependencyObject Current = Source as DependencyObject;

            while (Current != null && !(Current is ListViewItem) && !(Current is GroupItem))
                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);

            return ((Current as GroupItem)?.DataContext as CollectionViewGroup)?.Name as AccountGroup;
        }

        private void HideAccount_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Targets = Selected.ToList();

            if (Targets.Count == 0) return;

            if (ShowingHidden) HiddenAccounts.Unhide(Targets);
            else HiddenAccounts.Hide(Targets);
        }

        #endregion

        #region List and group menus

        private void ListMenu_Click(object sender, RoutedEventArgs e)
        {
            ContextMenu Menu = ListMenu();

            Menu.PlacementTarget = ListMenuButton;
            Menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            Menu.IsOpen = true;
        }

        private ContextMenu ListMenu()
        {
            ContextMenu Menu = new ContextMenu();

            AddItem(Menu, "Sort Alphabetically...", SortAlphabetically);
            Menu.Items.Add(new Separator());
            if (Selected.Count > 0) AddGroupActions(Menu, Selected.Select(GroupOf).Distinct().ToArray()); // a heading can't be reached with the keyboard, and there is none with groups off
            AddGroupItems(Menu);

            return Menu;
        }

        /// <summary>The menu of a group's heading. The accounts under it have the list's own menu.</summary>
        private ContextMenu GroupMenu(AccountGroup Group)
        {
            ContextMenu Menu = new ContextMenu { PlacementTarget = AccountsView };

            AddGroupActions(Menu, Group.Name);
            Menu.Items.Add(new Separator());
            AddGroupItems(Menu);

            return Menu;
        }

        private void AddGroupActions(ContextMenu Menu, params string[] Names)
        {
            // An underscore in a menu header marks an access key, so one in a group's name is doubled to show as itself.
            string Which = Names.Length > 1 ? $"the {Names.Length} Groups of the Selected Accounts" : $"Group \"{GroupTitleConverter.Title(Names[0]).Replace("_", "__")}\"";

            AddItem(Menu, $"{(ShowingHidden ? "Unhide" : "Hide")} {Which}", () =>
            {
                if (ShowingHidden) HiddenAccounts.UnhideGroups(Names);
                else HiddenAccounts.HideGroups(Names);
            }).ToolTip = ShowingHidden ? "Puts every account of the group back on the main list" : "Moves the whole group to the Hidden tab, with any account added to it later";

            if (Names.Length == 1) AddItem(Menu, $"Rename {Which}...", () => RenameGroup(Names[0]));

            FillMoveToTab(AddItem(Menu, $"Move {Which} to Tab", null), MovedWith(Names));
        }

        private void RenameGroup(string Old)
        {
            string Now = Old.Length == 0 ? "Default" : Old; // what accounts without a group are listed under
            string New = InputDialog.Ask("New name of the group", "Rename Group", Now, AcceptLabel: "Rename")?.Trim();

            if (string.IsNullOrEmpty(New) || New == Now) return;

            string There = AccountGroups.Find(New, new[] { Old }); // by what it is called: "farm" and "001 Farm" are the group Farm too

            if (There == null && AccountGroups.IsDefault(New) && !AccountGroups.IsDefault(Old)) There = New = "Default"; // always there, also without an account in it

            if (There != null)
            {
                string Title = GroupTitleConverter.Title(There);

                if (MessageBox.Show($"There already is a group \"{Title}\". Move every account of \"{Now}\" into it?" +
                    (HiddenAccounts.IsGroupHidden(There) && !HiddenAccounts.IsGroupHidden(Old) ? "\n\nThat group is hidden, so they move to the Hidden tab."
                        : !ShowingHidden && AccountTabs.Of(There) != AccountTabs.Of(Old) ? $"\n\nThat group is on the tab \"{AccountTabs.TitleOf(AccountTabs.Of(There))}\", so they move there." : ""),
                    "Rename Group", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

                AccountGroups.Merge(Old, There);
                return;
            }

            if (GroupShown == Old) GroupShown = New; // the filter stays on it

            AccountGroups.Rename(Old, New);
        }

        private void AddGroupItems(ContextMenu Menu)
        {
            MenuItem Shown = AddItem(Menu, "Show Groups", ToggleGroups);

            Shown.IsCheckable = true;
            Shown.IsChecked = ShowGroups;

            AddItem(Menu, "Collapse All Groups", () => SetAllGroupsCollapsed(true)).IsEnabled = ShowGroups;
            AddItem(Menu, "Expand All Groups", () => SetAllGroupsCollapsed(false)).IsEnabled = ShowGroups;
            AddItem(Menu, "How groups work", GroupsHelp);
        }

        private static MenuItem AddItem(ContextMenu Menu, string Header, Action Run)
        {
            MenuItem Item = new MenuItem { Header = Header };

            if (Run != null) Item.Click += (s, e) => Run();
            Menu.Items.Add(Item);

            return Item;
        }

        #endregion

        #region Group filter

        /// <summary>An entry in the group filter. Name is the group as stored on the accounts; null stands for "All groups".</summary>
        private sealed record GroupChoice(string Name, string Title);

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
                    GroupFilter.Items.Add(new GroupChoice(null, "All groups"));

                    foreach (string Name in Names)
                        GroupFilter.Items.Add(new GroupChoice(Name, GroupTitleConverter.Title(Name)));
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

            List<Account> Seen = AccountsView.SelectedItems.OfType<Account>().Where(Row => OnThisTab(Row) && !(ShowGroups && AccountGroups.For(Row.Group).IsCollapsed)).ToList();

            if (Seen.Count == AccountsView.SelectedItems.Count) return;

            DeselectingUnseen = true; // one selection update for all of them instead of one each

            try { SetSelectedItems(AccountsView, Seen); }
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
            ExportButton.IsEnabled = AccountManager.ListedAccounts.Count > 0; // Export saves every account, hidden ones too

            SignInBanner.Visibility = Waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
            SignInBannerText.Text = Waiting == 1 ? "1 account is not signed in yet." : $"{Waiting} accounts are not signed in yet.";

            EmptyState.Visibility = Shown == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = Total > 0 ? "No matching accounts" : ShowingHidden ? "Nothing is hidden" : ShowingTab != null ? "This tab is empty" : ViewSource.Count == 0 ? "No accounts yet" : "No accounts here";
            EmptyHint.Text = Total > 0 ? (GroupShown != null && SearchBox.Text.Trim().Length == 0 ? "This group is empty." : "Nothing matches the search.")
                : ShowingHidden ? "Right-click an account or a group's name and choose Hide to keep it off the main list."
                : ShowingTab != null ? "On another tab, right-click an account or a group's name and choose Move to Tab."
                : "Add one with the button above, or drop a cookie here.";

            ShowWelcome();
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

        private List<Account> Selected => AccountManager.PickedAccounts;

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

            AccountManager.PickedAccounts = Chosen;
            AccountManager.PickedAccount = Chosen.Count == 1 ? Chosen[0] : null;

            ShowSelection();
            UpdateSummary();

            if (Chosen.Count == 0) AliasBox.Text = DescriptionBox.Text = string.Empty; // nothing of an account that was just hidden stays on screen
            else if (AccountManager.PickedAccount is Account Only)
            {
                AliasBox.Text = Only.Alias;
                DescriptionBox.Text = Only.Description;

                string Place = Only.GetField("SavedPlaceId"), Job = Only.GetField("SavedJobId");
                bool Elsewhere = Place.Length > 0 && Place != AccountManager.State.PlaceId; // the server in the box belongs to the place that was there

                if (Place.Length > 0) AccountManager.State.PlaceId = Place;
                if (Job.Length > 0 || Elsewhere) AccountManager.State.JobId = Job;
            }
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
            if (ShowGroups && GroupHeaderAt(e.OriginalSource) is AccountGroup Group)
            {
                e.Handled = true; // the list's own menu stays closed

                GroupMenu(Group).IsOpen = true;
                return;
            }

            HideAccountItem.Header = (ShowingHidden ? "Unhide " : "Hide ") + (Selected.Count > 1 ? $"{Selected.Count} Accounts" : "Account");
            HideAccountItem.IsEnabled = Selected.Count > 0;
            HideAccountItem.ToolTip = ShowingHidden ? "Puts the selected accounts back on the main list" : "Moves the selected accounts to the Hidden tab, off this list";

            FillRejoinItems();
            FillMoveToTab(MoveToTabItem, Selected.ToList());

            // Read each time: the page is kept between visits, so what was turned on in Settings shows without a restart
            Visibility Developer = AccountManager.Developer.Get<bool>("DevMode") ? Visibility.Visible : Visibility.Collapsed;

            DeveloperMenu.Visibility = BrowserUrlItem.Visibility = BrowserScriptItem.Visibility = Developer;
            AddToControlItem.Visibility = AccountManager.General.Get<bool>(AccountManager.ShowAccountControlKey) || HiveServer.Running ? Visibility.Visible : Visibility.Collapsed;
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

        private async Task AskPresence()
        {
            if (!AccountManager.General.Get<bool>("ShowPresence")) return;

            long[] Visible = Ui.Descendants<ListViewItem>(AccountsView).Where(Row => Row.IsVisible).Select(Row => Row.DataContext).OfType<Account>().Select(Row => Row.RobloxId).Where(Id => Id > 0).Distinct().Take(100).ToArray();

            if (Visible.Length == 0) return;

            try { await Whereabouts.Refresh(Visible); }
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

        [DllImport("user32.dll", ExactSpelling = true)]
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

        private void Accounts_DraggedOver(object sender, DragEventArgs e)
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

        private void Accounts_DraggedAway(object sender, DragEventArgs e)
        {
            // Raised too when the pointer only passes from one row to the next; the marker goes only once it has left the list.
            if (!new Rect(AccountsView.RenderSize).Contains(e.GetPosition(AccountsView))) ShowDropMarker(null);
        }

        private void Accounts_Dropped(object sender, DragEventArgs e)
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

            if ((e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) is string Dropped)
                _ = Task.Run(() =>
                {
                    try { AccountManager.ImportCookies(Dropped); }
                    catch (Exception x) { Program.Logger.Error($"The dropped text could not be imported: {x.GetType().Name}"); } // it may be full of cookies
                });
        }

        #endregion

        #region Adding and removing

        private async void Add_Click(object sender, RoutedEventArgs e)
        {
            AddButton.IsEnabled = false; // AddAccount (the shortcut) looks at this too

            try { await new BrowserWindow().Login(); }
            catch (Exception x)
            {
                Program.Logger.Error($"The login browser could not be opened: {x.Message}");
                MessageBox.Show($"The login browser could not be opened.\n\n{x.Message}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { AddButton.IsEnabled = true; }
        }

        // Every account on this tab that is waiting for it. The other tab's are left alone: a sign-in window shows the account's name.
        private void SignInAll_Click(object sender, RoutedEventArgs e) => ReloginDialog.Open(AccountManager.ListedAccounts.Where(Account => OnThisTab(Account) && Account.NeedsLogin).ToList());

        private void AddMenu_Click(object sender, RoutedEventArgs e) => OpenAddMenu(AddMenuButton);

        private async void AddFromOriginal_Click(object sender, RoutedEventArgs e) => await LegacyImport.Run();

        private void OpenAddMenu(Button Under)
        {
            ContextMenu Menu = AddMenuButton.ContextMenu;

            Menu.PlacementTarget = Under;
            Menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            Menu.IsOpen = true;
        }

        private async void Transfer_Click(object sender, RoutedEventArgs e) => await LegacyImport.Run();

        private async void AddUserPass_Click(object sender, RoutedEventArgs e)
        {
            string Pasted = InputDialog.Ask("Paste one account per line, as username:password. Each is signed in to in a browser window of its own.", "Import by User:Pass", Kind: InputKind.Block, AcceptLabel: "Log in");
            List<(string Username, string Password)> Combos = string.IsNullOrWhiteSpace(Pasted) ? null : LoginCombo.ParseList(Pasted);

            if (Combos == null || Combos.Count == 0) return;

            try
            {
                if (!BrowserWindow.IsRuntimeAvailable(out _))
                {
                    await new BrowserWindow().Open(); // says what is missing, once instead of for every account
                    return;
                }

                System.Numerics.Vector2 Size = new System.Numerics.Vector2(455, 485);
                int Next = 0;

                BrowserWindow.Arrange(Size);

                async Task SignIn()
                {
                    while (Next < Combos.Count)
                    {
                        int Index = Next++;

                        try { await new BrowserWindow { Tile = (Index, Size) }.LoginAndWait(Combos[Index].Username, Combos[Index].Password); }
                        catch (Exception x) { Program.Logger.Error($"Account {Index + 1} of {Combos.Count} could not be signed in to: {x.GetType().Name}"); } // neither its name nor a message that may hold the password
                    }
                }

                await Task.WhenAll(SignIn(), SignIn()); // two windows at a time: a challenge can only be answered in one
            }
            catch (Exception x) { Program.Logger.Error($"The accounts could not be signed in to: {x.GetType().Name}"); }
        }

        private async void AddCookies_Click(object sender, RoutedEventArgs e)
        {
            string Pasted = InputDialog.Ask("Paste one .ROBLOSECURITY cookie per line.", "Import Cookies", Kind: InputKind.Block, AcceptLabel: "Import");

            if (string.IsNullOrWhiteSpace(Pasted)) return;

            string[] Cookies = Pasted.Split('\n').Select(Line => Line.Trim()).Where(Line => Line.Length > 0).ToArray();
            int Added = await Task.Run(() => Cookies.Count(Cookie => AccountManager.AddByCookie(Cookie) != null)); // each one is a web request

            MessageBox.Show(Added == Cookies.Length ? $"Added {Added} account{(Added == 1 ? "" : "s")}." : $"Added {Added} of {Cookies.Length}. Roblox did not accept the rest (expired or incomplete cookies), or could not be reached. Keep them if you are not sure.",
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
                int Added = AccountManager.ImportExportedAccounts(Dialog.FileName, out int Updated, out List<string> Shortened, out int Skipped);
                string Note = Account.ShortenedNote(Shortened);

                MessageBox.Show((Added == 0 && Updated == 0 && Skipped == 0
                        ? "Every account in the file is already here, with nothing missing."
                        : $"Added {Added} account{(Added == 1 ? "" : "s")} and updated {Updated}." + (Note.Length > 0 ? $"\n\n{Note}" : ""))
                        + (Skipped > 0 ? $"\n\n{Skipped} {(Skipped == 1 ? "entry" : "entries")} in the file could not be read, because {(Skipped == 1 ? "it does" : "they do")} not say which account it is. Keep the file." : ""),
                    Caption, MessageBoxButtons.OK, Skipped > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            catch (Exception x) when (x is System.IO.InvalidDataException || x is System.IO.IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not import accounts: {x.Message}"); // never what was in the file

                MessageBox.Show($"The file could not be imported.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>Opens browser windows that belong to no account yet; whoever signs in there is added. With Shift held it asks for several, an address and a script.</summary>
        private void AddCustom_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Launch Browser";

            int Amount = 1;
            string Address = "https://roblox.com/", Script = null;

            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                if (!int.TryParse(InputDialog.Ask("Amount (limited to 15)", Caption, "1"), out Amount)) return;

                Amount = Math.Clamp(Amount, 1, 15);
                Address = AskAddress("Address to open", Caption, Address);

                if (Address == null) return;

                Script = InputDialog.Ask("Script to run on the page (optional)", Caption, Kind: InputKind.Block);
            }

            if (!BrowserWindow.IsRuntimeAvailable(out _)) Amount = 1; // it says so and offers the download: once is enough

            System.Numerics.Vector2 Size = new System.Numerics.Vector2(550, 440);

            BrowserWindow.Arrange(Size);

            for (int Index = 0; Index < Amount; Index++) _ = Open(Index);

            async Task Open(int Index)
            {
                try { await new BrowserWindow { Tile = (Index, Size) }.Open(Address, Script: string.IsNullOrWhiteSpace(Script) ? null : Script, Then: Browser => Browser.SignIn()); }
                catch (Exception x) { Program.Logger.Error($"A browser window could not be opened: {x.Message}"); }
            }
        }

        /// <summary>Asks for a web address. Null when it was cancelled or is none.</summary>
        private static string AskAddress(string Prompt, string Caption, string Initial = "")
        {
            string Typed = InputDialog.Ask(Prompt, Caption, Initial)?.Trim();

            if (string.IsNullOrEmpty(Typed)) return null;
            if (!Typed.Contains("://")) Typed = "https://" + Typed;
            if (Uri.TryCreate(Typed, UriKind.Absolute, out Uri Address) && (Address.Scheme == Uri.UriSchemeHttps || Address.Scheme == Uri.UriSchemeHttp)) return Typed;

            MessageBox.Show("This is not a web address.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

            return null;
        }

        private void Remove_Click(object sender, RoutedEventArgs e) // e is null from the Delete key
        {
            List<Account> Removing = Selected.ToList(); // what is selected may change while the question is open

            if (Removing.Count == 0) return;

            string What = Removing.Count == 1 ? DisplayName(Removing[0]) : $"{Removing.Count} accounts";

            if (MessageBox.Show($"Are you sure you want to remove {What}?", Removing.Count == 1 ? "Remove Account" : "Remove Accounts", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                AccountManager.RemoveAccounts(Removing);
        }

        // Every account in the list, the Hidden tab's included: the file is a copy of the whole list, not of what is on screen.
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Export Accounts";

            if (AccountManager.ListedAccounts.Count == 0)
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

        private static void SortAlphabetically()
        {
            if (MessageBox.Show("Sort every account by name? This replaces the order you arranged them in.", MessageBox.DefaultCaption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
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

        private void ShowRecentFollows()
        {
            string Typed = AccountManager.State.FollowUser; // replacing the list must not wipe what is in the box

            FollowBox.ItemsSource = AccountManager.State.RecentFollows.ToList(); // a new list each time, so its names are drawn anew: "Hide usernames" may have changed

            KeepFollowText(Typed);
        }

        // Nothing stays picked: after typing over a picked name, picking that same name again would otherwise change nothing
        private void FollowBox_DropDownOpened(object sender, EventArgs e) => ShowRecentFollows();

        // The wheel scrolls the page: a closed list would replace the typed name with the next one in it
        private void FollowBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (FollowBox.IsDropDownOpen) return;

            e.Handled = true;
            (FollowBox.Parent as UIElement)?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = FollowBox });
        }

        private void KeepFollowText(string Typed)
        {
            FollowBox.SelectedIndex = -1;

            AccountManager.State.FollowUser = Typed;
            FollowBox.Text = Typed;
        }

        // Later: the click that gave the box the focus is still being handled, and would put the caret where it was
        private void SelectAllOnFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox Box) Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(Box.SelectAll));
        }

        private void Join_Click(object sender, RoutedEventArgs e)
        {
            if (NeedSelection()) AccountManager.Instance.JoinServer();
        }

        private void CloseAllRoblox_Click(object sender, RoutedEventArgs e) => CloseAllRoblox();

        /// <summary>Asks first. Also used by the tray icon's menu.</summary>
        internal static void CloseAllRoblox()
        {
            if (!Questions.Ask("Close all Roblox", "Close every Roblox window?", "Every Roblox client is closed, including ones still loading, and accounts waiting to launch are not started.", true, false)) return;

            AccountManager.Instance.CloseAllRoblox();
        }

        private async void Follow_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            FollowButton.IsEnabled = false;

            try { await AccountManager.Instance.FollowUser(); }
            finally { FollowButton.IsEnabled = true; }
        }

        /// <summary>Remembers what the launch panel holds as the selected accounts' own place. With Shift held it forgets every account's.</summary>
        private void SaveToAccount_Click(object sender, RoutedEventArgs e)
        {
            const string PlaceField = "SavedPlaceId", JobField = "SavedJobId", Caption = "Save to Account";

            static void Forget(Account Each)
            {
                Each.RemoveField(PlaceField);
                Each.RemoveField(JobField);
            }

            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                List<Account> Saved = AccountManager.AccountsSnapshot().Where(Each => Each.SavedValues.ContainsKey(PlaceField) || Each.SavedValues.ContainsKey(JobField)).ToList();

                if (MessageBox.Show($"Forget the saved game and server of every account? {Saved.Count} account{(Saved.Count == 1 ? " has" : "s have")} one.", Caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    Saved.ForEach(Forget);

                return;
            }

            if (!NeedSelection()) return;

            string Place = AccountManager.State.PlaceId, Job = AccountManager.State.JobId;

            if (Job.Contains("privateServerLinkCode")) Place = LaunchLink.FindGamesPlaceText(Job, SlashAfter: true) ?? Place; // the link only works with its own game
            else if (AccountManager.State.TryGetPlace(out long Id) && Id > 0)
            {
                // The box can hold a link or a game's name, which only means something as long as the game is in the list
                if (Job.Length == 0) Job = Place.Contains("privateServerLinkCode") ? Place : LaunchLink.LooksLikeLink(Place) ? LaunchLink.Parse(Place)?.JobText ?? Job : Job;

                Place = Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            foreach (Account Each in Selected)
                if (string.IsNullOrEmpty(Place) && string.IsNullOrEmpty(Job)) Forget(Each);
                else
                {
                    Each.SetField(PlaceField, Place);
                    Each.SetField(JobField, Job);
                }
        }

        #endregion

        #region Selected accounts

        private void SetAlias_Click(object sender, RoutedEventArgs e)
        {
            if (!Fits(AliasBox, "alias", Account.MaxAliasLength)) return;

            foreach (Account Each in Selected) Each.Alias = AliasBox.Text;

            ShowSelection(); // the title can show it
        }

        private void SetDescription_Click(object sender, RoutedEventArgs e)
        {
            if (!Fits(DescriptionBox, "description", Account.MaxDescriptionLength)) return;

            foreach (Account Each in Selected) Each.Description = DescriptionBox.Text;
        }

        private static bool Fits(TextBox Box, string What, int Longest)
        {
            if (Box.Text.Length <= Longest) return true;

            MessageBox.Show($"The {What} was not saved: it has {Box.Text.Length} characters, and at most {Longest} fit.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);

            return false;
        }

        private void CopyLines(Func<Account, string> Line, bool Secret = false)
        {
            if (Selected.Count == 0) return;

            string Text = string.Join("\n", Selected.Select(Line));

            if (Secret) Ui.CopySecret(Text); else Ui.Copy(Text);
        }

        private void CopyUsername_Click(object sender, RoutedEventArgs e) => CopyLines(Each => Each.Username);
        private void CopyUserId_Click(object sender, RoutedEventArgs e) => CopyLines(Each => Each.RobloxId.ToString());
        private void CopyProfile_Click(object sender, RoutedEventArgs e) => CopyLines(Each => $"https://www.roblox.com/users/{Each.RobloxId}/profile");

        // Secret: these can sign in to the account, so Windows must not keep them in its clipboard history
        private void CopyPassword_Click(object sender, RoutedEventArgs e) => CopyLines(Each => Each.Password, Secret: true);
        private void CopyCombo_Click(object sender, RoutedEventArgs e) => CopyLines(Each => $"{Each.Username}:{Each.Password}", Secret: true);
        private void CopySecurityToken_Click(object sender, RoutedEventArgs e) => CopyLines(Each => Each.SignInCookie, Secret: true);

        private void MoveToGroup_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            List<Account> Moving = Selected.ToList();
            string Name = InputDialog.Ask("Group name (empty for the default group)", "Move Account to Group", Moving[0].Group)?.Trim();

            if (Name == null) return;
            if (Name.Length == 0) Name = AccountGroups.Find("Default") ?? "Default";

            // Into the group there is by that name, also when it is typed with other capitals or a number in front
            string There = AccountGroups.Find(Name);

            if (There == null && AccountGroups.IsDefault(Name)) There = Name = "Default"; // always there, on the Accounts tab

            AccountTab Goes = AccountTabs.Of(There ?? Moving[0].Group);

            if (There != null && !ShowingHidden && Goes != ShowingTab && !HiddenAccounts.IsGroupHidden(There)
                && MessageBox.Show($"The group \"{GroupTitleConverter.Title(There)}\" is on the tab \"{AccountTabs.TitleOf(Goes)}\", so {(Moving.Count == 1 ? "the account moves" : "the accounts move")} there. Go on?",
                    "Move Account to Group", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            // All of that group was chosen, and its name typed another way (a number in front, to change the order): it is renamed
            if (There != null && There != Name && AccountGroups.Find(Name, new[] { There }) == null
                && !AccountManager.AccountsAndRemoved().Any(Row => Row != null && GroupOf(Row) == There && !Moving.Contains(Row)))
            {
                AccountGroups.Rename(There, Name);
                There = Name;
            }

            Name = There ?? Name;

            if (There == null) HiddenAccounts.ForgetGone(); // a new group does not start out hidden because an old one was

            foreach (Account Each in Moving) Each.Group = Name;

            if (There == null) AccountTabs.GroupMade(Name, Goes);
            if (ShowingHidden) HiddenAccounts.KeepHidden(Moving); // they may have been hidden with the group they just left

            AccountManager.RaiseAccountsChanged();
            AccountManager.RequestSave();
        }

        private void ToggleGroups()
        {
            ShowGroups = !ShowGroups;

            AccountManager.General.Set("ShowGroups", ShowGroups ? "true" : "false");
            AccountManager.SaveSettings();

            ApplyGrouping();
            ApplyViewSettings();
            DeselectUnseen();
        }

        private static void GroupsHelp() => MessageBox.Show(
            "Order: groups are sorted by name. Put a number in front to choose the order yourself, such as \"001 Apple\" or \"1Apple\". The number is not shown.\n\n" +
            "Moving: drag accounts onto a group, or onto an account that is in it.\n\n" +
            "Renaming: right-click a group's name and choose Rename Group. Scripts and web links of your own that use the old name need the new one.\n\n" +
            "Collapsing: click a group's name to fold it up or open it. It stays that way after a restart.\n\n" +
            "Names: two groups can't have the same name, also on different tabs. Capitals and the number in front don't count.\n\n" +
            "Tabs: make one with the + above the list. Right-click accounts or a group's name and choose Move to Tab. A group is on one tab: accounts moved without the rest of theirs go into a group named after the tab.\n\n" +
            "Hiding: right-click a group's name and choose Hide Group to move all of it to the Hidden tab, for example before you share your screen. Unhide on that tab brings it back.",
            "Groups", MessageBoxButtons.OK, MessageBoxIcon.Information);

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
                IntPtr Window = await Task.Run(() => WindowNames.FindWindow(Owner, Candidate => PerformanceManager.IsWindowOfOtherAccount(Candidate, Owner.RobloxId)));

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

            foreach (Account Each in Selected.ToList()) _ = BrowserWindow.OpenAs(Each);
        }

        private void OpenBrowserUrl_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            List<Account> Opening = Selected.ToList();

            if (AskAddress("Address to open", "Open Browser") is string Address)
                foreach (Account Each in Opening) _ = BrowserWindow.OpenAs(Each, Address, string.Empty);
        }

        private void OpenBrowserUrlScript_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            // A saved "don't ask again" is filed under these texts
            if (!Questions.Ask("Warning", "Your accounts may be at risk using this feature", "Do not paste in javascript unless you know what it does, your account's cookies can easily be logged through javascript.\n\nPress Yes to continue", true)) return;

            List<Account> Opening = Selected.ToList();
            string Address = AskAddress("Address to open", "Open Browser");
            string Script = Address == null ? null : InputDialog.Ask("Script to run on the page", "Open Browser", Kind: InputKind.Block);

            if (Script == null) return;

            foreach (Account Each in Opening) _ = BrowserWindow.OpenAs(Each, Address, Script);
        }

        private void OpenBrowserJoinGroup_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            List<Account> Joining = Selected.ToList();

            if (AskAddress("Link of the group", "Join Group") is string Address)
                foreach (Account Each in Joining) _ = BrowserWindow.OpenAs(Each, Address, Then: Browser => Browser.WaitAndClick("#group-join-button", 12000));
        }

        private void Utilities_Click(object sender, RoutedEventArgs e) => AccountUtilitiesDialog.ShowFor(Window.GetWindow(this)); // asks for an account when there is none

        private async void QuickLogIn_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Quick Log In";

            if (Selected.Count != 1)
            {
                MessageBox.Show("Select the one account the other device should be signed in to.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Account Lending = Selected[0];

            if (!Questions.Ask(Caption, "Only enter codes that you requested\nNever enter another user's code", "Do you understand?", RememberNo: false)) return;

            string Copied = Ui.ClipboardText()?.Trim();
            string Code = InputDialog.Ask("The code the other device shows", Caption, Copied?.Length == 6 ? Copied : string.Empty)?.Trim();

            if (string.IsNullOrEmpty(Code)) return;

            string Problem;

            try { Problem = await Lending.ApproveDevice(Code); }
            catch (Exception x)
            {
                Program.Logger.Error($"Quick Log In failed: {x.Message}");
                Problem = x.Message;
            }

            if (Problem == null) MessageBox.Show($"The other device is logged in as {DisplayName(Lending)}.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
            else if (Problem.Length > 0) MessageBox.Show(Problem, Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void DumpDetails_Click(object sender, RoutedEventArgs e) => AccountManager.DumpDetails(Selected);

        private void ViewFields_Click(object sender, RoutedEventArgs e)
        {
            if (AccountManager.PickedAccount != null) AccountFieldsDialog.ShowFor(AccountManager.PickedAccount, Window.GetWindow(this));
        }

        private async void CopyAuthTicket_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Asking = Selected.ToList();

            if (Asking.Count == 0) return;

            string TicketOf(Account Each)
            {
                string Ticket = string.Empty; // stays empty when there is none

                try { Each.TryGetTicket(out Ticket, out _); }
                catch (Exception x) { Program.Logger.Error($"No launch ticket for {Each.Username}: {x.Message}"); }

                return Ticket;
            }

            string[] Given = await Task.Run(() => Asking.Select(Each => (Each.Username, Ticket: TicketOf(Each))).Where(Each => Each.Ticket.Length > 0)
                .Select(Each => Asking.Count == 1 ? Each.Ticket : $"{Each.Username}:{Each.Ticket}").ToArray());

            if (Given.Length > 0) Ui.CopySecret(string.Join("\n", Given)); // each signs in to its account

            if (Given.Length < Asking.Count)
                MessageBox.Show(Given.Length == 0 ? "Roblox gave no launch ticket, so nothing was copied. Check that the account is still signed in." : $"Copied {Given.Length} of {Asking.Count} launch tickets. Roblox gave none for the others: check that they are still signed in.",
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void AddToControl_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            if (HiveServer.AddAndStart(Selected.ToList()) < 0) return;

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
