using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WebSocketSharp.Net.WebSockets;
using WebSocketSharp.Server;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// Account Control ("Nexus"): a local websocket server that Roblox clients running Nexus.lua connect to,
    /// plus the timers that relaunch, minimize and close Roblox for the controlled accounts.
    ///
    /// It runs in the background from the moment it is started, whether or not the Account Control page is open.
    /// The page shows <see cref="Accounts"/>, <see cref="Output"/> and <see cref="Elements"/> and calls the methods here.
    /// </summary>
    public static class NexusServer
    {
        private const int MaxElements = 200; // script-made controls; more than this are ignored
        private const int MaxOutputLines = 500; // older lines are dropped so a chatty script cannot grow memory without limit

        private static readonly string ACFile = Path.Combine(Environment.CurrentDirectory, "AccountControlData.json");
        private static readonly object SaveLock = new object();

        private static WebSocketServer Server;
        private static System.Timers.Timer RelaunchTimer, MinimizeTimer, CloseTimer;
        private static StreamWriter OutputWriter;
        private static int RelaunchBusy;
        private static bool AccountsLoaded;

        private static IniSection Settings => AccountManager.AccountControl;

        public static bool Running { get; private set; }

        /// <summary>The port and reach the server was started with (settings changed since then only apply after a restart).</summary>
        public static int ListeningPort { get; private set; }
        public static bool ListeningExternally { get; private set; }

        /// <summary>The server started or stopped. Raised on the thread that started or stopped it.</summary>
        public static event Action RunningChanged;

        /// <summary>The controlled accounts. Lock it when changing or enumerating it away from the interface thread.</summary>
        public static List<ControlledAccount> Accounts = new List<ControlledAccount>();

        public static readonly ConcurrentDictionary<WebSocketContext, ControlledAccount> ContextList = new ConcurrentDictionary<WebSocketContext, ControlledAccount>();

        /// <summary>Lines logged by scripts, newest last. Only changed on the interface thread, so a list can bind to it directly.</summary>
        public static readonly ObservableCollection<string> Output = new ObservableCollection<string>();

        /// <summary>Buttons, text boxes and labels that scripts asked for. Only changed on the interface thread.</summary>
        public static readonly ObservableCollection<NexusElement> Elements = new ObservableCollection<NexusElement>();

        /// <summary>Accounts were added to or removed from <see cref="Accounts"/>. May be raised on any thread.</summary>
        public static event Action AccountsChanged;

        #region Settings

        private static int Clamped(string Name, int Fallback, int Minimum, int Maximum) =>
            Settings.Exists(Name) && int.TryParse(Settings.Get(Name), out int Saved) ? Math.Max(Minimum, Math.Min(Maximum, Saved)) : Fallback;

        public static int RelaunchDelay => Clamped("RelaunchDelay", 60, 1, 3600);
        public static int LauncherDelay => Clamped("LauncherDelayNumber", 9, 1, 3600);
        public static int Port => Clamped("NexusPort", 5242, 1, 65535);
        public static int AutoMinimizeInterval => Clamped("AutoMinimizeInterval", 5, 2, 3000);
        public static int AutoCloseInterval => Clamped("AutoCloseInterval", 20, 1, 6000);
        public static int MaxInstances => Clamped("MaxInstances", 25, 1, 500);

        /// <summary>0 = close each instance once it is older than the interval, 1 = close every instance each interval.</summary>
        public static int AutoCloseType => Clamped("AutoCloseType", 0, 0, 1);

        /// <summary>Saves one Account Control setting and re-reads the timers.</summary>
        public static void Set(string Name, string Value)
        {
            Settings.Set(Name, Value);
            AccountManager.SaveSettings();

            ApplyTimerSettings();
        }

        private static void ApplyTimerSettings()
        {
            if (!Running) return;

            RelaunchTimer.Interval = LauncherDelay * 1000;

            MinimizeTimer.Interval = AutoMinimizeInterval * 1000;
            MinimizeTimer.Enabled = Settings.Get<bool>("AutoMinimizeEnabled");

            CloseTimer.Interval = AutoCloseType == 0 ? 3000 : AutoCloseInterval * 60 * 1000;
            CloseTimer.Enabled = Settings.Get<bool>("AutoCloseEnabled");
        }

        #endregion

        #region Server

        /// <summary>Loads the controlled accounts and starts listening. Does nothing if it is already running.</summary>
        public static void Start()
        {
            if (Running) return;

            bool External = Settings.Get<bool>("AllowExternalConnections");
            int ListenPort = Port;

            try
            {
                Server = new WebSocketServer(External ? IPAddress.Any : IPAddress.Loopback, ListenPort, false);

#if DEBUG
                Server.Log.Level = WebSocketSharp.LogLevel.Debug;
#endif

                Server.AddWebSocketService<WebsocketServer>("/Nexus");
                Server.Start();
            }
            catch (Exception x)
            {
                Server = null;

                Program.Logger.Error($"Failed to start Account Control: {x}");

                MessageBox.Show($"Account Control could not start listening on port {ListenPort}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            ListeningPort = ListenPort;
            ListeningExternally = External;
            Running = true;

            EnsureLoaded();

            RelaunchTimer = new System.Timers.Timer { AutoReset = true };
            RelaunchTimer.Elapsed += (s, e) => RelaunchTick();

            MinimizeTimer = new System.Timers.Timer { AutoReset = true };
            MinimizeTimer.Elapsed += (s, e) => MinimizeRoblox();

            CloseTimer = new System.Timers.Timer { AutoReset = true };
            CloseTimer.Elapsed += (s, e) => CloseTick();

            ApplyTimerSettings();

            RelaunchTimer.Start();

            RunningChanged?.Invoke();
        }

        /// <summary>Stops listening, disconnects every client and stops the relaunch, minimize and close timers.</summary>
        public static void Stop()
        {
            if (!Running) return;

            Running = false;

            RelaunchTimer.Dispose();
            MinimizeTimer.Dispose();
            CloseTimer.Dispose();

            try
            {
                Server.Log.Output = (Data, Path) => { }; // its accept loop reports the closed socket as a fatal error on the way out
                Server.Stop();
            }
            catch (Exception x) { Program.Logger.Error($"Failed to stop Account Control cleanly: {x.Message}"); }

            Server = null;

            ControlledAccount[] Connected;

            lock (Accounts) Connected = Accounts.Where(Each => Each.IsOnline).ToArray();

            foreach (ControlledAccount account in Connected) account.Disconnect();

            lock (SaveLock)
            {
                OutputWriter?.Dispose();
                OutputWriter = null;
            }

            RunningChanged?.Invoke();
        }

        /// <summary>Sends a message to the ticked accounts, or to every connected account.</summary>
        public static void EmitMessage(string Message, bool ToAll = false)
        {
            ControlledAccount[] Targets;

            lock (Accounts) Targets = Accounts.Where(Each => ToAll || Each.IsChecked).ToArray();

            foreach (ControlledAccount account in Targets)
                try { account.SendMessage(Message); }
                catch (Exception x) { Program.Logger.Error($"Failed to send to {account.Username}: {x.Message}"); }
        }

        /// <summary>
        /// This install's Account Control key: random, made the first time it is needed and kept in the settings. The Nexus.lua
        /// that "Get Nexus.lua" saves sends it, which lets a client connect from another PC (and proves it is not a web page).
        /// </summary>
        public static string ConnectionKey
        {
            get
            {
                lock (KeyLock)
                {
                    string Key = Settings.Get("ConnectionKey");

                    if (string.IsNullOrEmpty(Key) || Key.Length < 32)
                    {
                        Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

                        Settings.Set("ConnectionKey", Key);
                        AccountManager.SaveSettings();
                    }

                    return Key;
                }
            }
        }

        private static readonly object KeyLock = new object();

        public static bool IsConnectionKey(string Sent) =>
            !string.IsNullOrEmpty(Sent) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sent), Encoding.UTF8.GetBytes(ConnectionKey));

        private static DateTime LastRefusalLogged = DateTime.MinValue;

        /// <summary>Logs a refused connection, at most once every 10 seconds so a flood of them can't fill the output.</summary>
        public static void LogRefusal(string Message)
        {
            if ((DateTime.Now - LastRefusalLogged).TotalSeconds < 10) return;

            LastRefusalLogged = DateTime.Now;

            Program.Logger.Warn($"Account Control: {Message}");
            LogMessage(Message);
        }

        public static ControlledAccount Find(string Username)
        {
            lock (Accounts) return Accounts.FirstOrDefault(Each => Each.Username == Username);
        }

        #endregion

        #region Accounts

        public static void SaveAccounts()
        {
            lock (SaveLock)
            {
                string Json;

                lock (Accounts) Json = JsonConvert.SerializeObject(Accounts);

                File.WriteAllText(ACFile, Json);
            }
        }

        /// <summary>Reads the saved controlled accounts the first time it is called, so they can be looked at and edited before the server is started.</summary>
        public static void EnsureLoaded()
        {
            if (AccountsLoaded) return;

            AccountsLoaded = true;

            LoadAccounts();
        }

        private static void LoadAccounts()
        {
            if (!File.Exists(ACFile)) return;

            try
            {
                string JSON = File.ReadAllText(ACFile);

                if (string.IsNullOrEmpty(JSON)) return;

                List<ControlledAccount> Loaded = JsonConvert.DeserializeObject<List<ControlledAccount>>(JSON) ?? new List<ControlledAccount>();
                Account[] Known = AccountManager.AccountsList.ToArray();

                foreach (ControlledAccount cAccount in Loaded)
                    cAccount.LinkedAccount = Known.FirstOrDefault(x => x.Username == cAccount.Username);

                Loaded.RemoveAll(x => x.LinkedAccount == null);

                lock (Accounts)
                {
                    Accounts.Clear();
                    Accounts.AddRange(Loaded);
                }
            }
            catch (Exception x) { Program.Logger.Error($"Failed to load {ACFile}: {x.Message}"); }

            AccountsChanged?.Invoke();
        }

        /// <summary>Puts accounts under Account Control. Returns how many were not already there.</summary>
        public static int AddAccounts(IEnumerable<Account> Added)
        {
            int Count = 0;

            EnsureLoaded(); // otherwise saving below would overwrite the accounts already on disk

            lock (Accounts)
                foreach (Account account in Added)
                    if (account != null && !Accounts.Exists(x => x.LinkedAccount == account))
                    {
                        Accounts.Add(new ControlledAccount(account));
                        Count++;
                    }

            if (Count > 0)
            {
                SaveAccounts();
                AccountsChanged?.Invoke();
            }

            return Count;
        }

        public static void RemoveAccounts(IEnumerable<ControlledAccount> Removed)
        {
            lock (Accounts)
                foreach (ControlledAccount account in Removed.ToList())
                    Accounts.Remove(account);

            SaveAccounts();
            AccountsChanged?.Invoke();
        }

        #endregion

        #region Output and script-made controls

        /// <summary>Adds a line to the output (and to the output file when that is turned on). Safe from any thread.</summary>
        public static void LogMessage(string Message)
        {
            if (Message == null) return;

            if (Settings.Get<bool>("SaveOutput"))
                try
                {
                    lock (SaveLock)
                    {
                        if (OutputWriter == null)
                        {
                            Directory.CreateDirectory("Output");

                            OutputWriter = File.AppendText("Output/Output_" + DateTime.Now.ToString("MM dd.hh mm") + ".txt");
                            OutputWriter.AutoFlush = true;
                        }

                        OutputWriter.WriteLine(Message);
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Failed to write Nexus output: {x.Message}"); }

            Ui.Post(() =>
            {
                while (Output.Count >= MaxOutputLines) Output.RemoveAt(0);

                Output.Add(Message);
            });
        }

        /// <summary>Adds a control a script asked for, unless one with that name already exists. Safe from any thread.</summary>
        public static void AddElement(NexusElement Element)
        {
            Ui.Post(() =>
            {
                if (Elements.Count >= MaxElements) return;
                if (Element.Kind != CommandCreateElement.NewLine && Elements.Any(Existing => Existing.Name == Element.Name)) return;

                Elements.Add(Element);
            });
        }

        public static string GetTextFromElement(string Name)
        {
            string Text = string.Empty;

            Ui.Invoke(() => Text = Elements.FirstOrDefault(Existing => Existing.Name == Name)?.Text ?? string.Empty);

            return Text;
        }

        #endregion

        #region Roblox windows

        public static void MinimizeRoblox()
        {
            foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
                using (p)
                    try { Utilities.PostMessage(p.MainWindowHandle, 0x0112, 0xF020, 0); } catch { }
        }

        public static void CloseRoblox()
        {
            foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
                using (p)
                    try { p.Kill(); } catch { }
        }

        private static void CloseTick()
        {
            if (!Running) return;

            Process[] Processes = Process.GetProcessesByName("RobloxPlayerBeta");

            try
            {
                int ActualCount = 0, Limit = MaxInstances, Type = AutoCloseType, Minutes = AutoCloseInterval;

                foreach (Process p in Processes)
                    try { if (p.MainWindowHandle != IntPtr.Zero) ActualCount++; } catch { }

                foreach (Process p in Processes)
                    try
                    { // Roblox's second process has elevated permissions meaning we won't be able to kill the second process unless we also have elevated permissions.
                        if (ActualCount > Limit)
                            p.Kill();
                        else if (Type == 0 && (DateTime.Now - p.StartTime).TotalMinutes > Minutes) // Per Instance
                            p.Kill();
                        else if (Type == 1) // Global
                            p.Kill();
                    }
                    catch (Exception x) { Program.Logger.Error($"AutoClose: Cannot access Roblox process ({p.Id}): {x.Message}"); }
            }
            finally
            {
                foreach (Process p in Processes) p.Dispose();
            }
        }

        private static void ClearDeadProcesses()
        {
            foreach (Process process in Process.GetProcessesByName("RobloxPlayerBeta"))
                using (process)
                    try
                    {
                        if (Utilities.MD5(process.MainWindowTitle) == "6B19DD3A0E36191A937AB6FD96869A9D")
                            process.Kill();
                    }
                    catch { }
        }

        #endregion

        #region Auto relaunch

        private static async void RelaunchTick()
        {
            if (!Running || Interlocked.Exchange(ref RelaunchBusy, 1) == 1) return; // stopped, or the previous tick is still launching

            try
            {
                double Delay = RelaunchDelay;

                if (Settings.Get<bool>("InternetCheck") && !Utilities.IsConnectedToInternet()) return;

                ControlledAccount[] Snapshot;

                lock (Accounts) Snapshot = Accounts.ToArray();

                if (Snapshot.Length == 0) return;

                bool UsePresence = Settings.Get<bool>("UsePresence");

                if (UsePresence) await Presence.UpdatePresence(Snapshot.Select(a => a.LinkedAccount.UserID).ToArray());

                foreach (ControlledAccount account in Snapshot)
                {
                    if (!Running) break;
                    if (!account.AutoRelaunch) continue;

                    if ((UsePresence && account.LinkedAccount.Presence?.userPresenceType != UserPresenceType.InGame) || (!UsePresence && (DateTime.Now - account.LastPing).TotalSeconds > account.RelaunchDelay))
                    {
                        Program.Logger.Info($"Relaunch Delay: {Delay} | Current Time: {DateTime.Now}");
                        Program.Logger.Info($"Relaunching {account.Username} to {account.PlaceId}, time since last relaunch: {(DateTime.Now - account.LastPing).TotalSeconds} seconds [{account.LastPing}] | Linked: {account.LinkedAccount}");

                        account.LastPing = DateTime.Now;
                        account.RelaunchDelay = Delay;

                        await account.LinkedAccount.JoinServer(account.PlaceId, account.JobId);

                        break;
                    }
                }

                ClearDeadProcesses();
            }
            catch (Exception x) { Program.Logger.Error($"An error occured launching an account from auto relaunch: {x.Message} Trace: {x.StackTrace}"); }
            finally { Interlocked.Exchange(ref RelaunchBusy, 0); }
        }

        #endregion
    }

    /// <summary>A control that a script created in the Account Control panel.</summary>
    public sealed class NexusElement : INotifyPropertyChanged
    {
        private string _Text;

        public event PropertyChangedEventHandler PropertyChanged;

        public CommandCreateElement Kind { get; set; }
        public string Name { get; set; }

        /// <summary>The caption of a button or label, or what is typed in a text or number box.</summary>
        public string Text
        {
            get => _Text;
            set { if (_Text == value) return; _Text = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text))); }
        }

        public double Width { get; set; } = 75;
        public double Height { get; set; } = 22;

        /// <summary>Left, top, right, bottom.</summary>
        public int[] Margin { get; set; } = { 3, 2, 3, 3 };

        // Number boxes only.
        public int Decimals { get; set; }
        public decimal Increment { get; set; } = 1;
    }
}
