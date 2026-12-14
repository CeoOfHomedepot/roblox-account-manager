using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The Performance card in the Accounts page's sidebar. It holds no settings of its own:
    /// it shows what <see cref="PerformanceManager.Store"/> says and writes changes straight back to it,
    /// so it and the Performance page can never disagree.
    /// </summary>
    public partial class PerformanceCard : UserControl
    {
        private readonly PerformanceCardModel Model = new PerformanceCardModel();
        private int RefreshPending;

        public PerformanceCard()
        {
            InitializeComponent();

            DataContext = Model;

            Loaded += (s, e) =>
            {
                PerformanceManager.Changed += QueueRefresh;
                PerformanceManager.Updated += QueueRefresh;

                Model.Refresh();
            };

            Unloaded += (s, e) =>
            {
                PerformanceManager.Changed -= QueueRefresh;
                PerformanceManager.Updated -= QueueRefresh;
            };
        }

        /// <summary>Points the card at the accounts selected in the list.</summary>
        public void Show(IEnumerable<Account> Accounts) => Model.Show(Accounts);

        // The manager reports from a background thread; one redraw covers however many reports arrive before it runs.
        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref RefreshPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RefreshPending, 0);

                if (IsLoaded) Model.Refresh();
            });
        }

        private void Edit_Click(object sender, RoutedEventArgs e) => Model.Edit(Window.GetWindow(this));
        private void Automatic_Click(object sender, RoutedEventArgs e) => Model.Reset();
    }

    /// <summary>
    /// What the Performance card binds to: the selected accounts' preset, the main-account mark and a line of status.
    /// Every property is read from the store when asked, and every setter saves to it.
    /// </summary>
    public sealed class PerformanceCardModel : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs Everything = new PropertyChangedEventArgs(string.Empty);

        public event PropertyChangedEventHandler PropertyChanged;

        private List<Account> Targets = new List<Account>();
        private string LastState;

        private static PerformanceStore Store => PerformanceManager.Store;

        public bool HasSelection => Store != null && Targets.Count > 0;
        public bool CanMarkMain => Store != null && Targets.Count == 1;

        public bool IsMainPreset { get => AllUse(PerformancePreset.Main); set { if (value) Choose(PerformancePreset.Main); } }
        public bool IsBalancedPreset { get => AllUse(PerformancePreset.Balanced); set { if (value) Choose(PerformancePreset.Balanced); } }
        public bool IsBackgroundPreset { get => AllUse(PerformancePreset.Background); set { if (value) Choose(PerformancePreset.Background); } }
        public bool IsCustomPreset { get => AllUse(PerformancePreset.Custom); set { if (value) Choose(PerformancePreset.Custom); } }

        public bool IsMain
        {
            get => CanMarkMain && Store.IsMain(Targets[0].UserID);
            set
            {
                if (!CanMarkMain || value == IsMain) return;

                Store.SetMain(Targets[0].UserID, value);

                PerformanceManager.SettingsChanged();
            }
        }

        /// <summary>True when a selected account has a preset picked by hand, which "Back to automatic" would drop.</summary>
        public bool CanReset => HasSelection && Targets.Any(Target => !Store.IsAutomatic(Target.UserID));

        public string Status { get; private set; } = "Select an account to choose its preset.";

        /// <summary>A second line for things the status cannot say, or null to leave it out.</summary>
        public string Note { get; private set; }

        public void Show(IEnumerable<Account> Accounts)
        {
            Targets = Accounts?.ToList() ?? new List<Account>();

            Refresh(true);
        }

        /// <summary>Re-reads the store. Bound controls are only told when something they show has changed.</summary>
        public void Refresh(bool Force = false)
        {
            string Line = "Select an account to choose its preset.", Extra = null;

            if (Store == null) Line = "Performance Mode is not available.";
            else if (Targets.Count == 1) Describe(Targets[0], out Line, out Extra);
            else if (Targets.Count > 1)
            {
                List<PerformancePreset> Used = Targets.Select(Target => Store.GetPreset(Target.UserID)).Distinct().ToList();

                Line = Used.Count == 1 ? $"{Targets.Count} accounts: {PerformancePresets.Name(Used[0])}" : $"{Targets.Count} accounts on different presets";
                Extra = "Picking a preset sets it for all of them.";
            }

            string State = Store == null ? Line : $"{Line}|{PerformanceManager.BackgroundRunning}|{Extra}|{CanReset}|{IsMain}|{string.Join(",", Targets.Select(Target => (int)Store.GetPreset(Target.UserID)))}";

            if (!Force && State == LastState) return;

            LastState = State;
            Status = Line;
            Note = Extra;

            PropertyChanged?.Invoke(this, Everything);
        }

        private void Describe(Account Target, out string Line, out string Extra)
        {
            PerformancePreset Preset = Store.GetPreset(Target.UserID);
            // The main preset only keeps off the background cores while something is running on them, and the line says which it is doing now.
            PerformanceSettings Settings = Store.GetEffective(Target.UserID, PerformanceManager.BackgroundRunning);
            bool Automatic = Store.IsAutomatic(Target.UserID) && Preset == PerformancePreset.Background;

            Line = Preset == PerformancePreset.Off
                ? "Off: no limits"
                : $"{PerformancePresets.Name(Preset)}{(Automatic ? " (automatic)" : "")}: {PerformancePresets.Describe(Settings)}";

            Extra = null;

            List<PerformanceInstanceInfo> Running = PerformanceManager.Snapshot().Where(Instance => Instance.UserID == Target.UserID).ToList();

            if (Running.Count > 0)
            {
                Extra = $"Running (PID {string.Join(", ", Running.Select(Instance => Instance.Pid))}): {string.Join(" | ", Running.Select(Instance => Instance.Status).Distinct())}.";

                if (Settings != null && (Settings.FpsCapOnLaunch || Settings.LowGraphicsOnLaunch))
                    Extra += " A changed FPS cap or graphics level applies at its next launch.";
            }

            if (Preset == PerformancePreset.Main && Settings != null && !Settings.LimitCores && PerformancePresets.CoreCount >= 2)
            {
                string Reserve = $"Keeps {PerformancePresets.MainCoreCount(Store.MainCoreShare)} of {PerformancePresets.CoreCount} cores to itself once a background account is running.";

                Extra = Extra == null ? Reserve : $"{Extra} {Reserve}";
            }
        }

        private bool AllUse(PerformancePreset Preset) => HasSelection && Targets.All(Target => Store.GetPreset(Target.UserID) == Preset);

        private void Choose(PerformancePreset Preset)
        {
            if (!HasSelection || AllUse(Preset)) return;

            // Custom with nothing set by hand yet has no values to use, so the editor opens to collect them.
            if (Preset == PerformancePreset.Custom && Targets.Any(Target => !Store.HasCustom(Target.UserID)))
            {
                Edit(Ui.ActiveWindow);

                Refresh(true); // puts the tick back where it was if the editor was cancelled

                return;
            }

            foreach (Account Target in Targets)
                Store.SetPreset(Target.UserID, Preset);

            PerformanceManager.SettingsChanged();
        }

        public void Edit(Window Owner)
        {
            if (HasSelection) PerformanceActions.EditAccounts(Targets.ToList(), Owner, true);
        }

        public void Reset()
        {
            if (!HasSelection) return;

            foreach (Account Target in Targets)
                Store.SetPreset(Target.UserID, null);

            PerformanceManager.SettingsChanged();
        }
    }
}
