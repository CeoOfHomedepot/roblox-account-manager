using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Roblox keeps its graphics quality and frame rate cap in one file that every instance shares. As measured on a real client
    /// (0.751, December 2026): it reads the file once, while starting and before its window is there. The values it started
    /// with it writes back, just before its window shows and again when it closes.
    ///
    /// So writing the file right before a launch gives that one instance its own values. Afterwards the player's own are put
    /// back, and again each time an instance has written its values over them, or a Roblox opened from the website would start with
    /// the frame rate of a background account.
    /// </summary>
    public static class RobloxGraphicsSettings
    {
        private const int LowestQuality = 1;
        private const int MaxRemembered = 32;

        private static readonly Regex FramerateCap = new Regex(@"(<int name=""FramerateCap"">)(-?\d+)(</int>)", RegexOptions.Compiled);
        private static readonly Regex GraphicsQualityLevel = new Regex(@"(<int name=""GraphicsQualityLevel"">)(-?\d+)(</int>)", RegexOptions.Compiled);
        private static readonly Regex SavedQualityLevel = new Regex(@"(<token name=""SavedQualityLevel"">)(-?\d+)(</token>)", RegexOptions.Compiled);

        private static readonly object FileLock = new object();

        /// <summary>The file as it was left the last time, and for which cap and quality, so an untouched one is not read again. Under FileLock.</summary>
        private static (string Path, DateTime Written, int? Cap, bool Low) Settled;
        private static bool Refused; // Settled is a file that can't be written

        /// <summary>A Roblox that started up to this long after a launch may be that launch's. The longest one is waited for, see PerformanceManager.</summary>
        public const int MaxStartSeconds = 120;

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

        private static int? CapOf(PerformanceSettings Settings) => Settings != null && Settings.FpsCapOnLaunch ? Settings.FpsCap : null;

        private static bool LowOf(PerformanceSettings Settings) => Settings != null && Settings.LowGraphicsOnLaunch;

        /// <summary>
        /// Works out what the file should hold, and keeps the player's own values in the store.
        /// <paramref name="Settings"/> is null for an account that is not in Performance Mode, and to put the player's own back.
        /// </summary>
        public static SavedGraphics Plan(SavedGraphics Current, PerformanceSettings Settings, PerformanceStore Store, bool Launching)
        {
            // From 4.1 to 4.4.3 the cap in this file was left to the player, so the caps on record from then are the player's, not the app's
            if (Store.FpsCapLeftToFlag)
            {
                Store.WrittenGraphics = Store.WrittenGraphics.Any(Written => Written.SavedQualityLevel == LowestQuality)
                    ? new List<SavedGraphics> { new SavedGraphics { SavedQualityLevel = LowestQuality } } : new List<SavedGraphics>();
                Store.FpsCapLeftToFlag = false;
            }

            // Instances write what they started with back into the file, so what the app wrote for one can return later. Anything
            // else is the player's own choice: remember it. The cap and the quality are looked at apart, as the player can change one
            // of them in a game that was started with both. GraphicsQualityLevel says nothing: Roblox changes it by itself.
            // The player choosing the very value an instance was started with can't be told from that instance's own while it is open.
            SavedGraphics Before = Store.NormalGraphics ?? Current;
            bool OurCap = Before.FramerateCap != null && Current.FramerateCap != Before.FramerateCap
                && Store.WrittenGraphics.Any(Written => Written.FramerateCap != null && Written.FramerateCap == Current.FramerateCap);
            bool OurQuality = Before.SavedQualityLevel != null && Current.SavedQualityLevel != Before.SavedQualityLevel && Current.SavedQualityLevel == LowestQuality
                && Store.WrittenGraphics.Any(Written => Written.SavedQualityLevel == LowestQuality);

            SavedGraphics Normal = Store.NormalGraphics = new SavedGraphics
            {
                FramerateCap = OurCap ? Before.FramerateCap : Current.FramerateCap,
                GraphicsQualityLevel = OurQuality ? Before.GraphicsQualityLevel : Current.GraphicsQualityLevel,
                SavedQualityLevel = OurQuality ? Before.SavedQualityLevel : Current.SavedQualityLevel
            };

            // A value the file does not have can't be set in it
            SavedGraphics Ours = new SavedGraphics
            {
                FramerateCap = Normal.FramerateCap != null ? CapOf(Settings) : null,
                SavedQualityLevel = Normal.SavedQualityLevel != null && LowOf(Settings) ? LowestQuality : null
            };

            // On record even when it is the same as the player's: that can change while the instance is open
            if (Ours.FramerateCap != null || Ours.SavedQualityLevel != null)
            {
                SavedGraphics Known = Store.WrittenGraphics.Find(Ours.SameAs);

                if (Known == null) Store.WrittenGraphics.Add(Known = Ours);
                if (Known == Ours || (Launching && Known.At != null)) (Known.At ??= new List<DateTime>()).Add(DateTime.UtcNow);
                if (Store.WrittenGraphics.Count > MaxRemembered) Store.WrittenGraphics.RemoveAt(0);
            }

            return new SavedGraphics
            {
                FramerateCap = Ours.FramerateCap ?? Normal.FramerateCap,
                GraphicsQualityLevel = Normal.GraphicsQualityLevel, // not the in-game slider (it stays put when the slider moves), so it is left alone
                SavedQualityLevel = Ours.SavedQualityLevel ?? Normal.SavedQualityLevel
            };
        }

        /// <summary>Call right before an account launches Roblox.</summary>
        public static void PrepareForLaunch(PerformanceSettings Settings, PerformanceStore Store) => Keep(Settings, Store, true);

        /// <summary>
        /// Makes the file hold what the next Roblox to start should read, if an instance has written its own values over that: the
        /// settings of the account being launched, or with null the player's own. Cheap while the file is untouched.
        /// </summary>
        public static void Keep(PerformanceSettings Settings, PerformanceStore Store) => Keep(Settings, Store, false);

        private static void Keep(PerformanceSettings Settings, PerformanceStore Store, bool Launching)
        {
            try
            {
                if (CapOf(Settings) == null && !LowOf(Settings) && Store.WrittenGraphics.Count == 0) // nothing of the app's can be in it: never touch the file
                {
                    if (Launching && FindSettingsFile() is string Own && ReadWhole(Own) is string Xml) lock (Store) Store.NormalGraphics = Read(Xml); // the live FPS limit counts from the player's cap

                    return;
                }

                if (FindSettingsFile() is string FilePath) Keep(FilePath, Settings, Store, Launching, OpenSince);
                else if (Launching) Program.Logger.Warn("Roblox has no settings file yet, so this launch gets no FPS cap or graphics level of its own");
            }
            catch (IOException) when (!Launching) { } // Roblox is writing it: it is looked at again in a moment
            catch (Exception x) { Program.Logger.Error($"Could not update Roblox's graphics settings: {x.Message}"); }
        }

        /// <summary>When each open Roblox started (UTC); null for one that does not say.</summary>
        private static List<DateTime?> OpenSince() => RobloxClients.OpenShared().Select(Each =>
        {
            try { return Each.StartTime.ToUniversalTime(); }
            catch (Exception) { return (DateTime?)null; }
        }).ToList();

        /// <summary>The same for one file. OpenSince: when each Roblox that could still write to it started.</summary>
        public static void Keep(string FilePath, PerformanceSettings Settings, PerformanceStore Store, bool Launching, Func<List<DateTime?>> OpenSince)
        {
            lock (FileLock)
                for (int Try = 1; ; Try++)
                    try { KeepOnce(FilePath, Settings, Store, Launching, OpenSince); return; }
                    catch (IOException) // in use
                    {
                        Settled = default;

                        if (!Launching || Try == 20) throw;

                        Thread.Sleep(50);
                    }
        }

        private static void KeepOnce(string FilePath, PerformanceSettings Settings, PerformanceStore Store, bool Launching, Func<List<DateTime?>> OpenSince)
        {
            DateTime Written = File.GetLastWriteTimeUtc(FilePath);
            (string, DateTime, int?, bool) Asked = (FilePath, Written, CapOf(Settings), LowOf(Settings));
            List<DateTime?> Open = null;
            bool Forget = false;

            // Once every Roblox that was started with a value has closed, nothing can write it any more: from then on it is the player's own
            // choice. Who is open is asked before the file is read, so what one wrote as it closed is still known for what it is.
            bool Unused(SavedGraphics Each) => !IsOf(Each, Settings) && (Each.At == null ? Open.Count == 0 : Each.At.Count == 0);

            if ((Launching || Settings == null) && Store.WrittenGraphics.Count > 0)
            {
                Open = OpenSince();

                lock (Store)
                {
                    foreach (SavedGraphics Each in Store.WrittenGraphics)
                        if (!IsOf(Each, Settings)) Each.At?.RemoveAll(At => !Open.Any(Start => MayBeOf(Start, At)));

                    Forget = Store.WrittenGraphics.Any(Unused);
                }
            }

            if (!Launching && Asked == Settled && (!Forget || Refused)) return;

            string Xml = ReadWhole(FilePath) ?? throw new IOException("Roblox is still writing it");
            SavedGraphics Current = Read(Xml), Target;

            lock (Store) Target = Plan(Current, Settings, Store, Launching);

            if (Launching && CapOf(Settings) != null && Target.FramerateCap == null) Program.Logger.Warn("Roblox's settings file has no FPS cap in it, so this launch gets none");

            Store.Save(); // before the file is written: were the app to stop in between, its value would be taken for the player's
            Settled = Asked; // also when it can't be written, or that would be tried and logged over and over
            Refused = true;

            // GraphicsQualityLevel alone is no reason to write: Roblox picks another one by itself, and may be reading the file for the next launch
            if (Target.FramerateCap != Current.FramerateCap || Target.SavedQualityLevel != Current.SavedQualityLevel)
            {
                Replace(FilePath, Write(Xml, Target), Written);
                Settled.Written = File.GetLastWriteTimeUtc(FilePath);
            }

            Refused = false;

            if (!Forget) return;

            lock (Store) Store.WrittenGraphics.RemoveAll(Unused);

            Store.Save();
        }

        /// <summary>The file's text, or null while Roblox is still writing it: half a file would pass for a player without a cap.</summary>
        private static string ReadWhole(string FilePath)
        {
            string Xml = File.ReadAllText(FilePath);

            return Xml.TrimEnd().EndsWith("</roblox>", StringComparison.Ordinal) ? Xml : null;
        }

        /// <summary>Puts a new file in place in one step, so that a Roblox that starts just then never reads half of one.</summary>
        private static void Replace(string FilePath, string Xml, DateTime ReadAt)
        {
            if (File.GetAttributes(FilePath).HasFlag(FileAttributes.ReadOnly)) throw new UnauthorizedAccessException("the file is read-only");

            string Part = FilePath + ".tmp";

            try
            {
                File.WriteAllText(Part, Xml);

                if (File.GetLastWriteTimeUtc(FilePath) != ReadAt) throw new IOException("Roblox wrote it meanwhile");

                try { File.Move(Part, FilePath, true); }
                catch (UnauthorizedAccessException x) { throw new IOException(x.Message, x); } // what Windows says when somebody is reading it
            }
            catch { try { File.Delete(Part); } catch { } throw; }
        }

        /// <summary>Whether a Roblox that started then can be the one of a launch.</summary>
        private static bool MayBeOf(DateTime? Start, DateTime Launch) => Start == null || (Start >= Launch.AddSeconds(-2) && Start <= Launch.AddSeconds(MaxStartSeconds));

        /// <summary>Whether a launch with these settings writes these values.</summary>
        private static bool IsOf(SavedGraphics Written, PerformanceSettings Settings) =>
            (Written.FramerateCap ?? CapOf(Settings)) == CapOf(Settings) && (Written.SavedQualityLevel == null || LowOf(Settings)) && (CapOf(Settings) != null || LowOf(Settings));

        private static int? ReadValue(Regex Pattern, string Xml)
        {
            Match Found = Pattern.Match(Xml);

            return Found.Success && int.TryParse(Found.Groups[2].Value, out int Value) ? Value : (int?)null;
        }

        private static string WriteValue(Regex Pattern, string Xml, int? Value) =>
            Value == null ? Xml : Pattern.Replace(Xml, Found => Found.Groups[1].Value + Value.Value + Found.Groups[3].Value, 1);
    }
}
