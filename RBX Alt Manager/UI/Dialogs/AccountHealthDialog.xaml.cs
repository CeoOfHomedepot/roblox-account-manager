using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Data;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Shows the health check of the selected accounts as it runs: one row per account with its verdict, a Fix button for its
    /// first problem and a Remove button; clicking the row opens the step-by-step details. No Roblox window opens (see
    /// <see cref="AccountHealth"/>). One window at a time; asking again while it is open brings it forward and checks the
    /// newly selected accounts, after the running check if there is one.
    /// </summary>
    public partial class AccountHealthDialog : Window
    {
        private static AccountHealthDialog Current;

        private readonly ObservableCollection<HealthReport> Reports = new ObservableCollection<HealthReport>();
        private readonly List<HealthReport> ToRun = new List<HealthReport>(); // queued; the one being checked is not in it
        private CancellationTokenSource Work;
        private CancellationTokenSource RowWork; // the account being checked; cancelled if its row is removed
        private HealthReport Checking;
        private bool Pumping; // the queue is being gone through
        private long JoinPlace; // the game joining is tested with, or 0
        private readonly WeakReference<Account> RemovedHere = new WeakReference<Account>(null); // the last one: only that is offered back here
        private List<Account> Waiting; // a new selection made while a check was running: replaces the list when it ends

        private AccountHealthDialog()
        {
            InitializeComponent();

            Icon = Ui.AppIcon;
            ReportsView.ItemsSource = Reports;

            Undo.Fits = Gone => RemovedHere.TryGetTarget(out Account Last) && Gone.Contains(Last);
            Undo.Undone += Back =>
            {
                foreach (Account Account in Back)
                {
                    HealthReport Report = AccountHealth.Prepare(Account);

                    Reports.Add(Report);
                    Recheck(Report);
                }
            };

            AccountManager.State.PropertyChanged += StateChanged;

            Closed += (s, e) =>
            {
                AccountManager.State.PropertyChanged -= StateChanged;
                Work?.Cancel();
                if (ReferenceEquals(Current, this)) Current = null;
            };
        }

        private void StateChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(LaunchState.HideUsernames)) return;

            foreach (HealthReport Report in Reports) Report.NameChanged();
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

                if (!Current.Pumping) Current.Start(Accounts);
                else
                {
                    Current.Waiting = Accounts;
                    Current.Note = "The newly selected accounts are checked next.";

                    if (!Current.Summary.Text.EndsWith(Current.Note)) Current.Summary.Text += " " + Current.Note;
                }
            });
        }

        private string Note; // shown after the progress line until the next run starts

        /// <summary>Replaces the list with these accounts and checks them all.</summary>
        private void Start(List<Account> Accounts)
        {
            // The launch panel's game, read once per run so every account is tested against the same one
            JoinPlace = AccountManager.State.TryGetPlace(out long Place) ? Place : 0;
            string Game = JoinPlace <= 0 ? null : string.IsNullOrEmpty(AccountManager.State.PlaceName) ? $"place {JoinPlace}" : $"{AccountManager.State.PlaceName} ({JoinPlace})";

            Explanation.Text = "Checks each account's sign-in and launch without opening Roblox. "
                + (Game == null ? "Choose a game on the Launch panel to also test joining one." : $"Joining is tested with {Game}; nothing connects, so no one sees the account join.")
                + " Click an account for the details.";

            Reports.Clear();
            ToRun.Clear();

            foreach (Account Account in Accounts.Distinct())
            {
                HealthReport Report = AccountHealth.Prepare(Account);

                Reports.Add(Report);
                ToRun.Add(Report);
            }

            UpdateSignInButton();

            Pump();
        }

        /// <summary>Checks the queued accounts one after another. Only one pump runs at a time.</summary>
        private async void Pump()
        {
            if (Pumping || ToRun.Count == 0) return;

            Pumping = true;
            AgainButton.IsEnabled = false;
            UpdateSignInButton();
            Note = null;

            Work?.Cancel();
            Work = new CancellationTokenSource();
            CancellationToken Token = Work.Token;

            int Done = 0;

            Progress.Value = 0;

            try
            {
                while (ToRun.Count > 0 && !Token.IsCancellationRequested)
                {
                    HealthReport Next = ToRun[0];

                    ToRun.RemoveAt(0);

                    // Its row was removed while it waited, or the account was removed from the app since
                    if (!Reports.Contains(Next) || !AccountManager.IsListed(Next.Account)) continue;

                    Progress.Maximum = Done + 1 + ToRun.Count;
                    Summary.Text = $"Checking {Done + 1} of {Done + 1 + ToRun.Count}...{(Note == null ? "" : " " + Note)}";

                    Checking = Next;
                    RowWork = CancellationTokenSource.CreateLinkedTokenSource(Token);

                    try { await AccountHealth.Run(Next, JoinPlace, RowWork.Token); }
                    catch (OperationCanceledException) when (!Token.IsCancellationRequested) { } // only this row was stopped
                    finally
                    {
                        Checking = null;
                        RowWork.Dispose();
                        RowWork = null;
                    }

                    ShowProblemsFirst(Next);
                    Progress.Value = ++Done;
                    UpdateSignInButton();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Health check stopped: {x}"); }

            if (!IsLoaded) return; // closed while checking

            Pumping = false;
            AgainButton.IsEnabled = true;
            Progress.Maximum = Math.Max(Done, 1);
            Progress.Value = Done;

            if (Waiting != null && !Token.IsCancellationRequested)
            {
                List<Account> Next = Waiting.Where(AccountManager.IsListed).ToList();

                Waiting = null;

                if (Next.Count > 0)
                {
                    Start(Next);
                    return;
                }
            }

            ShowTotals(Token.IsCancellationRequested);
        }

        /// <summary>Moves a just-checked account up if it has a problem or a warning, or back down once it is healthy.</summary>
        private void ShowProblemsFirst(HealthReport Report)
        {
            int From = Reports.IndexOf(Report);

            if (From < 0) return; // its row was removed while it was checked

            int To = AccountHealth.SortedIndex(Reports, Report);

            if (To != From) Reports.Move(From, To); // a move keeps the row's details open
        }

        private void ShowTotals(bool Stopped = false)
        {
            int Healthy = Reports.Count(Report => Report.Overall == HealthState.Passed);
            int Warned = Reports.Count(Report => Report.Overall == HealthState.Warning);
            int Failed = Reports.Count(Report => Report.Overall == HealthState.Failed);

            Summary.Text = Stopped ? "Stopped." : $"{Healthy} healthy, {Warned} with a warning, {Failed} with a problem.";

            UpdateSignInButton();
        }

        /// <summary>Checks one account again, after the running check if there is one.</summary>
        private void Recheck(HealthReport Report)
        {
            if (ToRun.Contains(Report) || ReferenceEquals(Checking, Report)) return;

            ToRun.Add(Report);
            Pump();
        }

        private static HealthReport RowOf(object sender) => (sender as FrameworkElement)?.DataContext as HealthReport;

        private bool StillListed(HealthReport Report)
        {
            if (AccountManager.IsListed(Report.Account)) return true;

            MessageBox.Show($"{Report.Name} is no longer in the account list.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);

            Reports.Remove(Report);
            ShowTotalsIfIdle();

            return false;
        }

        private void ShowTotalsIfIdle() { if (!Pumping) ShowTotals(); }

        private void Fix_Click(object sender, RoutedEventArgs e)
        {
            if (!(RowOf(sender) is HealthReport Report) || !StillListed(Report)) return;

            switch (Report.Fix)
            {
                case HealthFix.SignIn:
                    ReloginDialog.Open(new List<Account> { Report.Account }); // an open sign-in window takes it in as well
                    break;

                case HealthFix.OpenOnRoblox: // Roblox's own page for bans and warnings, signed in as the account; a warning is accepted there
                    _ = BrowserWindow.OpenAs(Report.Account, "https://www.roblox.com/not-approved");
                    break;

                case HealthFix.InstallRoblox:
                    Tools.OpenUrl("https://www.roblox.com/download");
                    break;

                case HealthFix.CheckAgain:
                    Recheck(Report);
                    break;
            }
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (!(RowOf(sender) is HealthReport Report)) return;

            if (!AccountManager.IsListed(Report.Account)) // already removed elsewhere: just drop the row
            {
                Reports.Remove(Report);
                ShowTotalsIfIdle();
                return;
            }

            if (MessageBox.Show($"Remove {Report.Name} from the app? Its saved sign-in is deleted too: after the few seconds you can undo this, adding it back needs a new sign-in.",
                    "Remove Account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != RBX_Alt_Manager.DialogResult.Yes)
                return;

            RemovedHere.SetTarget(Report.Account);
            AccountManager.RemoveAccounts(new[] { Report.Account });

            if (ReferenceEquals(Checking, Report)) RowWork?.Cancel(); // stop using its sign-in at once
            ToRun.Remove(Report);
            Reports.Remove(Report);
            ShowTotalsIfIdle();
        }

        private void Again_Click(object sender, RoutedEventArgs e)
        {
            if (Pumping) return;

            // Accounts removed from the list since are left out
            List<Account> Again = Reports.Select(Report => Report.Account).Where(AccountManager.IsListed).ToList();

            if (Again.Count > 0) Start(Again);
        }

        private List<Account> SignedOut() =>
            Reports.Where(Report => Report.Fix == HealthFix.SignIn).Select(Report => Report.Account).Where(AccountManager.IsListed).ToList();

        /// <summary>The sign-in button names the accounts the check found signed out, or offers to sign them all in again.</summary>
        private void UpdateSignInButton()
        {
            int Count = SignedOut().Count;

            SignInButton.Content = Count > 0 ? $"Sign in {Count} signed out..." : "Sign in again...";
            SignInButton.IsEnabled = Count > 0 || !Pumping; // while checking, only the ones already found signed out: the rest aren't known yet
            SignInButton.ToolTip = Count > 0
                ? "Signs in the accounts the check found signed out, one after another, with each username filled in"
                : "Signs in every account in this list again, one after another, with each username filled in";
        }

        private void SignIn_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Signing = SignedOut();

            if (Signing.Count == 0 && Pumping) return;
            if (Signing.Count == 0) Signing = Reports.Select(Report => Report.Account).Where(AccountManager.IsListed).ToList();
            if (Signing.Count > 0) ReloginDialog.Open(Signing);
        }

        private void Copy_Click(object sender, RoutedEventArgs e) => Ui.Copy(string.Join(Environment.NewLine, Reports.Select(Report => Report.ToText())));

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }

    /// <summary>Hides the Fix button when there is nothing to fix.</summary>
    public sealed class FixVisibilityConverter : IValueConverter
    {
        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) =>
            Value is HealthFix Fix && Fix != HealthFix.None ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }
}
