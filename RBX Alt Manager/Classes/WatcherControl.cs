using System;
using System.Windows.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Owns the Roblox Watcher's settings and its scan timer, so the watcher runs whether or not the Settings page has ever been opened.
    /// </summary>
    internal static class WatcherControl
    {
        private static DispatcherTimer ScanTimer;

        private static SettingsGroup Settings => AccountManager.Watcher;

        public static bool Enabled => ScanTimer != null && ScanTimer.IsEnabled;

        public static int ScanIntervalSeconds => Settings.Has("ScanInterval") ? Math.Clamp(Settings.Get<int>("ScanInterval"), 1, 600) : 6; // as in Settings: the timer refuses a very big one, and the app would not start
        public static int ReadIntervalMs => Settings.Has("ReadInterval") ? Math.Clamp(Settings.Get<int>("ReadInterval"), 50, 3000) : 250;
        public static int MemoryLowMB => Math.Clamp(Settings.Get("MemoryLowValue", 200), 20, 1000); // a very big one would close every client

        /// <summary>Applies the saved settings and starts the watcher if it was left on.</summary>
        public static void Start()
        {
            foreach ((string Name, string Usual) in new[] { ("VerifyDataModel", "true"), ("IgnoreExistingProcesses", "true"), ("ExpectedWindowTitle", "Roblox") })
                if (!Settings.Has(Name)) Settings.Set(Name, Usual);

            ClientWatcher.RememberWindowPositions = Settings.Get<bool>("SaveWindowPositions");
            ClientWatcher.VerifyDataModel = Settings.Get<bool>("VerifyDataModel");
            ClientWatcher.IgnoreExistingProcesses = Settings.Get<bool>("IgnoreExistingProcesses");
            ClientWatcher.CloseIfWindowTitle = Settings.Get<bool>("CloseRbxWindowTitle");
            ClientWatcher.CloseIfMemoryLow = Settings.Get<bool>("CloseRbxMemory");
            ClientWatcher.RightTitle = Settings.Get<string>("ExpectedWindowTitle");
            ClientWatcher.LeastMemoryMB = MemoryLowMB;

            ScanTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(ScanIntervalSeconds) };
            ScanTimer.Tick += (s, e) => ClientWatcher.LookAtAll();

            ClientWatcher.ReadTimer.Interval = ReadIntervalMs;

            if (Settings.Get<bool>("Enabled")) Run(true);
        }

        private static void Run(bool On)
        {
            ScanTimer.IsEnabled = On;
            ClientWatcher.ReadTimer.Enabled = On;
        }

        /// <summary>Turns the watcher on or off and remembers it. Returns whether the watcher is running afterwards.</summary>
        public static bool SetEnabled(bool On)
        {
            Run(On);

            Settings.Set("Enabled", On ? "true" : "false");
            AccountManager.SaveSettings();

            return Enabled;
        }

        public static void SetScanInterval(int Seconds)
        {
            ScanTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, Seconds));

            Settings.Set("ScanInterval", Seconds.ToString());
            AccountManager.SaveSettings();
        }

        public static void SetReadInterval(int Milliseconds)
        {
            Settings.Set("ReadInterval", Milliseconds.ToString());
            AccountManager.SaveSettings();

            ClientWatcher.ReadTimer.Interval = ReadIntervalMs;
        }
    }
}
