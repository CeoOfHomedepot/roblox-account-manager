using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

/// <summary>Runner.exe &lt;app build folder&gt;: see run-tests.ps1.</summary>
internal static partial class Runner
{
    private const string Pause = "DFFlagDebugPauseVoxelizer", Fps = "DFIntTaskSchedulerTargetFps", Msaa = "FIntDebugForceMSAASamples";
    // What the older version left behind on a player's PC.
    private const string Leftover = "{\"FFlagDebugGraphicsPreferD3D11\":\"True\",\"DFFlagDebugPauseVoxelizer\":\"True\",\"DFIntTaskSchedulerTargetFps\":144,\"FIntFRMMaxGrassDistance\":\"0\",\"FIntFRMMinGrassDistance\":\"0\",\"DFFlagTextureQualityOverrideEnabled\":\"True\",\"DFIntTextureQualityOverride\":\"0\",\"FIntDebugForceMSAASamples\":\"1\"}";

    private static string Work;
    private static int Failed, Passed;

    private static int Main(string[] Args)
    {
        if (Args[0] == "--installer") return StandIn();

        string AppDir = Path.GetFullPath(Args[0]);

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string Dll = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(Dll) ? Assembly.LoadFrom(Dll) : null;
        };

        Work = Directory.CreateTempSubdirectory("ram-flags-").FullName;
        Environment.CurrentDirectory = Work; // the store saves here

