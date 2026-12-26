using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System.IO;

/// <summary>The frame rate limit older versions left in ClientAppSettings.json, and the player's own settings file.</summary>
internal static partial class Runner
{
    private static void FpsFlag()
    {
        const string Players = "{\"DFIntTaskSchedulerTargetFps\":144,\"Other\":\"x\"}";

        static PerformanceStore Left(int? Own = null)
        {
            PerformanceStore Store = new PerformanceStore { FpsFlagWritten = true };
            if (Own != null) Store.PlayerFlags[Fps] = Own;
            return Store;
        }

        static bool Forgotten(PerformanceStore Store) => !Store.FpsFlagWritten && !Store.PlayerFlags.ContainsKey(Fps);

        DirectoryInfo A = Version("fps", "a", Players.Replace("144", "30"));
        PerformanceStore Store = Left(144);
        ClientFlags.TakeOutFps(Store, A, false);
        Check(File.ReadAllText(FlagFile(A)) == Players && Forgotten(Store), "an older version's FPS flag goes, and the player's own is back");

        File.WriteAllText(FlagFile(A), "{\"DFIntTaskSchedulerTargetFps\":30,\"Other\":1}");
        ClientFlags.TakeOutFps(Store = Left(), A, false);
        Check(File.ReadAllText(FlagFile(A)) == "{\"Other\":1}" && Forgotten(Store), "or none, when there was none");

        // A file that can be read but not written
        File.WriteAllText(FlagFile(A), Players.Replace("144", "30"));
        Store = Left(144);
        Check(Throws(() => ClientFlags.TakeOutFps(Store, A, false), FlagFile(A)) && Store.FpsFlagWritten && (int)Store.PlayerFlags[Fps] == 144, "a flag that could not be taken out is still on record, with the player's own");
        ClientFlags.TakeOutFps(Store, A, false);
        Check(File.ReadAllText(FlagFile(A)) == Players, "and the next launch puts that back");
        File.SetAttributes(FlagFile(A), FileAttributes.ReadOnly);
        File.SetAttributes(FlagFile(A), FileAttributes.Normal);

        // The player's own file, copied in before every launch
        string Same = "{ \"DFIntTaskSchedulerTargetFps\": 30 }", Custom = Path.Combine(Work, "mine.json");
        File.WriteAllText(Custom, Same);
        ClientFlags.Prepare(A, Custom);
        Check(File.ReadAllText(FlagFile(A)) == Same, "the player's file is copied in");
        ClientFlags.TakeOutFps(Store = Left(144), A, true);
        Check(File.ReadAllText(FlagFile(A)) == Same && Forgotten(Store), "and left as it is, and what was known of the last one is forgotten");
        File.SetAttributes(Custom, FileAttributes.ReadOnly);
        File.SetAttributes(FlagFile(A), FileAttributes.ReadOnly);
        ClientFlags.Prepare(A, Custom);
        ClientFlags.Prepare(A, Custom);
        Check(File.ReadAllText(FlagFile(A)) == Same && !File.GetAttributes(FlagFile(A)).HasFlag(FileAttributes.ReadOnly) && File.GetAttributes(Custom).HasFlag(FileAttributes.ReadOnly), "a read-only one too, each time");
        File.SetAttributes(Custom, FileAttributes.Normal);
        File.SetAttributes(FlagFile(A), FileAttributes.ReadOnly);
        ClientFlags.TakeOutFps(Left(), A, false);
        Check(Read(A).Count == 0, "the app's flag also goes from a file an earlier custom one made read-only");
        File.WriteAllText(FlagFile(A), Same);
        ClientFlags.Prepare(A, null);
        Check(File.ReadAllText(FlagFile(A)) == Same, "without one nothing is changed");

        // Files that are not there, or broken
        DirectoryInfo New = Directory.CreateDirectory(Path.Combine(Work, "fps", "version-new"));
        ClientFlags.Prepare(New, null);
        Check(Directory.Exists(Path.Combine(New.FullName, "ClientSettings")) && !File.Exists(FlagFile(New)), "a new version gets the folder, not a file");
        ClientFlags.TakeOutFps(Store = Left(144), New, false);
        Check(!File.Exists(FlagFile(New)) && Forgotten(Store), "nor when there is nothing to take out");

        A = Version("fps", "broken", "{ not json");
        ClientFlags.TakeOutFps(Left(), A, false);
        Check(File.ReadAllText(FlagFile(A)) == "{ not json", "an unreadable file is not emptied");

        A = Version("fps", "null", "null"); // JSON, but no settings
        ClientFlags.TakeOutFps(Left(), A, false);
        ClientFlags.TakeOutOwnFlags(Left(), A, true);
        Check(File.ReadAllText(FlagFile(A)) == "null", "a file with only null in it has nothing to take out");
        ClientFlags.ApplyPerformanceFlags(new System.Collections.Generic.SortedDictionary<string, string> { ["DFFlagX"] = "True" }, new PerformanceStore(), A, false);
        Check((string)Read(A)["DFFlagX"] == "True", "and gets its flags like any other");
    }
}
