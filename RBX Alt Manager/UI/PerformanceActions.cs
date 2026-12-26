using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// What the interface can do to Performance Mode: turn it on or off for accounts and open the settings editor.
    /// Every entry point (the Performance page, the Accounts page's sidebar card) goes through these, so they all behave the same.
    /// </summary>
    public static class PerformanceActions
    {
        public const string Caption = "Performance Mode";

        /// <summary>An account's name as the interface shows it: its username, or its alias (or a masked name) while usernames are hidden.</summary>
        public static string DisplayName(Account Owner) => AccountManager.DisplayName(Owner);

        /// <summary>"12345 (Username)" for a running account, just the name otherwise.</summary>
        public static string InstanceLabel(Account Owner, IEnumerable<int> Pids)
        {
            string PidText = Pids == null ? string.Empty : string.Join(", ", Pids);

            return PidText.Length > 0 ? $"{PidText} ({DisplayName(Owner)})" : DisplayName(Owner);
        }

        public static void SetEnabled(IEnumerable<Account> Accounts, bool Enabled)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null || Accounts == null) return;

            foreach (Account Owner in Accounts)
                Store.SetEnabled(Owner.RobloxId, Enabled);

            PerformanceManager.SettingsChanged();
        }

        /// <summary>
        /// Opens Advanced Settings for the given accounts: the one editor behind the Performance page's button, menu and
        /// double-click, the Accounts page and the sidebar card. Saving gives them their own settings and switches them to
        /// the Custom preset, turning Performance Mode on for accounts that had it off; "Use default settings" switches them
        /// to the Default preset the same way.
        /// </summary>
        public static void EditAccounts(List<Account> Accounts, Window Owner)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null || Accounts == null || Accounts.Count == 0) return;

            ILookup<long, int> Pids = PerformanceManager.Snapshot().ToLookup(Instance => Instance.AccountId, Instance => Instance.Pid);
            List<string> Names = Accounts.Select(Selected => InstanceLabel(Selected, Pids[Selected.RobloxId])).ToList();
            string Editing = string.Join(", ", Names.Take(3)) + (Names.Count > 3 ? $" and {Names.Count - 3} more" : "");

            bool AnyCustom = Accounts.Any(Selected => Store.HasCustom(Selected.RobloxId));

            PerformanceSettingsDialog Editor = new PerformanceSettingsDialog("Advanced settings", Editing, Store.GetSettings(Accounts[0].RobloxId).Clone(), AnyCustom);

            Show(Editor, Owner);

            if (Editor.Outcome == PerformanceEditOutcome.Cancelled) return;

            foreach (Account Selected in Accounts)
            {
                if (Editor.Outcome != PerformanceEditOutcome.Saved)
                {
                    // "Use default settings": drop the account's own values and use the default profile. Dropping them
                    // alone sent it to Off (or to Background while a main account is marked).
                    Store.SetCustom(Selected.RobloxId, null);
                    Store.SetPreset(Selected.RobloxId, PerformancePreset.Default);

                    continue;
                }

                Store.SetCustom(Selected.RobloxId, Editor.Settings.Clone());

                // Values edited by hand are no longer any of the fixed presets.
                Store.SetPreset(Selected.RobloxId, PerformancePreset.Custom);
            }

            PerformanceManager.SettingsChanged();
        }

        /// <summary>Opens the settings editor for the default profile, used by every account without its own settings.</summary>
        public static void EditDefault(Window Owner)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null) return;

            // Accounts on a preset (Main, Balanced, Background) do not use the default settings, which is easy to miss once a main account is marked.
            List<Account> All;

            try { All = AccountManager.ListedAccounts?.ToList() ?? new List<Account>(); } catch (System.InvalidOperationException) { All = new List<Account>(); }

            int UsingDefault = All.Count(Each => Store.GetPreset(Each.RobloxId) == PerformancePreset.Default);
            int OnPreset = All.Count(Each => Store.GetPreset(Each.RobloxId) is PerformancePreset.Main or PerformancePreset.Balanced or PerformancePreset.Background);

            string Editing = $"Used by accounts on the Default preset: {UsingDefault} right now.";

            if (OnPreset > 0) Editing += $" {OnPreset} account{(OnPreset == 1 ? " is" : "s are")} on Main, Balanced or Background and {(OnPreset == 1 ? "is" : "are")} not changed by this; pick Default for an account in the Accounts page's sidebar to give it these settings.";

            PerformanceSettingsDialog Editor = new PerformanceSettingsDialog("Default settings", Editing, Store.Default.Clone(), false);

            Show(Editor, Owner);

            if (Editor.Outcome != PerformanceEditOutcome.Saved) return;

            lock (Store) Store.Default = Editor.Settings;

            PerformanceManager.SettingsChanged();
        }

        /// <summary>
        /// Restarts the accounts' running Roblox and joins the same server again, so an FPS cap or graphics change takes effect.
        /// The one restart behind the Performance page's button and menu and the sidebar card: only instances that started
        /// with settings their account no longer has are restarted.
        /// </summary>
        public static void RestartToApply(List<Account> Accounts)
        {
            if (Accounts == null || Accounts.Count == 0) return;

            HashSet<long> Ids = new HashSet<long>(Accounts.Select(Each => Each.RobloxId));
            List<PerformanceInstanceInfo> Running = PerformanceManager.Snapshot().Where(Each => !Each.Unmatched && Ids.Contains(Each.AccountId) && Each.NeedsRestart).ToList();

            if (Running.Count == 0)
            {
                MessageBox.Show("None of these accounts' Roblox needs a restart: they are not running, or already run with their current FPS cap and graphics.",
                    Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            int Rejoinable = Running.Count(Each => Each.CanRejoin);

            if (Rejoinable == 0)
            {
                MessageBox.Show("These Roblox windows were not launched from the manager since it was opened, so it does not know which server to put them back in.\n\nClose them and launch the accounts again to apply the new FPS cap and graphics.",
                    Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            string Names = string.Join(", ", Accounts.Where(Each => Running.Any(Instance => Instance.AccountId == Each.RobloxId && Instance.CanRejoin)).Select(DisplayName).Take(5));

            if (MessageBox.Show($"Close and rejoin the same server for {Rejoinable} Roblox window{(Rejoinable == 1 ? "" : "s")} ({Names}{(Rejoinable > 5 ? ", ..." : "")})?\n\nRoblox only reads the FPS cap and graphics level while starting, so this is how a change reaches a running game.",
                    Caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            (int _, int Skipped) = PerformanceManager.RestartToApply(Ids, true);

            if (Skipped > 0)
                MessageBox.Show($"{Skipped} window{(Skipped == 1 ? " was" : "s were")} not launched from the manager since it was opened, so {(Skipped == 1 ? "it was" : "they were")} left running. Relaunch {(Skipped == 1 ? "it" : "them")} to apply the change.",
                    Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>Asks before marking a main account, since that moves every account without a preset of its own to Background.</summary>
        public static bool ConfirmMain(Account Target)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null || Target == null) return false;

            List<Account> All;

            try { All = AccountManager.ListedAccounts?.ToList() ?? new List<Account>(); } catch (System.InvalidOperationException) { All = new List<Account>(); }

            // Accounts put on the Main preset by hand also go back to automatic (see PerformanceStore.SetMain): only one account keeps the main cores.
            List<Account> Moving = All.Where(Each => Each.RobloxId != Target.RobloxId && Store.GetPreset(Each.RobloxId) != PerformancePreset.Background
                                                     && (Store.IsAutomatic(Each.RobloxId) || Store.GetPreset(Each.RobloxId) == PerformancePreset.Main)).ToList();

            if (Moving.Count == 0) return true;

            string Names = string.Join(", ", Moving.Select(DisplayName).Take(6)) + (Moving.Count > 6 ? $" and {Moving.Count - 6} more" : "");

            return MessageBox.Show($"Marking {DisplayName(Target)} as the main account also switches {Moving.Count} other account{(Moving.Count == 1 ? "" : "s")} to the Background preset " +
                                   $"(low priority, 10 FPS, lowest graphics and textures, no anti-aliasing or grass, muted, minimized), because {(Moving.Count == 1 ? "it has" : "they have")} no preset of {(Moving.Count == 1 ? "its" : "their")} own:\n\n{Names}\n\n" +
                                   "To keep an account as it is, pick a preset for it in the sidebar (Default uses the Performance tab's default settings). Continue?",
                                   Caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        private static void Show(PerformanceSettingsDialog Editor, Window Owner)
        {
            Editor.Owner = Owner ?? Ui.ActiveWindow;

            if (Editor.Owner == null) Editor.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Editor.ShowDialog();
        }
    }
}
