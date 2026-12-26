using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    /// <summary>
    /// What the numbers of Hive:SetStat were over the last week, one every ten minutes, also after a restart. There is a file for each
    /// day, which is only added to: a line "+3 {account and name}" says what 3 stands for from there on, and "2981234 3=500 4=7 ." what
    /// those were in that part of ten minutes (counted from 1970). A line without its dot was cut off when the PC went off. "- {account}"
    /// means that account was removed: nothing before that line counts for it.
    /// </summary>
    public static class StatDays
    {
        public const int StepSeconds = 600, Steps = 7 * 24 * 6;

        private const int MostEach = 30, MostSeries = 2000, StepsADay = 24 * 6;
        private const int MostNewADay = 300; // names of one account: with this many from everyone, a day still fits in its file
        private const long MostADay = 16 * 1024 * 1024;

        private sealed class Series
        {
            public string Of, Name;
            public readonly List<(long Step, double Value)> Points = new List<(long, double)>(); // oldest first, only those there are
            public string File; // in which its Number was written down
            public int Number;

            public void Add(long Step, double Value)
            {
                // The clock was set back: what is later than now is from a time that has not been
                while (Points.Count > 0 && Points[^1].Step > Step) Points.RemoveAt(Points.Count - 1);

                if (Points.Count > 0 && Points[^1].Step == Step) return;

                Points.Add((Step, Value));

                if (Points.Count >= Steps + StepsADay) Points.RemoveRange(0, Points.Count - Steps);
            }
        }

        private sealed class Known
        {
            public string Of, Name;
        }

        private static readonly string Folder = Path.Combine(Program.DataFolder, "Stat History");

        private static readonly object Sync = new object(); // nothing else is locked while it is held
        private static readonly object FileSync = new object(); // the files; taken before Sync
        private static readonly Dictionary<string, Dictionary<string, Series>> All = new Dictionary<string, Dictionary<string, Series>>(StringComparer.Ordinal); // by account (HiveServer.StateKey), then by name
        private static readonly Dictionary<string, int> NewToday = new Dictionary<string, int>(StringComparer.Ordinal); // how many names each account came up with
        private static readonly StringBuilder Unwritten = new StringBuilder();
        private static string UnwrittenTo, Today;
        private static int Count, LastId;
        private static long LastStep;
        private static Task Loading;
        private static bool Told;

        private static long StepNow => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / StepSeconds;
        private static string FileOf(long Step) => Path.Combine(Folder, DateTimeOffset.FromUnixTimeSeconds(Step * StepSeconds).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt");

        #region Reading and writing

        /// <summary>Reads what earlier runs left, once. True when that is done.</summary>
        public static bool Ready()
        {
            lock (Sync) Loading ??= Task.Run(Load);

            return Loading.IsCompleted;
        }

        private static void Load()
        {
            try
            {
                if (!Directory.Exists(Folder)) return;

                string Oldest = FileOf(StepNow - Steps);

                lock (FileSync)
                    foreach (string Each in Directory.GetFiles(Folder, "????-??-??.txt").OrderBy(Each => Each, StringComparer.Ordinal))
                        try
                        {
                            if (string.CompareOrdinal(Each, Oldest) < 0) File.Delete(Each);
                            else if (new FileInfo(Each).Length > MostADay * 2) Program.Logger.Error($"The stats of {Path.GetFileNameWithoutExtension(Each)} were left out: the file is far too large to be right.");
                            else Read(Each);
                        }
                        catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"The stats of {Path.GetFileNameWithoutExtension(Each)} could not be read: {x.Message}"); }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"The stats of the last days could not be read: {x.Message}"); }
            finally { HiveServer.StatsChanged(); }
        }

        // Of days that are too old, or with null of all days. One that is locked is no reason to keep the others, or to write nothing down.
        private static void Delete(string Before)
        {
            foreach (string Each in Directory.GetFiles(Folder, "????-??-??.txt"))
                if (Before == null || string.CompareOrdinal(Each, Before) < 0)
                    try { File.Delete(Each); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"The stats of {Path.GetFileNameWithoutExtension(Each)} could not be deleted: {x.Message}"); }
        }

        private static void Read(string From)
        {
            Dictionary<string, Known> Ids = new Dictionary<string, Known>(StringComparer.Ordinal);
            long First = StepNow - Steps, Last = StepNow;

            foreach (string Line in File.ReadLines(From))
            {
                int Space = Line.IndexOf(' ');

                if (Space < 1) continue;

                string Start = Line.Substring(0, Space);

                if (Start == "-")
                {
                    try { if (JsonConvert.DeserializeObject<string>(Line.Substring(Space)) is string Gone) lock (Sync) Drop(Gone); }
                    catch (JsonException) { }

                    continue;
                }

                if (Start[0] == '+')
                {
                    try { Ids[Start.Substring(1)] = JsonConvert.DeserializeObject<Known>(Line.Substring(Space)) is { Of: not null, Name: not null } Said && HiveServer.CleanText(Said.Name, HiveServer.MaxStatName) is { Length: > 0 } Name ? new Known { Of = Said.Of, Name = Name } : null; }
                    catch (JsonException) { Ids.Remove(Start.Substring(1)); }

                    continue;
                }

                if (!Line.EndsWith(" .", StringComparison.Ordinal) || !long.TryParse(Start, NumberStyles.None, CultureInfo.InvariantCulture, out long Step) || Step <= First || Step > Last) continue;

                lock (Sync)
                    foreach (string Each in Line.Substring(Space + 1, Line.Length - Space - 2).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int Is = Each.IndexOf('=');

                        if (Is > 0 && Ids.TryGetValue(Each.Substring(0, Is), out Known Mine) && Mine != null
                            && double.TryParse(Each.AsSpan(Is + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double Value) && double.IsFinite(Value)) Of(Mine.Of, Mine.Name)?.Add(Step, Value); // not made before it has a number: it would be the first to make room for another
                    }
            }
        }

        // Call inside Sync
        private static void Drop(string Account)
        {
            if (All.Remove(Account, out Dictionary<string, Series> Its)) Count -= Its.Count;
        }

        // Null when there are too many already. Scripts can make up names without end: an account's oldest one makes room for a new one.
        private static Series Of(string Account, string Name)
        {
            lock (Sync)
            {
                if (!All.TryGetValue(Account, out Dictionary<string, Series> Mine)) Mine = new Dictionary<string, Series>(StringComparer.Ordinal);
                if (Mine.TryGetValue(Name, out Series Found)) return Found;

                if (Mine.Count >= MostEach)
                {
                    Mine.Remove(Mine.Values.MinBy(Each => Each.Points.Count > 0 ? Each.Points[^1].Step : long.MaxValue).Name); // one without any was only just named: its numbers come next
                    Count--;
                }
                else if (Count >= MostSeries) return null;

                Count++;
                All[Account] = Mine;

                return Mine[Name] = new Series { Of = Account, Name = Name };
            }
        }

        // What is more than a week old, while the app stays open that long: it would take the place of others. Under Sync.
        private static void ForgetOld(long Until)
        {
            foreach ((string Account, Dictionary<string, Series> Mine) in All.ToList())
            {
                foreach (Series Each in Mine.Values.ToList())
                {
                    int Old = Each.Points.FindIndex(Point => Point.Step > Until);

                    if (Old > 0) Each.Points.RemoveRange(0, Old);
                    else if (Old < 0) { Mine.Remove(Each.Name); Count--; }
                }

                if (Mine.Count == 0) All.Remove(Account);
            }
        }

        // Whether this account may have one more name today. One that makes up names all the time would fill the day's file, and then nobody's numbers are kept.
        private static bool MayAdd(string Account, string Name) // under Sync
        {
            if (All.TryGetValue(Account, out Dictionary<string, Series> Mine) && Mine.ContainsKey(Name)) return true;

            int Before = NewToday.GetValueOrDefault(Account);

            if (Before >= MostNewADay) return false;

            NewToday[Account] = Before + 1;

            return true;
        }

        /// <summary>What each connected account's numbers are now. Of every ten minutes the first is kept. Call it now and then, from one thread.</summary>
        internal static void Add(List<(string Account, string Name, double Value)> Numbers)
        {
            if (!Ready()) return;

            long Step = StepNow;
            string To = FileOf(Step);

            lock (Sync)
            {
                StringBuilder New = new StringBuilder(), Values = new StringBuilder();

                if (Step != LastStep) ForgetOld(Step - Steps);
                if (Today != To) NewToday.Clear();

                (LastStep, Today) = (Step, To);

                foreach ((string Account, string Name, double Value) in Numbers.OrderBy(Each => !All.TryGetValue(Each.Account, out Dictionary<string, Series> Has) || !Has.ContainsKey(Each.Name))) // new names last: they take the place of one that is not among these
                {
                    Series Mine = double.IsFinite(Value) && MayAdd(Account, Name) ? Of(Account, Name) : null;

                    if (Mine == null || (Mine.Points.Count > 0 && Mine.Points[^1].Step == Step)) continue;

                    Mine.Add(Step, Value);

                    if (Mine.File != To)
                    {
                        Mine.File = To;
                        Mine.Number = ++LastId;
                        New.Append('+').Append(Mine.Number).Append(' ').Append(JsonConvert.SerializeObject(new Known { Of = Account, Name = Name })).Append('\n');
                    }

                    Values.Append(' ').Append(Mine.Number).Append('=').Append(Value.ToString("R", CultureInfo.InvariantCulture));
                }

                if (Values.Length == 0) return;

                Plan(To, New.Append(Step).Append(Values).Append(" .\n"));
            }

            Task.Run(Write);
        }

        // Call inside Sync, then Write outside of it
        private static void Plan(string To, StringBuilder Lines)
        {
            if (UnwrittenTo != To) Unwritten.Clear(); // of the day before, and could not be written until now

            UnwrittenTo = To;
            Unwritten.Append('\n').Append(Lines); // begins a line of its own: the last one may have been cut off
        }

        private static void Write()
        {
            lock (FileSync)
            {
                string To, Text;

                lock (Sync)
                {
                    if (Unwritten.Length == 0 || Program.Closed) return;

                    (To, Text) = (UnwrittenTo, Unwritten.ToString());
                    Unwritten.Clear();
                }

                try
                {
                    FileInfo There = new FileInfo(To);

                    if (!There.Exists)
                    {
                        Directory.CreateDirectory(Folder);
                        Delete(FileOf(StepNow - Steps));
                    }
                    else if (There.Length > MostADay) return; // names that change all the time

                    File.AppendAllText(To, Text);
                    Told = false;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    if (!Told) Program.Logger.Error($"The stats could not be written down: {x.Message}");

                    Told = true;

                    lock (Sync) if (UnwrittenTo == To && Unwritten.Length + Text.Length < MostADay) Unwritten.Insert(0, Text); // with the next ones
                }
            }
        }

        /// <summary>Forgets those of the accounts (<see cref="HiveServer.StateKey"/>) that were removed, on a thread of its own.</summary>
        internal static void Forget(Func<string, bool> Removed) => Task.Run(() =>
        {
            Ready();
            Loading.Wait();

            lock (Sync)
            {
                StringBuilder Lines = new StringBuilder();

                foreach (string Each in All.Keys.Where(Removed).ToList())
                {
                    Drop(Each);
                    Lines.Append("- ").Append(JsonConvert.SerializeObject(Each)).Append('\n');
                }

                if (Lines.Length == 0) return;

                Plan(FileOf(StepNow), Lines);
            }

            Write();
            HiveServer.StatsChanged();
        });

        /// <summary>Forgets all of it, also in the files. On another thread than the window's.</summary>
        internal static void Clear()
        {
            lock (FileSync)
            {
                lock (Sync)
                {
                    All.Clear();
                    Unwritten.Clear();
                    Count = 0;
                }

                try { if (Directory.Exists(Folder)) Delete(null); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"The stats of the last days could not be deleted: {x.Message}"); }
            }

            HiveServer.StatsChanged();
        }

        #endregion

        #region Looking at them

        /// <summary>The accounts of these that have any, and every name they have.</summary>
        internal static (HashSet<string> Accounts, List<string> Names) Kept(IEnumerable<string> Accounts)
        {
            HashSet<string> Have = new HashSet<string>(StringComparer.Ordinal), Names = new HashSet<string>(StringComparer.Ordinal);

            if (Ready())
                lock (Sync)
                    foreach (string Each in Accounts)
                        if (All.TryGetValue(Each, out Dictionary<string, Series> Mine) && Mine.Count > 0)
                        {
                            Have.Add(Each);
                            Names.UnionWith(Mine.Keys);
                        }

            return (Have, Names.ToList());
        }

        /// <summary>One account's number in each of the last steps, oldest first; NaN where there is none. Null when it has none at all.</summary>
        internal static double[] Of(string Account, string Name, int Last)
        {
            if (!Ready()) return null;

            long First = StepNow - Last + 1;

            lock (Sync)
            {
                if (!All.TryGetValue(Account, out Dictionary<string, Series> Mine) || !Mine.TryGetValue(Name, out Series Found)) return null;

                double[] Points = new double[Last];

                Array.Fill(Points, double.NaN);

                for (int i = Found.Points.Count - 1; i >= 0 && Found.Points[i].Step >= First; i--)
                    if (Found.Points[i].Step - First < Last) Points[Found.Points[i].Step - First] = Found.Points[i].Value;

                return Points;
            }
        }

        /// <summary>A table for a spreadsheet: a row for each account and time, a column for each name. Null when there is nothing.</summary>
        /// <param name="Accounts">Their keys, with the name to write for them.</param>
        internal static string Table(List<(string Account, string Shown)> Accounts, Func<string, string> ShownName)
        {
            if (!Ready()) return null;

            const int MostColumns = 100;
            CultureInfo Here = CultureInfo.CurrentCulture; // as the spreadsheet on this PC expects it
            string Between = Here.TextInfo.ListSeparator;

            List<(string Shown, List<(string Name, (long Step, double Value)[] Points)> Series)> Found = new List<(string, List<(string, (long, double)[])>)>();

            lock (Sync) // copied, so scripts are not kept waiting while it is written
                foreach ((string Account, string Shown) in Accounts)
                    if (All.TryGetValue(Account, out Dictionary<string, Series> Mine)) Found.Add((Shown, Mine.Values.Select(Each => (Each.Name, Each.Points.ToArray())).ToList()));

            // Those most accounts have, when there are too many
            List<string> Names = Found.SelectMany(Each => Each.Series).GroupBy(Each => Each.Name).OrderByDescending(Each => Each.Count()).Take(MostColumns).Select(Each => Each.Key).ToList();

            if (Names.Count == 0) return null;

            string Cell(string Text)
            {
                // A script chose it: a spreadsheet would run it as a formula. Some skip what can't be seen in front, or take the wide signs of Asian keyboards as well
                if (Text.SkipWhile(Each => char.IsWhiteSpace(Each) || char.IsControl(Each) || char.GetUnicodeCategory(Each) == UnicodeCategory.Format).Take(1).Any(Each => "=+-@＝＋－＠".Contains(Each))) Text = "'" + Text;

                return Text.Contains(Between) || Text.IndexOfAny(new[] { '"', '\n', '\r', ',', ';', '\t' }) >= 0 ? "\"" + Text.Replace("\"", "\"\"") + "\"" : Text;
            }

            // In quotes when Windows is set to the same sign between numbers and in them: it is a number to a spreadsheet all the same
            string Number(double Value)
            {
                string Written = Value.ToString("R", Here);

                return Written.Contains(Between) ? $"\"{Written}\"" : Written;
            }

            StringBuilder Text = new StringBuilder("Time").Append(Between).Append("Account");

            foreach (string Name in Names) Text.Append(Between).Append(Cell(ShownName(Name)));

            Text.Append("\r\n");

            Dictionary<string, int> Column = Names.Select((Name, i) => (Name, i)).ToDictionary(Each => Each.Name, Each => Each.i);

            foreach ((string Shown, List<(string Name, (long Step, double Value)[] Points)> Series) in Found)
            {
                SortedDictionary<long, double?[]> Rows = new SortedDictionary<long, double?[]>();

                foreach ((string Name, (long Step, double Value)[] Points) in Series)
                    if (Column.TryGetValue(Name, out int At))
                        foreach ((long Step, double Value) in Points)
                        {
                            if (!Rows.TryGetValue(Step, out double?[] Row)) Rows[Step] = Row = new double?[Names.Count];

                            Row[At] = Value;
                        }

                foreach ((long Step, double?[] Row) in Rows)
                {
                    Text.Append(DateTimeOffset.FromUnixTimeSeconds(Step * StepSeconds).LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(Between).Append(Cell(Shown));

                    foreach (double? Each in Row) Text.Append(Between).Append(Each is double Value ? Number(Value) : "");

                    Text.Append("\r\n");
                }
            }

            return Text.ToString();
        }

        #endregion
    }
}
