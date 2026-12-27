using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
        private readonly Dictionary<string, int> GroupOrder = new Dictionary<string, int>();
        private readonly List<PerformanceRow> Candidates = new List<PerformanceRow>(), Wanted = new List<PerformanceRow>();

        // Roblox windows no account could be matched to, keyed by PID.
        private readonly Dictionary<int, PerformanceRow> UnmatchedRows = new Dictionary<int, PerformanceRow>();

        private const string GroupingSetting = "PerformanceGroupBy"; // in [General]: Preset, AccountGroup or None
        private const string RunningOnlySetting = "PerformanceRunningOnly"; // in [General]: true or false

        private Window Host;
        private int RefreshPending;
        private PerformanceGrouping Grouping = PerformanceGrouping.Preset;
        private bool GroupsChanged;

        public PerformancePage()
        {
            InitializeComponent();

            try
            {
                if (AccountManager.General?.Has(GroupingSetting) == true && Enum.TryParse(AccountManager.General.Get<string>(GroupingSetting), out PerformanceGrouping Stored))
                    Grouping = Stored;

                RunningOnlyBox.IsChecked = AccountManager.General?.Has(RunningOnlySetting) == true && AccountManager.General.Get<bool>(RunningOnlySetting);
            }
            catch (Exception x) { Program.Logger.Error($"Could not read the Performance page's grouping: {x.Message}"); }

            GroupByBox.SelectedIndex = (int)Grouping;

            ShowList(Shown);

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

            // Hidden accounts are listed here like any other: hiding only takes an account off the Accounts page's main list,
            // and its Roblox instances still need watching and limiting from this page.
            foreach (PerformanceInstanceInfo Instance in PerformanceManager.Snapshot())
            {
                if (!RunningNow.TryGetValue(Instance.AccountId, out List<PerformanceInstanceInfo> Owned))
                    RunningNow[Instance.AccountId] = Owned = new List<PerformanceInstanceInfo>(1);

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
                List<Account> Accounts = AccountManager.ListedAccounts;

                GroupOrder.Clear();

                if (Accounts != null && Grouping == PerformanceGrouping.AccountGroup)
                    foreach (string Name in Accounts.Select(Each => Each.Group ?? string.Empty).Distinct().OrderBy(Name => Name, Comparer<string>.Create(AccountGroups.Compare)))
                        GroupOrder[Name] = GroupOrder.Count;

                if (Accounts != null)
                    foreach (Account Owner in Accounts)
                    {
                        if (!Present.Add(Owner.RobloxId)) continue;

                        if (!Rows.TryGetValue(Owner.RobloxId, out PerformanceRow Row))
                            Rows[Owner.RobloxId] = Row = new PerformanceRow();

                        RunningNow.TryGetValue(Owner.RobloxId, out List<PerformanceInstanceInfo> Owned);

                        PerformanceGroup Before = Row.Group;

                        Row.Update(Owner, Owned, Store, Grouping, GroupOrder);

                        GroupsChanged |= !ReferenceEquals(Before, Row.Group) && Before != null;

                        if (Row.Enabled) EnabledCount++;

                        if (!RunningOnly || Row.IsRunning) Candidates.Add(Row);
                    }
            }
            catch (InvalidOperationException) { QueueRefresh(); return; } // the account list changed on another thread mid-read; go again

            if (Rows.Count != Present.Count)
                foreach (long Removed in Rows.Keys.Where(UserID => !Present.Contains(UserID)).ToList())
                    Rows.Remove(Removed);

            // Roblox windows that belong to no account in the list still use CPU and RAM, so they are listed too instead of vanishing.
            HashSet<int> UnmatchedNow = new HashSet<int>();

            if (RunningNow.TryGetValue(0, out List<PerformanceInstanceInfo> Strays))
                foreach (PerformanceInstanceInfo Stray in Strays.Where(Each => Each.Unmatched))
                {
                    UnmatchedNow.Add(Stray.Pid);

                    if (!UnmatchedRows.TryGetValue(Stray.Pid, out PerformanceRow Row))
                        UnmatchedRows[Stray.Pid] = Row = new PerformanceRow();

                    Row.UpdateUnmatched(Stray);
                    Candidates.Add(Row);
                }

            foreach (int Gone in UnmatchedRows.Keys.Where(Pid => !UnmatchedNow.Contains(Pid)).ToList())
                UnmatchedRows.Remove(Gone);

            // Running accounts first, then the ones with Performance Mode on, each keeping the main list's order.
            // While grouped, the groups come first, in a fixed order, so they never swap places.
            Wanted.Clear();

            IEnumerable<int> GroupOrders = Grouping == PerformanceGrouping.None ? new[] { 0 } : Candidates.Select(Row => Row.Group.Order).Distinct().OrderBy(Order => Order).ToList();

            foreach (int Order in GroupOrders)
                for (int Rank = 0; Rank <= 2; Rank++)
                    foreach (PerformanceRow Row in Candidates)
                        if (Row.Rank == Rank && (Grouping == PerformanceGrouping.None || Row.Group.Order == Order)) Wanted.Add(Row);

            // A row that moved to another group (a new preset, say) is still filed under its old group in the view.
            // The view is rebuilt first, because reordering rows while it is out of date crashes WPF's grouping.
            if (GroupsChanged && Grouping != PerformanceGrouping.None)
                CollectionViewSource.GetDefaultView(Shown)?.Refresh();

            GroupsChanged = false;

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

            int NeedRestart = Shown.Count(Row => Row.NeedsRestart);

            RestartButton.Visibility = NeedRestart > 0 ? Visibility.Visible : Visibility.Collapsed;
            RestartButton.Content = NeedRestart == 1 ? "Restart 1 to apply" : $"Restart {NeedRestart} to apply";

            string Summary = $"{RunningNow.Keys.Count(UserID => UserID != 0)} running · Performance Mode on for {EnabledCount}";

            if (UnmatchedNow.Count > 0) Summary += $" · {UnmatchedNow.Count} not matched to an account";

            if (InstanceCount > 0) Summary += $" · CPU {TotalCpu:0.0}% · RAM {TotalRam:N0} MB";

            if (SummaryText.Text != Summary) SummaryText.Text = Summary;
        }

        /// <summary>Makes the list match Wanted by moving, adding and removing only the rows that differ, so selection and scroll position survive.</summary>
        private void ShowWanted()
        {
            if (Math.Abs(Shown.Count - Wanted.Count) > BulkChange)
            {
                ShowList(new ObservableCollection<PerformanceRow>(Wanted));

                return;
            }

            for (int Index = 0; Index < Wanted.Count; Index++)
            {
                PerformanceRow Row = Wanted[Index];

                if (Index < Shown.Count && ReferenceEquals(Shown[Index], Row)) continue;

                int At = -1;

                for (int Later = Index + 1; Later < Shown.Count; Later++)
                    if (ReferenceEquals(Shown[Later], Row)) { At = Later; break; }

                // A grouped view handles Move badly, so there the row is taken out and put back instead.
                if (At >= 0 && Grouping == PerformanceGrouping.None) Shown.Move(At, Index);
                else
                {
                    if (At >= 0) Shown.RemoveAt(At);

                    Shown.Insert(Index, Row);
                }
            }

            while (Shown.Count > Wanted.Count)
                Shown.RemoveAt(Shown.Count - 1);
        }

        private void ShowList(ObservableCollection<PerformanceRow> List)
        {
            Shown = List;
            InstanceList.ItemsSource = Shown;

            ICollectionView View = CollectionViewSource.GetDefaultView(Shown);

            View.GroupDescriptions.Clear();

            if (Grouping != PerformanceGrouping.None) View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PerformanceRow.Group)));
        }

        private void GroupBy_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsInitialized || GroupByBox.SelectedIndex < 0 || (int)Grouping == GroupByBox.SelectedIndex) return;

            Grouping = (PerformanceGrouping)GroupByBox.SelectedIndex;

            try { AccountManager.General?.Set(GroupingSetting, Grouping.ToString()); AccountManager.SaveSettings(); }
            catch (Exception x) { Program.Logger.Error($"Could not save the Performance page's grouping: {x.Message}"); }

            ShowList(new ObservableCollection<PerformanceRow>());

            RefreshRows();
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

        private List<Account> SelectedAccounts() => InstanceList.SelectedItems.Cast<PerformanceRow>().Where(Row => Row.Account != null).Select(Row => Row.Account).ToList();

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
            // Only highlighted rows are edited. Falling back to every ticked account gave settings meant for one account to all of them.
            List<Account> Selected = NeedSelection();

            if (Selected == null) return;

            PerformanceActions.EditAccounts(Selected, Window.GetWindow(this));

            RefreshRows();
        }

        private void Enable_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(true);
        private void Disable_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(false);
        private void Advanced_Click(object sender, RoutedEventArgs e) => EditSelected();
        private void Default_Click(object sender, RoutedEventArgs e) => PerformanceActions.EditDefault(Window.GetWindow(this));

        // With rows highlighted it restarts those that need it; otherwise every one that needs it.
        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Targets = SelectedAccounts().Where(Owner => Rows.TryGetValue(Owner.RobloxId, out PerformanceRow Row) && Row.NeedsRestart).ToList();

            if (Targets.Count == 0) Targets = Shown.Where(Row => Row.NeedsRestart && Row.Account != null).Select(Row => Row.Account).ToList();

            PerformanceActions.RestartToApply(Targets);

            RefreshRows();
        }

        // The same restart as the button, for the highlighted rows: only clients that started with older settings are restarted.
        private void RestartSelected_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Selected = NeedSelection();

            if (Selected == null) return;

            PerformanceActions.RestartToApply(Selected);

            RefreshRows();
        }

        private void Enabled_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is CheckBox Box) || !(Box.DataContext is PerformanceRow Row) || Row.Account == null || PerformanceManager.Store == null) return;

            PerformanceManager.Store.SetEnabled(Row.Account.RobloxId, Box.IsChecked == true);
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

        private void RunningOnly_Click(object sender, RoutedEventArgs e)
        {
            try { AccountManager.General?.Set(RunningOnlySetting, RunningOnlyBox.IsChecked == true ? "true" : "false"); AccountManager.SaveSettings(); }
            catch (Exception x) { Program.Logger.Error($"Could not save the Performance page's running-only filter: {x.Message}"); }

            RefreshRows();
        }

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

    public enum PerformanceGrouping
    {
        Preset,
        AccountGroup,
        None
    }

    /// <summary>
    /// A heading on the Performance page: a preset, or one of the Accounts page's groups. One instance per heading,
    /// so the list's grouping and the header's collapsed state stay together (the shared ListGroupItem style binds to them).
    /// </summary>
    public sealed class PerformanceGroup : INotifyPropertyChanged
    {
        private static readonly Dictionary<string, PerformanceGroup> Known = new Dictionary<string, PerformanceGroup>();

        private bool _IsCollapsed;

        private PerformanceGroup(string Title, int Order)
        {
            this.Title = Title;
            this.Order = Order;
        }

        public string Title { get; }

        /// <summary>Where the group sorts on the page.</summary>
        public int Order { get; private set; }

        public bool IsCollapsed
        {
            get => _IsCollapsed;
            set
            {
                if (_IsCollapsed == value) return;

                _IsCollapsed = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCollapsed)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public override string ToString() => Title;

        public static PerformanceGroup For(string Key, string Title, int Order)
        {
            if (!Known.TryGetValue(Key, out PerformanceGroup Group))
                Known[Key] = Group = new PerformanceGroup(Title, Order);

            Group.Order = Order; // an account group's place moves when groups are added or renamed

            return Group;
        }

        public static PerformanceGroup ForPreset(PerformancePreset Preset) => Preset switch
        {
            PerformancePreset.Main => For("p:main", "Main", 0),
            PerformancePreset.Balanced => For("p:balanced", "Balanced", 1),
            PerformancePreset.Custom => For("p:custom", "Custom", 2),
            PerformancePreset.Default => For("p:default", "Default settings", 3),
            PerformancePreset.Background => For("p:background", "Background", 4),
            _ => For("p:off", "Off (no limits)", 5)
        };

        public static PerformanceGroup Unmatched => For("unmatched", "Roblox windows not matched to an account", 1000000);

        /// <summary>The Accounts page's groups, in the order its list shows them (by name, so "1 Mains" before "2 Alts").</summary>
        public static PerformanceGroup ForAccountGroup(string Name, int Index) => For("g:" + (Name ?? string.Empty), GroupTitleConverter.Title(Name), Index);
    }

    /// <summary>The colour of each preset's badge. Picked to read on both the light and the dark theme.</summary>
    public static class PresetColors
    {
        private static readonly Dictionary<PerformancePreset, SolidColorBrush> Brushes = new Dictionary<PerformancePreset, SolidColorBrush>
        {
            [PerformancePreset.Main] = Make(0x2E, 0xA0, 0x43),
            [PerformancePreset.Balanced] = Make(0xD2, 0x99, 0x22),
            [PerformancePreset.Background] = Make(0x38, 0x8B, 0xFD),
            [PerformancePreset.Custom] = Make(0xA3, 0x71, 0xF7),
            [PerformancePreset.Default] = Make(0x1F, 0xA8, 0x9E),
            [PerformancePreset.Off] = Make(0x8B, 0x94, 0x9E)
        };

        public static readonly SolidColorBrush Unmatched = Make(0xE5, 0x53, 0x4B);

        public static SolidColorBrush For(PerformancePreset Preset) => Brushes.TryGetValue(Preset, out SolidColorBrush Brush) ? Brush : Brushes[PerformancePreset.Off];

        private static SolidColorBrush Make(byte R, byte G, byte B)
        {
            SolidColorBrush Brush = new SolidColorBrush(Color.FromRgb(R, G, B));

            Brush.Freeze();

            return Brush;
        }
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
            CommittedChanged = new PropertyChangedEventArgs(nameof(Committed)),
            SettingsChanged = new PropertyChangedEventArgs(nameof(Settings)),
            SettingsTipChanged = new PropertyChangedEventArgs(nameof(SettingsTip)),
            BadgeChanged = new PropertyChangedEventArgs(nameof(Badge)),
            LabelTipChanged = new PropertyChangedEventArgs(nameof(LabelTip)),
            GroupChanged = new PropertyChangedEventArgs(nameof(Group)),
            NeedsRestartChanged = new PropertyChangedEventArgs(nameof(NeedsRestart));

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Null for a Roblox window that no account could be matched to.</summary>
        public Account Account { get; private set; }

        /// <summary>What the account's limits are, in one line ("4 cores · Low · 10 FPS · muted").</summary>
        public string Settings => _Settings;
        public string SettingsTip => _SettingsTip;
        public Brush Badge => _Badge;
        public string LabelTip => _LabelTip;
        public PerformanceGroup Group => _Group;
        public bool NeedsRestart => _NeedsRestart;
        public bool CanToggle => Account != null;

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

        private string _Label, _Profile, _Status, _Cpu = string.Empty, _Ram = string.Empty, _Committed = string.Empty, _Settings = string.Empty, _SettingsTip, _LabelTip;
        private bool _Enabled, _NeedsRestart;
        private Brush _Badge;
        private PerformanceGroup _Group;
        private string ShownSettingsKey;
        private string ShownName, ShownPids;

        /// <param name="Instances">The account's running Roblox instances, or null when it has none.</param>
        public void Update(Account Owner, List<PerformanceInstanceInfo> Instances, PerformanceStore Store, PerformanceGrouping Grouping, Dictionary<string, int> GroupOrder)
        {
            Account = Owner;
            IsRunning = Instances != null && Instances.Count > 0;

            bool On = Store.IsEnabled(Owner.RobloxId);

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

            PerformancePreset Preset = Store.GetPreset(Owner.RobloxId);

            SetBrush(PresetColors.For(Preset));

            // What the account would get once ticked, so an account that is off still shows its settings.
            PerformanceSettings Effective = Preset == PerformancePreset.Off ? Store.GetSettingsWhenOn(Owner.RobloxId) : Store.GetEffective(Owner.RobloxId, PerformanceManager.BackgroundRunning);
            string SettingsKey = Preset == PerformancePreset.Off ? "off:" + Effective?.Signature() : Effective?.Signature();
            int? LiveFps = Store.GetLiveFps(Owner.RobloxId, out _);

            if (LiveFps != null) SettingsKey += $"|{LiveFps}";

            if (SettingsKey != ShownSettingsKey)
            {
                ShownSettingsKey = SettingsKey;

                Set(ref _Settings, Preset == PerformancePreset.Off ? LiveFps == null ? "No limits" : $"Live {LiveFps} FPS limit only" : PerformancePresets.Describe(Effective) + (LiveFps == null ? "" : $" · live {LiveFps} FPS"), SettingsChanged);
                Set(ref _SettingsTip, Preset == PerformancePreset.Off
                    ? "Performance Mode is off for this account. Once ticked it would use:\n" + string.Join("\n", PerformancePresets.Details(Effective))
                    : string.Join("\n", PerformancePresets.Details(Effective)), SettingsTipChanged);
            }

            Set(ref _LabelTip, $"{(AccountManager.State.HideUsernames ? Name : string.IsNullOrEmpty(Owner.Alias) ? Owner.Username : $"{Owner.Username} ({Owner.Alias})")}\nGroup: {GroupTitleConverter.Title(Owner.Group)}" +
                               (Store.IsMain(Owner.RobloxId) ? "\nMarked as the main account" : ""), LabelTipChanged);

            PerformanceGroup NewGroup = Grouping == PerformanceGrouping.AccountGroup ? PerformanceGroup.ForAccountGroup(Owner.Group, GroupOrder.TryGetValue(Owner.Group ?? string.Empty, out int Order) ? Order : 0) : PerformanceGroup.ForPreset(Preset);

            if (!ReferenceEquals(_Group, NewGroup))
            {
                _Group = NewGroup;
                PropertyChanged?.Invoke(this, GroupChanged);
            }

            bool Restart = IsRunning && Instances.Any(Instance => Instance.NeedsRestart);

            if (_NeedsRestart != Restart)
            {
                _NeedsRestart = Restart;
                PropertyChanged?.Invoke(this, NeedsRestartChanged);
            }

            // An account that is off still says which settings it would use once ticked.
            Set(ref _Profile,
                Preset == PerformancePreset.Off ? PerformancePresets.Name(Store.GetPresetWhenOn(Owner.RobloxId))
                : Store.IsMain(Owner.RobloxId) && Preset == PerformancePreset.Main ? "Main account"
                : (Preset == PerformancePreset.Main || Preset == PerformancePreset.Background) && Store.IsAutomatic(Owner.RobloxId) ? PerformancePresets.Name(Preset) + " (auto)"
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

        /// <summary>For a Roblox window that no account could be matched to.</summary>
        public void UpdateUnmatched(PerformanceInstanceInfo Instance)
        {
            Account = null;
            IsRunning = true;
            Rank = 0;

            Set(ref _Label, $"{Instance.Pid} (unknown account)", LabelChanged);
            Set(ref _LabelTip, "Performance Mode cannot limit this window because it does not know which account it belongs to.\nRelaunching the account from the manager fixes this.", LabelTipChanged);
            Set(ref _Profile, "Unknown", ProfileChanged);
            Set(ref _Settings, "No limits", SettingsChanged);
            Set(ref _SettingsTip, null, SettingsTipChanged);
            Set(ref _Status, Instance.Status, StatusChanged);
            Set(ref _Cpu, $"{Instance.CpuPercent:0.0}%", CpuChanged);
            Set(ref _Ram, $"{Instance.RamMB:N0} MB", RamChanged);
            Set(ref _Committed, $"{Instance.CommittedMB:N0} MB", CommittedChanged);

            SetBrush(PresetColors.Unmatched);

            _Group = PerformanceGroup.Unmatched;
            _NeedsRestart = false;
        }

        private void SetBrush(Brush Value)
        {
            if (ReferenceEquals(_Badge, Value)) return;

            _Badge = Value;
            PropertyChanged?.Invoke(this, BadgeChanged);
        }

        private void Set(ref string Field, string Value, PropertyChangedEventArgs Changed)
        {
            if (Field == Value) return;

            Field = Value;
            PropertyChanged?.Invoke(this, Changed);
        }
    }
}
