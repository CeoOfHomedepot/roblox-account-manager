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
    /// Named values kept in memory and saved to one file a moment after they change, never on the thread that changed them.
    /// Safe from any thread. Each change of a value gives it a new version, so "change it only if nobody else did" is possible.
    /// </summary>
    internal sealed class NexusStore
    {
        public sealed class Entry
        {
            public string Json, By;
            public long Version;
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
        private long LastSave; // Environment.TickCount64

        public NexusStore(string FilePath, string What, int MaxKeys, long MaxBytes)
        {
            this.FilePath = FilePath;
            this.What = What;
            this.MaxKeys = MaxKeys;
            this.MaxBytes = MaxBytes;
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
        /// <paramref name="Now"/> is what the key holds afterwards, whatever happened.
        /// </summary>
        public string Set(string Key, string Json, string By, long? IfVersion, out Entry Now, out bool Conflict)
        {
            lock (Sync)
            {
                Values.TryGetValue(Key, out Now);

                Conflict = IfVersion != null && IfVersion.Value != (Now?.Version ?? 0);

                return Conflict ? "The value was changed by someone else." : Put(Key, Json, By, ref Now);
            }
        }

        /// <summary>Adds to a number (one that is not there counts as 0), in one step, so two at once both count.</summary>
        public string Add(string Key, double Amount, string By, out Entry Now)
        {
            lock (Sync)
            {
                Values.TryGetValue(Key, out Now);

                double Sum = 0;

                if (Now != null && !NexusJson.TryNumber(Now.Json, out Sum)) return $"{Key} does not hold a number.";

                Sum += Amount;

                return double.IsFinite(Sum) ? Put(Key, NexusJson.FromNumber(Sum), By, ref Now) : "The number would be too large.";
            }
        }

        // Call inside Sync, with what the key holds now.
        private string Put(string Key, string Json, string By, ref Entry Now)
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

            PlanSave();

            return null;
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
                    if (!File.Exists(FilePath)) return;

                    foreach (Saved Each in JsonConvert.DeserializeObject<List<Saved>>(File.ReadAllText(FilePath)) ?? new List<Saved>())
                    {
                        if (string.IsNullOrEmpty(Each?.Key) || NexusJson.Problem(Each.Json) != null || Values.ContainsKey(Each.Key)) continue;
                        if (Values.Count >= MaxKeys || Bytes + SizeOf(Each.Key, Each.Json) > MaxBytes) break;

                        // As it was, so a client that comes back after a restart is only told of what really changed
                        bool Known = Each.Version > 0 && Each.Version < long.MaxValue / 2;

                        if (Known) LastVersion = Math.Max(LastVersion, Each.Version);

                        Values[Each.Key] = new Entry { Json = Each.Json, By = Each.By, Version = Known ? Each.Version : ++LastVersion };
                        Bytes += SizeOf(Each.Key, Each.Json);
                    }
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: could not read {What}: {x.Message}");

                    try { File.Copy(FilePath, FilePath + ".damaged", true); } catch { } // the next save would take its place
                }
            }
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
                if (Unsaved && LastSave != 0 && Environment.TickCount64 - LastSave < Bytes / SaveBytesPerMs)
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

                lock (Sync)
                {
                    SavePlanned = false;

                    if (!Unsaved) return;

                    Unsaved = false;
                    LastSave = Environment.TickCount64;
                    Now = Values.Select(Each => new Saved { Key = Each.Key, Json = Each.Value.Json, By = Each.Value.By, Version = Each.Value.Version }).ToList(); // the texts themselves are not copied
                }

                try
                {
                    string Fresh = FilePath + ".new";

                    using (StreamWriter Target = new StreamWriter(Fresh, false, new UTF8Encoding(false)))
                        Newtonsoft.Json.JsonSerializer.CreateDefault().Serialize(Target, Now);

                    File.Move(Fresh, FilePath, true); // never half a file, also when the PC goes off in the middle
                    SaveProblems.Saved(What);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: could not save {What}: {x.Message}");

                    lock (Sync) Unsaved = true;

                    SaveProblems.Failed(What, x.Message, Save);
                }
            }
        }

        #endregion
    }
}
