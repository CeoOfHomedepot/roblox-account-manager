using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Which accounts are kept off the main account list, for when the screen is being shared. They are listed on the
    /// Accounts page's Hidden tab instead, and left out of the Dashboard's figures. The Performance page still lists them.
    /// An account is hidden either on its own (Account.Hidden, saved with the account) or because its whole group is:
    /// a hidden group also hides the accounts that are moved into it later. Hidden groups are kept in the settings file.
    /// Only used from the interface thread.
    /// </summary>
    public static class HiddenAccounts
    {
        private const string Setting = "HiddenGroups"; // in [General]: a JSON array of group names, since a name can hold any character

        private static HashSet<string> Groups;

        private static string GroupOf(Account Row) => Row.Group ?? string.Empty;

        public static bool IsHidden(Account Row) => Row != null && (Row.Hidden || IsGroupHidden(Row.Group));

        public static bool IsGroupHidden(string Name) => Load().Contains(Name ?? string.Empty);

        /// <summary>Hides accounts one by one. The rest of their groups stay where they are.</summary>
        public static void Hide(IEnumerable<Account> Accounts)
        {
            foreach (Account Row in Accounts.ToList())
                Row.Hidden = true;

            Commit(false);
        }

        /// <summary>
        /// Shows accounts again. Only these come back: when one of them is in a hidden group, the others in that group are
        /// hidden one by one instead and the group itself stops being hidden.
        /// </summary>
        public static void Unhide(IEnumerable<Account> Accounts)
        {
            HashSet<Account> Shown = new HashSet<Account>(Accounts.Where(Row => Row != null));
            List<string> Opened = Shown.Select(GroupOf).Distinct().Where(IsGroupHidden).ToList();

            if (Opened.Count > 0)
            {
                foreach (Account Other in Snapshot())
                    if (!Shown.Contains(Other) && Opened.Contains(GroupOf(Other)))
                        Other.Hidden = true;

                Load().ExceptWith(Opened);
            }

            foreach (Account Row in Shown)
                Row.Hidden = false;

            Commit(Opened.Count > 0);
        }

        /// <summary>Hides whole groups: every account in them, and any account that joins them later.</summary>
        public static void HideGroups(IEnumerable<string> Names)
        {
            foreach (string Name in Names.ToList())
                Load().Add(Name ?? string.Empty);

            Commit(true);
        }

        /// <summary>Shows whole groups again, including the accounts in them that were hidden one by one.</summary>
        public static void UnhideGroups(IEnumerable<string> Names)
        {
            HashSet<string> Shown = new HashSet<string>(Names.Select(Name => Name ?? string.Empty), StringComparer.Ordinal);

            Load().ExceptWith(Shown);

            foreach (Account Row in Snapshot())
                if (Shown.Contains(GroupOf(Row)))
                    Row.Hidden = false;

            Commit(true);
        }

        /// <summary>
        /// For accounts that were just moved to another group from the Hidden tab: the ones that left a hidden group for
        /// one that is not hidden would turn up on the main list, so they are hidden one by one instead.
        /// </summary>
        public static void KeepHidden(IEnumerable<Account> Accounts)
        {
            bool Any = false;

            foreach (Account Row in Accounts.ToList())
                if (Row != null && !IsHidden(Row))
                {
                    Row.Hidden = true;

                    Any = true;
                }

            if (Any) Commit(false);
        }

        /// <summary>For <see cref="AccountGroups.Rename"/>, once the accounts have the new name: the group stays hidden, or shown.</summary>
        internal static void GroupRenamed(string Old, string New)
        {
            bool Stale = Load().Remove(New); // left from a group that is gone

            if (Load().Remove(Old)) Load().Add(New);
            else if (!Stale) return;

            Save();
        }

        /// <summary>Forgets groups that no longer exist, before the user makes one that may have the name of one. Not for accounts that are imported: what was hidden must not turn up again with them.</summary>
        internal static void ForgetGone()
        {
            if (Trim()) Save();
        }

        // Accounts just removed too: an undo puts them back on the tab they were on
        private static IEnumerable<Account> Snapshot() => AccountManager.AccountsAndRemoved().Where(Row => Row != null);

        private static void Commit(bool GroupsChanged)
        {
            if (GroupsChanged) Save();

            AccountManager.RequestSave();
            AccountManager.RaiseAccountsChanged();
        }

        private static HashSet<string> Load()
        {
            if (Groups != null) return Groups;

            HashSet<string> Read = new HashSet<string>(StringComparer.Ordinal);

            if (AccountManager.General == null) return Read; // the settings are not open yet: nothing is known to be hidden, and it is asked again later

            try
            {
                string Stored = AccountManager.General.Get(Setting);

                if (!string.IsNullOrEmpty(Stored))
                    foreach (string Name in JsonConvert.DeserializeObject<string[]>(Stored) ?? new string[0])
                        Read.Add(Name ?? string.Empty);
            }
            catch (Exception x) { Program.Logger.Error($"Could not read the hidden groups from the settings: {x.Message}"); } // a hand-edited value; start with no group hidden

            return Groups = Read;
        }

        // So a group made later under an old name does not start out hidden. True if there was one to forget.
        private static bool Trim()
        {
            HashSet<string> Existing = new HashSet<string>(Snapshot().Select(GroupOf), StringComparer.Ordinal);

            return Existing.Count > 0 && Load().RemoveWhere(Name => !Existing.Contains(Name)) > 0;
        }

        // Written straight away, so a group is still hidden however the app is closed.
        private static void Save()
        {
            if (AccountManager.General == null) return;

            Trim();

            AccountManager.General.Set(Setting, Load().Count == 0 ? null : JsonConvert.SerializeObject(Load().OrderBy(Name => Name, StringComparer.Ordinal), Formatting.None));
            AccountManager.SaveSettings();
        }
    }
}
