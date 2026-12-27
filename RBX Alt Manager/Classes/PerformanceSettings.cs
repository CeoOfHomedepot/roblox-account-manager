using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>The old single window choice, read from settings saved before Minimize and Size were separate.</summary>
    public enum PerformanceWindowMode
    {
        Unchanged,
        Minimize,
        Resize
    }

    public enum PerformanceWindowSize
    {
        Unchanged,
        /// <summary>Fills the screen the window is on.</summary>
        Full,
        /// <summary>1280×720, or less on a smaller screen.</summary>
        Medium,
        /// <summary>The smallest size Windows and Roblox let the window have.</summary>
        Smallest,
        /// <summary>WindowWidth × WindowHeight.</summary>
        Custom
    }

    /// <summary>How the graphics card ranks an instance's work. The values are Windows' own (D3DKMT_SCHEDULINGPRIORITYCLASS).</summary>
    public enum GpuPriorityLevel
    {
        Low = 1,
        Normal = 2,
        AboveNormal = 3,
        High = 4
    }

    /// <summary>The graphics API Roblox is asked to use. Automatic leaves the choice to Roblox.</summary>
    public enum RobloxGraphicsApi
    {
        Automatic,
        Direct3D11,
        Vulkan,
        OpenGL
    }

    /// <summary>
    /// One set of limits that Performance Mode puts on a Roblox instance.
    /// </summary>
    public class PerformanceSettings
    {
        public ProcessPriorityClass Priority = ProcessPriorityClass.Idle;

        /// <summary>Seconds to leave a freshly launched instance alone so it can load and join at full speed.</summary>
        public int ApplyDelaySeconds = 1;
        /// <summary>Lift the limits while the instance's window is the one being used.</summary>
        public bool PauseWhileFocused = true;

        public bool LimitCores;
        /// <summary>One bit per logical core (bit 0 = core 0).</summary>
        public ulong CoreMask;

        public bool CpuCapEnabled = true;
        /// <summary>Percent of the whole machine, not of one core.</summary>
        public int CpuCapPercent = DefaultCpuCap();

        public bool EfficiencyMode = true;
        /// <summary>The opposite of efficiency mode: Windows never slows this instance down or moves it to efficiency cores to save power.</summary>
        public bool FullSpeed;
        public bool LowMemoryPriority = true;
        public bool LowIoPriority = true;
        public GpuPriorityLevel GpuPriority = GpuPriorityLevel.Low;

        /// <summary>Settings saved before GPU priority had levels kept it as one tick box: turned into a level while loading, never written.</summary>
        [JsonProperty("LowGpuPriority")]
        private bool LegacyLowGpuPriority { set => GpuPriority = value ? GpuPriorityLevel.Low : GpuPriorityLevel.Normal; }

        public bool TrimRam = true;
        public int TrimIntervalSeconds = 45;

        public bool RestartOnHighRam;
        public int RestartRamMB = 2500;

        public bool MinimizeWindow;
        public PerformanceWindowSize WindowSize = PerformanceWindowSize.Unchanged;
        /// <summary>Used by the Custom size.</summary>
        public int WindowWidth = 320;
        public int WindowHeight = 240;

        public bool Mute;

        public bool LowGraphicsOnLaunch;
        public bool FpsCapOnLaunch;
        public int FpsCap = 15;

        // FastFlags on Roblox's allowlist, written to ClientAppSettings.json just before launch (see ClientFlags).
        /// <summary>No multisample anti-aliasing.</summary>
        public bool DisableAntiAliasing = true;
        public bool LowerTextureQuality = true;
        /// <summary>0 = lowest, 1 = low, 2 = medium, 3 = high.</summary>
        public int TextureQuality = 0;
        public bool RemoveGrass = true;
        /// <summary>Stops Roblox rebuilding its lighting grid as things move, which saves CPU. Off by default: dark areas can turn black.</summary>
        public bool PauseLightingUpdates;
        public RobloxGraphicsApi GraphicsApi = RobloxGraphicsApi.Automatic;

        /// <summary>About three quarters of one core, so an instance stays responsive on any CPU.</summary>
        public static int DefaultCpuCap() => Math.Max(5, Math.Min(100, (int)Math.Round(75.0 / Environment.ProcessorCount)));

        public PerformanceSettings Clone() => JsonConvert.DeserializeObject<PerformanceSettings>(JsonConvert.SerializeObject(this));

        /// <summary>Changes whenever any value changes, so a running instance knows to re-apply.</summary>
        public string Signature() => JsonConvert.SerializeObject(this);

        /// <summary>Settings saved before Minimize and Size were separate kept both in one value: turned into the new ones while loading, never written.</summary>
        [JsonProperty("WindowMode")]
        private PerformanceWindowMode LegacyWindowMode
        {
            set
            {
                if (value == PerformanceWindowMode.Minimize) MinimizeWindow = true;
                else if (value == PerformanceWindowMode.Resize) WindowSize = PerformanceWindowSize.Custom;
            }
        }

        public void Sanitize()
        {
            if (!Enum.IsDefined(typeof(ProcessPriorityClass), Priority) || Priority == ProcessPriorityClass.RealTime) Priority = ProcessPriorityClass.Normal;
            if (!Enum.IsDefined(typeof(PerformanceWindowSize), WindowSize)) WindowSize = PerformanceWindowSize.Unchanged;
            if (!Enum.IsDefined(typeof(RobloxGraphicsApi), GraphicsApi)) GraphicsApi = RobloxGraphicsApi.Automatic;
            if (!Enum.IsDefined(typeof(GpuPriorityLevel), GpuPriority)) GpuPriority = GpuPriorityLevel.Normal;
            if (EfficiencyMode) FullSpeed = false; // the two ask Windows for opposite things

            ApplyDelaySeconds = Clamp(ApplyDelaySeconds, 0, 600);
            CpuCapPercent = Clamp(CpuCapPercent, 1, 100);
            TrimIntervalSeconds = Clamp(TrimIntervalSeconds, 5, 3600);
            RestartRamMB = Clamp(RestartRamMB, 300, 65536);
            WindowWidth = Clamp(WindowWidth, 160, 7680);
            WindowHeight = Clamp(WindowHeight, 120, 4320);
            FpsCap = Clamp(FpsCap, 1, 1000);
            TextureQuality = Clamp(TextureQuality, 0, 3);
        }

        /// <summary>True when the settings raise the instance above what Windows gives it by itself.</summary>
        public bool Boosts => Priority is ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High || FullSpeed || GpuPriority > GpuPriorityLevel.Normal;

        /// <summary>
        /// What to apply while "pause limits while the window is in use" is in effect: every limit off, every boost kept,
        /// so an account set up to run faster does not slow down at the moment it is being played.
        /// </summary>
        public PerformanceSettings WhilePaused()
        {
            PerformanceSettings Paused = Clone();

            if (!(Priority is ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High)) Paused.Priority = ProcessPriorityClass.Normal;
            if (GpuPriority < GpuPriorityLevel.Normal) Paused.GpuPriority = GpuPriorityLevel.Normal;

            Paused.LimitCores = false;
            Paused.CpuCapEnabled = false;
            Paused.EfficiencyMode = false;
            Paused.LowMemoryPriority = false;
            Paused.LowIoPriority = false;
            Paused.TrimRam = false;

            return Paused;
        }

        private static int Clamp(int Value, int Min, int Max) => Math.Max(Min, Math.Min(Max, Value));
    }

    public class AccountPerformance
    {
        /// <summary>The tick box on the Performance page, for an account that has no preset and no main account to follow.</summary>
        public bool Enabled;
        /// <summary>The preset chosen for this account by hand. Null means "automatic": Main for the main account, Background for the others while there is a main account.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public PerformancePreset? Preset;
        /// <summary>The preset chosen by hand that unticking the account took off, so ticking it again brings it back. Null while there is none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public PerformancePreset? BeforeOff;
        /// <summary>The values behind the Custom preset. Null means "use the default settings".</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public PerformanceSettings Custom;
        /// <summary>The live FPS limit (see FrameThrottle), or null for none. Apart from the presets, so it works with any of them and with Performance Mode off.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public int? LiveFps;
        /// <summary>Keep the live FPS limit while the account's window is the one being used.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool LiveFpsWhileFocused;
    }

    /// <summary>
    /// The graphics values Roblox keeps in GlobalBasicSettings, as we last saw or wrote them.
    /// </summary>
    public class SavedGraphics
    {
        public int? FramerateCap;
        public int? GraphicsQualityLevel;
        public int? SavedQualityLevel;
        /// <summary>When launches were given these values (UTC), for as long as their Roblox may be open. Null in the player's own, and in what versions up to 4.4.3 wrote.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<DateTime> At;

        public bool SameAs(SavedGraphics Other) => Other != null && FramerateCap == Other.FramerateCap && GraphicsQualityLevel == Other.GraphicsQualityLevel && SavedQualityLevel == Other.SavedQualityLevel;
    }

    /// <summary>
    /// Everything Performance Mode saves, kept in PerformanceSettings.json next to the exe.
    /// Accounts are keyed by UserID so renames and re-imports keep their settings.
    /// </summary>
    public class PerformanceStore
    {
        public PerformanceSettings Default = new PerformanceSettings();
        public Dictionary<long, AccountPerformance> Accounts = new Dictionary<long, AccountPerformance>();
        /// <summary>The one account that gets the Main preset. While it is set, every other account without a preset of its own uses Background.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public long? MainUserID;
        /// <summary>Percent of the CPU's cores kept for the main account; background accounts share the rest.</summary>
        public int MainCoreShare = PerformancePresets.DefaultMainShare;
        public bool CloseLeftoverCrashHandlers;
        /// <summary>Automatic tuning (see AutoTune): hold background accounts back more while the PC is full.</summary>
        public bool AutoTune;
        /// <summary>Ask before a launch that Windows has no memory for.</summary>
        public bool WarnBeforeTooMany = true;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public RoomTuning RoomTuning;
        /// <summary>The last result of "Measure what it saves".</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public Savings LastSavings;
        /// <summary>Set once the mute option has been used, see PerformanceManager.UpdateMute.</summary>
        public bool MuteUsed;
        /// <summary>Set while ClientAppSettings.json holds an FPS target an older version wrote, until ClientFlags.TakeOutFps puts the player's own value (kept in PlayerFlags) back.</summary>
        public bool FpsFlagWritten;
        /// <summary>Set once saved limits still on the old 20 second start delay have been moved to the new 1 second default.</summary>
        public bool StartDelayUpdated;
        /// <summary>Set once settings saved before the FastFlag, full speed and GPU level options existed have been given values that suit them.</summary>
        public bool FastFlagsAdded;
        /// <summary>Set once "Pause lighting updates", which used to be on by default, has been turned off in saved settings.</summary>
        public bool PausedLightingRemoved;
        /// <summary>Set once FastFlags older versions left behind have been looked for, see ClientFlags.CleanLeftovers.</summary>
        public bool LeftoverFlagsCleaned;

        /// <summary>The FastFlags in ClientAppSettings.json that hold values written for a Performance Mode launch.</summary>
        public List<string> FlagsWritten = new List<string>();
        /// <summary>
        /// The Roblox version folder that <see cref="FlagsWritten"/> and <see cref="PlayerFlags"/> (all but the FPS flag) are about.
        /// The record kept in that folder, next to the flags, goes first: it survives this file being lost.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string FlagsFolder;
        /// <summary>The player's own values of those flags, put back when a launch no longer wants them. A flag missing here was not in the file.</summary>
        public Dictionary<string, JToken> PlayerFlags = new Dictionary<string, JToken>();

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public SavedGraphics NormalGraphics;
        /// <summary>What was written for launches whose Roblox may still write it back (see RobloxGraphicsSettings), so it is never mistaken for the player's own. Null: that value was the player's.</summary>
        public List<SavedGraphics> WrittenGraphics = new List<SavedGraphics>();
        /// <summary>Set by versions 4.1 to 4.4.3, which left the FramerateCap in Roblox's own settings file to the player: the caps in <see cref="WrittenGraphics"/> are not the app's then.</summary>
        public bool FpsCapLeftToFlag;

        private static readonly string FilePath = Path.Combine(Program.DataFolder, "PerformanceSettings.json");
        private static readonly object FileLock = new object();

        public static PerformanceStore Load()
        {
            PerformanceStore Store = null;

            try
            {
                if (File.Exists(FilePath))
                    Store = JsonConvert.DeserializeObject<PerformanceStore>(File.ReadAllText(FilePath));
            }
            catch (Exception x) { Program.Logger.Error($"Failed to load PerformanceSettings.json: {x.Message}"); }

            Store ??= new PerformanceStore();
            Store.Default ??= new PerformanceSettings();
            Store.Accounts ??= new Dictionary<long, AccountPerformance>();
            Store.WrittenGraphics ??= new List<SavedGraphics>();
            Store.WrittenGraphics.RemoveAll(Written => Written == null);
            Store.FlagsWritten ??= new List<string>();
            Store.PlayerFlags ??= new Dictionary<string, JToken>();

            Store.Default.Sanitize();

            Store.MainCoreShare = Math.Max(10, Math.Min(90, Store.MainCoreShare));

            foreach (AccountPerformance Entry in Store.Accounts.Values)
            {
                if (Entry == null) continue;

                Entry.Custom?.Sanitize();

                if (Entry.LiveFps is int LiveFps) Entry.LiveFps = LiveFps < FrameThrottle.MinFps ? null : Math.Min(LiveFps, FrameThrottle.MaxFps); // a damaged number must not become the harshest limit

                if (Entry.Preset != null && !Enum.IsDefined(typeof(PerformancePreset), Entry.Preset.Value)) Entry.Preset = null;
                if (Entry.BeforeOff != null && (Entry.BeforeOff == PerformancePreset.Off || !Enum.IsDefined(typeof(PerformancePreset), Entry.BeforeOff.Value))) Entry.BeforeOff = null;
            }

            // The start delay used to default to 20 seconds. Settings still on that are moved to the new default once;
            // a delay the user picked themselves (anything but 20) is kept, and so is 20 if it is chosen again later.
            if (!Store.StartDelayUpdated)
            {
                const int OldDefault = 20;

                if (Store.Default.ApplyDelaySeconds == OldDefault) Store.Default.ApplyDelaySeconds = new PerformanceSettings().ApplyDelaySeconds;

                foreach (AccountPerformance Entry in Store.Accounts.Values)
                    if (Entry?.Custom != null && Entry.Custom.ApplyDelaySeconds == OldDefault) Entry.Custom.ApplyDelaySeconds = new PerformanceSettings().ApplyDelaySeconds;

                Store.StartDelayUpdated = true;

                if (File.Exists(FilePath)) Store.Save();
            }

            // Settings saved before the FastFlag, full speed and GPU levels options existed load with the flags on at the
            // lowest texture quality and no boosts. That suits limited accounts, but an account's own settings that boost it
            // (no efficiency mode or CPU cap, priority Normal or above) belong to an account someone plays on, so it gets
            // what the Main preset has: medium textures, full speed and high GPU priority.
            if (!Store.FastFlagsAdded)
            {
                foreach (AccountPerformance Entry in Store.Accounts.Values)
                    if (Entry?.Custom != null && IsBoosted(Entry.Custom))
                    {
                        Entry.Custom.TextureQuality = PerformancePresets.MainTextureQuality;
                        Entry.Custom.FullSpeed = true;
                        Entry.Custom.GpuPriority = PerformancePresets.MainGpuPriority;
                    }

                Store.FastFlagsAdded = true;

                if (File.Exists(FilePath)) Store.Save();
            }

            // Pausing lighting was on by default, so a saved "on" is hardly ever a choice, and it can turn dark areas black.
            // It is turned off once; turned on again later, it stays on.
            if (!Store.PausedLightingRemoved)
            {
                Store.Default.PauseLightingUpdates = false;

                foreach (AccountPerformance Entry in Store.Accounts.Values)
                    if (Entry?.Custom != null) Entry.Custom.PauseLightingUpdates = false;

                Store.PausedLightingRemoved = true;

                if (File.Exists(FilePath)) Store.Save();
            }

            return Store;
        }

        private static bool IsBoosted(PerformanceSettings Settings) =>
            !Settings.EfficiencyMode && !Settings.CpuCapEnabled
            && Settings.Priority is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High;

        public void Save()
        {
            lock (FileLock)
            {
                try
                {
                    string Json;

                    lock (this) Json = JsonConvert.SerializeObject(this, Formatting.Indented);

                    string Temp = FilePath + ".tmp";

                    File.WriteAllText(Temp, Json);
                    File.Move(Temp, FilePath, true);
                    SaveProblems.Saved("the performance settings");
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Failed to save PerformanceSettings.json: {x.Message}");
                    SaveProblems.Failed("the performance settings", x.Message, Save);
                }
            }
        }

        public bool AnyEnabled
        {
            get
            {
                lock (this)
                    return MainUserID != null || Accounts.Values.Any(Entry => Entry != null && (Entry.Preset != null ? Entry.Preset != PerformancePreset.Off : Entry.Enabled));
            }
        }

        /// <summary>True while any account has a live FPS limit, so running instances are looked at even with Performance Mode off.</summary>
        public bool AnyLiveFps { get { lock (this) return Accounts.Values.Any(Entry => Entry?.LiveFps != null); } }

        /// <summary>The account's live FPS limit, or null for none.</summary>
        public int? GetLiveFps(long UserID, out bool WhileFocused)
        {
            lock (this)
            {
                Accounts.TryGetValue(UserID, out AccountPerformance Entry);
                WhileFocused = Entry?.LiveFpsWhileFocused == true;

                return Entry?.LiveFps;
            }
        }

        /// <summary>Pass null to take the limit off.</summary>
        public void SetLiveFps(long UserID, int? Fps, bool WhileFocused)
        {
            lock (this)
            {
                AccountPerformance Entry = EntryFor(UserID);

                Entry.LiveFps = Fps == null ? null : Math.Clamp(Fps.Value, FrameThrottle.MinFps, FrameThrottle.MaxFps);
                Entry.LiveFpsWhileFocused = Fps != null && WhileFocused;

                Tidy(UserID);
            }
        }

        public bool IsEnabled(long UserID) => GetPreset(UserID) != PerformancePreset.Off;

        public bool HasCustom(long UserID) { lock (this) return Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry?.Custom != null; }

        public bool IsMain(long UserID) { lock (this) return MainUserID == UserID; }

        /// <summary>True while the account has no preset of its own and follows the main-account rule (or the tick box) instead.</summary>
        public bool IsAutomatic(long UserID) { lock (this) return !Accounts.TryGetValue(UserID, out AccountPerformance Entry) || Entry?.Preset == null; }

        /// <summary>The preset the account uses right now, whether it was chosen by hand or follows from the main account.</summary>
        public PerformancePreset GetPreset(long UserID)
        {
            lock (this)
            {
                Accounts.TryGetValue(UserID, out AccountPerformance Entry);

                if (Entry?.Preset != null) return Entry.Preset.Value;
                if (MainUserID == UserID) return PerformancePreset.Main;
                if (MainUserID != null) return PerformancePreset.Background;
                if (Entry == null || !Entry.Enabled) return PerformancePreset.Off;

                return Entry.Custom != null ? PerformancePreset.Custom : PerformancePreset.Default;
            }
        }

        /// <summary>The preset the account uses now or, while it is off, the one ticking it would give it.</summary>
        public PerformancePreset GetPresetWhenOn(long UserID)
        {
            lock (this)
            {
                PerformancePreset Now = GetPreset(UserID);

                if (Now != PerformancePreset.Off) return Now;

                Accounts.TryGetValue(UserID, out AccountPerformance Entry);

                if (Entry?.BeforeOff != null) return Entry.BeforeOff.Value;
                if (MainUserID == UserID) return PerformancePreset.Main;
                if (MainUserID != null) return PerformancePreset.Background;

                return Entry?.Custom != null ? PerformancePreset.Custom : PerformancePreset.Default;
            }
        }

        /// <summary>The settings behind <see cref="GetPresetWhenOn"/>. Never null.</summary>
        public PerformanceSettings GetSettingsWhenOn(long UserID) { lock (this) return SettingsOf(UserID, GetPresetWhenOn(UserID), true); }

        /// <summary>The values to start from when editing an account by hand: its own, or else the ones it is using now (or would, once on).</summary>
        public PerformanceSettings GetSettings(long UserID)
        {
            lock (this)
            {
                if (Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry?.Custom != null) return Entry.Custom;

                return GetSettingsWhenOn(UserID);
            }
        }

        /// <summary>The settings to apply right now, or null when Performance Mode is off for the account.</summary>
        /// <param name="ReserveCores">False lets the Main preset use every core, for while no background account is running.</param>
        public PerformanceSettings GetEffective(long UserID, bool ReserveCores = true)
        {
            lock (this) return SettingsOf(UserID, GetPreset(UserID), ReserveCores);
        }

        private PerformanceSettings SettingsOf(long UserID, PerformancePreset Preset, bool ReserveCores)
        {
            switch (Preset)
            {
                case PerformancePreset.Off: return null;
                case PerformancePreset.Default: return Default;
                case PerformancePreset.Custom: return Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry?.Custom != null ? Entry.Custom : Default;
                default: return PerformancePresets.Build(Preset, MainCoreShare, ReserveCores);
            }
        }

        private AccountPerformance EntryFor(long UserID)
        {
            if (!Accounts.TryGetValue(UserID, out AccountPerformance Entry) || Entry == null)
                Accounts[UserID] = Entry = new AccountPerformance();

            return Entry;
        }

        private void Tidy(long UserID)
        {
            if (Accounts.TryGetValue(UserID, out AccountPerformance Entry) && (Entry == null || (!Entry.Enabled && Entry.Custom == null && Entry.Preset == null && Entry.BeforeOff == null && Entry.LiveFps == null)))
                Accounts.Remove(UserID);
        }

        /// <summary>The tick box: off removes all the account's limits, on gives it back the preset it had (or its automatic one, or the default settings).</summary>
        public void SetEnabled(long UserID, bool Enabled)
        {
            lock (this)
            {
                AccountPerformance Entry = EntryFor(UserID);

                if (Enabled)
                {
                    if (GetPreset(UserID) == PerformancePreset.Off && (Entry.Preset = Entry.BeforeOff) != null) Entry.Enabled = true; // so "back to automatic" later doesn't turn it off

                    Entry.BeforeOff = null;

                    if (GetPreset(UserID) == PerformancePreset.Off) Entry.Enabled = true;
                }
                else
                {
                    if (GetPreset(UserID) != PerformancePreset.Off) Entry.BeforeOff = Entry.Preset; // unticked twice, it is still known

                    Entry.Enabled = false;
                    Entry.Preset = null;

                    if (GetPreset(UserID) != PerformancePreset.Off) Entry.Preset = PerformancePreset.Off; // a main account would otherwise put it straight back on Background
                }

                Tidy(UserID);
            }
        }

        /// <summary>Pass null to go back to automatic. Choosing Custom for an account with no values of its own starts it from the default settings.</summary>
        public void SetPreset(long UserID, PerformancePreset? Preset)
        {
            lock (this)
            {
                AccountPerformance Entry = EntryFor(UserID);

                Entry.Preset = Preset;
                Entry.BeforeOff = null;

                if (Preset == PerformancePreset.Custom && Entry.Custom == null) Entry.Custom = Default.Clone();
                if (Preset == PerformancePreset.Default) Entry.Enabled = true;

                Tidy(UserID);
            }
        }

        /// <summary>
        /// Only one account is the main one, so marking a new one takes the mark off the last. Other accounts that were
        /// put on the Main preset by hand go back to automatic too, so only one account keeps the main cores to itself.
        /// </summary>
        public void SetMain(long UserID, bool Main)
        {
            lock (this)
            {
                if (Main)
                {
                    MainUserID = UserID;

                    if (Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry != null) Entry.Preset = Entry.BeforeOff = null; // so it takes the Main preset

                    // Nor may ticking an account that is off bring a second one back to Main
                    foreach (KeyValuePair<long, AccountPerformance> Other in Accounts.Where(Each => Each.Value?.BeforeOff == PerformancePreset.Main).ToList())
                    {
                        Other.Value.BeforeOff = null;
                        Tidy(Other.Key);
                    }

                    foreach (KeyValuePair<long, AccountPerformance> Other in Accounts.Where(Each => Each.Key != UserID && Each.Value?.Preset == PerformancePreset.Main).ToList())
                    {
                        Other.Value.Preset = null;
                        Tidy(Other.Key);
                    }

                    Tidy(UserID);
                }
                else if (MainUserID == UserID)
                    MainUserID = null;
            }
        }

        /// <summary>Pass null to drop the account's own values.</summary>
        public void SetCustom(long UserID, PerformanceSettings Custom)
        {
            lock (this)
            {
                AccountPerformance Entry = EntryFor(UserID);

                Entry.Custom = Custom;

                if (Custom == null && Entry.Preset == PerformancePreset.Custom) Entry.Preset = null;
                if (Custom == null && Entry.BeforeOff == PerformancePreset.Custom) Entry.BeforeOff = null;

                Tidy(UserID);
            }
        }
    }
}
