using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// How long each account has had a game open. <see cref="ClientMonitor"/> tells it from when to when; it is added up per
    /// day and in total, and kept in Playtime.json next to the app: user ids and seconds, nothing else.
    ///
    /// Everything is measured on <see cref="Clock"/>, which stands still while the PC sleeps and doesn't care about the PC's
    /// time being changed. The file says up to when it was counted, so a game that stays open while the app is closed or
    /// restarted is neither counted twice nor left out.
    /// </summary>
    internal static class Playtime
    {
        public const string SettingKey = "CountPlaytime";

        private const int KeepDays = 14;      // days with playtime kept for each account; the older ones are only in the total
        private const long SaveEvery = 10 * 60;
        private const long MaxFile = 16 * 1024 * 1024, MaxTotal = 1L << 40; // far more than the app ever writes: a restored or hand-made file must not fill the memory or overflow a sum

        private static readonly string FileName = Path.Combine(Program.DataFolder, "Playtime.json");

        /// <summary>A stretch of time an account had a game open, in seconds of <see cref="Clock"/>.</summary>
        internal readonly record struct Stretch(long UserID, long From, long To);

        private sealed class Entry
        {
            public long Total;
            public Dictionary<int, long> Days = new Dictionary<int, long>(); // by date, as 20261231
        }

        private sealed class Contents
        {
            public long CountedTo; // Clock
            public Dictionary<long, Entry> Accounts = new Dictionary<long, Entry>();
        }

        private static readonly object Sync = new object(); // everything below
        private static Contents Data;       // null until it is needed
        private static long? CountedTo;     // Clock; null until the first look
        private static long SavedAt = long.MinValue / 2;
        private static bool Dirty, SaveFailed;
        private static volatile bool Removed; // accounts were removed since the app was opened, so an empty list is one the user emptied

        /// <summary>The "Count playtime" setting.</summary>
        public static bool On { get; private set; }

        /// <summary>Why some playtime can't be shown, or null.</summary>
        public static string Problem { get; private set; }

        /// <summary>Seconds this PC has been awake since it was started.</summary>
        public static long Clock => QueryUnbiasedInterruptTime(out ulong Time) ? (long)(Time / 10_000_000) : Environment.TickCount64 / 1000;

        [DllImport("kernel32.dll")] private static extern bool QueryUnbiasedInterruptTime(out ulong Time);

        public static void LoadSetting() => On = AccountManager.General.Get<bool>(SettingKey);

        /// <summary>The setting was changed: what was played while it was off is never counted.</summary>
        public static void SettingChanged()
        {
            lock (Sync)
            {
                LoadSetting();
                CountedTo = Clock;
            }

            ClientMonitor.LoadSetting();

            if (!On) _ = Task.Run(Save);
        }

        #region Counting

        /// <summary>
        /// Adds what was played since the last call. Several games of one account at the same time count once.
        /// Now is <see cref="Clock"/> and Utc the PC's time at that moment, which only decides the day.
        /// </summary>
        internal static void Count(List<Stretch> Played, long Now, DateTime Utc)
        {
            lock (Sync)
            {
                if (!On) return;

                bool StillPlaying = false;

                if (Played.Count > 0)
                {
                    if (!Load()) return; // in use by another program: the next call counts from the same point

                    long Start = CountedTo ?? (Data.CountedTo <= Now ? Data.CountedTo : 0); // the PC was restarted since: every open game is newer
                    Dictionary<long, long> Covered = new Dictionary<long, long>();

                    Played.Sort((One, Other) => One.From.CompareTo(Other.From));

                    foreach (Stretch Each in Played)
                    {
                        long From = Math.Max(Each.From, Covered.GetValueOrDefault(Each.UserID, Start)), To = Math.Min(Each.To, Now);

                        StillPlaying |= Each.To > Now; // one that ended in this very second did end

                        if (To <= From) continue;

                        Add(Each.UserID, To - From, Utc.AddSeconds(To - Now));
                        Covered[Each.UserID] = To;
                    }
                }

                CountedTo = Now;

                // With nobody playing any more it is saved at once: the next look can be days away. When that fails, not again with every look
                if (Dirty && (Now - SavedAt >= SaveEvery || (!StillPlaying && (Played.Count > 0 || !SaveFailed)))) Save();
            }
        }

        private static void Add(long UserID, long Seconds, DateTime EndUtc)
        {
            if (!Data.Accounts.TryGetValue(UserID, out Entry Found)) Data.Accounts[UserID] = Found = new Entry();

            Found.Total += Seconds;
            Dirty = true;

            // Day by day, from the last one back
            for (DateTime End = EndUtc; Seconds > 0;)
            {
                DateTime Day = End.AddTicks(-1).ToLocalTime().Date;
                long Part = Math.Clamp((long)Math.Ceiling((End - Day.ToUniversalTime()).TotalSeconds), 1, Seconds);
                int Key = KeyOf(Day);

                Found.Days[Key] = Found.Days.GetValueOrDefault(Key) + Part;
                Seconds -= Part;
                End = End.AddSeconds(-Part);
            }

            if (Found.Days.Count <= KeepDays) return;

            // The furthest from today goes, not the oldest: days from a clock that was wrong must not push out the real ones
            int Today = KeyOf(EndUtc.ToLocalTime());

            foreach (int Far in Found.Days.Keys.OrderBy(Each => Math.Abs((long)Each - Today)).Skip(KeepDays).ToList()) Found.Days.Remove(Far);
        }

        private static int KeyOf(DateTime Day) => Day.Year * 10000 + Day.Month * 100 + Day.Day;

        #endregion

        #region Showing

        /// <summary>False while the file can't be opened: Problem says why.</summary>
        public static bool Readable { get { lock (Sync) return Load(); } }

        /// <summary>Seconds played today, in the last 7 days (today is one of them) and in total. Up to half a minute behind.</summary>
        public static (long Today, long Week, long Total) Of(long UserID) => Of(UserID, DateTime.Now);

        internal static (long Today, long Week, long Total) Of(long UserID, DateTime Now)
        {
            lock (Sync)
            {
                if (!Load() || !Data.Accounts.TryGetValue(UserID, out Entry Found)) return default;

                long Week = 0;

                for (int i = 0; i < 7; i++) Week += Found.Days.GetValueOrDefault(KeyOf(Now.AddDays(-i)));

                return (Found.Days.GetValueOrDefault(KeyOf(Now)), Week, Found.Total);
            }
        }

        public static string Format(long Seconds) =>
            Seconds <= 0 ? "–" : Seconds < 60 ? "< 1 min" : Seconds < 3600 ? $"{Seconds / 60} min" : $"{Seconds / 3600:N0} h {Seconds % 3600 / 60:00} min";

        #endregion

        #region The file

        /// <summary>Reads the file the first time it is needed. False while it can't be opened. Under Sync.</summary>
        private static bool Load()
        {
            if (Data != null) return true;

            try
            {
                FileInfo Info = new FileInfo(FileName);

                if (Info.Exists && Info.Length > MaxFile) throw new InvalidDataException();

                Contents Read = Info.Exists ? JsonConvert.DeserializeObject<Contents>(File.ReadAllText(FileName)) : new Contents();

                if (Read?.Accounts == null || Read.Accounts.Values.Any(Each => Each?.Days == null || Each.Total is < 0 or > MaxTotal || Each.Days.Values.Any(Day => Day < 0 || Day > Each.Total))) throw new InvalidDataException();

                Data = Read;
                Problem = null;
                return true;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                if (Problem == null) Program.Logger.Warn($"Playtime.json can't be opened, it is tried again: {x.Message}");

                Problem = "The saved playtime can't be opened right now. Another program may be using Playtime.json.";
                return false;
            }
            catch (Exception x) // damaged: kept, never written over
            {
                string Kept = $"{FileName}.{DateTime.Now:yyyyMMdd-HHmmss}.unreadable";

                try { File.Move(FileName, Kept); }
                catch (Exception y) when (y is IOException || y is UnauthorizedAccessException) { Problem = "The saved playtime is damaged and can't be set aside, so nothing is counted."; return false; }

                Program.Logger.Error($"Playtime.json could not be read, so it is kept as {Path.GetFileName(Kept)} and playtime starts again ({x.GetType().Name})"); // not its message: that repeats what is in the file

                Problem = $"The playtime saved before could not be read. It is kept as {Path.GetFileName(Kept)}, and counting has started again.";
                Data = new Contents();
                return true;
            }
        }

        /// <summary>Writes what is not saved yet, without the accounts that are no longer in the app. False when that failed. Any thread.</summary>
        public static bool Save()
        {
            lock (Sync) return !(Dirty || Removed) || (Load() && Write());
        }

        private static bool Write() // under Sync, with Data loaded
        {
            SavedAt = Clock; // also when it fails: tried again with the next save

            try
            {
                Account[] Known = AccountManager.AccountsAndRemoved(); // one just removed keeps its playtime until it can't be put back any more

                if (!AccountManager.SavingIsBlocked && (Known.Length > 0 || Removed)) // else the list is one that could not be read
                {
                    HashSet<long> Ids = Known.Select(Each => Each.RobloxId).ToHashSet();

                    foreach (long Each in Data.Accounts.Keys)
                        if (!Ids.Contains(Each)) { Data.Accounts.Remove(Each); Dirty = true; }
                }

                if (Data.Accounts.Count == 0 && !File.Exists(FileName)) Dirty = false; // nothing to keep, now or at the next look

                if (!Dirty) { SaveProblems.Saved("the playtime"); return true; }

                Data.CountedTo = CountedTo ?? Data.CountedTo;

                string Part = FileName + ".tmp"; // swapped in when complete

                AccountManager.WriteRestricted(Part, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Data))); // who played when: not for the PC's other users
                AccountManager.AllowReplacing(FileName);
                File.Move(Part, FileName, true);

                Dirty = SaveFailed = false;
                SaveProblems.Saved("the playtime");
                return true;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Warn($"Playtime.json could not be saved, it is tried again later: {x.Message}");
                SaveFailed = true;
                SaveProblems.Failed("the playtime", x.Message, () => Save());
                return false;
            }
        }

        /// <summary>Removed accounts can't be put back any more: their playtime goes too. Any thread, also with the account list locked.</summary>
        public static void ForgetRemoved()
        {
            Removed = true;
            _ = Task.Run(async () =>
            {
                foreach (int Wait in new[] { 1, 10, 60 }) // another program may have the file open for a moment, and the next save can be days away
                {
                    if (Save()) return;

                    await Task.Delay(Wait * 1000);
                }

                Save();
            });
        }

        /// <summary>Every account starts again from zero, and the older copies the app kept are deleted. False when not all of that worked.</summary>
        public static bool Reset()
        {
            lock (Sync)
            {
                if (!Load()) return false;

                Data.Accounts.Clear();
                CountedTo = Clock;
                Dirty = true;

                if (!Write()) return false;

                try
                {
                    foreach (string Old in Directory.GetFiles(Program.DataFolder, "Playtime.json.*.unreadable")) File.Delete(Old);

                    string Replaced = Path.Combine(Program.DataFolder, "BeforeRestore", "Playtime.json");

                    if (File.Exists(Replaced)) File.Delete(Replaced);
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Warn($"An older copy of the playtime could not be deleted: {x.Message}");
                    return false;
                }

                Problem = null;
                return true;
            }
        }

        #endregion
    }
}
