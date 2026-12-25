using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using RBX_Alt_Manager.UI;
using RBX_Alt_Manager.UI.Theming;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CS0618 // parameter warnings

namespace RBX_Alt_Manager
{
    /// <summary>
    /// The account manager itself: settings, the account list, launching and the background jobs.
    /// It has no window of its own. The interface (UI/) reads this state and calls these methods,
    /// and listens to the events below to know when to redraw.
    /// </summary>
    public sealed partial class AccountManager
    {
        public static AccountManager Instance { get; private set; }

        public static List<Account> AccountsList = new List<Account>();

        /// <summary>Every account selected in the Accounts page, in list order.</summary>
        public static List<Account> SelectedAccounts = new List<Account>();

        /// <summary>The selected account when exactly one is selected, otherwise null.</summary>
        public static Account SelectedAccount;

        public static Account LastValidAccount; // this is used for the Batch class since getting place details requires authorization, auto updates whenever an account is used
        public static List<Game> RecentGames = new List<Game>();

        public static RestClient MainClient;
        public static RestClient AvatarClient;
        public static RestClient FriendsClient;
        public static RestClient UsersClient;
        public static RestClient AuthClient;
        public static RestClient EconClient;
        public static RestClient AccountClient;
        public static RestClient GameJoinClient;
        public static RestClient Web13Client;
        public static RestClient ApisClient;

        /// <summary>What the Accounts page's launch panel currently holds. Bind to it, or set it from other pages.</summary>
        public static LaunchState State { get; } = new LaunchState();

        public static string CurrentPlaceId => State.PlaceId;
        public static string CurrentJobId => State.JobId;

        public static bool IsTeleport = false;
        public static bool ShuffleJobID = false;

        public static IniFile IniSettings;
        public static IniSection General;
        public static IniSection Developer;
        public static IniSection WebServer;

        public const string DefaultRegionLookup = "https://ipwho.is/<ip>";
        public static IniSection AccountControl;
        public static IniSection Watcher;
        public static IniSection Prompts;
        public static IniSection Alerts;

        /// <summary>The account list changed shape: accounts were added, removed, reordered or regrouped. May be raised on any thread.</summary>
        public static event Action AccountsChanged;

        /// <summary>The recent games list changed. May be raised on any thread.</summary>
        public static event Action RecentGamesChanged;

        public System.Timers.Timer AutoCookieRefresh { get; private set; }

        private readonly static DateTime startTime = DateTime.Now;
        private readonly static string RecentGamesFilePath = Path.Combine(Program.DataFolder, "RecentGames.json"); // i shouldve combined everything that isnt accountdata into one file but oh well im too lazy : |
        private readonly static object rgSaveLock = new object();
        private readonly static object ListLock = new object(); // held while the account list is added to, removed from or replaced

        /// <summary>A copy of the account list, safe to make from any thread.</summary>
        internal static Account[] AccountsSnapshot() { lock (ListLock) return AccountsList?.ToArray() ?? Array.Empty<Account>(); }

        private WebServer AltManagerWS;

        private AccountManager() { }

        public static void RaiseAccountsChanged()
        {
            HiddenNames.ListChanged();
            AccountsChanged?.Invoke();
        }

        /// <summary>
        /// What an account is called while usernames are hidden: its alias, or the first two letters of its username and "****".
        /// The one copy of the masking rule: <see cref="DisplayName"/> uses it, and so should anything that only has the texts (the account cards' converter).
        /// </summary>
        public static string MaskedName(string Username, string Alias) =>
            !string.IsNullOrEmpty(Alias) && !string.Equals(Alias.Trim(), Username, StringComparison.OrdinalIgnoreCase) ? Alias : (Username != null && Username.Length > 2 ? Username.Substring(0, 2) : "") + "****";

        /// <summary>Whether the Account Control page is in the sidebar (see <see cref="UI.MainWindow.SetAccountControlShown"/>).</summary>
        public const string ShowAccountControlKey = "ShowAccountControl";

        /// <summary>Whether Settings shows its Watcher and Developer tabs (see SettingsPage.ShowAdvancedTabs).</summary>
        public const string ShowAdvancedSettingsKey = "ShowAdvancedSettings";

        /// <summary>Saves RAMSettings.ini. When that fails the main window says so, and the settings stay as they are until the app closes.</summary>
        public static void SaveSettings()
        {
            const string What = "your settings";

            try
            {
                IniSettings.Save("RAMSettings.ini");
                SaveProblems.Saved(What);
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Failed to save the settings: {x.Message}");
                SaveProblems.Failed(What, x.Message, SaveSettings);
            }
        }

        #region Start-up and shutdown

