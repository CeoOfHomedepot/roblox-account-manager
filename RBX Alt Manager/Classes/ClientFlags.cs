using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    public static class ClientFlags
    {
        /// <summary>The player's own settings file (Settings, "Custom ClientAppSettings"), or null when none is chosen or it is gone.</summary>
        private static string CustomFile()
        {
            string Chosen = AccountManager.General?.Get("CustomClientSettings");

            return !string.IsNullOrEmpty(Chosen) && File.Exists(Chosen) ? Chosen : null;
        }

        private static string SettingsFile(DirectoryInfo VersionFolder) => Path.Combine(VersionFolder.FullName, "ClientSettings", "ClientAppSettings.json");

        private static void Write(string Target, JObject Flags) => File.WriteAllText(Target, Flags.ToString(Newtonsoft.Json.Formatting.None));

        /// <summary>
        /// Gets Roblox's settings file ready for a launch: the player's own file is copied in anew each time. Without one nothing
        /// is changed here, as what the app itself sets is up to <see cref="ApplyFps(int?, PerformanceStore)"/> and <see cref="ApplyPerformanceFlags(PerformanceSettings, PerformanceStore)"/>.
        /// </summary>
        public static void Prepare()
        {
            if (FindVersionFolder() is DirectoryInfo Folder) Prepare(Folder, CustomFile());
            else Program.Logger.Error("Can't prepare ClientAppSettings.json: no installed Roblox version folder was found");
        }

        /// <summary>The same for one version folder. Custom is null without a file of the player's.</summary>
        public static void Prepare(DirectoryInfo VersionFolder, string Custom)
        {
            string Target = SettingsFile(VersionFolder);

            Directory.CreateDirectory(Path.GetDirectoryName(Target));

            if (Custom == null) return;

            // A read-only file stays read-only when it is copied, and then neither the next copy nor the frame rate limit could be written
            AccountManager.AllowReplacing(Target);
            File.Copy(Custom, Target, true);
            AccountManager.AllowReplacing(Target);
        }

        /// <summary>
        /// Set while the FPS flag in ClientAppSettings.json was written without Performance Mode's store to keep track (older
        /// versions' "Unlock FPS", or a launch before Performance Mode started), so it is still taken out again later.
        /// </summary>
        private const string UnlockWrittenKey = "UnlockFPSWritten";

        private static void SetUnlockWritten(bool Written)
        {
            if (AccountManager.General.Get<bool>(UnlockWrittenKey) == Written) return;

            AccountManager.General.Set(UnlockWrittenKey, Written ? "true" : "false", "Set while the manager's FPS flag is in Roblox's ClientAppSettings.json");
            AccountManager.SaveSettings();
        }

        private const string FpsFlag = "DFIntTaskSchedulerTargetFps";
        private static readonly object NoStore = new object();

        /// <summary>
        /// Sets the frame rate limit of the next launch, or takes out the one an earlier launch got. Nothing else writes this flag.
        ///
        /// Performance Mode's cap goes first, then "Unlock FPS" from the settings, which a custom settings file replaces. Roblox
        /// goes by this flag rather than by the frame rate cap in its own settings file, so that one is left to the player.
        /// Call after <see cref="Prepare()"/>, which can put another file in place. Store is null until Performance Mode has started.
        /// </summary>
        public static void ApplyFps(int? PerformanceCap, PerformanceStore Store)
        {
            bool Custom = CustomFile() != null;
            int? Wanted = PerformanceCap;

            if (Wanted == null && !Custom && AccountManager.General.Get<bool>("UnlockFPS")) Wanted = Math.Max(5, AccountManager.General.Get("MaxFPSValue", 240));

            bool Ours = Store?.FpsFlagWritten == true || AccountManager.General.Get<bool>(UnlockWrittenKey);

            if (Wanted == null && !Ours) return; // never touch the file for someone who does not use this

            if (!(FindVersionFolder() is DirectoryInfo Folder)) { Program.Logger.Error("Can't set the frame rate limit: no installed Roblox version folder was found"); return; }

            ApplyFps(Wanted, Store, Folder, Custom, Ours);

            Store?.Save();
            SetUnlockWritten(Store == null && Wanted != null); // with a store, that is what keeps track
        }

        /// <summary>The same for one version folder. Ours: the flag in the file is the app's, not the player's. The store is changed but not saved.</summary>
        public static void ApplyFps(int? Wanted, PerformanceStore Store, DirectoryInfo VersionFolder, bool UsesCustomFile, bool Ours)
        {
            string Target = SettingsFile(VersionFolder);

            Directory.CreateDirectory(Path.GetDirectoryName(Target));

            lock ((object)Store ?? NoStore)
            {
                string Before = File.Exists(Target) ? File.ReadAllText(Target) : null;
                JObject Json = Before.TryParseJson(out JObject Found) && Found != null ? Found : new JObject(); // one Roblox can't read either is as good as none

                JToken Known = null; // the player's own value, from before the app set one
                bool WasWritten = Store?.FpsFlagWritten == true;

                Store?.PlayerFlags.TryGetValue(FpsFlag, out Known);

                JToken Keep = null; // what has to be known of it from now on

                if (Wanted is int Limit)
                {
                    // The first time, the file holds the player's value. A custom file was just copied in and always has it.
                    if (!UsesCustomFile) Keep = Ours ? Known : Json[FpsFlag]?.DeepClone();

                    Json[FpsFlag] = Limit;
                }
                else if (!UsesCustomFile)
                {
                    if (Known != null) Json[FpsFlag] = Known.DeepClone();
                    else Json.Remove(FpsFlag);
                }

                if (Store != null) Remember(Store, Keep, Wanted != null);

                // With nothing to put in, a file that can't be read is left as it is instead of being emptied
                bool Write = Wanted != null || (!UsesCustomFile && (Found != null || Json.Count > 0));

                if (!Write) return;

                string After = Json.ToString(Newtonsoft.Json.Formatting.None);

                if (After == Before) return;

                try
                {
                    if (Ours) AccountManager.AllowReplacing(Target); // an earlier custom file can have made it read-only

                    File.WriteAllText(Target, After);
                }
                catch when (Store != null) // the file is as it was, so what is known of it has to be as well
                {
                    Remember(Store, Known, WasWritten);
                    throw;
                }
            }
        }

        private static void Remember(PerformanceStore Store, JToken PlayersFps, bool Written)
        {
            if (PlayersFps != null) Store.PlayerFlags[FpsFlag] = PlayersFps;
            else Store.PlayerFlags.Remove(FpsFlag);

            Store.FpsFlagWritten = Written;
        }

        /// <summary>
        /// Puts the player's own values back in the version launches use now, before another version is chosen: what the app
        /// wrote is only recorded once, not for each version.
        /// </summary>
        public static void TakeOutOwnFlags(PerformanceStore Store)
        {
            if (AccountManager.General == null || CustomFile() != null) return; // copied in anew for every launch

            if (!(FindVersionFolder() is DirectoryInfo Folder) || !TakeOutOwnFlags(Store, Folder, AccountManager.General.Get<bool>(UnlockWrittenKey))) return;

            Store?.Save();
            UI.Ui.Invoke(() => SetUnlockWritten(false));
        }

        /// <summary>The same for one version folder. False when there was nothing to take out.</summary>
        public static bool TakeOutOwnFlags(PerformanceStore Store, DirectoryInfo VersionFolder, bool Fps)
        {
            string Target = SettingsFile(VersionFolder), RecordFN = Path.Combine(VersionFolder.FullName, "ClientSettings", RecordName);

            if (!File.Exists(Target) || !File.ReadAllText(Target).TryParseJson(out JObject Settings) || Settings == null) return false; // the text "null" is JSON too

            lock ((object)Store ?? NoStore)
            {
                if (Store != null) LoadRecord(Store, VersionFolder);

                Fps |= Store?.FpsFlagWritten == true;

                if (!Fps && !(Store?.FlagsWritten.Count > 0)) return false;

                Dictionary<string, JToken> PlayerBefore = Store == null ? null : new Dictionary<string, JToken>(Store.PlayerFlags);
                List<string> WrittenBefore = Store?.FlagsWritten;

                if (Fps)
                {
                    if (Store != null && Store.PlayerFlags.TryGetValue(FpsFlag, out JToken Own)) Settings[FpsFlag] = Own.DeepClone();
                    else Settings.Remove(FpsFlag);

                    Store?.PlayerFlags.Remove(FpsFlag);
                }

                if (Store?.FlagsWritten.Count > 0) Merge(Settings, new Dictionary<string, string>(), Store, false);

                try { Write(Target, Settings); }
                catch when (Store != null) // the flags are still in the file, so what the player had must stay known
                {
                    Store.PlayerFlags = PlayerBefore;
                    Store.FlagsWritten = WrittenBefore;
                    throw;
                }

                if (Store != null) Store.FpsFlagWritten = false;

                try { if (Store != null && File.Exists(RecordFN)) SaveRecord(RecordFN, Store); } // or back in this version, what you set there since would count as the app's
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not update {RecordFN}: {x.Message}"); }
            }

            return true;
        }

        /// <summary>
        /// The FastFlags a launch with these settings wants, by name. Every one is on the allowlist Roblox has read from
        /// ClientAppSettings.json since September 2025; flags off that list are ignored by Roblox. Values are strings
        /// ("True", "1"), the form Roblox's own flag files use. Empty for an account that is not in Performance Mode.
        /// </summary>
        public static SortedDictionary<string, string> PerformanceFlags(PerformanceSettings Settings)
        {
            SortedDictionary<string, string> Flags = new SortedDictionary<string, string>(StringComparer.Ordinal);

            if (Settings == null) return Flags;

            if (Settings.DisableAntiAliasing) Flags["FIntDebugForceMSAASamples"] = "1"; // one sample per pixel: no MSAA

            if (Settings.LowerTextureQuality)
            {
                Flags["DFFlagTextureQualityOverrideEnabled"] = "True";
                Flags["DFIntTextureQualityOverride"] = Math.Max(0, Math.Min(3, Settings.TextureQuality)).ToString();
            }

            if (Settings.RemoveGrass)
            {
                Flags["FIntFRMMinGrassDistance"] = "0";
                Flags["FIntFRMMaxGrassDistance"] = "0";
            }

            if (Settings.PauseLightingUpdates) Flags["DFFlagDebugPauseVoxelizer"] = "True";

            string Api = Settings.GraphicsApi switch
            {
                RobloxGraphicsApi.Direct3D11 => "FFlagDebugGraphicsPreferD3D11",
                RobloxGraphicsApi.Vulkan => "FFlagDebugGraphicsPreferVulkan",
                RobloxGraphicsApi.OpenGL => "FFlagDebugGraphicsPreferOpenGL",
                _ => null
            };

            if (Api != null) Flags[Api] = "True";

            return Flags;
        }

        /// <summary>One comparable string for the flags a launch wants, so launches that differ wait for each other.</summary>
        public static string FlagsSignature(PerformanceSettings Settings) => string.Join(",", PerformanceFlags(Settings).Select(Flag => $"{Flag.Key}={Flag.Value}"));

        /// <summary>
        /// Gives the next Roblox launch the FastFlags of its account's Performance Mode settings, and puts the player's
        /// own values back for flags an earlier launch set but this one does not want. Roblox reads the file once, while
        /// starting, so each launch gets its own flags. Call right after <see cref="Prepare"/>.
        /// </summary>
        public static void ApplyPerformanceFlags(PerformanceSettings Settings, PerformanceStore Store)
        {
            if (Store == null) return;

            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null) { Program.Logger.Error("Can't write Performance Mode FastFlags: no installed Roblox version folder was found"); return; }

            ApplyPerformanceFlags(PerformanceFlags(Settings), Store, VersionFolder, CustomFile() != null);
        }

        /// <summary>The same for one version folder, whatever the installed one is.</summary>
        public static void ApplyPerformanceFlags(IDictionary<string, string> Wanted, PerformanceStore Store, DirectoryInfo VersionFolder, bool UsesCustomFile)
        {
            string Target = SettingsFile(VersionFolder), TargetFolder = Path.GetDirectoryName(Target);

            lock (Store) LoadRecord(Store, VersionFolder);

            if (!Store.LeftoverFlagsCleaned)
            {
                Store.LeftoverFlagsCleaned = CleanLeftovers(Store, VersionFolder, UsesCustomFile); // tried again next launch if a file was in use
                Store.Save();
            }

            lock (Store)
                if (Wanted.Count == 0 && Store.FlagsWritten.Count == 0) return; // never touch the file for someone who does not use the flags

            Directory.CreateDirectory(TargetFolder);

            string Before = File.Exists(Target) ? File.ReadAllText(Target) : null;
            JObject Json = Before != null && Before.TryParseJson(out JObject Existing) && Existing != null ? Existing : new JObject();

            // The record first covers the old and the new flags together, so whatever fails or stops half-way, everything of
            // the manager's in the file is on record along with the player's own values.
            string RecordFN = Path.Combine(TargetFolder, RecordName);

            try
            {
                lock (Store)
                {
                    List<string> WrittenBefore = Store.FlagsWritten;
                    Dictionary<string, JToken> PlayerBefore = new Dictionary<string, JToken>(Store.PlayerFlags);

                    Merge(Json, Wanted, Store, UsesCustomFile);

                    List<string> WrittenAfter = Store.FlagsWritten;
                    Dictionary<string, JToken> PlayerAfter = Store.PlayerFlags;

                    Store.FlagsWritten = WrittenBefore.Union(WrittenAfter).ToList();
                    Store.PlayerFlags = new Dictionary<string, JToken>(PlayerBefore);
                    foreach (KeyValuePair<string, JToken> Own in PlayerAfter) Store.PlayerFlags[Own.Key] = Own.Value;

                    SaveRecord(RecordFN, Store);

                    string After = Json.ToString(Newtonsoft.Json.Formatting.None);

                    if (After != Before) File.WriteAllText(Target, After);

                    Store.FlagsWritten = WrittenAfter;
                    Store.PlayerFlags = PlayerAfter;

                    try { SaveRecord(RecordFN, Store); }
                    catch (Exception x) { Program.Logger.Error($"Could not update {RecordFN}: {x.Message}"); } // the one from before the write covers these flags too
                }
            }
            finally { Store.Save(); }
        }

        /// <summary>Which flags in the ClientAppSettings.json next to it are the manager's, and the player's own values of them.</summary>
        private class FlagRecord
        {
            public List<string> Written = new List<string>();
            public Dictionary<string, JToken> Player = new Dictionary<string, JToken>();
        }

        private const string RecordName = "RobloxAccountManager.json";

        /// <summary>
        /// Makes the store's record be about this version folder. Every Roblox version has a flag file of its own, and the
        /// store can be lost (the app moved to another folder), so the record next to the flags is the one that counts.
        /// </summary>
        private static void LoadRecord(PerformanceStore Store, DirectoryInfo VersionFolder)
        {
            string RecordFN = Path.Combine(VersionFolder.FullName, "ClientSettings", RecordName);
            FlagRecord Record = null;

            try
            {
                if (File.Exists(RecordFN)) Record = Newtonsoft.Json.JsonConvert.DeserializeObject<FlagRecord>(File.ReadAllText(RecordFN));
            }
            catch (Exception x) { Program.Logger.Error($"Could not read {RecordFN}: {x.Message}"); }

            // An older version of the app saved the store last (it drops FlagsFolder) and wrote flags: it knew nothing of the record.
            if (Store.FlagsFolder == null && Store.FlagsWritten.Count > 0) Record = null;

            // Without a record there, the store's own is right if it is about this folder (or from before it said which one).
            bool SameFolder = Store.FlagsFolder == null || string.Equals(Store.FlagsFolder, VersionFolder.FullName, StringComparison.OrdinalIgnoreCase);

            Store.FlagsFolder = VersionFolder.FullName;

            if (Record == null)
            {
                if (SameFolder) return;

                Record = new FlagRecord();
            }

            Store.FlagsWritten = Record.Written ?? new List<string>();

            // The FPS flag is ApplyFps's, which keeps the player's value in the store alone.
            foreach (string Name in Store.PlayerFlags.Keys.Where(Name => Name != FpsFlag).ToList()) Store.PlayerFlags.Remove(Name);

            if (Record.Player != null)
                foreach (KeyValuePair<string, JToken> Own in Record.Player)
                    if (Own.Key != FpsFlag) Store.PlayerFlags[Own.Key] = Own.Value;
        }

        private static void SaveRecord(string RecordFN, PerformanceStore Store)
        {
            FlagRecord Record = new FlagRecord
            {
                Written = Store.FlagsWritten,
                Player = Store.PlayerFlags.Where(Own => Own.Key != FpsFlag).ToDictionary(Own => Own.Key, Own => Own.Value)
            };

            File.WriteAllText(RecordFN + ".tmp", Newtonsoft.Json.JsonConvert.SerializeObject(Record));
            File.Move(RecordFN + ".tmp", RecordFN, true);
        }

        /// <summary>
        /// Once per store: takes out flags older versions wrote and then lost track of, in every installed Roblox version.
        /// The player's flags as they were are first kept in ClientAppSettings.json.bak, in case one was theirs after all.
        /// A folder that was looked through gets a record, so it is never looked through again.
        /// Returns false when another version's folder has to be tried again; throws when the current one does.
        /// </summary>
        private static bool CleanLeftovers(PerformanceStore Store, DirectoryInfo VersionFolder, bool UsesCustomFile)
        {
            if (!UsesCustomFile) CleanFolder(Store, VersionFolder); // a custom file is a fresh copy of the player's own

            bool Done = true;

            try
            {
                if (VersionFolder.Parent == null) return true;

                foreach (DirectoryInfo Folder in VersionFolder.Parent.EnumerateDirectories("version-*").Where(IsVersionFolder).ToList())
                {
                    if (string.Equals(Folder.FullName, VersionFolder.FullName, StringComparison.OrdinalIgnoreCase)) continue;

                    try { CleanFolder(new PerformanceStore(), Folder); } // the store's list is about the current folder only
                    catch (Exception x) { Program.Logger.Error($"Could not look for leftover FastFlags in {Folder.Name}: {x.Message}"); Done = false; }
                }
            }
            catch (Exception x) { Program.Logger.Error($"Could not look through Roblox's version folders: {x.Message}"); Done = false; }

            return Done;
        }

        private static void CleanFolder(PerformanceStore Store, DirectoryInfo Folder)
        {
            string Target = SettingsFile(Folder);
            string RecordFN = Path.Combine(Folder.FullName, "ClientSettings", RecordName);

            if (File.Exists(RecordFN)) return; // tracked, so nothing was lost
            if (!File.Exists(Target) || !File.ReadAllText(Target).TryParseJson(out JObject Json) || Json == null) return;

            lock (Store)
            {
                Dictionary<string, JToken> PlayerBefore = new Dictionary<string, JToken>(Store.PlayerFlags);
                JObject Own = (JObject)Json.DeepClone(); // the file as it would be without the manager's flags

                foreach (string Name in Store.FlagsWritten)
                    if (PlayerBefore.TryGetValue(Name, out JToken Value)) Own[Name] = Value.DeepClone();
                    else Own.Remove(Name);

                int Before = Json.Count;
                List<string> Removed = RemoveLeftovers(Json, Store);

                try
                {
                    if (Removed.Count > 0)
                    {
                        string Backup = Target + ".bak";

                        for (int Number = 2; File.Exists(Backup); Number++) Backup = $"{Target}.bak{Number}";

                        Write(Backup, Own);

                        if (Json.Count != Before)
                        {
                            try { Write(Target, Json); }
                            catch { File.Delete(Backup); throw; } // nothing was taken out, and the next try makes its own
                        }

                        Program.Logger.Info($"Removed FastFlags an older version left in {Folder.Name}: {string.Join(", ", Removed)}");
                    }
                }
                catch { Store.PlayerFlags = PlayerBefore; throw; }

                SaveRecord(RecordFN, Store);
            }
        }

        /// <summary>
        /// Takes out flags that count as the player's own but look like the manager's: exactly the values it writes, for at
        /// least three of the four options that used to be on in every preset. Paused lighting goes even by itself, because
        /// it can turn dark areas black. Returns the names.
        /// </summary>
        public static List<string> RemoveLeftovers(JObject Settings, PerformanceStore Store)
        {
            bool Has(string Name, params string[] Values)
            {
                JToken Own = Store.FlagsWritten.Contains(Name) ? (Store.PlayerFlags.TryGetValue(Name, out JToken Kept) ? Kept : null) : Settings[Name];

                return Own?.Type == JTokenType.String && Values.Contains((string)Own);
            }

            const string Pause = "DFFlagDebugPauseVoxelizer";
            List<string[]> Found = new List<string[]>();

            if (Has("FIntDebugForceMSAASamples", "1")) Found.Add(new[] { "FIntDebugForceMSAASamples" });
            if (Has("DFFlagTextureQualityOverrideEnabled", "True") && Has("DFIntTextureQualityOverride", "0", "1", "2", "3")) Found.Add(new[] { "DFFlagTextureQualityOverrideEnabled", "DFIntTextureQualityOverride" });
            if (Has("FIntFRMMinGrassDistance", "0") && Has("FIntFRMMaxGrassDistance", "0")) Found.Add(new[] { "FIntFRMMinGrassDistance", "FIntFRMMaxGrassDistance" });
            if (Has(Pause, "True")) Found.Add(new[] { Pause });

            List<string> Leftover = Found.Where(Names => Found.Count >= 3 || Names[0] == Pause).SelectMany(Names => Names).ToList();

            foreach (string Name in Leftover)
            {
                if (Store.FlagsWritten.Contains(Name)) Store.PlayerFlags.Remove(Name); // the value in the file is this launch's to change
                else Settings.Remove(Name);
            }

            return Leftover;
        }

        /// <summary>
        /// Puts <paramref name="Wanted"/> into <paramref name="Settings"/> and restores the player's values of flags that were
        /// written for an earlier launch. With a custom settings file, PatchSettings has just copied the player's own file
        /// in, so there is nothing to restore and the file's values are not recorded as the player's.
        /// </summary>
        public static void Merge(JObject Settings, IDictionary<string, string> Wanted, PerformanceStore Store, bool UsesCustomFile)
        {
            if (!UsesCustomFile)
            {
                foreach (string Name in Store.FlagsWritten.Where(Name => !Wanted.ContainsKey(Name)).ToList())
                {
                    if (Store.PlayerFlags.TryGetValue(Name, out JToken Own)) Settings[Name] = Own.DeepClone();
                    else Settings.Remove(Name);

                    Store.PlayerFlags.Remove(Name);
                }

                // The first time a flag is written, whatever the file held for it is the player's own value.
                foreach (string Name in Wanted.Keys.Where(Name => !Store.FlagsWritten.Contains(Name)))
                {
                    if (Settings.TryGetValue(Name, out JToken Own)) Store.PlayerFlags[Name] = Own.DeepClone();
                    else Store.PlayerFlags.Remove(Name);
                }
            }
            else Store.PlayerFlags.Clear();

            foreach (KeyValuePair<string, string> Flag in Wanted) Settings[Flag.Key] = Flag.Value;

            Store.FlagsWritten = Wanted.Keys.ToList();
        }

        /// <summary>
        /// The folder of the Roblox that opens when a game is launched, or null when none is found. What Windows starts for Roblox's
        /// links goes first: the user's own entry, then the PC's. Updates leave old entries behind, and the icon's can name a folder
        /// that is gone, so each only counts while there is a Roblox in its folder. After that, the version installed last.
        /// </summary>
        public static DirectoryInfo FindVersionFolder()
        {
            foreach ((RegistryKey Root, string Key) in new[]
            {
                (Registry.CurrentUser, @"Software\Classes\roblox-player\shell\open\command"),
                (Registry.ClassesRoot, @"roblox-player\shell\open\command"),
                (Registry.ClassesRoot, @"roblox\DefaultIcon")
            })
            {
                DirectoryInfo Named = FolderOf(ExePathFromCommand(ReadDefault(Root, Key)));

                if (IsVersionFolder(Named)) return Named;
            }

            try
            {
                DirectoryInfo Versions = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions"));

                return Versions.Exists ? Versions.EnumerateDirectories("version-*").Where(IsVersionFolder).MaxBy(Each => Each.LastWriteTimeUtc) : null;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not look through Roblox's version folders: {x.Message}");

                return null;
            }
        }

        private static DirectoryInfo FolderOf(string Exe)
        {
            if (string.IsNullOrWhiteSpace(Exe)) return null;

            try { return new FileInfo(Exe).Directory; }
            catch (Exception x) when (x is ArgumentException || x is NotSupportedException || x is IOException || x is UnauthorizedAccessException || x is System.Security.SecurityException) { return null; } // not a path
        }

        /// <summary>The program a shell command or icon entry names: "C:\a b\x.exe" %1 or C:\x.exe,0 gives the exe's path.</summary>
        public static string ExePathFromCommand(string Command)
        {
            if (string.IsNullOrWhiteSpace(Command)) return null;

            Command = Command.Trim();

            if (Command.StartsWith("\""))
            {
                int End = Command.IndexOf('"', 1);

                return End > 1 ? Command.Substring(1, End - 1) : null;
            }

            int Exe = Command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);

            return Exe > 0 ? Command.Substring(0, Exe + 4) : Command.Split(',')[0].Trim();
        }

        /// <summary>Whether a folder holds an installed Roblox player: Studio's folders are named the same way.</summary>
        private static bool IsVersionFolder(DirectoryInfo Folder) =>
            Folder != null && Folder.Exists && Folder.Name.StartsWith("version-", StringComparison.OrdinalIgnoreCase)
            && (File.Exists(Path.Combine(Folder.FullName, "RobloxPlayerBeta.exe")) || File.Exists(Path.Combine(Folder.FullName, "RobloxPlayerLauncher.exe")));

        private static string ReadDefault(RegistryKey Root, string Path)
        {
            try
            {
                using RegistryKey Key = Root.OpenSubKey(Path);

                return Key?.GetValue("") as string;
            }
            catch (Exception) { return null; }
        }
    }
}
