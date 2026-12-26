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

namespace RBX_Alt_Manager.Hive
{
    /// <summary>
    /// Account Control ("Hive"): a local websocket server that Roblox clients running Hive.lua connect to,
    /// plus the timers that relaunch, minimize and close Roblox for the controlled accounts.
    ///
    /// It runs in the background from the moment it is started, whether or not the Account Control page is open.
    /// The page shows <see cref="Accounts"/>, <see cref="Output"/> and <see cref="Elements"/> and calls the methods here.
    /// </summary>
    public static partial class HiveServer
    {
        private const int MaxElements = 200; // script-made controls; more than this are ignored
        private const int MaxOutputLines = 500; // older lines are dropped so a chatty script cannot grow memory without limit
        private const int MaxOutputLineLength = 4000; // shown lines only, the same as script output: a client can send a line of up to 256 KB

        private static readonly string ACFile = Path.Combine(Program.DataFolder, "AccountControlData.json");
        private static readonly object ListLock = new object(), OutputLock = new object(); // for the two files

        private static HiveListener Server;
        private static System.Timers.Timer RelaunchTimer, MinimizeTimer, CloseTimer;
        private static StreamWriter OutputWriter;
        private static int RelaunchBusy;
        private static volatile bool AccountsLoaded; // true once the list is in Accounts, not before
        private static readonly object LoadLock = new object();

        private static SettingsGroup Settings => AccountManager.AccountControl;

        public static bool Running { get; private set; }

        /// <summary>The port and reach the server was started with (settings changed since then only apply after a restart).</summary>
        public static int ListeningPort { get; private set; }
        public static bool ListeningExternally { get; private set; }

        /// <summary>The server started or stopped. Raised on the thread that started or stopped it.</summary>
        public static event Action RunningChanged;

        /// <summary>The controlled accounts. Lock it when changing or enumerating it away from the interface thread.</summary>
        public static List<ControlledAccount> Accounts = new List<ControlledAccount>();

        public static readonly ConcurrentDictionary<HiveConnection, ControlledAccount> ContextList = new ConcurrentDictionary<HiveConnection, ControlledAccount>();

        /// <summary>Lines logged by scripts, newest last. Only changed on the interface thread, so a list can bind to it directly.</summary>
        public static readonly ObservableCollection<OutputLine> Output = new ObservableCollection<OutputLine>();

        /// <summary>Buttons, text boxes and labels that scripts asked for. Only changed on the interface thread.</summary>
        public static readonly ObservableCollection<HiveElement> Elements = new ObservableCollection<HiveElement>();

        /// <summary>Accounts were added to or removed from <see cref="Accounts"/>. May be raised on any thread.</summary>
        public static event Action AccountsChanged;

        #region Settings

        private static int Clamped(string Name, int Fallback, int Minimum, int Maximum) =>
            Settings.Has(Name) && int.TryParse(Settings.Get(Name), out int Saved) ? Math.Max(Minimum, Math.Min(Maximum, Saved)) : Fallback;

        public static int RelaunchDelay => Clamped("RelaunchDelay", 60, 1, 3600);
        public static int LauncherDelay => Clamped("LauncherDelayNumber", 9, 1, 3600);
        public static int Port => Clamped("HivePort", 5242, 1, 65535);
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

