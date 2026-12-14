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
    }

    /// <summary>Groups the account list by <see cref="AccountGroup"/>.</summary>
    public sealed class AccountGroupDescription : GroupDescription
    {
        public override object GroupNameFromItem(object Item, int Level, CultureInfo Culture) => AccountGroups.For((Item as Account)?.Group);
    }
}
