using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    public enum PerformanceWindowMode
    {
        Unchanged,
        Minimize,
        Resize
    }

    /// <summary>
    /// One set of limits that Performance Mode puts on a Roblox instance.
    /// </summary>
    public class PerformanceSettings
    {
        public ProcessPriorityClass Priority = ProcessPriorityClass.Idle;

        /// <summary>Seconds to leave a freshly launched instance alone so it can load and join at full speed.</summary>
        public int ApplyDelaySeconds = 20;
        /// <summary>Lift the limits while the instance's window is the one being used.</summary>
        public bool PauseWhileFocused = true;

        public bool LimitCores;
        /// <summary>One bit per logical core (bit 0 = core 0).</summary>
        public ulong CoreMask;

        public bool CpuCapEnabled = true;
        /// <summary>Percent of the whole machine, not of one core.</summary>
        public int CpuCapPercent = DefaultCpuCap();

        public bool EfficiencyMode = true;
        public bool LowMemoryPriority = true;
        public bool LowIoPriority = true;
        public bool LowGpuPriority = true;

        public bool TrimRam = true;
        public int TrimIntervalSeconds = 45;

        public bool HardRamLimit;
        public int HardRamLimitMB = 3072;

        public bool RestartOnHighRam;
        public int RestartRamMB = 2500;

        public PerformanceWindowMode WindowMode = PerformanceWindowMode.Unchanged;
        public int WindowWidth = 320;
        public int WindowHeight = 240;

        public bool Mute;

        public bool LowGraphicsOnLaunch;
        public bool FpsCapOnLaunch;
        public int FpsCap = 15;

        /// <summary>About three quarters of one core, so an instance stays responsive on any CPU.</summary>
        public static int DefaultCpuCap() => Math.Max(5, Math.Min(100, (int)Math.Round(75.0 / Environment.ProcessorCount)));

        public PerformanceSettings Clone() => JsonConvert.DeserializeObject<PerformanceSettings>(JsonConvert.SerializeObject(this));

        /// <summary>Changes whenever any value changes, so a running instance knows to re-apply.</summary>
        public string Signature() => JsonConvert.SerializeObject(this);

        public void Sanitize()
        {
            if (!Enum.IsDefined(typeof(ProcessPriorityClass), Priority) || Priority == ProcessPriorityClass.RealTime) Priority = ProcessPriorityClass.Normal;
            if (!Enum.IsDefined(typeof(PerformanceWindowMode), WindowMode)) WindowMode = PerformanceWindowMode.Unchanged;

            ApplyDelaySeconds = Clamp(ApplyDelaySeconds, 0, 600);
            CpuCapPercent = Clamp(CpuCapPercent, 1, 100);
            TrimIntervalSeconds = Clamp(TrimIntervalSeconds, 5, 3600);
            HardRamLimitMB = Clamp(HardRamLimitMB, 512, 65536);
            RestartRamMB = Clamp(RestartRamMB, 300, 65536);
            WindowWidth = Clamp(WindowWidth, 160, 7680);
            WindowHeight = Clamp(WindowHeight, 120, 4320);
            FpsCap = Clamp(FpsCap, 1, 1000);
        }

        private static int Clamp(int Value, int Min, int Max) => Math.Max(Min, Math.Min(Max, Value));
    }

    public class AccountPerformance
    {
        public bool Enabled;
        /// <summary>Null means "use the default settings".</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public PerformanceSettings Custom;
    }

    /// <summary>
    /// The graphics values Roblox keeps in GlobalBasicSettings, as we last saw or wrote them.
    /// </summary>
    public class SavedGraphics
    {
        public int? FramerateCap;
        public int? GraphicsQualityLevel;
        public int? SavedQualityLevel;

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
        public bool CloseLeftoverCrashHandlers;
        /// <summary>Set once the mute option has been used, see PerformanceManager.UpdateMute.</summary>
        public bool MuteUsed;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public SavedGraphics NormalGraphics;
        /// <summary>Values we wrote for Performance Mode launches, so they are never mistaken for the player's own.</summary>
        public List<SavedGraphics> WrittenGraphics = new List<SavedGraphics>();

        private static readonly string FilePath = Path.Combine(Environment.CurrentDirectory, "PerformanceSettings.json");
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

            Store.Default.Sanitize();

            foreach (AccountPerformance Entry in Store.Accounts.Values)
                Entry?.Custom?.Sanitize();

            return Store;
        }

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
                }
                catch (Exception x) { Program.Logger.Error($"Failed to save PerformanceSettings.json: {x.Message}"); }
            }
        }

        public bool AnyEnabled { get { lock (this) return Accounts.Values.Any(Entry => Entry != null && Entry.Enabled); } }

        public bool IsEnabled(long UserID) { lock (this) return Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry != null && Entry.Enabled; }

        public bool HasCustom(long UserID) { lock (this) return Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry?.Custom != null; }

        /// <summary>The settings an account would use (its own, or the default), whether or not it is enabled.</summary>
        public PerformanceSettings GetSettings(long UserID)
        {
            lock (this)
                return Accounts.TryGetValue(UserID, out AccountPerformance Entry) && Entry?.Custom != null ? Entry.Custom : Default;
        }

        /// <summary>The settings to apply right now, or null when Performance Mode is off for the account.</summary>
        public PerformanceSettings GetEffective(long UserID)
        {
            lock (this)
            {
                if (!Accounts.TryGetValue(UserID, out AccountPerformance Entry) || Entry == null || !Entry.Enabled) return null;

                return Entry.Custom ?? Default;
            }
        }

        public void SetEnabled(long UserID, bool Enabled)
        {
            lock (this)
            {
                if (!Accounts.TryGetValue(UserID, out AccountPerformance Entry) || Entry == null)
                    Accounts[UserID] = Entry = new AccountPerformance();

                Entry.Enabled = Enabled;

                if (!Entry.Enabled && Entry.Custom == null) Accounts.Remove(UserID);
            }
        }

        /// <summary>Pass null to send the account back to the default settings.</summary>
        public void SetCustom(long UserID, PerformanceSettings Custom)
        {
            lock (this)
            {
                if (!Accounts.TryGetValue(UserID, out AccountPerformance Entry) || Entry == null)
                    Accounts[UserID] = Entry = new AccountPerformance();

                Entry.Custom = Custom;

                if (!Entry.Enabled && Entry.Custom == null) Accounts.Remove(UserID);
            }
        }
    }
}
