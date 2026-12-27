using log4net;
using log4net.Appender;
using log4net.Config;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager;
using RBX_Alt_Manager.UI;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for playtime. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string FileName = "Playtime.json";

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();

    [STAThread]
    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Args.Length > 1 ? Args[1] : null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string Extra)
    {
        string Picture = Extra != null && Extra != "-measure" ? Path.GetFullPath(Extra) : null;
        string Work = Path.Combine(Path.GetTempPath(), "RAMPlaytimeTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\n");

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        try
        {
            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));
            Check("on by default", (bool)P.GetProperty("On", Any).GetValue(null) && AccountManager.General.Get("CountPlaytime") == "true");

            if (Extra == "-measure") { Measure(); return 0; }

            Counting();
            Restarts();
            Days();
            AgainstBruteForce();
            TheFile();
            Damaged();
            Removing();
            Settings();
            Texts();
            Monitor();
            RealProcess();
            Windows(Picture);

            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.StartsWith("Playtime.json could not be read, so it is kept as")).Select(Each => Each.RenderedMessage).ToArray();
            Check("nothing went wrong in the app: " + string.Join(" | ", Errors), Errors.Length == 0);
            Check("no name in the log", !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains("_real") && !Each.RenderedMessage.Contains("background process"))); // RobloxBackground names the account a launch was handed over for
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    #region The app's insides

    private static readonly Type P = App("Classes.Playtime"), M = App("Classes.ClientMonitor");
    private static Type App(string Name) => typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager." + Name, true);
    private static T Static<T>(Type Of, string Name) => (T)Of.GetField(Name, Any).GetValue(null);
    private static void Set(Type Of, string Name, object Value) => Of.GetField(Name, Any).SetValue(null, Value);
    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);
    private static object Call(Type Of, string Name, params object[] With) => Of.GetMethod(Name, Any).Invoke(null, With);
    private static string Problem => (string)P.GetProperty("Problem", Any).GetValue(null);
    private static long Clock => (long)P.GetProperty("Clock", Any).GetValue(null);
    private static void Save() => Call(P, "Save");

    private static Account Make(string Name, long Id, bool Hidden = false) => new Account { Username = Name, RobloxId = Id, Hidden = Hidden, SignInWorked = true, SignInCookie = "x", TrackerId = "9" + Id };
    private static List<Account> Listed { get => AccountManager.ListedAccounts; set => AccountManager.ListedAccounts = value; }

    /// <summary>What the app knows after it was closed (saved or not) and opened again.</summary>
    private static void Restart(bool Saved = true)
    {
        if (Saved) Save();
        Set(P, "Data", null); Set(P, "CountedTo", null); Set(P, "Dirty", false); Set(P, "Removed", false); Set(P, "SavedAt", long.MinValue / 2);
        P.GetProperty("Problem", Any).SetValue(null, null);
    }

    private static void Fresh()
    {
        Restart(false);
        foreach (string Each in Directory.GetFiles(".", FileName + "*")) File.Delete(Each);
        Listed = Enumerable.Range(1, 9).Select(i => Make($"P{i}_real", i)).ToList();
    }

    private static readonly DateTime Noon = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Local);

    /// <summary>One look at the clock's Now, when the PC says At: the games open (To null) or just ended.</summary>
    private static void Look(long Now, DateTime At, params (long Id, long From, long? To)[] Games)
    {
        Type One = P.GetNestedType("Stretch", Any);
        IList Played = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(One));
        foreach (var Each in Games) Played.Add(Activator.CreateInstance(One, Each.Id, Each.From, Each.To ?? long.MaxValue));
        Call(P, "Count", Played, Now, At.ToUniversalTime());
    }

    private static (long Today, long Week, long Total) Of(long Id, DateTime? At = null) => ((long, long, long))P.GetMethod("Of", Any, new[] { typeof(long), typeof(DateTime) }).Invoke(null, new object[] { Id, At ?? Noon });
    private static long Total(long Id) => Of(Id).Total;

    #endregion

    private static void Counting()
    {
        Fresh();
        Look(1000, Noon);
        for (long Now = 1030; Now <= 4630; Now += 30) Look(Now, Noon, (1, 1010, null));
        Check($"one hour and a bit: {Total(1)}", Total(1) == 3620 && Of(1).Today == 3620);
        Look(4660, Noon, (1, 1010, 4640));
        Look(4690, Noon);
        Check("up to when it ended, not to when that was seen", Total(1) == 3630);

        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1005, null), (1, 1020, null), (2, 1010, null));
        Look(1060, Noon, (1, 1005, 1040), (1, 1020, null), (2, 1010, null));
        Look(1090, Noon, (1, 1020, 1070), (2, 1010, null));
        Check($"two games of one account count once: {Total(1)}", Total(1) == 65);
        Check("another account at the same time has its own", Total(2) == 80);

        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1000, null));
        Look(1060, Noon, (1, 1000, 1035), (1, 1050, null));
        Check("a crash and a rejoin: without the time in between", Total(1) == 45);

        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1001, 1006), (1, 1010, 1011));
        Check("two short games in one look", Total(1) == 6);

        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1000, null));
        Look(1060, Noon.AddHours(9), (1, 1000, null));
        Check("nine hours asleep (the clock stood still): not counted", Total(1) == 60);
        Look(1090, Noon.AddDays(-40), (1, 1000, null));
        Look(1120, Noon.AddYears(3), (1, 1000, null));
        Check("the PC's time set back and forward: only what was played", Total(1) == 120);

        Fresh();
        Look(50000, Noon);
        Look(50000 + 3600 * 5, Noon, (1, 50000 + 3600 * 5 - 20, null));
        Check("the first look after hours of rest", Total(1) == 20);
    }

    private static void Restarts()
    {
        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1000, null)); Look(1060, Noon, (1, 1000, null));
        Restart();
        Look(5000, Noon.AddMinutes(66), (1, 1000, null));
        Check($"the app closed for an hour, the game stayed open: {Total(1)}", Total(1) == 4000);

        Restart(false);
        Check("saved at the first look, so being killed right after loses nothing", Total(1) == 4000);
        Look(5030, Noon, (1, 1000, null)); // not saved: the last save was a moment ago
        Look(5060, Noon, (1, 1000, null));
        Restart(false);
        Look(5090, Noon, (1, 1000, null));
        Check($"killed, and the game still open: nothing twice, nothing left out: {Total(1)}", Total(1) == 4090);

        Restart();
        Look(6000, Noon, (2, 5500, null));
        Check("a game started since the last save", Total(2) == 500 && Total(1) == 4090);

        Restart();
        Look(400, Noon, (1, 300, null));
        Check("the PC was restarted too: its clock starts again", Total(1) == 4190);

        Restart();
        Look(1_000_000, Noon);
        Look(1_000_030, Noon, (1, 1_000_010, null));
        Check("closed while nothing was open", Total(1) == 4210);

        Fresh();
        Look(9000, Noon, (1, 2000, null), (1, 8000, null));
        Check("two games of one account were open already", Total(1) == 7000);

        // The last game is over: on disk at once, as nothing looks again before the next launch
        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1000, null)); Look(1060, Noon, (1, 1000, null)); Look(1090, Noon, (1, 1000, 1090));
        Restart(false);
        Check($"ended in the very second of the look, then the app is killed: {Total(1)}", Total(1) == 90);

        Fresh(); Look(1000, Noon);
        Look(1030, Noon, (1, 1000, null)); Look(1060, Noon, (1, 1000, null)); Look(1090, Noon);
        Restart(false);
        Check($"gone without a word (Roblox's background process, or run as administrator), then the app is killed: {Total(1)}", Total(1) == 60);
    }

    private static void Days()
    {
        DateTime Midnight = Noon.Date.AddDays(1);

        Fresh(); Look(1000, Midnight.AddSeconds(-20));
        Look(1030, Midnight.AddSeconds(10), (1, 1000, null));
        Check($"over midnight: {Of(1, Midnight)}", Of(1, Midnight.AddSeconds(-20)).Today == 20 && Of(1, Midnight).Today == 10 && Of(1, Midnight) is (_, 30, 30));

        Fresh();
        Look(500_000, Noon, (1, 500_000 - 86400 * 2 - 3600 * 13, null));
        Check($"three midnights at once: {Of(1)}", Of(1).Today == 43200 && Of(1, Noon.AddDays(-1)).Today == 86400 && Of(1, Noon.AddDays(-2)).Today == 86400 && Of(1, Noon.AddDays(-3)).Today == 3600 && Of(1).Total == 219600);

        Fresh();
        long Now = 1000; Look(Now, Noon);
        for (int i = 0; i < 40; i++) { Now += 60; Look(Now, Noon.AddDays(i), (1, 0, null)); }
        Check($"the week is seven days: {Of(1, Noon.AddDays(39))}", Of(1, Noon.AddDays(39)) == (60, 420, 2400));
        Save();
        JObject Kept = (JObject)JObject.Parse(File.ReadAllText(FileName))["Accounts"]["1"]["Days"];
        Check($"{Kept.Count} days kept, the newest", Kept.Count == 14 && Kept.ContainsKey(Noon.AddDays(39).ToString("yyyyMMdd")));

        Now += 60; Look(Now, new DateTime(2090, 1, 1, 12, 0, 0, DateTimeKind.Local), (1, 0, null));
        Now += 60; Look(Now, Noon.AddDays(39), (1, 0, null));
        Check($"a wrong clock costs the week at most a day: {Of(1, Noon.AddDays(39))}", Of(1, Noon.AddDays(39)) is (120, >= 420, 2520));
        Now += 60; Look(Now, Noon.AddDays(40), (1, 0, null));
        Save();
        Check("and its day is the one that goes", !((JObject)JObject.Parse(File.ReadAllText(FileName))["Accounts"]["1"]["Days"]).ContainsKey("20900101"));

        // The days the clocks change, wherever this PC is, and around them
        bool Same = true;
        for (int Day = 1; Day <= 365; Day += 1)
        {
            Fresh();
            DateTime At = new DateTime(2026, 1, 1, 4, 30, 0, DateTimeKind.Local).AddDays(Day);
            Look(200_000, At, (1, 200_000 - 30 * 3600, null));
            JObject Split = (JObject)JObject.Parse(File.ReadAllText(FileName))["Accounts"]["1"]["Days"];
            Same &= Split.Properties().Sum(Each => (long)Each.Value) == 30 * 3600 && Split.Count is 2 or 3;
        }
        Check("every day of a year: the days add up to the total", Same);

        // Places where the clocks change at midnight (a day without one, or with two), and one where they never do
        object Cached = typeof(TimeZoneInfo).GetField("s_cachedData", Any).GetValue(null);
        FieldInfo Local = Cached.GetType().GetField("_localTimeZone", Any);
        TimeZoneInfo Here = TimeZoneInfo.Local;
        try
        {
            foreach (string Zone in new[] { "Cuba Standard Time", "Azores Standard Time", "Pacific SA Standard Time", "Paraguay Standard Time", "Lord Howe Standard Time", "GMT Standard Time", "Eastern Standard Time", "India Standard Time" })
            {
                TimeZoneInfo There = TimeZoneInfo.FindSystemTimeZoneById(Zone);
                Local.SetValue(Cached, There);
                int Wrong = 0;
                for (int Day = 0; Day < 365; Day++)
                {
                    DateTime End = new DateTime(2024, 1, 1, 9, 17, 0, DateTimeKind.Utc).AddDays(Day);
                    Dictionary<string, long> Right = new Dictionary<string, long>();
                    for (int Minute = 1; Minute <= 40 * 60; Minute++) { string Key = TimeZoneInfo.ConvertTimeFromUtc(End.AddMinutes(-Minute), There).ToString("yyyyMMdd"); Right[Key] = Right.GetValueOrDefault(Key) + 60; }
                    Fresh();
                    Look(200_000, End, (1, 200_000 - 40 * 3600, null));
                    IDictionary Days = Part<IDictionary>(Part<IDictionary>(Static<object>(P, "Data"), "Accounts")[1L], "Days");
                    if (Days.Count != Right.Count || Right.Any(Each => Math.Abs((long)(Days[int.Parse(Each.Key)] ?? -9L) - Each.Value) > 1)) Wrong++;
                }
                Check($"{Zone}: every hour of a year on its own day ({Wrong} wrong)", Wrong == 0 && TimeZoneInfo.Local.Id == There.Id);
            }
        }
        finally { Local.SetValue(Cached, Here); }
    }

    /// <summary>Random games against a table of every second.</summary>
    private static void AgainstBruteForce()
    {
        int Wrong = 0;

        for (int Seed = 0; Seed < 300; Seed++)
        {
            Random Dice = new Random(Seed);
            Fresh();
            const int Length = 3000;
            var Games = Enumerable.Range(0, Dice.Next(1, 14)).Select(_ => (Id: (long)Dice.Next(1, 4), From: (long)Dice.Next(100, Length), Long: Dice.Next(1, 900))).ToList();
            bool[,] Played = new bool[4, Length + 1000];
            foreach (var Each in Games) for (long i = Each.From; i < Math.Min(Each.From + Each.Long, Length); i++) Played[Each.Id, i] = true;

            HashSet<int> Told = new HashSet<int>();
            long Now = 100;
            Look(Now, Noon);

            while (Now < Length)
            {
                Now = Math.Min(Length, Now + Dice.Next(1, 60));
                List<(long, long, long?)> Seen = new List<(long, long, long?)>();
                for (int i = 0; i < Games.Count; i++)
                {
                    long End = Games[i].From + Games[i].Long;
                    if (Games[i].From > Now || Told.Contains(i)) continue;
                    if (End <= Now) Told.Add(i);
                    Seen.Add((Games[i].Id, Games[i].From, End <= Now ? End : null));
                }
                Look(Now, Noon, Seen.OrderBy(_ => Dice.Next()).ToArray());
                if (Dice.Next(10) == 0) Restart();
            }

            for (int Id = 1; Id < 4; Id++) if (Total(Id) != Enumerable.Range(0, Length).Count(i => Played[Id, i])) Wrong++;
        }

        Check($"300 random evenings, with restarts, to the second ({Wrong} wrong)", Wrong == 0);
    }

    private static void TheFile()
    {
        Fresh(); Look(0, Noon);
        int Writes = 0; DateTime Last = default;
        for (long Now = 30; Now <= 7200; Now += 30)
        {
            Look(Now, Noon, (1, 0, null), (2, 0, null));
            DateTime Written = File.GetLastWriteTimeUtc(FileName);
            if (Written != Last) { Writes++; Last = Written; }
            // SavedAt is on the real clock: moved along with the made-up one
            Set(P, "SavedAt", Written == Last && Now % 600 == 0 ? long.MinValue / 2 : long.MaxValue / 2);
        }
        Check($"two hours of play: written {Writes} times", Writes is > 2 and < 15);

        string Text = File.ReadAllText(FileName);
        Check("only ids and seconds in it: " + Text, Regex.Replace(Text, "CountedTo|Accounts|Total|Days", "").All(Each => char.IsDigit(Each) || "{}:,\"".Contains(Each)));
        Check("no half-written file left", Directory.GetFiles(".", FileName + "*").Length == 1);

        Fresh(); Look(0, Noon); Look(30, Noon);
        Save();
        Check("nothing played: no file", !File.Exists(FileName));
        Call(P, "Reset");
        Check("a reset with nothing played: no file, and nothing left to save", !File.Exists(FileName) && !Static<bool>(P, "Dirty"));
        Fresh(); Look(0, Noon); Look(30, Noon);

        // In use by another program
        Look(60, Noon, (1, 30, null)); Restart();
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Look(90, Noon, (1, 30, null));
            Check("can't be opened: said, and nothing is made up", Problem != null && Total(1) == 0);
            Save();
        }
        Look(120, Noon, (1, 30, null));
        Check("counted from the same point once it can", Total(1) == 90 && Problem == null);
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Look(150, Noon, (1, 30, 150));
            Check("can't be written: kept for the next save", Static<bool>(P, "Dirty") && Total(1) == 120);
        }
        int Warned() => Log.GetEvents().Count(Each => Each.RenderedMessage.Contains("could not be saved"));
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            int Before = Warned();
            for (int i = 1; i <= 20; i++) Look(150 + i * 5, Noon);
            Check("not tried with every look after that", Warned() == Before);
        }
        Restart();
        Check("which has it", Total(1) == 120);

        // The size with many accounts
        Fresh(); Listed = Enumerable.Range(1, 1000).Select(i => Make("P" + i, 1_000_000_000L + i)).ToList();
        for (int i = 0; i < 20; i++) Look(i * 80_000, Noon.AddDays(i), Listed.Select(Each => (Each.RobloxId, 0L, (long?)null)).ToArray());
        Save();
        Stopwatch Time = Stopwatch.StartNew(); Set(P, "Dirty", true); Save(); long Wrote = Time.ElapsedMilliseconds;
        Restart(); Time.Restart(); Total(1); long Took = Time.ElapsedMilliseconds;
        Console.WriteLine($"1000 accounts that played every day: {new FileInfo(FileName).Length / 1024} KB, saved in {Wrote} ms, read in {Took} ms");
        Check("1000 accounts: small and quick", new FileInfo(FileName).Length < 400_000 && Wrote < 500 && Took < 500);
    }

    private static void Damaged()
    {
        string Good = "{\"CountedTo\":10,\"Accounts\":{\"1\":{\"Total\":77,\"Days\":{\"20260610\":77}}}}";

        foreach (string Bad in new[] { "", "null", Good.Substring(0, 40), "[]", "hello", Good.Replace("77,", "\"x\","), Good.Replace("{\"20260610\":77}", "null"), "{\"Accounts\":null}", "{\"Accounts\":{\"1\":null}}", Good.Replace("\"1\"", "\"one\""), Good.Replace("77,", "-5,"), "\0\0\0\0\0\0" })
        {
            Fresh(); File.WriteAllText(FileName, Bad);
            Look(1000, Noon); Look(1030, Noon, (1, 1000, null)); Save();
            string[] Kept = Directory.GetFiles(".", "*.unreadable");
            Check($"damaged ({Bad.Replace('\0', '0')}): kept, said, and counting goes on", Kept.Length == 1 && File.ReadAllText(Kept[0]) == Bad && Problem?.Contains(Path.GetFileName(Kept[0])) == true && Total(1) == 30);
        }

        // Hand-made ones, as a backup from someone else could bring
        foreach (var (What, Text) in new[] { ("a total no sum can hold", Good.Replace("77,", long.MaxValue + ",")), ("a day below zero", Good.Replace(":77}", ":-9}")), ("a day longer than the total", Good.Replace(":77}", ":78}")), ("17 MB", Good + new string(' ', 17 * 1024 * 1024)), ("a long text for a number", Good.Replace("77,", "\"" + new string('q', 5000) + "\",")) })
        {
            Fresh(); File.WriteAllText(FileName, Text);
            Check($"hand-made, {What}: set aside", Total(1) == 0 && Directory.GetFiles(".", "*.unreadable").Length == 1 && Problem != null);
        }
        Check("and nothing of it in the log", Log.GetEvents().All(Each => !Each.RenderedMessage.Contains("qqq")));

        Fresh();
        File.WriteAllText(FileName, "{\"CountedTo\":0,\"Accounts\":{\"1\":{\"Total\":500000,\"Days\":{" + string.Join(",", Enumerable.Range(1, 400000).Select(i => $"\"{i}\":1")) + "}}}}");
        Stopwatch Time = Stopwatch.StartNew();
        Look(1000, Noon); Look(1030, Noon, (1, 1000, null));
        Check($"400,000 days for one account: {Time.ElapsedMilliseconds} ms", Time.ElapsedMilliseconds < 3000 && Of(1) == (30, 30, 500030));

        // Random damage: whatever the file says, counting and showing go on
        Random Dice = new Random(7);
        const string Bits = "0123456789-{}[]:,\"\\eE.nu \0\uFFFD";
        int Odd = 0, Read = 0;
        for (int i = 0; i < 600; i++)
        {
            char[] Text = Good.ToCharArray();
            for (int n = Dice.Next(1, 5); n > 0; n--) Text[Dice.Next(Text.Length)] = Bits[Dice.Next(Bits.Length)];
            Fresh(); File.WriteAllText(FileName, new string(Text));
            try
            {
                Look(1000, Noon); Look(1030, Noon, (1, 1000, null)); Save();
                var (Today, Week, All) = Of(1);
                if (Today < 30 || Week < Today || All < Week || All > (1L << 40) + 30) Odd++;
                if (Problem == null) Read++;
                Restart(false);
                if (Of(1) != (Today, Week, All)) Odd++;
            }
            catch (TargetInvocationException) { Odd++; }
        }
        Check($"600 damaged at random, {Read} of them still readable: {Odd} went wrong", Odd == 0 && Read is > 20 and < 580);

        Fresh(); File.WriteAllText(FileName, Good);
        Check("a good one is read", Of(1) == (77, 77, 77) && Problem == null);
    }

    private static void Removing()
    {
        bool InFile(long Id) => File.ReadAllText(FileName).Contains($"\"{Id}\":{{");
        void Play() { Fresh(); Look(0, Noon); Look(100, Noon, (1, 0, null), (2, 0, null)); Save(); }
        void Expire() { Call(typeof(AccountManager), "ForgetRemoved"); }
        bool Soon(Func<bool> What) // now and then, for up to 15 s: reading the file at the moment it is replaced makes that wait for its next try, 1 or 10 s later
        {
            for (int i = 0; i < 300; i++, Thread.Sleep(50)) try { if (What()) return true; } catch (IOException) { }
            return false;
        }

        Play();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Look(130, Noon, (1, 0, null)); Set(P, "Dirty", true); Save();
        Check("removed, and saved meanwhile: still there", InFile(1));
        Check("the account files go the same way: only for this Windows user", new[] { "AccountData.json", "AccountData.json.backup" }.All(Each => new FileInfo(Each).GetAccessControl() is var Rules && Rules.AreAccessRulesProtected && Rules.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count == 2));
        AccountManager.UndoRemove();
        Check("undo: nothing lost", Total(1) == 130 && Listed.Count == 9);

        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Expire();
        Check("the undo is over: gone from the file, the others stay", Soon(() => !InFile(1)) && InFile(2) && Total(1) == 0);
        Look(160, Noon, (1, 0, null)); Set(P, "Dirty", true); Save();
        Check("its game still open: it doesn't come back", !InFile(1));

        Play();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Check("removed one after another: the first is gone, the second can be undone", Soon(() => !InFile(1)) && InFile(2));

        Play();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Listed.Add(Make("P1_real", 1));
        Expire(); Thread.Sleep(150);
        Check("added again meanwhile: kept", InFile(1) && Total(1) == 100);

        Play();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { Expire(); Thread.Sleep(400); Check("the file is open elsewhere as the undo ends: not gone yet", InFile(1)); }
        Check("a moment later it is", Soon(() => !InFile(1)) && InFile(2));

        Play();
        AccountManager.RemoveAccounts(Listed.ToList());
        Expire();
        Check("every account removed: nothing left", Soon(() => !InFile(1) && !InFile(2)));

        Play();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Expire(); Save(); // closing the app at once
        Check("the app closed before the undo was over", !InFile(1));
        Thread.Sleep(300);
        DateTime Written = File.GetLastWriteTimeUtc(FileName);
        Save();
        Check("saving again with nothing new writes nothing", File.GetLastWriteTimeUtc(FileName) == Written);

        Play();
        Listed = new List<Account>(); Set(P, "Dirty", true); Save();
        Check("an empty list nobody emptied: kept", InFile(1));
        Listed = new List<Account> { Make("Other_real", 50) };
        Set(typeof(AccountManager), "SavingBlocked", true); Set(P, "Dirty", true); Save();
        Check("accounts that could not be read: kept", InFile(1));
        Set(typeof(AccountManager), "SavingBlocked", false);

        Restart(false);
        P.GetProperty("On", Any).SetValue(null, false);
        Listed = Enumerable.Range(1, 9).Select(i => Make($"P{i}_real", i)).ToList();
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        Expire();
        Check("also with counting off", Soon(() => !InFile(1)) && InFile(2));
        P.GetProperty("On", Any).SetValue(null, true);

        Check("in backups", (bool)Call(App("Classes.Backups"), "Allowed", FileName));
    }

    private static void Settings()
    {
        void Turn(bool On) { AccountManager.General.Set("CountPlaytime", On ? "true" : "false"); Call(P, "SettingChanged"); }

        Fresh();
        long Now = Clock;
        Look(Now - 100, DateTime.Now); Look(Now - 50, DateTime.Now, (1, Now - 100, null));
        Turn(false);
        Look(Now - 20, DateTime.Now, (1, Now - 100, null));
        Check("off: nothing is counted", Total(1) == 50);
        Turn(true);
        long Then = Clock;
        Look(Then + 10, DateTime.Now, (1, Now - 100, null));
        Check("on again: not what was played while it was off", Total(1) is 60 or 61);

        Check("reset", (bool)Call(P, "Reset") && Total(1) == 0 && File.ReadAllText(FileName).Contains("\"Accounts\":{}"));
        Restart(false);
        Look(Clock + 5, DateTime.Now, (1, Now - 100, null));
        Check($"after a reset and a restart the open game counts from the reset: {Total(1)}", Total(1) is >= 5 and <= 7);

        // Only for this Windows user, also over a file that is read-only
        File.SetAttributes(FileName, FileAttributes.ReadOnly); Set(P, "Dirty", true); Save();
        var Rules = new FileInfo(FileName).GetAccessControl();
        Check("only this Windows user and the system can open it", !Static<bool>(P, "Dirty") && Rules.AreAccessRulesProtected && Rules.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count == 2);

        // Older copies go with a reset
        Directory.CreateDirectory("BeforeRestore");
        foreach (string Each in new[] { FileName + ".20260101-000000.unreadable", "BeforeRestore/" + FileName, "BeforeRestore/RAMSettings.ini", "Other.json" }) File.WriteAllText(Each, "x");
        using (new FileStream("BeforeRestore/" + FileName, FileMode.Open, FileAccess.Read, FileShare.None)) Check("an older copy that can't be deleted: said", !(bool)Call(P, "Reset"));
        Check("a reset deletes older copies, and nothing else", (bool)Call(P, "Reset") && Directory.GetFiles(".", FileName + "*").Length == 1 && !File.Exists("BeforeRestore/" + FileName) && File.Exists("BeforeRestore/RAMSettings.ini") && File.Exists("Other.json"));

        Restart();
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.None)) Check("a reset that can't be saved says so", !(bool)Call(P, "Reset"));

        AccountManager.General.Set("CountPlaytime", "maybe"); Call(P, "LoadSetting");
        Check("a setting that is no yes or no is off, as everywhere", !(bool)P.GetProperty("On", Any).GetValue(null));
        AccountManager.General.Set("CountPlaytime", "true"); Call(P, "LoadSetting");
    }

    private static void Texts()
    {
        string Text(long Seconds) => (string)Call(P, "Format", Seconds);
        Check("texts: " + string.Join(", ", new long[] { 0, 1, 59, 60, 3599, 3600, 3661, 360000 }.Select(Text)), Text(0) == "–" && Text(59) == "< 1 min" && Text(60) == "1 min" && Text(3599) == "59 min" && Text(3600) == "1 h 00 min" && Text(3661) == "1 h 01 min" && Text(360000) == "100 h 00 min");
    }

    #region The open games

    private static IDictionary Games => Static<IDictionary>(M, "Games");
    private static bool Resting => Static<bool>(M, "Resting");
    private static bool Idle => SpinWait.SpinUntil(() => { lock (Static<object>(M, "Sync")) return !Static<bool>(M, "Busy"); }, 5000);

    private static Process Stand(string Exe = "cmd.exe", string Arguments = "") => Process.Start(new ProcessStartInfo(Exe, "/c pause & rem " + Arguments) { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });

    private static void End(Process Each) { Each.StandardInput.WriteLine(); Each.WaitForExit(); } // exit code 0: no crash, for anything that watches

    private static object Hold(Process Each, Account Owner, bool WithHandle = true)
    {
        Type Game = M.GetNestedType("Game", Any);
        object Made = Activator.CreateInstance(Game, true), Handle = WithHandle ? Call(M, "OpenProcess", 0x101000u, false, Each.Id) : null;
        Game.GetField("Handle", Any).SetValue(Made, Handle);
        Game.GetField("Owner", Any).SetValue(Made, Owner);
        Game.GetField("Since", Any).SetValue(Made, Call(M, "SinceOf", Each.Id, Handle));
        Games[Each.Id] = Made;
        return Made;
    }

    /// <summary>Stand-ins put into the monitor's list by hand: nothing here looks like Roblox to a manager that is running.</summary>
    private static void Monitor()
    {
        Fresh();
        using Process One = Stand(), Two = Stand(), Three = Stand();
        Thread.Sleep(2500);
        long Before = Clock;
        Hold(One, Listed[0]); Hold(Two, null); Hold(Three, Listed[2], false);
        Set(P, "CountedTo", Before - 100);
        Static<IList>(M, "Played").Clear();
        Call(M, "CountPlaytime");
        long First = Of(1, DateTime.Now).Total;
        Check($"since Windows says it started, not since it was first seen: {First} s", First is >= 2 and <= 5);
        Check("nobody's game counts for nobody", Static<object>(P, "Data") is object Data && Part<IDictionary>(Data, "Accounts").Count <= 2 && Of(0, DateTime.Now).Total == 0);

        End(One);
        Thread.Sleep(2500);
        Static<IList>(M, "Played").Clear();
        Call(M, "NoticeEnded"); Call(M, "CountPlaytime");
        long Then = Of(1, DateTime.Now).Total;
        Check($"ended 2.5 s before it was noticed: {Then - First} s more", Then - First <= 1 && !Games.Contains(One.Id));

        // The app closes with a game open
        Set(P, "CountedTo", Clock - 1);
        Hold(Two, Listed[1]);
        Call(M, "Stop");
        Check("closing the app counts the open games up to now", Of(2, DateTime.Now).Total >= 1);
        Call(M, "LetGo");

        // Between launches the processes are not listed: the handles tell enough
        bool Lists()
        {
            Type C = App("Classes.RobloxClients");
            Set(C, "CheckedAt", -1_000_000L);
            Call(M, "Look", false);
            return Static<long>(C, "CheckedAt") != -1_000_000L;
        }

        using Process Four = Stand();
        Hold(Two, Listed[1]); Hold(Four, Listed[3]);
        Set(P, "CountedTo", Clock - 5);
        long Had = Of(2, DateTime.Now).Total;
        Check("a game open, nothing launched: counted without listing processes", !Lists() && Of(2, DateTime.Now).Total > Had && Games.Count == 2);
        End(Four);
        Check("a game has ended: listed once, for its process id may be given away", Lists() && !Games.Contains(Four.Id));
        Call(M, "LetGo");
        object Odd = Hold(Two, Listed[1]);
        Odd.GetType().GetField("NeedsListing", Any).SetValue(Odd, true);
        Check("one whose handle doesn't tell enough: listed every time", Lists());
        Call(M, "LetGo");
        End(Two); End(Three);

        // The timer
        Fresh();
        Set(M, "Stopped", false);
        if (Process.GetProcessesByName("RobloxPlayerBeta").Length > 0) { Console.WriteLine("SKIPPED: when it looks (Roblox is open)"); return; }
        Call(M, "Start");
        Check("only playtime, nothing open: one look, then it rests", SpinWait.SpinUntil(() => Resting, 5000) && Idle && Games.Count == 0);
        long? At = (long?)P.GetField("CountedTo", Any).GetValue(null);
        Thread.Sleep(1500);
        Check("and doesn't look again", Resting && (long?)P.GetField("CountedTo", Any).GetValue(null) == At && !File.Exists(FileName));
        Call(M, "Launched");
        Check("a launch wakes it, and the processes are listed again", SpinWait.SpinUntil(() => (long?)P.GetField("CountedTo", Any).GetValue(null) > At, 5000) && Idle && !Resting);
        Set(M, "LaunchUntil", 0L);
        Call(M, "LoadSetting");
        Check("ten minutes later it rests again", SpinWait.SpinUntil(() => Resting, 5000));
        Set(App("Classes.RobloxClients"), "CheckedAt", -1_000_000L);
        Call(M, "LoadSetting");
        Check("another setting turned on while it rests: the processes are listed", SpinWait.SpinUntil(() => Static<long>(App("Classes.RobloxClients"), "CheckedAt") != -1_000_000L, 5000) && SpinWait.SpinUntil(() => Resting, 5000));

        // A slow Roblox update: its installer opens the game when it is done, maybe later than ten minutes after the launch
        string Installer = Path.Combine(Environment.CurrentDirectory, "RobloxPlayerInstaller.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Installer);
        using (Process Update = Stand(Installer))
        {
            Set(App("Classes.RobloxClients"), "CheckedAt", -1_000_000L);
            Call(M, "LoadSetting"); Thread.Sleep(600);
            Check("Roblox is still updating: it doesn't rest", Idle && !Resting && Static<long>(M, "LaunchUntil") > Environment.TickCount64 + 50_000);
            End(Update);
        }
        Set(M, "LaunchUntil", 0L); Set(App("Classes.RobloxClients"), "CheckedAt", -1_000_000L); Call(M, "LoadSetting");
        Check("the update is over: it does again", SpinWait.SpinUntil(() => Resting, 5000));

        // Crashes are looked for all the time while anything wants them, whoever started the game: no rest between launches
        Account Rejoins = Make("Back_real", 40); Rejoins.AutoRejoin = true;
        AccountManager.AddImported(new List<Account> { Rejoins });
        Check("an account from a backup that is to be rejoined: it no longer rests", SpinWait.SpinUntil(() => !Resting, 2000) && Idle && !Resting);
        Listed.Remove(Rejoins); Call(M, "LoadSetting");
        Check("without it, it does", SpinWait.SpinUntil(() => Resting, 5000));

        // An account is launched while a look that doesn't list the processes is going on: held up here, half way, by what it waits for
        System.Threading.Tasks.Task Held;
        bool Going;
        lock (Static<object>(P, "Sync"))
        {
            Held = System.Threading.Tasks.Task.Run(() => Call(M, "Tick"));
            Going = SpinWait.SpinUntil(() => { lock (Static<object>(M, "Sync")) return Static<bool>(M, "Busy"); }, 5000);
            Thread.Sleep(200);
            Set(App("Classes.RobloxClients"), "CheckedAt", -1_000_000L);
            Call(M, "Launched");
        }
        Held.Wait();
        Check("a launch in the middle of a look: the processes are listed right after it, not half a minute later", Going && SpinWait.SpinUntil(() => Static<long>(App("Classes.RobloxClients"), "CheckedAt") != -1_000_000L, 5000) && Idle && !Resting);

        // Everything at once from many threads, and the next launch is still seen
        int Missed = 0;
        for (int i = 0; i < 40; i++)
        {
            System.Threading.Tasks.Parallel.For(0, 12, n =>
            {
                if (n % 3 == 0) Call(M, "Launched");
                else if (n % 3 == 1) Call(M, "LoadSetting");
                else { Set(M, "LaunchUntil", 0L); Call(M, "Tick"); }
            });
            Set(M, "LaunchUntil", 0L); Call(M, "LoadSetting");
            if (!SpinWait.SpinUntil(() => Resting, 5000)) { Missed++; continue; }
            Set(App("Classes.RobloxClients"), "CheckedAt", -1_000_000L);
            Call(M, "Launched");
            if (!SpinWait.SpinUntil(() => Static<long>(App("Classes.RobloxClients"), "CheckedAt") != -1_000_000L, 5000) || !Idle || Resting) Missed++;
        }
        Check($"40 times launches, settings and looks at once: {Missed} launches missed", Missed == 0);

        AccountManager.General.Set("CountPlaytime", "false"); Call(P, "SettingChanged");
        Check("off: it stands still and is not woken", SpinWait.SpinUntil(() => !Resting, 5000) && Idle);
        Call(M, "Launched"); Thread.Sleep(300);
        Check("not by a launch either", !Resting && Games.Count == 0);
        AccountManager.General.Set("CountPlaytime", "true"); Call(P, "SettingChanged");
        SpinWait.SpinUntil(() => Resting, 5000);
        Call(M, "Stop");
        Set(M, "Stopped", false);
    }

    /// <summary>The whole way with real processes: a game, Roblox's helper and its background process, found by a look.</summary>
    private static void RealProcess()
    {
        if (Process.GetProcessesByName("RobloxPlayerBeta").Length > 0) { Console.WriteLine("SKIPPED: a stand-in game (Roblox is open)"); return; }

        Fresh();
        string Exe = Path.Combine(Environment.CurrentDirectory, "RobloxPlayerBeta.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Exe);

        Call(M, "Look", true);
        using Process Game = Stand(Exe, "-t ticket -j place -b " + Listed[0].TrackerId), Again = Stand(Exe, "-t ticket -j place -b " + Listed[0].TrackerId), Tray = Stand(Exe, "--launch-to-tray -b2 " + Listed[1].TrackerId);

        try
        {
            Thread.Sleep(1200);
            Call(M, "Look", true);
            Check("only one without a handle, or the background process, needs the list later", Games.Values.Cast<object>().All(Each => !Part<bool>(Each, "NeedsListing")));
            Check("both games are found, the background process is not one", Games.Contains(Game.Id) && Games.Contains(Again.Id) && !Games.Contains(Tray.Id));
            Thread.Sleep(1200);
            End(Again);
            Call(M, "Look", true);
        }
        finally { foreach (Process Each in new[] { Game, Again, Tray }) if (!Each.HasExited) End(Each); }

        Call(M, "Look", true);
        long Whole = (long)Math.Round((Game.ExitTime - Game.StartTime).TotalSeconds), Counted = Of(1, DateTime.Now).Total;
        Check($"open for {Whole} s, counted {Counted} s", Math.Abs(Whole - Counted) <= 1 && Counted > 0);
        Check("nobody else played", Listed.Skip(1).All(Each => Of(Each.RobloxId, DateTime.Now).Total == 0));
        Check("saved when the last game ended, and nothing is held", File.Exists(FileName) && Games.Count == 0);

        // A launch handed to Roblox's background process, which was there before and stays when the game is over
        Fresh();
        Call(M, "Look", true);
        using Process Background = Stand(Exe, "--launch-to-tray");

        try
        {
            Thread.Sleep(3000);
            Process Kept = Process.GetProcessById(Background.Id);
            Check("handed over", (bool)Call(App("Classes.RobloxBackground"), "Adopt", Background.Id, Kept.StartTime, Listed[0]));
            Kept.Dispose();
            Call(M, "Look", true);
            Check("followed by the list, not by its handle", Games.Count == 1 && Part<bool>(Games.Values.Cast<object>().Single(), "NeedsListing"));
            Thread.Sleep(3000);
            Call(M, "Look", false);
            long Handed = Of(1, DateTime.Now).Total;
            Check($"counted from when it was handed over: {Handed} s", Handed is >= 2 and <= 4);
            Thread.Sleep(5500); // without a window for 5 seconds it is back in the tray
            Call(M, "Look", false);
            Restart(false);
            Check("its game is over: let go of, and what was counted is on disk", Games.Count == 0 && Of(1, DateTime.Now).Total == Handed);
        }
        finally { if (!Background.HasExited) End(Background); }
    }

    private static void Measure()
    {
        Fresh();
        Process Me = Process.GetCurrentProcess();
        Type C = App("Classes.RobloxClients");

        void Time(string What, bool Full, Action Prepare = null)
        {
            Call(M, "Look", true);
            GC.Collect();
            const int Times = 200;
            long Bytes = GC.GetAllocatedBytesForCurrentThread();
            Me.Refresh(); TimeSpan Cpu = Me.TotalProcessorTime;
            for (int i = 0; i < Times; i++)
            {
                Set(C, "CheckedAt", long.MinValue / 2);
                if (Full) Set(C, "ListedAt", long.MinValue / 2);
                Call(M, "Look", true);
            }
            Bytes = (GC.GetAllocatedBytesForCurrentThread() - Bytes) / Times;
            Me.Refresh();
            Console.WriteLine($"{What}: {(Me.TotalProcessorTime - Cpu).TotalMilliseconds / Times:0.00} ms of processor time, {Bytes / 1024.0:0.0} KB a look");
        }

        Console.WriteLine($"{Process.GetProcesses().Length} processes on this PC, {Process.GetProcessesByName("RobloxPlayerBeta").Length} of them Roblox");
        Time("a look that lists every process (what playtime alone does every 30 s for 10 minutes after a launch)", true);
        Time("a look between two full listings", false);

        List<Process> Open = Enumerable.Range(0, 20).Select(_ => Stand()).ToList();
        for (int i = 0; i < 20; i++) Hold(Open[i], Listed[i % 9]);
        Look(Clock - 50, DateTime.Now);
        Stopwatch Clocked = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) { Static<IList>(M, "Played").Clear(); Call(M, "CountPlaytime"); }
        Console.WriteLine($"counting 20 open games: {Clocked.Elapsed.TotalMilliseconds / 1000:0.000} ms");
        Clocked.Restart();
        for (int i = 0; i < 1000; i++) Call(M, "Look", false);
        Console.WriteLine($"a look at 20 open games without a list (every 30 s after that): {Clocked.Elapsed.TotalMilliseconds / 1000:0.000} ms");
        Call(M, "LetGo");
        foreach (Process Each in Open) { End(Each); Each.Dispose(); }
    }

    #endregion

    #region The window

    private static bool Pump(int Ms, Func<bool> Until = null)
    {
        Stopwatch Time = Stopwatch.StartNew();

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true)
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }

        return Until?.Invoke() != false;
    }

    private static void Windows(string Picture)
    {
        Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        App("UI.AppTheme").GetMethod("Apply", Any).Invoke(null, new object[] { Ours });
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

        // Cards ask Roblox for display names. Nothing answers here, and the error for that came before or after the end of this test
        Static<HashSet<long>>(App("UI.AccountAvatars"), "NamesAsked").UnionWith(Enumerable.Range(1, 1000).Select(Id => (long)Id));

        Fresh();
        Listed = new List<Account> { Make("Alpha_real", 1), Make("Bravo_real", 2), Make("Carol_real", 3), Make("Secret_real", 4, true) };
        Listed[1].Alias = "Main";
        long Now = Clock;
        Look(Now - 40000, DateTime.Now);
        Look(Now - 10, DateTime.Now, (1, Now - 5000, null), (2, Now - 9000, null), (4, Now - 20000, null));

        MainWindow Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false, ShowActivated = false };
        typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
        Ours.MainWindow = Shell;
        Shell.Show();
        Pump(300);

        AccountsPage Page = (AccountsPage)typeof(MainWindow).GetMethod("ShowPage", Any).Invoke(Shell, new object[] { AppPage.Accounts });
        ListView List = Part<ListView>(Page, "AccountsView");
        Pump(100);

        string Said = null;
        int Ticks = 0;
        DispatcherTimer Closer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(60) };
        Closer.Tick += (s, e) =>
        {
            foreach (Window Each in Ours.Windows.OfType<Window>().ToList())
                if (Each is MessageDialog Box) { Said = "message: " + Part<string>(Box, "PlainText"); Box.Close(); }
                else if (Each.GetType().Name == "PlaytimeDialog" && Each.IsLoaded && (Picture == null || Ticks++ > 8))
                {
                    IEnumerable<string> Texts = Part<ListView>(Each, "Rows").Items.Cast<object>().Select(Row => string.Join("|", new[] { "Name", "Today", "Week", "Total" }.Select(Name => Row.GetType().GetProperty(Name).GetValue(Row))));
                    Said = string.Join("; ", Texts);
                    if (Picture != null) { Each.UpdateLayout(); Draw(Each, Picture); Picture = null; }
                    Each.Close();
                }
        };
        Closer.Start();

        string Shows(params Account[] Rows)
        {
            Said = null;
            List.SelectedItems.Clear();
            foreach (Account Each in Rows) List.SelectedItems.Add(Each);
            typeof(AccountsPage).GetMethod("Playtime_Click", Any).Invoke(Page, new object[] { null, null });
            return Said ?? "";
        }

        string All = Shows();
        Check("none selected: the ones that played, most first, none from the Hidden tab: " + All, All.IndexOf("Bravo_real") is >= 0 and int B && All.IndexOf("Alpha_real") > B && !All.Contains("Carol") && !All.Contains("Secret") && All.StartsWith("All 2 together|"));
        string Two = Shows(Listed[0], Listed[2]);
        Check("two selected: both, also one that never played: " + Two, Two.Contains("Alpha_real|") && Two.Contains("Carol_real|–|–|–") && !Two.Contains("Bravo"));
        Check("one selected: no sum", Shows(Listed[0]).StartsWith("Alpha_real|"));

        AccountManager.State.HideUsernames = true;
        string Masked = Shows();
        Check("usernames hidden: " + Masked, !Masked.Contains("_real") && Masked.Contains("Al****|") && Masked.Contains("Main|"));

        IList Found = (IList)App("UI.QuickSearch").GetMethod("Gather", Any).Invoke(null, null);
        object Entry = Found.Cast<object>().Single(Each => (string)Each.GetType().GetProperty("Title").GetValue(Each) == "Playtime");
        List.SelectedItems.Clear(); Said = null;
        ((Action)Entry.GetType().GetField("Go").GetValue(Entry))();
        Check("quick search: the same window, with the same masking: " + Said, Said == Masked);

        Part<RadioButton>(Page, "HiddenTab").IsChecked = true; Pump(100);
        string Hidden = Shows();
        Check("the Hidden tab lists its own: " + Hidden, Hidden.StartsWith("Se****|") && !Hidden.Contains("Main") && !Hidden.Contains("Al****"));
        Part<RadioButton>(Page, "AccountsTab").IsChecked = true; Pump(100);
        AccountManager.State.HideUsernames = false;

        Fresh(); AccountManager.RaiseAccountsChanged(); Pump(80);
        Check("nothing played yet: " + Shows(), Said?.StartsWith("message: No playtime yet") == true);
        P.GetProperty("On", Any).SetValue(null, false);
        Check("counting is off: " + Shows(), Said?.Contains("not being counted") == true);
        P.GetProperty("On", Any).SetValue(null, true);
        File.WriteAllText(FileName, "damaged"); Restart(false);
        Check("damaged: " + Shows(), Said?.Contains("could not be read") == true);

        Listed = Enumerable.Range(1, 1000).Select(i => Make("P" + i, i)).ToList(); AccountManager.RaiseAccountsChanged(); Pump(80);
        File.WriteAllText(FileName, "{}"); Restart(false);
        using (new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Stopwatch Time = Stopwatch.StartNew();
            string Text = Shows(Listed.ToArray());
            Check($"in use by another program, 1000 accounts: said once ({Time.ElapsedMilliseconds} ms): {Text}", Said?.Contains("can't be opened right now") == true);
        }

        Closer.Stop();
    }

    private static void Draw(FrameworkElement Of, string To)
    {
        RenderTargetBitmap Drawn = new RenderTargetBitmap((int)Of.ActualWidth, (int)Of.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        DrawingVisual Behind = new DrawingVisual(); // the window itself is see-through
        using (DrawingContext Paint = Behind.RenderOpen()) Paint.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, Of.ActualWidth, Of.ActualHeight));
        Drawn.Render(Behind);
        Drawn.Render(Of);
        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(Drawn));
        using FileStream Out = File.Create(To);
        Png.Save(Out);
    }

    #endregion
}
