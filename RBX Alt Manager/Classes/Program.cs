using log4net;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Properties;
using RBX_Alt_Manager.UI;
using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace RBX_Alt_Manager
{
    static class Program
    {
        public static readonly ILog Logger = LogManager.GetLogger("Account Manager");
        public static bool Closed = false; // RobloxProcess.cs would cause the program to chill in the background as long roblox was also running
        public static bool Elevated;

        /// <summary>Held by the one running copy of the app (and briefly by the updater while it swaps the exe).</summary>
#if UPDATE_TEST_FEED
        public const string InstanceMutexName = "{93b3858f-3dac-4dc0-99cb-0476efc5adce}-updatetest"; // an updater test build runs next to the real app
#else
        public const string InstanceMutexName = "{93b3858f-3dac-4dc0-99cb-0476efc5adce}";
#endif

#if !DEBUG
        private static Mutex mutex; // created in Main, not here: a copy that was only started to install an update must never hold it
#endif

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(params string[] Arguments)
        {
            // The elevated copy that does the relay routing is not the manager: no window, no accounts, no update check.
            if (Arguments.Length > 0 && Arguments[0] == NetworkRouting.HelperSwitch)
            {
                Environment.Exit(NetworkRouting.RunHelper(Arguments));

                return;
            }

            // Installing an update comes before everything else: either this copy was started to do it, or one is waiting and goes in now.
            if (Updater.RunInstaller(Arguments) || Updater.StartMainExeInstead(Arguments) || Updater.InstallDownloadedUpdate(Arguments)) return;

            // Start-up can show prompts before the main window exists, so the app only ends when told to until that window is up.
            Application App = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            App.DispatcherUnhandledException += (s, e) =>
            {
                Logger.Error($"Unhandled error: {e.Exception}");

                e.Handled = true; // one failed click should not take the whole manager (and the launch queue) down with it

                MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}\n\nThe details are in log.txt.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            // Data files (accounts, settings, logs) live next to the executable, as they always have.
            string BaseDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            bool RunningFromTemp = false;

            try { RunningFromTemp = BaseDirectory.StartsWith(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase); } catch { }

            bool FirstRun = !File.Exists(Path.Combine(Environment.CurrentDirectory, "RAMSettings.ini")) && !File.Exists(Path.Combine(Environment.CurrentDirectory, "AccountData.json"));

            AccountManager.LoadSettings();

            // Drawing on the CPU instead of the graphics card saves roughly 25 MB, and this interface is mostly still.
            if (!AccountManager.General.Get<bool>("HardwareRendering")) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            AppTheme.Apply(App);

            if (RunningFromTemp)
            {
                MessageBox.Show("Roblox Account Manager must be extracted in order to function correctly!", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Environment.Exit(1337);
            }

            try
            {
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    Elevated = true;
            }
            catch { }

            if (FirstRun)
            {
                // First run: warn if we are about to scatter data files into a folder that holds unrelated things.
                string[] OwnExtensions = { ".exe", ".dll", ".pdb", ".json", ".config", ".ini", ".txt", ".xml", ".log" };
                int ForeignFiles = 0;

                try { ForeignFiles = new DirectoryInfo(Environment.CurrentDirectory).GetFiles().Count(File => Array.IndexOf(OwnExtensions, File.Extension.ToLowerInvariant()) < 0); } catch { }

                if (ForeignFiles > 1 && !Utilities.YesNoPrompt("Roblox Account Manager", "It is recommended you install Roblox Account Manager to it's own folder", "Skip this check and install here anyways?", false))
                    Environment.Exit(4);
            }

            try
            {
                string LogConfigPath = Path.Combine(Environment.CurrentDirectory, "log4.config");

                if (!File.Exists(LogConfigPath)) File.WriteAllBytes(LogConfigPath, Resources.log4);

                log4net.Config.XmlConfigurator.Configure(new FileInfo(LogConfigPath));
            }
            catch { }

            LiveLog.Attach(); // the Logs page

            try { Logger.Info($"Roblox Account Manager {Updater.CurrentVersion} started"); } catch { }

#if !DEBUG
            bool OnlyInstance;

            mutex = new Mutex(false, InstanceMutexName);

            try { OnlyInstance = mutex.WaitOne(TimeSpan.Zero, true); }
            catch (AbandonedMutexException) { OnlyInstance = true; } // the copy that held it was killed

            if (OnlyInstance)
            {
#endif
                try
                {
                    string CookiesFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Roblox\LocalStorage\RobloxCookies.dat");
                    bool Apply773Fix = !(string.IsNullOrEmpty(CookiesFile) || !File.Exists(CookiesFile) || File.Exists(Path.Combine(Environment.CurrentDirectory, "no773fix.txt")));

                    if (!Apply773Fix) Logger.Error($"Not applying 773 error fix | Cookies File Exists: {File.Exists(CookiesFile)} | User No Fix File Exists: {File.Exists(Path.Combine(Environment.CurrentDirectory, "no773fix.txt"))}");

                    if (Apply773Fix) try { using (new FileStream(CookiesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } } catch { Apply773Fix = false; } // Check if the file is already locked by another program

                    using (Apply773Fix ? new FileStream(CookiesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                    {
                        if (AccountManager.Start())
                        {
                            MainWindow Window = new MainWindow();

                            App.MainWindow = Window;
                            App.ShutdownMode = ShutdownMode.OnMainWindowClose;
                            App.Run(Window);
                        }
                    }
                }
#if DEBUG
                finally { Closed = true; }
#else
                finally
                {
                    Closed = true;

                    mutex.ReleaseMutex();
                }

                Updater.InstallOnExit(); // a downloaded update goes in now that this copy is done
            }
            else
                MessageBox.Show("Roblox Account Manager is already running!", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
#endif
        }
    }
}
