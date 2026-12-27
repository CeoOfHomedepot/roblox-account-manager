using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

/// <summary>
/// The FPS cap and graphics quality in Roblox's own settings file (RobloxGraphicsSettings), with a stand-in for Roblox that does what a real
/// client was measured to do: it reads the file while starting, and writes what it started with back just before its window shows and when it closes.
/// </summary>
internal static partial class Runner
{
    private static string Basic;
    private static readonly List<DateTime?> Open = new List<DateTime?>(); // when each started

    private static string BasicXml(int? Cap, int Level, int Quality) =>
        "<roblox version=\"4\">\n\t<Item class=\"UserGameSettings\">\n\t\t<Properties>\n" + (Cap == null ? "" : $"\t\t\t<int name=\"FramerateCap\">{Cap}</int>\n") +
        $"\t\t\t<int name=\"GraphicsQualityLevel\">{Level}</int>\n\t\t\t<token name=\"SavedQualityLevel\">{Quality}</token>\n\t\t\t<float name=\"MasterVolume\">0.5</float>\n\t\t</Properties>\n\t</Item>\n</roblox>";

    private static string Holds()
    {
        SavedGraphics Now = RobloxGraphicsSettings.Read(File.ReadAllText(Basic));
        return $"{Now.FramerateCap}/{Now.SavedQualityLevel}";
    }

    private static DateTime Clock = DateTime.UtcNow.AddDays(-1);

    /// <summary>Somebody else writes the file. The time is set, as two writes within one tick of Windows' clock would look like none.</summary>
    private static void Outside(string Xml) { File.WriteAllText(Basic, Xml); File.SetLastWriteTimeUtc(Basic, Clock = Clock.AddSeconds(5)); }

    private sealed class FakeRoblox
    {
        public int? Cap;
        public int Quality;
        private readonly DateTime? Since = DateTime.UtcNow;

        public FakeRoblox() { SavedGraphics Now = RobloxGraphicsSettings.Read(File.ReadAllText(Basic)); Cap = Now.FramerateCap; Quality = Now.SavedQualityLevel.Value; Open.Add(Since); }
        public string Runs => $"{Cap}/{Quality}";
        public void Writes() => Outside(BasicXml(Cap, Quality == 1 ? 3 : 21, Quality)); // it also picks another GraphicsQualityLevel for the quality
        public void Closes() { Writes(); Open.Remove(Since); }
    }

    private static PerformanceSettings With(int? Cap, bool Low) => new PerformanceSettings { FpsCapOnLaunch = Cap != null, FpsCap = Cap ?? 15, LowGraphicsOnLaunch = Low };