        /// <summary>Reads RAMSettings.ini and fills in any setting that is missing. Shows nothing, so it can run before the interface exists.</summary>
        public static void LoadSettings()
        {
            bool HadSettings = File.Exists(Path.Combine(Program.DataFolder, "RAMSettings.ini"));

            IniSettings = HadSettings ? new IniFile("RAMSettings.ini") : new IniFile();

            General = IniSettings.Section("General");
            Developer = IniSettings.Section("Developer");
            WebServer = IniSettings.Section("WebServer");
            AccountControl = IniSettings.Section("AccountControl");
            Watcher = IniSettings.Section("Watcher");
            Prompts = IniSettings.Section("Prompts");
            Alerts = IniSettings.Section("Alerts");

            if (!General.Exists("AccountJoinDelay")) General.Set("AccountJoinDelay", "8");
            if (!General.Exists("AsyncJoin")) General.Set("AsyncJoin", "false");
            // Account Control is for people who run scripts in game, and its page means nothing to someone new: a new install
            // starts with it hidden. Someone who already used the app (settings or Account Control's own file next to it) keeps
            // seeing it, so nobody loses a page they use.
            if (!General.Exists(ShowAccountControlKey)) General.Set(ShowAccountControlKey, HadSettings || File.Exists(Path.Combine(Program.DataFolder, "AccountControlData.json")) ? "true" : "false", "Show the Account Control page in the sidebar");
            // Settings' Watcher and Developer tabs are hidden on a new install for the same reason; existing users keep them.
            if (!General.Exists(ShowAdvancedSettingsKey)) General.Set(ShowAdvancedSettingsKey, HadSettings ? "true" : "false", "Show the Watcher and Developer tabs in Settings");
            // On unless turned off: playing several accounts at once is what most people get an account manager for, and a
            // new user would not know to look for it in Settings. Someone who turned it off has it saved as false.
            if (!General.Exists("EnableMultiRbx")) General.Set("EnableMultiRbx", "true", "Let more than one Roblox window be open at the same time");
            if (!General.Exists("LaunchBatchSize")) General.Set("LaunchBatchSize", "0"); // 0 or 1: no batches
            if (!General.Exists("LaunchBatchPause")) General.Set("LaunchBatchPause", "30");
            if (!General.Exists("DisableAgingAlert")) General.Set("DisableAgingAlert", "false");
            if (!General.Exists("SavePasswords")) General.Set("SavePasswords", "true");
            // Also rewrites the comment saved by older versions, which pointed to ip-api.com (no longer what regions are looked up with).
            General.Set("ServerRegionFormat", string.IsNullOrWhiteSpace(General.Get("ServerRegionFormat")) ? "<city>, <countryCode>" : General.Get("ServerRegionFormat"), "Visit https://ipwho.is to see available format options");
            if (!General.Exists("MaxRecentGames")) General.Set("MaxRecentGames", "8");
            if (!General.Exists("CacheWarning")) General.Set("CacheWarning", "true");
            if (!General.Exists("CacheWarningMB")) General.Set("CacheWarningMB", "2048");
            if (!General.Exists("ShuffleChoosesLowestServer")) General.Set("ShuffleChoosesLowestServer", "false");
            if (!General.Exists("ShufflePageCount")) General.Set("ShufflePageCount", "5");
            // Hidden settings (no Settings row): browser windows use the first working proxy in proxies.txt. The numbers are AccountBrowser's own fallbacks.
            if (!General.Exists("UseProxies")) General.Set("UseProxies", "false", "Browser windows use the first working proxy listed in proxies.txt next to the app");
            if (!General.Exists("ProxyTimeout")) General.Set("ProxyTimeout", "3000", "How long each proxy gets to answer when it is tested, in milliseconds");
            if (!General.Exists("ProxyTestLimit")) General.Set("ProxyTestLimit", "10", "How many proxies from proxies.txt are tested before giving up");
            // Server regions are looked up over https. The old default (ip-api.com) only offers plain http for free, which
            // anyone on the network can read and change; a saved copy of that default moves to the new one.
            if (!General.Exists("IPApiLink") || General.Get("IPApiLink") == "http://ip-api.com/json/<ip>") General.Set("IPApiLink", DefaultRegionLookup);
            if (!General.Exists("AutoCookieRefresh")) General.Set("AutoCookieRefresh", "true");
            if (!General.Exists("AutoCloseLastProcess")) General.Set("AutoCloseLastProcess", "true");
            if (!General.Exists(RobloxBackground.SettingKey)) General.Set(RobloxBackground.SettingKey, "true", "Turn off Roblox's own \"run in the background\" and \"start with Windows\" options before each launch");
            if (!General.Exists("ShowPresence")) General.Set("ShowPresence", "true");
            if (!General.Exists(TrayIcon.ShowKey)) General.Set(TrayIcon.ShowKey, "true", "Show the app's icon next to the clock");
            if (!General.Exists(TrayIcon.CloseToTrayKey)) General.Set(TrayIcon.CloseToTrayKey, "false", "Closing the window hides it; the app keeps running next to the clock");
            if (!General.Exists(TrayIcon.StartHiddenKey)) General.Set(TrayIcon.StartHiddenKey, "false", "When Windows starts the app, it stays next to the clock instead of opening its window");
            if (!General.Exists(Notifier.SettingKey)) General.Set(Notifier.SettingKey, "true", "Windows notifications while you are not looking at the app (they need the icon next to the clock)");
            if (!General.Exists(WindowNames.SettingKey)) General.Set(WindowNames.SettingKey, "false"); // opt-in: some macros and tools look for a window titled exactly "Roblox"
            WindowNames.LoadSetting();
            HiddenNames.LoadSetting();
            if (!General.Exists(AntiAfk.SettingKey)) General.Set(AntiAfk.SettingKey, "false", "Keep idle Roblox accounts from being kicked after 20 minutes");
            if (!General.Exists(AntiAfk.MinutesKey)) General.Set(AntiAfk.MinutesKey, AntiAfk.DefaultMinutes.ToString());
            if (!General.Exists(AntiAfk.KeyKey)) General.Set(AntiAfk.KeyKey, nameof(AntiAfk.NudgeKey.Camera), "Camera (turn the camera a little and back) or Jump");
            if (!General.Exists(AntiAfk.UseScriptKey)) General.Set(AntiAfk.UseScriptKey, "true", "Accounts connected to Account Control keep themselves awake from inside the game");
            AntiAfk.LoadSetting();
            if (!General.Exists("PresenceUpdateRate")) General.Set("PresenceUpdateRate", "5");
            if (!General.Exists("UnlockFPS")) General.Set("UnlockFPS", "false");
            if (!General.Exists("MaxFPSValue")) General.Set("MaxFPSValue", "120");
            if (!General.Exists("TrimMemoryWhenIdle")) General.Set("TrimMemoryWhenIdle", "true", "Release memory back to Windows while the account manager is in the background");
            if (!General.Exists("BrowserLowMemory")) General.Set("BrowserLowMemory", "true", "Run browser windows without GPU acceleration, which uses roughly 20% less memory");
            if (!General.Exists("HardwareRendering")) General.Set("HardwareRendering", "false", "Draw the interface with the graphics card: smoother, but uses roughly 25 MB more memory");
            if (!General.Exists("Theme")) General.Set("Theme", "Dark", "Dark, Light or System (follow Windows)");
            if (!General.Exists(GifPlayer.SettingKey)) General.Set(GifPlayer.SettingKey, GifPlayer.InUse, "When GIFs in themes and widgets move: InUse (while the account manager is the window in use), Always or Never");
            GifPlayer.LoadSetting();
            if (!General.Exists("LaunchSameServer")) General.Set("LaunchSameServer", "true", "When several accounts are launched without a Job ID, send them all to one server that has room for them");
            if (!General.Exists("AutoUpdate")) General.Set("AutoUpdate", "true", "Download new versions in the background and install them when the app closes");

            if (!General.Exists(ClientMonitor.KeepAwakeKey)) General.Set(ClientMonitor.KeepAwakeKey, "false", "Keep the PC from going to sleep while a Roblox game is open");
            if (!General.Exists(Playtime.SettingKey)) General.Set(Playtime.SettingKey, "true", "Count how long each account has a game open (kept in Playtime.json, and in backups)");
            Playtime.LoadSetting();

            // Which Discord alerts are sent once a webhook has been set (Settings, Hotkeys & alerts). Without one, none are.
            foreach (string Alert in new[] { ClientAlerts.CrashKey, ClientAlerts.DisconnectKey, ClientAlerts.ClosedKey, ClientAlerts.SignedOutKey })
                if (!Alerts.Exists(Alert)) Alerts.Set(Alert, "true");

            if (!Alerts.Exists(PcWatch.SettingKey)) Alerts.Set(PcWatch.SettingKey, "false"); // off until asked for: it gives the webhook to our server
            if (!Alerts.Exists(PcWatch.MinutesKey)) Alerts.Set(PcWatch.MinutesKey, PcWatch.DefaultMinutes.ToString());

            if (!Developer.Exists("DevMode")) Developer.Set("DevMode", "false");
            if (!Developer.Exists("EnableWebServer")) Developer.Set("EnableWebServer", "false");

            if (!WebServer.Exists("WebServerPort")) WebServer.Set("WebServerPort", "7963");
            if (!WebServer.Exists("AllowGetCookie")) WebServer.Set("AllowGetCookie", "false");
            if (!WebServer.Exists("AllowGetAccounts")) WebServer.Set("AllowGetAccounts", "false");
            if (!WebServer.Exists("AllowLaunchAccount")) WebServer.Set("AllowLaunchAccount", "false");
            if (!WebServer.Exists("AllowAccountEditing")) WebServer.Set("AllowAccountEditing", "false");
            if (!WebServer.Exists("Password")) WebServer.Set("Password", "");
            if (!WebServer.Exists("AllowExternalConnections")) WebServer.Set("AllowExternalConnections", "false");

            if (!AccountControl.Exists("AllowExternalConnections")) AccountControl.Set("AllowExternalConnections", "false");
            if (!AccountControl.Exists("RelaunchDelay")) AccountControl.Set("RelaunchDelay", "60");
            if (!AccountControl.Exists("LauncherDelayNumber")) AccountControl.Set("LauncherDelayNumber", "9");
            if (!AccountControl.Exists("NexusPort")) AccountControl.Set("NexusPort", "5242");
        }