        /// <summary>Gives the timers their settings. Only one whose own values changed is touched: its countdown starts over with that.</summary>
        public static void ApplyTimerSettings()
        {
            if (!Running) return;

            static void Apply(System.Timers.Timer Timer, TimeSpan Every, bool On)
            {
                if (Timer.Interval != Every.TotalMilliseconds) Timer.Interval = Every.TotalMilliseconds;
                if (Timer.Enabled != On) Timer.Enabled = On;
            }

            Apply(RelaunchTimer, TimeSpan.FromSeconds(LauncherDelay), RelaunchTimer.Enabled); // Start and Stop turn this one on and off
            Apply(MinimizeTimer, TimeSpan.FromSeconds(AutoMinimizeInterval), Settings.Get<bool>("AutoMinimizeEnabled"));
            Apply(CloseTimer, AutoCloseType == 0 ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(AutoCloseInterval), Settings.Get<bool>("AutoCloseEnabled"));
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

            EnsureLoaded(); // before listening: a client that came in first would be told that its account is not here
            Shared.Load(); // too: a client that came in first would add to values that are not there yet, and take the place of the saved ones
            States.Load();
            ForgetStatesOfRemoved();
            StartJobs();

            try
            {
                Server = new HiveListener(External ? IPAddress.Any : IPAddress.Loopback, ListenPort);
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

            lock (Accounts)
                foreach (ControlledAccount Each in Accounts) Each.RelaunchTold = null; // what was told before it was stopped is no news now

            StartAnew(DateTime.Now);
            LastLook = DateTime.MinValue;

            RelaunchTimer = new System.Timers.Timer { AutoReset = true };
            RelaunchTimer.Elapsed += (s, e) => RelaunchTick();

            MinimizeTimer = new System.Timers.Timer { AutoReset = true };
            MinimizeTimer.Elapsed += (s, e) => MinimizeRoblox();

            CloseTimer = new System.Timers.Timer { AutoReset = true };
            CloseTimer.Elapsed += (s, e) => CloseTick();

            Running = true; // from now on a changed setting goes to the timers

            ApplyTimerSettings();

            RelaunchTimer.Start();

            TeamLink.Prepare();

            // A claim that was being handled while it stopped came after the locks were cleared: the saved ones count
            lock (HiveLock)
                foreach (ControlledAccount Each in TeamAccounts())
                    if (Each.LockedBy != null) Clear(Each);

            StartLocks();
            TeamLink.Start();

            Server.Begin(); // last: a client that came in before the saved locks are back could take an account that is in use

            RunningChanged?.Invoke();

            WarnWithoutPassword();
        }

        // Account Control used to let any client on this PC in. Now every client needs the key made from the web server
        // password, so without a password nobody gets in. Said in the output every start, and once in a message box for
        // someone who already uses Account Control and updates into this.
        private static void WarnWithoutPassword()
        {
            if (HasPassword) return;

            AddOutput(OutputKind.Warning, "Account Control is locked: no Roblox client can connect until you set a web server password of at least 6 characters (Settings page, Developer tab, Local web server). Then click \"Get Hive.lua\" on the Settings tab here and put the new file in your executor's autoexec folder.");

            bool Uses;

            lock (Accounts) Uses = Accounts.Count > 0;

            if (!Uses || Settings.Get<bool>("PasswordNoticeShown")) return;

            Settings.Set("PasswordNoticeShown", "true");
            AccountManager.SaveSettings();

            Ui.Post(() => MessageBox.Show("Account Control now needs a web server password.\n\nUntil you set one (Settings page, Developer tab, Local web server, at least 6 characters), no Roblox client can connect. After setting it, click \"Get Hive.lua\" on Account Control's Settings tab and replace the copy in your executor's autoexec folder: older copies of Hive.lua no longer work.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Warning));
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
                Server.End();
            }
            catch (Exception x) { Program.Logger.Error($"Failed to stop Account Control cleanly: {x.Message}"); }

            Server = null;

            ControlledAccount[] Connected;

            lock (Accounts) Connected = Accounts.Where(Each => Each.IsOnline).ToArray();

            foreach (ControlledAccount Each in Connected) Each.Leave();

            lock (OutputLock)
            {
                OutputWriter?.Dispose();
                OutputWriter = null;
            }

            RunningChanged?.Invoke();
        }

        /// <summary>Sends a message to the ticked accounts, or to all of them. Safe from any thread.</summary>
        public static void Broadcast(string Message, bool ToAll = false)
        {
            if (Message == null) return;

            byte[] Data = Encoding.UTF8.GetBytes(Message); // one copy for all of them: it can be 256 KB, and wait in the queue of each

            foreach (ControlledAccount Each in Everyone())
            {
                if (!ToAll && !Each.IsChecked) continue;

                try { Each.Tell(Data); }
                catch (Exception x) { Program.Logger.Error($"Account Control: could not send a message to {Each.Username}: {x.Message}"); }
            }
        }

        /// <summary>
        /// Account Control is locked with the Web API password (Settings > Developer > Local web server). It is read each time, so a change in
        /// Settings applies to the next connection. Until a password of at least 6 characters is set, every client is refused.
        /// </summary>
        private static string Password
        {
            get
            {
                string Saved = WebPassword.Value;

                return string.IsNullOrEmpty(Saved) || Saved.Length < 6 ? null : Saved;
            }
        }

        public static bool HasPassword => Password != null;

        /// <summary>
        /// What Hive.lua sends to get in: a key worked out from the Web API password, not the password itself. Changing the
        /// password changes the key. Null without a password.
        ///
        /// Any script in an executor can read the key out of Hive.lua, so it must not lead back to the password (which also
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
            if ((DateTime.Now - LastRefusalLogged).Duration().TotalSeconds < 10) return;

            LastRefusalLogged = DateTime.Now;

            Program.Logger.Warn($"Account Control: {Message}");
            AddOutput(OutputKind.Warning, Message);
        }

        public static ControlledAccount Find(string Username)
        {
            // By its new name too, while an account that was renamed on Roblox still goes by the old one here (see Relink)
            lock (Accounts) return Accounts.FirstOrDefault(Each => Each.Username == Username) ?? (Username == null ? null : Accounts.FirstOrDefault(Each => Each.Listing?.Username == Username));
        }

        #endregion

        #region Accounts

        private const string ListName = "the Account Control list"; // as the user reads it when it cannot be saved

        private static bool ListUnread; // the file on the disk is still the one that could not be read. Under ListLock

        // Whose accounts were not there because the account list itself could not be read. They are written back with the others, so
        // that they are here again once the accounts are. Locked with Accounts
        private static readonly List<ControlledAccount> Unlisted = new List<ControlledAccount>();

        /// <summary>Writes the controlled accounts and their settings to the disk. Safe from any thread.</summary>
        public static void SaveList()
        {
            try
            {
                lock (ListLock)
                {
                    string List;

                    lock (Accounts) List = JsonConvert.SerializeObject(Unlisted.Count == 0 ? Accounts : Accounts.Concat(Unlisted.Where(Each => !Accounts.Exists(Other => Other.Username == Each.Username))));

                    if (ListUnread)
                    {
                        if (File.Exists(ACFile)) File.Copy(ACFile, ACFile + ".unreadable", true); // it is about to be replaced

                        ListUnread = false;
                    }

                    WholeFile.Write(ACFile, Target => Target.Write(List));
                }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Account Control: the list of accounts could not be saved: {x.Message}");
                SaveProblems.Failed(ListName, x.Message, SaveList);

                return;
            }

            SaveProblems.Saved(ListName);
        }

        /// <summary>Reads the saved controlled accounts the first time it is called, so they can be looked at and edited before the server is started.</summary>
        public static void EnsureLoaded()
        {
            if (AccountsLoaded) return;

            lock (LoadLock) // two web requests can be the first at once: the second waits for the list, or it would find it empty
            {
                if (AccountsLoaded) return;

                ReadList();

                AccountManager.AccountsChanged += Relink;
                AccountsLoaded = true;
            }

            AccountsChanged?.Invoke(); // outside the lock: whoever hears it may use locks of its own
        }

        /// <summary>
        /// An account that was removed and signed in to again is a new one in the list: it takes the old one's place here, and gives it back after an undo.
        /// One that was renamed on Roblox gets its new name here too, or its client would be refused and it would be left out at the next start.
        /// </summary>
        private static void Relink()
        {
            bool Renamed = false;

            lock (Accounts)
            {
                foreach (ControlledAccount Each in Accounts)
                    if (!AccountManager.IsListed(Each.Listing) && AccountManager.AccountsSnapshot().FirstOrDefault(Other => AccountManager.IsSame(Other, Each.Listing)) is Account Again
                        && !Accounts.Exists(Other => Other.Listing == Again)) Each.Listing = Again;

                foreach (ControlledAccount Each in Accounts)
                {
                    string Old = Each.Username, New = Each.Listing?.Username;

                    if (string.IsNullOrEmpty(New) || New == Old) continue;

                    Renamed |= Each.RenamedTo != New; // saved once: the file has the new name in any case
                    Each.RenamedTo = New;

                    // Locks and the scripts in the games go by the name. While those have the old one it stays
                    if (!Each.IsOnline && Each.LockedBy == null && !Accounts.Exists(Other => Other.Username == New || Other.LockedBy == Old)) Each.Username = New;
                }
            }

            if (Renamed) SaveList();
        }

        private static void ReadList()
        {
            try
            {
                string Text = WholeFile.Read(ACFile);

                if (Text == null) return; // no file: nothing was ever under Account Control

                List<ControlledAccount> Saved = JsonConvert.DeserializeObject<List<ControlledAccount>>(Text) ?? new List<ControlledAccount>();
                Dictionary<string, Account> Listed = new Dictionary<string, Account>(StringComparer.Ordinal);

                foreach (Account Each in AccountManager.AccountsSnapshot())
                    if (Each?.Username != null) Listed.TryAdd(Each.Username, Each);

                // One that is no longer in the account list is left out
                List<ControlledAccount> Gone = Saved.Where(Each => Each?.Username == null || !Listed.TryGetValue(Each.Username, out Each.Listing)).ToList();

                Saved.RemoveAll(new HashSet<ControlledAccount>(Gone).Contains);

                lock (Accounts)
                {
                    Unlisted.Clear();

                    if (AccountManager.SavingIsBlocked || Listed.Count == 0) Unlisted.AddRange(Gone.Where(Each => Each?.Username != null));

                    Accounts.Clear();
                    Accounts.AddRange(Saved);
                }
            }
            catch (Exception x) // whatever is wrong with the file, the app has to start
            {
                Program.Logger.Error($"Account Control: the list of accounts could not be read: {x.Message}");

                lock (ListLock) ListUnread = true;
            }
        }

        /// <summary>Whether Account Control launches this account itself now: with Auto relaunch, or for the account that holds or shares it.</summary>
        internal static bool Launches(Account Owner)
        {
            if (!Running) return false;

            lock (Accounts) return Accounts.Exists(Each => Each.Listing == Owner && (Each.AutoRelaunch || Each.Shared || Each.LockedBy != null));
        }

        /// <summary>
        /// Whether this account's client still has to connect (again, after a teleport), and is launched again or closed when that takes too long.
        /// Only when it started or its script last pinged after Since: it may have no script at all.
        /// </summary>
        internal static bool AwaitsClient(Account Owner, DateTime Started, DateTime Since)
        {
            if (!Running) return false;

            lock (Accounts) return Accounts.Exists(Each => Each.Listing == Owner && !Each.IsOnline && (Started > Since || Each.LastSign > Since) && (Each.AutoRelaunch || Each.Launching || Each.AwaitingJoin != null));
        }

        /// <summary>Puts accounts under Account Control. Returns how many were not there yet.</summary>
        public static int AddAccounts(IEnumerable<Account> Added)
        {
            EnsureLoaded(); // saving would write over the accounts on the disk

            int Count = 0;

            lock (Accounts)
            {
                HashSet<Account> There = Accounts.Select(Each => Each.Listing).ToHashSet();

                foreach (Account Each in Added)
                {
                    if (Each == null || !There.Add(Each)) continue;

                    Accounts.Add(new ControlledAccount(Each));
                    Count++;
                }
            }

            if (Count > 0)
            {
                SaveList();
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
                {
                    Accounts.Remove(account);
                    Unlisted.RemoveAll(Each => Each.Username == account.Username || Each.Username == account.Listing?.Username); // or it would come back from there
                }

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

            StatDays.Forget(Removed.Select(Each => StateKey(Each.Listing, Each.Username)).ToHashSet().Contains);
            StatsChanged();

            SaveList();
            AccountsChanged?.Invoke();
        }

        #endregion

        #region Output and script-made controls

        /// <summary>Adds a line to the output (and to the output file when that is turned on). Safe from any thread.</summary>
        public static void AddOutput(string Message) => AddOutput(OutputKind.Information, Message);

        public static void AddOutput(OutputKind Kind, string Message, ControlledAccount By = null)
        {
            if (Message == null) return;

            WriteOutput(By == null ? Message : $"{By.Username}: {Message}");
            ShowLine(new OutputLine(CleanLines(Message, MaxOutputLineLength) + (Message.Length > MaxOutputLineLength ? "..." : ""), Kind, By)); // the output file keeps all of it
        }

        private static bool OutputFailed; // said in the log once, not for every line. Under OutputLock

        // Adds a line to the output file, when that is turned on. The file is made with the first line after a start and stays open until
        // Stop. Each line is written through at once, so that a crash loses none.
        private static void WriteOutput(string Message)
        {
            if (!Settings.Get<bool>("SaveOutput")) return;

            string Line = HiddenNames.Hide(Message);

            lock (OutputLock)
                try
                {
                    if (OutputWriter is null)
                    {
                        string Folder = Path.Combine(Program.DataFolder, "Output");

                        Directory.CreateDirectory(Folder);

                        OutputWriter = new StreamWriter(Path.Combine(Folder, $"Output_{DateTime.Now.ToString("MM dd.HH mm", System.Globalization.CultureInfo.InvariantCulture)}.txt"), true) { AutoFlush = true };
                    }

                    OutputWriter.WriteLine(Line);

                    OutputFailed = false;
                }
                catch (Exception x)
                {
                    if (!OutputFailed) Program.Logger.Error($"Account Control: the output could not be saved: {x.Message}");

                    OutputFailed = true;
                }
        }

        // One that is shown already comes to the end again
        private static void ShowLine(OutputLine Line)
        {
            lock (WaitingOutput)
            {
                if (Line.Error != null) WaitingOutput.Remove(Line); // once is enough: one error that comes without end does not take the place of the others

                if (WaitingOutput.Count >= MaxOutputLines * 2) DropWaiting(); // the newer lines would have pushed them out anyway

                WaitingOutput.Add(Line);

                if (OutputPlanned) return;

                OutputPlanned = true;
            }

            PlanOutput();
        }

        // Whose oldest line goes when there are too many: that of whoever has the most, so one account that logs without end pushes out its own and not what the others have
        private static object MostOf(Dictionary<object, int> Counts) => Counts.MaxBy(Each => Each.Value).Key;

        private static object WhoseIs(OutputLine Line) => Line.By ?? (object)WaitingOutput; // the app's own lines count as somebody's too

        private static Dictionary<object, int> CountLines(IEnumerable<OutputLine> Of) => Of.GroupBy(WhoseIs).ToDictionary(Each => Each.Key, Each => Each.Count());

        // Half of them at once: counting for every line would cost more than the line. Under its lock
        private static void DropWaiting()
        {
            Dictionary<object, int> Counts = CountLines(WaitingOutput), Drop = new Dictionary<object, int>();

            foreach (int _ in Enumerable.Range(0, WaitingOutput.Count - MaxOutputLines))
            {
                object Whose = MostOf(Counts);

                Counts[Whose]--;
                Drop[Whose] = Drop.GetValueOrDefault(Whose) + 1;
            }

            WaitingOutput.RemoveAll(Each =>
            {
                object Whose = WhoseIs(Each);

                if (Drop.GetValueOrDefault(Whose) == 0) return false;

                Drop[Whose]--;

                return true;
            });
        }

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
            Dictionary<object, int> Counts = CountLines(Output);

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

                while (Output.Count >= MaxOutputLines)
                {
                    object Whose = MostOf(Counts);

                    Counts[Whose]--;
                    Output.Remove(Output.First(Each => WhoseIs(Each) == Whose));
                }

                Output.Add(Line);
                Counts[WhoseIs(Line)] = Counts.GetValueOrDefault(WhoseIs(Line)) + 1;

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
        public static void AddElement(HiveElement Element)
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
                        AddOutput(OutputKind.Warning, $"{From} tried to add a control, but the panel already holds {MaxElements}; it and any more are ignored until some are removed (an account's controls are removed when it connects again or leaves Account Control).");
                    }

                    return;
                }

