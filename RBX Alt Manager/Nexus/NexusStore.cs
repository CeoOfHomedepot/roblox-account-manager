using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>Values that scripts send are kept as the JSON text they came in, and only looked at here, once, when they arrive.</summary>
    internal static class NexusJson
    {
        /// <summary>The most one value may take, as UTF-8. A client's message may be 256 KB, and text inside text grows when it is escaped.</summary>
        public const int MaxValueBytes = 64 * 1024;

        private const int MaxDepth = 32;

        /// <summary>
        /// Why this text cannot be kept as a value, or null when it can. Everything let through is one strict JSON value that
        /// every client can read back: one that is not would break the whole answer it is later put in, also for other accounts.
        /// </summary>
        public static string Problem(string Json, int MaxBytes = MaxValueBytes)
        {
            if (string.IsNullOrEmpty(Json)) return "There is no value.";
            if (Json.Length > MaxBytes || Encoding.UTF8.GetByteCount(Json) > MaxBytes) return $"The value is too large (at most {MaxBytes / 1024} KB).";

            try
            {
                Utf8JsonReader Reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(Json), new JsonReaderOptions { MaxDepth = MaxDepth });

                while (Reader.Read())
                    switch (Reader.TokenType)
                    {
                        case JsonTokenType.Number:
                            if (!Reader.TryGetDouble(out double Number) || !double.IsFinite(Number)) return "The value holds a number that is too large.";
                            break;

                        case JsonTokenType.String:
                        case JsonTokenType.PropertyName:
                            if (Reader.ValueIsEscaped) Reader.GetString(); // throws on half a character (a lone \ud800), which some readers refuse
                            break;
                    }

                return null;
            }
            catch (Exception x) when (x is System.Text.Json.JsonException || x is InvalidOperationException) { return $"The value cannot be read, or is nested more than {MaxDepth} deep."; }
        }

        public static bool TryNumber(string Json, out double Number) =>
            double.TryParse(Json, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out Number) && double.IsFinite(Number);

        public static string FromNumber(double Number) => Number.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Named values kept in memory. Each change is written down before it counts as made (<see cref="ChangeLog"/>), so a crash
    /// loses none; the file with all of them is written a moment later, never on the thread that changed them.
    /// Safe from any thread. Each change of a value gives it a new version, so "change it only if nobody else did" is possible.
    /// </summary>
    internal sealed class NexusStore
    {
        public sealed class Entry
        {
            public string Json, By;
            public long Version;
            public bool Kept = true; // on the disk, one way or the other: a crash does not take it
        }

        private const int SaveDelayMs = 1000, SaveBytesPerMs = 256; // so a full store of 4 MB is written every 16 seconds at most, not every second

        private readonly string FilePath, What;
        private readonly int MaxKeys;
        private readonly long MaxBytes;

        private readonly object Sync = new object();  // the values
        private readonly object Writing = new object(); // the file; taken before Sync, never inside it
        private readonly Dictionary<string, Entry> Values = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private long Bytes, LastVersion = DateTime.UtcNow.Ticks; // later than any version an earlier run gave out
        private bool Loaded, Unsaved, SavePlanned;
        private bool NotRead; // the file is still the one that could not be read
        private long LastSave; // Environment.TickCount64
        private readonly ChangeLog Changes;

        private const long MostChanges = 16 * 1024 * 1024; // then the whole file is written sooner, or a script that never stops could fill the disk
        private const int TryAgainMs = 10000;

        public NexusStore(string FilePath, string What, int MaxKeys, long MaxBytes)
        {
            this.FilePath = FilePath;
            this.What = What;
            this.MaxKeys = MaxKeys;
            this.MaxBytes = MaxBytes;
            Changes = new ChangeLog(FilePath, What);
        }

        private static long SizeOf(string Key, string Json) => Encoding.UTF8.GetByteCount(Key) + (long)Encoding.UTF8.GetByteCount(Json); // counted as the limit of one value is

        public Entry Get(string Key)
        {
            lock (Sync) return Values.TryGetValue(Key, out Entry Found) ? Found : null;
        }

        public List<KeyValuePair<string, Entry>> List(string Prefix = null)
        {
            lock (Sync) return string.IsNullOrEmpty(Prefix) ? Values.ToList() : Values.Where(Each => Each.Key.StartsWith(Prefix, StringComparison.Ordinal)).ToList();
        }

        public (int Count, long Bytes) Size { get { lock (Sync) return (Values.Count, Bytes); } }

        /// <summary>
        /// Puts a value (already checked with <see cref="NexusJson.Problem"/>) under a key; null takes the key away. With
        /// <paramref name="IfVersion"/> only when that is still its version (0: only when there is none). Returns why not, or null;
        /// <paramref name="Now"/> is what the key holds afterwards, whatever happened. <paramref name="Kept"/> is false when it was
        /// done but could not be written yet: a crash would take it.
        /// </summary>
        public string Set(string Key, string Json, string By, long? IfVersion, out Entry Now, out bool Conflict, out bool Kept)
        {
            lock (Sync)
            {
                Values.TryGetValue(Key, out Now);

                Conflict = IfVersion != null && IfVersion.Value != (Now?.Version ?? 0);

                Kept = true;

                return Conflict ? "The value was changed by someone else." : Put(Key, Json, By, ref Now, ref Kept);
            }
        }

        /// <summary>Adds to a number (one that is not there counts as 0), in one step, so two at once both count.</summary>
        public string Add(string Key, double Amount, string By, out Entry Now, out bool Kept)
        {
            Kept = true;

            lock (Sync)
            {
                Values.TryGetValue(Key, out Now);

                double Sum = 0;

                if (Now != null && !NexusJson.TryNumber(Now.Json, out Sum)) return $"{Key} does not hold a number.";

                Sum += Amount;

                return double.IsFinite(Sum) ? Put(Key, NexusJson.FromNumber(Sum), By, ref Now, ref Kept) : "The number would be too large.";
            }
        }

        // Call inside Sync, with what the key holds now.
        private string Put(string Key, string Json, string By, ref Entry Now, ref bool Kept)
        {
            if (Json == null)
            {
                if (Now == null) return null;

                Values.Remove(Key);
                Bytes -= SizeOf(Key, Now.Json);
                Now = null;
            }
            else
            {
                long Change = SizeOf(Key, Json) - (Now == null ? 0 : SizeOf(Key, Now.Json));

                if (Now == null && Values.Count >= MaxKeys) return $"There are already {MaxKeys} values. Remove some first.";
                if (Change > 0 && Bytes + Change > MaxBytes) return $"There is no room left ({MaxBytes / 1024 / 1024} MB in all). Remove some values first.";

                Values[Key] = Now = new Entry { Json = Json, By = By, Version = ++LastVersion };
                Bytes += Change;
            }

            Kept = WriteDown(Key, Now);
            PlanSave();

            return null;
        }

        // Call inside Sync, once the value is changed. Now: null when it was taken away.
        private bool WriteDown(string Key, Entry Now)
        {
            if (Changes.Add(JsonConvert.SerializeObject(new Saved { Key = Key, Json = Now?.Json, By = Now?.By, Version = Now?.Version ?? 0 }))) return true;

            if (Now != null) Now.Kept = false;

            SaveProblems.Failed(What, "The newest changes could not be written to the disk.", Save);

            return false;
        }

        /// <summary>Takes away every value whose key fits. Returns the keys that went.</summary>
        public List<string> RemoveWhere(Func<string, bool> Fits)
        {
            lock (Sync)
            {
                List<string> Gone = Values.Keys.Where(Fits).ToList();

                foreach (string Key in Gone)
                {
                    Bytes -= SizeOf(Key, Values[Key].Json);
                    Values.Remove(Key);
                    WriteDown(Key, null);
                }

                if (Gone.Count > 0) PlanSave();

                return Gone;
            }
        }

        #region The file

        private sealed class Saved
        {
            public string Key, Json, By;
            public long Version;
        }

        /// <summary>Reads the saved values, the first time it is called.</summary>
        public void Load()
        {
            lock (Sync)
            {
                if (Loaded) return;

                Loaded = true;

                try
                {
                    if (WholeFile.Read(FilePath) is string Text)
                        foreach (Saved Each in JsonConvert.DeserializeObject<List<Saved>>(Text) ?? new List<Saved>())
                            if (Each == null || !Values.ContainsKey(Each.Key ?? "")) TakeIn(Each, true);
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Account Control: could not read {What}, so its file is put aside as \"{Path.GetFileName(FilePath)}.unread\" and not written over: {x.Message}");

                    NotRead = true;
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: could not read {What}: {x.Message}");

                    try { File.Copy(FilePath, FilePath + ".damaged", true); } catch { } // the next save would take its place
                }

                // What changed after that file was written: the app crashed, or was ended, before it could write another
                int Found = 0, Unreadable = 0;

                foreach (string Line in Changes.Read())
                {
                    Found++;

                    Saved Each = null;

                    try { Each = JsonConvert.DeserializeObject<Saved>(Line); } catch (Newtonsoft.Json.JsonException) { } // cut off: the PC went off while it was written

                    if (string.IsNullOrEmpty(Each?.Key)) { Unreadable++; continue; }

                    if (Values.Remove(Each.Key, out Entry Old)) Bytes -= SizeOf(Each.Key, Old.Json);
                    if (Each.Json != null) TakeIn(Each, false); // it fitted when it was made; on the way there it may not, when the file is from after that
                }

                if (Found == 0) return;

                Program.Logger.Info($"Account Control: {Found - Unreadable} change(s) of {What} were not in its file yet and were put back{(Unreadable > 0 ? $"; {Unreadable} could not be read" : "")}");
                PlanSave();
            }
        }

        // Call inside Sync, for a key that is not there.
        private void TakeIn(Saved Each, bool Limited)
        {
            if (string.IsNullOrEmpty(Each?.Key) || NexusJson.Problem(Each.Json) != null) return;
            if (Limited && (Values.Count >= MaxKeys || Bytes + SizeOf(Each.Key, Each.Json) > MaxBytes)) return;

            // As it was, so a client that comes back after a restart is only told of what really changed
            bool Known = Each.Version > 0 && Each.Version < long.MaxValue / 2;

            if (Known) LastVersion = Math.Max(LastVersion, Each.Version);

            Values[Each.Key] = new Entry { Json = Each.Json, By = Each.By, Version = Known ? Each.Version : ++LastVersion };
            Bytes += SizeOf(Each.Key, Each.Json);
        }

        // Call inside Sync. One save covers everything that changes within its delay, however fast scripts write.
        private void PlanSave()
        {
            Unsaved = true;

            if (SavePlanned) return;

            SavePlanned = true;

            Task.Delay(SaveDelayMs).ContinueWith(_ => SaveWhenDue(), TaskScheduler.Default);
        }

        // The whole file is written each time, so a script that never stops changing values could keep the disk busy: the
        // more there is to write, the longer after the last time. What changes after a quiet while is still saved at once.
        private void SaveWhenDue()
        {
            lock (Sync)
                if (Unsaved && Changes.Length < MostChanges && LastSave != 0 && Environment.TickCount64 - LastSave < Bytes / SaveBytesPerMs)
                {
                    SavePlanned = false;
                    PlanSave();
                    return;
                }

            Save();
        }

        /// <summary>Writes what has changed since the last time. Called by itself after a change, and when Account Control stops.</summary>
        public void Save()
        {
            lock (Writing)
            {
                List<Saved> Now;
                long UpTo;

                lock (Sync)
                {
                    SavePlanned = false;

                    if (!Unsaved) return;

                    Unsaved = false;
                    LastSave = Environment.TickCount64;
                    UpTo = Changes.Cut();
                    Now = Values.Select(Each => new Saved { Key = Each.Key, Json = Each.Value.Json, By = Each.Value.By, Version = Each.Value.Version }).ToList(); // the texts themselves are not copied
                }

                try
                {
                    if (NotRead) { WholeFile.SetAside(FilePath); NotRead = false; }

                    WholeFile.Write(FilePath, Target => Newtonsoft.Json.JsonSerializer.CreateDefault().Serialize(Target, Now));

                    lock (Sync) Changes.Drop(UpTo);

                    SaveProblems.Saved(What);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: could not save {What}: {x.Message}");

                    lock (Sync) Unsaved = true;

                    // By itself too: a virus scanner or a backup may only have had the file open for a moment
                    Task.Delay(TryAgainMs).ContinueWith(_ => { lock (Sync) if (Unsaved) PlanSave(); }, TaskScheduler.Default);

                    SaveProblems.Failed(What, x.Message, Save);
                }
            }
        }

        #endregion
    }
}