        try { Run(); FpsFlag(); FpsCap(); Presets(); Windows(); Installer(); }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        Console.WriteLine($"{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void Check(bool Ok, string What)
    {
        if (Ok) Passed++; else Failed++;
        Console.WriteLine($"{(Ok ? "PASS" : "FAIL")} {What}");
    }

    private static DirectoryInfo Version(string Root, string Name, string Flags)
    {
        DirectoryInfo Folder = Directory.CreateDirectory(Path.Combine(Work, Root, "version-" + Name));
        File.WriteAllText(Path.Combine(Folder.FullName, "RobloxPlayerBeta.exe"), "");
        Directory.CreateDirectory(Path.Combine(Folder.FullName, "ClientSettings"));
        if (Flags != null) File.WriteAllText(FlagFile(Folder), Flags);
        return Folder;
    }

    private static string FlagFile(DirectoryInfo Folder) => Path.Combine(Folder.FullName, "ClientSettings", "ClientAppSettings.json");
    private static string RecordFile(DirectoryInfo Folder) => Path.Combine(Folder.FullName, "ClientSettings", "RobloxAccountManager.json");

    /// <summary>True when the action fails while the file can be read but not written.</summary>
    private static bool Throws(Action Try, string Locked)
    {
        using (new FileStream(Locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            try { Try(); return false; } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return true; }
    }

    private static JObject Read(DirectoryInfo Folder) => JObject.Parse(File.ReadAllText(FlagFile(Folder)));
    private static void Launch(PerformanceStore Store, DirectoryInfo Folder, PerformanceSettings Settings, bool Custom = false) =>
        ClientFlags.ApplyPerformanceFlags(ClientFlags.PerformanceFlags(Settings), Store, Folder, Custom);

    private static void Run()
    {
        foreach (PerformancePreset Preset in new[] { PerformancePreset.Main, PerformancePreset.Balanced, PerformancePreset.Background })
            Check(!ClientFlags.PerformanceFlags(PerformancePresets.Build(Preset, 50, true)).ContainsKey(Pause), $"{Preset} does not pause lighting");
        Check(!new PerformanceSettings().PauseLightingUpdates, "new settings do not pause lighting");

        File.WriteAllText("PerformanceSettings.json", "{\"FastFlagsAdded\":true,\"StartDelayUpdated\":true,\"Default\":{\"PauseLightingUpdates\":true},\"Accounts\":{\"1\":{\"Custom\":{\"PauseLightingUpdates\":true}}}}");
        PerformanceStore Store = PerformanceStore.Load();
        Check(!Store.Default.PauseLightingUpdates && !Store.Accounts[1].Custom.PauseLightingUpdates, "saved settings are turned off once");
        Store.Default.PauseLightingUpdates = true; Store.Save();
        Check(PerformanceStore.Load().Default.PauseLightingUpdates, "turned on again, it stays on");

        // The store was lost: nothing says the flags are the manager's
        DirectoryInfo A = Version("lost", "a", Leftover), Old = Version("lost", "old", Leftover);
        Store = new PerformanceStore();
        Launch(Store, A, null);
        Check(Read(A).Properties().Select(P => P.Name).OrderBy(N => N).SequenceEqual(new[] { Fps, "FFlagDebugGraphicsPreferD3D11" }.OrderBy(N => N)), "leftovers go with Performance Mode off; FPS and graphics API stay");
        Check(!Read(Old).ContainsKey(Pause), "leftovers in another version folder go too");
        Check(File.ReadAllText(FlagFile(A) + ".bak") == Leftover, "the old file is kept as .bak");

        // The leftovers were already recorded as the player's own
        A = Version("poisoned", "a", Leftover);
        Store = new PerformanceStore { FlagsWritten = JObject.Parse(Leftover).Properties().Select(P => P.Name).Where(N => N != Fps).ToList() };
        foreach (string Name in Store.FlagsWritten) Store.PlayerFlags[Name] = JObject.Parse(Leftover)[Name];
        Store.PlayerFlags[Fps] = 144;
        Launch(Store, A, null);
        Check(!Read(A).ContainsKey(Pause) && !Read(A).ContainsKey(Msaa), "leftovers recorded as the player's go");
        Check((int)Store.PlayerFlags[Fps] == 144, "the player's FPS value stays recorded");

        Check(JToken.DeepEquals(JObject.Parse(File.ReadAllText(FlagFile(A) + ".bak")), JObject.Parse(Leftover)), "and the values are kept as .bak");

        // Flags of the player's own
        A = Version("own", "a", "{\"FIntDebugForceMSAASamples\":\"4\",\"FIntFRMMinGrassDistance\":\"0\",\"FIntFRMMaxGrassDistance\":\"0\",\"Other\":1}");
        string Own = Read(A).ToString();
        Store = new PerformanceStore();
        Launch(Store, A, null);
        Check(Read(A).ToString() == Own && !File.Exists(FlagFile(A) + ".bak"), "a player's own flags are not touched");
        Launch(Store, A, new PerformanceSettings());
        Check((string)Read(A)[Msaa] == "1", "a launch gets its flags");
        Launch(new PerformanceStore(), A, null); // the app was moved: a new, empty store
        Check(Read(A).ToString() == Own || JToken.DeepEquals(Read(A), JObject.Parse(Own)), "with the store lost, the record puts the player's flags back");

        // Player adds the flag by hand after the one-time cleanup
        File.WriteAllText(FlagFile(A), "{\"DFFlagDebugPauseVoxelizer\":\"True\"}");
        Launch(Store, A, null);
        Check(Read(A).ContainsKey(Pause), "a flag added by hand later stays");

        // Two version folders, used in turn
        A = Version("two", "a", null); DirectoryInfo B = Version("two", "b", "{\"FIntDebugForceMSAASamples\":\"8\"}");
        Store = new PerformanceStore();
        Launch(Store, A, new PerformanceSettings());
        Launch(Store, B, new PerformanceSettings());
        Launch(Store, B, null);
        Check((string)Read(B)[Msaa] == "8" && Read(B).Count == 1, "the second version folder gets its own values back");
        Launch(Store, A, null);
        Check(Read(A).Count == 0, "and the first one is cleaned when it is used again");

        // Another Roblox version is chosen: the flags go, and so does what the record says of them
        A = Version("switched", "a", "{\"FIntDebugForceMSAASamples\":\"4\"}");
        Store = new PerformanceStore();
        Launch(Store, A, new PerformanceSettings());
        Check(ClientFlags.TakeOutOwnFlags(Store, A, false) && Read(A).Count == 1 && (string)Read(A)[Msaa] == "4", "switching versions puts the player's flags back");
        Check(!ClientFlags.TakeOutOwnFlags(Store, A, false), "once");
        File.WriteAllText(FlagFile(A), "{\"FIntDebugForceMSAASamples\":\"2\"}"); // changed by the player before switching back
        Launch(Store, A, new PerformanceSettings()); Launch(Store, A, null);
        Check((string)Read(A)[Msaa] == "2", "back in that version, what the player set since is kept");
        Launch(Store, A, new PerformanceSettings());
        Check(ClientFlags.TakeOutOwnFlags(new PerformanceStore(), A, false) && (string)Read(A)[Msaa] == "2", "also with the store lost");

        Store = new PerformanceStore { FpsFlagWritten = true };
        Launch(Store, A, new PerformanceSettings());
        Store.PlayerFlags[Fps] = 144;
        Check(Throws(() => ClientFlags.TakeOutOwnFlags(Store, A, false), FlagFile(A)) && Store.FpsFlagWritten && (int)Store.PlayerFlags[Fps] == 144 && Store.FlagsWritten.Contains(Msaa), "a file in use: nothing is forgotten");
        Check(ClientFlags.TakeOutOwnFlags(Store, A, false) && (int)Read(A)[Fps] == 144 && (string)Read(A)[Msaa] == "2", "and the next try puts it all back");

        Store = new PerformanceStore(); // the two used in turn
        A = Version("two", "a", null);
        // Opting in, then out
        PerformanceSettings Paused = new PerformanceSettings { PauseLightingUpdates = true };
        Launch(Store, A, Paused);
        Check((string)Read(A)[Pause] == "True", "the player can still choose to pause lighting");
        Launch(Store, A, new PerformanceSettings());
        Check(!Read(A).ContainsKey(Pause), "and unticking takes it out at the next launch");

        // A custom file is copied in before every launch and is the player's
        A = Version("custom", "a", Leftover);
        Launch(new PerformanceStore(), A, null, true);
        Check(Read(A).ContainsKey(Pause) && !File.Exists(FlagFile(A) + ".bak"), "a custom settings file is left alone");

        // Files that are in use for a moment
        string OwnMsaa = "{\"FIntDebugForceMSAASamples\":\"4\"}";
        A = Version("locked", "a", OwnMsaa);
        Store = new PerformanceStore();
        Launch(Store, A, new PerformanceSettings());
        Check(Throws(() => Launch(Store, A, null), FlagFile(A)), "a locked flag file is reported");
        Launch(new PerformanceStore(), A, null);
        Check(JToken.DeepEquals(Read(A), JObject.Parse(OwnMsaa)), "after a failed write the next launch still puts the player's flags back");

        Check(Throws(() => Launch(Store, A, new PerformanceSettings()), RecordFile(A)) && Read(A).Count == 1, "no flags are written without a record");
        Launch(Store, A, new PerformanceSettings()); Launch(Store, A, null);
        Check(JToken.DeepEquals(Read(A), JObject.Parse(OwnMsaa)), "and later launches work again");

        A = Version("lockedclean", "a", Leftover); Old = Version("lockedclean", "old", Leftover);
        Store = new PerformanceStore();
        Check(Throws(() => Launch(Store, A, new PerformanceSettings()), FlagFile(A)) && !Store.LeftoverFlagsCleaned, "a cleanup that failed is not done");
        Throws(() => Launch(Store, A, null), FlagFile(Old));
        Check(!Read(A).ContainsKey(Pause) && Read(Old).ContainsKey(Pause) && !Store.LeftoverFlagsCleaned, "another version's locked file does not stop this one");
        Launch(Store, A, null);
        Check(!Read(Old).ContainsKey(Pause) && Store.LeftoverFlagsCleaned, "and is cleaned at the next launch");

        // The player puts the flags back from the backup; then the store is lost
        File.Copy(FlagFile(A) + ".bak", FlagFile(A), true);
        Launch(new PerformanceStore(), A, null);
        Check(Read(A).ContainsKey(Pause), "flags put back from the backup stay, even with the store lost");

        // Back to an older version for a launch: it ignores the record and drops the new fields
        A = Version("older", "a", null);
        Launch(new PerformanceStore(), A, new PerformanceSettings()); Launch(new PerformanceStore(), A, null);
        JObject Flags = JObject.FromObject(ClientFlags.PerformanceFlags(new PerformanceSettings { PauseLightingUpdates = true }));
        File.WriteAllText(FlagFile(A), Flags.ToString());
        Store = new PerformanceStore { FlagsWritten = Flags.Properties().Select(P => P.Name).ToList() };
        Launch(Store, A, null);
        Check(Read(A).Count == 0, "flags written by an older version in between are taken out");

        A = Version("broken", "a", "{ not json");
        Launch(new PerformanceStore(), A, null);
        Check(File.ReadAllText(FlagFile(A)) == "{ not json", "an unreadable file is left alone");
    }
}
