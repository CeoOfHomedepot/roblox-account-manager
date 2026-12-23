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

            try { return HandleState(Name, Value, Reply) || HandleNotify(Name, Value, From, Reply) || HandleStats(Name, Value, Reply) || HandlePanel(Name, Value, Reply) || HandleServers(Name, Value, Reply) || HandleTellManager(Name, Value, Reply); }
            catch (Exception x)
            {
                Program.Logger.Error($"Account Control: {Username}'s {Name} failed: {x}");
                Reply(false, "Account Control could not handle that request.", null);
                return true;
            }
        }

        #region Nexus:SaveState, GetState, ClearState

        // The account's id, so its progress follows it when it is renamed. The / cannot be in either.
        private string StateKey(string Name) => $"{(LinkedAccount != null ? LinkedAccount.UserID.ToString() : Username.ToLowerInvariant())}/{Name}";

        private bool HandleState(string Command, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command != "State.Save" && Command != "State.Get" && Command != "State.Clear") return false;

            string Name = Value("Name") ?? "", Json = Value("Value");
            string Wrong = Name.Length == 0 ? null : NexusServer.NameProblem(Name, "The name");

            if (Wrong == null && Command == "State.Save") Wrong = NexusJson.Problem(Json);
            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            string Key = StateKey(Name);

            if (Command == "State.Get")
            {
                NexusStore.Entry Found = NexusServer.States.Get(Key);

                Reply(true, null, Found == null ? null : new Dictionary<string, object> { ["Value"] = new JRaw(Found.Json) });
                return true;
            }

            if (Json != null && Command == "State.Save" && NexusServer.States.Get(Key) == null && NexusServer.States.List(StateKey("")).Count >= NexusServer.MaxStatesEach)
                Wrong = $"An account can save at most {NexusServer.MaxStatesEach} things. Clear one first.";

            Wrong ??= NexusServer.States.Set(Key, Command == "State.Save" ? Json : null, null, null, out _, out _);
            Reply(Wrong == null, Wrong, null);

            return true;
        }

        internal bool OwnsState(string Key) => Key.StartsWith(StateKey(""), StringComparison.Ordinal);

        #endregion
    }

    public static partial class NexusServer
    {
        internal const int MaxStatesEach = 20;

        /// <summary>Where each account's script was (Nexus:SaveState), so it can go on after a crash. Goes when the account is removed from Account Control.</summary>
        internal static readonly NexusStore States = new NexusStore(Path.Combine(Program.DataFolder, "AccountControlState.json"), "the progress scripts saved", 5000, 8 * 1024 * 1024);
    }
}
