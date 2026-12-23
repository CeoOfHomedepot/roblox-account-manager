using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // What an account's script may ask for itself, whether or not the account works with others.
    public partial class ControlledAccount
    {
        /// <summary>Handles those commands and always answers. Returns false when the name is not one.</summary>
        private bool HandleOwn(string Name, Func<string, string> Value, NexusConnection From)
        {
            Action<bool, string, Dictionary<string, object>> Reply = Answering(Value, From);

            try { return HandleState(Name, Value, Reply) || HandleNotify(Name, Value, From, Reply) || HandleStats(Name, Value, Reply) || HandlePanel(Name, Value, Reply) || HandleServers(Name, Value, Reply) || HandleTellManager(Name, Value, Reply) || HandleLibrary(Name, Value, Reply) || HandleError(Name, Value, Reply) || HandleSettings(Name, Value, From, Reply); }
            catch (Exception x)
            {
                Program.Logger.Error($"Account Control: {Username}'s {Name} failed: {x}");
                Reply(false, "Account Control could not handle that request.", null);
                return true;
            }
        }

        #region Nexus:SaveState, GetState, ClearState

        private string StateKey(string Name) => NexusServer.StateKey(LinkedAccount, Username) + Name;

        private bool HandleState(string Command, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command != "State.Save" && Command != "State.Get" && Command != "State.Clear") return false;

            string Name = Value("Name") ?? "", Json = Value("Value");
            string Wrong = Name.Length == 0 ? null : NexusServer.NameProblem(Name, "The name");

            if (Wrong == null && Command == "State.Save") Wrong = NexusJson.Problem(Json);
            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            NexusServer.States.Load(); // a client can be back before Account Control has read it at its start

            string Key = StateKey(Name);

            // What scripts saved may already have been written for the last time: never say something is kept that will not be
            if (Program.Closed && Command != "State.Get") { Reply(false, "The account manager is closing.", null); return true; }

            if (Command == "State.Get")
            {
                NexusStore.Entry Found = NexusServer.States.Get(Key);

                Reply(true, null, Found == null ? null : new Dictionary<string, object> { ["Value"] = new JRaw(Found.Json) });
                return true;
            }

            // The same again (a script that saves every second while nothing happens): nothing to write to the disk
            if (Command == "State.Save" && NexusServer.States.Get(Key) is NexusStore.Entry Before && Before.Json == Json && Before.Kept) { Reply(true, null, null); return true; }

            if (Command == "State.Save")
            {
                List<KeyValuePair<string, NexusStore.Entry>> Others = NexusServer.States.List(StateKey("")).Where(Each => Each.Key != Key).ToList();

                if (Others.Count >= NexusServer.MaxStatesEach) Wrong = $"An account can save at most {NexusServer.MaxStatesEach} things. Clear one first.";
                else if (Others.Sum(Each => Each.Value.Json.Length) + Json.Length > NexusServer.MaxStateLengthEach) Wrong = $"An account can save at most {NexusServer.MaxStateLengthEach / 1024} KB in all. Clear something first."; // or a few accounts could fill it for everyone
            }

            bool Kept = true;

            Wrong ??= NexusServer.States.Set(Key, Command == "State.Save" ? Json : null, null, null, out _, out _, out Kept);

            // It is in memory, and tried again by itself: but "saved" is only said of what a crash would not take
            if (Wrong == null && !Kept) Wrong = NexusServer.NotKept;

            Reply(Wrong == null, Wrong, null);

            return true;
        }

        internal bool OwnsState(string Key) => Key.StartsWith(StateKey(""), StringComparison.Ordinal);

        #endregion
    }

    public static partial class NexusServer
    {
        internal const int MaxStatesEach = 20, MaxStateLengthEach = 256 * 1024;

        /// <summary>
        /// How the keys of what an account saved begin. By its id, so its progress follows it when it is renamed; by its name while
        /// the id is not known (0 for all of those). The @ and the / cannot be in a name.
        /// </summary>
        internal static string StateKey(Account Owner, string Username) => Owner?.UserID > 0 ? $"{Owner.UserID}/" : $"@{Username?.ToLowerInvariant()}/";

        /// <summary>These accounts were removed from the app for good: what their scripts saved and showed, and what was set for them alone, goes too, unless one was signed in to again. Any thread.</summary>
        internal static void ForgetStates(IEnumerable<Account> Gone)
        {
            HashSet<string> Keys = Gone.Select(Each => StateKey(Each, Each.Username)).ToHashSet();

            Keys.ExceptWith(AccountManager.AccountsSnapshot().Select(Each => StateKey(Each, Each.Username)));

            if (Keys.Count == 0) return;

            ScriptSettings.ForgetAccounts(Keys);
            States.Load(); // Account Control may never have been started
            States.RemoveWhere(Key => Keys.Contains(Key.Substring(0, Key.IndexOf('/') + 1)));
            StatDays.Forget(Keys.Contains);
        }

        /// <summary>Where each account's script was (Nexus:SaveState), so it can go on after a crash. Goes when the account is removed from Account Control or from the app.</summary>
        internal static readonly NexusStore States = new NexusStore(Path.Combine(Program.DataFolder, "AccountControlState.json"), "the progress scripts saved", 5000, 8 * 1024 * 1024);

        /// <summary>Forgets what was saved, and the last week of figures, for accounts that were removed from the account list, not here: nothing else would, and it would take up room for good.</summary>
        private static void ForgetStatesOfRemoved()
        {
            Account[] Listed = AccountManager.AccountsAndRemoved();

            if (Listed.Length == 0) return; // more likely a list that could not be read

            HashSet<string> Known = Listed.Select(Each => StateKey(Each, Each.Username)).ToHashSet();

            lock (Accounts) Known.UnionWith(Accounts.Select(Each => StateKey(Each.LinkedAccount, Each.Username)));

            States.RemoveWhere(Key => !Known.Contains(Key.Substring(0, Key.IndexOf('/') + 1)));
            StatDays.Forget(Key => !Known.Contains(Key));
        }
    }
}
