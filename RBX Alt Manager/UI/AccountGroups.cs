using Newtonsoft.Json;
using RBX_Alt_Manager.Hive;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// A group of accounts as the list shows it: its name, and whether its accounts are folded away under its header.
    /// The list groups by these rather than by the bare name, so each header can bind to its own group's state.
    /// </summary>
    public sealed class AccountGroup : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs CollapsedChanged = new PropertyChangedEventArgs(nameof(IsCollapsed));

        private bool _IsCollapsed;

        internal AccountGroup(string Name, bool Collapsed) => (this.Name, _IsCollapsed) = (Name, Collapsed);

        /// <summary>The group as stored on its accounts; empty for accounts without one.</summary>
        public string Name { get; }

        public string Title => GroupTitleConverter.Title(Name);

        /// <summary>While set, only the group's header is shown. It stays that way, across restarts too, until it is cleared again.</summary>
        public bool IsCollapsed
        {
            get => _IsCollapsed;
            set
            {
                if (_IsCollapsed == value) return;

                _IsCollapsed = value;

                PropertyChanged?.Invoke(this, CollapsedChanged);

                AccountGroups.OnCollapsedChanged(this);
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>
    /// Every account group the list has shown, and which of them are collapsed. The collapsed ones are kept in the settings file.
    /// Only used from the interface thread.
    /// </summary>
    public static class AccountGroups
    {
        private const string Setting = "CollapsedGroups"; // in [General]: a JSON array of group names, since a name can hold any character

        private static readonly Dictionary<string, AccountGroup> Known = new Dictionary<string, AccountGroup>(StringComparer.Ordinal);

        private static HashSet<string> Collapsed;
        private static bool Batching;

        /// <summary>Raised when a group is collapsed or expanded.</summary>
        public static event Action<AccountGroup> Changed;

        /// <summary>The one instance for a group name, so the list's grouping and the headers all share its state.</summary>
        public static AccountGroup For(string Name)
        {
            Name = Name ?? string.Empty;

            if (!Known.TryGetValue(Name, out AccountGroup Group))
                Known[Name] = Group = new AccountGroup(Name, Load().Contains(Name));

            return Group;
        }

        /// <summary>Collapses or expands several groups, saving once.</summary>
        public static void SetCollapsed(IEnumerable<string> Names, bool Collapse)
        {
            Batching = true;

            try
            {
                foreach (string Name in Names.ToList())
                    For(Name).IsCollapsed = Collapse;
            }
            finally { Batching = false; }

            Save();
        }

        internal static void OnCollapsedChanged(AccountGroup Group)
        {
            if (Group.IsCollapsed) Load().Add(Group.Name);
            else Load().Remove(Group.Name);

            if (!Batching) Save();

            Changed?.Invoke(Group);
        }

        private static HashSet<string> Load()
        {
            if (Collapsed != null) return Collapsed;

            Collapsed = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                string Stored = AccountManager.General?.Get(Setting);

                if (!string.IsNullOrEmpty(Stored))
                    foreach (string Name in JsonConvert.DeserializeObject<string[]>(Stored) ?? new string[0])
                        Collapsed.Add(Name ?? string.Empty);
            }
            catch (Exception x) { Program.Logger.Error($"Could not read the collapsed groups from the settings: {x.Message}"); } // a hand-edited value; start with everything expanded

            return Collapsed;
        }

        // Written straight away, so the state survives however the app is closed.
        private static void Save()
        {
            if (AccountManager.General == null) return;

            // Forget groups that no longer exist, so a group made later under an old name does not start out collapsed.
            HashSet<string> Existing = GroupsInUse();

            if (Existing.Count > 0)
            {
                Load().IntersectWith(Existing);

                foreach (string Gone in Known.Keys.Where(Name => !Existing.Contains(Name)).ToList())
                    Known.Remove(Gone);
            }

            AccountManager.General.Set(Setting, Load().Count == 0 ? null : JsonConvert.SerializeObject(Load().OrderBy(Name => Name, StringComparer.Ordinal), Formatting.None));
            AccountManager.SaveSettings();
        }

        /// <summary>Every group there is, on either tab, also of accounts just removed: an undo may put those back.</summary>
        internal static HashSet<string> GroupsInUse() => AccountManager.AccountsAndRemoved().Where(Row => Row != null).Select(Row => Row.Group ?? string.Empty).ToHashSet(StringComparer.Ordinal);

        #region One of each name

        // Two groups must never go by the same name: scripts, rules and script settings know a group by what it is called on screen,
        // which leaves out the number in front and, for scripts, capitals. So whatever is about to use a name asks here first.

        /// <summary>Whether this is the group of the accounts that were put in none. There is always one, on the Accounts tab.</summary>
        internal static bool IsDefault(string Name) => string.Equals(GroupTitleConverter.Title(Name), "Default", StringComparison.OrdinalIgnoreCase);

        private static string Key(string Name) => GroupTitleConverter.Title(Name).Trim().ToUpperInvariant();

        /// <summary>The group there is that goes by this name, as it is stored on its accounts, or null. Except: groups that are about to give up their name. Any thread.</summary>
        internal static string Find(string Name, ICollection<string> Except = null)
        {
            Name ??= string.Empty;

            HashSet<string> Existing = GroupsInUse();

            if (Existing.Contains(Name) && Except?.Contains(Name) != true) return Name;

            string Wanted = Key(Name);

            return Existing.Where(Each => Except?.Contains(Each) != true && Key(Each) == Wanted).OrderBy(Each => Each, StringComparer.Ordinal).FirstOrDefault();
        }

        /// <summary>Puts accounts that are about to be added into the groups there are, where theirs go by the same name, and into one where two of theirs do. Any thread.</summary>
        internal static void Unify(IEnumerable<Account> Adding)
        {
            HashSet<string> Existing = GroupsInUse();
            Dictionary<string, string> Named = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string Each in Existing.OrderBy(Each => Each, StringComparer.Ordinal)) Named.TryAdd(Key(Each), Each);

            foreach (Account Each in Adding)
                if (!Existing.Contains(Each.Group ?? string.Empty) && !Named.TryAdd(Key(Each.Group), Each.Group ?? string.Empty)) Each.Group = Named[Key(Each.Group)];
        }

        #endregion

        #region Order

        // The order the groups are shown in, set by dragging a group's header. Until a group is first dragged there is none,
        // and the groups are shown by name, as they always were. A group that is not in the order yet (a new one) comes after
        // those that are, by name among themselves.

        private const string OrderSetting = "GroupOrder"; // in [General]: a JSON array of group names, first shown first

        private static List<string> Order;
        private static Dictionary<string, int> Rank;

        private static Dictionary<string, int> LoadOrder()
        {
            if (Rank != null) return Rank;

            Order = new List<string>();

            try
            {
                string Stored = AccountManager.General?.Get(OrderSetting);

                if (!string.IsNullOrEmpty(Stored))
                    foreach (string Name in JsonConvert.DeserializeObject<string[]>(Stored) ?? new string[0])
                        if (!Order.Contains(Name ?? string.Empty)) Order.Add(Name ?? string.Empty);
            }
            catch (Exception x) { Program.Logger.Error($"Could not read the group order from the settings: {x.Message}"); } // a hand-edited value; fall back to by name

            Rank = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < Order.Count; i++) Rank[Order[i]] = i;

            return Rank;
        }

        /// <summary>Compares two group names in the order the list shows the groups.</summary>
        public static int Compare(string Left, string Right)
        {
            Left = Left ?? string.Empty;
            Right = Right ?? string.Empty;

            if (string.Equals(Left, Right, StringComparison.Ordinal)) return 0;

            Dictionary<string, int> Ranks = LoadOrder();

            bool HasLeft = Ranks.TryGetValue(Left, out int LeftRank), HasRight = Ranks.TryGetValue(Right, out int RightRank);

            if (HasLeft && HasRight) return LeftRank.CompareTo(RightRank);
            if (HasLeft != HasRight) return HasLeft ? -1 : 1;

            return string.Compare(Left, Right, StringComparison.CurrentCulture);
        }

        /// <summary>
        /// Moves a group to just before or after another. The order of every group there is, on either tab, is saved, so they
        /// stay where they are when one is added later; one that no longer exists is forgotten, so a group made later under
        /// its name starts at the end.
        /// </summary>
        public static bool MoveGroup(string Moved, string Target, bool After)
        {
            Moved = Moved ?? string.Empty;
            Target = Target ?? string.Empty;

            if (string.Equals(Moved, Target, StringComparison.Ordinal)) return false;

            List<string> Names = GroupsInUse().ToList();

            Names.Sort(Compare);

            if (!Names.Remove(Moved) || !Names.Contains(Target)) return false;

            Names.Insert(Names.IndexOf(Target) + (After ? 1 : 0), Moved);

            Order = Names;

            SaveOrder();

            return true;
        }

        private static void SaveOrder()
        {
            Rank = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < Order.Count; i++) Rank[Order[i]] = i;

            if (AccountManager.General == null) return;

            AccountManager.General.Set(OrderSetting, JsonConvert.SerializeObject(Order, Formatting.None));
            AccountManager.SaveSettings();
        }

        #endregion

        #region Renaming

        /// <summary>
        /// Gives a group a name that no other group has. Its accounts and everything kept by its name go along: its place in the
        /// list, the tab it is on, whether it is collapsed or hidden, and its script settings and rules in Account Control.
        /// </summary>
        public static void Rename(string Old, string New)
        {
            Old = Old ?? string.Empty;

            List<Account> Moving = In(Old);

            if (Moving.Count == 0 || string.IsNullOrEmpty(New) || Old == New) return;

            ScriptSettings.CopyGroup(Old, New); // before the accounts: a running script never sees a moment without its group's values
            Rules.SwitchOffLeftFor(New);

            foreach (Account Each in Moving) Each.Group = New;

            AccountTabs.GroupRenamed(Old, New);

            // On disk before the rest: with the old name there after a crash, a hidden group would turn up on the main list
            AccountManager.RequestSave(true);
            AccountManager.FlushAccounts();

            LoadOrder();

            if (Order.Contains(Old) || Order.Contains(New)) // New: left from a group that is gone
            {
                Order.Remove(New);

                if (Order.IndexOf(Old) is int At and >= 0) Order[At] = New;

                SaveOrder();
            }

            HashSet<string> Folded = Load();

            Folded.Remove(New);
            if (Folded.Remove(Old)) Folded.Add(New);

            Known.Remove(Old);
            Known.Remove(New); // made anew with the state it has now

            Save();
            HiddenAccounts.GroupRenamed(Old, New);

            ScriptSettings.ForgetGroup(Old);
            Rules.GroupRenamed(Old, New);

            AccountManager.RaiseAccountsChanged();
        }

        /// <summary>Puts every account of a group into another one that exists, whose own settings and tab then count for them. None that was hidden turns up on the main list.</summary>
        public static void Merge(string From, string Into)
        {
            List<Account> Moving = In(From ?? string.Empty);
            List<Account> Unseen = Moving.Where(HiddenAccounts.IsHidden).ToList();

            foreach (Account Each in Moving) Each.Group = Into;

            HiddenAccounts.KeepHidden(Unseen);

            AccountManager.RaiseAccountsChanged();
            AccountManager.RequestSave();
        }

        // Accounts just removed too: an undo puts them back with the others
        private static List<Account> In(string Name) => AccountManager.AccountsAndRemoved().Where(Row => Row != null && (Row.Group ?? string.Empty) == Name).ToList();

        #endregion
    }

    /// <summary>Groups the account list by <see cref="AccountGroup"/>.</summary>
    public sealed class AccountGroupDescription : GroupDescription
    {
        public override object GroupNameFromItem(object Item, int Level, CultureInfo Culture) => AccountGroups.For((Item as Account)?.Group);
    }
}
