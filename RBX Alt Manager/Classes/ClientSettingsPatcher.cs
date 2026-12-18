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
            int MaxFPS = AccountManager.General.Exists("MaxFPSValue") ? AccountManager.General.Get<int>("MaxFPSValue") : 240;

            if (!string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN))
                File.Copy(CustomFN, SettingsFN, true);
            else if (AccountManager.General.Get<bool>("UnlockFPS"))
            {
                JObject Settings = File.Exists(SettingsFN) && File.ReadAllText(SettingsFN).TryParseJson(out JObject Existing) ? Existing : new JObject();

                Settings[FpsFlag] = MaxFPS;
                File.WriteAllText(SettingsFN, Settings.ToString(Newtonsoft.Json.Formatting.None));

                SetUnlockWritten(true);
            }
            else if (AccountManager.General.Get<bool>(UnlockWrittenKey))
            {
                // Unlock FPS was turned off: take its flag out again, or the last Max FPS would stay for good.
                if (File.Exists(SettingsFN) && File.ReadAllText(SettingsFN).TryParseJson(out JObject Settings) && Settings.Remove(FpsFlag))
                    File.WriteAllText(SettingsFN, Settings.ToString(Newtonsoft.Json.Formatting.None));

                SetUnlockWritten(false);
            }
        }

        /// <summary>Remembers that "Unlock FPS" put its flag in ClientAppSettings.json, so turning it off can take the flag out.</summary>
        private const string UnlockWrittenKey = "UnlockFPSWritten";

        private static void SetUnlockWritten(bool Written)
        {
            if (AccountManager.General.Get<bool>(UnlockWrittenKey) == Written) return;

            AccountManager.General.Set(UnlockWrittenKey, Written ? "true" : "false", "Set while Unlock FPS has its flag in Roblox's ClientAppSettings.json");
            AccountManager.SaveSettings();
        }

        private const string FpsFlag = "DFIntTaskSchedulerTargetFps";

        /// <summary>
        /// Gives the next Roblox launch the FPS cap of its account's Performance Mode settings, or puts the player's own value back.
        /// "Unlock FPS" sets this same flag for every instance, and it wins over the frame-rate cap in Roblox's own settings file,
        /// so writing only that file was not enough. Like that file, Roblox reads this one once, while starting.
        /// Call right after <see cref="PatchSettings"/>.
        /// </summary>
        /// <param name="Cap">The FPS cap for this launch, or null for none.</param>
        public static void ApplyPerformanceFps(int? Cap, PerformanceStore Store)
        {
            if (Store == null || (Cap == null && !Store.FpsFlagWritten)) return; // never touch the file for someone who does not use the cap

            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null) return;

            DirectoryInfo SettingsFolder = new DirectoryInfo(Path.Combine(VersionFolder.FullName, "ClientSettings"));

            if (!SettingsFolder.Exists) SettingsFolder.Create();

            string SettingsFN = Path.Combine(SettingsFolder.FullName, "ClientAppSettings.json");
            string CustomFN = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;
            bool UsesCustomFile = !string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN);

            JObject Settings = File.Exists(SettingsFN) && File.ReadAllText(SettingsFN).TryParseJson(out JObject Existing) ? Existing : new JObject();

            if (Cap != null)
                Settings[FpsFlag] = Cap.Value;
            else if (UsesCustomFile) { Store.FpsFlagWritten = false; Store.Save(); return; } // PatchSettings has already copied the player's own file back
            else if (AccountManager.General.Get<bool>("UnlockFPS"))
                Settings[FpsFlag] = AccountManager.General.Exists("MaxFPSValue") ? AccountManager.General.Get<int>("MaxFPSValue") : 240;
            else
                Settings.Remove(FpsFlag);

            File.WriteAllText(SettingsFN, Settings.ToString(Newtonsoft.Json.Formatting.None));

            Store.FpsFlagWritten = Cap != null;
            Store.Save();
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
