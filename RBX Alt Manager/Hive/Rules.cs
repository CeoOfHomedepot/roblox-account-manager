using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    public enum RuleWhen { Above, Below, Is, NotRisen, NotChanged }

    public enum RuleThen { Tell, Relaunch, Close, Run }

    /// <summary>"When this figure of an account does that, do this": what the user sets in the Stats tab. The figures are those of Hive:SetStat.</summary>
    public sealed class Rule
    {
        internal sealed class State
        {
            public HiveConnection Connection;  // null: the figure was gone, so its time starts again
            public string Text;                 // the figure at the last look
            public double? Number;
            public long Since, ActedAt = -1;    // TickCount64: when it last rose or changed, and when the rule last did something for this account
            public bool Done;                   // it was met and dealt with: not again until it no longer is
        }

        public bool On = true;
        public string Stat;
        public RuleWhen When;
        public string Value;                    // Above and Below: a number, written the same in every language; Is: any text
        public int Minutes = 10;                // NotRisen and NotChanged
        public string For = ScriptSettings.Everyone;
        public RuleThen Then;
        public string Script;                   // Run: one that is saved in the Executor tab

        [JsonIgnore] internal readonly Dictionary<ControlledAccount, State> States = new Dictionary<ControlledAccount, State>(); // under Rules.Sync

        [JsonIgnore] public bool Timed => When is RuleWhen.NotRisen or RuleWhen.NotChanged;

        [JsonIgnore] public double? Number => double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double Found) && double.IsFinite(Found) ? Found : null;

        /// <summary>What a number has to be for "is exactly": typed as it is shown on this PC ("1.000" is a thousand where a comma is the decimal point), or as scripts write it.</summary>
        [JsonIgnore] public double? Exactly => double.TryParse(Value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out double Found) && HiveServer.StatText(Found) == Value.Trim() ? Found : Number;

        /// <summary>Why it can't work as it is, or null.</summary>
        public string Problem() =>
            string.IsNullOrWhiteSpace(Stat) ? "Choose a figure, or type the name your script gives it." :
            When is RuleWhen.Above or RuleWhen.Below && Number == null ? "Type a number to compare it with." :
            When == RuleWhen.Is && string.IsNullOrWhiteSpace(Value) ? "Type what it has to be." :
            Timed && Minutes is < 1 or > 1440 ? "Choose 1 to 1440 minutes." :
            Then == RuleThen.Run && !ScriptFolder.IsName(Script) ? "Choose a script. Save one under Scripts, Executor first." :
            string.IsNullOrEmpty(For) || !Enum.IsDefined(When) || !Enum.IsDefined(Then) ? "That is not a rule." : null;

        [JsonIgnore] public string Condition => $"{Stat} " + When switch
        {
            RuleWhen.Above => $"is above {HiveServer.StatText(Number ?? 0)}",
            RuleWhen.Below => $"is below {HiveServer.StatText(Number ?? 0)}",
            RuleWhen.Is => $"is {Value}",
            RuleWhen.NotRisen => $"has not gone up for {Minutes} min",
            _ => $"has not changed for {Minutes} min",
        };

        [JsonIgnore] public string Action => Then switch
        {
            RuleThen.Relaunch => "launch it again",
            RuleThen.Close => "close its Roblox",
            RuleThen.Run => $"run {Script}",
            _ => "tell me",
        };
    }

    public partial class ControlledAccount
    {
        [JsonIgnore] internal long? RuleLaunchedAt; // TickCount64: when a rule last launched it again, whichever rule that was. Under Rules.Sync
    }

    public static class Rules
    {
        public const int Most = 50;

        internal static readonly object Sync = new object(); // the list and the states; StatLock may be taken inside it, nothing else
        private static readonly object SaveSync = new object(); // the file; taken before Sync
        private static readonly string FilePath = Path.Combine(Program.DataFolder, "StatRules.json");
        private static List<Rule> List;
        private static long LastSweep = Environment.TickCount64;

#if DEBUG
        // Debug builds only: how many milliseconds a minute of a rule takes, so tests do not wait for real ones
        private static readonly long Minute = long.TryParse(Environment.GetEnvironmentVariable("RAM_TEST_MINUTE"), out long Asked) && Asked > 0 ? Asked : 60000;
#else
        private const long Minute = 60000;
#endif

        #region The list

        private static List<Rule> All() // under Sync
        {
            if (List != null) return List;

            List = new List<Rule>();

            if (!File.Exists(FilePath)) return List;

            try
            {
                foreach (Newtonsoft.Json.Linq.JToken Each in JsonConvert.DeserializeObject<List<Newtonsoft.Json.Linq.JToken>>(File.ReadAllText(FilePath)) ?? new List<Newtonsoft.Json.Linq.JToken>())
                    try { if (Each.ToObject<Rule>() is Rule Read && Read.Problem() == null && List.Count < Most) List.Add(Read); }
                    catch (Exception x) when (x is JsonException || x is ArgumentException || x is OverflowException) { Program.Logger.Error($"A rule could not be read: {x.Message}"); } // the others still can
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is JsonException)
            {
                Program.Logger.Error($"The rules could not be read: {x.Message}");

                try { File.Copy(FilePath, FilePath + ".unreadable", true); } // it is about to be replaced
                catch (Exception y) when (y is IOException || y is UnauthorizedAccessException) { }
            }

            return List;
        }

        public static List<Rule> Now()
        {
            lock (Sync) return All().ToList();
        }

        /// <summary>Puts a rule in the place of another, or without one at the end; without a new one the old one goes.</summary>
        public static void Replace(Rule Old, Rule New)
        {
            lock (Sync)
            {
                int At = Old == null ? -1 : All().IndexOf(Old);

                Old?.States.Clear(); // launches it still waits for are off

                if (At >= 0 && New != null) List[At] = New;
                else if (At >= 0) List.RemoveAt(At);
                else if (New != null && All().Count < Most) List.Add(New);
            }

            Save();
        }

        public static void Switch(Rule Which, bool On)
        {
            lock (Sync)
            {
                Which.On = On;
                Which.States.Clear();
            }

            Save();
        }

        /// <summary>
        /// A group is about to get a name that no other has. Rules left there from a group that is gone are switched off: they
        /// were not made for these accounts, and may close their Roblox.
        /// </summary>
        internal static void SwitchOffLeftFor(string Group)
        {
            lock (Sync)
            {
                List<Rule> Left = All().FindAll(Each => Each.On && Each.For == ScriptSettings.OfGroup(Group));

                if (Left.Count == 0) return;

                foreach (Rule Each in Left)
                {
                    Each.On = false;
                    Each.States.Clear();
                }
            }

            Save();
        }

        /// <summary>The rules for a group that was renamed go on for it.</summary>
        internal static void GroupRenamed(string Old, string New)
        {
            lock (Sync)
            {
                List<Rule> Its = All().FindAll(Each => Each.For == ScriptSettings.OfGroup(Old));

                if (Its.Count == 0) return;

                foreach (Rule Each in Its) Each.For = ScriptSettings.OfGroup(New);
            }

            Save();
        }

        private static void Save() // trying again after a failure comes from another thread
        {
            lock (SaveSync)
            {
                string Json;

                lock (Sync) Json = JsonConvert.SerializeObject(All(), Formatting.Indented);

                try
                {
                    WholeFile.Write(FilePath, Target => Target.Write(Json));
                    SaveProblems.Saved("the rules");
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Failed to save the rules: {x.Message}");
                    SaveProblems.Failed("the rules", x.Message, Save);
                }
            }
        }

        #endregion

        #region Looking whether they apply

        /// <summary>Every 2 seconds.</summary>
        internal static void Sweep(ControlledAccount[] Accounts)
        {
            List<(Rule Rule, ControlledAccount Account, string Text)> Met = new List<(Rule, ControlledAccount, string)>();
            long Now = Environment.TickCount64;

            lock (Sync)
            {
                long Gap = Now - LastSweep;

                LastSweep = Now;

                foreach (Rule Each in All().Where(Each => Each.On))
                {
                    if (Each.States.Count > Accounts.Length) foreach (ControlledAccount Gone in Each.States.Keys.Except(Accounts).ToList()) Each.States.Remove(Gone);

                    foreach (ControlledAccount Account in Accounts)
                        if (Look(Each, Account, Now, Gap) is string Text) Met.Add((Each, Account, Text));
                }
            }

            foreach ((Rule Rule, ControlledAccount Account, string Text) in Met) Act(Rule, Account, Text);
        }

        private static bool IsFor(Rule Rule, ControlledAccount Account) =>
            Rule.For == ScriptSettings.Everyone || Rule.For == ScriptSettings.OfAccount(Account) || (Account.Listing?.Group is string Group && Rule.For == ScriptSettings.OfGroup(Group));

        // The figure as it is shown when the rule has to do something for this account now, otherwise null
        private static string Look(Rule Rule, ControlledAccount Account, long Now, long Gap)
        {
            if (!Account.IsOnline || !IsFor(Rule, Account)) return null;

            string Text;
            double? Number;
            Rule.State State;

            lock (HiveServer.StatLock)
            {
                if (Account.Stats == null || !Account.Stats.TryGetValue(Rule.Stat, out ControlledAccount.Stat Stat))
                {
                    // It starts over when the figure is there again, but for the pause: a script could make it act without end otherwise
                    if (Rule.States.TryGetValue(Account, out State)) (State.Connection, State.Done) = (null, false);

                    return null;
                }

                if (!Rule.Timed && Stat.From != Account.Context) return null; // from before it connected: its script has not said how it is now

                Text = Stat.Text;
                Number = Stat.Number;
            }

            if (!Rule.States.TryGetValue(Account, out State)) Rule.States[Account] = State = new Rule.State { Since = Now, Text = Text, Number = Number, Connection = Account.Context };

            bool Is;

            if (Rule.Timed)
            {
                if (Gap > 10000) State.Since = Math.Min(Now, State.Since + Gap); // the PC slept, or Account Control was stopped: that time does not count

                if (State.Connection != Account.Context || (Rule.When == RuleWhen.NotRisen ? Number > State.Number || (State.Number == null && Number != null) : Text != State.Text))
                {
                    State.Since = Now;
                    State.Done = false;
                }

                Is = Now - State.Since >= Rule.Minutes * Minute;
            }
            else
                Is = Rule.When switch
                {
                    RuleWhen.Above => Number > Rule.Number,
                    RuleWhen.Below => Number < Rule.Number,
                    _ => string.Equals(Text, Rule.Value.Trim(), StringComparison.OrdinalIgnoreCase) || (Number != null && Number == Rule.Exactly),
                };

            State.Connection = Account.Context;
            State.Text = Text;

            // A number can be text for a moment ("loading"): it did not go up then, and is compared with what it was
            if (Rule.When == RuleWhen.NotRisen && Number == null) return null;

            State.Number = Number;

            if (!Is) { State.Done = false; return null; }
            if (State.Done) return null;

            // One that goes back and forth does not act each time, and a launch gets the time to load
            long Pause = Rule.Then is RuleThen.Relaunch or RuleThen.Close ? 5 * Minute : Minute;

            if (State.ActedAt >= 0 && Now - State.ActedAt < Pause) return null;
            if (Rule.Then != RuleThen.Tell && AccountManager.Halted) return null; // the panic stop: when it is over, if it still applies

            if (Rule.Then is RuleThen.Relaunch or RuleThen.Close && (Account.Launching || Account.Closing)) return null; // when that is done, if it still applies

            if (Rule.Then == RuleThen.Relaunch)
            {
                if (Now - Account.RuleLaunchedAt < Pause) return null; // by another rule: it gets the time to load as well

                Account.RuleLaunchedAt = Now;
            }

            State.Done = true;
            State.ActedAt = Now;

            return Text;
        }

        #endregion

        #region Doing it

        private static void Act(Rule Rule, ControlledAccount Account, string Text)
        {
            string Said = Rule.Condition + (Rule.When == RuleWhen.Is ? "" : $" (now {Text})");

            HiveServer.AddOutput($"{Account.Username}: {Said}. Rule: {Rule.Action}.");

            switch (Rule.Then)
            {
                case RuleThen.Tell:
                    Account Owner = Account.Listing;
                    byte[] None = null;

                    ClientAlerts.FromScript(Owner, Account.ShownName, HiddenNames.Hide(Said), ref None);
                    Notifier.Show("Account Control", () => $"{(Owner == null ? Account.ShownName : Notifier.NameOf(Owner))}: {ControlledAccount.TextFor(Owner, Said)}", "rule");
                    break;

                case RuleThen.Close:
                    Task.Run(() => Close(Account));
                    break;

                case RuleThen.Run:
                    string Code;

                    try { Code = HiveServer.Library.Read(Rule.Script); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { HiveServer.AddOutput(OutputKind.Warning, $"The rule could not run {Rule.Script}: {x.Message}"); return; }

                    Account.Tell("execute " + Code);
                    break;

                case RuleThen.Relaunch:
                    Task.Run(() => Relaunch(Rule, Account));
                    break;
            }
        }

        private static async Task Close(ControlledAccount Account)
        {
            if (!await HiveServer.CloseAlone(Account)) HiveServer.AddOutput(OutputKind.Warning, $"{Account.Username}'s Roblox was not closed: it was not launched from the app.");
        }

        private static readonly SemaphoreSlim RelaunchTurn = new SemaphoreSlim(1, 1);

        // One after the other: when many accounts meet a rule at once, each stays in its game until its launch can start
        private static async Task Relaunch(Rule Rule, ControlledAccount Account)
        {
            DateTime Asked = DateTime.UtcNow;
            HiveConnection On = Account.Context;

            await RelaunchTurn.WaitAsync();

            try
            {
                lock (Sync)
                {
                    if (!Rule.States.TryGetValue(Account, out Rule.State State) || !State.Done) return; // it no longer applies

                    // It left meanwhile, or was launched for another reason: when it is back the rule looks again
                    if (!Account.IsOnline || Account.Context != On) { State.Done = false; return; }
                }

                await RelaunchNow(Account, Asked);
            }
            finally { RelaunchTurn.Release(); }
        }

        private static async Task RelaunchNow(ControlledAccount Account, DateTime Asked)
        {
            PerformanceManager.JoinInfo Last = Account.Listing == null ? null : PerformanceManager.LastJoin(Account.Listing.RobloxId);
            string Result;

            // Where its Auto Relaunch goes, or else where the app launched it to last. One that another account holds: to where that one launched it
            bool Own = Account.RelaunchPlace > 0 && (Account.LockedBy == null || Last == null);
            (long Place, string Job, bool Follow) = Own ? (Account.RelaunchPlace, Account.RelaunchJob, false) : Last != null ? (Last.Place, Last.JobID, Last.FollowUser) : (0, null, false);

            if (Account.Listing == null || !AccountManager.IsListed(Account.Listing)) Result = "it is not in the account list";
            else if (Place <= 0) Result = "it has no Place ID in the Control tab, and was not launched from the app since it started";
            else
                try
                {
                    Result = await HiveServer.LaunchAlone(Account, async () =>
                    {
                        Account.ScriptRelaunchDelay = null; // the new script asks again if it wants its own

                        string Launched = AccountManager.WhyStopped(Asked) ?? (!Own && Last.JoinVIP
                            ? await HiveServer.GatedJoin(Account.Listing, Place, Job, false, true) // a private server
                            : await HiveServer.Launcher(Account.Listing, Place, Job ?? "", Follow));

                        Account.LastSign = Account.LastRelaunch = DateTime.Now; // its Auto Relaunch gives it the time to load

                        return Launched;
                    });
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"A rule could not launch {Account.Username}: {x}");
                    Result = x.Message;
                }

            if (Result != "Success") HiveServer.AddOutput(OutputKind.Warning, $"{Account.Username} was not launched again: {Result}");
        }

        #endregion
    }
}
