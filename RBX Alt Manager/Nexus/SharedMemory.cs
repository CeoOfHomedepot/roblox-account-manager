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
            bool Conflict = false, Changed = false;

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
                    Error ??= NexusServer.Shared.Set(Key, Json, Username, IfVersion, out Now, out Conflict);
                    Changed &= Error == null;
                    break;
                }

                case "Hive.Shared.Add":
                    if (!double.TryParse(Value("Amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Amount) || !double.IsFinite(Amount)) { Error = "The amount must be a number."; break; }

                    Error = NexusServer.Shared.Add(Key, Amount, Username, out Now);
                    Changed = Error == null;
                    break;

                case "Hive.Shared.Watch":
                    Error = NexusServer.WatchShared(From, Key); // before looking the value up, so no change falls in between

                    if (Error == null && !Key.EndsWith('*')) Now = NexusServer.Shared.Get(Key);
                    break;

                default:
                    Reply(false, $"Unknown command {Name}.", null);
                    return true;
            }

            if (Changed) NexusServer.SharedChanged(Key);

            Dictionary<string, object> More = NexusServer.DescribeShared(Now);

            if (Conflict) More["Conflict"] = true;

            Reply(Error == null, Error, More);

            return true;
        }
    }

    public static partial class NexusServer
    {
        internal const int MaxNameLength = 100;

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

        private static readonly object WatchLock = new object(); // nothing else is locked or sent while it is held
        private static readonly object Telling = new object();   // one round of telling at a time, so an older value never arrives after a newer one; taken before WatchLock

        // What each connection watches: whole keys, and beginnings of keys (watched as "Boss*")
        private static readonly Dictionary<NexusConnection, (HashSet<string> Keys, HashSet<string> Beginnings)> Watches = new Dictionary<NexusConnection, (HashSet<string>, HashSet<string>)>();

        // Keys that changed and that nobody was told about yet
        private static HashSet<string> ToTell = new HashSet<string>();
        private static bool TellPlanned;
        private static Dictionary<string, long> LastTold = new Dictionary<string, long>(); // by key, which version the last round told; under Telling

        internal static string WatchShared(NexusConnection Watcher, string Key)
        {
            if (Watcher == null || Watcher.IsClosed) return "Not connected.";

            lock (WatchLock)
            {
                if (!Watches.TryGetValue(Watcher, out (HashSet<string> Keys, HashSet<string> Beginnings) Mine)) Watches[Watcher] = Mine = (new HashSet<string>(), new HashSet<string>());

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
                if (!Watches.TryGetValue(Watcher, out (HashSet<string> Keys, HashSet<string> Beginnings) Mine)) return;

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

            Task.Delay(TellDelayMs).ContinueWith(_ => TellChanges(), TaskScheduler.Default);
        }

        private static void TellChanges()
        {
            lock (Telling)
            try
            {
                List<(NexusConnection Watcher, string Key)> Tell = new List<(NexusConnection, string)>();

                lock (WatchLock)
                {
                    HashSet<string> Keys = ToTell;

                    ToTell = new HashSet<string>();
                    TellPlanned = false;

                    foreach (string Key in Keys)
                        foreach (KeyValuePair<NexusConnection, (HashSet<string> Keys, HashSet<string> Beginnings)> Each in Watches)
                            if (Each.Value.Keys.Contains(Key) || Each.Value.Beginnings.Any(Beginning => Key.StartsWith(Beginning, StringComparison.Ordinal)))
                                Tell.Add((Each.Key, Key));
                }

                Dictionary<string, long> Told = new Dictionary<string, long>();

                // Made once per key, whoever it goes to
                foreach (IGrouping<string, NexusConnection> Each in Tell.GroupBy(Pair => Pair.Key, Pair => Pair.Watcher))
                {
                    NexusStore.Entry Now = Shared.Get(Each.Key);
                    long Version = Told[Each.Key] = Now?.Version ?? 0;

                    if (LastTold.TryGetValue(Each.Key, out long Before) && Before == Version) continue; // it changed just as the last round was telling it, which took it along

                    Dictionary<string, object> About = DescribeShared(Now);

                    About["Key"] = Each.Key;

                    string Message = "hive:shared " + JsonConvert.SerializeObject(About);

                    foreach (NexusConnection Watcher in Each)
                        if (ContextList.TryGetValue(Watcher, out ControlledAccount Account) && Account.InHive) // the switches may have been turned off since
                            Watcher.Send(Message);
                }

                LastTold = Told;
            }
            catch (Exception x) { Program.Logger.Error($"Account Control: telling accounts about shared values failed: {x}"); }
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
            UnwatchShared(Connection, null);
            LeaveChannel(Connection, null);
            JobsConnectionEnded(Connection);
            EndQuestions(Each => Each.Asker == Connection, false);
            EndQuestions(Each => Each.Asked == Connection, true);
        }
    }
}
