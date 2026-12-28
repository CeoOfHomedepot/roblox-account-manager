using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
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

        /// <summary>Every account, in the order the user gave them. Changed under ListLock; other threads read <see cref="AccountsSnapshot"/>.</summary>
        public static List<Account> ListedAccounts = new();

        /// <summary>What is selected on the Accounts page.</summary>
        public static List<Account> PickedAccounts = new();

        /// <summary>The selected account, or null when none or several are.</summary>
        public static Account PickedAccount;

        /// <summary>For what only a signed-in account may ask Roblox, whichever one it is.</summary>
        public static Account AnySignedIn;

        /// <summary>The recent games, oldest first. It is its own lock.</summary>
        public static List<RecentGame> LatestGames = new();

        // One for each Roblox site, made in Start
        public static RestClient MainClient, AvatarClient, FriendsClient, UsersClient, AuthClient, EconClient, AccountClient, GameJoinClient, Web13Client, ApisClient;

        /// <summary>What the Accounts page's launch panel currently holds. Bind to it, or set it from other pages.</summary>
        public static LaunchState State { get; } = new LaunchState();

        /// <summary>Launches say that they come from another place of the same game (a Developer setting, for this session only).</summary>
        public static bool IsTeleport;

        /// <summary>Accounts launched without a job id each go to a server picked at random.</summary>
        public static bool ShuffleJobID;

        public const string DefaultRegionFormat = "<city>, <countryCode>";
        public const string DefaultRegionLookup = "https://ipwho.is/<ip>";

        /// <summary>RAMSettings.ini. The sections below are parts of it, see <see cref="LoadSettings"/>.</summary>
        public static SettingsStore AppSettings;
        public static SettingsGroup General, Developer, WebServer, AccountControl, Watcher, Prompts;
        public static SettingsGroup Alerts;

        /// <summary>The account list changed shape: accounts were added, removed, reordered or regrouped. May be raised on any thread.</summary>
        public static event Action AccountsChanged;

        /// <summary>The recent games list changed. May be raised on any thread.</summary>
        public static event Action RecentGamesChanged;

        /// <summary>Renews the accounts' sign-ins every now and then. Null until it was turned on.</summary>
        public static System.Timers.Timer RenewalTimer { get; private set; }

        private static readonly long AppStarted = Environment.TickCount64;

        private static readonly string RecentGamesPath = Path.Combine(Program.DataFolder, "RecentGames.json");
        private static readonly object RecentGamesFile = new object(); // held while the file is written
        private readonly static object ListLock = new object(); // held while the account list is added to, removed from or replaced

        /// <summary>A copy of the account list, safe to make from any thread.</summary>
        internal static Account[] AccountsSnapshot() { lock (ListLock) return ListedAccounts?.ToArray() ?? Array.Empty<Account>(); }

        private LocalWebServer AltManagerWS;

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

        /// <summary>Whether Settings shows its Developer tab and the settings few people need (see SettingsPage.ShowWhatApplies).</summary>
        public const string ShowAdvancedSettingsKey = "ShowAdvancedSettings";

        private const string SettingsPath = "RAMSettings.ini";

        /// <summary>Saves RAMSettings.ini. When that fails the main window says so, and the settings stay as they are until the app closes.</summary>
        private const string SettingsProblem = "your settings"; // as SaveProblems knows it

        public static void SaveSettings()
        {
            const string What = SettingsProblem;

            try
            {
                AppSettings.SaveAs(SettingsPath);
                SaveProblems.Saved(What);
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Failed to save the settings: {x.Message}");
                SaveProblems.Failed(What, x.Message, SaveSettings);
            }
        }

        #region Start-up and shutdown

        /// <summary>
        /// Reads RAMSettings.ini and adds every setting it does not have yet; what is in it stays as the user left it.
        /// Shows nothing: there is no interface yet when it is called.
        /// </summary>
        public static void LoadSettings()
        {
            bool UsedBefore = File.Exists(Path.Combine(Program.DataFolder, SettingsPath));
            bool UsedAccountControl = UsedBefore || File.Exists(Path.Combine(Program.DataFolder, "AccountControlData.json"));

            AppSettings = UsedBefore ? SettingsStore.Open(SettingsPath) : new SettingsStore();

            // In the order a new file has them
            SettingsGroup[] Parts = new[] { "General", "Developer", "WebServer", "AccountControl", "Watcher", "Prompts", "Alerts" }.Select(Name => AppSettings.Group(Name)).ToArray();

            (General, Developer, WebServer, AccountControl, Watcher, Prompts, Alerts) = (Parts[0], Parts[1], Parts[2], Parts[3], Parts[4], Parts[5], Parts[6]);

            AddGeneralSettings(UsedBefore, UsedAccountControl);

            foreach (string Kind in new[] { ClientAlerts.CrashKey, ClientAlerts.DisconnectKey, ClientAlerts.ClosedKey, ClientAlerts.SignedOutKey }) AddSetting(Alerts, Kind, true);
            AddSetting(Alerts, PcWatch.SettingKey, false); // off until asked for: it gives the webhook to our server
            AddSetting(Alerts, PcWatch.MinutesKey, PcWatch.DefaultMinutes);

            AddSetting(Developer, "DevMode", false);
            AddSetting(Developer, "EnableWebServer", false);

            // Everything the web server can give away stays off until the user turns it on
            AddSetting(WebServer, "WebServerPort", 7963);
            foreach (string Permission in new[] { "AllowGetCookie", "AllowGetAccounts", "AllowLaunchAccount", "AllowAccountEditing" }) AddSetting(WebServer, Permission, false);
            AddSetting(WebServer, "AllowExternalConnections", false);

            AddSetting(AccountControl, "AllowExternalConnections", false);
            AddSetting(AccountControl, "RelaunchDelay", 60);
            AddSetting(AccountControl, "LauncherDelayNumber", 9);
            AddSetting(AccountControl, "HivePort", 5242);

            WindowNames.LoadSetting();
            HiddenNames.LoadSetting();
            AntiAfk.LoadSetting();
            GifPlayer.LoadSetting();
            Playtime.LoadSetting();
        }

        private static void AddSetting(SettingsGroup Section, string Name, string Value, string Comment = null)
        {
            if (!Section.Has(Name)) Section.Set(Name, Value, Comment);
        }

        private static void AddSetting(SettingsGroup Section, string Name, bool Value, string Comment = null) => AddSetting(Section, Name, Value ? "true" : "false", Comment);
        private static void AddSetting(SettingsGroup Section, string Name, int Value, string Comment = null) => AddSetting(Section, Name, Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Comment);

        // In the order a new file has them
        private static void AddGeneralSettings(bool UsedBefore, bool UsedAccountControl)
        {
            void Add(string Name, string Value, string Comment = null) => AddSetting(General, Name, Value, Comment);
            void Switch(string Name, bool On, string Comment = null) => AddSetting(General, Name, On, Comment);
            void Number(string Name, int Value, string Comment = null) => AddSetting(General, Name, Value, Comment);

            Number("AccountJoinDelay", 8);
            Switch("AsyncJoin", false);

            // These mean nothing to somebody new, but nobody may lose a page they already use
            Switch(ShowAccountControlKey, UsedAccountControl, "Show the Account Control page in the sidebar");
            Switch(ShowAdvancedSettingsKey, UsedBefore, "Show the Developer tab and the advanced settings in Settings");
            Switch(Welcome.SettingKey, Welcome.FirstSetting(UsedBefore), "Show somebody new the first steps, until a game has been launched or they are skipped");

            Switch("EnableMultiRbx", true, "Let more than one Roblox window be open at the same time"); // it is why people get the app
            Number("LaunchBatchSize", 0); // 0 or 1: no batches
            Number("LaunchBatchPause", 30);
            Switch("DisableAgingAlert", false);
            Switch("SavePasswords", UsedBefore); // somebody new chooses it; whoever had it keeps it

            // The comment is written every time: older versions saved one that points to another website
            const string RegionFormat = "ServerRegionFormat";
            General.Set(RegionFormat, General.Get(RegionFormat) is string Format && !string.IsNullOrWhiteSpace(Format) ? Format : DefaultRegionFormat, "Visit https://ipwho.is to see available format options");

            Switch("CacheWarning", true);
            Switch("ShuffleChoosesLowestServer", false);
            Number("ShufflePageCount", 5);

            // Without a row in Settings, so the file is the only place that explains them
            Switch("UseProxies", false, "Browser windows use the first working proxy listed in proxies.txt next to the app");
            Number("ProxyTimeout", 3000, "How long each proxy gets to answer when it is tested, in milliseconds");
            Number("ProxyTestLimit", 10, "How many proxies from proxies.txt are tested before giving up");

            // The default of older versions, over plain http: anyone on the network could read and change the answers
            const string RegionLookup = "IPApiLink";
            if (General.Get(RegionLookup) == "http://ip-api.com/json/<ip>") General.Set(RegionLookup, DefaultRegionLookup);
            else Add(RegionLookup, DefaultRegionLookup);

            Switch("AutoCookieRefresh", true);
            Switch("AutoCloseLastProcess", true);
            Switch(RobloxBackground.SettingKey, true, "Turn off Roblox's own \"run in the background\" and \"start with Windows\" options before each launch");
            Switch("ShowPresence", true);
            Switch(TrayIcon.ShowKey, true, "Show the app's icon next to the clock");
            Switch(TrayIcon.CloseToTrayKey, false, "Closing the window hides it; the app keeps running next to the clock");
            Switch(TrayIcon.StartHiddenKey, false, "When Windows starts the app, it stays next to the clock instead of opening its window");
            Switch(Notifier.SettingKey, true, "Windows notifications while you are not looking at the app (they need the icon next to the clock)");
            Switch(WindowNames.SettingKey, false); // some macros look for a window called exactly "Roblox"
            Switch(AntiAfk.SettingKey, false, "Keep idle Roblox accounts from being kicked after 20 minutes");
            Number(AntiAfk.MinutesKey, AntiAfk.DefaultMinutes);
            Add(AntiAfk.KeyKey, nameof(AntiAfk.NudgeKey.Camera), "Camera (turn the camera a little and back) or Jump");
            Switch(AntiAfk.UseScriptKey, true, "Accounts connected to Account Control keep themselves awake from inside the game");
            Switch("HardwareRendering", false, "Draw the interface with the graphics card: smoother, but uses roughly 25 MB more memory");
            Add("Theme", "Dark", "Dark, Light or System (follow Windows)");
            Add(GifPlayer.SettingKey, GifPlayer.InUse, "When GIFs in themes and widgets move: InUse (while the account manager is the window in use), Always or Never");
            Switch("LaunchSameServer", true, "When several accounts are launched without a Job ID, send them all to one server that has room for them");
            Switch("AutoUpdate", true, "Download new versions in the background and install them when the app closes");
            Switch(ClientMonitor.KeepAwakeKey, false, "Keep the PC from going to sleep while a Roblox game is open");
            Switch(Playtime.SettingKey, true, "Count how long each account has a game open (kept in Playtime.json, and in backups)");
            Switch(UserCount.SettingKey, true, "Count this copy in the anonymous total of people using the app. Sends a random number and the app version, nothing else");
        }

        /// <summary>
        /// Loads the accounts and starts the background services. Call once, after <see cref="LoadSettings"/> and before the main window opens.
        /// Returns false if the app should close instead (the unlock prompt for an old password-locked file was cancelled).
        /// </summary>
        public static bool Start()
        {
            Instance = new AccountManager();

            AppDomain.CurrentDomain.ProcessExit += (s, e) => { FlushAccounts(); Playtime.Save(); Hive.HiveServer.SaveStores(); PcWatch.Stop(); }; // covers Environment.Exit paths that skip the normal shutdown

            PerformanceManager.Start();
            AntiAfk.Start();

            // All of them save the renewed cookies that Roblox sends with an answer now and then
            MainClient = CookieRotation.Client("https://www.roblox.com/");
            AvatarClient = CookieRotation.Client("https://avatar.roblox.com/");
            AuthClient = SignInClient("https://auth.roblox.com/");
            EconClient = CookieRotation.Client("https://economy.roblox.com/");
            AccountClient = SignInClient("https://accountsettings.roblox.com/");
            UsersClient = CookieRotation.Client("https://users.roblox.com");
            FriendsClient = CookieRotation.Client("https://friends.roblox.com");
            Web13Client = CookieRotation.Client("https://web.roblox.com/");
            ApisClient = CookieRotation.Client("https://apis.roblox.com/");

            RestClientOptions AsRoblox = CookieRotation.Options("https://gamejoin.roblox.com/");

            AsRoblox.UserAgent = "Roblox/WinInet"; // this one only answers the game itself
            GameJoinClient = new RestClient(AsRoblox);

            if (WebPassword.Seal()) SaveSettings();

            ServerList.Start();
            WatcherControl.Start();

            if (!LoadAccounts()) return false; // also without an account file: there may be a backup of it

            Welcome.AccountsLoaded();

            ShuffleJobID = General.Get<bool>("ShuffleJobId");

            State.Load();

            Instance.StartWebServer();

            UserCount.Start(); // before the save: it may make or forget its random number

            SaveSettings();

            RecentGamesLoad = Task.Run(LoadRecentGames);

            Instance.SetCookieRefresh(General.Get<bool>("AutoCookieRefresh"));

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

                if (Allowed("AllowExternalConnections"))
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
                AltManagerWS ??= TryStartWebServer(ThisPC) ?? TryStartWebServer(EveryAddress) ?? new LocalWebServer(AnswerWebRequest, ThisPC);
            }
            catch (Exception x) { MessageBox.Show($"Failed to start webserver!\n\n{x}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        /// <summary>Starts the web server on these addresses, or returns null if Windows does not allow this app to listen on them.</summary>
        private LocalWebServer TryStartWebServer(params string[] Prefixes)
        {
            try { return new LocalWebServer(AnswerWebRequest, Prefixes); }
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

        private int RefreshingCookies;

        private async void RenewSignIns(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (Interlocked.Exchange(ref RefreshingCookies, 1) == 1) return; // the last pass is still busy: it waits between accounts

            try { await CookieRotation.RefreshPass(); }
            catch (Exception x) { Program.Logger.Error($"The automatic sign-in refresh failed: {x.Message}"); }
            finally { Volatile.Write(ref RefreshingCookies, 0); }
        }

        /// <summary>Turns the automatic cookie refresh on or off (at the start, and in Settings).</summary>
        public void SetCookieRefresh(bool On)
        {
            if (RenewalTimer == null)
            {
                if (!On) return;

                RenewalTimer = new System.Timers.Timer(TimeSpan.FromMinutes(5));
                RenewalTimer.Elapsed += RenewSignIns;
            }

            RenewalTimer.Enabled = On;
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

                if (!Taken) Ui.Post(Questions.TellMultiRobloxBlocked);
            });

            MemoryTrimmer.Start();

            Hotkeys.Start();
            ClientMonitor.Start();
            _ = Task.Run(ClientAlerts.LoadSetting); // off the interface's thread: it decrypts the webhook

            Backups.LoadSetting();
            _ = Task.Run(Schedules.Start); // reads the launch presets
            _ = Task.Run(PhoneControl.Start); // off the interface's thread: it reads and decrypts a file; nothing more happens while it is off

            bool Once = AccountControl.Get<bool>(ControlOnceKey);

            if (Once)
            {
                AccountControl.Remove(ControlOnceKey);
                SaveSettings();
            }

            if (AccountControl.Get<bool>("StartOnLaunch"))
                HiveServer.Start();
            else if (Once)
                HiveServer.Start(Quiet: true); // nobody may be there to close a message

#if DEBUG
            AppScripts.RunTestScript();
#endif

            Updater.Start();

            LegacyImport.OfferOnFirstRun();
        }

        /// <summary>For the two sites that are sent passwords: a redirect does not take what was sent along to another address.</summary>
        private static RestClient SignInClient(string Site)
        {
            RestClientOptions Options = CookieRotation.Options(Site);

            Options.RedirectOptions.ForwardBody = false;

            return new RestClient(Options);
        }

        /// <summary>Account Control was running when the app restarted by itself (Updater.RestartToInstall), so it starts again, once.</summary>
        internal const string ControlOnceKey = "StartOnce";

        /// <summary>Saves everything and stops the background services. Called when the main window closes.</summary>
        public void Shutdown()
        {
            Program.Closed = true;
            FrameThrottle.StopAll(); // before the rest: no Roblox may be left paused

            AltManagerWS?.ShutDown(); // and scripts can't ask for a launch any more
            StopLaunching();    // the rest takes some seconds, in which it would start more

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
            Hive.HiveServer.SaveStores();
            AntiAfk.Stop(); // first, so a window in the middle of a key press is put back
            WindowCapture.Stop(); // and one that was opened for a screenshot
            PerformanceManager.Shutdown();

            RenewalTimer?.Dispose();

            // An empty one is removed, and its box is then empty at the next start too
            General.Set("SavedFollowUser", State.FollowUser);
            General.Set("SavedPlaceId", State.PlaceId);

            SaveSettings();
        }

        /// <summary>Applies the Multi Roblox setting (see <see cref="MultiRoblox"/>). False if it is on but could not be set up.</summary>
        public const string MultiRobloxBlocked = "Only one Roblox window can be open at a time for now: Roblox is already running (a window, Roblox in the system tray, or Roblox run as administrator) or another multi-instance tool is holding it. Close Roblox and launch again: the account manager tries again before every launch.";

        public bool UpdateMultiRoblox() => MultiRoblox.Update(General.Get<bool>("EnableMultiRbx"));

        #endregion

        #region Accounts

        /// <summary>
        /// The user id that belongs to a name, or -1. Blocking. Answer is what Roblox said: it tells why when there is no id.
        /// </summary>
        public static (long Id, RestResponse Answer) FindUserId(string Name)
        {
            const string Address = "https://users.roblox.com/v1/usernames/users";

            RestRequest Request = null;

            try { Request = AnySignedIn?.MakeRequest(Address, Method.Post); }
            catch (CookieException) { } // its saved cookie is damaged; a stranger may ask this as well

            Request ??= new RestRequest(Address, Method.Post);

            RestResponse Answer = UsersClient.Execute(Request.AddJsonBody(new { usernames = new[] { Name } }));
            JToken User = Answer.StatusCode == HttpStatusCode.OK && Tools.TryParseJson(Answer.Content, out JToken Read) && (Read as JObject)?["data"] is JArray { Count: > 0 } Users ? Users[0] : null;

            return (long.TryParse((User as JObject)?["id"]?.ToString(), out long Id) ? Id : -1, Answer);
        }

        /// <summary>
        /// Signs an account in with a cookie: adds it, or gives the one that is listed already its new sign-in. Returns the account
        /// in the list, or null when the cookie is no good. Blocking: without Details (see <see cref="Account.FromCookie"/>) it asks Roblox.
        /// </summary>
        public static Account AddByCookie(string Cookie, string Password = "", string Details = null)
        {
            if (string.IsNullOrWhiteSpace(Cookie)) return null;

            Account Fresh;

            try { Fresh = Account.FromCookie(Cookie, Details); }
            catch (CookieException)
            {
                Program.Logger.Warn("An account was not added: that was not a valid cookie"); // without the exception, which can quote it

                return null;
            }

            if (!Fresh.SignInWorked) return null;

            Fresh.Password = General.Get<bool>("SavePasswords") ? Password : string.Empty;

            Account Kept;

            lock (ListLock) // looking and adding in one go, or two at once could both add it
            {
                Kept = ListedAccounts.Find(Each => Each.RobloxId == Fresh.RobloxId)
                    ?? ListedAccounts.Find(Each => Each.RobloxId <= 0 && Each.NeedsLogin && string.Equals(Each.Username, Fresh.Username, StringComparison.OrdinalIgnoreCase)); // imported by name

                if (Kept == null)
                {
                    Fresh.Group = UI.AccountGroups.Find(Fresh.Group) ?? Fresh.Group; // the default group may have a number in front
                    ListedAccounts.Add(Fresh);
                }
            }

            if (Kept != null) TakeSignIn(Kept, Fresh);

            RaiseAccountsChanged();
            RequestSave(true);

            return Kept ?? Fresh;
        }

        /// <summary>Gives an account the sign-in of a newer copy of it that isn't kept.</summary>
        private static void TakeSignIn(Account Kept, Account Fresh)
        {
            if (AnySignedIn == Fresh) AnySignedIn = Kept; // requests on Fresh's behalf would use a cookie that is never renewed

            lock (Kept) Kept.SignInCookie = Fresh.SignInCookie; // the one it has now: Roblox may have renewed it while Fresh was made
            if (Fresh.RobloxId > 0) Kept.RobloxId = Fresh.RobloxId; // a copy from a file may not have one
            Kept.Username = Fresh.Username;
            Kept.SignInWorked = true;
            if (!string.IsNullOrEmpty(Fresh.Password) || string.IsNullOrEmpty(Kept.Password)) Kept.Password = Fresh.Password; // signing in again without typing a password keeps the saved one
            Kept.LastUse = DateTime.Now;
            Kept.NotifyChanged();
        }

        // The last character is never a dot: that one ends the sentence the cookie stands in
        private static readonly Regex CookieInText = new Regex(
            Regex.Escape("_|WARNING:-DO-NOT-SHARE-THIS.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items.|_") + "[A-Za-z0-9._+/=%-]*[A-Za-z0-9_+/=%-]");

        /// <summary>Adds an account for every cookie in the text, whatever else is in it. Returns how many Roblox accepted. Blocking.</summary>
        public static int ImportCookies(string Text) =>
            string.IsNullOrEmpty(Text) ? 0 : CookieInText.Matches(Text).Count(Each => AddByCookie(Each.Value) != null);

        /// <summary>Adds accounts transferred from another account manager. Those without a cookie stay in the list as "sign in needed" until their owner signs in.</summary>
        public static void AddImported(List<Account> Imported)
        {
            UI.Ui.Invoke(UI.AccountTabs.ForgetGone); // a group that comes back with them is a new one

            lock (ListLock)
            {
                UI.AccountGroups.Unify(Imported);
                ListedAccounts.AddRange(Imported);
            }

            RaiseAccountsChanged();
            RequestSave(true, true);

            if (Imported.Exists(Each => Each.AutoRejoin)) ClientMonitor.LoadSetting(); // from a backup: it may not be looking for crashes yet
        }

        /// <summary>Whether the account is still in the list. Safe from any thread.</summary>
        public static bool IsListed(Account Account)
        {
            lock (ListLock) return ListedAccounts.Contains(Account);
        }

        /// <summary>"Save passwords" was turned on somewhere else than in Settings.</summary>
        public static event Action PasswordsAllowed;

        /// <summary>
        /// Accounts with saved passwords are about to come in while "Save passwords" is off, as it is for somebody new. Asks, so they are not
        /// dropped without a word, and turns the setting on when they are to be kept. Interface thread.
        /// </summary>
        internal static void AskToKeepPasswords(bool SomeFound, string Caption)
        {
            if (!SomeFound || General.Get<bool>("SavePasswords")) return;

            if (!MessageBox.Ask("Some of these accounts have a saved password, and Save passwords is turned off.\n\nAccounts that come with a sign-in stay signed in either way. The others need their password to sign in. Keeping the passwords turns the setting on.", Caption, "Keep the saved passwords too?", "Keep them", "Leave them out", PreferNo: true)) return;

            General.Set("SavePasswords", "true");
            SaveSettings();
            PasswordsAllowed?.Invoke();
        }

        /// <summary>Clears every saved password (when "Save passwords" is turned off) and saves at once.</summary>
        public static int ForgetPasswords()
        {
            int Cleared = 0;

            lock (ListLock)
                foreach (Account Each in AccountsAndRemoved().Where(Each => !string.IsNullOrEmpty(Each.Password)))
                {
                    Each.Password = string.Empty;
                    Cleared++;
                }

            if (Cleared > 0) SaveWithBackup();

            if (OldCopies.Any())
            {
                General.Remove(OldCopiesKept); // the passwords are in those as well: the next start asks about them again
                SaveSettings();
            }

            return Cleared;
        }

        /// <summary>Moves accounts right before another one (After: right behind it), in the order given and into its group.</summary>
        public static void MoveAccounts(List<Account> Moved, Account Target, bool After = false)
        {
            if (Target == null || Moved == null || Moved.Count == 0 || Moved.Contains(Target)) return;

            lock (ListLock)
            {
                List<Account> Moving = Moved.Where(ListedAccounts.Contains).Distinct().ToList(); // one may have been removed while it was dragged

                ListedAccounts.RemoveAll(Moving.Contains);

                int At = ListedAccounts.IndexOf(Target);

                ListedAccounts.InsertRange(At < 0 ? ListedAccounts.Count : After ? At + 1 : At, Moving);

                foreach (Account Each in Moving) Each.Group = Target.Group;
            }

            RaiseAccountsChanged();
            RequestSave();
        }

        /// <summary>Moves accounts into a group, keeping their place in the list. Used when the group has no other account to place them next to.</summary>
        public static void MoveAccountsToGroup(List<Account> Moved, string Group)
        {
            if (!(Moved?.Count > 0)) return;

            lock (ListLock) Moved.ForEach(Each => Each.Group = Group);

            RaiseAccountsChanged();
            RequestSave();
        }

        /// <summary>Puts the whole list in the order of the usernames: numbers, then names, then what has neither letters nor only digits.</summary>
        public static void SortAccountsAlphabetically()
        {
            static int Kind(string Name) => string.IsNullOrEmpty(Name) ? 2 : Name.All(char.IsDigit) ? 0 : Name.Any(char.IsLetter) ? 1 : 2;

            lock (ListLock) // a new list: that is how the Accounts page notices
                ListedAccounts = ListedAccounts.OrderBy(Each => Kind(Each.Username)).ThenBy(Each => Each.Username ?? string.Empty, StringComparer.CurrentCulture).ToList();

            RaiseAccountsChanged();
            RequestSave();
        }

        /// <summary>
        /// Writes every account in the list, with its cookie, to a file the user chose. Only ever called from the Export button.
        /// CookiesOnly writes one cookie per line (what "From cookies..." takes back) and leaves out accounts that have none;
        /// otherwise the file is JSON with what identifies each account next to its cookie.
        /// Returns how many accounts were written. WithoutCookie is how many in the list are not signed in.
        /// </summary>
        public static int ExportAccounts(string FileName, bool CookiesOnly, out int WithoutCookie)
        {
            // The window offers it, among the other .json files here. An export holds no passwords and is not read as signed in: the accounts would be gone
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(FileName)), Path.GetFullPath(Program.DataFolder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && Path.GetFileName(FileName).StartsWith("AccountData", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{Path.GetFileName(FileName)} belongs to the app itself. Choose another name or folder.");

            Account[] Accounts;

            lock (ListLock)
                Accounts = ListedAccounts.Where(Account => Account != null).ToArray();

            WithoutCookie = Accounts.Count(Account => Account.NeedsLogin);

            if (CookiesOnly)
            {
                string[] Cookies = Accounts.Where(Account => !Account.NeedsLogin).Select(Account => Account.SignInCookie).ToArray();

                File.WriteAllLines(FileName, Cookies);

                return Cookies.Length;
            }

            File.WriteAllText(FileName, JsonConvert.SerializeObject(Accounts.Select(Account => new
            {
                Account.Username,
                UserID = Account.RobloxId,
                Account.Alias,
                Account.Description,
                Account.Group,
                Cookie = Account.SignInCookie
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
        /// <param name="Skipped">How many entries don't say whose they are.</param>
        public static int ImportExportedAccounts(string FileName, out int Updated, out List<string> Shortened, out int Skipped)
        {
            JArray Entries;

            try
            {
                using JsonTextReader Reader = new JsonTextReader(new StringReader(File.ReadAllText(FileName))) { DateParseHandling = DateParseHandling.None }; // an alias can look like a date

                Entries = JArray.Load(Reader);
            }
            catch (JsonException) { throw new InvalidDataException("This is not an account export made by this app. A file with one cookie per line can be imported with \"From cookies...\"."); }

            List<Account> New = new List<Account>();
            Account[] Listed = AccountsSnapshot();

            UI.Ui.Invoke(UI.AccountTabs.ForgetGone);

            Updated = 0;
            Shortened = new List<string>();
            Skipped = Entries.Count(Each => Each is not JObject);

            foreach (JObject Entry in Entries.OfType<JObject>())
            {
                string Text(string Name) => Entry[Name]?.Type == JTokenType.String ? (string)Entry[Name] : null; // a hand-edited file may hold anything

                string Username = Text("Username")?.Trim();
                long UserId = Entry["UserID"]?.Type == JTokenType.Integer && long.TryParse(Entry["UserID"].ToString(), out long Id) ? Id : 0;
                string Alias = Text("Alias") ?? string.Empty;
                string Description = Text("Description") ?? string.Empty;
                string Group = Text("Group");
                string Cookie = (Text("Cookie") ?? Text("SecurityToken"))?.Trim(); // the second: an account file that is not encrypted

                if (string.IsNullOrEmpty(Username) && UserId <= 0) { Skipped++; continue; }

                bool Same(Account Other) => UserId > 0 && Other.RobloxId > 0
                    ? Other.RobloxId == UserId
                    : !string.IsNullOrEmpty(Username) && string.Equals(Other.Username, Username, StringComparison.OrdinalIgnoreCase);

                if (Listed.FirstOrDefault(Same) is Account Existing)
                {
                    bool Changed = false;

                    if (Existing.NeedsLogin && !string.IsNullOrEmpty(Cookie))
                    {
                        lock (Existing) Existing.SignInCookie = Cookie;
                        Existing.SignInWorked = true;
                        Changed = true;
                    }

                    if (Existing.RobloxId <= 0 && UserId > 0) { Existing.RobloxId = UserId; Changed = true; }
                    if (string.IsNullOrEmpty(Existing.Alias) && Alias.Length > 0) { Existing.ImportTexts(Alias, null, Shortened); Changed = true; }
                    if (string.IsNullOrEmpty(Existing.Description) && Description.Length > 0) { Existing.ImportTexts(null, Description, Shortened); Changed = true; }
                    if ((string.IsNullOrEmpty(Existing.Group) || Existing.Group == "Default") && !string.IsNullOrEmpty(Group) && Group != "Default") { Existing.Group = UI.AccountGroups.Find(Group) ?? Group; Changed = true; }

                    if (Changed)
                    {
                        Existing.NotifyChanged();
                        Updated++;
                    }

                    continue;
                }

                if (string.IsNullOrEmpty(Username)) { Skipped++; continue; } // a name is needed to show it
                if (New.Any(Same)) continue; // a second copy in the file adds nothing

                Account Created = new Account
                {
                    SignInWorked = true,
                    Username = Username,
                    RobloxId = UserId,
                    Group = string.IsNullOrEmpty(Group) ? "Default" : Group,
                    SignInCookie = string.IsNullOrEmpty(Cookie) ? null : Cookie
                };

                Created.ImportTexts(Alias, Description, Shortened);

                New.Add(Created);
            }

            if (New.Count > 0) AddImported(New);
            else if (Updated > 0) RaiseAccountsChanged();

            if (Updated > 0) RequestSave(true);

            return New.Count;
        }

        /// <summary>Writes what Roblox knows about each account to a text file and opens it. In the background. Never its cookie or password.</summary>
        public static void DumpDetails(IEnumerable<Account> Accounts)
        {
            Account[] All = Accounts.ToArray();

            _ = Task.Run(async () =>
            {
                // A few at a time: Roblox limits how much it is asked, and launches need their share
                await Parallel.ForEachAsync(All, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (Each, _) =>
                {
                    try
                    {
                        string Written = await DumpDetails(Each);

                        if (All.Length <= MostOpened) Tools.OpenUrl(Written);
                    }
                    catch (Exception x) { Program.Logger.Error($"The details of {Each.Username} could not be written: {x.Message}"); }
                });

                if (All.Length > MostOpened && Directory.Exists(DumpFolder)) Tools.OpenUrl(DumpFolder); // not a window for each
            });
        }

        private const int MostOpened = 10;
        private static string DumpFolder => Path.Combine(Program.DataFolder, "AccountDumps");

        private static async Task<string> DumpDetails(Account Of)
        {
            JToken Info = await Of.GetUserInfo();
            string Age = "UNKNOWN";

            if ((Info as JObject)?["created"] is JToken Created && DateTimeOffset.TryParse(JsonConvert.SerializeObject(Created).Trim('"'), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset Since))
                Age = (DateTimeOffset.UtcNow - Since).TotalDays.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

            string[] Lines =
            {
                $"Username: {Of.Username}",
                $"UserId: {Of.RobloxId}",
                $"Robux: {await Of.GetRobux()}",
                $"Account Age: {Age}",
                $"Email Status: {await Of.GetEmailJSON()}",
                $"User Info: {Info?.ToString() ?? "UNKNOWN"}",
                $"Fields: {JsonConvert.SerializeObject(Of.SavedValues)}"
            };

            string Name = string.IsNullOrEmpty(Of.Username) ? Of.RobloxId.ToString() : string.Join("_", Of.Username.Split(Path.GetInvalidFileNameChars()));
            string Target = Path.Combine(DumpFolder, Name + ".txt");

            Directory.CreateDirectory(DumpFolder);
            WriteRestricted(Target, System.Text.Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, Lines) + Environment.NewLine)); // a saved private server's code is among the fields

            return Target;
        }

        #endregion

        #region Launching

        // The launching itself (the queue, its progress and the choice of a shared server) is in AccountManager.Launch.cs.

        /// <summary>Launches the selected accounts into what the launch panel holds. The game box takes an id, a game or private server link, or a recent game's name.</summary>
        public void JoinServer()
        {
            string Typed = (State.PlaceId ?? string.Empty).Trim(), Job = State.JobId, Name = null, Id;

            if (Typed.Length > 0 && Typed.All(char.IsAsciiDigit))
            {
                Id = Typed;
                Name = State.PlaceName;
            }
            else if (FindRecentGame(Typed) is RecentGame Recent)
            {
                Id = Recent.Place.PlaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Name = Recent.HasUnknownName ? null : Recent.Place.Name;
            }
            else if (LaunchLink.FindGamesPlaceText(Typed) is string InLink)
            {
                Id = InLink;

                if (Typed.Contains("privateServerLinkCode")) Job = Typed;
            }
            else if (LaunchLink.Parse(Typed) is { PlaceId: > 0 } Link)
            {
                Id = Link.PlaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);

                if (Link.JobText.Length > 0) Job = Link.JobText;
            }
            else Id = string.Concat(Typed.Where(char.IsAsciiDigit));

            if (!long.TryParse(Id, out long PlaceId) || PlaceId <= 0)
            {
                MessageBox.Show("Choose a game first: paste a game link from your browser into the Game box, or find a game on the Servers page (Games tab).", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            State.JobId = Job;
            State.PlaceId = Id;

            Launch(PickedAccounts, PlaceId, Job, Name, true);
        }

        /// <summary>Sends the selected accounts after the user in the launch panel, into the game that user is in.</summary>
        public async Task FollowUser()
        {
            string Name = State.FollowUser?.Trim();

            if (string.IsNullOrEmpty(Name)) return;

            DateTime Asked = Resume();
            List<Account> Following = PickedAccounts.ToList(); // the selection can change while Roblox is asked
            (long UserId, RestResponse Response) = await Task.Run(() => FindUserId(Name));

            if (UserId < 0)
            {
                MessageBox.Show(Response.StatusCode == HttpStatusCode.OK ? $"Could not find a Roblox user named \"{Name}\"."
                    : $"Roblox could not look up \"{Name}\" ({(int)Response.StatusCode} {Response.StatusDescription}).\n\n{(Response.StatusCode == 0 ? Response.ErrorMessage : Response.Content)}",
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Asked as somebody who will follow: a stranger may not be told which game the user is in
            (bool? Joinable, string Reason) = await Classes.Whereabouts.CanFollow(UserId, Following.Find(Each => !Each.NeedsLogin) ?? AnySignedIn);

            if (Joinable != true && !string.IsNullOrEmpty(Reason)
                && !Questions.Ask("Warning", Joinable == false ? $"Roblox says this user can't be followed right now: {Reason}" : Reason, "Do you want to attempt to join anyways?")) return;

            if (Following.Count == 0) return;

            if (WhyStopped(Asked) != null) return; // or it would end what was launched since, and start nothing itself

            State.AddRecentFollow(Name);

            foreach (Account Each in Following) Each.LaunchedByUserAt = DateTime.UtcNow;

            _ = Task.Run(() => RunLaunch(Following, UserId, string.Empty, true, false, false, Name, Asked));
        }

        #endregion

        #region Recent games

        private static Task RecentGamesLoad = Task.CompletedTask;

        /// <summary>The text a recent game is listed by: its name, or its place id when the name is unknown or has no plain letters.</summary>
        public static string RecentGameLabel(RecentGame G)
        {
            PlaceInfo D = G?.Place;

            if (D == null || D.PlaceId <= 0) return null;

            string Name = D.PlainName?.Trim();

            return string.IsNullOrEmpty(Name) || G.HasUnknownName ? D.PlaceId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Name;
        }

        /// <summary>The recent games, newest first, one per place.</summary>
        public static RecentGame[] RecentGamesNewestFirst()
        {
            RecentGame[] Recent;

            lock (LatestGames) Recent = LatestGames.ToArray();

            return Recent.Reverse().Where(Each => Each?.Place != null && Each.Place.PlaceId > 0).GroupBy(Each => Each.Place.PlaceId).Select(Same => Same.First()).ToArray();
        }

        /// <summary>The recent game that the place box text was picked from, if any.</summary>
        public static RecentGame FindRecentGame(string Text)
        {
            Text = Text?.Trim();

            return string.IsNullOrEmpty(Text) ? null : RecentGamesNewestFirst().FirstOrDefault(Each => RecentGameLabel(Each) == Text);
        }

        private const int MostRecentGames = 8;

        private static void TrimRecentGames() // under LatestGames' lock
        {
            if (LatestGames.Count > MostRecentGames) LatestGames.RemoveRange(0, LatestGames.Count - MostRecentGames);
        }

        private static void LoadRecentGames()
        {
            try
            {
                if (!File.Exists(RecentGamesPath)) return;

                List<RecentGame> Saved = JsonConvert.DeserializeObject<List<RecentGame>>(File.ReadAllText(RecentGamesPath)) ?? new List<RecentGame>();

                lock (LatestGames)
                {
                    HashSet<long> Known = LatestGames.Where(Each => Each?.Place != null).Select(Each => Each.Place.PlaceId).ToHashSet(); // joined while the file was read: newer than what it says

                    for (int i = Saved.Count - 1; i >= 0; i--) // from the newest: only that one of a place is kept
                        if (Saved[i]?.Place is PlaceInfo Details && Details.PlaceId > 0 && Known.Add(Details.PlaceId)) LatestGames.Insert(0, Saved[i]);

                    TrimRecentGames();
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"The recent games could not be read: {x.Message}"); // the file stays as it is until a game is added
                return;
            }

            RecentGamesChanged?.Invoke();

            _ = Task.Run(NameRecentGames); // on its own: a game that is added waits for the file, not for Roblox
        }

        /// <summary>Asks again for the names Roblox did not give when the games were joined.</summary>
        private static async Task NameRecentGames()
        {
            RecentGame[] Unnamed;

            lock (LatestGames) Unnamed = LatestGames.Where(Each => Each.HasUnknownName).ToArray();

            int Named = 0;

            foreach (RecentGame Each in Unnamed)
                try { if (await Each.RefreshDetails()) Named++; }
                catch (Exception x) { Program.Logger.Error($"Failed to look up place {Each.Place?.PlaceId}: {x.Message}"); }

            if (Named == 0) return;

            RecentGamesChanged?.Invoke();
            SaveRecentGames();
        }

        /// <summary>Makes a game the newest of the recent ones, once its details are there. Never throws.</summary>
        public static async Task AddRecentGame(RecentGame Joined)
        {
            try
            {
                await Joined.UntilKnown();

                if (Joined.Place.PlaceId <= 0) return;

                await RecentGamesLoad; // saving before that would replace a file nobody has read yet

                lock (LatestGames)
                {
                    long Place = Joined.Place.PlaceId;

                    if (Joined.HasUnknownName && LatestGames.FindLast(Each => Each?.Place?.PlaceId == Place && !Each.HasUnknownName) is RecentGame Named) Joined.Place = Named.Place;

                    LatestGames.RemoveAll(Each => Each?.Place == null || Each.Place.PlaceId == Place);
                    LatestGames.Add(Joined);

                    TrimRecentGames();
                }

                RecentGamesChanged?.Invoke();
                SaveRecentGames();
            }
            catch (Exception x) { Program.Logger.Error($"A game could not be added to the recent ones: {x.Message}"); }
        }

        private static void SaveRecentGames()
        {
            const string What = "the recent games";

            try
            {
                lock (RecentGamesFile)
                {
                    string Json;

                    lock (LatestGames) Json = JsonConvert.SerializeObject(LatestGames);

                    string Temporary = RecentGamesPath + ".tmp";

                    WriteToDisk(Temporary, Encoding.UTF8.GetBytes(Json), false);
                    AllowReplacing(RecentGamesPath);
                    File.Move(Temporary, RecentGamesPath, true); // in one step: a crash can't leave half a file
                }

                SaveProblems.Saved(What);
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save the recent games: {x.Message}");
                SaveProblems.Failed(What, x.Message, SaveRecentGames);
            }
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

        private const string RecentFollowsKey = "RecentFollows";
        private const int MostRecentFollows = 8;

        /// <summary>The users that were followed last, newest first.</summary>
        public IReadOnlyList<string> RecentFollows { get; private set; } = Array.Empty<string>();

        /// <summary>Makes a user the newest of the followed ones. The oldest makes room when there are too many.</summary>
        internal void AddRecentFollow(string Name)
        {
            RecentFollows = TidyFollows(RecentFollows.Prepend(Name));

            AccountManager.General.Set(RecentFollowsKey, string.Join(",", RecentFollows)); // a Roblox name has no comma
            AccountManager.SaveSettings();

            Changed(nameof(RecentFollows));
        }

        private static string[] TidyFollows(IEnumerable<string> Names) =>
            Names.Select(Each => Each.Trim()).Where(Each => Each.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(MostRecentFollows).ToArray();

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

        /// <summary>With shuffle on: the server with the fewest players instead of a random one.</summary>
        public bool EmptiestServer
        {
            get => AccountManager.General != null && AccountManager.General.Get<bool>("ShuffleChoosesLowestServer");
            set
            {
                if (EmptiestServer == value) return;

                AccountManager.General.Set("ShuffleChoosesLowestServer", value ? "true" : "false");
                AccountManager.SaveSettings();

                Changed(nameof(EmptiestServer));
            }
        }

        /// <summary>
        /// Several accounts launched without a job id all go to one server that has room for them,
        /// instead of each landing wherever Roblox puts it.
        /// </summary>
        public bool SameServer
        {
            get => AccountManager.General == null || !AccountManager.General.Has("LaunchSameServer") || AccountManager.General.Get<bool>("LaunchSameServer");
            set
            {
                if (SameServer == value) return;

                AccountManager.General.Set("LaunchSameServer", value ? "true" : "false");
                AccountManager.SaveSettings();

                Changed(nameof(SameServer));
            }
        }

        /// <summary>The place in <see cref="PlaceId"/> as a number, whether it was typed as an id, a game link or the name of a recent game.</summary>
        public bool TryGetPlace(out long Place) => TryGetPlace(_PlaceId, out Place);

        internal static bool TryGetPlace(string Text, out long Place)
        {
            Text = (Text ?? string.Empty).Trim();

            if (long.TryParse(Text, out Place)) return true;

            if (long.TryParse(LaunchLink.FindGamesPlaceText(Text), out Place)) return true;

            Place = AccountManager.FindRecentGame(Text)?.Place?.PlaceId ?? 0;

            if (Place <= 0) Place = LaunchLink.Parse(Text)?.PlaceId ?? 0;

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
            static string Kept(string Name) => AccountManager.General.Has(Name) ? AccountManager.General.Get(Name) : string.Empty; // a new install starts with no game chosen

            PlaceId = Kept("SavedPlaceId");
            FollowUser = Kept("SavedFollowUser");
            RecentFollows = TidyFollows(Kept(RecentFollowsKey).Split(','));
            Changed(nameof(RecentFollows));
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
