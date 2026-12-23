using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus:SetStat(): figures an account's script shows the user, in the Stats tab and on a paired phone. Numbers are also
    // remembered over the last hour, for the graph. Nothing of this is saved: a script says its figures again when it connects.
    public partial class ControlledAccount
    {
        internal sealed class Stat
        {
            public string Text;     // as it is shown
            public double? Number;  // null: it is text
            public double[] History; // one entry per NexusServer.StatTick, once it was a number; NaN where there is none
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
        public List<Row> Rows = new List<Row>();
    }

    public static partial class NexusServer
    {
        public const int StatSamples = 120, StatSampleSeconds = 30; // an hour

        private const int MaxStatsEach = 30, MaxStatName = 40, MaxStatText = 100;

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

            lock (StatLock)
            {
                if (Tick == StatTick) return;

                long Missed = Math.Min(Tick - StatTick - 1, StatSamples - 1);

                StatTick = Tick;

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        foreach (ControlledAccount.Stat Mine in Each.Stats.Values)
                            if (Mine.History != null)
                            {
                                for (long i = 1; i <= Missed; i++) Mine.History[(Tick - i) % StatSamples] = double.NaN;

                                Mine.History[Tick % StatSamples] = Each.IsOnline ? Mine.Number ?? double.NaN : double.NaN;
                            }
            }

            StatsChanged();
        }

        /// <param name="Columns">Of how many names the rows hold a cell. Every account may have names of its own, so all of them would be far too many.</param>
        /// <param name="Before">The names that were shown until now: those that are still there keep their place, in front of new ones.</param>
        public static StatTable StatsNow(int Columns, List<string> Before)
        {
            StatTable Table = new StatTable();
            ControlledAccount[] All = Everyone();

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
                    List<string> Kept = Before.Where(Known.Remove).ToList(); // what is left in Known is new

                    Table.Names = Kept.Concat(Table.Names.Where(Known.Contains)).ToList();
                }

                string[] Shown = Table.Names.Take(Columns).ToArray();

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        Table.Rows.Add(new StatTable.Row { Account = Each, Cells = Shown.Select(Name => Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine) ? Mine.Text : null).ToArray() });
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
        /// A number over the last hour, oldest first, one point every <see cref="StatSampleSeconds"/>, and what it is now (NaN: no
        /// account has it). Of one account, or with null of all together; an account that is not connected does not count then.
        /// </summary>
        public static double[] StatHistory(ControlledAccount Of, string Name, out double Now)
        {
            ControlledAccount[] All = Of != null ? new[] { Of } : Everyone();
            double[] Points = new double[StatSamples];

            Array.Fill(Points, double.NaN);
            Now = double.NaN;

            lock (StatLock)
                foreach (ControlledAccount Each in All)
                {
                    if (Each.Stats == null || !Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine) || Mine.History == null) continue;

                    for (int i = 0; i < StatSamples; i++)
                    {
                        double At = Mine.History[(StatTick + 1 + i) % StatSamples];

                        if (!double.IsNaN(At)) Points[i] = double.IsNaN(Points[i]) ? At : Points[i] + At;
                    }

                    if (Mine.Number is double Number && (Of != null || Each.IsOnline)) Now = double.IsNaN(Now) ? Number : Now + Number;
                }

            return Points;
        }

        /// <summary>Forgets every figure (the button in the Stats tab). A script that is still running shows its next ones again.</summary>
        public static void ClearStats()
        {
            ControlledAccount[] All = Everyone();

            lock (StatLock)
                foreach (ControlledAccount Each in All) Each.Stats = null;

            StatsChanged();
        }
    }
}
