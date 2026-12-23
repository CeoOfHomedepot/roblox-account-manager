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
            public float[] History; // one entry per NexusServer.StatTick, only for numbers; NaN where there is none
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
        private static long StatTick, StatVersion, NextStatSample;

        /// <summary>Goes up when anything in <see cref="StatTable"/> may have changed.</summary>
        public static long StatsVersion => System.Threading.Interlocked.Read(ref StatVersion);

        internal static string SetStats(ControlledAccount Of, JObject Given)
        {
            string Wrong = null;

            lock (StatLock)
            {
                foreach (JProperty Each in Given.Properties())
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

                        if (Mine.History == null) { Mine.History = new float[StatSamples]; Array.Fill(Mine.History, float.NaN); }
                    }
                    else
                    {
                        Mine.Number = null;
                        Mine.History = null;
                        Mine.Text = Found.Type == JTokenType.Boolean ? ((bool)Found ? "Yes" : "No") : CleanText((string)Found, MaxStatText);
                    }
                }

                if (Of.Stats?.Count == 0) Of.Stats = null;
            }

            System.Threading.Interlocked.Increment(ref StatVersion);

            return Wrong;
        }

        /// <summary>12,345.67, or 1.23E+20 when it is too long to read.</summary>
        public static string StatText(double Number) => Math.Abs(Number) >= 1e15 ? Number.ToString("0.##E+0", CultureInfo.CurrentCulture) : Number.ToString("#,0.##", CultureInfo.CurrentCulture);

        // Called every 2 seconds; every 30 it writes down what each number is now.
        private static void SampleStats(ControlledAccount[] All)
        {
            long Now = Environment.TickCount64;

            if (Now < NextStatSample) return;

            NextStatSample = Now + StatSampleSeconds * 1000;

            lock (StatLock)
            {
                StatTick++;

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        foreach (ControlledAccount.Stat Mine in Each.Stats.Values)
                            if (Mine.History != null) Mine.History[StatTick % StatSamples] = Each.IsOnline ? (float)Mine.Number.Value : float.NaN;
            }

            System.Threading.Interlocked.Increment(ref StatVersion);
        }

        public static StatTable StatsNow()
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

                foreach (ControlledAccount Each in All)
                    if (Each.Stats != null)
                        Table.Rows.Add(new StatTable.Row { Account = Each, Cells = Table.Names.Select(Name => Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine) ? Mine.Text : null).ToArray() });
            }

            return Table;
        }

        /// <summary>
        /// A number over the last hour, oldest first, one point every <see cref="StatSampleSeconds"/>, and what it is now (NaN: no
        /// account has it). Of one account, or with null of all together; an account that is not connected does not count then.
        /// </summary>
        public static float[] StatHistory(ControlledAccount Of, string Name, out double Now)
        {
            ControlledAccount[] All = Of != null ? new[] { Of } : Everyone();
            float[] Points = new float[StatSamples];

            Array.Fill(Points, float.NaN);
            Now = double.NaN;

            lock (StatLock)
                foreach (ControlledAccount Each in All)
                {
                    if (Each.Stats == null || !Each.Stats.TryGetValue(Name, out ControlledAccount.Stat Mine) || Mine.History == null) continue;

                    for (int i = 0; i < StatSamples; i++)
                    {
                        float At = Mine.History[(StatTick + 1 + i) % StatSamples];

                        if (!float.IsNaN(At)) Points[i] = float.IsNaN(Points[i]) ? At : Points[i] + At;
                    }

                    if (Of != null || Each.IsOnline) Now = double.IsNaN(Now) ? Mine.Number.Value : Now + Mine.Number.Value;
                }

            return Points;
        }

        /// <summary>Forgets every figure (the button in the Stats tab). A script that is still running shows its next ones again.</summary>
        public static void ClearStats()
        {
            ControlledAccount[] All = Everyone();

            lock (StatLock)
                foreach (ControlledAccount Each in All) Each.Stats = null;

            System.Threading.Interlocked.Increment(ref StatVersion);
        }
    }
}
