using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Shows the health check of the selected accounts as it runs: per account, each step with a tick, a warning or a cross
    /// and Roblox's answer in words. No Roblox window opens (see <see cref="AccountHealth"/>). One window at a time; asking
    /// again while it is open brings it forward and, if it is not busy, checks the newly selected accounts instead.
    /// </summary>
    public partial class AccountHealthDialog : Window
    {
        private static AccountHealthDialog Current;

        private readonly ObservableCollection<HealthReport> Reports = new ObservableCollection<HealthReport>();
        private CancellationTokenSource Work;
        private bool Busy;
        private List<Account> Waiting; // picked while a check was running: checked when it ends

        private AccountHealthDialog()
        {
            InitializeComponent();

            Icon = Ui.AppIcon;
            ReportsView.ItemsSource = Reports;

            Closed += (s, e) =>
            {
                Work?.Cancel();
                if (ReferenceEquals(Current, this)) Current = null;
            };
        }

        public static void Open(List<Account> Accounts, Window Owner)
        {
            Ui.Invoke(() =>
            {
                if (Accounts == null || Accounts.Count == 0) return;

                if (Current == null)
                {
                    Current = new AccountHealthDialog();

                    if (Owner != null && Owner.IsVisible) Current.Owner = Owner;
                    else Current.WindowStartupLocation = WindowStartupLocation.CenterScreen;

                    Current.Show(); // not modal: the account list stays usable while it checks
                }
                else Current.Activate();

                if (!Current.Busy) Current.Start(Accounts);
                else
                {
                    Current.Waiting = Accounts;
                    Current.Summary.Text = $"{Current.Summary.Text} The newly selected accounts are checked next.";
                }
            });
        }

        private async void Start(List<Account> Accounts)
        {
            Busy = true;
            AgainButton.IsEnabled = false;
            SignInButton.Visibility = Visibility.Collapsed;

            Work?.Cancel();
            Work = new CancellationTokenSource();
            CancellationToken Token = Work.Token;

            // The launch panel's game, read once so every account is tested against the same one
            long PlaceId = AccountManager.State.TryGetPlace(out long Place) ? Place : 0;
            string Game = PlaceId <= 0 ? null : string.IsNullOrEmpty(AccountManager.State.PlaceName) ? $"place {PlaceId}" : $"{AccountManager.State.PlaceName} ({PlaceId})";

            Explanation.Text = "Checks that each account is signed in and would launch, without opening Roblox: it asks Roblox for everything a launch needs and stops before Roblox would start. "
                + (Game == null ? "Choose a game on the Launch panel to also test joining one." : $"Joining is tested with {Game}, the game on the Launch panel; nothing connects, so the account does not appear in the game.");

            Reports.Clear();

            foreach (Account Account in Accounts.Distinct()) Reports.Add(AccountHealth.Prepare(Account));

            Progress.Maximum = Reports.Count;
            Progress.Value = 0;

            List<HealthReport> Checking = Reports.ToList();

            try
            {
                for (int i = 0; i < Checking.Count; i++)
                {
                    if (Token.IsCancellationRequested) break;

                    Summary.Text = $"Checking {Checking[i].Name} ({i + 1} of {Checking.Count})...";

                    await AccountHealth.Run(Checking[i], PlaceId, Token);

                    Progress.Value = i + 1;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Health check stopped: {x}"); }

            if (!IsLoaded) return; // closed while checking

            int Healthy = Checking.Count(Report => Report.Overall == HealthState.Passed);
            int Warned = Checking.Count(Report => Report.Overall == HealthState.Warning);
            int Failed = Checking.Count(Report => Report.Overall == HealthState.Failed);

            Summary.Text = Token.IsCancellationRequested ? "Stopped." : $"Done: {Healthy} healthy, {Warned} with a warning, {Failed} with a problem.";

            SignInButton.Visibility = Checking.Any(Report => Report.NeedsSignIn) ? Visibility.Visible : Visibility.Collapsed;
            AgainButton.IsEnabled = true;
            Busy = false;

            if (Waiting != null && !Token.IsCancellationRequested)
            {
                List<Account> Next = Waiting;

                Waiting = null;
                Start(Next);
            }
        }

        private void Again_Click(object sender, RoutedEventArgs e)
        {
            if (Busy) return;

            // Accounts removed from the list since are left out
            List<Account> Again = Reports.Select(Report => Report.Account).Where(Account => AccountManager.AccountsList?.Contains(Account) == true).ToList();

            if (Again.Count > 0) Start(Again);
        }

        private void SignIn_Click(object sender, RoutedEventArgs e) => ReloginDialog.Open(Reports.Where(Report => Report.NeedsSignIn).Select(Report => Report.Account).ToList());

        private void Copy_Click(object sender, RoutedEventArgs e) => Ui.Copy(string.Join(Environment.NewLine, Reports.Select(Report => Report.ToText())));

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
