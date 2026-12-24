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

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// Account Control ("Nexus"): a local websocket server that Roblox clients running Nexus.lua connect to,
    /// plus the timers that relaunch, minimize and close Roblox for the controlled accounts.
    ///
    /// It runs in the background from the moment it is started, whether or not the Account Control page is open.
    /// The page shows <see cref="Accounts"/>, <see cref="Output"/> and <see cref="Elements"/> and calls the methods here.
    /// </summary>
    public static partial class NexusServer
    {
        private const int MaxElements = 200; // script-made controls; more than this are ignored
        private const int MaxOutputLines = 500; // older lines are dropped so a chatty script cannot grow memory without limit
        private const int MaxOutputLineLength = 4000; // shown lines only, the same as script output: a client can send a line of up to 256 KB

        private static readonly string ACFile = Path.Combine(Program.DataFolder, "AccountControlData.json");
        private static readonly object SaveLock = new object();

        private static NexusListener Server;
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

        public static readonly ConcurrentDictionary<NexusConnection, ControlledAccount> ContextList = new ConcurrentDictionary<NexusConnection, ControlledAccount>();

        /// <summary>Lines logged by scripts, newest last. Only changed on the interface thread, so a list can bind to it directly.</summary>
        public static readonly ObservableCollection<OutputLine> Output = new ObservableCollection<OutputLine>();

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

        /// <summary>Why it could not be started the last time, or null.</summary>
        internal static volatile string StartProblem;

        private static bool TellingWhyNot; // on the interface thread: the message that it could not start is open

        /// <summary>Loads the controlled accounts and starts listening. Does nothing if it is already running.</summary>
        /// <param name="Quiet">Started from a phone, which shows <see cref="StartProblem"/> itself: no message box is left on the PC for each try.</param>
        public static void Start(bool Quiet = false)
        {
            if (Running) return;

            bool External = Settings.Get<bool>("AllowExternalConnections");
            int ListenPort = Port;

            Shared.Load(); // before listening: a client that came in first would add to values that are not there yet, and take the place of the saved ones
            States.Load();
            ForgetStatesOfRemoved();
            StartJobs();

            try
            {
                Server = new NexusListener(External ? IPAddress.Any : IPAddress.Loopback, ListenPort);
            }
            catch (Exception x)
            {
                Server = null;

                Program.Logger.Error($"Failed to start Account Control: {x}");

                StartProblem = $"Account Control could not start listening on port {ListenPort}. {x.Message}";

                if (Quiet) return;

                // Posted: at start-up the update checks come after this, and with the window hidden an answer can take days
                Ui.Post(() =>
                {
                    if (TellingWhyNot) return; // a phone can ask again and again: one message at a time

                    TellingWhyNot = true;

                    try { MessageBox.Show($"Account Control could not start listening on port {ListenPort}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                    finally { TellingWhyNot = false; }
                });

                return;
            }

            ListeningPort = ListenPort;
            ListeningExternally = External;
            StartProblem = null;
            Running = true;

            EnsureLoaded();

            lock (Accounts) foreach (ControlledAccount Each in Accounts) Each.RelaunchTold = null; // what was told before it was stopped is no news now

            RelaunchTimer = new System.Timers.Timer { AutoReset = true };
            RelaunchTimer.Elapsed += (s, e) => RelaunchTick();

            MinimizeTimer = new System.Timers.Timer { AutoReset = true };
            MinimizeTimer.Elapsed += (s, e) => MinimizeRoblox();

            CloseTimer = new System.Timers.Timer { AutoReset = true };
            CloseTimer.Elapsed += (s, e) => CloseTick();

            ApplyTimerSettings();

            RelaunchTimer.Start();

            TeamLink.Prepare();
            StartLocks();
            TeamLink.Start();

            RunningChanged?.Invoke();

            WarnWithoutPassword();
        }

        // Account Control used to let any client on this PC in. Now every client needs the key made from the web server
        // password, so without a password nobody gets in. Said in the output every start, and once in a message box for
        // someone who already uses Account Control and updates into this.
        private static void WarnWithoutPassword()
        {
            if (HasPassword) return;

            LogMessage(OutputKind.Warning, "Account Control is locked: no Roblox client can connect until you set a web server password of at least 6 characters (Settings page, Web server). Then click \"Get Nexus.lua\" on the Settings tab here and put the new file in your executor's autoexec folder.");

            bool Uses;

            lock (Accounts) Uses = Accounts.Count > 0;

            if (!Uses || Settings.Get<bool>("PasswordNoticeShown")) return;

            Settings.Set("PasswordNoticeShown", "true");
            AccountManager.SaveSettings();

            Ui.Post(() => MessageBox.Show("Account Control now needs a web server password.\n\nUntil you set one (Settings page, Web server, at least 6 characters), no Roblox client can connect. After setting it, click \"Get Nexus.lua\" on Account Control's Settings tab and replace the copy in your executor's autoexec folder: older copies of Nexus.lua no longer work.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }

        /// <summary>Stops listening, disconnects every client and stops the relaunch, minimize and close timers.</summary>
        public static void Stop()
        {
            if (!Running) return;

            Running = false;

            RelaunchTimer.Dispose();
            MinimizeTimer.Dispose();
            CloseTimer.Dispose();

            TeamLink.Stop();
            StopLocks();

            try
            {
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
        /// Account Control is locked with the Web API password (Settings > Web server). It is read each time, so a change in
        /// Settings applies to the next connection. Until a password of at least 6 characters is set, every client is refused.
        /// </summary>
        private static string Password
        {
            get
            {
                string Saved = AccountManager.WebServer?.Get("Password");

                return string.IsNullOrEmpty(Saved) || Saved.Length < 6 ? null : Saved;
            }
        }

        public static bool HasPassword => Password != null;

        /// <summary>
        /// What Nexus.lua sends to get in: a key worked out from the Web API password, not the password itself. Changing the
        /// password changes the key. Null without a password.
        ///
        /// Any script in an executor can read the key out of Nexus.lua, so it must not lead back to the password (which also
        /// opens the Web API). A plain hash would: a short password could be found by trying them all. So the key is made the
        /// slow way (PBKDF2, 600,000 rounds) with a random salt of this install's own. That makes each guess cost real time
        /// and makes tables worked out in advance useless; it still cannot protect a password that is easy to guess.
        /// </summary>
        public static string ConnectionKey
        {
            get
            {
                string Saved = Password;

                if (Saved == null) return null;

                lock (KeyLock)
                {
                    string Salt = Settings.Get("ConnectionSalt");

                    if (string.IsNullOrEmpty(Salt) || Salt.Length != 32 || !Salt.All(Uri.IsHexDigit))
                    {
                        Salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

                        Settings.Set("ConnectionSalt", Salt);
                        AccountManager.SaveSettings();
                    }

                    // Worked out once per password and salt: it takes a moment, and every connecting client asks for it
                    if (KeyFor != Saved + "\n" + Salt)
                    {
                        Key = Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Saved), Convert.FromHexString(Salt), KeyRounds, HashAlgorithmName.SHA256, 32)).ToLowerInvariant();
                        KeyFor = Saved + "\n" + Salt;
                    }

                    return Key;
                }
            }
        }

        private const int KeyRounds = 600000;

        private static readonly object KeyLock = new object();
        private static string Key, KeyFor;

        public static bool IsConnectionKey(string Sent)
        {
            string Key = ConnectionKey;

            return Key != null && !string.IsNullOrEmpty(Sent) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sent), Encoding.UTF8.GetBytes(Key));
        }

        private static DateTime LastRefusalLogged = DateTime.MinValue;

        /// <summary>Logs a refused connection, at most once every 10 seconds so a flood of them can't fill the output.</summary>
        public static void LogRefusal(string Message)
        {
            if ((DateTime.Now - LastRefusalLogged).TotalSeconds < 10) return;

            LastRefusalLogged = DateTime.Now;

            Program.Logger.Warn($"Account Control: {Message}");
            LogMessage(OutputKind.Warning, Message);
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

                try
                {
                    WholeFile.Write(ACFile, Target => Target.Write(Json));
                    SaveProblems.Saved("the Account Control list");
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Failed to save the Account Control list: {x.Message}");
                    SaveProblems.Failed("the Account Control list", x.Message, SaveAccounts);
                }
            }
        }

        /// <summary>Reads the saved controlled accounts the first time it is called, so they can be looked at and edited before the server is started.</summary>
        public static void EnsureLoaded()
        {
            if (AccountsLoaded) return;

            AccountsLoaded = true;

            LoadAccounts();

            AccountManager.AccountsChanged += Relink;
        }

        /// <summary>An account that was removed and signed in to again is a new one in the list: it takes the old one's place here, and gives it back after an undo.</summary>
        private static void Relink()
        {
            lock (Accounts)
                foreach (ControlledAccount Each in Accounts)
                    if (!AccountManager.IsListed(Each.LinkedAccount) && AccountManager.AccountsSnapshot().FirstOrDefault(Other => AccountManager.IsSame(Other, Each.LinkedAccount)) is Account Again
                        && !Accounts.Exists(Other => Other.LinkedAccount == Again)) Each.LinkedAccount = Again;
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

        /// <summary>Whether Account Control launches this account itself now: with Auto relaunch, or for the account that holds or shares it.</summary>
        internal static bool Launches(Account Owner)
        {
            if (!Running) return false;

            lock (Accounts) return Accounts.Exists(Each => Each.LinkedAccount == Owner && (Each.AutoRelaunch || Each.Shared || Each.LockedBy != null));
        }

        /// <summary>
        /// Whether this account's client still has to connect (again, after a teleport), and is launched again or closed when that takes too long.
        /// Only when it started or its script last pinged after Since: it may have no script at all.
        /// </summary>
        internal static bool AwaitsClient(Account Owner, DateTime Started, DateTime Since)
        {
            if (!Running) return false;

            lock (Accounts) return Accounts.Exists(Each => Each.LinkedAccount == Owner && !Each.IsOnline && (Started > Since || Each.LastPing > Since) && (Each.AutoRelaunch || Each.Launching || Each.AwaitingJoin != null));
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

        /// <summary>
        /// "Add to Account Control" from the interface: starts Account Control if it is stopped, then puts the accounts under it.
        /// Returns how many were not already there, or -1 when it could not start (Start has already said why). Interface thread.
        /// </summary>
        public static int AddAndStart(IEnumerable<Account> Added)
        {
            if (!Running) AccountManager.Resume(); // only the user adds accounts this way: launches are allowed again after a panic stop

            Start();

            if (!Running) return -1;

            return AddAccounts(Added);
        }

        public static void RemoveAccounts(IEnumerable<ControlledAccount> Removed)
        {
            lock (Accounts)
                foreach (ControlledAccount account in Removed.ToList())
                    Accounts.Remove(account);

            DropLocksOf(Removed.ToList());

            // A removed account's client is dropped too; left connected it could go on sending commands as an account that is gone
            foreach (ControlledAccount account in Removed.ToList())
            {
                account.Kick();
                RemoveElementsOf(account);
                ForgetErrorsOf(account);
                States.Load(); // Account Control may never have been started
                States.RemoveWhere(account.OwnsState);
            }

            StatDays.Forget(Removed.Select(Each => StateKey(Each.LinkedAccount, Each.Username)).ToHashSet().Contains);
            StatsChanged();

            SaveAccounts();
            AccountsChanged?.Invoke();
        }

        #endregion

        #region Output and script-made controls

        /// <summary>Adds a line to the output (and to the output file when that is turned on). Safe from any thread.</summary>
        public static void LogMessage(string Message) => LogMessage(OutputKind.Information, Message);

        public static void LogMessage(OutputKind Kind, string Message, ControlledAccount By = null)
        {
            if (Message == null) return;

            WriteOutput(By == null ? Message : $"{By.Username}: {Message}");
            ShowLine(new OutputLine(CleanLines(Message, MaxOutputLineLength) + (Message.Length > MaxOutputLineLength ? "..." : ""), Kind, By)); // the output file keeps all of it
        }

        private static void WriteOutput(string Message)
        {
            if (Settings.Get<bool>("SaveOutput"))
                try
                {
                    lock (SaveLock)
                    {
                        if (OutputWriter == null)
                        {
                            string Folder = Directory.CreateDirectory(Path.Combine(Program.DataFolder, "Output")).FullName;

                            OutputWriter = File.AppendText(Path.Combine(Folder, "Output_" + DateTime.Now.ToString("MM dd.hh mm") + ".txt"));
                            OutputWriter.AutoFlush = true;
                        }

                        OutputWriter.WriteLine(HiddenNames.Hide(Message));
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Failed to write Nexus output: {x.Message}"); }

        }

        // One that is shown already comes to the end again
        private static void ShowLine(OutputLine Line)
        {
            lock (WaitingOutput)
            {
                if (Line.Error != null) WaitingOutput.Remove(Line); // once is enough: one error that comes without end does not take the place of the others

                if (WaitingOutput.Count >= MaxOutputLines) WaitingOutput.RemoveAt(ToDrop(WaitingOutput)); // the newer lines would have pushed it out anyway

                WaitingOutput.Add(Line);

                if (OutputPlanned) return;

                OutputPlanned = true;
            }

            PlanOutput();
        }

        // Which line goes when there are too many: the oldest of whoever has the most, so one account that logs without end pushes out its own and not what the others have
        private static int ToDrop(IList<OutputLine> Of) => Of.IndexOf(Of.GroupBy(Each => Each.By).MaxBy(Each => Each.Count()).First());

        // Lines the output does not show yet. The window takes some at a time, after what the user does: a script that logs
        // without end neither freezes it nor fills the memory.
        private static readonly List<OutputLine> WaitingOutput = new List<OutputLine>();
        private static bool OutputPlanned;

        /// <summary>The line that comes to the end right now: a list takes the selection off it for that. On the interface thread.</summary>
        internal static OutputLine MovingLine { get; private set; }

        private static void PlanOutput() => Ui.Dispatcher?.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(ShowOutput));

        private static void ShowOutput()
        {
            System.Diagnostics.Stopwatch Busy = System.Diagnostics.Stopwatch.StartNew();

            while (Busy.ElapsedMilliseconds < 8)
            {
                OutputLine Line;

                lock (WaitingOutput)
                {
                    if (WaitingOutput.Count == 0) { OutputPlanned = false; return; }

                    Line = WaitingOutput[0];
                    WaitingOutput.RemoveAt(0);
                }

                int Shown = Line.Error == null ? -1 : Output.IndexOf(Line);

                if (Shown >= 0)
                {
                    MovingLine = Line;

                    try { Output.Move(Shown, Output.Count - 1); }
                    finally { MovingLine = null; }

                    continue;
                }

                while (Output.Count >= MaxOutputLines) Output.RemoveAt(ToDrop(Output));

                Output.Add(Line);

                if (Line.Error != null) lock (ErrorList) ErrorVersion++; // it may have happened again while it waited: its count is looked at once more
            }

            PlanOutput();
        }

        /// <summary>Empties the output and forgets the errors in it. On the interface thread.</summary>
        public static void ClearOutput()
        {
            lock (WaitingOutput) WaitingOutput.Clear();

            ClearErrors();
            Output.Clear();
        }

        /// <summary>Adds a control a script asked for, unless one with that name already exists. Safe from any thread.</summary>
        public static void AddElement(NexusElement Element)
        {
            AfterChanges(() =>
            {
                if (Elements.Count >= MaxElements)
                {
                    // Said once each time the panel fills up, not for every control after that
                    if (!ElementsFullLogged)
                    {
                        ElementsFullLogged = true;

                        string From = Element.Owner?.Username ?? "A script";
                        Program.Logger.Warn($"Account Control: the panel already holds {MaxElements} script-made controls; more are ignored");
                        LogMessage(OutputKind.Warning, $"{From} tried to add a control, but the panel already holds {MaxElements}; it and any more are ignored until some are removed (an account's controls are removed when it connects again or leaves Account Control).");
                    }

                    return;
                }

                if (Element.Kind != CommandCreateElement.NewLine && Elements.Any(Existing => Existing.Name == Element.Name)) return;

                Elements.Add(Element);
            }, Element.Owner);
        }

        private static bool ElementsFullLogged; // only touched on the interface thread

        // Also takes away a new line that has nothing to separate any more. A script can't remove those itself, so one that
        // makes its rows again and again would fill the panel with them. Only on the interface thread.
        private static void RemoveElementAt(int Index)
        {
            Elements.RemoveAt(Index);

            while (Index < Elements.Count && Elements[Index].Kind == CommandCreateElement.NewLine && (Index == 0 || Elements[Index - 1].Kind == CommandCreateElement.NewLine))
                Elements.RemoveAt(Index);
        }

        /// <summary>Takes away the controls the account's script made (it connected again, or left Account Control). Safe from any thread.</summary>
        public static void RemoveElementsOf(ControlledAccount Account)
        {
            AfterChanges(() =>
            {
                for (int i = Elements.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(Elements[i].Owner, Account))
                        RemoveElementAt(i);

                if (Elements.Count < MaxElements) ElementsFullLogged = false;
            });
        }

        /// <summary>Reads what a control holds, after everything scripts asked for before this, and passes it on.</summary>
        internal static void GetTextFromElement(ControlledAccount By, string Name, Action<string> Then) =>
            AfterChanges(() => Then(Elements.FirstOrDefault(Existing => Existing.Name == Name)?.Text ?? string.Empty), By);

        #endregion

        #region Roblox windows

        public static void MinimizeRoblox()
        {
            foreach (Process p in RobloxClients.Open())
                try { Utilities.PostMessage(p.MainWindowHandle, 0x0112, 0xF020, 0); } catch { }
        }

        public static void CloseRoblox()
        {
            AutoRejoin.CancelAll();

            foreach (Process p in RobloxClients.Open())
                try { p.Kill(); } catch { }
        }

        private static void CloseTick()
        {
            if (!Running) return;

            Process[] Processes = Process.GetProcessesByName(RobloxClients.ProcessName); // looked through twice, so not RobloxClients.Open

            try
            {
                int Limit = MaxInstances, Type = AutoCloseType, Minutes = AutoCloseInterval;

                List<Process> Windowed = new List<Process>();

                foreach (Process p in Processes)
                    try { if (p.MainWindowHandle != IntPtr.Zero) Windowed.Add(p); } catch { }

                // Over the limit, only the extras are closed: the newest ones, which are what pushed it over. The ones that
                // have been in their games longest are kept. A process whose start can't be read counts as oldest, so is kept.
                HashSet<Process> Extras = new HashSet<Process>(Windowed.Count > Limit
                    ? Windowed.OrderByDescending(GameStarted).Take(Windowed.Count - Limit)
                    : Enumerable.Empty<Process>());

                if (Extras.Count > 0)
                    Program.Logger.Info($"AutoClose: {Windowed.Count} Roblox clients are open and Max instances is {Limit}; closing the {Extras.Count} newest");

                foreach (Process p in Processes)
                    try
                    {
                        if (Extras.Contains(p))
                        {
                            RobloxBackground.CloseClient(p);
                            continue;
                        }

                        // Roblox's idle background process is not a client. Closing it while other Roblox clients are open
                        // makes every later launch crash (see RobloxBackground), so the time limits leave it alone.
                        if (Type == 0 && RobloxBackground.IsIdleBackground(p)) continue;

                        // Roblox's second process has elevated permissions meaning we won't be able to kill the second process unless we also have elevated permissions.
                        if (Type == 0 && (DateTime.Now - (RobloxBackground.AdoptedAt(p.Id) ?? p.StartTime)).TotalMinutes > Minutes) // Per Instance; a background process's own start can be hours before its game
                            RobloxBackground.CloseClient(p);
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

        // When the client's game started: a background process's own start can be hours before the launch handed to it.
        private static DateTime GameStarted(Process p)
        {
            try { return RobloxBackground.AdoptedAt(p.Id) ?? p.StartTime; }
            catch { return DateTime.MinValue; }
        }

        private static void ClearDeadProcesses()
        {
            foreach (Process process in RobloxClients.Open())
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
            if (!Running || AccountManager.Halted || Interlocked.Exchange(ref RelaunchBusy, 1) == 1) return; // stopped, or the previous tick is still launching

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
                    if (!account.AutoRelaunch || account.LinkedAccount.ClosedBySchedule || !AccountManager.IsListed(account.LinkedAccount)) continue; // or removed: it can't be launched

                    // An account another account holds is that account's to launch, and a shared one is launched when it is
                    // asked for: relaunching either here would fight its owner, or undo closing it when it was freed.
                    if (account.Shared || account.LockedBy != null || account.Launching) continue; // Launching: a rule of the Stats tab is at it

                    if (UsePresence && account.LinkedAccount.Presence?.userPresenceType == UserPresenceType.InGame) account.RelaunchTold = null;

                    // Presence says "not in game" for the whole time a launch is still loading, so after a relaunch it is
                    // only believed once the relaunch delay has passed; otherwise a slow launch would be relaunched every tick.
                    bool PresenceGone = UsePresence && account.LinkedAccount.Presence?.userPresenceType != UserPresenceType.InGame
                        && (DateTime.Now - account.LastRelaunch).TotalSeconds > Delay;

                    if (PresenceGone || (!UsePresence && (DateTime.Now - account.LastPing).TotalSeconds > account.RelaunchDelay))
                    {
                        Program.Logger.Info($"Relaunch Delay: {account.RelaunchDelay} | Current Time: {DateTime.Now}");
                        Program.Logger.Info($"Relaunching {account.Username} to {account.PlaceId}, time since last relaunch: {(DateTime.Now - account.LastPing).TotalSeconds} seconds [{account.LastPing}] | Linked: {account.LinkedAccount}");

                        account.LastPing = DateTime.Now;
                        account.LastRelaunch = DateTime.Now;
                        account.ScriptRelaunchDelay = null; // the new launch's script asks again if it wants its own

                        DateTime Asked = DateTime.UtcNow;
                        string Result = null;

                        try { Result = await Launcher(account.LinkedAccount, account.PlaceId, account.JobId, false); }
                        finally { TellRelaunched(account, Result?.Contains("Success") == true, UsePresence ? "was not in a game" : "stopped answering", Asked); }

                        break;
                    }
                }

                ClearDeadProcesses();
            }
            catch (Exception x) { Program.Logger.Error($"An error occured launching an account from auto relaunch: {x.Message} Trace: {x.StackTrace}"); }
            finally { Interlocked.Exchange(ref RelaunchBusy, 0); }
        }

        private static void TellRelaunched(ControlledAccount Target, bool Started, string Why, DateTime Asked)
        {
            if (Target.RelaunchTold == Started || AccountManager.WhyStopped(Asked) != null) return;

            if (UI.Notifier.Show("Account Control", () => $"{UI.Notifier.NameOf(Target.LinkedAccount)} {Why} and {(Started ? "was launched again" : "could not be launched again")}.", Started ? "relaunch" : null))
                Target.RelaunchTold = Started;
        }

        #endregion
    }

    /// <summary>A control that a script created in the Account Control panel.</summary>
    public sealed partial class NexusElement : INotifyPropertyChanged
    {
        private string _Text;

        public event PropertyChangedEventHandler PropertyChanged;

        public CommandCreateElement Kind { get; set; }
        public string Name { get; set; }

        /// <summary>The account whose script made it; its controls are taken away when it connects again.</summary>
        public ControlledAccount Owner { get; set; }

        /// <summary>The caption of a button or label, or what is typed in a text or number box.</summary>
        public string Text
        {
            get => _Text;
            set { if (_Text == value) return; _Text = value; Raise(nameof(Text)); Raise(nameof(IsOn)); Raise(nameof(Picked)); Raise(nameof(Typed)); Raise(nameof(Number)); }
        }

        private void Raise(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        public double Width { get; set; } = 75;
        public double Height { get; set; } = 22;

        /// <summary>Left, top, right, bottom.</summary>
        public int[] Margin { get; set; } = { 3, 2, 3, 3 };

        // Number boxes only.
        public int Decimals { get; set; }
        public decimal Increment { get; set; } = 1;
    }
}
