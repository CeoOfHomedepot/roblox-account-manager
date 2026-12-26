using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System.IO;

/// <summary>The frame rate limit in ClientAppSettings.json, and the player's own settings file.</summary>
internal static partial class Runner
{
    private static void FpsFlag()
    {
        const string Players = "{\"DFIntTaskSchedulerTargetFps\":144,\"Other\":\"x\"}";
        void Set(PerformanceStore Store, DirectoryInfo Folder, int? Wanted, bool Custom = false, bool? Ours = null) => ClientFlags.ApplyFps(Wanted, Store, Folder, Custom, Ours ?? Store?.FpsFlagWritten == true);

        DirectoryInfo A = Version("fps", "a", Players);
        PerformanceStore Store = new PerformanceStore();
        Set(Store, A, 30);
        Check(File.ReadAllText(FlagFile(A)) == Players.Replace("144", "30") && Store.FpsFlagWritten && (int)Store.PlayerFlags[Fps] == 144, "an FPS limit is a number, and the player's own is remembered");
        Set(Store, A, 20);
        Check((int)Read(A)[Fps] == 20 && (int)Store.PlayerFlags[Fps] == 144, "the next limit does not count as the player's");
        Set(Store, A, null);
        Check(File.ReadAllText(FlagFile(A)) == Players && !Store.FpsFlagWritten && Store.PlayerFlags.Count == 0, "without a limit the player's own is back");

        File.WriteAllText(FlagFile(A), "{\"Other\":1}");
        Set(Store, A, 30); Set(Store, A, null);
        Check(File.ReadAllText(FlagFile(A)) == "{\"Other\":1}", "or none, when there was none");

        // A file that can be read but not written
        File.WriteAllText(FlagFile(A), Players);
        Check(Throws(() => Set(Store, A, 30), FlagFile(A)) && !Store.FpsFlagWritten && Store.PlayerFlags.Count == 0, "a limit that could not be written is not on record");
        Set(Store, A, 30);
        Check(Throws(() => Set(Store, A, null), FlagFile(A)) && Store.FpsFlagWritten && (int)Store.PlayerFlags[Fps] == 144, "one that could not be taken out still is, with the player's own");
        Set(Store, A, null);
        Check(File.ReadAllText(FlagFile(A)) == Players, "and the next launch puts that back");

        string Same = "{ \"DFIntTaskSchedulerTargetFps\": 30 }";
        File.WriteAllText(FlagFile(A), "{\"DFIntTaskSchedulerTargetFps\":30}");
        using (new FileStream(FlagFile(A), FileMode.Open, FileAccess.Read, FileShare.Read)) Set(new PerformanceStore(), A, 30);
        Check(true, "nothing is written when nothing changes");

        // The player's own file, copied in before every launch
        Store = new PerformanceStore { FpsFlagWritten = true };
        Store.PlayerFlags[Fps] = 144;
        string Custom = Path.Combine(Work, "mine.json");
        File.WriteAllText(Custom, Same);
        ClientFlags.Prepare(A, Custom);
        Check(File.ReadAllText(FlagFile(A)) == Same, "the player's file is copied in");
        Set(Store, A, null, true);
        Check(File.ReadAllText(FlagFile(A)) == Same && !Store.FpsFlagWritten && Store.PlayerFlags.Count == 0, "and left as it is, and what was known of the last one is forgotten");
        Set(Store, A, 15, true);
        Check((int)Read(A)[Fps] == 15 && Store.FpsFlagWritten && Store.PlayerFlags.Count == 0, "a Performance Mode cap goes over it");
        ClientFlags.Prepare(A, Custom);
        Check(File.ReadAllText(FlagFile(A)) == Same, "until it is copied in anew");
        File.SetAttributes(Custom, FileAttributes.ReadOnly);
        File.SetAttributes(FlagFile(A), FileAttributes.ReadOnly);
        ClientFlags.Prepare(A, Custom);
        Set(Store, A, 15, true);
        ClientFlags.Prepare(A, Custom);
        Check(File.ReadAllText(FlagFile(A)) == Same && !File.GetAttributes(FlagFile(A)).HasFlag(FileAttributes.ReadOnly) && File.GetAttributes(Custom).HasFlag(FileAttributes.ReadOnly), "a read-only one too, each time");
        File.SetAttributes(Custom, FileAttributes.Normal);
        File.SetAttributes(FlagFile(A), FileAttributes.ReadOnly);
        Check(Throws(() => Set(new PerformanceStore(), A, 40), Custom), "a file the player made read-only is left alone");
        Set(new PerformanceStore { FpsFlagWritten = true }, A, 40);
        Check((int)Read(A)[Fps] == 40, "but not one that already has a limit of the app's");
        File.WriteAllText(FlagFile(A), Same);
        ClientFlags.Prepare(A, null);
        Check(File.ReadAllText(FlagFile(A)) == Same, "without one nothing is changed");

        // Files that are not there, or broken
        DirectoryInfo New = Directory.CreateDirectory(Path.Combine(Work, "fps", "version-new"));
        ClientFlags.Prepare(New, null);
        Check(Directory.Exists(Path.Combine(New.FullName, "ClientSettings")) && !File.Exists(FlagFile(New)), "a new version gets the folder, not a file");
        Set(new PerformanceStore { FpsFlagWritten = true }, New, null);
        Check(!File.Exists(FlagFile(New)), "nor when there is nothing to take out");
        Set(new PerformanceStore(), New, 60);
        Check(File.ReadAllText(FlagFile(New)) == "{\"DFIntTaskSchedulerTargetFps\":60}", "a limit makes the file");

        A = Version("fps", "broken", "{ not json");
        Set(new PerformanceStore { FpsFlagWritten = true }, A, null);
        Check(File.ReadAllText(FlagFile(A)) == "{ not json", "an unreadable file is not emptied");
        Set(new PerformanceStore(), A, 60);
        Check((int)Read(A)[Fps] == 60 && Read(A).Count == 1, "but replaced for a limit");

        A = Version("fps", "null", "null"); // JSON, but no settings
        ClientFlags.TakeOutOwnFlags(new PerformanceStore { FpsFlagWritten = true }, A, true);
        Check(File.ReadAllText(FlagFile(A)) == "null", "a file with only null in it has nothing to take out");
        ClientFlags.ApplyPerformanceFlags(new System.Collections.Generic.SortedDictionary<string, string> { ["DFFlagX"] = "True" }, new PerformanceStore(), A, false);
        Check((string)Read(A)["DFFlagX"] == "True", "and gets its flags like any other");

        // Performance Mode has not started
        A = Version("fps", "alone", Players);
        Set(null, A, 60);
        Check((int)Read(A)[Fps] == 60, "without the store a limit is set");
        Set(null, A, null, Ours: true);
        Check(!Read(A).ContainsKey(Fps) && Read(A).Count == 1, "and taken out");
    }
}
