using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus:SetStat(): figures an account's script shows the user, in the Stats tab and on a paired phone. Numbers are also
    // remembered, for the graph: exactly over the last hour, and every ten minutes over the last week (StatDays), which is saved.
    public partial class ControlledAccount
    {
        internal sealed class Stat
        {
            public string Text;     // as it is shown
            public double? Number;  // null: it is text
            public double[] History; // one entry per NexusServer.StatTick, once it was a number; NaN where there is none
            public NexusConnection From; // the connection it was last said on
        }

        // Under NexusServer.StatLock. Null until the script sets one.
        [JsonIgnore] internal Dictionary<string, Stat> Stats;

        private bool HandleStats(string Name, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Name != "Stats") return false;

            string Json = Value("Stats");
            string Wrong = NexusJson.Problem(Json);
            JObject Given = null;

            if (Wrong == null)
                using (JsonTextReader Reader = new JsonTextReader(new System.IO.StringReader(Json)) { DateParseHandling = DateParseHandling.None })
                    Given = JToken.ReadFrom(Reader) as JObject;

            if (Given == null) { Reply(false, Wrong ?? "Stats must be a table with a name for each value.", null); return true; }

            Wrong = NexusServer.SetStats(this, Given);
            Reply(Wrong == null, Wrong, null);

            return true;
        }
    }

    /// <summary>The figures of every account that has any, at one moment.</summary>
    public sealed class StatTable
    {
        public sealed class Row
        {
            public ControlledAccount Account;
            public string[] Cells; // in the order of Names; null where it has none
        }

        public List<string> Names = new List<string>();
        public HashSet<string> Numbers = new HashSet<string>(StringComparer.Ordinal); // those of Names that can be drawn
        public List<string> Earlier; // those that were numbers some time in the last week
        public List<Row> Rows = new List<Row>(); // also of an account that has only those
    }

    public static partial class NexusServer
    {
        public const int StatSamples = 120, StatSampleSeconds = 30; // an hour

        internal const int MaxStatName = 40;
        private const int MaxStatsEach = 30, MaxStatText = 100;

        internal static readonly object StatLock = new object(); // nothing else is locked or sent while it is held
        private static long StatTick = Environment.TickCount64 / (StatSampleSeconds * 1000), StatVersion;

        /// <summary>An account connected, left or was removed: that changes the table and the sum as well.</summary>
        internal static void StatsChanged() => System.Threading.Interlocked.Increment(ref StatVersion);

        /// <summary>Goes up when anything in <see cref="StatTable"/> may have changed.</summary>
        public static long StatsVersion => System.Threading.Interlocked.Read(ref StatVersion);

        internal static string SetStats(ControlledAccount Of, JObject Given)
        {
            string Wrong = null;

            lock (StatLock)
            {
                foreach (JProperty Each in Given.Properties().OrderBy(Each => Each.Value.Type != JTokenType.Null)) // those that go make room first
                {
                    string Name = CleanText(Each.Name, MaxStatName);

                    if (Name.Length == 0) { Wrong ??= "A stat needs a name."; continue; }

                    if (Each.Value.Type == JTokenType.Null)
                    {
                        Of.Stats?.Remove(Name);
                        continue;
                    }

                    if (Each.Value is not JValue Found) { Wrong ??= $"{Name} must be text, a number or true/false."; continue; }

                    Of.Stats ??= new Dictionary<string, ControlledAccount.Stat>(StringComparer.Ordinal);

                    if (!Of.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine))
                    {
                        if (Of.Stats.Count >= MaxStatsEach) { Wrong ??= $"An account can show at most {MaxStatsEach} stats."; continue; }

                        Of.Stats[Name] = Mine = new ControlledAccount.Stat();
                    }

                    Mine.From = Of.Context;

                    if (Found.Type == JTokenType.Integer || Found.Type == JTokenType.Float)
                    {
                        Mine.Number = (double)Found; // also one too long for a long
                        Mine.Text = StatText(Mine.Number.Value);

                        if (Mine.History == null) { Mine.History = new double[StatSamples]; Array.Fill(Mine.History, double.NaN); }
                    }
                    else
                    {
                        Mine.Number = null; // its history stays: a number can be text for a moment ("nan", "loading")
                        Mine.Text = Found.Type == JTokenType.Boolean ? ((bool)Found ? "Yes" : "No") : CleanText((string)Found, MaxStatText);
                    }
                }

                if (Of.Stats?.Count == 0) Of.Stats = null;
            }

            StatsChanged();

            return Wrong;
        }

        /// <summary>12,345.67, or 1.23E+20 when it is too long to read. Below 1 with four decimals, for a chance like 0.004.</summary>
        public static string StatText(double Number) => Math.Abs(Number) switch
        {
            < 0.00005 => "0", // not -0
            < 1 => Number.ToString("0.####", CultureInfo.CurrentCulture),
            >= 1e15 => Number.ToString("0.##E+0", CultureInfo.CurrentCulture),
            _ => Number.ToString("#,0.##", CultureInfo.CurrentCulture)
        };

        // Called every 2 seconds; every 30 it writes down what each number is now. Those it missed (the PC slept) stay empty.
        private static void SampleStats(ControlledAccount[] All)
        {
            long Tick = Environment.TickCount64 / (StatSampleSeconds * 1000);
            List<(string, string, double)> Numbers = new List<(string, string, double)>();

            lock (StatLock)
            {
                if (Tick == StatTick) return;

                long Missed = Math.Min(Tick - StatTick - 1, StatSamples - 1);

                StatTick = Tick;

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        foreach ((string Name, ControlledAccount.Stat Mine) in Each.Stats)
                            if (Mine.History != null)
                            {
                                for (long i = 1; i <= Missed; i++) Mine.History[(Tick - i) % StatSamples] = double.NaN;

                                Mine.History[Tick % StatSamples] = Each.IsOnline ? Mine.Number ?? double.NaN : double.NaN;

                                if (Each.IsOnline && Mine.Number is double Number) Numbers.Add((StateKey(Each.LinkedAccount, Each.Username), Name, Number));
                            }
            }

            StatDays.Add(Numbers);

            StatsChanged();
        }

        /// <param name="Columns">Of how many names the rows hold a cell. Every account may have names of its own, so all of them would be far too many.</param>
        /// <param name="Before">The names that were shown until now: those that are still there keep their place, in front of new ones.</param>
        public static StatTable StatsNow(int Columns, List<string> Before)
        {
            StatTable Table = new StatTable();
            ControlledAccount[] All = Everyone();
            Dictionary<ControlledAccount, string> Keys = All.ToDictionary(Each => Each, Each => StateKey(Each.LinkedAccount, Each.Username));
            (HashSet<string> Kept, Table.Earlier) = StatDays.Kept(Keys.Values);

            lock (StatLock)
            {
                HashSet<string> Known = new HashSet<string>(StringComparer.Ordinal);

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        foreach (KeyValuePair<string, ControlledAccount.Stat> Pair in Each.Stats)
                        {
                            if (Known.Add(Pair.Key)) Table.Names.Add(Pair.Key);
                            if (Pair.Value.Number != null) Table.Numbers.Add(Pair.Key);
                        }

                if (Before?.Count > 0)
                {
                    List<string> Still = Before.Where(Known.Remove).ToList(); // what is left in Known is new

                    Table.Names = Still.Concat(Table.Names.Where(Known.Contains)).ToList();
                }

                string[] Shown = Table.Names.Take(Columns).ToArray();

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null || Kept.Contains(Keys[Each]))
                        Table.Rows.Add(new StatTable.Row { Account = Each, Cells = Shown.Select(Name => Each.Stats != null && Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine) ? Mine.Text : null).ToArray() });
            }

            return Table;
        }

        /// <summary>The first few figures of every account that has any, as "Name value", in the order of <see cref="StatsNow"/>. Without its table, which gets huge when every account names its figures differently.</summary>
        internal static Dictionary<ControlledAccount, List<string>> FirstStats(int Most)
        {
            Dictionary<ControlledAccount, List<string>> Found = new Dictionary<ControlledAccount, List<string>>();
            ControlledAccount[] All = Everyone();

            lock (StatLock)
            {
                Dictionary<string, int> Order = new Dictionary<string, int>(StringComparer.Ordinal);

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        foreach (string Name in Each.Stats.Keys) Order.TryAdd(Name, Order.Count);

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null) Found[Each] = Each.Stats.OrderBy(Pair => Order[Pair.Key]).Take(Most).Select(Pair => $"{Pair.Key} {Pair.Value.Text}").ToList();
            }

            return Found;
        }

        /// <summary>
        /// A number over the last hour, day or week, of one account, or with null of all together; an account that is not connected does not count then.
        /// </summary>
        public static StatLine StatHistory(ControlledAccount Of, string Name, StatSpan Span)
        {
            ControlledAccount[] All = Of != null ? new[] { Of } : Everyone();
            StatLine Line = new StatLine(Span == StatSpan.Hour ? StatSamples : Span == StatSpan.Day ? 24 * 3600 / StatDays.StepSeconds : StatDays.Steps, Span == StatSpan.Hour ? StatSampleSeconds : StatDays.StepSeconds);

            // The last step has only just begun
            Line.LastSeconds = Math.Clamp(Span == StatSpan.Hour ? Environment.TickCount64 / 1000.0 - System.Threading.Interlocked.Read(ref StatTick) * StatSampleSeconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds() % StatDays.StepSeconds, 0, Line.StepSeconds);

            foreach (ControlledAccount Each in All)
            {
                double[] Points = Span == StatSpan.Hour ? null : StatDays.Of(StateKey(Each.LinkedAccount, Each.Username), Name, Line.Points.Length);
                double Now = double.NaN;

                lock (StatLock)
                    if (Each.Stats != null && Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine))
                    {
                        if (Span == StatSpan.Hour && Mine.History != null)
                        {
                            Points = new double[StatSamples];

                            for (int i = 0; i < StatSamples; i++) Points[i] = Mine.History[(StatTick + 1 + i) % StatSamples];
                        }

                        if (Mine.Number is double Number && (Of != null || Each.IsOnline)) Now = Number;
                    }

                Line.Add(Points, Now);
            }

            return Line;
        }

        /// <summary>Forgets every figure (the button in the Stats tab). A script that is still running shows its next ones again.</summary>
        public static void ClearStats()
        {
            ControlledAccount[] All = Everyone();

            lock (StatLock)
                foreach (ControlledAccount Each in All) Each.Stats = null;

            System.Threading.Tasks.Task.Run(StatDays.Clear);
            StatsChanged();
        }

        /// <summary>The figures of the last week as text for a spreadsheet, or null when there are none.</summary>
        public static string StatsForSpreadsheet() => StatDays.Table(Everyone().Select(Each => (StateKey(Each.LinkedAccount, Each.Username), Each.ShownName)).ToList(), HiddenNames.Hide);
    }

    public enum StatSpan { Hour, Day, Week }

    /// <summary>A number over some time: what it was at each step, oldest first (NaN: nobody had it), what it is now, and how much it went up.</summary>
    public sealed class StatLine
    {
        public readonly double[] Points;
        public readonly int StepSeconds;
        public double Now = double.NaN;
        public double LastSeconds; // from the last of Points until now

        /// <summary>How much it went up while it was known, over all accounts. One that connects or leaves changes the sum, but nothing went up by that.</summary>
        public double Change { get; private set; }

        private const int LongestGap = 4;

        private readonly bool[] Counted; // the steps Change is about; the last is the one to now

        public StatLine(int Steps, int StepSeconds)
        {
            Points = new double[Steps];
            Counted = new bool[Steps];
            this.StepSeconds = StepSeconds;

            Array.Fill(Points, double.NaN);
        }

        public double Seconds => Counted.SkipLast(1).Count(Each => Each) * (double)StepSeconds + (Counted.LastOrDefault() ? LastSeconds : 0);

        internal void Add(double[] More, double Current)
        {
            if (!double.IsNaN(Current)) Now = double.IsNaN(Now) ? Current : Now + Current;

            if (More == null) return;

            int Before = -1; // the last step it was known at

            for (int i = 0; i <= Points.Length; i++)
            {
                double Value = i < Points.Length ? More[i] : Current;

                if (double.IsNaN(Value)) continue;

                if (i < Points.Length) Points[i] = double.IsNaN(Points[i]) ? Value : Points[i] + Value;

                // Over a short gap (it connected again, or was text for a moment) it went on; over a long one nobody knows
                if (Before >= 0 && i - Before <= LongestGap)
                {
                    Change += Value - More[Before];
                    Array.Fill(Counted, true, Before, i - Before);
                }

                Before = i;
            }
        }
    }
}
