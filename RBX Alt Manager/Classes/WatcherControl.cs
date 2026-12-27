using System;
using System.Windows.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Owns the Roblox Watcher's settings and its scan timer, so the watcher runs whether or not the Settings page has ever been opened.
    /// The same scan remembers where Roblox windows are, for the "Remember positions" window layout, with the watcher on or off.
    /// </summary>
    internal static class WatcherControl
    {
        private static DispatcherTimer ScanTimer;

        private static SettingsGroup Settings => AccountManager.Watcher;

        private const string PositionsKey = "SaveWindowPositions";

        private static readonly TimeSpan ScanEvery = TimeSpan.FromSeconds(6);
        private const int ReadEveryMs = 250;

        public static bool Enabled { get; private set; }

        public static int MemoryLowMB => Math.Clamp(Settings.Get("MemoryLowValue", 200), 20, 1000); // a very big one would close every client

        /// <summary>Applies the saved settings and starts the watcher if it was left on.</summary>
        public static void Start()
        {
            if (!Settings.Has("IgnoreExistingProcesses")) Settings.Set("IgnoreExistingProcesses", "true");

            ClientWatcher.RememberWindowPositions = RememberPositions;
            ClientWatcher.IgnoreExistingProcesses = Settings.Get<bool>("IgnoreExistingProcesses");
            ClientWatcher.CloseIfMemoryLow = Settings.Get<bool>("CloseRbxMemory");
            ClientWatcher.LeastMemoryMB = MemoryLowMB;

            ScanTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = ScanEvery };
            ScanTimer.Tick += (s, e) => ClientWatcher.LookAtAll();

            ClientWatcher.ReadTimer.Interval = ReadEveryMs;

            Run(Settings.Get<bool>("Enabled"));
        }

        private static void Run(bool On)
        {
            Enabled = On;
            ClientWatcher.OnlyPositions = !On;
            ScanTimer.IsEnabled = On || (ClientWatcher.RememberWindowPositions && !WindowArranger.Enabled); // the places of a grid are not the account's own
            ClientWatcher.ReadTimer.Enabled = On;
        }

        /// <summary>Put each account's Roblox window back where it last was. Saved when set.</summary>
        public static bool RememberPositions
        {
            get => Settings.Get<bool>(PositionsKey);
            set
            {
                Settings.Set(PositionsKey, value ? "true" : "false");
                AccountManager.SaveSettings();

                ClientWatcher.RememberWindowPositions = value;
                if (ScanTimer != null) Run(Enabled);
            }
        }

        /// <summary>Turns the watcher on or off and remembers it. Returns whether the watcher is running afterwards.</summary>
        public static bool SetEnabled(bool On)
        {
            Run(On);

            Settings.Set("Enabled", On ? "true" : "false");
            AccountManager.SaveSettings();

            return Enabled;
        }
    }
}
