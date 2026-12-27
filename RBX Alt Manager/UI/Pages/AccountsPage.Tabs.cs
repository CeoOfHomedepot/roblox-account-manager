using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    // The tabs above the account list: Accounts, the ones the user made (see AccountTabs), and Hidden.
    public partial class AccountsPage
    {
        private const string FoldedSetting = "AccountTabsFolded"; // in [General]

        private AccountTab ShowingTab; // the tab that is open, when it is one the user made; null on Accounts and on Hidden
        private RadioButton DraggedTab; // the tab the mouse went down on
        private Point? TabDragOrigin; // where, until the drag begins
        private bool MovingTab; // it has begun

        private IEnumerable<RadioButton> OwnTabs => TabStrip.Children.OfType<RadioButton>().Where(Each => Each.Tag is AccountTab);

        private static bool TabsFolded => AccountManager.General.Get<bool>(FoldedSetting);

        /// <summary>
        /// What is on another tab is treated as not there at all: it is not counted, searched, offered in the group filter or selected.
        /// </summary>
        private bool OnThisTab(Account Row) => Row != null && HiddenAccounts.IsHidden(Row) == ShowingHidden && (ShowingHidden || AccountTabs.Of(Row.Group) == ShowingTab);

        private RadioButton TabOf(Account Row) => HiddenAccounts.IsHidden(Row) ? HiddenTab : ButtonOf(AccountTabs.Of(Row.Group));

        private RadioButton ButtonOf(AccountTab Tab) => Tab == null ? AccountsTab : OwnTabs.FirstOrDefault(Each => Each.Tag == Tab) ?? AccountsTab;

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            bool Hidden = ReferenceEquals(sender, HiddenTab);
            AccountTab Tab = (sender as FrameworkElement)?.Tag as AccountTab;

            if (View == null || (Hidden == ShowingHidden && Tab == ShowingTab)) return; // the first tab is ticked while the page is still being built

            ShowingHidden = Hidden;
            ShowingTab = Tab;
            GroupShown = null;

            AccountsView.SelectedItems.Clear(); // nothing stays selected that is no longer on screen

            ShowTabParts();
            ApplyViewSettings();
            UpdateGroupFilter();
            UpdateSummary();
            Undo.Refresh();
        }

        /// <summary>Makes the buttons of the user's own tabs again. The one that is open stays open; if it is gone, Accounts opens.</summary>
        private void ShowTabs()
        {
            EndTabDrag();

            foreach (RadioButton Each in OwnTabs.ToList()) TabStrip.Children.Remove(Each);

            foreach (AccountTab Each in AccountTabs.All)
            {
                RadioButton Made = new RadioButton
                {
                    Style = (Style)FindResource("ViewTab"),
                    ContentTemplate = (DataTemplate)FindResource("OwnTabContent"),
                    Content = Each.Name,
                    Tag = Each,
                    ToolTip = $"{Each.Name}\nRight-click to rename it. Drag it left or right to move it."
                };

                AutomationProperties.SetName(Made, Each.Name);

                TabStrip.Children.Insert(TabStrip.Children.IndexOf(HiddenTab), Made);

                Made.IsChecked = Each == ShowingTab; // before Checked is listened to: nothing is opened anew
                Made.Checked += Tab_Checked;
                Made.PreviewMouseLeftButtonDown += Tab_MouseDown;
                Made.ContextMenuOpening += Tab_MenuOpening;
                Made.ContextMenu = new ContextMenu(); // filled as it opens
            }

            if (ShowingTab != null && !AccountTabs.All.Contains(ShowingTab)) AccountsTab.IsChecked = true;

            ShowTabParts();
        }

        // Folded, only Accounts, Hidden and the tab that is open are left
        private void ShowTabParts()
        {
            int Count = AccountTabs.All.Count;
            bool Folded = Count > 0 && TabsFolded, Full = Count >= AccountTabs.Most;

            foreach (RadioButton Each in OwnTabs) Each.Visibility = Folded && Each.Tag != ShowingTab ? Visibility.Collapsed : Visibility.Visible;

            AddTabButton.Visibility = Folded ? Visibility.Collapsed : Visibility.Visible;
            AddTabButton.IsEnabled = !Full;
            AddTabButton.ToolTip = Full ? $"There are {AccountTabs.Most} tabs, the most there can be" : "New tab";

            FoldTabsButton.Visibility = Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FoldTabsButton.Content = Folded ? "\uE76C" : "\uE76B";
            FoldTabsButton.ToolTip = Folded ? "Show all tabs" : "Collapse the tabs";
            AutomationProperties.SetName(FoldTabsButton, (string)FoldTabsButton.ToolTip);
        }

        private void FoldTabs_Click(object sender, RoutedEventArgs e) => FoldTabs(!TabsFolded);

        private void FoldTabs(bool Fold)
        {
            AccountManager.General.Set(FoldedSetting, Fold ? "true" : "false");
            AccountManager.SaveSettings();

            ShowTabParts();
        }

        #region Making, renaming and deleting

        private void AddTab_Click(object sender, RoutedEventArgs e)
        {
            if (NewTab() is AccountTab Made) ButtonOf(Made).IsChecked = true;
        }

        private static AccountTab NewTab() => AskTabName("Name of the new tab", "New Tab", "", "Create", null) is string Name ? AccountTabs.Add(Name) : null;

        private static void RenameTab(AccountTab Tab)
        {
            if (AskTabName("New name of the tab", "Rename Tab", Tab.Name, "Rename", Tab) is string Name) AccountTabs.Rename(Tab, Name);
        }

        /// <summary>Asks until the name can be used. Null when it was cancelled.</summary>
        private static string AskTabName(string Prompt, string Caption, string Typed, string Accept, AccountTab Itself)
        {
            while (true)
            {
                Typed = InputDialog.Ask(Prompt, Caption, Typed, AcceptLabel: Accept)?.Trim();

                if (Typed == null) return null;
                if (!(AccountTabs.Problem(Typed, Itself) is string Problem)) return Typed;

                MessageBox.Show(Problem, Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void DeleteTab_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;

            for (DependencyObject At = sender as DependencyObject; At != null; At = System.Windows.Media.VisualTreeHelper.GetParent(At))
                if (At is RadioButton { Tag: AccountTab Tab })
                {
                    DeleteTab(Tab);
                    return;
                }
        }

        private static void DeleteTab(AccountTab Tab)
        {
            // Hidden ones are not mentioned: they stay where they are
            int Count = AccountManager.AccountsSnapshot().Count(Row => Row != null && !HiddenAccounts.IsHidden(Row) && AccountTabs.Of(Row.Group) == Tab);

            if (Count > 0 && MessageBox.Show($"Delete the tab \"{Tab.Name}\"?\n\nNo account is deleted. {(Count == 1 ? "The account on it goes" : $"The {Count} accounts on it go")} back to the Accounts tab, in the same group{(Count == 1 ? "" : "s")}.",
                "Delete Tab", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            AccountTabs.Delete(Tab);
        }

        private void Tab_MenuOpening(object sender, ContextMenuEventArgs e)
        {
            RadioButton Button = (RadioButton)sender;

            FillTabMenu(Button.ContextMenu, (AccountTab)Button.Tag);
        }

        private void FillTabMenu(ContextMenu Menu, AccountTab Tab)
        {
            int At = AccountTabs.All.ToList().IndexOf(Tab);

            Menu.Items.Clear();

            AddItem(Menu, "Rename Tab...", () => RenameTab(Tab));
            AddItem(Menu, "Move Left", () => AccountTabs.Move(Tab, At - 1)).IsEnabled = At > 0;
            AddItem(Menu, "Move Right", () => AccountTabs.Move(Tab, At + 1)).IsEnabled = At < AccountTabs.All.Count - 1;
            Menu.Items.Add(new Separator());
            AddItem(Menu, "Delete Tab", () => DeleteTab(Tab)).ToolTip = "Its accounts go back to the Accounts tab";
        }

        #endregion

        #region Dragging a tab

        // The strip itself takes the mouse once a drag begins: the buttons change places under the pointer as it goes, which
        // would make a button lose it. The new order is only kept when the mouse button is let go.

        private void Tab_MouseDown(object sender, MouseButtonEventArgs e)
        {
            for (DependencyObject At = e.OriginalSource as DependencyObject; At != null && !ReferenceEquals(At, sender); At = At is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(At) : LogicalTreeHelper.GetParent(At))
                if (At is Button) return; // the X

            DraggedTab = (RadioButton)sender;
            TabDragOrigin = e.GetPosition(TabStrip);
        }

        private void TabStrip_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (DraggedTab == null) return;

            if (e.LeftButton != MouseButtonState.Pressed) { EndTabDrag(); return; }

            Point At = e.GetPosition(TabStrip);

            if (!MovingTab)
            {
                if (TabDragOrigin is not Point From || (Math.Abs(At.X - From.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(At.Y - From.Y) < SystemParameters.MinimumVerticalDragDistance)) return;
                if (OwnTabs.Count(Each => Each.IsVisible) < 2 || !TabStrip.CaptureMouse()) return; // from the button, which then does not open the tab

                MovingTab = true;
                DraggedTab.Opacity = 0.6;
                TabStrip.Cursor = Cursors.SizeWE;
            }

            e.Handled = true;

            DragTabTo(At);
        }

        private void DragTabTo(Point At)
        {
            List<RadioButton> Own = OwnTabs.ToList();
            int From = Own.IndexOf(DraggedTab), To = 0;
            double Line = Math.Clamp(At.Y, 0, Math.Max(0, TabStrip.ActualHeight - 1)); // above or below the strip counts as its first or last line

            // Before every tab whose middle the pointer has not passed yet. They can take up more than one line.
            foreach (RadioButton Each in Own)
            {
                if (Each == DraggedTab || !Each.IsVisible) continue;

                Rect Box = new Rect(Each.TranslatePoint(new Point(), TabStrip), Each.RenderSize);

                if (Line >= Box.Bottom || (Line >= Box.Top && At.X > Box.Left + Box.Width / 2)) To++;
            }

            if (To == From) return;

            int First = TabStrip.Children.IndexOf(Own[0]);

            TabStrip.Children.Remove(DraggedTab);
            TabStrip.Children.Insert(First + To, DraggedTab);
            TabStrip.UpdateLayout();
        }

        private void TabStrip_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!MovingTab) { DraggedTab = null; return; }

            e.Handled = true;

            AccountTab Tab = (AccountTab)DraggedTab.Tag;
            int To = OwnTabs.ToList().IndexOf(DraggedTab);

            EndTabDrag();
            AccountTabs.Move(Tab, To);
        }

        // Taken away before the button was let go (another window came in front): as if it was never dragged
        private void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (MovingTab && ReferenceEquals(e.OriginalSource, TabStrip)) ShowTabs();
        }

        private void EndTabDrag()
        {
            if (DraggedTab != null) DraggedTab.ClearValue(OpacityProperty);

            bool Held = MovingTab;

            MovingTab = false;
            DraggedTab = null;
            TabDragOrigin = null;

            if (!Held) return;

            TabStrip.ClearValue(CursorProperty);
            TabStrip.ReleaseMouseCapture();
        }

        #endregion

        #region Moving accounts to a tab

        /// <summary>Lists the tabs that these accounts can be moved to, and a new one, under a menu item.</summary>
        private void FillMoveToTab(MenuItem Under, List<Account> Moving)
        {
            Under.Items.Clear();
            Under.IsEnabled = Moving.Count > 0;

            void Offer(AccountTab Tab)
            {
                if (!ShowingHidden && Tab == ShowingTab) return;

                MenuItem Item = new MenuItem { Header = AccountTabs.TitleOf(Tab).Replace("_", "__") }; // a single one marks an access key

                if (AccountTabs.NewGroupFor(Moving, Tab) is string Group) Item.ToolTip = $"In the group \"{GroupTitleConverter.Title(Group)}\" there, as a group can only be on one tab";

                Item.Click += (s, e) => MoveToTab(Moving, Tab);
                Under.Items.Add(Item);
            }

            Offer(null);

            foreach (AccountTab Each in AccountTabs.All) Offer(Each);

            if (Under.Items.Count > 0) Under.Items.Add(new Separator());

            MenuItem New = new MenuItem { Header = "New Tab...", IsEnabled = AccountTabs.All.Count < AccountTabs.Most };

            New.Click += (s, e) => { if (NewTab() is AccountTab Made) MoveToTab(Moving, Made); };
            Under.Items.Add(New);
        }

        private void MoveToTab(List<Account> Moving, AccountTab To)
        {
            Moving = Moving.Where(AccountManager.IsListed).ToList(); // the menu or the question for a name may have been open for a while

            if (Moving.Count == 0) return;

            if (ShowingHidden) HiddenAccounts.Unhide(Moving); // put on a tab to be seen there

            AccountTabs.MoveAccounts(Moving, To);
        }

        /// <summary>The accounts that go along when groups are moved from this tab. Of the default group, which can't leave the Accounts tab, only the ones that are seen.</summary>
        private List<Account> MovedWith(string[] Groups) =>
            AccountManager.AccountsSnapshot().Where(Row => Row != null && Groups.Contains(GroupOf(Row)) && (OnThisTab(Row) || !AccountGroups.IsDefault(Row.Group))).ToList();

        #endregion
    }
}
