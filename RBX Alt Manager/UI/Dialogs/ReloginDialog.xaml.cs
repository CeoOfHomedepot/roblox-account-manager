using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Signs in to a list of accounts one after another: imported accounts that have no cookie yet,
    /// or accounts whose session has expired. Each one gets the normal isolated login window with its
    /// username filled in, and the next opens as soon as the previous sign-in completes.
    /// A saved password is filled in too; any verification Roblox asks for is left to the account's owner.
    /// </summary>
    public partial class ReloginDialog : Window
    {
        private static ReloginDialog Current;

        private readonly ObservableCollection<Row> Rows; // more can be added while the dialog is open, see Open

        private AccountBrowser Browser;
        private bool Running, SkipRequested, StopRequested;

        private ReloginDialog(List<Account> Accounts)
        {
            InitializeComponent();

            Icon = Ui.AppIcon;

            Rows = new ObservableCollection<Row>(Accounts.Distinct().Select(Account => new Row(Account)));

            RowsView.ItemsSource = Rows;

            UpdateSummary();
        }

        /// <summary>
        /// Opens the dialog for these accounts. When it is already open, the ones it does not list yet are added to it
        /// (they are signed in to after the others) and it is brought forward.
        /// </summary>
        public static void Open(List<Account> Accounts)
        {
            Ui.Invoke(() =>
            {
                if (Current != null) { Current.Add(Accounts); Current.Activate(); return; }

                if (Accounts == null || Accounts.Count == 0)
                {
                    MessageBox.Show("Every account is already signed in.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Window Owner = Application.Current?.MainWindow;

                Current = new ReloginDialog(Accounts);

                if (Owner != null && Owner.IsVisible) Current.Owner = Owner;
                else Current.WindowStartupLocation = WindowStartupLocation.CenterScreen;

                Current.Show(); // not modal: the main window stays usable and the login windows open alongside
            });
        }

        /// <summary>Adds accounts to the open dialog. A running sign-in gets to them after the ones already listed.</summary>
        private void Add(List<Account> Accounts)
        {
            bool Changed = false;

            foreach (Account Account in Accounts ?? new List<Account>())
            {
                if (Account == null) continue;

                Row Listed = Rows.FirstOrDefault(Each => ReferenceEquals(Each.Account, Account));

                if (Listed == null) { Rows.Add(new Row(Account)); Changed = true; }
                else if (Listed.Done) { Listed.Reset(); Changed = true; } // signed in earlier and asked for again: its session has gone since
            }

            if (!Changed) return;

            UpdateSummary();

            if (!Running && !StartButton.IsEnabled) // a finished run said "Done"; there is something to sign in to again
            {
                StartButton.Content = "Continue";
                StartButton.IsEnabled = true;
            }
        }

        private async void Start_Click(object sender, RoutedEventArgs e)
        {
            if (Running) { Stop(); return; }

            Running = true;
            StopRequested = false;

            StartButton.Content = "Pause";
            SkipButton.IsEnabled = true;

            try
            {
                // By index: accounts added while this runs are appended to Rows, and are reached too.
                for (int Index = 0; Index < Rows.Count; Index++)
                {
                    Row Row = Rows[Index];

                    if (StopRequested) break;
                    if (Row.Done) continue;

                    Row.Set("Signing in...", RowState.Active);
                    BringIntoView(Row);

                    SkipRequested = false;
                    Browser = new AccountBrowser();

                    Account Added = null;

                    try { Added = await Browser.LoginAndWait(Row.Account.Username, Row.Account.Password); }
                    catch (Exception x) { Program.Logger.Error($"[Relogin] The login window for {Row.Account.Username} failed: {x}"); }

                    Browser = null;

                    if (ReferenceEquals(Added, Row.Account))
                        Row.Set("Signed in", RowState.Done);
                    else if (Added != null)
                        Row.Set($"Signed in as {AccountManager.DisplayName(Added)} instead", RowState.Problem); // the other account was added or refreshed; this one still waits
                    else if (SkipRequested)
                        Row.Set("Skipped", RowState.Waiting);
                    else
                    {
                        // The window was closed by hand (or could not open): take that as "not now" rather than opening the next one on top of the user.
                        Row.Set("Not signed in", RowState.Waiting);

                        break;
                    }

                    UpdateSummary();
                }
            }
            finally
            {
                Running = false;
                Browser = null;

                UpdateSummary();

                bool Left = Rows.Any(Row => !Row.Done);

                StartButton.Content = Left ? "Continue" : "Done";
                StartButton.IsEnabled = Left;
                SkipButton.IsEnabled = false;
            }
        }

        private void Stop()
        {
            StopRequested = true;

            Browser?.Close();
        }

        private void Skip_Click(object sender, RoutedEventArgs e)
        {
            SkipRequested = true;

            Browser?.Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            Stop();

            if (ReferenceEquals(Current, this)) Current = null;
        }

        private void UpdateSummary()
        {
            int Done = Rows.Count(Row => Row.Done);

            Progress.Maximum = Rows.Count;
            Progress.Value = Done;

            Summary.Text = Done == Rows.Count ? $"All {Rows.Count} signed in." : $"{Done} of {Rows.Count} signed in";
        }

        private void BringIntoView(Row Row)
        {
            if (RowsView.ItemContainerGenerator.ContainerFromItem(Row) is FrameworkElement Container) Container.BringIntoView();
        }

        private enum RowState { Waiting, Active, Done, Problem }

        private sealed class Row : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler PropertyChanged;

            public Account Account { get; }
            public string Name { get; }
            public string Status { get; private set; }
            public bool Done { get; private set; }
            public bool Active { get; private set; }
            public Brush StatusBrush { get; private set; }

            public FontWeight Weight => Active ? FontWeights.SemiBold : FontWeights.Normal;

            public Row(Account Account)
            {
                this.Account = Account;

                // While usernames are hidden the row shows what the account list shows: the alias, or a masked name.
                Name = AccountManager.State.HideUsernames ? AccountManager.DisplayName(Account)
                    : string.IsNullOrWhiteSpace(Account.Alias) ? Account.Username : $"{Account.Username}  ({Account.Alias})";

                Reset();
            }

            public void Reset() => Set(string.IsNullOrEmpty(Account.Password) ? "Waiting (no saved password)" : "Waiting", RowState.Waiting);

            public void Set(string Text, RowState State)
            {
                Status = Text;
                Done = State == RowState.Done;
                Active = State == RowState.Active;

                string BrushKey = State == RowState.Done ? "SystemFillColorSuccessBrush" : State == RowState.Problem ? "SystemFillColorCautionBrush" : State == RowState.Active ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush";

                StatusBrush = Application.Current?.TryFindResource(BrushKey) as Brush ?? SystemColors.GrayTextBrush;

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            }
        }
    }
}
