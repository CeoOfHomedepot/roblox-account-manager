using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The ready-made profiles an account can use. <see cref="Off"/> and <see cref="Default"/> are the two states
    /// Performance Mode had before presets: no limits, and the shared "Default settings" profile.
    /// </summary>
    public enum PerformancePreset
    {
        Off,
        Default,
        Main,
        Balanced,
        Background,
        Custom
    }

    /// <summary>
    /// Builds the settings behind each preset and splits the CPU's cores between the main account and the rest.
    /// </summary>
    public static class PerformancePresets
    {
        public const int MainFps = 240, BalancedFps = 60, BackgroundFps = 10;
        public const int DefaultMainShare = 75;
        /// <summary>Texture quality (0 lowest to 3 high) for the account being played, for a middle-of-the-road account, and for background accounts.</summary>
        public const int MainTextureQuality = 2, BalancedTextureQuality = 1, BackgroundTextureQuality = 0;
        /// <summary>High, not the realtime level above it, which could hold up Windows' own drawing of the desktop.</summary>
        public const GpuPriorityLevel MainGpuPriority = GpuPriorityLevel.High;

        /// <summary>Windows hands out affinity as one 64-bit mask, so cores past the 64th are left to Windows.</summary>
        public static int CoreCount => Math.Min(Environment.ProcessorCount, 64);

        public static ulong AllCores => CoreCount >= 64 ? ulong.MaxValue : (1UL << CoreCount) - 1;

        /// <summary>How many cores the main account keeps for itself at the given share. The rest go to background accounts.</summary>
        public static int MainCoreCount(int SharePercent)
        {
            int Cores = CoreCount;

            if (Cores < 2) return Cores;

            int Main = (int)Math.Round(Cores * Math.Max(1, Math.Min(99, SharePercent)) / 100.0);

            // Hyper-threaded cores come in neighbouring pairs; an even split keeps both halves of a core on the same side.
            if (Cores >= 4 && Cores % 2 == 0 && Main % 2 == 1) Main++;

            return Math.Max(1, Math.Min(Cores - 1, Main));
        }

        /// <summary>The main account takes the first cores (the fast ones on a CPU that mixes fast and slow cores).</summary>
        public static ulong MainMask(int SharePercent)
        {
            int Main = MainCoreCount(SharePercent);

            return Main >= 64 ? ulong.MaxValue : (1UL << Main) - 1;
        }

        /// <summary>The cores background accounts share. On a single-core machine that is the only core there is.</summary>
        public static ulong BackgroundMask(int SharePercent)
        {
            ulong Rest = AllCores & ~MainMask(SharePercent);

            return Rest == 0 ? AllCores : Rest;
        }

        public static int Count(ulong Mask)
        {
            int Total = 0;

            for (Mask &= AllCores; Mask != 0; Mask &= Mask - 1) Total++;

            return Total;
        }

        /// <summary>
        /// The settings for one of the three fixed presets.
        /// </summary>
        /// <param name="ReserveCores">For the main preset: keep off the background cores. False while no background account is running, so the main account can use the whole CPU.</param>
        public static PerformanceSettings Build(PerformancePreset Preset, int SharePercent, bool ReserveCores)
        {
            // Everything starts switched off; each preset turns on only what it needs.
            PerformanceSettings Built = new PerformanceSettings
            {
                Priority = ProcessPriorityClass.Normal,
                ApplyDelaySeconds = 0,
                PauseWhileFocused = false,
                LimitCores = false,
                CoreMask = AllCores,
                CpuCapEnabled = false,
                EfficiencyMode = false,
                FullSpeed = false,
                LowMemoryPriority = false,
                LowIoPriority = false,
                GpuPriority = GpuPriorityLevel.Normal,
                TrimRam = false,
                FpsCapOnLaunch = true,
                FpsCap = BalancedFps,
                // Every preset uses the allowlisted FastFlags; only how far textures drop differs.
                DisableAntiAliasing = true,
                LowerTextureQuality = true,
                TextureQuality = BalancedTextureQuality,
                RemoveGrass = true,
                PauseLightingUpdates = false, // dark areas can turn black with it, so it is only ever the player's own choice
                GraphicsApi = RobloxGraphicsApi.Automatic // helps on some PCs and crashes on others, so never forced
            };

            if (Preset == PerformancePreset.Main)
            {
                Built.Priority = ProcessPriorityClass.High; // never RealTime: that can starve Windows itself
                Built.FpsCap = MainFps;
                Built.TextureQuality = MainTextureQuality;
                Built.FullSpeed = true; // never moved to efficiency cores or slowed down to save power
                Built.GpuPriority = MainGpuPriority;

                if (ReserveCores && CoreCount >= 2)
                {
                    Built.LimitCores = true;
                    Built.CoreMask = MainMask(SharePercent);
                }
            }
            else if (Preset == PerformancePreset.Background)
            {
                Built.Priority = ProcessPriorityClass.Idle;
                Built.ApplyDelaySeconds = 1; // a moment for the client to start at full speed first
                Built.PauseWhileFocused = true; // so the account is still usable when its window is clicked
                Built.EfficiencyMode = true;
                Built.LowMemoryPriority = true;
                Built.LowIoPriority = true;
                Built.GpuPriority = GpuPriorityLevel.Low;
                Built.TrimRam = true;
                Built.TrimIntervalSeconds = 45;
                Built.MinimizeWindow = true;
                Built.WindowSize = PerformanceWindowSize.Smallest; // also the size it opens at when restored
                Built.Mute = true;
                Built.LowGraphicsOnLaunch = true;
                Built.FpsCap = BackgroundFps;
                Built.TextureQuality = BackgroundTextureQuality;

                if (CoreCount >= 2)
                {
                    Built.LimitCores = true;
                    Built.CoreMask = BackgroundMask(SharePercent);
                }
            }

            return Built;
        }

        public static string Name(PerformancePreset Preset) => Preset switch
        {
            PerformancePreset.Off => "Off",
            PerformancePreset.Default => "Default",
            PerformancePreset.Main => "Main",
            PerformancePreset.Balanced => "Balanced",
            PerformancePreset.Background => "Background",
            _ => "Custom"
        };

        public static string PriorityName(ProcessPriorityClass Priority) => Priority switch
        {
            ProcessPriorityClass.Idle => "Low",
            ProcessPriorityClass.BelowNormal => "Below normal",
            ProcessPriorityClass.AboveNormal => "Above normal",
            ProcessPriorityClass.High => "High",
            _ => "Normal"
        };

        /// <summary>One line that says what the settings do, such as "6 cores · High · 240 FPS".</summary>
        public static string Describe(PerformanceSettings Settings)
        {
            if (Settings == null) return "no limits";

            int Cores = Settings.LimitCores ? Count(Settings.CoreMask) : CoreCount;

            List<string> Parts = new List<string>
            {
                Cores >= CoreCount ? "All cores" : $"{Cores} core{(Cores == 1 ? "" : "s")}",
                PriorityName(Settings.Priority)
            };

            if (Settings.EfficiencyMode) Parts.Add("Efficiency mode");
            if (Settings.FullSpeed) Parts.Add("Full speed");
            if (Settings.GpuPriority > GpuPriorityLevel.Normal) Parts.Add($"GPU {GpuPriorityName(Settings.GpuPriority).ToLower()}");
            if (Settings.FpsCapOnLaunch) Parts.Add($"{Settings.FpsCap} FPS");
            if (Settings.LowGraphicsOnLaunch) Parts.Add("lowest graphics");
            if (Settings.Mute) Parts.Add("muted");

            return string.Join(" · ", Parts);
        }

        public static string WindowSizeName(PerformanceSettings Settings) => Settings.WindowSize switch
        {
            PerformanceWindowSize.Full => "full size",
            PerformanceWindowSize.Medium => "medium",
            PerformanceWindowSize.Smallest => "smallest",
            PerformanceWindowSize.Custom => $"{Settings.WindowWidth}×{Settings.WindowHeight}",
            _ => null
        };

        public static string GpuPriorityName(GpuPriorityLevel Priority) => Priority switch
        {
            GpuPriorityLevel.Low => "Low",
            GpuPriorityLevel.AboveNormal => "Above normal",
            GpuPriorityLevel.High => "High",
            _ => "Normal"
        };

        public static string TextureQualityName(int Quality) => Quality switch
        {
            0 => "lowest",
            1 => "low",
            2 => "medium",
            _ => "high"
        };

        public static string GraphicsApiName(RobloxGraphicsApi Api) => Api switch
        {
            RobloxGraphicsApi.Direct3D11 => "Direct3D 11",
            RobloxGraphicsApi.Vulkan => "Vulkan",
            RobloxGraphicsApi.OpenGL => "OpenGL",
            _ => "automatic"
        };

        /// <summary>The FastFlag options in one line, such as "no anti-aliasing, lowest textures, no grass".</summary>
        public static string DescribeFlags(PerformanceSettings Settings)
        {
            List<string> Parts = new List<string>();

            if (Settings.DisableAntiAliasing) Parts.Add("no anti-aliasing");
            if (Settings.LowerTextureQuality) Parts.Add($"{TextureQualityName(Settings.TextureQuality)} textures");
            if (Settings.RemoveGrass) Parts.Add("no grass");
            if (Settings.PauseLightingUpdates) Parts.Add("paused lighting updates");
            if (Settings.GraphicsApi != RobloxGraphicsApi.Automatic) Parts.Add(GraphicsApiName(Settings.GraphicsApi));

            return Parts.Count == 0 ? "none" : string.Join(", ", Parts);
        }

        public static string DescribeWindow(PerformanceSettings Settings)
        {
            string Size = WindowSizeName(Settings);

            // One rule: while a window layout is on (Settings), the layout decides every window's size and place, so the size here is not used.
            if (Size != null && WindowArranger.Enabled) Size = $"size set by the window layout in Settings, not {Size}";

            if (Settings.MinimizeWindow) return Size == null ? "minimized" : $"minimized ({Size} when restored)";

            return Size ?? "unchanged";
        }

        /// <summary>Every setting on its own line, for tooltips and the Accounts page's sidebar.</summary>
        public static List<string> Details(PerformanceSettings Settings)
        {
            if (Settings == null) return new List<string> { "No limits: Roblox runs the way Windows normally runs it." };

            int Cores = Settings.LimitCores ? Count(Settings.CoreMask) : CoreCount;

            List<string> Lines = new List<string>
            {
                $"CPU priority: {PriorityName(Settings.Priority)}",
                $"Cores: {(Cores >= CoreCount ? "all" : $"{Cores} of {CoreCount}")}",
                $"CPU cap: {(Settings.CpuCapEnabled && Settings.CpuCapPercent < 100 ? $"{Settings.CpuCapPercent}% of the PC" : "none")}",
                $"Windows power: {(Settings.EfficiencyMode ? "efficiency mode" : Settings.FullSpeed ? "full speed" : "Windows decides")}",
                $"GPU priority: {GpuPriorityName(Settings.GpuPriority).ToLower()}",
                $"Memory and disk priority: {(Settings.LowMemoryPriority || Settings.LowIoPriority ? "low" : "normal")}",
                $"FPS cap: {(Settings.FpsCapOnLaunch ? Settings.FpsCap.ToString() : "Roblox's own")} (applies at launch)",
                $"Graphics: {(Settings.LowGraphicsOnLaunch ? "lowest" : "unchanged")} (applies at launch)",
                $"FastFlags: {DescribeFlags(Settings)} (applies at launch)",
                $"Sound: {(Settings.Mute ? "muted" : "on")}",
                $"Window: {DescribeWindow(Settings)}"
            };

            if (Settings.TrimRam) Lines.Add($"Frees unused memory every {Settings.TrimIntervalSeconds}s");
            if (Settings.HardRamLimit) Lines.Add($"Memory limit: {Settings.HardRamLimitMB:N0} MB");
            if (Settings.RestartOnHighRam) Lines.Add($"Restarts above {Settings.RestartRamMB:N0} MB");
            if (Settings.PauseWhileFocused) Lines.Add("Limits lifted while its window is in use");
            if (Settings.ApplyDelaySeconds > 0) Lines.Add($"Limits start {Settings.ApplyDelaySeconds}s after launch");

            return Lines;
        }
    }
}
