using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    public static class ClientSettingsPatcher
    {
        public static void PatchSettings()
        {
            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null) { Program.Logger.Error("Can't patch ClientAppSettings: no installed Roblox version folder was found"); return; }

            DirectoryInfo SettingsFolder = new DirectoryInfo(Path.Combine(VersionFolder.FullName, "ClientSettings"));

            if (!SettingsFolder.Exists) SettingsFolder.Create();

            string CustomFN = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;
            string SettingsFN = Path.Combine(SettingsFolder.FullName, "ClientAppSettings.json");

            // The FPS flag is written by ApplyFps alone, right after this.
            if (!string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN))
                File.Copy(CustomFN, SettingsFN, true);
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
        /// The one place that writes Roblox's frame-rate flag (DFIntTaskSchedulerTargetFps) into ClientAppSettings.json.
        /// The flag wins over the frame-rate cap in Roblox's own settings file, which is therefore left to the player.
        /// Which value a launch gets, first match wins:
        /// 1. the account's Performance Mode "Limit frame rate" cap;
        /// 2. Settings › Unlock FPS's Max FPS (not with a custom ClientAppSettings file, which has always taken its place);
        /// 3. the player's own value, put back as it was before the manager first wrote the flag (or taken out if there was none).
        /// Roblox reads the file once, while starting. Call right after <see cref="PatchSettings"/>.
        /// </summary>
        /// <param name="PerformanceCap">The account's Performance Mode FPS cap for this launch, or null for none.</param>
        /// <param name="Store">Where the player's own value is kept; null while Performance Mode has not started.</param>
        public static void ApplyFps(int? PerformanceCap, PerformanceStore Store)
        {
            string CustomFN = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;
            bool UsesCustomFile = !string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN);

            int? Unlock = !UsesCustomFile && AccountManager.General.Get<bool>("UnlockFPS") ? Math.Max(5, AccountManager.General.Get("MaxFPSValue", 240)) : (int?)null;
            int? Wanted = PerformanceCap ?? Unlock;
            bool Written = Store?.FpsFlagWritten == true || AccountManager.General.Get<bool>(UnlockWrittenKey);

            if (Wanted == null && !Written) return; // never touch the file for someone who uses neither

            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null) { Program.Logger.Error("Can't set the FPS flag: no installed Roblox version folder was found"); return; }

            DirectoryInfo SettingsFolder = new DirectoryInfo(Path.Combine(VersionFolder.FullName, "ClientSettings"));

            if (!SettingsFolder.Exists) SettingsFolder.Create();

            string SettingsFN = Path.Combine(SettingsFolder.FullName, "ClientAppSettings.json");
            string Before = File.Exists(SettingsFN) ? File.ReadAllText(SettingsFN) : null;
            bool Readable = Before == null || Before.TryParseJson(out JObject _);
            JObject Settings = Before != null && Before.TryParseJson(out JObject Existing) ? Existing : new JObject();

            lock ((object)Store ?? NoStore)
            {
                if (UsesCustomFile)
                {
                    // PatchSettings has just copied the player's own file in: whatever it holds is theirs, and there is nothing to put back.
                    Store?.PlayerFlags.Remove(FpsFlag);

                    if (Wanted != null) Settings[FpsFlag] = Wanted.Value;
                }
                else if (Wanted != null)
                {
                    // The first time the manager writes the flag, the value already there is the player's own.
                    if (!Written && Store != null)
                    {
                        if (Settings.TryGetValue(FpsFlag, out JToken Own)) Store.PlayerFlags[FpsFlag] = Own.DeepClone();
                        else Store.PlayerFlags.Remove(FpsFlag);
                    }

                    Settings[FpsFlag] = Wanted.Value;
                }
                else
                {
                    if (Store != null && Store.PlayerFlags.TryGetValue(FpsFlag, out JToken Own)) Settings[FpsFlag] = Own.DeepClone();
                    else Settings.Remove(FpsFlag); // none was recorded: there was none, or an older version wrote this one without keeping it

                    Store?.PlayerFlags.Remove(FpsFlag);
                }

                if (Store != null) Store.FpsFlagWritten = Wanted != null;
            }

            string After = Settings.ToString(Newtonsoft.Json.Formatting.None);

            // A file that can't be read is only replaced to set a value, never just to take one away (that would empty it).
            if (After != Before && (Readable || Wanted != null)) File.WriteAllText(SettingsFN, After);

            if (Store != null)
            {
                Store.Save();
                SetUnlockWritten(false); // the store keeps track from now on
            }
            else SetUnlockWritten(Wanted != null); // no store to keep the player's value in: at least remember the flag is ours
        }

        /// <summary>
        /// Puts the player's own values back in the version launches use now, before another version is chosen: what the app
        /// wrote is only recorded once, not for each version.
        /// </summary>
        public static void TakeOutOwnFlags(PerformanceStore Store)
        {
            string CustomFN = AccountManager.General?.Get("CustomClientSettings");

            if (AccountManager.General == null || (!string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN))) return; // copied in anew for every launch

            string SettingsFN = FindVersionFolder() is DirectoryInfo Folder ? Path.Combine(Folder.FullName, "ClientSettings", "ClientAppSettings.json") : null;

            if (SettingsFN == null || !File.Exists(SettingsFN) || !File.ReadAllText(SettingsFN).TryParseJson(out JObject Settings)) return;

            lock ((object)Store ?? NoStore)
            {
                bool Fps = Store?.FpsFlagWritten == true || AccountManager.General.Get<bool>(UnlockWrittenKey);

                if (!Fps && !(Store?.FlagsWritten.Count > 0)) return;

                if (Fps)
                {
                    if (Store != null && Store.PlayerFlags.TryGetValue(FpsFlag, out JToken Own)) Settings[FpsFlag] = Own.DeepClone();
                    else Settings.Remove(FpsFlag);

                    Store?.PlayerFlags.Remove(FpsFlag);
                }

                if (Store?.FlagsWritten.Count > 0) Merge(Settings, new Dictionary<string, string>(), Store, false);

                File.WriteAllText(SettingsFN, Settings.ToString(Newtonsoft.Json.Formatting.None));

                if (Store != null) Store.FpsFlagWritten = false;
            }

            Store?.Save();
            UI.Ui.Invoke(() => SetUnlockWritten(false));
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
        /// starting, so each launch gets its own flags. Call right after <see cref="PatchSettings"/>.
        /// </summary>
        public static void ApplyPerformanceFlags(PerformanceSettings Settings, PerformanceStore Store)
        {
            if (Store == null) return;

            SortedDictionary<string, string> Wanted = PerformanceFlags(Settings);

            lock (Store)
                if (Wanted.Count == 0 && Store.FlagsWritten.Count == 0) return; // never touch the file for someone who does not use the flags

            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null) { Program.Logger.Error("Can't write Performance Mode FastFlags: no installed Roblox version folder was found"); return; }

            DirectoryInfo SettingsFolder = new DirectoryInfo(Path.Combine(VersionFolder.FullName, "ClientSettings"));

            if (!SettingsFolder.Exists) SettingsFolder.Create();

            string SettingsFN = Path.Combine(SettingsFolder.FullName, "ClientAppSettings.json");
            string CustomFN = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;
            bool UsesCustomFile = !string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN);

            string Before = File.Exists(SettingsFN) ? File.ReadAllText(SettingsFN) : null;
            JObject Json = Before != null && Before.TryParseJson(out JObject Existing) ? Existing : new JObject();

            lock (Store)
            {
                Merge(Json, Wanted, Store, UsesCustomFile);
            }

            string After = Json.ToString(Newtonsoft.Json.Formatting.None);

            if (After != Before) File.WriteAllText(SettingsFN, After);

            Store.Save();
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
        /// The version folder of the Roblox install that roblox-player: links open, or null.
        /// Roblox leaves old registry entries behind when it updates (roblox\DefaultIcon can name a folder it has since
        /// deleted), so the link's own command is asked first, and the newest installed version folder is the last resort.
        /// </summary>
        public static DirectoryInfo FindVersionFolder()
        {
            List<string> Candidates = new List<string>
            {
                ExePathFromCommand(ReadDefault(Registry.CurrentUser, @"Software\Classes\roblox-player\shell\open\command")),
                ExePathFromCommand(ReadDefault(Registry.ClassesRoot, @"roblox-player\shell\open\command")),
                ExePathFromCommand(ReadDefault(Registry.ClassesRoot, @"roblox\DefaultIcon")),
            };

            foreach (string Exe in Candidates)
            {
                if (string.IsNullOrEmpty(Exe)) continue;

                DirectoryInfo Folder;

                try { Folder = Directory.GetParent(Exe); }
                catch (Exception) { continue; } // a malformed path

                if (IsVersionFolder(Folder)) return Folder;
            }

            try
            {
                DirectoryInfo Versions = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions"));

                if (Versions.Exists)
                    return Versions.EnumerateDirectories("version-*").Where(IsVersionFolder).OrderByDescending(Each => Each.LastWriteTimeUtc).FirstOrDefault();
            }
            catch (Exception x) { Program.Logger.Error($"Could not look through Roblox's version folders: {x.Message}"); }

            return null;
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
