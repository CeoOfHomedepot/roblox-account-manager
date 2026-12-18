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
                LowMemoryPriority = false,
                LowIoPriority = false,
                LowGpuPriority = false,
                TrimRam = false,
                FpsCapOnLaunch = true,
                FpsCap = BalancedFps
            };

            if (Preset == PerformancePreset.Main)
            {
                Built.Priority = ProcessPriorityClass.High; // never RealTime: that can starve Windows itself
                Built.FpsCap = MainFps;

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
                Built.LowGpuPriority = true;
                Built.TrimRam = true;
                Built.TrimIntervalSeconds = 45;
                Built.MinimizeWindow = true;
                Built.WindowSize = PerformanceWindowSize.Smallest; // also the size it opens at when restored
                Built.Mute = true;
                Built.LowGraphicsOnLaunch = true;
                Built.FpsCap = BackgroundFps;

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

        public static string DescribeWindow(PerformanceSettings Settings)
        {
            string Size = WindowSizeName(Settings);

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
                $"Efficiency mode: {(Settings.EfficiencyMode ? "on" : "off")}",
                $"GPU priority: {(Settings.LowGpuPriority ? "low" : "normal")}",
                $"Memory and disk priority: {(Settings.LowMemoryPriority || Settings.LowIoPriority ? "low" : "normal")}",
                $"FPS cap: {(Settings.FpsCapOnLaunch ? Settings.FpsCap.ToString() : "Roblox's own")} (applies at launch)",
                $"Graphics: {(Settings.LowGraphicsOnLaunch ? "lowest" : "unchanged")} (applies at launch)",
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
