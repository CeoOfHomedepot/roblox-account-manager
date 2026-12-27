using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Hive;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RBX_Alt_Manager.UI
{
    /// <summary>A tab of the account list that the user made. Null stands for the Accounts tab wherever one of these is asked for.</summary>
    public sealed class AccountTab
    {
        internal AccountTab(string Name) => this.Name = Name;

        public string Name { get; internal set; }

        /// <summary>The groups on it, as stored on their accounts.</summary>
        internal readonly HashSet<string> Groups = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// The tabs the user made for the account list. A tab holds whole groups, and a group is on one tab only: everything else in
    /// the app knows a group by its name alone, so the same name on two tabs would be one group to all of it. An account
    /// that is moved without the rest of its group therefore goes into a group of the tab's own (see <see cref="LandingGroup"/>).
    /// Groups on none of these tabs are on the Accounts tab, and so is always the default group, which new accounts go into.
    /// Hidden accounts are on the Hidden tab whatever tab their group is on (see <see cref="HiddenAccounts"/>).
    /// Kept in the settings file. Only used from the interface thread.
    /// </summary>
    public static class AccountTabs
    {
        public const int Most = 10, LongestName = 30;
        public const string MainName = "Accounts", HiddenName = "Hidden";

        private const string Setting = "AccountTabs"; // in [General]: a JSON array of { Name, Groups }, in the order they are shown

        private static List<AccountTab> Tabs;

        /// <summary>A tab was made, renamed, moved or deleted.</summary>
        public static event Action Changed;

        public static IReadOnlyList<AccountTab> All => Load();

        public static string TitleOf(AccountTab Tab) => Tab?.Name ?? MainName;

        /// <summary>The tab a group is on.</summary>
        public static AccountTab Of(string Group)
        {
            Group ??= string.Empty;

            foreach (AccountTab Each in Load())
                if (Each.Groups.Contains(Group)) return Each;

            return null;
        }

        #region The tabs

        /// <summary>What is wrong with a name for a tab, or null. Itself: the tab that is being renamed.</summary>
        public static string Problem(string Name, AccountTab Itself = null)
        {
            if (string.IsNullOrWhiteSpace(Name)) return "Give the tab a name.";
            if (Name.Length > LongestName) return $"That name has {Name.Length} characters, and at most {LongestName} fit.";
            if (Same(Name, MainName) || Same(Name, HiddenName) || Load().Any(Each => Each != Itself && Same(Each.Name, Name))) return $"There already is a tab \"{Name}\".";

            return null;
        }

        private static bool Same(string One, string Other) => string.Equals(One, Other, StringComparison.OrdinalIgnoreCase);

        public static AccountTab Add(string Name)
        {
            if (Load().Count >= Most || Problem(Name) != null) return null;

            AccountTab Made = new AccountTab(Name);

            Load().Add(Made);
            Save();
            Changed?.Invoke();

            return Made;
        }

        public static void Rename(AccountTab Tab, string Name)
        {
            if (!Load().Contains(Tab) || Tab.Name == Name || Problem(Name, Tab) != null) return;

            Tab.Name = Name;

            Save();
            Changed?.Invoke();
        }

        /// <summary>Moves a tab to a place among the others the user made.</summary>
        public static void Move(AccountTab Tab, int To)
        {
            int From = Load().IndexOf(Tab);

            To = Math.Clamp(To, 0, Math.Max(0, Load().Count - 1));

            if (From < 0 || From == To) return;

            Load().RemoveAt(From);
            Load().Insert(To, Tab);

            Save();
            Changed?.Invoke();
        }

        /// <summary>Deletes a tab. Its groups are on the Accounts tab from then on; no account is touched.</summary>
        public static void Delete(AccountTab Tab)
        {
            if (!Load().Remove(Tab)) return;

            Save();
            Changed?.Invoke();
            AccountManager.RaiseAccountsChanged();
        }

        #endregion

        #region What is on them

        /// <summary>
        /// Moves accounts to a tab. A group all of whose accounts go along keeps its name and all that is kept by it; hidden ones
        /// that were not chosen go along too, still hidden. The others leave their group for the tab's <see cref="LandingGroup"/>.
        /// </summary>
        public static void MoveAccounts(IReadOnlyCollection<Account> Moving, AccountTab To)
        {
            (List<string> Whole, List<Account> Loose) = Plan(Moving, To);

            if (Whole.Count == 0 && Loose.Count == 0) return;

            string Landing = Loose.Count > 0 ? LandingGroup(To, Whole) : null;

            if (Landing != null && !AccountGroups.GroupsInUse().Contains(Landing)) // a new one: nothing kept by the name of a group that is gone counts for it
            {
                HiddenAccounts.ForgetGone();
                Rules.SwitchOffLeftFor(Landing);
                ScriptSettings.ForgetGroup(Landing);
            }

            foreach (Account Each in Loose) Each.Group = Landing;
            foreach (string Each in Whole) Put(Each, To);
            if (Landing != null) Put(Landing, To);

            Save();
            AccountManager.RaiseAccountsChanged();
            if (Loose.Count > 0) AccountManager.RequestSave();
        }

        /// <summary>The group that <see cref="MoveAccounts"/> would put accounts into because the rest of their own stays behind; null when each keeps its group.</summary>
        public static string NewGroupFor(IReadOnlyCollection<Account> Moving, AccountTab To)
        {
            (List<string> Whole, List<Account> Loose) = Plan(Moving, To);

            return Loose.Count > 0 ? LandingGroup(To, Whole) : null;
        }

        private static (List<string> Whole, List<Account> Loose) Plan(IReadOnlyCollection<Account> Moving, AccountTab To)
        {
            HashSet<Account> Chosen = new HashSet<Account>(Moving.Where(Row => Row != null));
            HashSet<string> Split = AccountManager.AccountsSnapshot().Where(Row => Row != null && !Chosen.Contains(Row) && !HiddenAccounts.IsHidden(Row)).Select(GroupOf).ToHashSet(StringComparer.Ordinal);
            List<string> Whole = new List<string>();
            List<Account> Loose = new List<Account>();

            foreach (IGrouping<string, Account> Each in Chosen.GroupBy(GroupOf))
            {
                if (Of(Each.Key) == To) continue; // there already

                if (AccountGroups.IsDefault(Each.Key) || Split.Contains(Each.Key)) Loose.AddRange(Each);
                else Whole.Add(Each.Key);
            }

            return (Whole, Loose);
        }

        /// <summary>
        /// The group on a tab for accounts that come without theirs: the default group on the Accounts tab, elsewhere one called
        /// like the tab. Coming: groups that are being moved to it. Never a group of another tab or a hidden one: a number is added to the name until it is neither.
        /// </summary>
        private static string LandingGroup(AccountTab Tab, List<string> Coming)
        {
            if (Tab == null)
            {
                string Usual = AccountGroups.Find("Default") ?? "Default";

                if (!HiddenAccounts.IsGroupHidden(Usual) || !AccountGroups.GroupsInUse().Contains(Usual)) return Usual;
            }

            for (int Number = 1; ; Number++)
            {
                string Name = Number == 1 ? TitleOf(Tab) : $"{TitleOf(Tab)} {Number}", There = AccountGroups.Find(Name);

                if (AccountGroups.IsDefault(Name) || (There != null && HiddenAccounts.IsGroupHidden(There))) continue;
                if (There == null || Of(There) == Tab || Coming.Contains(There)) return There ?? Name;
            }
        }

        /// <summary>A group was just made, on this tab. Its accounts have its name already.</summary>
        public static void GroupMade(string Group, AccountTab On)
        {
            if (Of(Group) == On) return;

            Put(Group, On);
            Save();
        }

        /// <summary>For <see cref="AccountGroups.Rename"/>, once the accounts have the new name: the group stays on its tab.</summary>
        internal static void GroupRenamed(string Old, string New)
        {
            AccountTab On = Of(Old), Stale = Of(New); // New: left from a group that is gone

            if (On == null && Stale == null) return;

            Put(Old, null);
            Put(New, On);
            Save();
        }

        /// <summary>Forgets groups that no longer exist, so one that is made later under an old name does not turn up on that tab.</summary>
        internal static void ForgetGone()
        {
            if (Trim()) Save();
        }

        private static void Put(string Group, AccountTab On)
        {
            foreach (AccountTab Each in Load()) Each.Groups.Remove(Group);

            if (On != null && Load().Contains(On) && !AccountGroups.IsDefault(Group)) On.Groups.Add(Group);
        }

        private static string GroupOf(Account Row) => Row.Group ?? string.Empty;

        #endregion

        private static List<AccountTab> Load()
        {
            if (Tabs != null) return Tabs;

            List<AccountTab> Read = new List<AccountTab>();

            if (AccountManager.General == null) return Read; // the settings are not open yet: asked again later

            Tabs = Read;

            try
            {
                string Stored = AccountManager.General.Get(Setting);

                using JsonTextReader Text = new JsonTextReader(new System.IO.StringReader(string.IsNullOrEmpty(Stored) ? "[]" : Stored)) { DateParseHandling = DateParseHandling.None }; // a name can look like a date

                foreach (JObject Each in JArray.Load(Text).OfType<JObject>())
                {
                    string Name = (Each["Name"] as JValue)?.Value as string;

                    if (Read.Count >= Most || Problem(Name) != null) continue; // hand-edited: its groups are on the Accounts tab

                    AccountTab Tab = new AccountTab(Name);

                    foreach (JValue Group in (Each["Groups"] as JArray ?? new JArray()).OfType<JValue>())
                        if (Group.Value is string Its && !AccountGroups.IsDefault(Its) && Of(Its) == null) Tab.Groups.Add(Its);

                    Read.Add(Tab);
                }
            }
            catch (JsonException x) { Program.Logger.Error($"Could not read the account tabs from the settings: {x.Message}"); } // a hand-edited value

            return Tabs;
        }

        private static bool Trim()
        {
            HashSet<string> Existing = AccountGroups.GroupsInUse();

            return Existing.Count > 0 && Load().Sum(Each => Each.Groups.RemoveWhere(Group => !Existing.Contains(Group))) > 0;
        }

        // Written straight away, as the groups are
        private static void Save()
        {
            if (AccountManager.General == null) return;

            Trim();

            AccountManager.General.Set(Setting, Load().Count == 0 ? null : JsonConvert.SerializeObject(Load().Select(Each => new { Each.Name, Groups = Each.Groups.OrderBy(Name => Name, StringComparer.Ordinal) }), Formatting.None));
            AccountManager.SaveSettings();
        }
    }
}
