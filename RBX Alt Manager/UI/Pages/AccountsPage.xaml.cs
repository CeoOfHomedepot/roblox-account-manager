using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The account list, the launch panel and everything that acts on the selected accounts.</summary>
    public partial class AccountsPage : UserControl
    {
        private const string DragFormat = "RAM.Accounts";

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
            PresenceTimer.Tick += async (s, e) => await UpdatePresence();

            // Presence is only fetched for the rows on screen, a moment after scrolling stops.
            PresenceSettle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3.5) };
            PresenceSettle.Tick += async (s, e) => { PresenceSettle.Stop(); await UpdatePresence(); };

            (ShowCards ? CardsButton : TableButton).IsChecked = true;

            if (ShowCards) ApplyLayout(); // the page is written as the table

            RebuildView();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // The page only listens to the manager while it is on screen; it catches up when it is shown again.
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AccountManager.AccountsChanged += QueueRefresh;
            AccountManager.RecentGamesChanged += QueueRecentGames;
            AccountGroups.Changed += GroupCollapseChanged;

            RefreshView();
            ShowRecentGames();

            PresenceTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, AccountManager.General.Get<int>("PresenceUpdateRate")));
            PresenceTimer.Start();

            PresenceSettle.Interval = TimeSpan.FromSeconds(1.5);
            PresenceSettle.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            AccountManager.AccountsChanged -= QueueRefresh;
            AccountManager.RecentGamesChanged -= QueueRecentGames;
            AccountGroups.Changed -= GroupCollapseChanged;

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
                    View.Refresh();
                }
                catch (InvalidOperationException) { QueueRefresh(); } // the list changed on another thread mid-read; go again

            DeselectUnseen(); // an account may have been moved into a collapsed group, or to the other tab
            UpdateGroupFilter();
            UpdateSummary();
        }

        private void RebuildView()
        {
            ViewSource = AccountManager.AccountsList;

            Order.Rebuild(ViewSource);

            View = new ListCollectionView(ViewSource);

            ApplyViewSettings();

            AccountsView.ItemsSource = View;

            UpdateGroupFilter();
            UpdateSummary();
        }

        private void ApplyViewSettings()
        {
            string Search = SearchBox.Text.Trim();

            using (View.DeferRefresh())
            {
                View.GroupDescriptions.Clear();

                if (ShowGroups) View.GroupDescriptions.Add(new AccountGroupDescription());

                Order.GroupFirst = ShowGroups;

                View.CustomSort = Order;

                string Group = GroupShown;
                bool Hidden = ShowingHidden;

                View.Filter = Row => HiddenAccounts.IsHidden((Account)Row) == Hidden && (Group == null || GroupOf((Account)Row) == Group) && (Search.Length == 0 || Matches((Account)Row, Search));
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
            List<Account> Kept = AccountsView.SelectedItems.OfType<Account>().ToList();

            DeselectingUnseen = true; // the same accounts are selected afterwards, so nothing needs telling in between

            try
            {
                AccountsView.ItemsSource = null; // the rows are built again from nothing, in the other layout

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
            if (!((sender as FrameworkElement)?.DataContext is Account Target)) return;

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

            try { Names = ViewSource.Where(OnThisTab).Select(GroupOf).Distinct().OrderBy(Name => Name, StringComparer.CurrentCulture).ToList(); } // same order as the list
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

        private void SetAllGroupsCollapsed(bool Collapse)
        {
            try { AccountGroups.SetCollapsed(ViewSource.Where(OnThisTab).Select(GroupOf).Distinct().ToList(), Collapse); }
            catch (InvalidOperationException) { } // the list changed on another thread mid-read
        }

        private void CollapseAllGroups_Click(object sender, RoutedEventArgs e) => SetAllGroupsCollapsed(true);
        private void ExpandAllGroups_Click(object sender, RoutedEventArgs e) => SetAllGroupsCollapsed(false);

        #endregion

        private static bool Matches(Account Row, string Search) =>
            Contains(Row.Username, Search) || Contains(Row.Alias, Search) || Contains(Row.Description, Search) || Contains(Row.Group, Search);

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

            foreach (GridViewColumn Each in Columns.Columns)
                if (Each.Header is GridViewColumnHeader Other && Other.Tag is string Name)
                {
                    string Title = ((string)Other.Content).TrimEnd(' ', '▲', '▼');

                    Other.Content = Name == Order.Column ? $"{Title} {(Order.Descending ? '▼' : '▲')}" : Title;
                }

            View.Refresh();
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
            ShowSelection();
        }

        private void ApplyHideUsernames()
        {
            bool Hide = AccountManager.State.HideUsernames, Present = Columns.Columns.Contains(UsernameColumn);

            if (Hide && Present) Columns.Columns.Remove(UsernameColumn);
            else if (!Hide && !Present) Columns.Columns.Insert(0, UsernameColumn);

            if (IsLoaded) FitColumns();
        }

        /// <summary>What to call an account on screen: its username, or its alias (or a masked name) while usernames are hidden.</summary>
        private static string DisplayName(Account Named)
        {
            if (!AccountManager.State.HideUsernames) return Named.Username;
            if (!string.IsNullOrEmpty(Named.Alias)) return Named.Alias;

            return (Named.Username.Length > 2 ? Named.Username.Substring(0, 2) : "") + "****";
        }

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

            ToggleGroupsItem.IsChecked = ShowGroups;
            CollapseAllGroupsItem.IsEnabled = ExpandAllGroupsItem.IsEnabled = ShowGroups;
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

        private void AccountsView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DragOrigin = null;
            DeferredSelect = null;

            ListViewItem Row = RowAt(e.OriginalSource);

            if (Row == null || OnButton(e.OriginalSource, Row)) return; // a header, the scroll bar, empty space or a card's button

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
        }

        private void AccountsView_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (DragOrigin == null || e.LeftButton != MouseButtonState.Pressed) return;

            Vector Moved = e.GetPosition(AccountsView) - DragOrigin.Value;

            if (Math.Abs(Moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(Moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            List<Account> Dragged = Selected.ToList();

            DragOrigin = null;
            DeferredSelect = null;

            if (Dragged.Count > 0)
                DragDrop.DoDragDrop(AccountsView, new DataObject(DragFormat, Dragged), DragDropEffects.Move);
        }

        private void AccountsView_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void AccountsView_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;

            if (e.Data.GetData(DragFormat) is List<Account> Dragged)
            {
                // Dropping on a row moves the accounts to its place and into its group.
                if (RowAt(e.OriginalSource)?.DataContext is Account Target)
                {
                    AccountManager.MoveAccounts(Dragged, Target);

                    if (ShowingHidden) HiddenAccounts.KeepHidden(Dragged); // leaving a hidden group for one that is not must not put them on the main list
                }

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

        // Signs in again to whatever is selected: imported accounts, or ones whose session has expired.
        private void SignIn_Click(object sender, RoutedEventArgs e)
        {
            if (Selected.Count == 0) { SignInAll_Click(sender, e); return; }

            ReloginDialog.Open(Selected.ToList());
        }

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

            string[] ComboList = Combos.Split('\n').Select(Line => Line.Trim()).Where(Line => Line.Contains(':')).ToArray();

            var Size = new System.Numerics.Vector2(455, 485);

            AccountBrowser.CreateGrid(Size);

            for (int i = 0; i < ComboList.Length; i++)
            {
                string Combo = ComboList[i];

                Task LoginTask = new AccountBrowser() { Index = i, Size = Size }.Login(Combo.Substring(0, Combo.IndexOf(':')), Combo.Substring(Combo.IndexOf(':') + 1));

                if ((i + 1) % 2 == 0) await LoginTask; // two browsers at a time
            }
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
            Game[] Recent;

            lock (AccountManager.RecentGames) Recent = AccountManager.RecentGames.ToArray();

            string Typed = AccountManager.State.PlaceId; // replacing the list must not wipe what is in the box

            PlaceBox.ItemsSource = Recent.Reverse().Select(Each => Each?.Details?.filteredName).Where(Name => !string.IsNullOrEmpty(Name)).Distinct().ToList();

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

                if (JobId.Contains("privateServerLinkCode") && Regex.IsMatch(JobId, @"\/games\/(\d+)\/"))
                    SavedPlace = Regex.Match(JobId, @"\/games\/(\d+)\/").Groups[1].Value;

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

        private void CopyLines(Func<Account, string> Line)
        {
            if (Selected.Count > 0) Ui.Copy(string.Join("\n", Selected.Select(Line)));
        }

        private void CopyUsername_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.Username);
        private void CopyPassword_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.Password);
        private void CopyCombo_Click(object sender, RoutedEventArgs e) => CopyLines(account => $"{account.Username}:{account.Password}");
        private void CopyProfile_Click(object sender, RoutedEventArgs e) => CopyLines(account => $"https://www.roblox.com/users/{account.UserID}/profile");
        private void CopyUserId_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.UserID.ToString());
        private void CopySecurityToken_Click(object sender, RoutedEventArgs e) => CopyLines(account => account.SecurityToken);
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

            ApplyViewSettings();
            DeselectUnseen(); // groups that were collapsed before are collapsed again
        }

        private void GroupsHelp_Click(object sender, RoutedEventArgs e) =>
            MessageBox.Show("Groups can be sorted by naming them a number then whatever you want.\nFor example: You can put Group Apple on top by naming it '001 Apple' or '1Apple'.\nThe numbers will be hidden from the name but will be correctly sorted depending on the number.\nAccounts can also be dragged into groups.\n\nClick a group's name in the list to collapse it to just its name. It stays collapsed, also after a restart, until you click it again.\n\nRight-click a group's name and choose Hide Group to move the whole group to the Hidden tab, for when you share your screen. Unhide it from there the same way.", "Groups", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void About_Click(object sender, RoutedEventArgs e) =>
            MessageBox.Show("Roblox Account Manager created by ic3w0lf under the GNU GPLv3 license.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);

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
            Account Target = AccountManager.SelectedAccount;

            if (Target == null) return;

            if (!Utilities.YesNoPrompt("Quick Log In", "Only enter codes that you requested\nNever enter another user's code", "Do you understand?", SaveIfNo: false))
                return;

            if (Ui.ClipboardText() is string ClipCode && ClipCode.Length == 6 && await Target.QuickLogIn(ClipCode))
                return;

            string Code = InputDialog.Ask("Code", "Quick Log In");

            if (Code == null) return;

            if (Code.Length != 6) { MessageBox.Show("Quick Log In codes requires 6 characters", "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }

            await Target.QuickLogIn(Code);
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

            if (Tickets.Count > 0) Ui.Copy(string.Join("\n", Tickets));
        }

        private async void CopyPlayerLink_Click(object sender, RoutedEventArgs e)
        {
            Account Target = AccountManager.SelectedAccount;

            if (Target == null) return;

            string Ticket = await Task.Run(() => Target.GetAuthTicket(out string Fetched) ? Fetched : null);

            if (Ticket == null) return;

            string PlaceId = AccountManager.CurrentPlaceId, JobId = AccountManager.CurrentJobId;
            bool NoJobId = string.IsNullOrEmpty(JobId);
            double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

            Random r = new Random();

            Ui.Copy(string.Format("<roblox-player://1/1+launchmode:play+gameinfo:{0}+launchtime:{4}+browsertrackerid:{5}+placelauncherurl:https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame{3}&placeId={1}{2}+robloxLocale:en_us+gameLocale:en_us>", Ticket, PlaceId, NoJobId ? "" : ("&gameId=" + JobId), NoJobId ? "" : "Job", LaunchTime, r.Next(100000, 130000).ToString() + r.Next(100000, 900000).ToString()));
        }

        private async void CopyAppLink_Click(object sender, RoutedEventArgs e)
        {
            Account Target = AccountManager.SelectedAccount;

            if (Target == null) return;

            string Ticket = await Task.Run(() => Target.GetAuthTicket(out string Fetched) ? Fetched : null);

            if (Ticket == null) return;

            double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

            Random r = new Random();

            Ui.Copy(string.Format("<roblox-player://1/1+launchmode:app+gameinfo:{0}+launchtime:{1}+browsertrackerid:{2}+robloxLocale:en_us+gameLocale:en_us>", Ticket, LaunchTime, r.Next(500000, 600000).ToString() + r.Next(10000, 90000).ToString()));
        }

        private void PerformanceEnable_Click(object sender, RoutedEventArgs e) => PerformanceActions.SetEnabled(Selected.ToList(), true);
        private void PerformanceDisable_Click(object sender, RoutedEventArgs e) => PerformanceActions.SetEnabled(Selected.ToList(), false);
        private void PerformanceAdvanced_Click(object sender, RoutedEventArgs e) => PerformanceActions.EditAccounts(Selected.ToList(), Window.GetWindow(this));
        private void PerformanceOpen_Click(object sender, RoutedEventArgs e) => MainWindow.Instance.Navigate(AppPage.Performance);

        private void AddToControl_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedSelection()) return;

            NexusServer.Start();

            if (!NexusServer.Running) return;

            NexusServer.AddAccounts(Selected.ToList());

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

                if (GroupFirst && (Result = string.Compare(Left.Group, Right.Group, StringComparison.CurrentCulture)) != 0) return Result;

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
