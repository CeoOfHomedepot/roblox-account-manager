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
    /// It is hosted by WebView2, the Edge engine that ships with Windows, so the app no longer
    /// bundles or downloads its own copy of Chromium. Every window gets a private, throwaway
    /// profile: cookies never leak between accounts and nothing is left on disk afterwards.
    /// </summary>
    internal class AccountBrowser
    {
        private const string RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        private static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flam's Account Manager", "WebView2");
        private static readonly Dictionary<string, Task<CoreWebView2Environment>> Environments = new Dictionary<string, Task<CoreWebView2Environment>>();
        private static readonly Lazy<BrowserConfig> Config = new Lazy<BrowserConfig>(LoadConfig);

        private const string ProfilePrefix = "ram";

        private static readonly System.Windows.Media.Brush PageBackground = Ui.Frozen(25, 27, 29); // matches Roblox's dark pages while they load

        private static Dictionary<int, Vector2> ScreenGrid;

        private Window Window;
        private bool WindowClosed;
        private WebView2 View;
        private NetworkCredential ProxyCredential;
        private string Password;
        private bool LoginMode;
        private bool AccountAdded;
        private bool UsingProxy;

        public Vector2 Size = new Vector2(880, 740), Position;
        public int Index = -1;

        public bool IsOpen => Window != null && !WindowClosed && View?.CoreWebView2 != null;

        private readonly TaskCompletionSource<bool> ClosedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The account a sign-in in this window added or refreshed, once it has.</summary>
        public Account Added { get; private set; }

        public AccountBrowser() { }

        public AccountBrowser(Account account, string Url = null, string Script = null, Func<AccountBrowser, Task> PostNavigation = null)
        {
            _ = LaunchBrowser(Url ?? string.Empty, Script: Script, PostNavigation: PostNavigation, PostPageCreation: () =>
            {
                if (account.NeedsLogin) return Task.CompletedTask; // imported and not signed in yet: there is no cookie to browse with

                CoreWebView2Cookie Cookie = View.CoreWebView2.CookieManager.CreateCookie(".ROBLOSECURITY", account.SecurityToken, ".roblox.com", "/");

                Cookie.Expires = DateTime.Now.AddYears(1);
                Cookie.IsHttpOnly = true;
                Cookie.IsSecure = true;

                View.CoreWebView2.CookieManager.AddOrUpdateCookie(Cookie);

                // Roblox's website may renew the cookie while the window is open: keep the newest, and save it when the window closes
                string Original = account.SecurityToken, Latest = null;

                async Task ReadCookie()
                {
                    try
                    {
                        if (!IsOpen) return;

                        // The site may set the new one for www only, next to the original one for all of roblox.com: take the newest
                        // that differs from the original (the list is oldest first)
                        List<string> Found = (await View.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com/")).Where(x => x.Name == ".ROBLOSECURITY" && !string.IsNullOrEmpty(x.Value)).Select(x => x.Value).ToList();

                        if (Found.Count > 0) Latest = Found.LastOrDefault(Value => Value != Original) ?? Found[0];
                    }
                    catch (Exception x) when (x is InvalidOperationException || x is System.Runtime.InteropServices.COMException || x is ObjectDisposedException || x is NullReferenceException) { } // the window closed meanwhile
                    catch (Exception x) { Program.Logger.Error($"Could not read the cookie of {account.Username}'s browser window: {x.GetType().Name}"); } // never the value
                }

                // After each page, and every half minute (the site can renew it in a request of its own, without a new page)
                System.Windows.Threading.DispatcherTimer Every = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };

                Every.Tick += async (s, e) => await ReadCookie();
                Every.Start();

                View.CoreWebView2.NavigationCompleted += async (s, e) => await ReadCookie();

                // One last look as the window closes: the site may have renewed it since the last one
                bool LastLook = false;

                Window.Closing += async (s, e) =>
                {
                    if (LastLook || !IsOpen) return;

                    e.Cancel = true;
                    LastLook = true;

                    try { await ReadCookie(); }
                    finally { Close(); }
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

                return Task.CompletedTask;
            });
        }

        /// <summary>Whether the WebView2 runtime is installed (it is part of Windows 11 and of up-to-date Windows 10).</summary>
        public static bool IsRuntimeAvailable(out string Version)
        {
            try { Version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { Version = null; }

            return !string.IsNullOrEmpty(Version);
        }

        public static string RuntimeDownloadLink => RuntimeDownloadUrl;

        /// <summary>
        /// BrowserConfig.json runs its scripts inside signed-in Roblox pages, so it is only read from the app's data folder
        /// (%LOCALAPPDATA%\Roblox Account Manager), where websites can't drop files. One found next to the app, where they
        /// can, is moved there only if the user says it is theirs, and never if it was downloaded from the internet.
        /// </summary>
        private static BrowserConfig LoadConfig()
        {
            BrowserConfig Loaded = null;

            try
            {
                string ConfigPath = Path.Combine(LocalFiles.AppDataFolder, "BrowserConfig.json");
                string NextToApp = Path.Combine(Environment.CurrentDirectory, "BrowserConfig.json");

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

                if (File.Exists(ConfigPath)) File.ReadAllText(ConfigPath).TryParseJson(out Loaded);

                // Remote debugging lets any program on the PC read every cookie in the browser. Checked anywhere in each entry,
                // because the entries are joined with spaces and one entry can hold several switches.
                Loaded?.CustomArguments?.RemoveAll(Argument => Argument == null || Argument.Contains("remote-debugging", StringComparison.OrdinalIgnoreCase) || Argument.Contains("remote-allow-origins", StringComparison.OrdinalIgnoreCase));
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

                if (Config.Value?.CustomArguments != null) Args.AddRange(Config.Value.CustomArguments);
                if (!string.IsNullOrEmpty(ProxyServer)) Args.Add($"--proxy-server={ProxyServer}");

                string Folder = string.IsNullOrEmpty(ProxyServer) ? DataFolder : $"{DataFolder}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ProxyServer)), 0, 6)}";

                RemoveStaleProfiles(Folder);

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

        public async Task LaunchBrowser(string Url = "https://roblox.com/", Func<Task> PostPageCreation = null, Func<AccountBrowser, Task> PostNavigation = null, string Script = null)
        {
            if (string.IsNullOrEmpty(Url)) Url = "https://roblox.com/";

            if (!IsRuntimeAvailable(out _))
            {
                if (MessageBox.Show("The Microsoft Edge WebView2 Runtime is required to open a browser window, and it was not found on this PC.\n\nOpen the download page now?", "Flam's Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    Utilities.OpenUrl(RuntimeDownloadUrl);

                return;
            }

            if (Index >= 0 && ScreenGrid != null && ScreenGrid.Count > 0)
                Position = ScreenGrid[Index % ScreenGrid.Count];
            else
                Position = new Vector2((float)(SystemParameters.WorkArea.Left + SystemParameters.WorkArea.Width / 2 - Size.X / 2), (float)(SystemParameters.WorkArea.Top + SystemParameters.WorkArea.Height / 2 - Size.Y / 2));

            string ProxyServer = await PickProxy();

            UsingProxy = !string.IsNullOrEmpty(ProxyServer);

            Window = new Window
            {
                Title = "Flam's Account Manager",
                Icon = Ui.AppIcon,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = Position.X,
                Top = Position.Y,
                Width = Size.X,
                Height = Size.Y,
                Background = PageBackground
            };

            View = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(25, 27, 29) };

            Window.Content = View;
            Window.Closed += (s, e) => { WindowClosed = true; CleanUp(); ClosedSource.TrySetResult(true); };

            Window.Show();

            CoreWebView2Environment BrowserEnvironment = await GetEnvironment(ProxyServer);
            CoreWebView2ControllerOptions ControllerOptions = BrowserEnvironment.CreateCoreWebView2ControllerOptions();

            // A unique InPrivate profile per window is what keeps accounts isolated from each other.
            ControllerOptions.ProfileName = $"{ProfilePrefix}{Guid.NewGuid():N}";
            ControllerOptions.IsInPrivateModeEnabled = true;

            await View.EnsureCoreWebView2Async(BrowserEnvironment, ControllerOptions);

            if (!IsOpen) return; // closed while the browser was starting

            View.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            View.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            View.CoreWebView2.DocumentTitleChanged += (s, e) => { if (IsOpen) Window.Title = $"{View.CoreWebView2.DocumentTitle} - Flam's Account Manager"; };
            View.CoreWebView2.NewWindowRequested += (s, e) => { e.Handled = true; if (IsOpen) View.CoreWebView2.Navigate(e.Uri); }; // keep popups inside the isolated profile

            if (ProxyCredential != null)
                View.CoreWebView2.BasicAuthenticationRequested += (s, e) =>
                {
                    e.Response.UserName = ProxyCredential.UserName;
                    e.Response.Password = ProxyCredential.Password;
                };

            if (Config.Value?.PreNavigateActions != null)
                foreach (var Action in Config.Value.PreNavigateActions)
                {
                    if (!Uri.IsWellFormedUriString(Action.Key, UriKind.Absolute)) continue;

                    await Navigate(Action.Key);
                    await Evaluate(Action.Value);
                }

            if (Config.Value?.PreNavigateScripts != null)
                foreach (string PreScript in Config.Value.PreNavigateScripts)
                    await Evaluate(PreScript);

            if (PostPageCreation != null) try { await PostPageCreation(); } catch (Exception x) { Program.Logger.Error($"[AccountBrowser] PostPageCreation failed: {x}"); }

            await Navigate(Url);

            if (!string.IsNullOrEmpty(Script)) await Evaluate(Script);

            if (PostNavigation != null) try { await PostNavigation(this); } catch (Exception x) { Program.Logger.Error($"[AccountBrowser] PostNavigation failed: {x}"); }

            if (Config.Value?.PostNavigateScripts != null)
                foreach (string PostScript in Config.Value.PostNavigateScripts)
                    await Evaluate(PostScript);
        }

        public Task Login(string Username = "", string Password = "") =>
            LaunchBrowser("https://www.roblox.com/login", PostNavigation: Browser => Browser.LoginTask(Username, Password));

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

            return Added;
        }

        /// <summary>Watches this window for a completed sign-in and, optionally, pre-fills the login form.</summary>
        public async Task LoginTask(string Username = "", string Password = "")
        {
            if (!IsOpen) return;

            if (!LoginMode)
            {
                LoginMode = true;

                View.CoreWebView2.WebResourceResponseReceived += OnResponseReceived;
                View.CoreWebView2.SourceChanged += OnSourceChanged;
            }

            await Evaluate(@"document.body.classList.remove(""light-theme"");document.body.classList.add(""dark-theme"");");

            if (string.IsNullOrEmpty(Username) && string.IsNullOrEmpty(Password)) return;

            // Roblox's login form is React-driven, so the value has to be set through the native setter for it to register.
            string Fill = @"(async (username, password) => {
    const find = (selector, timeout) => new Promise(resolve => { const start = Date.now(); (function poll() { const e = document.querySelector(selector); if (e) resolve(e); else if (Date.now() - start > timeout) resolve(null); else setTimeout(poll, 100); })(); });
    const set = (element, value) => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(element, value); element.dispatchEvent(new Event('input', { bubbles: true })); element.dispatchEvent(new Event('change', { bubbles: true })); };
    const user = username ? await find('#login-username', 5000) : null; if (user) set(user, username);
    const pass = password ? await find('#login-password', 5000) : null; if (pass) set(pass, password);
    if (user && pass) { const button = document.querySelector('#login-button'); if (button) button.click(); }
    return true;
})(" + JsonConvert.SerializeObject(Username ?? string.Empty) + ", " + JsonConvert.SerializeObject(Password ?? string.Empty) + ")";

            try { await Evaluate(Fill); }
            catch (Exception x) { Program.Logger.Error($"An exception was caught while trying to automatically log in: {x}"); }
        }

        /// <summary>Loads a page and waits until it has finished (or failed) loading.</summary>
        public async Task Navigate(string Url, int TimeoutMs = 300000)
        {
            if (!IsOpen) return;

            var Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Completed(object s, CoreWebView2NavigationCompletedEventArgs e) => Completion.TrySetResult(e.IsSuccess);

            View.CoreWebView2.NavigationCompleted += Completed;

            try
            {
                View.CoreWebView2.Navigate(Url);

                await Task.WhenAny(Completion.Task, Task.Delay(TimeoutMs));
            }
            catch (Exception x) { Program.Logger.Error($"[AccountBrowser] Failed to navigate to {Url}: {x.Message}"); }
            finally { if (IsOpen) View.CoreWebView2.NavigationCompleted -= Completed; }
        }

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
                Program.Logger.Error($"[AccountBrowser] Script failed: {x.Message}");

                return null;
            }
        }

        /// <summary>Waits for an element to appear and clicks it.</summary>
        public async Task<bool> WaitAndClick(string Selector, int TimeoutMs = 12000)
        {
            JToken Clicked = await Evaluate(@"((selector, timeout) => new Promise(resolve => { const start = Date.now(); (function poll() { const e = document.querySelector(selector); if (e) { e.click(); resolve(true); } else if (Date.now() - start > timeout) resolve(false); else setTimeout(poll, 100); })(); }))(" + JsonConvert.SerializeObject(Selector) + ", " + TimeoutMs + ")");

            return Clicked?.Type == JTokenType.Boolean && Clicked.Value<bool>();
        }

        private async void OnResponseReceived(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                if (AccountAdded || e.Response == null || e.Response.StatusCode != 200 || !string.Equals(e.Request.Method, "POST", StringComparison.OrdinalIgnoreCase)) return;
                if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri Url) || Url.Host != "auth.roblox.com") return;

                bool IsLogin = Url.AbsolutePath == "/v2/login" || Url.AbsolutePath == "/v2/signup";
                bool IsTwoStep = Regex.IsMatch(Url.AbsolutePath, "/users/[0-9]+/two-step-verification/login");

                if (!IsLogin && !IsTwoStep) return;

                if (IsLogin && e.Request.Content != null)
                {
                    string Body;

                    using (var Reader = new StreamReader(e.Request.Content, Encoding.UTF8))
                        Body = Reader.ReadToEnd();

                    if (Body.TryParseJson(out JObject LoginData) && LoginData?["password"]?.Value<string>() is string password && !string.IsNullOrEmpty(password) && LoginData?["ctype"]?.Value<string>()?.ToLowerInvariant() == "username")
                        Password = password;
                }

                await TryAddAccount();
            }
            catch (Exception x) { Program.Logger.Error($"[AccountBrowser] Failed to handle login response: {x}"); }
        }

        // Fallback for sign-in flows that never hit the endpoints above: landing on the home page means we are signed in.
        private async void OnSourceChanged(object sender, CoreWebView2SourceChangedEventArgs e)
        {
            try
            {
                if (!AccountAdded && IsOpen && View.CoreWebView2.Source.Contains("/home"))
                    await TryAddAccount();
            }
            catch (Exception x) { Program.Logger.Error($"[AccountBrowser] Failed to handle navigation: {x}"); }
        }

        private async Task TryAddAccount()
        {
            CoreWebView2Cookie Cookie = null;

            for (int Attempt = 0; Attempt < 10 && Cookie == null && IsOpen; Attempt++) // the cookie can land slightly after the response does
            {
                Cookie = (await View.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com/")).FirstOrDefault(x => x.Name == ".ROBLOSECURITY");

                if (Cookie == null) await Task.Delay(200);
            }

            if (Cookie == null || AccountAdded) return;

            AccountAdded = true;

            string Token = Cookie.Value, AccountJson = null, SavedPassword = Password;

            Password = null;

            if (UsingProxy) // the app's own requests do not go through the proxy, so fetch the account details from inside the page
            {
                await Task.Delay(1500);

                AccountJson = (await Evaluate("fetch('https://www.roblox.com/my/account/json', { credentials: 'include' }).then(x => x.text())"))?.Value<string>();
            }

            Added = await Task.Run(() => AccountManager.AddAccount(Token, SavedPassword, AccountJson)); // does blocking web requests, keep it off the UI thread

            Close();
        }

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
        /// Picks the first working proxy from proxies.txt when the "UseProxies" setting is on.
        /// Line format: [protocol://]ip:port[@user:pass], e.g. socks5://1.2.3.4:999@user:pass
        /// </summary>
        private async Task<string> PickProxy()
        {
            string ProxiesPath = Path.Combine(Environment.CurrentDirectory, "proxies.txt");

            if (!AccountManager.General.Get<bool>("UseProxies") || !File.Exists(ProxiesPath)) return null;

            int Timeout = AccountManager.General.Exists("ProxyTimeout") ? AccountManager.General.Get<int>("ProxyTimeout") : 3000;
            int Limit = AccountManager.General.Exists("ProxyTestLimit") ? AccountManager.General.Get<int>("ProxyTestLimit") : 10;

            foreach (string Line in File.ReadAllLines(ProxiesPath).Select(x => x.Trim()).Where(x => x.Length > 0).OrderBy(x => Random.Shared.Next()).Take(Limit))
            {
                try
                {
                    string Scheme = "http", Address = Line, Username = null, ProxyPassword = null;

                    if (Address.Contains("://"))
                    {
                        Scheme = Address.Substring(0, Address.IndexOf("://")).ToLowerInvariant();
                        Address = Address.Substring(Address.IndexOf("://") + 3);
                    }

                    if (Address.Contains('@'))
                    {
                        string Combo = Address.Substring(Address.IndexOf('@') + 1);

                        Address = Address.Substring(0, Address.IndexOf('@'));

                        if (Combo.Contains(':'))
                        {
                            Username = Combo.Substring(0, Combo.IndexOf(':'));
                            ProxyPassword = Combo.Substring(Combo.IndexOf(':') + 1);
                        }
                    }

                    string Server = $"{Scheme}://{Address}";
                    NetworkCredential Credential = Username != null ? new NetworkCredential(Username, ProxyPassword) : null;

                    using var Handler = new SocketsHttpHandler { Proxy = new WebProxy(Server) { Credentials = Credential }, UseProxy = true, UseCookies = false };
                    using var Client = new HttpClient(Handler) { Timeout = TimeSpan.FromMilliseconds(Timeout) };

                    (await Client.GetAsync("https://auth.roblox.com/")).EnsureSuccessStatusCode();

                    ProxyCredential = Credential;

                    return Server;
                }
                catch { } // dead proxy, try the next one
            }

            return null;
        }

        public static void CreateGrid(Vector2 Size)
        {
            ScreenGrid = new Dictionary<int, Vector2>();

            for (int x = 0; x < SystemParameters.VirtualScreenWidth; x += (int)Size.X)
                for (int y = 0; y < SystemParameters.VirtualScreenHeight - (Size.Y / 2); y += (int)Size.Y)
                    ScreenGrid.Add(ScreenGrid.Count, new Vector2(x, y));
        }
    }

    internal class BrowserConfig
    {
        public Dictionary<string, string> PreNavigateActions;

        public List<string> PreNavigateScripts;
        public List<string> PostNavigateScripts;

        public List<string> CustomArguments;
    }
}
