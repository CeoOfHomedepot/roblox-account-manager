using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus.Shared: values every account that works with others can read, change and watch. Account Control keeps them, so
    // two accounts changing the same one never undo each other, and they are still there after a restart.
    public partial class ControlledAccount
    {
        /// <summary>Handles a "Hive.Shared.*" command. Returns false when the name is not one.</summary>
        private bool HandleShared(string Name, Func<string, string> Value, NexusConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (!Name.StartsWith("Hive.Shared.", StringComparison.Ordinal)) return false;

            string Key = Value("Key");

            if (Name == "Hive.Shared.All")
            {
                // Each value is still its own text here, put into the answer as it is
                Reply(true, null, new Dictionary<string, object> { ["Values"] = NexusServer.Shared.List(Key).ToDictionary(Each => Each.Key, Each => new JRaw(Each.Value.Json)) });
                return true;
            }

            if (Name == "Hive.Shared.Unwatch") { NexusServer.UnwatchShared(From, Key); Reply(true, null, null); return true; }

            string Wrong = NexusServer.NameProblem(Key, "The key", Name == "Hive.Shared.Watch");

            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            NexusStore.Entry Now = null;
            string Error = null;
            bool Conflict = false, Changed = false, Kept = true;

            switch (Name)
            {
                case "Hive.Shared.Get":
                    Now = NexusServer.Shared.Get(Key);
                    break;

                case "Hive.Shared.Set": // without a value it is taken away
                {
                    string Json = Value("Value");
                    long? IfVersion = null;

                    if (Value("IfVersion") is string Asked)
                    {
                        if (!long.TryParse(Asked, NumberStyles.None, CultureInfo.InvariantCulture, out long Version)) { Error = "IfVersion must be a version."; break; }

                        IfVersion = Version;
                    }

                    if (Json != null) Error = NexusJson.Problem(Json);

                    Changed = Error == null && !(Json == null && NexusServer.Shared.Get(Key) == null); // taking away what is not there changes nothing
                    Error ??= NexusServer.Shared.Set(Key, Json, Username, IfVersion, out Now, out Conflict, out Kept);
                    Changed &= Error == null;
                    break;
                }

                case "Hive.Shared.Add":
                    if (!double.TryParse(Value("Amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Amount) || !double.IsFinite(Amount)) { Error = "The amount must be a number."; break; }

                    Error = NexusServer.Shared.Add(Key, Amount, Username, out Now, out Kept);
                    Changed = Error == null;
                    break;

                case "Hive.Shared.Watch":
                    if (!InHive && Value("CanWait") != "true") { Error = WaitsForSwitches; break; } // a Nexus.lua that would take the answer without a value for "it was taken away"

                    Error = NexusServer.WatchShared(From, Key); // before looking the value up, so no change falls in between

                    if (Error == null && !InHive) // nothing of the value until it may read it
                    {
                        if (Value("Version") is string Had && Had != (NexusServer.Shared.Get(Key)?.Version ?? 0).ToString(CultureInfo.InvariantCulture)) NexusServer.TellLater(From, Key); // it changed while this client was away
                        if (InHive) NexusServer.TellWhatWaited(this); // turned on just now

                        Reply(true, null, new Dictionary<string, object> { ["Waiting"] = WaitsForSwitches });
                        return true;
                    }

                    if (Error == null && !Key.EndsWith('*')) Now = NexusServer.Shared.Get(Key);
                    break;

                default:
                    Reply(false, $"Unknown command {Name}.", null);
                    return true;
            }

            if (Changed) NexusServer.SharedChanged(Key);

            Dictionary<string, object> More = NexusServer.DescribeShared(Now);

            if (Conflict) More["Conflict"] = true;
            if (Changed && Name == "Hive.Shared.Set" && Value("IfVersion") == null) More.Remove("Value"); // the script has it: a large one is not sent back

            Reply(Error == null, Error ?? (Kept ? null : NexusServer.NotKept), More); // done for everyone, so it is no failure: the script hears that a crash could still take it

            return true;
        }
    }

    public static partial class NexusServer
    {
        internal const int MaxNameLength = 100;
        internal const string NotKept = "It could not be written to the disk. The account manager keeps trying.";

        /// <summary>The shared values. They stay in memory while Account Control is stopped.</summary>
        internal static readonly NexusStore Shared = new NexusStore(Path.Combine(Program.DataFolder, "AccountControlShared.json"), "the Account Control shared memory", 2000, 4 * 1024 * 1024);

        /// <summary>Why a script may not use this as a name (of a value, a channel, a list of jobs), or null when it may.</summary>
        internal static string NameProblem(string Name, string What, bool StarAtEnd = false)
        {
            if (string.IsNullOrWhiteSpace(Name)) return $"{What} is needed.";
            if (Name.Length > MaxNameLength) return $"{What} is too long (at most {MaxNameLength} characters).";
            if (Name.Any(char.IsControl)) return $"{What} may not hold line breaks or other control characters.";

            int Star = Name.IndexOf('*');

            return Star < 0 || (StarAtEnd && Star == Name.Length - 1) ? null : $"{What} may not hold a *{(StarAtEnd ? ", except at its end" : "")}.";
        }

        internal static Dictionary<string, object> DescribeShared(NexusStore.Entry Now)
        {
            Dictionary<string, object> About = new Dictionary<string, object> { ["Version"] = (Now?.Version ?? 0).ToString(CultureInfo.InvariantCulture) }; // as text: too long for a script's number

            if (Now != null)
            {
                About["Value"] = new JRaw(Now.Json);
                About["By"] = Now.By;
            }

            return About;
        }

        #region Watching

        private const int MaxWatchesEach = 100;
        private const int TellDelayMs = 50;

        private const int MaxDue = 4000; // twice the most keys there can be

        // Nothing is sent while it is held, and nothing else locked but the store, which never waits for this one
        private static readonly object WatchLock = new object();

        private sealed class Watch
        {
            public readonly HashSet<string> Keys = new HashSet<string>(), Beginnings = new HashSet<string>(); // whole keys, and beginnings of keys (watched as "Boss*")
            public readonly HashSet<string> Due = new HashSet<string>(); // changed, and not told yet: the connection is behind
            public Dictionary<string, long> Told = new Dictionary<string, long>(); // by key, which version it was told last time; only a round of telling uses it
        }

        private static readonly Dictionary<NexusConnection, Watch> Watches = new Dictionary<NexusConnection, Watch>();

        // Keys that changed and that nobody was told about yet
        private static HashSet<string> ToTell = new HashSet<string>();
        private static bool TellPlanned;

        internal static string WatchShared(NexusConnection Watcher, string Key)
        {
            if (Watcher == null || Watcher.IsClosed) return "Not connected.";

            lock (WatchLock)
            {
                if (!Watches.TryGetValue(Watcher, out Watch Mine)) Watches[Watcher] = Mine = new Watch();

                HashSet<string> Which = Key.EndsWith('*') ? Mine.Beginnings : Mine.Keys;
                string What = Key.TrimEnd('*');

                if (Which.Contains(What)) return null;
                if (Mine.Keys.Count + Mine.Beginnings.Count >= MaxWatchesEach) return $"An account can watch at most {MaxWatchesEach} keys. Watch several at once with a * at the end.";

                Which.Add(What);

                return null;
            }
        }

        /// <summary>Stops watching one key, or with null everything (the connection ended).</summary>
        internal static void UnwatchShared(NexusConnection Watcher, string Key)
        {
            if (Watcher == null) return;

            lock (WatchLock)
            {
                if (!Watches.TryGetValue(Watcher, out Watch Mine)) return;

                if (Key != null) (Key.EndsWith('*') ? Mine.Beginnings : Mine.Keys).Remove(Key.TrimEnd('*'));

                if (Key == null || Mine.Keys.Count + Mine.Beginnings.Count == 0) Watches.Remove(Watcher);
            }
        }

        /// <summary>
        /// A value changed: whoever watches it hears it a moment later. Changes that follow each other within that moment are
        /// told once, with the newest value, so twenty accounts counting up together do not flood each other.
        /// </summary>
        internal static void SharedChanged(string Key)
        {
            lock (WatchLock)
            {
                if (Watches.Count == 0) return;

                ToTell.Add(Key);

                if (TellPlanned) return;

                TellPlanned = true;
            }

            PlanTelling();
        }

        private static bool MayHear(NexusConnection Watcher) => ContextList.TryGetValue(Watcher, out ControlledAccount Account) && Account.InHive;

        /// <summary>One of its switches was turned on: it hears what changed while both were off.</summary>
        internal static void TellWhatWaited(ControlledAccount Account)
        {
            if (Account.Context is not NexusConnection Watcher) return;

            TurnsChanged(null);

            lock (WatchLock)
            {
                if (TellPlanned || !Watches.TryGetValue(Watcher, out Watch Mine) || Mine.Due.Count == 0) return;

                TellPlanned = true;
            }

            PlanTelling();
        }

        /// <summary>It is told of this value once it may hear it.</summary>
        internal static void TellLater(NexusConnection Watcher, string Key)
        {
            lock (WatchLock)
                if (Watches.TryGetValue(Watcher, out Watch Mine)) Mine.Due.Add(Key);
        }

        private static void PlanTelling() => Task.Delay(TellDelayMs).ContinueWith(_ => TellChanges(), TaskScheduler.Default);

        // One round at a time: the next is planned when this one is done. A connection that is behind is told later, so
        // however fast a script changes values, the others are not dropped for having too much waiting for them.
        private static void TellChanges()
        {
            try
            {
                List<(NexusConnection Watcher, Watch Mine, string Key)> Tell = new List<(NexusConnection, Watch, string)>();

                lock (WatchLock)
                {
                    HashSet<string> Keys = ToTell;

                    ToTell = new HashSet<string>();

                    foreach ((NexusConnection Watcher, Watch Mine) in Watches)
                    {
                        foreach (string Key in Keys)
                            if (Mine.Keys.Contains(Key) || Mine.Beginnings.Any(Beginning => Key.StartsWith(Beginning, StringComparison.Ordinal)))
                                Mine.Due.Add(Key);

                        // Only keys made and taken away again can be this many: those are not told, the ones that are there always are
                        if (Mine.Due.Count > MaxDue) Mine.Due.RemoveWhere(Key => Shared.Get(Key) == null);

                        if (Watcher.IsBehind || !MayHear(Watcher)) continue; // kept until it may

                        foreach (string Key in Mine.Due) Tell.Add((Watcher, Mine, Key));

                        Mine.Due.Clear();
                    }
                }

                Dictionary<Watch, Dictionary<string, long>> Told = new Dictionary<Watch, Dictionary<string, long>>();

                // Made once per key, whoever it goes to
                foreach (IGrouping<string, (NexusConnection Watcher, Watch Mine, string Key)> Each in Tell.GroupBy(One => One.Key))
                {
                    NexusStore.Entry Now = Shared.Get(Each.Key);
                    long Version = Now?.Version ?? 0;

                    Dictionary<string, object> About = DescribeShared(Now);

                    About["Key"] = Each.Key;

                    byte[] Message = System.Text.Encoding.UTF8.GetBytes("hive:shared " + JsonConvert.SerializeObject(About)); // one copy, however many watch it

                    foreach ((NexusConnection Watcher, Watch Mine, _) in Each)
                    {
                        if (!Told.TryGetValue(Mine, out Dictionary<string, long> Versions)) Told[Mine] = Versions = new Dictionary<string, long>();

                        Versions[Each.Key] = Version;

                        if (Mine.Told.TryGetValue(Each.Key, out long Before) && Before == Version) continue; // it changed just as it was being told last time, which took it along

                        if (MayHear(Watcher)) Watcher.Send(Message);
                        else // the switches were turned off since: it hears it once one is on
                        {
                            Versions.Remove(Each.Key);
                            TellLater(Watcher, Each.Key);
                        }
                    }
                }

                foreach ((Watch Mine, Dictionary<string, long> Versions) in Told) Mine.Told = Versions;
            }
            catch (Exception x) { Program.Logger.Error($"Account Control: telling accounts about shared values failed: {x}"); }

            lock (WatchLock)
            {
                TellPlanned = ToTell.Count > 0 || Watches.Any(Each => Each.Value.Due.Count > 0 && MayHear(Each.Key));

                if (!TellPlanned) return;
            }

            PlanTelling();
        }

        #endregion

        /// <summary>Writes what scripts stored and is not saved yet. The app is closing.</summary>
        internal static void SaveStores()
        {
            Shared.Save();
            States.Save();
            JobFile.Save();
        }

        /// <summary>Forgets every shared value (the user's button in Account Control).</summary>
        public static void ClearShared()
        {
            foreach (string Key in Shared.RemoveWhere(_ => true)) SharedChanged(Key);

            Note("The shared memory was cleared in Account Control.");
            Touch();
        }

        /// <summary>A connection ended, whichever way: nothing may keep it, or what was kept for it, in memory.</summary>
        internal static void ConnectionEnded(NexusConnection Connection)
        {
            TeamLink.ConnectionEnded(Connection);
            UnwatchShared(Connection, null);
            LeaveChannel(Connection, null);
            JobsConnectionEnded(Connection);
            LeaveBarriers(Each => Each.From == Connection, null);
            TurnsChanged(Connection);
            ScriptSettings.Forget(Connection);
            EndQuestions(Each => Each.Asker == Connection, false);
            EndQuestions(Each => Each.Asked == Connection, true);
        }
    }
}
