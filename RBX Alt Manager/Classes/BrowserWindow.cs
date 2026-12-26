using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using RBX_Alt_Manager.UI;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// A browser window used to log in to an account or to browse as one.
    ///
    /// It is hosted by WebView2, the Edge engine that ships with Windows. Every window gets a private profile
    /// of its own, which is deleted as it closes: cookies never get from one account to another.
    /// </summary>
    internal class BrowserWindow
    {
        private const string RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        private static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flam's Account Manager", "WebView2");
        private static readonly Dictionary<string, Task<CoreWebView2Environment>> Environments = new Dictionary<string, Task<CoreWebView2Environment>>();
        private static readonly Lazy<BrowserExtras> Config = new Lazy<BrowserExtras>(LoadConfig);

        private const string ProfilePrefix = "ram";

        private static readonly System.Windows.Media.Brush PageBackground = Ui.Frozen(25, 27, 29); // matches Roblox's dark pages while they load

        private Window Window;       // null until it is opened, and for good without the WebView2 runtime
        private bool WindowClosed;
        private WebView2 View;       // null again once the window has closed

        private bool WaitingForSignIn; // this window is there to sign in with
        private bool AccountAdded;
        private (string Name, string Password)? Typed; // in the last sign-in Roblox accepted, until the account is added
        private Task Adding;           // the account being added
        private bool UsesProxy;
        private NetworkCredential ProxyLogin;

        private static List<Vector2> Grid; // where windows opened together go

        private const string AppTitle = "Flam's Account Manager", HomePage = "https://roblox.com/", CookieName = ".ROBLOSECURITY", CookieSite = "https://www.roblox.com/";

        /// <summary>For one of several windows opened together: its size, and which place of the grid it takes (see <see cref="Arrange"/>). Without it the window opens in the middle.</summary>
        public (int Spot, Vector2 Size)? Tile { get; init; }

        public bool IsOpen => Window != null && !WindowClosed && View?.CoreWebView2 != null;

        private readonly TaskCompletionSource<bool> ClosedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The account a sign-in in this window added or refreshed, once it has.</summary>
        public Account Added { get; private set; }

        /// <summary>Opens a window that is signed in as an account. What goes wrong is logged, not thrown.</summary>
        public static async Task OpenAs(Account Owner, string Url = null, string Script = null, Func<BrowserWindow, Task> Then = null)
        {
            BrowserWindow Made = new BrowserWindow();

            try { await Made.Open(Url, () => Made.UseCookieOf(Owner), Then, Script); }
            catch (Exception x) { Program.Logger.Error($"Could not open a browser window for {Owner.Username}: {x.Message}"); }
        }

        private void UseCookieOf(Account Owner)
        {
            if (Owner.NeedsLogin || string.IsNullOrEmpty(Owner.SignInCookie)) return;

            CoreWebView2CookieManager Jar = View.CoreWebView2.CookieManager;
            CoreWebView2Cookie Own = Jar.CreateCookie(CookieName, Owner.SignInCookie, ".roblox.com", "/");

            Own.Expires = DateTime.UtcNow.AddYears(1);
            Own.IsHttpOnly = true;
            Own.IsSecure = true;

            Jar.AddOrUpdateCookie(Own);
            KeepRenewedCookie(Owner);
        }

        /// <summary>Watches the cookie of a window opened for an account, and has a renewed one saved when the window closes.</summary>
        private void KeepRenewedCookie(Account account)
        {
            // Roblox's website may renew the cookie while the window is open: keep the newest, and save it when the window closes
            string Original = account.SignInCookie, Latest = null;

            async Task ReadCookie()
            {
                try
                {
                    if (!OnRoblox) return;

                    // The site may set the new one for www only, next to the original one for all of roblox.com: take the newest
                    // that differs from the original (the list is oldest first)
                    List<string> Found = (await View.CoreWebView2.CookieManager.GetCookiesAsync(CookieSite)).Where(x => x.Name == CookieName && !string.IsNullOrEmpty(x.Value)).Select(x => x.Value).ToList();

                    if (Found.Count > 0) Latest = Found.LastOrDefault(Value => Value != Original) ?? Found[0];
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.Runtime.InteropServices.COMException || x is ObjectDisposedException || x is NullReferenceException) { } // the window closed meanwhile
                catch (Exception x) { Program.Logger.Error($"Could not read the cookie of {account.Username}'s browser window: {x.GetType().Name}"); } // never the value
            }

            // After each page, and every half minute (the site can renew it in a request of its own, without a new page)
            System.Windows.Threading.DispatcherTimer Every = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };

            Every.Tick += async (s, e) => await ReadCookie();
            Every.Start();

            View.CoreWebView2.NavigationStarting += async (s, e) => await ReadCookie(); // still on the page that is left: the next may not be Roblox's
            View.CoreWebView2.NavigationCompleted += async (s, e) => await ReadCookie();

            // One last look as the window closes: the site may have renewed it since the last one
            bool Looked = false;

            async void LookAndClose()
            {
                try { await ReadCookie(); }
                finally { Close(); }
            }

            Window.Closing += (s, e) =>
            {
                e.Cancel = !Looked && OnRoblox; // only when there is something to wait for: a window can't be closed from in here
                if (!e.Cancel) return;

                Looked = true;
                LookAndClose();
            };

            Window.Closed += (s, e) =>
            {
                Every.Stop();

                string Renewed = Latest;

                if (Renewed != null && Renewed != Original && !AccountAdded)
                    _ = CookieRotation.Background(() => // counted: closing the app waits a few seconds for it
                    {
                        try { CookieRotation.AcceptFromBrowser(account, Original, Renewed); }
                        catch (Exception x) { Program.Logger.Error($"Could not check {account.Username}'s cookie from its browser window: {x.GetType().Name}"); }
                    });
            };
        }

        /// <summary>Whether the WebView2 runtime is installed (it is part of Windows 11 and of up-to-date Windows 10).</summary>
        public static bool IsRuntimeAvailable(out string Version)
        {
            try { Version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { Version = null; }

            return !string.IsNullOrEmpty(Version);
        }

        /// <summary>
        /// BrowserConfig.json runs its scripts inside signed-in Roblox pages, so it is only read from the app's data folder
        /// (%LOCALAPPDATA%\Roblox Account Manager), where websites can't drop files. One found next to the app, where they
        /// can, is moved there only if the user says it is theirs, and never if it was downloaded from the internet.
        /// </summary>
        private static BrowserExtras LoadConfig()
        {
            BrowserExtras Loaded = null;

            try
            {
                string ConfigPath = Path.Combine(LocalFiles.AppDataFolder, "BrowserConfig.json");
                string NextToApp = Path.Combine(Program.DataFolder, "BrowserConfig.json");

                if (File.Exists(NextToApp) && !File.Exists(ConfigPath))
                {
                    if (LocalFiles.CameFromInternet(NextToApp))
                    {
                        Program.Logger.Warn($"Ignored {NextToApp}: it was downloaded from the internet");

                        MessageBox.Show($"A BrowserConfig.json next to the app was ignored because it was downloaded from the internet:\n\n{NextToApp}\n\nIt could run scripts in your signed-in Roblox pages. If you made it yourself, copy its contents into a new file at:\n\n{ConfigPath}", "Browser", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else if (MessageBox.Ask($"A BrowserConfig.json was found next to the app:\n\n{NextToApp}\n\nIt runs its scripts in your signed-in Roblox pages, so only use it if you made it yourself. If you use it, it is moved into the app's data folder.", "Browser", "Use this browser configuration?", "Use it", "Ignore it", MessageBoxIcon.Warning))
                        File.Move(NextToApp, ConfigPath);
                }

                if (File.Exists(ConfigPath) && !File.ReadAllText(ConfigPath).TryParseJson(out Loaded)) Program.Logger.Warn("BrowserConfig.json is not used: it is not valid JSON, or has a name in it that is not known");

                // Remote debugging lets any program on the PC read every cookie in the browser. Checked anywhere in each entry,
                // because the entries are joined with spaces and one entry can hold several switches.
                Loaded?.Switches?.RemoveAll(Argument => Argument == null || Argument.Contains("remote-debugging", StringComparison.OrdinalIgnoreCase) || Argument.Contains("remote-allow-origins", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception x) { Program.Logger.Error($"Could not read BrowserConfig.json: {x.Message}"); }

            return Loaded;
        }

        /// <summary>
        /// One WebView2 environment (one shared set of browser processes) is reused by every window.
        /// A proxy is a process-wide switch, so each distinct proxy gets an environment of its own.
        /// </summary>
        private static Task<CoreWebView2Environment> GetEnvironment(string ProxyServer)
        {
            string Key = ProxyServer ?? string.Empty;

            lock (Environments)
            {
                if (Environments.TryGetValue(Key, out var Existing) && !Existing.IsFaulted && !Existing.IsCanceled)
                    return Existing;

                List<string> Args = new List<string>();

                // Software rendering is plenty for a login page and measured about 20% lighter than the GPU process it replaces.
                if (AccountManager.General.Get<bool>("BrowserLowMemory")) Args.Add("--disable-gpu");

                if (Config.Value?.Switches != null) Args.AddRange(Config.Value.Switches);
                if (!string.IsNullOrEmpty(ProxyServer)) Args.Add($"--proxy-server={ProxyServer}");

                string Folder = string.IsNullOrEmpty(ProxyServer) ? DataFolder : $"{DataFolder}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ProxyServer)), 0, 6)}";

                RemoveStaleProfiles(Folder);
                if (!string.IsNullOrEmpty(ProxyServer)) RemoveOldProxyFolders(Folder);

                var Options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = string.Join(" ", Args) };

                return Environments[Key] = CoreWebView2Environment.CreateAsync(null, Folder, Options);
            }
        }

        /// <summary>
        /// Each window deletes its throwaway profile when it closes, but a crash or a forced exit can leave one behind.
        /// Sweep them up before the browser starts; anything still in use is locked and simply gets skipped.
        /// </summary>
        private static void RemoveStaleProfiles(string Folder)
        {
            try
            {
                var Root = new DirectoryInfo(Path.Combine(Folder, "EBWebView"));

                if (!Root.Exists) return;

                foreach (var Profile in Root.GetDirectories($"WV2Profile_{ProfilePrefix}*"))
                    try { Profile.Delete(true); } catch { }
            }
            catch { }
        }

        private static bool RemovedOldProxyFolders;

        /// <summary>
        /// Every proxy leaves a folder of some megabytes behind, and they are picked at random from lists that can be long. The
        /// ones of earlier runs go when the first proxy of this run is used. They are renamed first: that is quick, and fails
        /// for one that another copy of the app is using.
        /// </summary>
        private static void RemoveOldProxyFolders(string InUse)
        {
            if (RemovedOldProxyFolders) return;

            RemovedOldProxyFolders = true;

            List<string> Old = new List<string>();

            try
            {
                foreach (string Folder in Directory.GetDirectories(Path.GetDirectoryName(DataFolder), Path.GetFileName(DataFolder) + "-*"))
                {
                    if (string.Equals(Folder, InUse, StringComparison.OrdinalIgnoreCase)) continue;

                    string Moved = $"{DataFolder}-old-{Guid.NewGuid():N}";

                    try { Directory.Move(Folder, Moved); Old.Add(Moved); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
                }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }

            if (Old.Count > 0) _ = Task.Run(() => { foreach (string Folder in Old) try { Directory.Delete(Folder, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { } });
        }

        /// <summary>Whether the window shows one of Roblox's own pages. Names, passwords and cookies are only for those.</summary>
        private bool OnRoblox => IsOpen && IsRobloxPage(View.CoreWebView2.Source);

        /// <summary>
        /// Opens the window and loads a page in it. Returns once the page is there and everything that was asked for has run on it.
        /// Throws when the browser can't start; without the WebView2 runtime it offers the download and returns. Interface thread.
        /// </summary>
        /// <param name="Prepare">Runs before the first page is asked for.</param>
        /// <param name="Then">Runs once the page has loaded, after the script.</param>
        public async Task Open(string Url = HomePage, Action Prepare = null, Func<BrowserWindow, Task> Then = null, string Script = null)
        {
            if (!IsRuntimeAvailable(out _))
            {
                if (MessageBox.Show("The Microsoft Edge WebView2 Runtime is required to open a browser window, and it was not found on this PC.\n\nOpen the download page now?", AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    Tools.OpenUrl(RuntimeDownloadUrl);

                return;
            }

            // Not larger than the screen: the title bar would be above it, and the window could be neither moved nor closed
            Vector2 Size = Vector2.Min(Tile?.Size ?? new Vector2(880, 740), new Vector2((float)SystemParameters.WorkArea.Width, (float)SystemParameters.WorkArea.Height));
            Vector2 Place = PlaceFor(Tile?.Spot ?? -1, Size);

            string Proxy = await PickProxy();

            OpenWindow(Place, Size);

            try { await StartBrowser(Proxy); }
            catch (Exception) when (WindowClosed) { return; } // closed while the browser was starting
            catch { Close(); throw; } // or an empty window would stay behind

            if (!IsOpen) return;

            BrowserExtras Extra = Config.Value;

            if (Extra?.FirstPages != null)
                foreach (KeyValuePair<string, string> Each in Extra.FirstPages)
                    if (Uri.TryCreate(Each.Key, UriKind.Absolute, out Uri First) && !(await WhileOpen(Navigate(First.AbsoluteUri)) && await WhileOpen(Evaluate(Each.Value)))) return;

            if (!await RunAll(Extra?.ScriptsBefore)) return;

            try { Prepare?.Invoke(); }
            catch (Exception x) { Program.Logger.Error($"[Browser] Could not prepare the window: {x.GetType().Name}"); } // it handles the cookie, which some errors quote

            if (!await WhileOpen(Navigate(string.IsNullOrEmpty(Url) ? HomePage : Url)) || !await WhileOpen(Evaluate(Script))) return;

            if (Then != null)
            {
                try { await WhileOpen(Then(this)); }
                catch (Exception x) { Program.Logger.Error($"[Browser] What was to happen after loading the page failed: {x.Message}"); }

                if (!IsOpen) return;
            }

            await RunAll(Extra?.ScriptsAfter);
        }

        private async Task<bool> RunAll(List<string> Scripts)
        {
            if (Scripts != null)
                foreach (string Each in Scripts)
                    if (!await WhileOpen(Evaluate(Each))) return false;

            return IsOpen;
        }

        /// <summary>Waits for something the page does, but not after the user closed the window: a page that is gone may never answer. False when it is closed.</summary>
        private async Task<bool> WhileOpen(Task Work)
        {
            if (await Task.WhenAny(Work, ClosedSource.Task) == Work) await Work; // for its error

            return IsOpen;
        }

        private static Vector2 PlaceFor(int Index, Vector2 Size)
        {
            if (Index >= 0 && Grid?.Count > 0) return Grid[Index % Grid.Count];

            Rect Free = SystemParameters.WorkArea;

            return new Vector2((float)(Free.Left + (Free.Width - Size.X) / 2), (float)(Free.Top + (Free.Height - Size.Y) / 2));
        }

        private void OpenWindow(Vector2 Place, Vector2 Size)
        {
            View = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(25, 27, 29) };

            Window = new Window
            {
                Title = AppTitle,
                Icon = Ui.AppIcon,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = Place.X,
                Top = Place.Y,
                Width = Size.X,
                Height = Size.Y,
                Background = PageBackground,
                Content = View
            };

            Window.Closed += (s, e) =>
            {
                WindowClosed = true;
                Typed = null;

                CleanUp();
                ClosedSource.TrySetResult(true);
            };

            Window.Show();
        }

        /// <summary>Starts the browser in the window, with a private profile of its own, deleted when the window closes: that is what keeps the accounts apart.</summary>
        private async Task StartBrowser(string Proxy)
        {
            CoreWebView2Environment Environment = await GetEnvironment(Proxy);

            if (WindowClosed) return;

            CoreWebView2ControllerOptions Options = Environment.CreateCoreWebView2ControllerOptions();

            Options.ProfileName = ProfilePrefix + Guid.NewGuid().ToString("N"); // RemoveStaleProfiles knows them by the prefix
            Options.IsInPrivateModeEnabled = true;

            await View.EnsureCoreWebView2Async(Environment, Options);

            if (!IsOpen) return;

            CoreWebView2 Browser = View.CoreWebView2;

            Browser.Settings.IsPasswordAutosaveEnabled = false;
            Browser.Settings.IsGeneralAutofillEnabled = false;

            Browser.DocumentTitleChanged += (s, e) => { if (!WindowClosed) Window.Title = string.IsNullOrWhiteSpace(Browser.DocumentTitle) ? AppTitle : $"{Browser.DocumentTitle} - {AppTitle}"; };

            // A window the page opens by itself would not be in this private profile
            Browser.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;

                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri Wanted) && (Wanted.Scheme == Uri.UriSchemeHttps || Wanted.Scheme == Uri.UriSchemeHttp)) Browser.Navigate(Wanted.AbsoluteUri);
            };

            if (ProxyLogin is NetworkCredential Login)
                Browser.BasicAuthenticationRequested += (s, e) =>
                {
                    if (!IsProxy(e.Uri, Proxy)) return; // a website asks for a password of its own: that is the user's to give

                    e.Response.UserName = Login.UserName;
                    e.Response.Password = Login.Password;
                };
        }

        /// <summary>Opens Roblox's sign-in page. With a username and password it is filled in and sent. The account is added once Roblox lets the user in.</summary>
        public Task Login(string Username = "", string Password = "") =>
            Open("https://www.roblox.com/login", ListenForSignIn, _ => SignIn(Username, Password)); // before the page is there: the user can be faster than its last pictures

        /// <summary>
        /// Opens the login page with the username filled in and waits until the window is gone.
        /// With a password as well, the form is filled in and submitted, leaving only Roblox's own verification to the user.
        /// Returns the account that was signed in to, or null if the window was closed without signing in.
        /// </summary>
        public async Task<Account> LoginAndWait(string Username, string Password = "")
        {
            await Login(Username, Password);

            if (Window == null) return null; // the browser could not be opened at all

            await ClosedSource.Task;

            if (Adding != null) await Adding; // closed by hand while Roblox was still being asked who it is

            return Added;
        }

        /// <summary>Has the account added that is signed in to in this window, and fills in what is given. Captchas and codes are always the user's.</summary>
        public async Task SignIn(string Username = "", string Password = "")
        {
            if (!IsOpen) return;

            ListenForSignIn();

            try
            {
                await Evaluate("for (const look of ['light', 'dark']) document.body?.classList.toggle(look + '-theme', look === 'dark')");

                bool Named = !string.IsNullOrEmpty(Username) && await Fill("#login-username", Username);
                bool Complete = !string.IsNullOrEmpty(Password) && await Fill("#login-password", Password) && Named;

                if (Complete) await WaitAndClick("#login-button");
            }
            catch (Exception x) { Program.Logger.Error($"[Browser] Could not fill in the sign-in page: {x.GetType().Name}"); }
        }

        private void ListenForSignIn()
        {
            if (WaitingForSignIn) return;

            WaitingForSignIn = true;

            View.CoreWebView2.WebResourceResponseReceived += OnResponseReceived;
            View.CoreWebView2.SourceChanged += OnSourceChanged;

            OnSourceChanged(null, null); // signed in before this began: the home page is there already
        }

        /// <summary>
        /// Types a value into a box of the page, waiting up to 5 seconds for the box, and only on Roblox's own pages. Roblox's form is made with React, which only
        /// notices a value set the way the browser itself does it. True when the box was there.
        /// </summary>
        private async Task<bool> Fill(string Selector, string Value)
        {
            if (!OnRoblox) return false; // and the page looks again itself: it can be another one by the time this gets there

            const string Script = @"((where, text) => new Promise(done => {
                if (location.protocol !== 'https:' || !/(^|\.)roblox\.com$/.test(location.hostname)) return done(false);
                const giveUp = performance.now() + 5000;
                const attempt = () => {
                    const box = document.querySelector(where);
                    if (!box) return performance.now() < giveUp ? void setTimeout(attempt, 100) : done(false);
                    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(box, text);
                    ['input', 'change'].forEach(kind => box.dispatchEvent(new Event(kind, { bubbles: true })));
                    done(true);
                };
                attempt();
            }))";

            JToken Filled = await Evaluate($"{Script}({JsonConvert.SerializeObject(Selector)}, {JsonConvert.SerializeObject(Value)})"); // as JSON text, so nothing in it can run

            return Filled?.Type == JTokenType.Boolean && Filled.Value<bool>();
        }

        /// <summary>Loads a page and waits until it has finished (or failed) loading.</summary>
        public async Task Navigate(string Url, int TimeoutMs = 300000)
        {
            if (!IsOpen) return;

            var Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Completed(object s, CoreWebView2NavigationCompletedEventArgs e) => Completion.TrySetResult(e.IsSuccess);

            using var Stop = new System.Threading.CancellationTokenSource();

            View.CoreWebView2.NavigationCompleted += Completed;

            try
            {
                View.CoreWebView2.Navigate(Url);

                await Task.WhenAny(Completion.Task, ClosedSource.Task, Task.Delay(TimeoutMs, Stop.Token));

                Stop.Cancel(); // or the timer would keep all of this for minutes
            }
            catch (Exception x) { Program.Logger.Error($"[Browser] Could not open {WithoutDetails(Url)}: {x.Message}"); }
            finally { if (IsOpen) View.CoreWebView2.NavigationCompleted -= Completed; }
        }

        /// <summary>The site and path of an address, for the log: what follows can hold the code of a private server.</summary>
        internal static string WithoutDetails(string Address) => Uri.TryCreate(Address, UriKind.Absolute, out Uri Whole) ? Whole.Host + Whole.AbsolutePath : "an address that is none";

        /// <summary>Runs javascript in the page and returns its result. Promises are awaited.</summary>
        public async Task<JToken> Evaluate(string Expression)
        {
            if (!IsOpen || string.IsNullOrWhiteSpace(Expression)) return null;

            try
            {
                string Parameters = JsonConvert.SerializeObject(new { expression = Expression, awaitPromise = true, returnByValue = true, userGesture = true });
                string Result = await View.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", Parameters);

                return JObject.Parse(Result)["result"]?["value"];
            }
            catch (Exception x)
            {
                Program.Logger.Error($"[Browser] Script failed: {x.Message}");

                return null;
            }
        }

        /// <summary>Waits for an element to appear and clicks it.</summary>
        public async Task<bool> WaitAndClick(string Selector, int TimeoutMs = 12000)
        {
            JToken Clicked = await Evaluate(@"((selector, timeout) => new Promise(resolve => { const start = Date.now(); (function poll() { const e = document.querySelector(selector); if (e) { e.click(); resolve(true); } else if (Date.now() - start > timeout) resolve(false); else setTimeout(poll, 100); })(); }))(" + JsonConvert.SerializeObject(Selector) + ", " + TimeoutMs + ")");

            return Clicked?.Type == JTokenType.Boolean && Clicked.Value<bool>();
        }

        private static readonly Regex TwoStepPath = new Regex(@"/users/[0-9]+/two-step-verification/login", RegexOptions.CultureInvariant);
        private static readonly Regex HomePath = new Regex(@"\A/(?:[a-z]{2,3}(?:-[a-z0-9]{2,8})*/)?home(?:/|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase); // a language can stand in front: /de/home

        /// <summary>Whether a request that was answered is a sign-in Roblox accepted. WithPassword: its body holds what the user typed.</summary>
        internal static bool IsSignIn(string Method, string Address, int Status, out bool WithPassword)
        {
            WithPassword = false;

            if (Status != 200 || Method != "POST" || !Uri.TryCreate(Address, UriKind.Absolute, out Uri Asked) || !Asked.Host.Equals("auth.roblox.com", StringComparison.OrdinalIgnoreCase)) return false;

            WithPassword = Asked.AbsolutePath == "/v2/login" || Asked.AbsolutePath == "/v2/signup";

            return WithPassword || TwoStepPath.IsMatch(Asked.AbsolutePath);
        }

        /// <summary>The username and password in a sign-in's body, or null. Not with an email or phone number: those two would not belong together in the list.</summary>
        internal static (string Name, string Password)? TypedIn(string Body)
        {
            if (!Body.TryParseJson(out JObject Typed) || Typed == null) return null;

            static string Plain(JToken Value) => Value?.Type == JTokenType.String ? (string)Value : null;

            return string.Equals(Plain(Typed["ctype"]), "username", StringComparison.OrdinalIgnoreCase) && Plain(Typed["cvalue"])?.Trim() is { Length: > 0 } Name && Plain(Typed["password"]) is { Length: > 0 } Password ? (Name, Password) : null;
        }

        /// <summary>Whether an address is on roblox.com or a subdomain of it, over a connection nobody can listen in on.</summary>
        internal static bool IsRobloxPage(string Address) =>
            Uri.TryCreate(Address, UriKind.Absolute, out Uri Page) && Page.Scheme == Uri.UriSchemeHttps && $".{Page.Host}".EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether an address is Roblox's home page, where a finished sign-in ends up.</summary>
        internal static bool IsHomePage(string Address) => IsRobloxPage(Address) && HomePath.IsMatch(new Uri(Address).AbsolutePath);

        private async void OnResponseReceived(object Sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                if (AccountAdded || !OnRoblox || !IsSignIn(e.Request.Method, e.Request.Uri, e.Response.StatusCode, out bool WithPassword)) return;

                if (WithPassword)
                {
                    // Kept until the account is added: with two-step verification that is only after the next answer
                    Typed = null;

                    if (e.Request.Content is Stream Body)
                        using (StreamReader Reader = new StreamReader(Body, Encoding.UTF8)) Typed = TypedIn(await Reader.ReadToEndAsync());
                }

                await TryAddAccount();
            }
            catch (Exception x) { Program.Logger.Error($"[Browser] Could not read a sign-in: {x.GetType().Name}"); } // the message could quote what was typed
        }

        // Some ways to sign in (another device, a passkey) use neither of those requests
        private async void OnSourceChanged(object Sender, CoreWebView2SourceChangedEventArgs e)
        {
            try { if (!AccountAdded && IsOpen && IsHomePage(View.CoreWebView2.Source)) await TryAddAccount(); }
            catch (Exception x) { Program.Logger.Error($"[Browser] Could not look for a finished sign-in: {x.GetType().Name}"); }
        }

        /// <summary>Adds the account when the browser has its cookie by now, and closes the window. Without a cookie the sign-in is not finished yet.</summary>
        private async Task TryAddAccount()
        {
            string Cookie = null;

            for (int Look = 0; Look < 10 && Cookie == null; Look++) // it can arrive a moment after the answer
            {
                if (Look > 0) await Task.Delay(200);
                if (AccountAdded || !IsOpen) return;
                if (!OnRoblox) continue; // on its way to another page

                Cookie = (await View.CoreWebView2.CookieManager.GetCookiesAsync(CookieSite)).FirstOrDefault(Each => Each.Name == CookieName && !string.IsNullOrEmpty(Each.Value))?.Value;
            }

            if (Cookie == null || AccountAdded || !IsOpen) return;

            AccountAdded = true; // the answer and the home page can both get here: nothing is awaited between the look and this

            await (Adding = Add(Cookie));
        }

        private async Task Add(string Cookie)
        {
            try
            {
                string Details = null;

                if (UsesProxy) // the app's own requests don't go through it, so the page asks who this is
                {
                    await Task.Delay(1500);

                    // Only on Roblox's own page: any other could answer with whatever account it likes
                    Task<JToken> Asked = Evaluate($"location.origin === new URL('{CookieSite}').origin ? fetch('{CookieSite}my/account/json', {{ credentials: 'include' }}).then(answer => answer.text()) : null");

                    if (!await WhileOpen(Asked)) // closed: the page may never answer
                    {
                        AccountAdded = false;
                        Typed = null;

                        return;
                    }

                    JToken Answer = await Asked;

                    if (Answer?.Type == JTokenType.String) Details = (string)Answer;
                }

                (string Name, string Password)? Sent = Typed;

                Typed = null;
                Added = await Task.Run(() => // asks Roblox and waits for it
                {
                    Account New = AccountManager.AddByCookie(Cookie, string.Empty, Details);

                    // Only with the account it was typed for: a sign-in that was given up at its code can be followed by another
                    // account's, with a passkey or another device
                    if (New != null && Sent is var (Name, Password) && IsSameName(Name, New.Username) && AccountManager.General.Get<bool>("SavePasswords"))
                        New.Password = Password; // which saves it

                    return New;
                });
            }
            catch (Exception x)
            {
                AccountAdded = false; // signing in again may work

                Program.Logger.Error($"[Browser] Could not add the account that signed in: {x.GetType().Name}");

                return;
            }

            Close();
        }

        internal static bool IsSameName(string Typed, string Username) => !string.IsNullOrEmpty(Typed) && string.Equals(Typed, Username, StringComparison.OrdinalIgnoreCase);

        public void Close()
        {
            if (Window != null && !WindowClosed)
                Ui.Invoke(() => { if (!WindowClosed) Window.Close(); });
        }

        private void CleanUp()
        {
            try { View?.CoreWebView2?.Profile?.Delete(); } catch { } // remove the throwaway profile from disk
            try { View?.Dispose(); } catch { }

            View = null;

            if (Window != null) Window.Content = null;
        }

        /// <summary>
        /// The first proxy that works of a few taken at random from proxies.txt, as the browser wants it, or null to go without: the
        /// setting is off, or none works. A name and password are kept in <see cref="ProxyLogin"/>. No line of the file is ever logged.
        /// </summary>
        private async Task<string> PickProxy()
        {
            UsesProxy = false;
            ProxyLogin = null;

            if (!AccountManager.General.Get<bool>("UseProxies")) return null;

            const string OwnAddress = "the browser window uses this PC's own address";

            string[] Lines = Array.Empty<string>();

            try { Lines = File.ReadLines(Path.Combine(Program.DataFolder, "proxies.txt")).Where(Line => !string.IsNullOrWhiteSpace(Line)).ToArray(); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"Proxies are turned on, but proxies.txt can't be read, so {OwnAddress}: {x.Message}"); return null; }

            if (Lines.Length == 0) { Program.Logger.Warn($"Proxies are turned on, but proxies.txt is empty, so {OwnAddress}"); return null; }

            Random.Shared.Shuffle(Lines);

            TimeSpan Longest = TimeSpan.FromMilliseconds(Math.Max(1, AccountManager.General.Get("ProxyTimeout", 3000)));

            foreach (string Line in Lines.Take(AccountManager.General.Get("ProxyTestLimit", 10)))
            {
                if (!TryReadProxy(Line, out string Address, out NetworkCredential Login) || !await Works(Address, Login, Longest)) continue;

                UsesProxy = true;
                ProxyLogin = Login;

                return Address;
            }

            Program.Logger.Warn($"Proxies are turned on, but none that was tried works, so {OwnAddress}");

            return null;
        }

        /// <summary>Reads [protocol://]ip:port[@user:pass]. Address is protocol://ip:port; Login is null without a name and password.</summary>
        internal static bool TryReadProxy(string Line, out string Address, out NetworkCredential Login)
        {
            Address = null;
            Login = null;

            string Server = (Line ?? string.Empty).Trim(), Protocol = "http";
            int At = Server.IndexOf('@'); // the first: a password can have more

            if (At >= 0)
            {
                string Both = Server.Substring(At + 1);
                int Colon = Both.IndexOf(':'); // here too

                if (Colon >= 0) Login = new NetworkCredential(Both.Substring(0, Colon), Both.Substring(Colon + 1));

                Server = Server.Substring(0, At);
            }

            int Slashes = Server.IndexOf("://", StringComparison.Ordinal);

            if (Slashes >= 0)
            {
                Protocol = Server.Substring(0, Slashes).ToLowerInvariant();
                Server = Server.Substring(Slashes + 3);
            }

            int Last = Server.LastIndexOf(':');

            string Host = Last > 0 ? Server.Substring(0, Last) : string.Empty;

            // The address becomes part of the browser's command line, so nothing but a host and a port may be in it. The characters are
            // looked at as well: what follows the "%" of an IPv6 address may be anything, also blanks and switches. The browser has no socks4a.
            if (!(Protocol is "http" or "https" or "socks4" or "socks5") || Host.Length == 0 || !Host.All(Each => char.IsAsciiLetterOrDigit(Each) || Each is '.' or '-' or '_' or ':' or '[' or ']') || Uri.CheckHostName(Host) == UriHostNameType.Unknown
                || !ushort.TryParse(Server.AsSpan(Last + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ushort Port) || Port == 0)
            {
                Login = null;

                return false;
            }

            Address = $"{Protocol}://{Host}:{Port}";

            return true;
        }

        /// <summary>Whether what asks for a name and password is the proxy itself, not a website behind it.</summary>
        internal static bool IsProxy(string Asking, string Proxy) =>
            Uri.TryCreate(Asking, UriKind.Absolute, out Uri By) && Uri.TryCreate(Proxy, UriKind.Absolute, out Uri Ours) && By.Port == Ours.Port && string.Equals(By.Host, Ours.Host, StringComparison.OrdinalIgnoreCase);

        private static async Task<bool> Works(string Address, NetworkCredential Login, TimeSpan Longest)
        {
            try
            {
                using HttpClient Through = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(Address) { Credentials = Login }, UseProxy = true, UseCookies = false }) { Timeout = Longest };
                using HttpResponseMessage Answer = await Through.GetAsync("https://auth.roblox.com/", HttpCompletionOption.ResponseHeadersRead);

                return Answer.IsSuccessStatusCode;
            }
            catch (Exception) { return false; } // whatever is wrong with it, the next one is tried
        }

        /// <summary>Works out places next to each other for windows of this size. Call before opening several; each then gets one with <see cref="Tile"/>.</summary>
        public static void Arrange(Vector2 Each)
        {
            Grid = new List<Vector2>();

            if (Each.X < 1 || Each.Y < 1) return;

            // The main screen starts at 0,0; one to the left of it or above it makes all of them together start below that
            double Right = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth;
            double LastTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Each.Y / 2; // at least half of the window is on the screen

            for (Vector2 Next = Vector2.Zero; Next.X < Right; Next = new Vector2(Next.X + Each.X, 0))
                for (; Next.Y < LastTop; Next.Y += Each.Y) Grid.Add(Next);
        }
    }

    /// <summary>BrowserConfig.json: what the user wants to happen in every browser window. The names are the file's. Any of them can be null.</summary>
    internal class BrowserExtras
    {
#pragma warning disable CS0649 // only the file fills them in
        /// <summary>Addresses to open before the page itself, each with the script to run there.</summary>
        [JsonProperty("PreNavigateActions")] public Dictionary<string, string> FirstPages;

        [JsonProperty("PreNavigateScripts")] public List<string> ScriptsBefore;
        [JsonProperty("PostNavigateScripts")] public List<string> ScriptsAfter;

        /// <summary>Extra switches for the browser's command line.</summary>
        [JsonProperty("CustomArguments")] public List<string> Switches;
#pragma warning restore CS0649
    }
}
