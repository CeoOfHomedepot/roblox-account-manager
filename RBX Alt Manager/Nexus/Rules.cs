using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    public enum RuleWhen { Above, Below, Is, NotRisen, NotChanged }

    public enum RuleThen { Tell, Relaunch, Close, Run }

    /// <summary>"When this figure of an account does that, do this": what the user sets in the Stats tab. The figures are those of Nexus:SetStat.</summary>
    public sealed class Rule
    {
        internal sealed class State
        {
            public NexusConnection Connection;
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

        /// <summary>Why it can't work as it is, or null.</summary>
        public string Problem() =>
            string.IsNullOrWhiteSpace(Stat) ? "Choose a figure, or type the name your script gives it." :
            When is RuleWhen.Above or RuleWhen.Below && Number == null ? "Type a number to compare it with." :
            When == RuleWhen.Is && string.IsNullOrWhiteSpace(Value) ? "Type what it has to be." :
            Timed && Minutes is < 1 or > 1440 ? "Choose 1 to 1440 minutes." :
            Then == RuleThen.Run && !ScriptFolder.IsName(Script) ? "Choose a script. Save one in the Executor tab first." :
            string.IsNullOrEmpty(For) || !Enum.IsDefined(When) || !Enum.IsDefined(Then) ? "That is not a rule." : null;

        [JsonIgnore] public string Condition => $"{Stat} " + When switch
        {
            RuleWhen.Above => $"is above {NexusServer.StatText(Number ?? 0)}",
            RuleWhen.Below => $"is below {NexusServer.StatText(Number ?? 0)}",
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

    public static class Rules
    {
        public const int Most = 50;

        internal static readonly object Sync = new object(); // the list and the states; StatLock may be taken inside it, nothing else
        private static readonly string FilePath = Path.Combine(Program.DataFolder, "StatRules.json");
        private static List<Rule> List;
        private static long LastSweep = Environment.TickCount64;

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
                    catch (Exception x) when (x is JsonException || x is ArgumentException) { Program.Logger.Error($"A rule could not be read: {x.Message}"); } // the others still can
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

        private static void Save() // on the interface thread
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
            Rule.For == ScriptSettings.Everyone || Rule.For == ScriptSettings.OfAccount(Account) || (Account.LinkedAccount?.Group is string Group && Rule.For == ScriptSettings.OfGroup(Group));

        // The figure as it is shown when the rule has to do something for this account now, otherwise null
        private static string Look(Rule Rule, ControlledAccount Account, long Now, long Gap)
        {
            if (!Account.IsOnline || !IsFor(Rule, Account)) return null;

            string Text;
            double? Number;

            lock (NexusServer.StatLock)
            {
                if (Account.Stats == null || !Account.Stats.TryGetValue(Rule.Stat, out ControlledAccount.Stat Stat)) { Rule.States.Remove(Account); return null; }

                Text = Stat.Text;
                Number = Stat.Number;
            }

            if (!Rule.States.TryGetValue(Account, out Rule.State State)) Rule.States[Account] = State = new Rule.State { Since = Now, Text = Text, Number = Number, Connection = Account.Context };

            bool Is;

            if (Rule.Timed)
            {
                if (Gap > 10000) State.Since += Gap; // the PC slept: that time does not count

                if (State.Connection != Account.Context || (Rule.When == RuleWhen.NotRisen ? Number > State.Number || (State.Number == null && Number != null) : Text != State.Text))
                {
                    State.Since = Now;
                    State.Done = false;
                }

                Is = (Rule.When == RuleWhen.NotChanged || Number != null) && Now - State.Since >= Rule.Minutes * 60000L;
            }
            else
                Is = Rule.When switch
                {
                    RuleWhen.Above => Number > Rule.Number,
                    RuleWhen.Below => Number < Rule.Number,
                    _ => string.Equals(Text, Rule.Value.Trim(), StringComparison.OrdinalIgnoreCase) || (Number != null && Number == Rule.Number),
                };

            State.Connection = Account.Context;
            State.Text = Text;
            State.Number = Number;

            if (!Is) { State.Done = false; return null; }
            if (State.Done) return null;

            // One that goes back and forth does not act each time, and a launch gets the time to load
            long Pause = Rule.Then is RuleThen.Relaunch or RuleThen.Close ? 300000 : 60000;

            if (State.ActedAt >= 0 && Now - State.ActedAt < Pause) return null;
            if (Rule.Then != RuleThen.Tell && AccountManager.Halted) return null; // the panic stop: when it is over, if it still applies

            State.Done = true;
            State.ActedAt = Now;

            return Text;
        }

        #endregion

        #region Doing it

        private static void Act(Rule Rule, ControlledAccount Account, string Text)
        {
            string Said = Rule.Condition + (Rule.When == RuleWhen.Is ? "" : $" (now {Text})");

            NexusServer.LogMessage($"{Account.Username}: {Said}. Rule: {Rule.Action}.");

            switch (Rule.Then)
            {
                case RuleThen.Tell:
                    Account Owner = Account.LinkedAccount;
                    byte[] None = null;

                    ClientAlerts.FromScript(Owner, Account.ShownName, HiddenNames.Hide(Said), ref None);
                    Notifier.Show("Account Control", () => $"{(Owner == null ? Account.ShownName : Notifier.NameOf(Owner))}: {HiddenNames.Hide(Said)}", "rule");
                    break;

                case RuleThen.Close:
                    Task.Run(() => NexusServer.CloseClientFully(Account));
                    break;

                case RuleThen.Run:
                    string Code;

                    try { Code = NexusServer.Library.Read(Rule.Script); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { NexusServer.LogMessage(OutputKind.Warning, $"The rule could not run {Rule.Script}: {x.Message}"); return; }

                    Account.SendMessage("execute " + Code);
                    break;

                case RuleThen.Relaunch:
                    Task.Run(() => Relaunch(Account));
                    break;
            }
        }

        private static async Task Relaunch(ControlledAccount Account)
        {
            DateTime Asked = DateTime.UtcNow;
            PerformanceManager.JoinInfo Last = Account.LinkedAccount == null ? null : PerformanceManager.LastJoin(Account.LinkedAccount.UserID);
            string Result;

            // Where its Auto Relaunch goes, or else where the app launched it to last
            (long Place, string Job, bool Follow) = Account.PlaceId > 0 ? (Account.PlaceId, Account.JobId, false) : Last != null ? (Last.PlaceID, Last.JobID, Last.FollowUser) : (0, null, false);

            if (Account.LinkedAccount == null || !AccountManager.IsListed(Account.LinkedAccount)) Result = "it is not in the account list";
            else if (Place <= 0) Result = "it has no Place ID in the Control tab, and was not launched from the app since it started";
            else
                try
                {
                    Account.LastPing = Account.LastRelaunch = DateTime.Now; // or its Auto Relaunch would launch it as well

                    await NexusServer.CloseClientFully(Account);

                    Result = AccountManager.WhyStopped(Asked) ?? (Account.PlaceId <= 0 && Last.JoinVIP
                        ? await Account.LinkedAccount.JoinServer(Place, Job, false, true, Quiet: true) // a private server
                        : await NexusServer.Launcher(Account.LinkedAccount, Place, Job ?? "", Follow));
                    Account.LastPing = Account.LastRelaunch = DateTime.Now;
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"A rule could not launch {Account.Username}: {x}");
                    Result = x.Message;
                }

            if (Result?.Contains("Success") != true) NexusServer.LogMessage(OutputKind.Warning, $"{Account.Username} was not launched again: {Result}");
        }

        #endregion
    }
}