        /// <summary>
        /// Loads the accounts and starts the background services. Call once, after <see cref="LoadSettings"/> and before the main window opens.
        /// Returns false if the app should close instead (the unlock prompt for an old password-locked file was cancelled).
        /// </summary>
        public static bool Start()
        {
            Instance = new AccountManager();

            AppDomain.CurrentDomain.ProcessExit += (s, e) => { FlushAccounts(); Playtime.Save(); Nexus.NexusServer.SaveStores(); PcWatch.Stop(); }; // covers Environment.Exit paths that skip the normal shutdown


            PerformanceManager.Start();
            AntiAfk.Start();

            // Every client to Roblox saves the new sign-in cookie Roblox sends now and then (see CookieRotation)
            MainClient = CookieRotation.Client("https://www.roblox.com/");
            AvatarClient = CookieRotation.Client("https://avatar.roblox.com/");
            AuthClient = CookieRotation.Client("https://auth.roblox.com/");
            EconClient = CookieRotation.Client("https://economy.roblox.com/");
            AccountClient = CookieRotation.Client("https://accountsettings.roblox.com/");
            RestClientOptions GameJoin = CookieRotation.Options("https://gamejoin.roblox.com/");
            GameJoin.UserAgent = "Roblox/WinInet";
            GameJoinClient = new RestClient(GameJoin);
            UsersClient = CookieRotation.Client("https://users.roblox.com");
            FriendsClient = CookieRotation.Client("https://friends.roblox.com");
            Web13Client = CookieRotation.Client("https://web.roblox.com/");
            ApisClient = CookieRotation.Client("https://apis.roblox.com/");

            ServerList.Start();
            WatcherControl.Start();

            if (!LoadAccounts()) return false; // also without an account file: there may be a backup of it

            ShuffleJobID = General.Get<bool>("ShuffleJobId");

            State.Load();

            Instance.StartWebServer();

            SaveSettings();

            RecentGamesLoad = Task.Run(LoadRecentGames);

            if (General.Get<bool>("AutoCookieRefresh"))
                Instance.StartCookieRefresh();

            return true;
        }

