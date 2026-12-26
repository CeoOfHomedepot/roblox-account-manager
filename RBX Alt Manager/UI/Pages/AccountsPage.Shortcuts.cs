using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    // The keyboard in the account list and its search box, and what the app's shortcuts and quick search do on this page.
    public partial class AccountsPage
    {
        // Keys the focused card did not use itself: Enter on its button presses that. A held key would launch or ask again and again.
        private void AccountsView_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None || Selected.Count == 0) return;

            if (e.Key == Key.Enter)
            {
                e.Handled = true;

                if (AccountManager.Progress.Active) return; // another launch would cut the running one short

                if (Selected.Count == 1) JoinOnly(Selected[0]);
                else AccountManager.Instance.JoinServer();
            }
            else if (e.Key == Key.Delete)
            {
                e.Handled = true;
                Remove_Click(this, null); // asks first
            }
        }

        private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;

            if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
            {
                e.Handled = true;
                SearchBox.Clear();
            }
            else if (e.Key == Key.Down)
            {
                e.Handled = true;

                // The first account that can be seen: one in a collapsed group would not stay selected
                AccountsView.SelectedItem ??= View.Cast<Account>().FirstOrDefault(Row => !ShowGroups || !AccountGroups.For(Row.Group).IsCollapsed);

                FocusSelected();
            }
        }

        /// <summary>True while the list shows the accounts that were hidden from it.</summary>
        internal bool OnHiddenTab => ShowingHidden;

        internal void FocusSearch() => Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), DispatcherPriority.Input);

        /// <summary>The Add account button, which is off while its sign-in window is being opened.</summary>
        internal void AddAccount()
        {
            if (AddButton.IsEnabled) Add_Click(this, null);
        }

        internal void CheckHealth() => CheckHealth_Click(this, null);

        private void Playtime_Click(object sender, RoutedEventArgs e) => ShowPlaytime();

        /// <summary>The playtime of the selected accounts, or of every account on this tab that has played.</summary>
        internal void ShowPlaytime()
        {
            List<Account> Picked = Selected.Where(OnThisTab).ToList();

            PlaytimeDialog.Open(Picked.Count > 0 ? Picked : AccountManager.AccountsSnapshot().Where(OnThisTab), Picked.Count > 0, Window.GetWindow(this));
        }

        /// <summary>The list of presets, where they are launched and given a schedule.</summary>
        internal void ShowPresets() => PresetsTab.IsChecked = true;

        /// <summary>Puts a game in the launch panel: its place, and its private server or none.</summary>
        internal void UseGame(long PlaceId, string PrivateServer)
        {
            AccountManager.State.PlaceId = PlaceId.ToString();
            AccountManager.State.JobId = PrivateServer ?? string.Empty;

            LaunchTab.IsChecked = true;
        }

        /// <summary>
        /// Selects one account and scrolls to it, after opening the tab and the group it is in and clearing a search or group
        /// filter that leaves it out. Join: then joins with it, as the button on its card does.
        /// </summary>
        internal void Reveal(Account Row, bool Join)
        {
            if (!AccountManager.AccountsSnapshot().Contains(Row)) return; // removed since: the search and filter stay as they are

            (HiddenAccounts.IsHidden(Row) ? HiddenTab : AccountsTab).IsChecked = true;

            // The list may have changed while another page was open. Only what is missing: the page sorts itself again as it loads
            if (ReferenceEquals(AccountManager.ListedAccounts, ViewSource)) ApplyViewSettings();
            else RebuildView();

            if (!View.Contains(Row))
            {
                SearchBox.Clear();
                GroupFilter.SelectedIndex = 0;
            }

            if (!View.Contains(Row)) return; // removed just now

            if (ShowGroups) AccountGroups.For(Row.Group).IsCollapsed = false;

            AccountsView.SelectedItems.Clear();
            AccountsView.SelectedItem = Row;

            FocusSelected();

            if (Join && !AccountManager.Progress.Active) JoinOnly(Row);
        }

        // Once the list has been laid out, so the arrow keys and Enter carry on from the selected account
        private void FocusSelected() => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!(AccountsView.SelectedItem is Account Row)) return;

            // The list can't find a card inside a group by itself while it is off the screen, as it has not been made: its group's panel can
            if (ShowCards && ShowGroups && View.Groups.OfType<CollectionViewGroup>().FirstOrDefault(Each => Each.Items.Contains(Row)) is CollectionViewGroup Group
                && Ui.Descendants<VirtualizingWrapPanel>(AccountsView.ItemContainerGenerator.ContainerFromItem(Group)).FirstOrDefault() is VirtualizingWrapPanel Cards)
                Cards.BringIndexIntoViewPublic(Group.Items.IndexOf(Row));
            else AccountsView.ScrollIntoView(Row);

            AccountsView.UpdateLayout();

            // Not once a window has opened for it, such as the one to sign in: the focus would take the keyboard back from that
            if (AccountsView.ItemContainerGenerator.ContainerFromItem(Row) is ListViewItem Item && Window.GetWindow(this)?.IsActive == true) Item.Focus();
        }), DispatcherPriority.Loaded);
    }
}
