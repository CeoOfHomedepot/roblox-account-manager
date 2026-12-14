using RBX_Alt_Manager.Properties;
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Owns the Roblox Watcher's settings and its scan timer, so the watcher runs whether or not the Settings page has ever been opened.
    /// </summary>
    internal static class WatcherControl
    {
        private static DispatcherTimer ScanTimer;

        private static IniSection Settings => AccountManager.Watcher;

        public static bool Enabled => ScanTimer != null && ScanTimer.IsEnabled;

        public static int ScanIntervalSeconds => Settings.Exists("ScanInterval") ? Math.Max(1, Settings.Get<int>("ScanInterval")) : 6;
        public static int ReadIntervalMs => Settings.Exists("ReadInterval") ? Math.Max(50, Settings.Get<int>("ReadInterval")) : 250;

        /// <summary>Applies the saved settings and starts the watcher if it was left on.</summary>
        public static void Start()
        {
            if (!Settings.Exists("VerifyDataModel")) Settings.Set("VerifyDataModel", "true");
            if (!Settings.Exists("IgnoreExistingProcesses")) Settings.Set("IgnoreExistingProcesses", "true");
            if (!Settings.Exists("ExpectedWindowTitle")) Settings.Set("ExpectedWindowTitle", "Roblox");

            RobloxWatcher.RememberWindowPositions = Settings.Get<bool>("SaveWindowPositions");
            RobloxWatcher.VerifyDataModel = Settings.Get<bool>("VerifyDataModel");
            RobloxWatcher.IgnoreExistingProcesses = Settings.Get<bool>("IgnoreExistingProcesses");
            RobloxWatcher.CloseIfWindowTitle = Settings.Get<bool>("CloseRbxWindowTitle");
            RobloxWatcher.CloseIfMemoryLow = Settings.Get<bool>("CloseRbxMemory");
            RobloxWatcher.ExpectedWindowTitle = Settings.Get<string>("ExpectedWindowTitle");
            RobloxWatcher.MemoryLowValue = Settings.Exists("MemoryLowValue") ? Settings.Get<int>("MemoryLowValue") : 200;

            ScanTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(ScanIntervalSeconds) };
            ScanTimer.Tick += (s, e) => RobloxWatcher.CheckProcesses();

            RobloxWatcher.ReadTimer.Interval = ReadIntervalMs;

            if (Settings.Get<bool>("Enabled"))
            {
                if (!File.Exists(RobloxWatcher.HandlePath))
                    try { File.WriteAllBytes(RobloxWatcher.HandlePath, Resources.handle); } catch (Exception x) { Program.Logger.Error($"Could not write {RobloxWatcher.HandlePath}: {x.Message}"); }

                if (RobloxWatcher.IsHandleEulaAccepted()) Run(true); // the licence prompt is only shown when the watcher is switched on by hand
            }
        }

        private static void Run(bool On)
        {
            ScanTimer.IsEnabled = On;
            RobloxWatcher.ReadTimer.Enabled = On;
        }

        /// <summary>
        /// Turns the watcher on or off and remembers it. Turning it on needs SysInternals Handle, which has a licence to accept;
        /// returns whether the watcher is running afterwards.
        /// </summary>
        public static bool SetEnabled(bool On)
        {
            if (On)
            {
                if (!File.Exists(RobloxWatcher.HandlePath))
                    File.WriteAllBytes(RobloxWatcher.HandlePath, Resources.handle);

                if (!RobloxWatcher.IsHandleEulaAccepted() && Utilities.YesNoPrompt("Roblox Watcher", "This feature uses SysInternals Handle which requires you to accept a EULA.", "Do you want to continue?"))
                    using (Process Eula = Process.Start(new ProcessStartInfo { FileName = RobloxWatcher.HandlePath, Arguments = "-p 99999", UseShellExecute = false }))
                        Eula?.WaitForExit();

                On = RobloxWatcher.IsHandleEulaAccepted();
            }

            Run(On);

            Settings.Set("Enabled", On ? "true" : "false");
            AccountManager.SaveSettings();

            return On;
        }

        public static void SetScanInterval(int Seconds)
        {
            ScanTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, Seconds));

            Settings.Set("ScanInterval", Seconds.ToString());
            AccountManager.SaveSettings();
        }

        public static void SetReadInterval(int Milliseconds)
        {
            RobloxWatcher.ReadTimer.Interval = Math.Max(Milliseconds, 50);

            Settings.Set("ReadInterval", Milliseconds.ToString());
            AccountManager.SaveSettings();
        }
    }
}
