using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Performance Mode: every account, shown as "PID (username)", with a tick box that turns its limits on or off.
    /// The manager only samples Roblox for this page while the page is on screen.
    /// </summary>
    public partial class PerformancePage : UserControl
    {
        // Past this many rows appearing or leaving at once (the "only running" filter), the list is swapped instead of edited row by row.
        private const int BulkChange = 64;

        private readonly Dictionary<long, PerformanceRow> Rows = new Dictionary<long, PerformanceRow>();
        private ObservableCollection<PerformanceRow> Shown = new ObservableCollection<PerformanceRow>();

        // Scratch space for a refresh, kept so a pass every 1.5 seconds does not allocate new collections each time.
        private readonly Dictionary<long, List<PerformanceInstanceInfo>> RunningNow = new Dictionary<long, List<PerformanceInstanceInfo>>();
        private readonly HashSet<long> Present = new HashSet<long>();
        private readonly List<PerformanceRow> Candidates = new List<PerformanceRow>(), Wanted = new List<PerformanceRow>();

        private Window Host;
        private int RefreshPending;

        public PerformancePage()
        {
            InitializeComponent();

            InstanceList.ItemsSource = Shown;

            CrashHandlersBox.IsChecked = PerformanceManager.Store?.CloseLeftoverCrashHandlers == true;

            ShowCoreShare();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // The page only listens to the manager, and only has it watch Roblox, while it is on screen.
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            PerformanceManager.Updated += QueueRefresh;
            PerformanceManager.Changed += QueueRefresh; // a preset picked in the Accounts page's sidebar shows here straight away
            AccountManager.AccountsChanged += QueueRefresh;

            ShowCoreShare();

            Host = Window.GetWindow(this);

            if (Host != null) Host.StateChanged += Host_StateChanged;

            Watch(Host == null || Host.WindowState != WindowState.Minimized);

            RefreshRows();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            PerformanceManager.Updated -= QueueRefresh;
            PerformanceManager.Changed -= QueueRefresh;
            AccountManager.AccountsChanged -= QueueRefresh;

            if (Host != null) Host.StateChanged -= Host_StateChanged;

            Host = null;

            Watch(false);
        }

        private void Host_StateChanged(object sender, EventArgs e) => Watch(Host != null && Host.WindowState != WindowState.Minimized);

        private static void Watch(bool On)
        {
            PerformanceManager.UiOpen = On;

            if (On) PerformanceManager.Wake(); // so PIDs show up straight away
        }

        #region List

        // The manager reports from a background thread; one redraw covers however many reports arrive before it runs.
        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref RefreshPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RefreshPending, 0);

                if (IsLoaded) RefreshRows();
            });
        }

        private void RefreshRows()
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null) return;

            RunningNow.Clear();

            double TotalCpu = 0;
            long TotalRam = 0;
            int InstanceCount = 0;

            // Hidden accounts are only named on the Accounts page's Hidden tab (Performance Mode is set for them from there),
            // so they get no row here and their instances are left out of the totals, which would otherwise give them away.
            HashSet<long> Concealed = null;

            try
            {
                foreach (Account Owner in AccountManager.AccountsList)
                    if (HiddenAccounts.IsHidden(Owner)) (Concealed ??= new HashSet<long>()).Add(Owner.UserID);
            }
            catch (InvalidOperationException) { QueueRefresh(); return; } // the account list changed on another thread mid-read; go again

            foreach (PerformanceInstanceInfo Instance in PerformanceManager.Snapshot())
            {
                if (Concealed != null && Concealed.Contains(Instance.UserID)) continue;

                if (!RunningNow.TryGetValue(Instance.UserID, out List<PerformanceInstanceInfo> Owned))
                    RunningNow[Instance.UserID] = Owned = new List<PerformanceInstanceInfo>(1);

                Owned.Add(Instance);

                TotalCpu += Instance.CpuPercent;
                TotalRam += Instance.RamMB;
                InstanceCount++;
            }

            bool RunningOnly = RunningOnlyBox.IsChecked == true;
            int EnabledCount = 0;

            Present.Clear();
            Candidates.Clear();

            try
            {
                List<Account> Accounts = AccountManager.AccountsList;

                if (Accounts != null)
                    foreach (Account Owner in Accounts)
                    {
                        if (Concealed != null && Concealed.Contains(Owner.UserID)) continue;

                        if (!Present.Add(Owner.UserID)) continue;

                        if (!Rows.TryGetValue(Owner.UserID, out PerformanceRow Row))
                            Rows[Owner.UserID] = Row = new PerformanceRow();

                        RunningNow.TryGetValue(Owner.UserID, out List<PerformanceInstanceInfo> Owned);

                        Row.Update(Owner, Owned, Store);

                        if (Row.Enabled) EnabledCount++;

                        if (!RunningOnly || Row.IsRunning) Candidates.Add(Row);
                    }
            }
            catch (InvalidOperationException) { QueueRefresh(); return; } // the account list changed on another thread mid-read; go again

            if (Rows.Count != Present.Count)
                foreach (long Removed in Rows.Keys.Where(UserID => !Present.Contains(UserID)).ToList())
                    Rows.Remove(Removed);

            // Running accounts first, then the ones with Performance Mode on, each keeping the main list's order.
            Wanted.Clear();

            for (int Rank = 0; Rank <= 2; Rank++)
                foreach (PerformanceRow Row in Candidates)
                    if (Row.Rank == Rank) Wanted.Add(Row);

            ShowWanted();

            Candidates.Clear();
            Wanted.Clear();

            bool Empty = Shown.Count == 0;

            EmptyState.Visibility = Empty ? Visibility.Visible : Visibility.Collapsed;

            if (Empty)
            {
                EmptyTitle.Text = Present.Count == 0 ? "No accounts yet" : "No accounts are running";
                EmptyHint.Text = Present.Count == 0 ? "Add accounts on the Accounts page first." : "Roblox instances launched from the manager show up here.";
            }

            string Summary = $"{RunningNow.Count} running · Performance Mode on for {EnabledCount}";

            if (InstanceCount > 0) Summary += $" · CPU {TotalCpu:0.0}% · RAM {TotalRam:N0} MB";

            if (SummaryText.Text != Summary) SummaryText.Text = Summary;
        }

        /// <summary>Makes the list match Wanted by moving, adding and removing only the rows that differ, so selection and scroll position survive.</summary>
        private void ShowWanted()
        {
            if (Math.Abs(Shown.Count - Wanted.Count) > BulkChange)
            {
                Shown = new ObservableCollection<PerformanceRow>(Wanted);
                InstanceList.ItemsSource = Shown;

                return;
            }

            for (int Index = 0; Index < Wanted.Count; Index++)
            {
                PerformanceRow Row = Wanted[Index];

                if (Index < Shown.Count && ReferenceEquals(Shown[Index], Row)) continue;

                int At = -1;

                for (int Later = Index + 1; Later < Shown.Count; Later++)
                    if (ReferenceEquals(Shown[Later], Row)) { At = Later; break; }

                if (At >= 0) Shown.Move(At, Index);
                else Shown.Insert(Index, Row);
            }

            while (Shown.Count > Wanted.Count)
                Shown.RemoveAt(Shown.Count - 1);
        }

        private void InstanceList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Status takes whatever width the other columns leave.
            double Others = Columns.Columns.Where(Each => Each != StatusColumn).Sum(Each => Each.ActualWidth);
            double Free = InstanceList.ActualWidth - Others - SystemParameters.VerticalScrollBarWidth - 14;

            if (Free > 0) StatusColumn.Width = Math.Max(120, Free);
        }

        #endregion

        #region Actions

        private List<Account> SelectedAccounts() => InstanceList.SelectedItems.Cast<PerformanceRow>().Select(Row => Row.Account).ToList();

        /// <summary>The accounts on screen whose tick box is on.</summary>
        private List<Account> TickedAccounts() => Shown.Where(Row => Row.Enabled).Select(Row => Row.Account).ToList();

        private List<Account> NeedSelection()
        {
            List<Account> Selected = SelectedAccounts();

            if (Selected.Count > 0) return Selected;

            MessageBox.Show("Click one or more accounts in the list to highlight them first.", PerformanceActions.Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

            return null;
        }

        private void SetSelectedEnabled(bool Enabled)
        {
            List<Account> Selected = NeedSelection();

            if (Selected == null) return;

            PerformanceActions.SetEnabled(Selected, Enabled);

            RefreshRows();
        }

        private void EditSelected()
        {
            // A ticked account reads as "selected" too, so with no row highlighted the ticked accounts are the ones edited.
            List<Account> Selected = SelectedAccounts();

            if (Selected.Count == 0) Selected = TickedAccounts();

            if (Selected.Count == 0)
            {
                MessageBox.Show("Tick or highlight one or more accounts in the list first.", PerformanceActions.Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            PerformanceActions.EditAccounts(Selected, Window.GetWindow(this));

            RefreshRows();
        }

        private void Enable_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(true);
        private void Disable_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(false);
        private void Advanced_Click(object sender, RoutedEventArgs e) => EditSelected();
        private void Default_Click(object sender, RoutedEventArgs e) => PerformanceActions.EditDefault(Window.GetWindow(this));

        private void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is CheckBox Box) || !(Box.DataContext is PerformanceRow Row) || PerformanceManager.Store == null) return;

            PerformanceManager.Store.SetEnabled(Row.Account.UserID, Box.IsChecked == true);
            PerformanceManager.SettingsChanged();

            RefreshRows();
        }

        private void InstanceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // Only a double-click on a row itself opens its settings, not one on its tick box or on a column header.
            for (DependencyObject At = e.OriginalSource as DependencyObject; At != null && !ReferenceEquals(At, InstanceList); At = At is Visual ? VisualTreeHelper.GetParent(At) : LogicalTreeHelper.GetParent(At))
            {
                if (At is CheckBox || At is GridViewColumnHeader) return;

                if (At is ListViewItem)
                {
                    EditSelected();

                    return;
                }
            }
        }

        private void RunningOnly_Click(object sender, RoutedEventArgs e) => RefreshRows();

        // The box reports a change while the page is still being built (its minimum moves the value), which must not be saved as the user's choice.
        private bool ShowingCoreShare = true;

        private void ShowCoreShare()
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null) return;

            ShowingCoreShare = true;
            CoreShareNumber.Value = Store.MainCoreShare;
            ShowingCoreShare = false;

            int Cores = PerformancePresets.CoreCount, Main = PerformancePresets.MainCoreCount(Store.MainCoreShare);

            CoreShareNumber.IsEnabled = Cores >= 2;
            CoreShareText.Text = Cores < 2
                ? "This PC has one core, so there is nothing to split."
                : $"{Main} of {Cores} cores for the main account, {Cores - Main} shared by background accounts";
        }

        private void CoreShare_ValueChanged(object sender, EventArgs e)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (ShowingCoreShare || Store == null || Store.MainCoreShare == (int)CoreShareNumber.Value) return;

            Store.MainCoreShare = (int)CoreShareNumber.Value;

            ShowCoreShare();

            PerformanceManager.SettingsChanged(); // running clients move to the new cores on the next pass
        }

        private void CrashHandlers_Click(object sender, RoutedEventArgs e)
        {
            if (PerformanceManager.Store == null) return;

            PerformanceManager.Store.CloseLeftoverCrashHandlers = CrashHandlersBox.IsChecked == true;
            PerformanceManager.SettingsChanged();
        }

        #endregion
    }

    /// <summary>
    /// One account's line on the Performance page. A row lives as long as its account does and is updated in place,
    /// so a refresh only touches the cells whose text actually changed.
    /// </summary>
    public sealed class PerformanceRow : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs
            LabelChanged = new PropertyChangedEventArgs(nameof(Label)),
            EnabledChanged = new PropertyChangedEventArgs(nameof(Enabled)),
            ProfileChanged = new PropertyChangedEventArgs(nameof(Profile)),
            StatusChanged = new PropertyChangedEventArgs(nameof(Status)),
            CpuChanged = new PropertyChangedEventArgs(nameof(Cpu)),
            RamChanged = new PropertyChangedEventArgs(nameof(Ram)),
            CommittedChanged = new PropertyChangedEventArgs(nameof(Committed));

        public event PropertyChangedEventHandler PropertyChanged;

        public Account Account { get; private set; }

        public string Label => _Label;
        public bool Enabled => _Enabled;
        public string Profile => _Profile;
        public string Status => _Status;
        public string Cpu => _Cpu;
        public string Ram => _Ram;
        public string Committed => _Committed;

        public bool IsRunning { get; private set; }

        /// <summary>Where the row sorts: 0 running, 1 Performance Mode on, 2 the rest.</summary>
        public int Rank { get; private set; }

        private string _Label, _Profile, _Status, _Cpu = string.Empty, _Ram = string.Empty, _Committed = string.Empty;
        private bool _Enabled;
        private string ShownName, ShownPids;

        /// <param name="Instances">The account's running Roblox instances, or null when it has none.</param>
        public void Update(Account Owner, List<PerformanceInstanceInfo> Instances, PerformanceStore Store)
        {
            Account = Owner;
            IsRunning = Instances != null && Instances.Count > 0;

            bool On = Store.IsEnabled(Owner.UserID);

            if (IsRunning && Instances.Count > 1) Instances.Sort((First, Second) => First.Pid.CompareTo(Second.Pid));

            // An account that is not running builds no new text here, so a pass over a long, idle list costs next to nothing.
            string Name = PerformanceActions.DisplayName(Owner);
            string Pids = !IsRunning ? string.Empty : Instances.Count == 1 ? Instances[0].Pid.ToString() : string.Join(", ", Instances.Select(Instance => Instance.Pid));

            if (Name != ShownName || Pids != ShownPids)
            {
                ShownName = Name;
                ShownPids = Pids;

                Set(ref _Label, IsRunning ? $"{Pids} ({Name})" : Name, LabelChanged);
            }

            if (_Enabled != On)
            {
                _Enabled = On;
                PropertyChanged?.Invoke(this, EnabledChanged);
            }

            PerformancePreset Preset = Store.GetPreset(Owner.UserID);

            // An account that is off still says which settings it would use once ticked.
            Set(ref _Profile,
                Preset == PerformancePreset.Off ? (Store.HasCustom(Owner.UserID) ? "Custom" : "Default")
                : Store.IsMain(Owner.UserID) && Preset == PerformancePreset.Main ? "Main account"
                : (Preset == PerformancePreset.Main || Preset == PerformancePreset.Background) && Store.IsAutomatic(Owner.UserID) ? PerformancePresets.Name(Preset) + " (auto)"
                : PerformancePresets.Name(Preset), ProfileChanged);

            if (!IsRunning)
            {
                Set(ref _Status, On ? "On (not running)" : "Not running", StatusChanged);
                Set(ref _Cpu, string.Empty, CpuChanged);
                Set(ref _Ram, string.Empty, RamChanged);
                Set(ref _Committed, string.Empty, CommittedChanged);
            }
            else
            {
                Set(ref _Status, Instances.Count == 1 ? Instances[0].Status : string.Join(" | ", Instances.Select(Instance => Instance.Status).Distinct()), StatusChanged);
                Set(ref _Cpu, $"{Instances.Sum(Instance => Instance.CpuPercent):0.0}%", CpuChanged);
                Set(ref _Ram, $"{Instances.Sum(Instance => Instance.RamMB):N0} MB", RamChanged);
                Set(ref _Committed, $"{Instances.Sum(Instance => Instance.CommittedMB):N0} MB", CommittedChanged);
            }

            Rank = IsRunning ? 0 : On ? 1 : 2;
        }

        private void Set(ref string Field, string Value, PropertyChangedEventArgs Changed)
        {
            if (Field == Value) return;

            Field = Value;
            PropertyChanged?.Invoke(this, Changed);
        }
    }
}
