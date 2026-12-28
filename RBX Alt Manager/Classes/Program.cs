using log4net;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Properties;
using RBX_Alt_Manager.UI;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace RBX_Alt_Manager
{
    internal static class Program
    {
        public static readonly ILog Logger = LogManager.GetLogger("Account Manager");

        /// <summary>The app is closing. Watched clients and background work stop on it: they would keep the app alive for as long as Roblox is open.</summary>
        public static bool Closed;

        /// <summary>Held by the one running copy of the app (and briefly by the updater while it swaps the exe).</summary>
#if UPDATE_TEST_FEED
        public const string InstanceMutexName = "{93b3858f-3dac-4dc0-99cb-0476efc5adce}-updatetest"; // an updater test build runs next to the real app
#else
        public const string InstanceMutexName = "{93b3858f-3dac-4dc0-99cb-0476efc5adce}";
#endif

#if !DEBUG
        private static Mutex mutex; // created in Main, not here: a copy that was only started to install an update must never hold it
#endif

        private static string StartFolder;

        /// <summary>
        /// Where the accounts, settings and other data files are: the folder the app was started in. Not Environment.CurrentDirectory,
        /// which Windows' file dialogs change to whatever folder the user picks a file in.
        /// </summary>
        public static string DataFolder => StartFolder ?? Environment.CurrentDirectory;

        /// <summary>Passed by the Windows start-up entry (Settings, "Run when Windows starts").</summary>
        public const string StartupFlag = "-startup";

        /// <summary>Passed when the app restarted by itself while it was only an icon next to the clock: the window stays closed then as well.</summary>
        public const string HiddenFlag = "-hidden";

        /// <summary>Set by a second copy of the app to have the running one bring its window forward.</summary>
#if DEBUG
        private const string ShowRequestName = InstanceMutexName + "-show-debug"; // a Debug build runs next to the real app
#else
        private const string ShowRequestName = InstanceMutexName + "-show";
#endif

        private static EventWaitHandle ShowRequest;
        private static RegisteredWaitHandle ShowRequestWait;

        /// <summary>True when started with the Windows folder as the working directory, as Windows does for start-up entries made before -startup existed.</summary>
        private static bool InSystemFolder() => IsInside(Environment.CurrentDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        /// <summary>Installs what is waiting to be installed, makes sure this is the only copy, then runs the app until its window closes.</summary>
        [STAThread]
        private static void Main(string[] Arguments)
        {
            if (LimitGuard.RunAsGuard(Arguments)) return; // not the app, only what takes the limits off if it is force-closed

            // Installing an update comes before everything else: either this copy was started to do it, or one is waiting and goes in now.
            if (Updater.RunInstaller(Arguments) || Updater.StartMainExeInstead(Arguments) || Updater.InstallDownloadedUpdate(Arguments)) return;

            // Windows starts the uninstaller and the start-up entry from anywhere (usually System32): the data files are the ones next to the exe.
            if (Array.IndexOf(Arguments, SelfInstall.UninstallFlag) >= 0 || Array.IndexOf(Arguments, StartupFlag) >= 0 || InSystemFolder())
                try { Environment.CurrentDirectory = Path.GetDirectoryName(Environment.ProcessPath); } catch { }

            StartFolder = Environment.CurrentDirectory;

            // A fresh download puts itself in its own folder, adds shortcuts and opens from there: no setup, no questions.
            if (SelfInstall.InstallAndStart(Arguments)) return;

            // Start-up can show prompts before the main window exists, so the app only ends when told to until that window is up.
            Application App = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            App.DispatcherUnhandledException += (s, e) =>
            {
                Logger.Error($"Unhandled error: {e.Exception}");

                e.Handled = true; // one failed click should not take the whole manager (and the launch queue) down with it

                MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}\n\nThe details are in log.txt.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            bool InTemporaryFolder = IsInside(AppContext.BaseDirectory, Path.GetTempPath());

            string Restored = Backups.ApplyPending(); // before anything reads the files it replaces

            AccountManager.LoadSettings();

            // Drawing on the CPU instead of the graphics card saves roughly 25 MB, and this interface is mostly still.
            if (!AccountManager.General.Get<bool>("HardwareRendering")) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            AppTheme.Apply(App);

            if (SelfInstall.Uninstall(Arguments)) return;

            if (InTemporaryFolder) // opened from inside a zip: Windows deletes that folder again, and the accounts with it
            {
                MessageBox.Show("Flam's Account Manager must be extracted in order to function correctly!", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Environment.Exit(1337);
            }

            try
            {
                // Always the configuration built into the app: a log4.config next to it (often in Downloads) could send the log anywhere
                using (MemoryStream LogConfig = new MemoryStream(Resources.log4))
                    log4net.Config.XmlConfigurator.Configure(LogManager.GetRepository(System.Reflection.Assembly.GetExecutingAssembly()), LogConfig);
            }
            catch { }

            try { HiddenNames.CoverLogFile(LogManager.GetRepository(System.Reflection.Assembly.GetExecutingAssembly()).GetAppenders()); } catch { }

            LiveLog.Attach(); // the Logs page

            try { Logger.Info($"Flam's Account Manager {Updater.CurrentVersion} started"); if (Restored != null) Logger.Info(Restored); } catch { }

#if !DEBUG
            if (!TakeInstance())
            {
                if (!AskRunningCopyToShow()) MessageBox.Show("Flam's Account Manager is already running!", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }
#endif

            try
            {
                using (HoldCookieFile()) RunWindow(App, Arguments);
            }
            finally
            {
                Closed = true;
#if !DEBUG
                mutex.ReleaseMutex(); // on the thread that took it, as Windows wants
                mutex.Dispose();
#endif
            }

#if !DEBUG
            Updater.InstallOnExit();
#endif
        }

        /// <summary>Loads everything, shows the window and returns once the app has closed and all is saved.</summary>
        private static void RunWindow(Application App, string[] Arguments)
        {
            ListenForShowRequests(); // before the app password is asked for: opening the app again brings that question forward

            if (!AccountManager.Start()) StopShowRequests();
            else
            {
                MainWindow Window = new MainWindow();

                App.MainWindow = Window;
                App.ShutdownMode = ShutdownMode.OnMainWindowClose;
                App.SessionEnding += (s, e) => { Window.Exiting = Window.SigningOut = true; PcWatch.WindowsEnding(); FrameThrottle.LetAllRun(60); }; // signing out must close the app, not hide it, and Windows asks every Roblox to close as well

                TrayIcon.Apply();

                if (TrayIcon.StartsHidden && Array.IndexOf(Arguments, StartupFlag) >= 0 || TrayIcon.IsShowing && Array.IndexOf(Arguments, HiddenFlag) >= 0)
                {
                    Logger.Info("Started next to the clock, without opening the window");
                    Window.StartHidden();
                    App.Run();
                }
                else App.Run(Window);

                CookieRotation.Finish(TimeSpan.FromSeconds(5)); // a refresh or browser check still going may yet renew a cookie
                AccountManager.FlushAccounts();
            }
        }

        /// <summary>Whether a folder is the other one or somewhere in it. False when that can't be told.</summary>
        private static bool IsInside(string Folder, string Outer)
        {
            static string Whole(string Each) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Each)) + Path.DirectorySeparatorChar; // the separator: "Temp2" is not in "Temp"

            bool Inside = false;

            try { Inside = !string.IsNullOrEmpty(Outer) && Whole(Folder).StartsWith(Whole(Outer), StringComparison.OrdinalIgnoreCase); } catch { }

            return Inside;
        }

#if !DEBUG
        /// <summary>Makes this the one running copy. False when another one is.</summary>
        private static bool TakeInstance()
        {
            try
            {
                mutex = new Mutex(false, InstanceMutexName);

                return mutex.WaitOne(0);
            }
            catch (AbandonedMutexException) { return true; } // the other copy was killed or crashed, and this one has it now
            catch (UnauthorizedAccessException) { return false; } // the other copy runs as administrator
        }
#endif

        /// <summary>
        /// Keeps the file all Roblox clients share their sign-in through open, so none can write to it: with several accounts
        /// they overwrite each other's, and teleporting then fails with error 773. It is never read or changed. Null when it is not held.
        /// </summary>
        private static FileStream HoldCookieFile()
        {
            try
            {
                string Shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "LocalStorage", "RobloxCookies.dat");

                if (File.Exists(Path.Combine(DataFolder, "no773fix.txt"))) { Logger.Info("Not holding Roblox's cookie file: no773fix.txt is there"); return null; }
                if (!File.Exists(Shared)) { Logger.Info("Not holding Roblox's cookie file: there is none"); return null; }

                return new FileStream(Shared, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1);
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Logger.Warn($"Not holding Roblox's cookie file, so teleports may fail with error 773: {x.Message}");

                return null;
            }
        }

        /// <summary>Has the window brought forward whenever another copy of the app is opened. Waits without a thread or a timer of its own.</summary>
        private static void ListenForShowRequests()
        {
            try
            {
                ShowRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowRequestName, out bool Ours);

                if (!Ours) throw new InvalidOperationException("another program made the signal"); // left signalled, it would run this without end

                ShowRequestWait = ThreadPool.RegisterWaitForSingleObject(ShowRequest, (State, TimedOut) => Ui.Post(BringForward), null, Timeout.Infinite, false);
            }
            catch (Exception x) { Logger.Error($"Opening the app a second time will not show this window: {x.Message}"); }
        }

        /// <summary>The window, or what is asked before there is one.</summary>
        private static void BringForward()
        {
            if (MainWindow.Instance != null) MainWindow.Instance.BringUp();
            else Application.Current?.Windows.OfType<Window>().LastOrDefault(Each => Each.IsVisible)?.Activate();
        }

        /// <summary>The app is closing: a copy opened from now on is told that it is still running.</summary>
        public static void StopShowRequests()
        {
            ShowRequestWait?.Unregister(null);
            ShowRequest?.Dispose();
        }

        /// <summary>Asks the copy that is already running to bring its window forward. False if it can't be reached (an older version, or it is closing).</summary>
        private static bool AskRunningCopyToShow()
        {
            try
            {
                if (!EventWaitHandle.TryOpenExisting(ShowRequestName, out EventWaitHandle Running)) return false;

                using (Running)
                {
                    AllowSetForegroundWindow(-1); // any process: the user just opened this copy, so it may hand the foreground on

                    return Running.Set();
                }
            }
            catch (Exception x) { Logger.Error($"Could not reach the running copy: {x.Message}"); return false; }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool AllowSetForegroundWindow(int ProcessId);
    }
}