    private static void FpsCap()
    {
        Basic = Path.Combine(Work, "GlobalBasicSettings_13.xml");

        PerformanceStore Store = null;
        void Start(PerformanceStore New = null, int? Cap = 144, int Quality = 10) { Store = New ?? new PerformanceStore(); Open.Clear(); Outside(BasicXml(Cap, 21, Quality)); }
        void Prepare(PerformanceSettings Settings) => RobloxGraphicsSettings.Keep(Basic, Settings, Store, true, () => Open.ToList());
        void Hold(PerformanceSettings Settings) => RobloxGraphicsSettings.Keep(Basic, Settings, Store, false, () => Open.ToList());
        void PutBack() => Hold(null);
        FakeRoblox Launch(PerformanceSettings Settings) { Prepare(Settings); FakeRoblox New = new FakeRoblox(); New.Writes(); PutBack(); return New; }

        // One account
        Start();
        string Before = File.ReadAllText(Basic);
        FakeRoblox Alt = Launch(With(10, true));
        Check(Alt.Runs == "10/1", "a launch gets its FPS cap and lowest graphics");
        Check(Holds() == "144/10", "once it runs, the player's own are back for a Roblox opened from the website");
        Alt.Closes();
        Check(Holds() == "10/1", "(it writes its own over them when it closes)");
        PutBack();
        Check(File.ReadAllText(Basic) == Before && Store.WrittenGraphics.Count == 0, "and they are put back again, with nothing left on record");

        // Only a cap
        Start();
        Alt = Launch(With(60, false));
        Check(Alt.Runs == "60/10" && Holds() == "144/10", "a cap alone leaves the graphics as they are");
        Alt.Closes(); PutBack();
        Check(Holds() == "144/10", "also when it closes");

        // Different caps next to each other
        Start();
        FakeRoblox Main = Launch(With(240, false)), Back = Launch(With(10, true)), Plain = Launch(null);
        Check(Main.Runs == "240/10" && Back.Runs == "10/1" && Plain.Runs == "144/10", "each account runs with its own cap, one without Performance Mode with the player's");
        Back.Closes(); PutBack(); Main.Closes(); PutBack(); Plain.Closes(); PutBack();
        Check(Holds() == "144/10" && Store.WrittenGraphics.Count == 0, "whatever order they close in");

        // Another one writes its values while a launch is starting
        Start();
        Back = Launch(With(10, true));
        Prepare(With(240, false));
        Back.Closes();
        Check(Holds() == "10/1", "(one that closes just then would give the next its cap)");
        Hold(With(240, false));
        Main = new FakeRoblox(); Main.Writes(); PutBack();
        Check(Main.Runs == "240/10", "a launch keeps its cap when another Roblox closes just before it starts");
        Prepare(null); Main.Writes(); Hold(null);
        Check(new FakeRoblox().Runs == "144/10", "also one that gets the player's own");

        // What the player changes in a game is theirs
        Start();
        Alt = Launch(With(10, true));
        Alt.Cap = 120; Alt.Closes(); PutBack();
        Check(Holds() == "120/10", "a cap chosen in the game stays, without the lowest graphics that came with the launch");
        Start();
        Alt = Launch(With(10, true));
        Alt.Quality = 5; Alt.Closes(); PutBack();
        Check(Holds() == "144/5", "a graphics quality too, without the launch's cap");
        Start();
        Alt = Launch(With(60, false)); Alt.Closes(); PutBack();
        Outside(BasicXml(60, 21, 10));
        PutBack(); Prepare(null);
        Check(Holds() == "60/10", "later, the same number is the player's choice");
        Alt = Launch(With(10, false)); Alt.Closes(); PutBack();
        Check(Holds() == "60/10", "and is what comes back from then on");

        // The same while another account stays open, which was launched long before
        Start();
        FakeRoblox Old = Launch(With(10, true));
        void LongAgo(int Which) { Open[Which] = Open[Which].Value.AddHours(-5); foreach (SavedGraphics Each in Store.WrittenGraphics) for (int i = 0; i < Each.At.Count; i++) if (i == Which) Each.At[i] = Each.At[i].AddHours(-5); }
        LongAgo(0);
        Alt = Launch(With(60, false)); Alt.Closes(); PutBack();
        Check(Holds() == "144/10" && Store.WrittenGraphics.Count == 1 && Store.WrittenGraphics[0].FramerateCap == 10, "a closed account's values are forgotten while another account is still open");
        Outside(BasicXml(60, 21, 10)); PutBack();
        Check(Holds() == "60/10", "so its cap can be chosen by the player");
        Old.Writes(); PutBack();
        Check(Holds() == "60/10", "and the open one's values are still not taken for the player's");
        Old = Launch(With(10, true));
        Check(Store.WrittenGraphics.Count == 1 && Store.WrittenGraphics[0].At.Count == 2, "(two accounts with the same values are one record)");
        Old.Closes(); PutBack();
        Check(Holds() == "60/10" && Store.WrittenGraphics.Count == 1, "which stays until the last of them has closed");
        Store.Save(); Store = PerformanceStore.Load();
        Check(Store.WrittenGraphics[0].At?.Count > 0 && Store.WrittenGraphics[0].At[0].Kind == DateTimeKind.Utc, "also over a restart of the app");

        // The player's own cap is the same as an account's, and changes while that one is open
        Start(Cap: 60);
        Alt = Launch(With(60, false));
        Outside(BasicXml(144, 21, 10)); PutBack();
        Alt.Closes(); PutBack();
        Check(Holds() == "144/10", "a cap changed meanwhile is not undone by an account that had the old one");

        // The app was closed meanwhile
        Start();
        Alt = Launch(With(10, true)); Store.Save(); Alt.Closes();
        Store = PerformanceStore.Load(); PutBack();
        Check(Holds() == "144/10", "one that closed while the app was not running is put right when it starts");

        // Nothing is touched for someone who uses none of it, nor written without need
        Start();
        DateTime Written = File.GetLastWriteTimeUtc(Basic);
        RobloxGraphicsSettings.PrepareForLaunch(null, Store); RobloxGraphicsSettings.PrepareForLaunch(With(null, false), Store); Prepare(null); PutBack();
        Check(File.GetLastWriteTimeUtc(Basic) == Written && Store.WrittenGraphics.Count == 0, "without a cap or lower graphics the file is not written");
        Alt = Launch(With(10, false));
        File.Delete("PerformanceSettings.json");
        for (int i = 0; i < 5; i++) PutBack();
        Check(!File.Exists("PerformanceSettings.json"), "an untouched file is not looked into, nor the settings saved, over and over");
        Alt.Closes(); PutBack(); PutBack(); File.Delete("PerformanceSettings.json"); PutBack();
        Check(!File.Exists("PerformanceSettings.json"), "nor with every Roblox closed");
        Prepare(With(10, false)); File.Delete("PerformanceSettings.json"); Hold(With(10, false));
        Check(!File.Exists("PerformanceSettings.json") && Holds() == "10/10", "nor while a launch is held before its Roblox is there");

        // A file that is in use, half written, read-only or without a cap
        Start();
        string Whole = File.ReadAllText(Basic);
        Alt = Launch(With(10, true));
        Outside(Whole.Substring(0, 40));
        bool Refused = false;
        try { PutBack(); } catch (IOException) { Refused = true; }
        Check(Refused && Store.NormalGraphics.FramerateCap == 144 && File.ReadAllText(Basic).Length == 40, "a file Roblox is still writing is left alone, and the player's values stay known");
        Alt.Closes(); PutBack();
        Check(Holds() == "144/10", "and put right once it is whole");
        Start();
        using (FileStream Busy = new FileStream(Basic, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            System.Threading.Tasks.Task.Delay(200).ContinueWith(_ => Busy.Dispose());
            Prepare(With(30, false));
        }
        Check(Holds() == "30/10", "a launch waits a moment for a file in use");
        Start();
        File.SetAttributes(Basic, FileAttributes.ReadOnly);
        bool Denied = false;
        try { Prepare(With(10, false)); } catch (UnauthorizedAccessException) { Denied = true; }
        Hold(With(10, false));
        Check(Denied && Holds() == "144/10", "a file the player made read-only stays as it is, and is not tried over and over");
        File.Delete("PerformanceSettings.json");
        for (int i = 0; i < 5; i++) Hold(With(10, false));
        Check(!File.Exists("PerformanceSettings.json"), "(nor are the settings saved each time)");
        File.SetAttributes(Basic, FileAttributes.Normal);

        Start();
        Alt = Launch(With(60, false)); Alt.Closes(); PutBack(); // on record is nothing now
        Alt = Launch(With(60, false));
        Outside(BasicXml(60, 21, 10)); File.SetAttributes(Basic, FileAttributes.ReadOnly);
        Open.Clear(); Denied = false;
        try { PutBack(); } catch (UnauthorizedAccessException) { Denied = true; }
        File.Delete("PerformanceSettings.json");
        for (int i = 0; i < 5; i++) PutBack();
        Check(Denied && !File.Exists("PerformanceSettings.json") && Holds() == "60/10", "a read-only file with an account's value in it is tried once, not on every look");
        File.SetAttributes(Basic, FileAttributes.Normal);

        // Replaced in one step: whoever reads it meanwhile gets all of the old or all of the new one
        Start();
        string Long = Whole.Replace("<float", new string(' ', 40000) + "<float");
        Outside(Long);
        int Broken = 0, Reads = 0; bool Done = false;
        System.Threading.Tasks.Task Reader = System.Threading.Tasks.Task.Run(() =>
        {
            while (!System.Threading.Volatile.Read(ref Done))
                try
                {
                    using FileStream From = new FileStream(Basic, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using StreamReader Text = new StreamReader(From);
                    if (!Text.ReadToEnd().EndsWith("</roblox>")) Broken++;
                    Reads++;
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
                finally { System.Threading.Thread.Sleep(1); } // or the file is never free on a slow PC, and nothing could ever replace it
        });
        for (int i = 0; i < 100; i++) Prepare(With(10 + i % 2, false));
        System.Threading.Volatile.Write(ref Done, true); Reader.Wait();
        Check(Reads > 20 && Broken == 0, $"a Roblox that reads the file while it is written never gets half of it ({Reads} reads, {Broken} broken)");
        Check(!File.Exists(Basic + ".tmp") && Holds() == "11/10", "and nothing is left behind");
        Start();
        Alt = Launch(With(10, true));
        DateTime Before3 = File.GetLastWriteTimeUtc(Basic);
        Prepare(With(10, true)); FakeRoblox Next = new FakeRoblox(); Next.Writes();
        Before3 = File.GetLastWriteTimeUtc(Basic); Hold(With(10, true));
        Check(File.GetLastWriteTimeUtc(Basic) == Before3, "a client that only picked another GraphicsQualityLevel is no reason to write while the next one starts");
        PutBack();
        Check(Holds() == "144/10" && File.ReadAllText(Basic) == Whole, "and it is put right with the rest");
        Start(Cap: null);
        Prepare(With(10, true));
        Check(Holds() == "/1", "one without a cap in it gets none");
        Start(Cap: -1);
        Alt = Launch(With(10, false)); Alt.Closes(); PutBack();
        Check(Alt.Runs == "10/10" && Holds() == "-1/10", "Roblox's own default (-1) comes back too");

        // Records of older versions
        Start(new PerformanceStore { FpsCapLeftToFlag = true, NormalGraphics = new SavedGraphics { FramerateCap = 240, GraphicsQualityLevel = 21, SavedQualityLevel = 10 }, WrittenGraphics = { new SavedGraphics { FramerateCap = 144, GraphicsQualityLevel = 21, SavedQualityLevel = 1 }, new SavedGraphics { FramerateCap = 60, GraphicsQualityLevel = 7, SavedQualityLevel = 3 } } }, Cap: 144, Quality: 1);
        Open.Add(null); Prepare(null);
        Check(Holds() == "144/10", "from 4.1 to 4.4.3: the cap on record was the player's, the lowest graphics were not");
        Start(new PerformanceStore { NormalGraphics = new SavedGraphics { FramerateCap = 144, GraphicsQualityLevel = 21, SavedQualityLevel = 10 }, WrittenGraphics = { new SavedGraphics { FramerateCap = 15, GraphicsQualityLevel = 21, SavedQualityLevel = 1 } } }, Cap: 15, Quality: 1);
        Prepare(null);
        Check(Holds() == "144/10", "before 4.1 both were the app's");

        // Whose Roblox still has to read the file: each launch is followed by itself
        BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Static;
        List<PerformanceManager.StartingLaunch> Starting = (List<PerformanceManager.StartingLaunch>)typeof(PerformanceManager).GetField("Starting", Any).GetValue(null);
        bool AllStarted() => (bool)typeof(PerformanceManager).GetMethod("AllStarted", Any).Invoke(null, new object[] { 120 });
        PerformanceManager.StartingLaunch One = new PerformanceManager.StartingLaunch(), Two = new PerformanceManager.StartingLaunch();
        Starting.Add(One); Starting.Add(Two);
        PerformanceManager.HasStarted(One);
        Check(!AllStarted() && Starting.Count == 1, "one launch that started says nothing about the next");
        PerformanceManager.HasStarted(Two); PerformanceManager.HasStarted(Two); PerformanceManager.HasStarted(null);
        Check(AllStarted() && Starting.Count == 0, "with the last one started, or stopped, the player's settings come back at once");
        Starting.Add(One); PerformanceManager.HasStarted(One, true);
        Check(!AllStarted() && Starting.Count == 1, "one that updates itself first is waited for");
        Starting.Clear();

        Check(Whole.Replace("144", "10") == RobloxGraphicsSettings.Write(Whole, new SavedGraphics { FramerateCap = 10 }), "nothing else in the file changes");
    }
}
