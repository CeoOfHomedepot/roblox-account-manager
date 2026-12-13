using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Roblox keeps its graphics quality and frame-rate cap in one file that every instance shares,
    /// but each instance only reads it while starting. Writing the file right before a launch
    /// therefore gives that one instance its own values.
    /// </summary>
    internal static class RobloxGraphicsSettings
    {
        private const int LowestQuality = 1;
        private const int MaxRemembered = 8;

        private static readonly Regex FramerateCap = new Regex(@"(<int name=""FramerateCap"">)(-?\d+)(</int>)", RegexOptions.Compiled);
        private static readonly Regex GraphicsQualityLevel = new Regex(@"(<int name=""GraphicsQualityLevel"">)(-?\d+)(</int>)", RegexOptions.Compiled);
        private static readonly Regex SavedQualityLevel = new Regex(@"(<token name=""SavedQualityLevel"">)(-?\d+)(</token>)", RegexOptions.Compiled);

        private static readonly object FileLock = new object();

        public static string FindSettingsFile()
        {
            string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");

            if (!Directory.Exists(Folder)) return null;

            return Directory.GetFiles(Folder, "GlobalBasicSettings_*.xml")
                .Where(Name => !Path.GetFileName(Name).Contains("Studio", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        public static SavedGraphics Read(string Xml) => new SavedGraphics
        {
            FramerateCap = ReadValue(FramerateCap, Xml),
            GraphicsQualityLevel = ReadValue(GraphicsQualityLevel, Xml),
            SavedQualityLevel = ReadValue(SavedQualityLevel, Xml)
        };

        public static string Write(string Xml, SavedGraphics Values)
        {
            Xml = WriteValue(FramerateCap, Xml, Values.FramerateCap);
            Xml = WriteValue(GraphicsQualityLevel, Xml, Values.GraphicsQualityLevel);
            Xml = WriteValue(SavedQualityLevel, Xml, Values.SavedQualityLevel);

            return Xml;
        }

        /// <summary>
        /// Works out what the file should hold for the next launch.
        /// <paramref name="Settings"/> is null for an account that is not in Performance Mode.
        /// Returns null when the file should be left alone.
        /// </summary>
        public static SavedGraphics Plan(SavedGraphics Current, PerformanceSettings Settings, PerformanceStore Store)
        {
            bool WantLow = Settings != null && Settings.LowGraphicsOnLaunch;
            bool WantFps = Settings != null && Settings.FpsCapOnLaunch;

            // Instances write this file again when they close, so values we wrote earlier can come back later.
            // Anything that matches none of them is the player's own choice: remember it.
            bool LooksOurs = Store.WrittenGraphics.Any(Written => Current.SameAs(Written));

            if (!LooksOurs || Store.NormalGraphics == null)
                Store.NormalGraphics = Current;

            SavedGraphics Normal = Store.NormalGraphics;

            if (!WantLow && !WantFps)
                return LooksOurs ? Normal : null;

            SavedGraphics Target = new SavedGraphics
            {
                FramerateCap = WantFps && Normal.FramerateCap != null ? Settings.FpsCap : Normal.FramerateCap,
                GraphicsQualityLevel = Normal.GraphicsQualityLevel, // not the in-game slider (it stays put when the slider moves), so it is left alone
                SavedQualityLevel = WantLow && Normal.SavedQualityLevel != null ? LowestQuality : Normal.SavedQualityLevel
            };

            if (!Target.SameAs(Normal) && !Store.WrittenGraphics.Any(Written => Target.SameAs(Written)))
            {
                Store.WrittenGraphics.Add(Target);

                if (Store.WrittenGraphics.Count > MaxRemembered) Store.WrittenGraphics.RemoveAt(0);
            }

            return Target;
        }

        /// <summary>Call right before an account launches Roblox.</summary>
        public static void PrepareForLaunch(PerformanceSettings Settings, PerformanceStore Store)
        {
            lock (FileLock)
            {
                try
                {
                    bool Wanted = Settings != null && (Settings.LowGraphicsOnLaunch || Settings.FpsCapOnLaunch);

                    if (!Wanted && Store.WrittenGraphics.Count == 0) return; // feature never used: never touch the file

                    string FilePath = FindSettingsFile();

                    if (FilePath == null) return;

                    string Xml = File.ReadAllText(FilePath);
                    SavedGraphics Current = Read(Xml);
                    SavedGraphics Target;

                    lock (Store) Target = Plan(Current, Settings, Store);

                    if (Target != null && !Target.SameAs(Current))
                        File.WriteAllText(FilePath, Write(Xml, Target));

                    Store.Save();
                }
                catch (Exception x) { Program.Logger.Error($"Could not update Roblox's graphics settings before launch: {x.Message}"); }
            }
        }

        private static int? ReadValue(Regex Pattern, string Xml)
        {
            Match Found = Pattern.Match(Xml);

            return Found.Success && int.TryParse(Found.Groups[2].Value, out int Value) ? Value : (int?)null;
        }

        private static string WriteValue(Regex Pattern, string Xml, int? Value) =>
            Value == null ? Xml : Pattern.Replace(Xml, Found => Found.Groups[1].Value + Value.Value + Found.Groups[3].Value, 1);
    }
}
