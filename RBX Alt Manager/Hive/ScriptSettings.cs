using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    // Hive:Settings: a script lists what can be set about it, the user sets it in the app (Account Control, Control tab) for
    // every account, a group or one account, and it is remembered. Scripts read the values; only the user changes them.
    public partial class ControlledAccount
    {
        private bool HandleSettings(string Command, Func<string, string> Value, HiveConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command != "Settings.Open") return false;

            string Script = Value("Script"), Wrong = HiveServer.NameProblem(Script, "The script's name");

            Dictionary<string, object> Now = null;

            Wrong ??= ScriptSettings.Open(From ?? Context, this, Script, Value("List"), out Now);

            Reply(Wrong == null, Wrong, Wrong == null ? Now : null);

            return true;
        }
    }

    /// <summary>One thing that can be set about a script. What its default is says what it is: true or false, a number, or text (with Options: one of those).</summary>
    public sealed class ScriptSetting
    {
        public string Name, Text;
        public JValue Default;
        public double? Min, Max;
        public double Step = 1;
        public List<string> Options;

        /// <summary>The value as this setting takes it, or null when it does not fit.</summary>
        public JValue Fit(JToken Value)
        {
            if (Value is not JValue Given) return null;

            switch (Default.Type)
            {
                case JTokenType.Boolean: return Given.Type == JTokenType.Boolean ? Given : null;

                case JTokenType.String:
                    string Said = Given.Type == JTokenType.String ? (string)Given : null;

                    return Said == null || (Options != null ? !Options.Contains(Said) : Said.Length > ScriptSettings.MaxText) ? null : Given;

                default:
                    if (Given.Type != JTokenType.Integer && Given.Type != JTokenType.Float) return null;

                    double Number = (double)Given;

                    if (double.IsNaN(Number) || Math.Abs(Number) > ScriptSettings.MaxNumber) return null;

                    return new JValue(Math.Min(Max ?? Number, Math.Max(Min ?? Number, Number)));
            }
        }
    }

    public static class ScriptSettings
    {
        internal const int MaxText = 500;
        internal const double MaxNumber = 1e15;
        private const int MaxScripts = 100, MaxSettings = 50, MaxOptions = 100, MaxOption = 100, MaxOpenEach = 20;

        /// <summary>Whom a value is for. The more exact one counts: an account's own, then its group's, then everyone's.</summary>
        public const string Everyone = "*";
        public static string OfGroup(string Group) => "g:" + Group;
        public static string OfAccount(ControlledAccount Account) => "a:" + HiveServer.StateKey(Account.Listing, Account.Username);

        /// <summary>Everyone and each group there is an account of, with what to call it. Groups that would be called the same go by their full name.</summary>
        public static List<(string Key, string Title)> SharedScopes()
        {
            List<string> Groups = HiveServer.Everyone().Select(Each => Each.Listing?.Group).Where(Each => !string.IsNullOrEmpty(Each)).Distinct().OrderBy(Each => Each).ToList();
            ILookup<string, string> ByTitle = Groups.ToLookup(GroupTitleConverter.Title);

            string Title(string Group) => GroupTitleConverter.Title(Group) is string Short && ByTitle[Short].Count() == 1 ? Short : Group;

            return Groups.Select(Each => (OfGroup(Each), "Group " + Title(Each))).Prepend((Everyone, "Every account")).ToList();
        }

        private sealed class Script
        {
            public JArray List;
            public Dictionary<string, Dictionary<string, JToken>> Values = new Dictionary<string, Dictionary<string, JToken>>();

            [JsonIgnore] public List<ScriptSetting> Settings = new List<ScriptSetting>();
        }

        private sealed class Reader
        {
            public ControlledAccount Account;
            public string Was; // which account and group its values were looked up for
            public readonly Dictionary<string, (List<ScriptSetting> Settings, string Values)> Told = new Dictionary<string, (List<ScriptSetting>, string)>(); // by script: what it listed itself, and the values it has, as text
        }

        private static readonly string FilePath = Path.Combine(Program.DataFolder, "ScriptSettings.json");

        private static readonly object Sync = new object(); // nothing is sent and nothing else is locked while it is held
        private static readonly object SaveSync = new object(); // the file; taken before Sync
        private static readonly Dictionary<HiveConnection, Reader> Readers = new Dictionary<HiveConnection, Reader>();
        private static SortedDictionary<string, Script> Scripts;
        private static readonly JsonSerializerSettings Plain = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore }; // text that looks like a date stays text, and $ref is a name like any other
        private static bool SavePlanned, NotRead; // NotRead: the file is still the one that could not be read
        private static int SavedLength;
        private static long Version, Rounds;

        /// <summary>Counts up when a script's list or a value changed, so what is shown knows when to look again.</summary>
        public static long Changes => System.Threading.Interlocked.Read(ref Version);

        #region The file

        private static SortedDictionary<string, Script> All() // under Sync
        {
            if (Scripts != null) return Scripts;

            Scripts = new SortedDictionary<string, Script>(StringComparer.Ordinal);

            try
            {
                if (WholeFile.Read(FilePath) is not string Text) return Scripts;

                foreach ((string Name, JToken Given) in JsonConvert.DeserializeObject<Dictionary<string, JToken>>(Text, Plain) ?? new Dictionary<string, JToken>())
                    try
                    {
                        Script Each = Given.ToObject<Script>(JsonSerializer.Create(Plain));

                        if (Each?.List == null || HiveServer.NameProblem(Name, "") != null || Read(Each.List, out List<ScriptSetting> Settings) != null) continue;

                        Each.Settings = Settings;
                        Each.Values = (Each.Values ?? new Dictionary<string, Dictionary<string, JToken>>()).Where(One => One.Value != null).ToDictionary(One => One.Key, One => One.Value);

                        Scripts[Name] = Each;
                    }
                    catch (Exception x) when (x is JsonException || x is ArgumentException) { Program.Logger.Error($"The settings of the script {Name} could not be read: {x.Message}"); } // the others still can
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"The script settings could not be read, so their file is put aside and not written over: {x.Message}");

                NotRead = true;
            }
            catch (JsonException x)
            {
                Program.Logger.Error($"The script settings could not be read: {x.Message}");

                try { File.Copy(FilePath, FilePath + ".unreadable", true); } // it is about to be replaced
                catch (Exception y) when (y is IOException || y is UnauthorizedAccessException) { }
            }

            return Scripts;
        }

        private static void Save()
        {
            lock (SaveSync)
            {
                string Json;

                lock (Sync)
                {
                    SavePlanned = false;
                    Json = JsonConvert.SerializeObject(All());
                    SavedLength = Json.Length;
                }

                try
                {
                    if (NotRead) { WholeFile.SetAside(FilePath); NotRead = false; }

                    WholeFile.Write(FilePath, Target => Target.Write(Json));
                    SaveProblems.Saved("the script settings");
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Failed to save the script settings: {x.Message}");
                    SaveProblems.Failed("the script settings", x.Message, Save);
                }
            }
        }

        // Under Sync. The more there is, the later: two versions of a script that list in turn, without end, do not keep the disk busy
        private static void SaveSoon()
        {
            if (SavePlanned) return;

            SavePlanned = true;
            Task.Delay(Math.Max(1000, SavedLength / 256)).ContinueWith(_ => Save(), TaskScheduler.Default);
        }

        #endregion

        #region Scripts

        private static string Read(JArray List, out List<ScriptSetting> Settings)
        {
            Settings = new List<ScriptSetting>();

            if (List.Count == 0 || List.Count > MaxSettings) return $"A script can have 1 to {MaxSettings} settings.";

            foreach (JToken Each in List)
            {
                if (Each is not JObject Given) return "Each setting must be a table with Name and Default.";

                string Name = Given["Name"] is JValue { Type: JTokenType.String } Called ? (string)Called : null;
                string Wrong = HiveServer.NameProblem(Name, "A setting's name");

                if (Wrong != null) return Wrong;
                if (Settings.Exists(One => One.Name == Name)) return $"There are two settings called {Name}.";
                if (Given["Default"] is not JValue { Type: JTokenType.Boolean or JTokenType.String or JTokenType.Integer or JTokenType.Float } Default) return $"{Name} needs a Default: true or false, a number, or text.";

                double? Number(string Key) => Given[Key] is JValue { Type: JTokenType.Integer or JTokenType.Float } Found && Math.Abs((double)Found) <= MaxNumber ? (double)Found : null;

                ScriptSetting Made = new ScriptSetting { Name = Name, Text = Given["Text"] is JValue { Type: JTokenType.String } Says ? HiveServer.CleanText((string)Says, 100) : null, Default = Default, Min = Number("Min"), Max = Number("Max"), Step = Number("Step") is double Step && Step > 0 ? Step : 1 };

                if (string.IsNullOrWhiteSpace(Made.Text)) Made.Text = Name;
                if (Made.Min > Made.Max) return $"{Name}'s Min is above its Max.";

                if (Given["Options"] is JArray Options)
                {
                    if (Default.Type != JTokenType.String) return $"{Name} has Options, so its Default must be text: one of them.";
                    if (Options.Count == 0 || Options.Count > MaxOptions || Options.Any(One => One.Type != JTokenType.String || ((string)One).Length > MaxOption)) return $"{Name}'s Options must be a list of 1 to {MaxOptions} texts.";

                    Made.Options = Options.Select(One => (string)One).Distinct().ToList();
                }

                if (Made.Fit(Default) is not JValue Fits) return $"{Name}'s Default is not one of its Options, or too long or too large.";

                Made.Default = Fits;
                Settings.Add(Made);
            }

            return null;
        }

        internal static string Open(HiveConnection From, ControlledAccount Account, string Script, string Json, out Dictionary<string, object> Now)
        {
            Now = null;

            string Wrong = HiveJson.Problem(Json);

            if (Wrong != null) return Wrong;

            if (JsonConvert.DeserializeObject<JToken>(Json, Plain) is not JArray List) return "The settings must be a list.";

            Wrong = Read(List, out List<ScriptSetting> Settings);

            if (Wrong != null) return Wrong;
            if (From == null || From.IsClosed) return "Not connected.";

            lock (Sync)
            {
                if (!Readers.TryGetValue(From, out Reader Mine)) Readers[From] = Mine = new Reader { Account = Account, Was = Whose(Account) };
                if (!Mine.Told.ContainsKey(Script) && Mine.Told.Count >= MaxOpenEach) return $"An account can use the settings of at most {MaxOpenEach} scripts.";

                if (!All().TryGetValue(Script, out Script Found))
                {
                    if (Scripts.Count >= MaxScripts)
                    {
                        // One that nobody uses now and the user never set anything for makes room: it lists them again when it runs
                        string Unused = Scripts.FirstOrDefault(Each => Each.Value.Values.Count == 0 && !Readers.Values.Any(One => One.Told.ContainsKey(Each.Key))).Key;

                        if (Unused == null) return $"There are settings of {MaxScripts} scripts already. Remove some in Account Control first.";

                        Scripts.Remove(Unused);
                    }

                    Scripts[Script] = Found = new Script();
                }

                if (Found.List == null || !JToken.DeepEquals(Found.List, List))
                {
                    Found.List = List;
                    Found.Settings = Settings;
                    Version++;
                    SaveSoon(); // a crash before that costs nothing: the script lists them again
                }

                JObject Values = ValuesFor(Found, Found.Settings, Account);

                Mine.Told[Script] = (Found.Settings, Values.ToString(Formatting.None));
                Now = new Dictionary<string, object> { ["Values"] = Values, ["Round"] = ++Rounds };
            }

            if (From.IsClosed) Forget(From); // it ended in this very moment, and may have been cleaned up before it was there

            return null;
        }

        private static string Whose(ControlledAccount Account) => OfAccount(Account) + Account.Listing?.Group;

        // Settings: as the script that asks listed them. Another account may run another version of it, which must not change this one's values.
        private static JObject ValuesFor(Script Of, List<ScriptSetting> Settings, ControlledAccount Account)
        {
            JObject Values = new JObject();

            foreach (ScriptSetting Each in Settings) Values[Each.Name] = Effective(Of, Each, OfAccount(Account), Account.Listing?.Group, out _);

            return Values;
        }

        // From: whose value it is that counts there, or null for the script's default
        private static JValue Effective(Script Of, ScriptSetting Setting, string Scope, string Group, out string From)
        {
            foreach (string Each in new[] { Scope, Group == null ? null : OfGroup(Group), Everyone })
                if (Each != null && Of.Values.TryGetValue(Each, out Dictionary<string, JToken> Set) && Set.TryGetValue(Setting.Name, out JToken Value) && Setting.Fit(Value) is JValue Fits)
                {
                    From = Each;
                    return Fits;
                }

            From = null;
            return Setting.Default;
        }

        // Tells each script that uses settings what changed for it: a value, or the group its account is in
        private static void Tell()
        {
            List<(HiveConnection To, string Message)> Send = new List<(HiveConnection, string)>();

            lock (Sync)
            {
                if (Readers.Count == 0) return;

                long Round = ++Rounds;

                foreach ((HiveConnection To, Reader Each) in Readers)
                {
                    Each.Was = Whose(Each.Account);

                    foreach ((string Name, (List<ScriptSetting> Settings, string Before)) in Each.Told.ToList())
                    {
                        JObject Values = All().TryGetValue(Name, out Script Of) ? ValuesFor(Of, Settings, Each.Account) : null;
                        string Now = Values?.ToString(Formatting.None);

                        if (Now == null || Now == Before) continue; // removed by the user: it keeps what it has until it lists them again

                        Each.Told[Name] = (Settings, Now);
                        Send.Add((To, "hive:settings " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["Script"] = Name, ["Values"] = Values, ["Round"] = Round })));
                    }
                }
            }

            foreach ((HiveConnection To, string Message) in Send) To.Send(Message);
        }

        /// <summary>Every 2 seconds: an account may have been put in another group.</summary>
        internal static void Sweep()
        {
            lock (Sync)
                if (Readers.Values.All(Each => Each.Was == Whose(Each.Account))) return; // everything else tells at once

            Tell();
        }

        internal static void Forget(HiveConnection Ended)
        {
            lock (Sync) Readers.Remove(Ended);
        }

        #endregion

        #region The user

        /// <summary>The scripts that have settings, by name.</summary>
        public static List<string> Names()
        {
            lock (Sync) return All().Keys.ToList();
        }

        /// <summary>A script's settings with the value each has for that scope, and whether it was set for exactly that scope. For an account, Group is its group.</summary>
        public static List<(ScriptSetting Setting, JValue Value, string From)> Of(string Script, string Scope, string Group = null)
        {
            lock (Sync)
                return !All().TryGetValue(Script ?? "", out Script Found) ? new List<(ScriptSetting, JValue, string)>()
                    : Found.Settings.Select(Each => (Each, Effective(Found, Each, Scope, Group, out string From), From)).ToList();
        }

        /// <summary>Sets a value for a scope; null takes it away again. Returns false when there is no such setting or the value does not fit.</summary>
        public static bool Set(string Script, string Scope, string Setting, JToken Value)
        {
            lock (Sync)
            {
                if (!All().TryGetValue(Script ?? "", out Script Found) || Found.Settings.Find(Each => Each.Name == Setting) is not ScriptSetting Of) return false;

                Found.Values.TryGetValue(Scope, out Dictionary<string, JToken> Values);

                if (Value == null)
                {
                    if (Values?.Remove(Setting) != true) return true;
                    if (Values.Count == 0) Found.Values.Remove(Scope);
                }
                else
                {
                    if (Of.Fit(Value) is not JValue Fits) return false;
                    if (Values != null && Values.TryGetValue(Setting, out JToken Before) && JToken.DeepEquals(Before, Fits)) return true;
                    if (Values == null) Found.Values[Scope] = Values = new Dictionary<string, JToken>();

                    Values[Setting] = Fits;
                }

                Version++;
            }

            Save();
            Tell();

            return true;
        }

        /// <summary>Forgets a script's settings and every value. A script that still uses them lists them again when it starts.</summary>
        public static void Remove(string Script)
        {
            lock (Sync)
            {
                if (!All().Remove(Script ?? "")) return;

                Version++;
            }

            Save();
        }

        /// <summary>A group is about to be renamed: what was set for it is there under its new name as well. What was left there from a group that is gone goes.</summary>
        internal static void CopyGroup(string Old, string New)
        {
            bool Any = false;

            lock (Sync)
            {
                foreach (Script Each in All().Values)
                {
                    Any |= Each.Values.Remove(OfGroup(New));

                    if (!Each.Values.TryGetValue(OfGroup(Old), out Dictionary<string, JToken> Set)) continue;

                    Each.Values[OfGroup(New)] = new Dictionary<string, JToken>(Set);
                    Any = true;
                }

                if (!Any) return;

                Version++;
            }

            Save();
        }

        /// <summary>Forgets what was set for a group that was renamed.</summary>
        internal static void ForgetGroup(string Name)
        {
            bool Any = false;

            lock (Sync)
            {
                foreach (Script Each in All().Values) Any |= Each.Values.Remove(OfGroup(Name));

                if (!Any) return;

                Version++;
            }

            Save();
        }

        /// <summary>Forgets what was set for these accounts alone: they were removed from the app for good. Keys as <see cref="HiveServer.StateKey"/> makes them.</summary>
        internal static void ForgetAccounts(IEnumerable<string> Keys)
        {
            lock (Sync)
            {
                bool Any = false;

                foreach (string Key in Keys)
                    foreach (Script Each in All().Values) Any |= Each.Values.Remove("a:" + Key);

                if (!Any) return;

                Version++;
                SaveSoon();
            }
        }

        #endregion
    }
}
