using Newtonsoft.Json;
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

        internal AccountGroup(string Name, bool Collapsed)
        {
            this.Name = Name;

            _IsCollapsed = Collapsed;
        }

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
            try
            {
                HashSet<string> Existing = new HashSet<string>(AccountManager.AccountsList.Where(Row => Row != null).Select(Row => Row.Group ?? string.Empty), StringComparer.Ordinal);

                if (Existing.Count > 0)
                {
                    Load().IntersectWith(Existing);

                    foreach (string Gone in Known.Keys.Where(Name => !Existing.Contains(Name)).ToList())
                        Known.Remove(Gone);
                }
            }
            catch (InvalidOperationException) { } // the account list changed on another thread mid-read; the next save tidies up

            AccountManager.General.Set(Setting, Load().Count == 0 ? null : JsonConvert.SerializeObject(Load().OrderBy(Name => Name, StringComparer.Ordinal), Formatting.None));
            AccountManager.SaveSettings();
        }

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
        /// Moves a group to just before or after another. Shown is every group name there is, in the order they are shown now;
        /// the whole order is saved, so the groups stay where they are when one is added later.
        /// </summary>
        public static bool MoveGroup(string Moved, string Target, bool After, IEnumerable<string> Shown)
        {
            Moved = Moved ?? string.Empty;
            Target = Target ?? string.Empty;

            if (string.Equals(Moved, Target, StringComparison.Ordinal)) return false;

            List<string> Names = Shown.Select(Name => Name ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();

            // Groups that exist on the other tab keep their place in the saved order too.
            LoadOrder();

            foreach (string Kept in Order)
                if (!Names.Contains(Kept)) Names.Add(Kept);

            Names.Sort(Compare);

            if (!Names.Remove(Moved) || !Names.Contains(Target)) return false;

            Names.Insert(Names.IndexOf(Target) + (After ? 1 : 0), Moved);

            // Forget groups that no longer exist, so a group made later under an old name starts at the end.
            try
            {
                HashSet<string> Existing = new HashSet<string>(AccountManager.AccountsList.Where(Row => Row != null).Select(Row => Row.Group ?? string.Empty), StringComparer.Ordinal);

                if (Existing.Count > 0) Names.RemoveAll(Name => !Existing.Contains(Name));
            }
            catch (InvalidOperationException) { } // the account list changed on another thread mid-read; tidied up on the next move

            Order = Names;
            Rank = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < Order.Count; i++) Rank[Order[i]] = i;

            if (AccountManager.General != null)
            {
                AccountManager.General.Set(OrderSetting, JsonConvert.SerializeObject(Order, Formatting.None));
                AccountManager.SaveSettings();
            }

            return true;
        }

        #endregion
    }

    /// <summary>Groups the account list by <see cref="AccountGroup"/>.</summary>
    public sealed class AccountGroupDescription : GroupDescription
    {
        public override object GroupNameFromItem(object Item, int Level, CultureInfo Culture) => AccountGroups.For((Item as Account)?.Group);
    }
}
