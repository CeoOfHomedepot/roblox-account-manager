using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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
        private void Restart_Click(object sender, RoutedEventArgs e) => Model.RestartToApply();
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

        // No Main choice here: the Main preset comes with the main-account mark (IsMain), so only one account can have it.
        public bool IsDefaultPreset { get => AllUse(PerformancePreset.Default); set { if (value) Choose(PerformancePreset.Default); } }
        public bool IsBalancedPreset { get => AllUse(PerformancePreset.Balanced); set { if (value) Choose(PerformancePreset.Balanced); } }
        public bool IsBackgroundPreset { get => AllUse(PerformancePreset.Background); set { if (value) Choose(PerformancePreset.Background); } }
        public bool IsCustomPreset { get => AllUse(PerformancePreset.Custom); set { if (value) Choose(PerformancePreset.Custom); } }

        public bool IsMain
        {
            get => CanMarkMain && Store.IsMain(Targets[0].RobloxId);
            set
            {
                if (!CanMarkMain || value == IsMain) return;

                if (value && !PerformanceActions.ConfirmMain(Targets[0]))
                {
                    Ui.Post(() => Refresh(true)); // puts the tick back

                    return;
                }

                Store.SetMain(Targets[0].RobloxId, value);

                PerformanceManager.SettingsChanged();
            }
        }

        /// <summary>The number shown while the live FPS limit is off, and used when it is turned on.</summary>
        private int PendingLiveFps = 10;

        private IEnumerable<Account> LiveFpsTargets => HasSelection ? Targets.Where(Target => Store.GetLiveFps(Target.RobloxId, out _) != null) : Enumerable.Empty<Account>();

        /// <summary>A selected account has a live FPS limit.</summary>
        public bool AnyLiveFps => LiveFpsTargets.Any();

        /// <summary>Null when only some of the selected accounts have a live FPS limit; a click then turns it off for all of them.</summary>
        public bool? IsLiveFpsOn
        {
            get => !AnyLiveFps ? false : LiveFpsTargets.Count() == Targets.Count ? true : null;
            set
            {
                if (!HasSelection || value == null || value == IsLiveFpsOn) return;

                PendingLiveFps = (int)LiveFpsValue; // turning it off keeps the number for the next time

                foreach (Account Target in Targets)
                {
                    Store.GetLiveFps(Target.RobloxId, out bool WhileFocused);
                    Store.SetLiveFps(Target.RobloxId, value == true ? PendingLiveFps : null, WhileFocused);
                }

                PerformanceManager.SettingsChanged();
            }
        }

        /// <summary>The first number found among the selected accounts. Changes only those that have a limit.</summary>
        public decimal LiveFpsValue
        {
            get => LiveFpsTargets.Select(Target => Store.GetLiveFps(Target.RobloxId, out _)).FirstOrDefault() ?? PendingLiveFps;
            set
            {
                if (LiveFpsTargets.All(Target => Store.GetLiveFps(Target.RobloxId, out _) == value)) return;

                foreach (Account Target in LiveFpsTargets)
                {
                    Store.GetLiveFps(Target.RobloxId, out bool WhileFocused);
                    Store.SetLiveFps(Target.RobloxId, (int)value, WhileFocused);
                }

                PerformanceManager.SettingsChanged();
            }
        }

        /// <summary>Of those that have a limit.</summary>
        public bool LiveFpsWhileFocused
        {
            get => AnyLiveFps && LiveFpsTargets.All(Target => Store.GetLiveFps(Target.RobloxId, out bool WhileFocused) != null && WhileFocused);
            set
            {
                if (value == LiveFpsWhileFocused) return;

                foreach (Account Target in LiveFpsTargets) Store.SetLiveFps(Target.RobloxId, Store.GetLiveFps(Target.RobloxId, out _), value);

                PerformanceManager.SettingsChanged();
            }
        }

        /// <summary>True when a selected account has a preset picked by hand, which "Back to automatic" would drop.</summary>
        public bool CanReset => HasSelection && Targets.Any(Target => !Store.IsAutomatic(Target.RobloxId));

        public string Status { get; private set; } = "Select an account to choose its preset.";

        /// <summary>A second line for things the status cannot say, or null to leave it out.</summary>
        public string Note { get; private set; }

        /// <summary>Every limit the selected account gets, one per line; for several accounts, which of them is on which preset.</summary>
        public string Breakdown { get; private set; }

        /// <summary>The preset's badge colour, so the sidebar matches the Performance page.</summary>
        public Brush Badge { get; private set; } = PresetColors.For(PerformancePreset.Off);

        public string PresetName { get; private set; }

        /// <summary>A selected account's running Roblox started with an FPS cap or graphics level that has since changed.</summary>
        public bool NeedsRestart { get; private set; }

        public void Show(IEnumerable<Account> Accounts)
        {
            Targets = Accounts?.ToList() ?? new List<Account>();

            Refresh(true);
        }

        /// <summary>Re-reads the store. Bound controls are only told when something they show has changed.</summary>
        public void Refresh(bool Force = false)
        {
            string Line = "Select an account to choose its preset.", Extra = null, Detail = null, Name = null;
            PerformancePreset Shown = PerformancePreset.Off;
            bool Restart = false;

            if (Store == null) Line = "Performance Mode is not available.";
            else if (Targets.Count > 0)
            {
                HashSet<long> Ids = new HashSet<long>(Targets.Select(Target => Target.RobloxId));

                Restart = PerformanceManager.Snapshot().Any(Instance => !Instance.Unmatched && Ids.Contains(Instance.AccountId) && Instance.NeedsRestart);
            }

            if (Store != null && Targets.Count == 1)
            {
                Describe(Targets[0], out Line, out Extra, out Detail);

                Shown = Store.GetPreset(Targets[0].RobloxId);
                Name = PresetLabel(Targets[0]);
            }
            else if (Store != null && Targets.Count > 1)
            {
                List<IGrouping<PerformancePreset, Account>> Used = Targets.GroupBy(Target => Store.GetPreset(Target.RobloxId)).OrderBy(Group => PerformanceGroup.ForPreset(Group.Key).Order).ToList();

                Line = Used.Count == 1 ? $"{Targets.Count} accounts, all on {PerformancePresets.Name(Used[0].Key)}" : $"{Targets.Count} accounts on {Used.Count} different presets";
                Extra = "Picking a preset sets it for all of them.";

                if (AnyLiveFps) Extra += $" The live FPS limit is on for {LiveFpsTargets.Count()} of {Targets.Count}, at {string.Join(", ", LiveFpsTargets.Select(Target => Store.GetLiveFps(Target.RobloxId, out _)).Distinct().Order())} FPS.";

                // Who is on what, so settings meant for some of them are not given to the others by mistake.
                Detail = string.Join("\n", Used.Select(Group =>
                    $"{PerformancePresets.Name(Group.Key)} ({Group.Count()}): {string.Join(", ", Group.Select(PerformanceActions.DisplayName).Take(6))}{(Group.Count() > 6 ? $" and {Group.Count() - 6} more" : "")}"));

                if (Used.Count == 1) { Shown = Used[0].Key; Name = PerformancePresets.Name(Shown); }
                else Name = "Mixed";
            }

            string State = Store == null ? Line : $"{Line}|{PerformanceManager.BackgroundRunning}|{Extra}|{Detail}|{Restart}|{CanReset}|{IsMain}|{string.Join(",", Targets.Select(Target => (int)Store.GetPreset(Target.RobloxId)))}|{IsLiveFpsOn}|{LiveFpsValue}|{LiveFpsWhileFocused}";

            if (!Force && State == LastState) return;

            LastState = State;
            Status = Line;
            Note = Extra;
            Breakdown = Detail;
            PresetName = Name;
            Badge = Name == "Mixed" ? PresetColors.For(PerformancePreset.Off) : PresetColors.For(Shown);
            NeedsRestart = Restart;

            PropertyChanged?.Invoke(this, Everything);
        }

        private string PresetLabel(Account Target)
        {
            PerformancePreset Preset = Store.GetPreset(Target.RobloxId);

            if (Store.IsMain(Target.RobloxId) && Preset == PerformancePreset.Main) return "Main account";
            if (Preset == PerformancePreset.Background && Store.IsAutomatic(Target.RobloxId)) return "Background (automatic)";

            return PerformancePresets.Name(Preset);
        }

        private void Describe(Account Target, out string Line, out string Extra, out string Detail)
        {
            PerformancePreset Preset = Store.GetPreset(Target.RobloxId);
            // The main preset only keeps off the background cores while something is running on them, and the line says which it is doing now.
            PerformanceSettings Settings = Store.GetEffective(Target.RobloxId, PerformanceManager.BackgroundRunning);
            bool Automatic = Store.IsAutomatic(Target.RobloxId) && Preset == PerformancePreset.Background;

            Line = Preset == PerformancePreset.Off
                ? "Off: no limits"
                : $"{PerformancePresets.Name(Preset)}{(Automatic ? " (automatic)" : "")}: {PerformancePresets.Describe(Settings)}";

            if (Store.GetLiveFps(Target.RobloxId, out _) is int LiveFps) Line = Preset == PerformancePreset.Off ? $"Off: only the live limit of {LiveFps} FPS" : $"{Line} · live {LiveFps} FPS";

            Extra = null;

            Detail = Preset == PerformancePreset.Off
                ? "Once turned on it would use:\n" + string.Join("\n", PerformancePresets.Details(Store.GetSettingsWhenOn(Target.RobloxId)))
                : string.Join("\n", PerformancePresets.Details(Settings));

            if (Automatic) Extra = $"On Background because {PerformanceActions.DisplayName(Target)} has no preset of its own and another account is marked as main. Pick a preset to change that.";

            List<PerformanceInstanceInfo> Running = PerformanceManager.Snapshot().Where(Instance => Instance.AccountId == Target.RobloxId).ToList();

            if (Running.Count > 0)
            {
                string RunningLine = $"Running (PID {string.Join(", ", Running.Select(Instance => Instance.Pid))}): {string.Join(" | ", Running.Select(Instance => Instance.Status).Distinct())}.";

                Extra = Extra == null ? RunningLine : $"{Extra} {RunningLine}";
            }

            if (Preset == PerformancePreset.Main && Settings != null && !Settings.LimitCores && PerformancePresets.CoreCount >= 2)
            {
                string Reserve = $"Keeps {PerformancePresets.MainCoreCount(Store.MainCoreShare)} of {PerformancePresets.CoreCount} cores to itself once a background account is running.";

                Extra = Extra == null ? Reserve : $"{Extra} {Reserve}";
            }
        }

        private bool AllUse(PerformancePreset Preset) => HasSelection && Targets.All(Target => Store.GetPreset(Target.RobloxId) == Preset);

        private void Choose(PerformancePreset Preset)
        {
            if (!HasSelection || AllUse(Preset)) return;

            // Custom with nothing set by hand yet has no values to use, so the editor opens to collect them.
            if (Preset == PerformancePreset.Custom && Targets.Any(Target => !Store.HasCustom(Target.RobloxId)))
            {
                Edit(Ui.ActiveWindow);

                Refresh(true); // puts the tick back where it was if the editor was cancelled

                return;
            }

            foreach (Account Target in Targets)
                Store.SetPreset(Target.RobloxId, Preset);

            PerformanceManager.SettingsChanged();
        }

        public void Edit(Window Owner)
        {
            if (HasSelection) PerformanceActions.EditAccounts(Targets.ToList(), Owner);
        }

        public void RestartToApply()
        {
            if (HasSelection) PerformanceActions.RestartToApply(Targets.ToList());
        }

        public void Reset()
        {
            if (!HasSelection) return;

            foreach (Account Target in Targets)
                Store.SetPreset(Target.RobloxId, null);

            PerformanceManager.SettingsChanged();
        }
    }
}
