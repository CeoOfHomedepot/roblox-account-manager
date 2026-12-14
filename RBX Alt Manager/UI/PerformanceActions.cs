using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// What the interface can do to Performance Mode: turn it on or off for accounts and open the settings editor.
    /// Shared by the Performance page and the account list's right-click menu.
    /// </summary>
    public static class PerformanceActions
    {
        public const string Caption = "Performance Mode";

        /// <summary>An account's name as the interface shows it: its username, or its alias (or a masked name) while usernames are hidden.</summary>
        public static string DisplayName(Account Owner)
        {
            if (!AccountManager.State.HideUsernames) return Owner.Username;
            if (!string.IsNullOrEmpty(Owner.Alias)) return Owner.Alias;

            return (Owner.Username.Length > 2 ? Owner.Username.Substring(0, 2) : "") + "****";
        }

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
                Store.SetEnabled(Owner.UserID, Enabled);

            PerformanceManager.SettingsChanged();
        }

        /// <summary>Opens Advanced Settings for the given accounts. Saving gives them their own settings and switches them to the Custom preset.</summary>
        /// <param name="TurnOn">Also switch accounts that have Performance Mode off. Without it they keep the new values for when they are ticked.</param>
        public static void EditAccounts(List<Account> Accounts, Window Owner, bool TurnOn = false)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null || Accounts == null || Accounts.Count == 0) return;

            ILookup<long, int> Pids = PerformanceManager.Snapshot().ToLookup(Instance => Instance.UserID, Instance => Instance.Pid);
            List<string> Names = Accounts.Select(Selected => InstanceLabel(Selected, Pids[Selected.UserID])).ToList();
            string Editing = string.Join(", ", Names.Take(3)) + (Names.Count > 3 ? $" and {Names.Count - 3} more" : "");

            bool AnyCustom = Accounts.Any(Selected => Store.HasCustom(Selected.UserID));

            PerformanceSettingsDialog Editor = new PerformanceSettingsDialog("Advanced settings", Editing, Store.GetSettings(Accounts[0].UserID).Clone(), AnyCustom);

            Show(Editor, Owner);

            if (Editor.Outcome == PerformanceEditOutcome.Cancelled) return;

            foreach (Account Selected in Accounts)
            {
                if (Editor.Outcome != PerformanceEditOutcome.Saved) { Store.SetCustom(Selected.UserID, null); continue; }

                bool WasOn = Store.IsEnabled(Selected.UserID);

                Store.SetCustom(Selected.UserID, Editor.Settings.Clone());

                // Values edited by hand are no longer any of the fixed presets.
                if (TurnOn || WasOn) Store.SetPreset(Selected.UserID, PerformancePreset.Custom);
            }

            PerformanceManager.SettingsChanged();
        }

        /// <summary>Opens the settings editor for the default profile, used by every account without its own settings.</summary>
        public static void EditDefault(Window Owner)
        {
            PerformanceStore Store = PerformanceManager.Store;

            if (Store == null) return;

            PerformanceSettingsDialog Editor = new PerformanceSettingsDialog("Default settings", "Used by every account without its own settings.", Store.Default.Clone(), false);

            Show(Editor, Owner);

            if (Editor.Outcome != PerformanceEditOutcome.Saved) return;

            lock (Store) Store.Default = Editor.Settings;

            PerformanceManager.SettingsChanged();
        }

        private static void Show(PerformanceSettingsDialog Editor, Window Owner)
        {
            Editor.Owner = Owner ?? Ui.ActiveWindow;

            if (Editor.Owner == null) Editor.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Editor.ShowDialog();
        }
    }
}
