using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    /// <summary>Lists the friends of an account who are online, and sends the selected accounts into a friend's game.</summary>
    public partial class JoinFriendDialog : Window
    {
        /// <summary>An entry in the "Friends of" box: one of the selected accounts.</summary>
        private sealed class ViewerChoice
        {
            public Account Account { get; set; }
            public string Title { get; set; }
        }

        private readonly List<Account> Joiners;
        private readonly ObservableCollection<ThumbTile> Rows = new ObservableCollection<ThumbTile>();

        private CancellationTokenSource Work; // the running lookup and its picture downloads; there is only ever one

        private JoinFriendDialog(List<Account> Joiners)
        {
            this.Joiners = Joiners;

            InitializeComponent();

            FriendsList.ItemsSource = Rows;

            foreach (Account Each in Joiners)
                ViewerBox.Items.Add(new ViewerChoice { Account = Each, Title = AccountManager.DisplayName(Each) });

            ViewerBox.SelectedIndex = 0;
            ViewerBox.IsEnabled = Joiners.Count > 1; // with one account there is nothing to choose

            Intro.Text = Joiners.Count == 1
                ? $"Join sends {AccountManager.DisplayName(Joiners[0])} into the friend's server."
                : $"Join sends all {Joiners.Count} selected accounts into the friend's server, one after another.";

            Loaded += async (s, e) => await LoadFriends();
            Closed += (s, e) => Work?.Cancel();
        }

        /// <summary>Opens the window for the accounts that are selected in the list.</summary>
        public static void ShowFor(Window Owner, List<Account> Selected)
        {
            if (Selected == null || Selected.Count == 0) return;

            new JoinFriendDialog(Selected) { Owner = Owner }.ShowDialog();
        }

        private Account Viewer => (ViewerBox.SelectedItem as ViewerChoice)?.Account;

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadFriends();

        private async void ViewerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (IsLoaded) await LoadFriends();
        }

        private void ShowEmpty(string Title, string Hint)
        {
            EmptyTitle.Text = Title;
            EmptyHint.Text = Hint ?? string.Empty;
            Empty.Visibility = Visibility.Visible;
        }

        private async Task LoadFriends()
        {
            Account Asking = Viewer;

            if (Asking == null) return;

            Work?.Cancel();

            CancellationTokenSource Mine = Work = new CancellationTokenSource();
            string Name = AccountManager.DisplayName(Asking);

            Rows.Clear();
            Empty.Visibility = Visibility.Collapsed;
            Status.Text = $"Looking for {Name}'s online friends…";
            RefreshButton.IsEnabled = false;

            try
            {
                // Several requests, some of them slow: off the interface thread so the window stays responsive.
                (List<OnlineFriend> Found, string Problem) = await Task.Run(() => Friends.GetOnline(Asking, Mine.Token), Mine.Token);

                if (Mine.IsCancellationRequested) return;

                Status.Text = string.Empty;

                if (Found == null)
                {
                    ShowEmpty("The friends could not be listed", Problem);
                    return;
                }

                foreach (OnlineFriend Friend in Found)
                    Rows.Add(new ThumbTile
                    {
                        Id = Friend.UserId,
                        ImageId = Friend.UserId,
                        Name = Friend.Title,
                        Detail = Friend.StatusText,
                        Friend = Friend,
                        Tip = Friend.ServerKnown ? "Join the server this friend is in" : "Roblox does not say which server this friend is in, so the accounts try to follow them instead.\nThat only works for accounts the friend lets join."
                    });

                if (Rows.Count == 0)
                {
                    ShowEmpty("No friends online", $"None of {Name}'s friends are on Roblox right now.");
                    return;
                }

                int Playing = Found.Count(Friend => Friend.InGame);

                Status.Text = $"{Rows.Count} online  ·  {Playing} in a game";

                int Pixels = (int)Math.Min(150, Math.Ceiling(40 * VisualTreeHelper.GetDpi(this).DpiScaleX));

                _ = TileImages.Load(Rows.ToList(), TileImages.Headshots, Pixels, Mine.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to list the online friends of {Asking.Username}: {x}");

                Status.Text = string.Empty;

                ShowEmpty("The friends could not be listed", x.Message);
            }
            finally
            {
                if (ReferenceEquals(Work, Mine)) RefreshButton.IsEnabled = true;
            }
        }

        private void Join_Click(object sender, RoutedEventArgs e) => Join((sender as FrameworkElement)?.DataContext as ThumbTile);

        private void FriendsList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject Current = e.OriginalSource as DependencyObject;

            while (Current != null && !(Current is ListViewItem))
            {
                if (Current is ButtonBase) return; // the Join button deals with its own clicks

                Current = Current is Visual ? VisualTreeHelper.GetParent(Current) : LogicalTreeHelper.GetParent(Current);
            }

            Join((Current as ListViewItem)?.DataContext as ThumbTile);
        }

        private void Join(ThumbTile Row)
        {
            OnlineFriend Friend = Row?.Friend;

            if (Friend == null || !Friend.InGame) return;

            // The account whose friend it is goes first: it is the one Roblox is sure to let in.
            List<Account> Order = Joiners.OrderBy(Each => ReferenceEquals(Each, Viewer) ? 0 : 1).ToList();

            if (Friend.ServerKnown)
            {
                // The launch panel keeps the server, so more accounts can be sent after them later.
                AccountManager.State.PlaceId = Friend.PlaceId.ToString();
                AccountManager.State.JobId = Friend.JobId;

                AccountManager.Instance.Launch(Order, Friend.PlaceId, Friend.JobId, string.IsNullOrEmpty(Friend.Location) ? $"{Friend.Username}'s game" : Friend.Location);
            }
            else
                AccountManager.Instance.LaunchFollow(Order, Friend.UserId, Friend.Username);

            Close();
        }
    }
}