                if (Element.Kind != ControlKind.NewLine && Elements.Any(Existing => Existing.Id == Element.Id)) return;

                Elements.Add(Element);
            }, Element.Owner);
        }

        private static bool ElementsFullLogged; // only touched on the interface thread

        // Also takes away a new line that has nothing to separate any more. A script can't remove those itself, so one that
        // makes its rows again and again would fill the panel with them. Only on the interface thread.
        private static void RemoveElementAt(int Index)
        {
            Elements.RemoveAt(Index);

            while (Index < Elements.Count && Elements[Index].Kind == ControlKind.NewLine && (Index == 0 || Elements[Index - 1].Kind == ControlKind.NewLine))
                Elements.RemoveAt(Index);
        }

        /// <summary>Takes away the controls the account's script made (it connected again, or left Account Control). Safe from any thread.</summary>
        public static void RemoveElementsOf(ControlledAccount Account)
        {
            AfterChanges(() =>
            {
                int At = Elements.Count;

                while (At-- > 0) // from the end: a new line after it can go with it
                    if (Elements[At].Owner == Account) RemoveElementAt(At);

                if (Elements.Count < MaxElements) ElementsFullLogged = false;
            });
        }

        /// <summary>Reads what a control holds (a number as scripts write it, whatever language this PC has), after everything scripts asked for before this, and passes it on.</summary>
        internal static void GetTextFromElement(ControlledAccount By, string Name, Action<string> Then) =>
            AfterChanges(() => Then(Elements.FirstOrDefault(Existing => Existing.Id == Name)?.PlainText ?? string.Empty), By);

        #endregion

        #region Roblox windows

        private const uint SystemCommand = 0x0112; // WM_SYSCOMMAND
        private const int Minimize = 0xF020;       // SC_MINIMIZE

        /// <summary>Minimizes every Roblox window. Not on the interface thread: listing them takes a moment.</summary>
        public static void MinimizeRoblox()
        {
            foreach (Process Each in RobloxClients.OpenShared()) // a timer calls this too: the listing that costs little
                try
                {
                    IntPtr Window = Each.MainWindowHandle;

                    if (Window != IntPtr.Zero) Tools.Post(Window, SystemCommand, Minimize, 0); // posted: one that hangs is not waited for
                }
                catch (Exception x) { Program.Logger.Warn($"Account Control: a Roblox window could not be minimized: {x.Message}"); }
        }

        /// <summary>Closes every Roblox right away, and nothing brings them back by itself. Not on the interface thread.</summary>
        public static void CloseRoblox()
        {
            AutoRejoin.CancelAll();

            foreach (Process Each in RobloxClients.Open())
                try { Each.Kill(); }
                catch (Exception x) { Program.Logger.Warn($"Account Control: a Roblox could not be closed: {x.Message}"); }
        }

        // Auto close: every client each time the interval passes, or each one once it is older than that, and never more than so many.
        private static void CloseTick()
        {
            if (!Running) return;

            List<Process> Open = RobloxClients.Shared();

            try { CloseSome(Open); }
            catch (Exception x) { Program.Logger.Error($"AutoClose: {x.Message}"); }
            finally { foreach (Process Each in Open) Each.Dispose(); }
        }

        private static void CloseSome(List<Process> Open)
        {
            if (!Monitor.TryEnter(CannotClose)) return; // the last tick can still be at it

            try
            {
                CannotClose.IntersectWith(Open.Select(Each => Each.Id));

                if (AutoCloseType == 1)
                {
                    foreach (Process Each in Open) TryClose(Each, () => Each.Kill()); // Roblox's idle background process too: none is left that it could make crash

                    return;
                }

                List<Process> Playing = Open.Where(HasWindow).OrderByDescending(GameStarted).ToList();
                int Most = MaxInstances, Extra = Math.Max(0, Playing.Count - Most);

                if (Extra > 0) Program.Logger.Info($"AutoClose: {Playing.Count} Roblox clients are open and {Most} may be: closing the newest {Extra}");

                foreach (Process Each in Playing.Take(Extra)) TryClose(Each, () => RobloxBackground.CloseClient(Each));

                DateTime Oldest = DateTime.Now.AddMinutes(-AutoCloseInterval);

                foreach (Process Each in Open.Except(Playing.Take(Extra)))
                    TryClose(Each, () =>
                    {
                        // The background process can be hours older than its game. While it has none it is no client, and closing it while others run makes later launches crash
                        if ((RobloxBackground.AdoptedAt(Each.Id) ?? Each.StartTime) < Oldest && !RobloxBackground.IsIdleBackground(Each)) RobloxBackground.CloseClient(Each);
                    });
            }
            finally { Monitor.Exit(CannotClose); }
        }

        private static readonly HashSet<int> CannotClose = new HashSet<int>(); // said in the log once each, not every 3 seconds. Locked by the tick that is at work

        // Roblox's second process can run with more rights than this app: that one cannot be closed, and the others still are
        private static void TryClose(Process Target, Action Close)
        {
            try { Close(); }
            catch (Exception x)
            {
                if (CannotClose.Add(Target.Id)) Program.Logger.Warn($"AutoClose: Cannot access Roblox process ({Target.Id}): {x.Message}");
            }
        }

        private static bool HasWindow(Process p)
        {
            try { return p.MainWindowHandle != IntPtr.Zero; }
            catch { return false; } // closed meanwhile
        }

        // When the client's game started: a background process's own start can be hours before the launch handed to it.
        private static DateTime GameStarted(Process p)
        {
            try { return RobloxBackground.AdoptedAt(p.Id) ?? p.StartTime; }
            catch { return DateTime.MinValue; }
        }

        // The title of an error window of Roblox that never goes away by itself, as an MD5. Which title that is was never written down.
        private const string DeadWindowTitle = "6B19DD3A0E36191A937AB6FD96869A9D";

        private static void CloseDeadWindows()
        {
            foreach (Process Each in RobloxClients.OpenShared())
                try { if (Tools.MD5(Each.MainWindowTitle) == DeadWindowTitle) Each.Kill(); }
                catch { } // closed meanwhile, or not ours to close: looked at again the next time
        }

        #endregion

        #region Auto relaunch

        // On the relaunch timer's thread. Launching can take longer than the time between two ticks: only one is at work at a time.
        private static async void RelaunchTick()
        {
            try { NoticeSleep(); }
            catch (Exception x) { Program.Logger.Error($"Account Control: {x}"); } // anything thrown here would end the app

            if (!Running || AccountManager.Halted || Interlocked.Exchange(ref RelaunchBusy, 1) == 1) return;

            try
            {
                bool Offline = Settings.Get<bool>("InternetCheck") && !Tools.IsOnline();

                if (!Offline && Everyone() is { Length: > 0 } All)
                {
                    await RelaunchOne(All);

                    CloseDeadWindows();
                }
            }
            catch (Exception x) { Program.Logger.Error($"Account Control: auto relaunch failed: {x}"); }
            finally { Volatile.Write(ref RelaunchBusy, 0); }
        }

        private static DateTime LastLook; // when the last tick came. DateTime.Now, as LastSign is
        private static DateTime Anew;     // since when an account's silence counts
        private const int BackWithin = 30; // seconds in which a client that lost Account Control has found it again: it tries every 12

        // Whoever is in a game still gets the time to connect again
        private static void StartAnew(DateTime Now)
        {
            Anew = Now;

            DateTime From = Now.AddSeconds(-20); // as for one that has just been read from the file

            foreach (ControlledAccount Each in Everyone())
            {
                if (Each.LastSign < From || Each.LastSign > Now) Each.LastSign = From;
                if (Each.LastRelaunch > Now) Each.LastRelaunch = Now; // the clock was set back
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool QueryUnbiasedInterruptTime(out ulong Time); // since Windows started, in ticks, without the time it slept

        private static double Ahead; // seconds the clock is ahead of the time Windows was awake: only changes when it slept, or the clock was set

        // After the PC slept, or its clock was changed, every account seems to have been silent for that long, also one that is in its game: they start anew
        private static void NoticeSleep()
        {
            DateTime Before = LastLook, Now = LastLook = DateTime.Now;
            double AheadBefore = Ahead;

            Ahead = QueryUnbiasedInterruptTime(out ulong Awake) ? (Now.Ticks - (long)Awake) / (double)TimeSpan.TicksPerSecond : 0;

            // The second is for laptops that count as awake while every program stands still
            if (Before != DateTime.MinValue && (Math.Abs(Ahead - AheadBefore) > 3 || (Now - Before).TotalSeconds > LauncherDelay + 60)) StartAnew(Now);
        }

        // Where Roblox says that they (50 at most) are now. One it said nothing about is left out: what is known of it from before may be old, and it could be in the middle of a game
        private static async Task<Dictionary<long, UserWhereabouts>> WhereAre(ControlledAccount[] All)
        {
            Account[] Owners = All.Select(Each => Each.Listing).Where(Each => Each?.RobloxId > 0).ToArray();
            Account Viewer = Owners.FirstOrDefault(Each => !Each.NeedsLogin);

            if (Owners.Length == 0 || await Whereabouts.Find(Viewer, Owners.Select(Each => Each.RobloxId).Distinct().ToArray()) is not Dictionary<long, UserWhereabouts> Seen)
                return new Dictionary<long, UserWhereabouts>();

            foreach (Account Each in Owners)
                if (Seen.TryGetValue(Each.RobloxId, out UserWhereabouts Now)) Each.Presence = Now; // the Accounts page shows it as well

            return Seen;
        }

        // Launched or closed by the app a moment ago, or in line in the user's own launch: that one is on its way, and a second launch would take it out of its game
        private static bool IsUnderWay(Account Owner)
        {
            if ((DateTime.UtcNow - Owner.StartedOrClosedAt).Duration().TotalSeconds <= RelaunchDelay) return true;

            return Owner.LaunchedByUserAt > Owner.StartedOrClosedAt && (AccountManager.Progress.Active || (DateTime.UtcNow - Owner.LaunchedByUserAt).Duration().TotalSeconds <= RelaunchDelay);
        }

        // Everything that can be said without asking Roblox: whether Auto Relaunch may have to launch it now
        private static bool MayBeDue(ControlledAccount Each, bool ByPresence)
        {
            Account Owner = Each.Listing;

            if (!Each.AutoRelaunch || Owner == null || Owner.ClosedBySchedule || !AccountManager.IsListed(Owner)) return false;
            if (Each.Shared || Each.LockedBy != null || Each.Launching) return false; // whoever holds it launches it: doing that here would fight them, or undo a close
            if (IsUnderWay(Owner)) return false;

            double Silent = (DateTime.Now - Each.LastSign).TotalSeconds;

            // A connected client answers from its game, whatever Roblox shows of it. A ping can be late, however short the delay is
            if (Each.IsOnline && Silent < SilentSeconds) return false;

            if (Each.RelaunchPlace <= 0 && Each.PlaceMissed) return false; // and that was said

            if (ByPresence) return Environment.TickCount64 >= Each.AskAgainAt && (DateTime.Now - Each.LastRelaunch).TotalSeconds > RelaunchDelay; // Roblox says it is in no game for as long as one loads

            // One that was not heard yet may be about to connect
            return Silent > Each.RelaunchDelay && (Each.LastSign > Anew || (DateTime.Now - Anew).TotalSeconds > BackWithin);
        }

        // Launches the first account that is due. The others get their turn in the next ticks, or many would start in the same moment.
        private static async Task RelaunchOne(ControlledAccount[] All)
        {
            bool ByPresence = Settings.Get<bool>("UsePresence");

            // One that fails every time does not take the turn of the others
            ControlledAccount[] Due = All.Where(Each => MayBeDue(Each, ByPresence)).OrderBy(Each => Each.LastRelaunch).ToArray();

            if (Due.Length == 0) return;

            foreach (ControlledAccount[] Some in Due.Chunk(50)) // as many as Roblox is asked about at once: the others only when none of these has to be launched
                if (await RelaunchOneOf(Some, ByPresence)) return;
        }

        // False: none of them had to be launched
        private static async Task<bool> RelaunchOneOf(ControlledAccount[] Due, bool ByPresence)
        {
            Dictionary<long, UserWhereabouts> Seen = ByPresence ? await WhereAre(Due) : null;

            foreach (ControlledAccount Each in Due)
            {
                if (!Running || AccountManager.Halted) return true; // meanwhile

                Account Owner = Each.Listing;

                if (ByPresence)
                {
                    if (!MayBeDue(Each, true)) continue; // Roblox took its time to answer
                    if (!Seen.TryGetValue(Owner.RobloxId, out UserWhereabouts Now)) continue;

                    if (Now.Doing == UserActivity.InGame)
                    {
                        Each.RelaunchTold = null;
                        Each.AskAgainAt = Environment.TickCount64 + (long)Math.Min(RelaunchDelay, 30) * 1000; // not at every tick, for as long as it plays

                        continue;
                    }
                }

                if (Each.RelaunchPlace <= 0)
                {
                    if (!Each.PlaceMissed) AddOutput(OutputKind.Warning, $"{Each.Username} is not launched again: it has no Place ID (Control tab).");

                    Each.PlaceMissed = true; // said once

                    continue;
                }

                Each.PlaceMissed = false;

                if (!Reserve(Each, out string Holder)) continue; // so that nothing else launches it meanwhile

                Program.Logger.Info($"Account Control: launching {Each.Username} again into {Each.RelaunchPlace} {Each.RelaunchJob}: last ping {(DateTime.Now - Each.LastSign).TotalSeconds:0} s ago, relaunch delay {(ByPresence ? RelaunchDelay : Each.RelaunchDelay):0} s{(ByPresence ? ", by presence" : "")}");

                DateTime Asked = DateTime.UtcNow;
                bool Worked = false;

                Each.LastSign = Each.LastRelaunch = DateTime.Now;
                Each.ScriptRelaunchDelay = null; // its new script asks again

                try
                {
                    if (Holder != null) return true; // it was locked in this moment

                    Worked = (await Launcher(Owner, Each.RelaunchPlace, Each.RelaunchJob, false)) == "Success";
                }
                catch (Exception x) { Program.Logger.Error($"Account Control: {Each.Username} could not be launched again: {x}"); }
                finally
                {
                    Each.LastSign = Each.LastRelaunch = DateTime.Now; // it may have waited in line for minutes, and has the time to load from now on
                    Unreserve(Each);
                }

                TellRelaunched(Each, Worked, ByPresence ? "was not in a game" : "stopped answering", Asked);

                return true;
            }

            return false;
        }

        private static void TellRelaunched(ControlledAccount Target, bool Started, string Why, DateTime Asked)
        {
            if (Target.RelaunchTold == Started || AccountManager.WhyStopped(Asked) != null) return;

            if (UI.Notifier.Show("Account Control", () => $"{UI.Notifier.NameOf(Target.Listing)} {Why} and {(Started ? "was launched again" : "could not be launched again")}.", Started ? "relaunch" : null))
                Target.RelaunchTold = Started;
        }

        #endregion
    }

    /// <summary>A control that a script created in the Account Control panel.</summary>
    public sealed partial class HiveElement : INotifyPropertyChanged
    {
        private string _Text;

        public event PropertyChangedEventHandler PropertyChanged;

        public ControlKind Kind { get; set; }
        public string Id { get; set; }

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