        private void StartWebServer()
        {
            try
            {
                if (!Developer.Get<bool>("EnableWebServer")) return;

                int Port = int.TryParse(WebServer.Get("WebServerPort"), out int Saved) && Saved > 0 && Saved < 65536 ? Saved : 7963;
                string ThisPC = $"http://localhost:{Port}/";
                string EveryAddress = $"http://+:{Port}/";

                if (WebServer.Get<bool>("AllowExternalConnections"))
                {
                    // Listening on every address needs Windows' permission for this port (a URL reservation). It is asked for once,
                    // with one administrator prompt for netsh, instead of running the whole app as administrator as older versions did.
                    // The all-addresses form also covers this PC; adding the localhost form beside it is refused once the port is reserved.
                    AltManagerWS = TryStartWebServer(EveryAddress);

                    if (AltManagerWS == null && AllowListeningOnPort(Port)) AltManagerWS = TryStartWebServer(EveryAddress);

                    if (AltManagerWS == null)
                        MessageBox.Show($"The web server could not listen for other devices on port {Port}, so only this PC can use it.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                // While the port is reserved (allowed earlier), Windows refuses the localhost-only form, so the reserved form is used;
                // with external connections off the Web API still refuses every request that does not come from this PC.
                AltManagerWS ??= TryStartWebServer(ThisPC) ?? TryStartWebServer(EveryAddress) ?? new WebServer(SendResponse, ThisPC);
                AltManagerWS.Run();
            }
            catch (Exception x) { MessageBox.Show($"Failed to start webserver!\n\n{x}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        /// <summary>Starts the web server on these addresses, or returns null if Windows does not allow this app to listen on them.</summary>
        private WebServer TryStartWebServer(params string[] Prefixes)
        {
            try { return new WebServer(SendResponse, Prefixes); }
            catch (HttpListenerException x) when (x.ErrorCode == 5) { return null; } // access denied: no URL reservation for this user
        }

        /// <summary>
        /// Asks Windows, with one administrator prompt, to let this Windows user (and nobody else) listen on the port from
        /// other devices. Only the netsh command runs as administrator, never the app. Returns whether it was allowed.
        /// </summary>
        private static bool AllowListeningOnPort(int Port)
        {
            if (!MessageBox.Ask($"To accept requests from other devices, Windows must allow the web server to listen on port {Port}.\n\nWindows asks for administrator permission once for this; the app itself keeps running without it. Windows Firewall may also need to allow the port.", "Web server", "Allow other devices to connect?", "Allow", "Only this PC"))
                return false;

            try
            {
                string User = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value; // a SID: digits and dashes only

                ProcessStartInfo Info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), $"http add urlacl url=http://+:{Port}/ sddl=D:(A;;GX;;;{User})")
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using Process Netsh = Process.Start(Info);

                if (Netsh == null || !Netsh.WaitForExit(60000)) return false;

                Program.Logger.Info($"URL reservation for port {Port}: netsh exited with {Netsh.ExitCode}");

                return true; // even if it already existed (netsh then fails), starting again tells whether it works
            }
            catch (System.ComponentModel.Win32Exception) { return false; } // the administrator prompt was declined
        }

        private int CookieRefreshBusy;

        private void StartCookieRefresh()
        {
            AutoCookieRefresh = new System.Timers.Timer(60000 * 5) { Enabled = true };
            AutoCookieRefresh.Elapsed += async (s, e) =>
            {
                if (Interlocked.Exchange(ref CookieRefreshBusy, 1) == 1) return; // the last pass is still going (it waits between accounts)

                try { await CookieRotation.RefreshPass(); }
                catch (Exception x) { Program.Logger.Error($"Automatic sign-in refresh failed: {x.Message}"); }
                finally { Volatile.Write(ref CookieRefreshBusy, 0); }
            };
        }

        /// <summary>Turns the automatic cookie refresh on or off (Settings).</summary>
        public void SetCookieRefresh(bool Enabled)
        {
            if (Enabled && AutoCookieRefresh == null) StartCookieRefresh();
            else if (AutoCookieRefresh != null) AutoCookieRefresh.Enabled = Enabled;
        }

        /// <summary>Multi Roblox's set-up when the window opened; launches wait for it. Done already until then.</summary>
        public static Task MultiRobloxReady { get; private set; } = Task.CompletedTask;

        /// <summary>Things that wait until the main window is on screen, or that the app runs hidden next to the clock.</summary>
        public void OnWindowShown()
        {
            // Taking Multi Roblox can scan every open handle in Windows when a Roblox client is already open, which froze the
            // window just after it appeared (up to 15 seconds at worst). It runs in the background now; launches still wait
            // for it, since they ask the same worker before each start.
            MultiRobloxReady = Task.Run(() =>
            {
                bool Taken;

                try { Taken = UpdateMultiRoblox(); }
                catch (Exception x) { Program.Logger.Error($"Multi Roblox could not be set up: {x}"); return; }

                if (!Taken && !General.Get<bool>("HideRbxAlert"))
                    Ui.Post(() => MessageBox.Show(MultiRobloxBlocked, MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning));
            });

            if (General.Get<bool>("TrimMemoryWhenIdle"))
                MemoryTrimmer.Start();

            Hotkeys.Start();
            ClientMonitor.Start();
            _ = Task.Run(ClientAlerts.LoadSetting); // off the interface's thread: it decrypts the webhook

            Backups.LoadSetting();
            _ = Task.Run(Schedules.Start); // reads the launch presets
            _ = Task.Run(PhoneControl.Start); // off the interface's thread: it reads and decrypts a file; nothing more happens while it is off

            if (AccountControl.Get<bool>("StartOnLaunch"))
                NexusServer.Start();

#if DEBUG
            AppScripts.RunTestScript();
#endif

            Updater.Start();

            LegacyImport.OfferOnFirstRun();
        }

        /// <summary>Saves everything and stops the background services. Called when the main window closes.</summary>
        public void Shutdown()
        {
            Program.Closed = true;
            FrameThrottle.StopAll(); // first: no Roblox may be left paused

            ForgetRemoved();
            FlushAccounts();

            Hotkeys.Stop();
            ClientMonitor.Stop();
            Playtime.Save();
            Schedules.Stop();
            PhoneControl.Stop();
            Backups.Stop();
            ClientAlerts.Stop();
            PcWatch.Stop(); // says goodbye to the server, so closing the app is not reported as the PC going away
            Nexus.NexusServer.SaveStores();
            AntiAfk.Stop(); // first, so a window in the middle of a key press is put back
            WindowCapture.Stop(); // and one that was opened for a screenshot
            PerformanceManager.Shutdown();

            AltManagerWS?.Stop();
            AutoCookieRefresh?.Dispose();

            // Both boxes are saved as they are: an empty Game box means no game is chosen, which is what the next start shows.
            General.Set("SavedFollowUser", State.FollowUser ?? string.Empty);
            General.Set("SavedPlaceId", State.PlaceId ?? string.Empty);

            SaveSettings();
        }

        /// <summary>Applies the Multi Roblox setting (see <see cref="MultiRoblox"/>). False if it is on but could not be set up.</summary>
        public const string MultiRobloxBlocked = "Only one Roblox window can be open at a time for now: Roblox is already running (a window, Roblox in the system tray, or Roblox run as administrator) or another multi-instance tool is holding it. Close Roblox and launch again: the account manager tries again before every launch.";

        public bool UpdateMultiRoblox() => MultiRoblox.Update(General.Get<bool>("EnableMultiRbx"));

        #endregion

        #region Accounts

        public static bool GetUserID(string Username, out long UserId, out RestResponse response)
        {
            RestRequest request = LastValidAccount?.MakeRequest("v1/usernames/users", Method.Post) ?? new RestRequest("v1/usernames/users", Method.Post);
            request.AddJsonBody(new { usernames = new string[] { Username } });

            response = UsersClient.Execute(request);

            if (response.StatusCode == HttpStatusCode.OK && response.Content.TryParseJson(out JObject UserData) && UserData.ContainsKey("data") && UserData["data"].Count() >= 1)
            {
                UserId = UserData["data"]?[0]?["id"].Value<long>() ?? -1;

                return true;
            }

            UserId = -1;

            return false;
        }

        /// <summary>Adds an account from its cookie, or refreshes the cookie of an account that is already in the list. Makes a blocking web request.</summary>
        public static Account AddAccount(string SecurityToken, string Password = "", string AccountJSON = null)
        {
            Account account;

            // A value that can't be a cookie (a pasted line with ";" or ",") is refused by the cookie code with the whole
            // value in its message: only the type is logged
            try { account = new Account(SecurityToken, AccountJSON); }
            catch (System.Net.CookieException) { Program.Logger.Warn("Could not add an account: what was given is not a valid sign-in cookie"); return null; }

            if (!account.Valid) return null;

            if (!General.Get<bool>("SavePasswords")) Password = ""; // Settings > Accounts > Save passwords

            account.Password = Password;

            Account exists;

            lock (ListLock)
            {
                // An imported account is matched by name too, in case the file it came from had no user id for it.
                exists = AccountsList.FirstOrDefault(acc => acc.UserID == account.UserID) ??
                    AccountsList.FirstOrDefault(acc => acc.UserID <= 0 && acc.NeedsLogin && string.Equals(acc.Username, account.Username, StringComparison.OrdinalIgnoreCase));

                if (exists == null) AccountsList.Add(account);
            }

            if (exists != null)
            {
                Account Fresh = account; // what was just signed in to; its values go to the listed account

                account = exists;

                TakeSignIn(exists, Fresh);
            }

            RaiseAccountsChanged();
            SaveAccounts(true);

            return account;
        }

        /// <summary>Gives an account the sign-in of a newer copy of it that isn't kept.</summary>
        private static void TakeSignIn(Account Kept, Account Fresh)
        {
            if (LastValidAccount == Fresh) LastValidAccount = Kept; // requests on Fresh's behalf would use a cookie that is never renewed

            lock (Kept) Kept.SecurityToken = Fresh.SecurityToken; // the one it has now: Roblox may have renewed it while Fresh was made
            if (Fresh.UserID > 0) Kept.UserID = Fresh.UserID; // a copy from a file may not have one
            Kept.Username = Fresh.Username;
            Kept.Valid = true;
            if (!string.IsNullOrEmpty(Fresh.Password) || string.IsNullOrEmpty(Kept.Password)) Kept.Password = Fresh.Password; // signing in again without typing a password keeps the saved one
            Kept.LastUse = DateTime.Now;
            Kept.NotifyChanged();
        }

        /// <summary>Imports every .ROBLOSECURITY cookie found in a piece of text. Returns how many were added.</summary>
        public static int ImportCookies(string Text)
        {
            if (string.IsNullOrEmpty(Text)) return 0;

            int Added = 0;

            // The characters a cookie holds: newer cookies (and "GgIQAQ."-style ones) have dots, dashes and more, which \w stopped at.
            // A dot at the end is the end of a sentence.
            foreach (Match Cookie in Regex.Matches(Text, @"(_\|WARNING:-DO-NOT-SHARE-THIS\.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items\.\|_[A-Za-z0-9._+/=%-]+)"))
                if (AddAccount(Cookie.Value.TrimEnd('.')) != null)
                    Added++;

            return Added;
        }

        /// <summary>Adds accounts transferred from another account manager. Those without a cookie stay in the list as "sign in needed" until their owner signs in.</summary>
        public static void AddImported(List<Account> Imported)
        {
            lock (ListLock)
                AccountsList.AddRange(Imported);

            RaiseAccountsChanged();
            SaveAccounts(true, true);

            if (Imported.Exists(Each => Each.AutoRejoin)) ClientMonitor.LoadSetting(); // from a backup: it may not be looking for crashes yet
        }

        /// <summary>Whether the account is still in the list. Safe from any thread.</summary>
        public static bool IsListed(Account Account)
        {
            lock (ListLock) return AccountsList.Contains(Account);
        }

        /// <summary>Clears every saved password (when "Save passwords" is turned off) and saves at once.</summary>
        public static int ForgetPasswords()
        {
            int Cleared = 0;

            lock (ListLock)
                foreach (Account account in AccountsAndRemoved())
                    if (!string.IsNullOrEmpty(account.Password)) { account.Password = ""; Cleared++; }

            if (Cleared > 0) SaveWithBackup();

            return Cleared;
        }

        /// <summary>Moves accounts to just before (or after) another account in the list, and into its group.</summary>
        public static void MoveAccounts(List<Account> Moved, Account Target, bool After = false)
        {
            if (Target == null || Moved == null || Moved.Count == 0 || Moved.Contains(Target)) return;

            lock (ListLock)
            {
                foreach (Account account in Moved)
                {
                    account.Group = Target.Group;

                    AccountsList.Remove(account);
                }

                int At = AccountsList.IndexOf(Target);

                AccountsList.InsertRange(At < 0 ? AccountsList.Count : At + (After ? 1 : 0), Moved);
            }

            RaiseAccountsChanged();
            SaveAccounts();
        }

        /// <summary>Moves accounts into a group, keeping their place in the list. Used when the group has no other account to place them next to.</summary>
        public static void MoveAccountsToGroup(List<Account> Moved, string Group)
        {
            if (Moved == null || Moved.Count == 0) return;

            lock (ListLock)
                foreach (Account account in Moved)
                    account.Group = Group;

            RaiseAccountsChanged();
            SaveAccounts();
        }

        public static void SortAccountsAlphabetically()
        {
            lock (ListLock)
                AccountsList = AccountsList.OrderByDescending(x => x.Username.All(char.IsDigit)).ThenByDescending(x => x.Username.Any(char.IsLetter)).ThenBy(x => x.Username).ToList();

            RaiseAccountsChanged();
            SaveAccounts();
        }

        /// <summary>
        /// Writes every account in the list, with its cookie, to a file the user chose. Only ever called from the Export button.
        /// CookiesOnly writes one cookie per line (what "From cookies..." takes back) and leaves out accounts that have none;
        /// otherwise the file is JSON with what identifies each account next to its cookie.
        /// Returns how many accounts were written. WithoutCookie is how many in the list are not signed in.
        /// </summary>
        public static int ExportAccounts(string FileName, bool CookiesOnly, out int WithoutCookie)
        {
            Account[] Accounts;

            lock (ListLock)
                Accounts = AccountsList.Where(Account => Account != null).ToArray();

            WithoutCookie = Accounts.Count(Account => Account.NeedsLogin);

            if (CookiesOnly)
            {
                string[] Cookies = Accounts.Where(Account => !Account.NeedsLogin).Select(Account => Account.SecurityToken).ToArray();

                File.WriteAllLines(FileName, Cookies);

                return Cookies.Length;
            }

            File.WriteAllText(FileName, JsonConvert.SerializeObject(Accounts.Select(Account => new
            {
                Account.Username,
                Account.UserID,
                Account.Alias,
                Account.Description,
                Account.Group,
                Cookie = Account.SecurityToken
            }), Newtonsoft.Json.Formatting.Indented));

            return Accounts.Length;
        }

        /// <summary>
        /// Reads back a JSON file written by <see cref="ExportAccounts"/>: an array of { Username, UserID, Alias, Description, Group, Cookie }.
        /// An account already in the list (same user id, or same name when either has no user id) only gets what it is
        /// missing: a cookie when it is not signed in, its user id, and an alias, description or group it does not have yet.
        /// Nothing already here is overwritten. Other accounts are added, signed in when the file has their cookie.
        /// Returns how many were added; Updated is how many already here got something; Shortened names each alias and description
        /// that was too long and had its end cut off (see <see cref="Account.ShortenedNote"/>). Throws <see cref="InvalidDataException"/>
        /// when the file is not such an export (a cookies-only export is read with "From cookies..." instead).
        /// </summary>
        public static int ImportExportedAccounts(string FileName, out int Updated, out List<string> Shortened)
        {
            JArray Entries;

            try { Entries = JArray.Parse(File.ReadAllText(FileName)); }
            catch (JsonException) { throw new InvalidDataException("This is not an account export made by this app. A file with one cookie per line can be imported with \"From cookies...\"."); }

            List<Account> New = new List<Account>();
            Account[] Listed = AccountsSnapshot();

            Updated = 0;
            Shortened = new List<string>();

            foreach (JObject Entry in Entries.OfType<JObject>())
            {
                string Text(string Name) => Entry[Name]?.Type == JTokenType.String ? (string)Entry[Name] : null; // a hand-edited file may hold anything

                string Username = Text("Username")?.Trim();
                long UserId = Entry["UserID"]?.Type == JTokenType.Integer ? Entry.Value<long>("UserID") : 0;
                string Alias = Text("Alias") ?? string.Empty;
                string Description = Text("Description") ?? string.Empty;
                string Group = Text("Group");
                string Cookie = Text("Cookie")?.Trim();

                if (string.IsNullOrEmpty(Username) && UserId <= 0) continue;

                bool Same(Account Other) => UserId > 0 && Other.UserID > 0
                    ? Other.UserID == UserId
                    : !string.IsNullOrEmpty(Username) && string.Equals(Other.Username, Username, StringComparison.OrdinalIgnoreCase);

                if (Listed.FirstOrDefault(Same) is Account Existing)
                {
                    bool Changed = false;

                    if (Existing.NeedsLogin && !string.IsNullOrEmpty(Cookie))
                    {
                        lock (Existing) Existing.SecurityToken = Cookie;
                        Existing.Valid = true;
                        Changed = true;
                    }

                    if (Existing.UserID <= 0 && UserId > 0) { Existing.UserID = UserId; Changed = true; }
                    if (string.IsNullOrEmpty(Existing.Alias) && Alias.Length > 0) { Existing.ImportTexts(Alias, null, Shortened); Changed = true; }
                    if (string.IsNullOrEmpty(Existing.Description) && Description.Length > 0) { Existing.ImportTexts(null, Description, Shortened); Changed = true; }
                    if ((string.IsNullOrEmpty(Existing.Group) || Existing.Group == "Default") && !string.IsNullOrEmpty(Group) && Group != "Default") { Existing.Group = Group; Changed = true; }

                    if (Changed)
                    {
                        Existing.NotifyChanged();
                        Updated++;
                    }

                    continue;
                }

                if (string.IsNullOrEmpty(Username) || New.Any(Same)) continue; // a name is needed to show it; a second copy in the file adds nothing

                Account Created = new Account
                {
                    Valid = true,
                    Username = Username,
                    UserID = UserId,
                    Group = string.IsNullOrEmpty(Group) ? "Default" : Group,
                    SecurityToken = string.IsNullOrEmpty(Cookie) ? null : Cookie
                };

                Created.ImportTexts(Alias, Description, Shortened);

                New.Add(Created);
            }

            if (New.Count > 0) AddImported(New);
            else if (Updated > 0) RaiseAccountsChanged();

            if (Updated > 0) SaveAccounts(true);

            return New.Count;
        }

        /// <summary>Writes a text file with everything known about each account into AccountDumps and opens it.</summary>
        public static void DumpDetails(IEnumerable<Account> Accounts)
        {
            string Folder = Path.Combine(Program.DataFolder, "AccountDumps");

            Directory.CreateDirectory(Folder);

            foreach (Account Account in Accounts.ToList())
            {
                Task.Run(async () =>
                {
                    try
                    {
                        var UserInfo = await Account.GetUserInfo();
                        double AccountAge = -1;

                        if (DateTime.TryParse(UserInfo["created"].Value<string>(), out DateTime CreationTime))
                            AccountAge = (DateTime.UtcNow - CreationTime).TotalDays;

                        StringBuilder builder = new StringBuilder();

                        builder.AppendLine($"Username: {Account.Username}");
                        builder.AppendLine($"UserId: {Account.UserID}");
                        builder.AppendLine($"Robux: {await Account.GetRobux()}");
                        builder.AppendLine($"Account Age: {(AccountAge >= 0 ? $"{AccountAge:F1}" : "UNKNOWN")}");
                        builder.AppendLine($"Email Status: {await Account.GetEmailJSON()}");
                        builder.AppendLine($"User Info: {UserInfo}");
                        builder.AppendLine($"Fields: {JsonConvert.SerializeObject(Account.Fields)}");

                        string FileName = Path.Combine(Folder, string.Join("_", Account.Username.Split(Path.GetInvalidFileNameChars())) + ".txt");

                        File.WriteAllText(FileName, builder.ToString());

                        Utilities.OpenUrl(FileName);
                    }
                    catch (Exception x) { Program.Logger.Error($"Failed to dump details of {Account.Username}: {x.Message}"); }
                });
            }
        }

        #endregion

        #region Launching

        // The launching itself (the queue, its progress and the choice of a shared server) is in AccountManager.Launch.cs.

        /// <summary>Joins the place in the launch panel with every selected account.</summary>
        public void JoinServer()
        {
            string PlaceText = State.PlaceId ?? string.Empty, JobText = State.JobId ?? string.Empty;
            string Destination = long.TryParse(PlaceText.Trim(), out _) ? State.PlaceName : null;

            string LinkPlace = LaunchLink.FindGamesPlaceText(PlaceText); // idiotproofing: a game link pasted into the Place ID box

            if (PlaceText.Contains("privateServerLinkCode") && LinkPlace != null)
                JobText = PlaceText;

            Game G = FindRecentGame(PlaceText); // a recent game picked by name

            if (G != null)
            {
                PlaceText = G.Details.placeId.ToString();
                if (!G.HasUnknownName) Destination = G.Details.name;
            }

            PlaceText = LinkPlace ?? Regex.Replace(PlaceText, "[^0-9]", "");

            State.JobId = JobText;
            State.PlaceId = PlaceText;

            if (!long.TryParse(PlaceText, out long PlaceId) || PlaceId <= 0)
            {
                MessageBox.Show("Choose a game first: paste a game link from your browser into the Game box, or find a game on the Servers page (Games tab).", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Launch(SelectedAccounts, PlaceId, JobText, Destination, true);
        }

        /// <summary>Follows the user named in the launch panel into their game with every selected account.</summary>
        public async Task FollowUser()
        {
            string Target = State.FollowUser;

            if (string.IsNullOrWhiteSpace(Target)) return;

            DateTime Asked = Resume();
            RestResponse Response = null;
            long UserId = -1;

            Target = Target.Trim();

            if (!await Task.Run(() => GetUserID(Target, out UserId, out Response)))
            {
                MessageBox.Show(Response?.StatusCode == HttpStatusCode.OK
                    ? $"Could not find a Roblox user named \"{Target}\"."
                    : $"[{Response?.StatusCode} {Response?.StatusDescription}] Failed to get UserId: {Response?.Content}");
                return;
            }

            List<Account> Targets = SelectedAccounts.ToList();

            // Roblox only tells signed-in accounts where someone is, and tells a friend more than a stranger,
            // so ask as one of the accounts that is about to follow.
            Account Viewer = Targets.FirstOrDefault(acc => !acc.NeedsLogin) ?? LastValidAccount;

            // Presence hides the game from non-friends and from anyone the user's privacy settings exclude, even when their
            // joins are on, so warn only when Roblox's join service says the follow would fail (or, if it can't be asked,
            // when presence doesn't show them in a game).
            var (Joinable, Reason) = await Presence.CanFollow(UserId, Viewer);

            if (Joinable != true && Reason != null &&
                !Utilities.YesNoPrompt("Warning", Joinable == false ? $"Roblox says this user can't be followed right now: {Reason}" : Reason, "Do you want to attempt to join anyways?")) return;

            foreach (Account Each in Targets) Each.LaunchedByUserAt = DateTime.UtcNow;

            if (Targets.Count > 0)
                await Task.Run(() => RunLaunch(Targets, UserId, string.Empty, true, false, false, Target, Asked));
        }

        #endregion

        #region Recent games

        private static Task RecentGamesLoad = Task.CompletedTask;

        /// <summary>The text a recent game is listed by: its name, or its place id when the name is unknown or has no plain letters.</summary>
        public static string RecentGameLabel(Game G)
        {
            GameDetails D = G?.Details;

            if (D == null || D.placeId <= 0) return null;

            string Name = D.filteredName?.Trim();

            return string.IsNullOrEmpty(Name) || G.HasUnknownName ? D.placeId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Name;
        }

        /// <summary>The recent games, newest first, one per place.</summary>
        public static Game[] RecentGamesNewestFirst()
        {
            Game[] Recent;

            lock (RecentGames) Recent = RecentGames.ToArray();

            return Recent.Reverse().Where(Each => Each?.Details != null && Each.Details.placeId > 0).GroupBy(Each => Each.Details.placeId).Select(Same => Same.First()).ToArray();
        }

        /// <summary>The recent game that the place box text was picked from, if any.</summary>
        public static Game FindRecentGame(string Text)
        {
            Text = Text?.Trim();

            if (string.IsNullOrEmpty(Text)) return null;

            return RecentGamesNewestFirst().FirstOrDefault(Each => RecentGameLabel(Each) == Text);
        }

        private static async Task LoadRecentGames()
        {
            if (!File.Exists(RecentGamesFilePath)) return;

            List<Game> Saved;

            try { Saved = JsonConvert.DeserializeObject<List<Game>>(File.ReadAllText(RecentGamesFilePath)) ?? new List<Game>(); }
            catch (Exception x) { Program.Logger.Error($"Failed to load recent games: {x.Message}"); return; }

            Saved.RemoveAll(Each => Each?.Details == null || Each.Details.placeId <= 0);

            lock (RecentGames)
            {
                // Games joined while the file was being read are newer than everything in it.
                List<Game> JoinedMeanwhile = RecentGames.ToList();

                RecentGames.Clear();

                foreach (Game Each in Saved)
                    if (!RecentGames.Concat(JoinedMeanwhile).Any(Other => Other?.Details?.placeId == Each.Details.placeId))
                        RecentGames.Add(Each);

                RecentGames.AddRange(JoinedMeanwhile);

                TrimRecentGames();
            }

            RecentGamesChanged?.Invoke();

            // Games saved before their names were found (for example while images were turned off) are looked up again.
            bool Renamed = false;

            foreach (Game Each in RecentGamesNewestFirst().Where(Each => Each.HasUnknownName))
            {
                try { Renamed |= await Each.RefreshDetails(); }
                catch (Exception x) { Program.Logger.Error($"Could not look up recent game {Each.Details?.placeId}: {x.Message}"); }
            }

            if (Renamed)
            {
                RecentGamesChanged?.Invoke();
                SaveRecentGames();
            }
        }

        private static void TrimRecentGames() // call with RecentGames locked
        {
            int Max = Math.Max(1, General.Get<int>("MaxRecentGames"));

            while (RecentGames.Count > Max)
                RecentGames.RemoveAt(0);
        }

        private static void SaveRecentGames()
        {
            try
            {
                string Json;

                lock (RecentGames) Json = JsonConvert.SerializeObject(RecentGames);

                lock (rgSaveLock)
                    File.WriteAllText(RecentGamesFilePath, Json);

                SaveProblems.Saved("the recent games");
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save recent games: {x.Message}");
                SaveProblems.Failed("the recent games", x.Message, SaveRecentGames);
            }
        }

        private static async Task AddRecentGame(Game RG)
        {
            try
            {
                await RG.WaitForDetails();

                if (RG.Details == null || RG.Details.placeId <= 0) return;

                try { await RecentGamesLoad; } catch { } // so saving cannot overwrite the file before it was read

                lock (RecentGames)
                {
                    Game Previous = RecentGames.LastOrDefault(g => g?.Details?.placeId == RG.Details.placeId);

                    // A failed lookup must not throw away the name an earlier visit found.
                    if (RG.HasUnknownName && Previous != null && !Previous.HasUnknownName)
                        RG.Details = Previous.Details;

                    RecentGames.RemoveAll(g => g?.Details?.placeId == RG.Details.placeId);
                    RecentGames.Add(RG);

                    TrimRecentGames();
                }

                RecentGamesChanged?.Invoke();

                SaveRecentGames();
            }
            catch (Exception x) { Program.Logger.Error($"Failed to add a recent game: {x.Message}"); }
        }

        #endregion
    }

    /// <summary>
    /// The launch panel's contents: where to join and who to follow.
    /// Other pages set these (picking a server or a favourite fills in the place and job) and the Accounts page shows them.
    /// </summary>
    public sealed class LaunchState : INotifyPropertyChanged
    {
        private string _PlaceId = string.Empty, _JobId = string.Empty, _FollowUser = string.Empty, _PlaceName = string.Empty;
        private CancellationTokenSource NameLookup;

        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        /// <summary>A place id, a game link, or the name of a recent game. It is tidied into a plain id when joining.</summary>
        public string PlaceId
        {
            get => _PlaceId;
            set
            {
                value ??= string.Empty;

                if (_PlaceId == value) return;

                _PlaceId = value;

                Changed(nameof(PlaceId));
                LookUpPlaceName(value);
            }
        }

        /// <summary>A server's job id, "VIP:" plus an access code, or a private server link.</summary>
        public string JobId
        {
            get => _JobId;
            set { value ??= string.Empty; if (_JobId == value) return; _JobId = value; Changed(nameof(JobId)); }
        }

        public string FollowUser
        {
            get => _FollowUser;
            set { value ??= string.Empty; if (_FollowUser == value) return; _FollowUser = value; Changed(nameof(FollowUser)); }
        }

        /// <summary>The name of the place in <see cref="PlaceId"/>, once it has been looked up.</summary>
        public string PlaceName
        {
            get => _PlaceName;
            private set { if (_PlaceName == value) return; _PlaceName = value; Changed(nameof(PlaceName)); }
        }

        /// <summary>Pick a random server every time Join is pressed with an empty job id.</summary>
        public bool ShuffleJobId
        {
            get => AccountManager.ShuffleJobID;
            set
            {
                if (AccountManager.ShuffleJobID == value) return;

                AccountManager.ShuffleJobID = value;
                AccountManager.General.Set("ShuffleJobId", value ? "true" : "false");
                AccountManager.SaveSettings();

                Changed(nameof(ShuffleJobId));
            }
        }

        /// <summary>
        /// Several accounts launched without a job id all go to one server that has room for them,
        /// instead of each landing wherever Roblox puts it.
        /// </summary>
        public bool SameServer
        {
            get => AccountManager.General == null || !AccountManager.General.Exists("LaunchSameServer") || AccountManager.General.Get<bool>("LaunchSameServer");
            set
            {
                if (SameServer == value) return;

                AccountManager.General.Set("LaunchSameServer", value ? "true" : "false");
                AccountManager.SaveSettings();

                Changed(nameof(SameServer));
            }
        }

        /// <summary>The place in <see cref="PlaceId"/> as a number, whether it was typed as an id, a game link or the name of a recent game.</summary>
        public bool TryGetPlace(out long Place)
        {
            string Text = (_PlaceId ?? string.Empty).Trim();

            if (long.TryParse(Text, out Place)) return true;

            if (long.TryParse(LaunchLink.FindGamesPlaceText(Text), out Place)) return true;

            Game Recent = AccountManager.FindRecentGame(Text);

            Place = Recent?.Details?.placeId ?? 0;

            return Place > 0;
        }

        public bool HideUsernames
        {
            get => AccountManager.General != null && AccountManager.General.Get<bool>("HideUsernames");
            set
            {
                if (HideUsernames == value) return;

                AccountManager.General.Set("HideUsernames", value ? "true" : "false");
                WindowNames.LoadSetting();
                HiddenNames.LoadSetting();

                Changed(nameof(HideUsernames));
            }
        }

        internal void Load()
        {
            PlaceId = AccountManager.General.Exists("SavedPlaceId") ? AccountManager.General.Get("SavedPlaceId") : string.Empty; // a new install starts with no game chosen
            FollowUser = AccountManager.General.Exists("SavedFollowUser") ? AccountManager.General.Get("SavedFollowUser") : string.Empty;
        }

        // Looks the place's name up a moment after typing stops, so a burst of keystrokes makes one request.
        private async void LookUpPlaceName(string Text)
        {
            NameLookup?.Cancel();

            PlaceName = string.Empty; // the name on screen belonged to the place that was here before

            if (AccountManager.EconClient == null || !long.TryParse(Text, out long PlaceId)) return;

            CancellationTokenSource Mine = NameLookup = new CancellationTokenSource();

            try
            {
                await Task.Delay(600, Mine.Token);

                string Found = await RobloxPlaces.GetName(PlaceId, Mine.Token);

                if (Mine.IsCancellationRequested) return;

                PlaceName = Found;
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Failed to look up place {PlaceId}: {x.Message}"); }
            finally
            {
                if (ReferenceEquals(NameLookup, Mine)) NameLookup = null;

                Mine.Dispose();
            }
        }
    }
}
