using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What the Performance page shows for one running Roblox instance.</summary>
    public class PerformanceInstanceInfo
    {
        public int Pid;
        public long UserID;
        public double CpuPercent;
        public long RamMB;
        public long CommittedMB;
        public string Status;
    }

    /// <summary>
    /// Watches running Roblox instances, works out which account each belongs to,
    /// and keeps every instance's limits in line with that account's Performance Mode settings.
    /// </summary>
    public static class PerformanceManager
    {
        private const int TickMs = 1500;
        private const int MinSecondsBetweenRestarts = 300;
        private const int MinUptimeBeforeRestart = 120;

        public static PerformanceStore Store { get; private set; }

        /// <summary>Raised (on a background thread) after every pass over the running instances.</summary>
        public static event Action Updated;

        /// <summary>Raised (on the calling thread) whenever a setting, a preset or the main account changes, so every view of them stays in step.</summary>
        public static event Action Changed;

        /// <summary>While the Performance page is on screen, instances are tracked even if nothing is enabled.</summary>
        public static bool UiOpen;

        private sealed class Instance
        {
            public int Pid;
            public DateTime StartTime;
            public Process Process;

            public Account Account;
            public int ResolveAttempts;
            public DateTime NextResolve;

            public PerformanceLimiter Limiter;
            public DateTime NextOpenAttempt;
            public string OpenError;

            public string AppliedSignature; // null while no limits are on the process
            public List<string> Failed = new List<string>();
            public string WindowSignature;
            public DateTime LastTrim = DateTime.UtcNow;

            public bool Muted;
            public bool UnmuteDone;
            public int UnmuteAttempts;
            public DateTime NextMuteAttempt;

            public TimeSpan LastCpuTime;
            public DateTime LastCpuSample;
            public double CpuPercent;
            public long RamMB;
            public long CommittedMB;
            public IntPtr Window;

            public bool Restarting;
            public string Status = "Detecting account...";
        }

        private sealed class JoinInfo
        {
            public long PlaceID;
            public string JobID;
            public bool FollowUser;
            public bool JoinVIP;
        }

        private static readonly Dictionary<int, Instance> Instances = new Dictionary<int, Instance>();
        private static readonly ConcurrentDictionary<long, JoinInfo> LastJoins = new ConcurrentDictionary<long, JoinInfo>();
        private static readonly ConcurrentDictionary<long, DateTime> LastRestarts = new ConcurrentDictionary<long, DateTime>();
        private static readonly object Sync = new object();

        private static Timer TickTimer;
        private static int Busy;
        private static bool Stopped;
        private static DateTime NextCrashHandlerSweep;

        /// <summary>True while a client pinned to the background cores is running, which is when the main account stays off them.</summary>
        public static bool BackgroundRunning { get; private set; }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        public static void Start()
        {
            if (Store != null) return;

            Store = PerformanceStore.Load();

            AppDomain.CurrentDomain.ProcessExit += (s, e) => Shutdown(); // covers exits that skip the main window closing

            TickTimer = new Timer(_ => Tick(), null, 3000, TickMs);
        }

        /// <summary>Call after changing any setting so running instances pick it up straight away.</summary>
        public static void SettingsChanged()
        {
            Store?.Save();

            Wake();

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode change handler failed: {x.Message}"); }
        }

        /// <summary>Runs a pass now instead of waiting for the next one. The Performance page calls this when it opens so PIDs show up straight away.</summary>
        public static void Wake()
        {
            try { TickTimer?.Change(0, TickMs); } catch (ObjectDisposedException) { }
        }

        /// <summary>Takes every limit off again. Called when the manager closes.</summary>
        public static void Shutdown()
        {
            lock (Sync)
            {
                if (Stopped) return;

                Stopped = true;
            }

            try { TickTimer?.Dispose(); } catch { }

            SpinWait.SpinUntil(() => Volatile.Read(ref Busy) == 0, 3000);

            lock (Sync)
            {
                foreach (Instance Running in Instances.Values)
                {
                    try
                    {
                        if (Running.AppliedSignature != null) Running.Limiter?.Revert();
                        if (Running.Muted) ProcessAudio.SetMute(Running.Pid, false);
                    }
                    catch (Exception x) { Program.Logger.Error($"Failed to remove limits from {Running.Pid}: {x.Message}"); }

                    Running.Limiter?.Dispose();
                    Running.Process?.Dispose();
                }

                Instances.Clear();
            }
        }

        /// <summary>Called by an account right before it launches Roblox.</summary>
        public static void BeforeLaunch(Account Launching, long PlaceID, string JobID, bool FollowUser, bool JoinVIP)
        {
            if (Store == null || Launching == null) return;

            LastJoins[Launching.UserID] = new JoinInfo { PlaceID = PlaceID, JobID = JobID, FollowUser = FollowUser, JoinVIP = JoinVIP };

            RobloxGraphicsSettings.PrepareForLaunch(Store.GetEffective(Launching.UserID), Store);
        }

        public static List<PerformanceInstanceInfo> Snapshot()
        {
            lock (Sync)
                return Instances.Values.Where(Running => Running.Account != null).Select(Running => new PerformanceInstanceInfo
                {
                    Pid = Running.Pid,
                    UserID = Running.Account.UserID,
                    CpuPercent = Running.CpuPercent,
                    RamMB = Running.RamMB,
                    CommittedMB = Running.CommittedMB,
                    Status = Running.Status
                }).ToList();
        }

        private static void Tick()
        {
            if (Stopped || Store == null) return;
            if (Interlocked.Exchange(ref Busy, 1) == 1) return;

            bool Scanned = false;

            try
            {
                bool Wanted = UiOpen || Store.AnyEnabled || Store.MuteUsed;

                lock (Sync)
                {
                    if (Stopped) return;

                    if (!Wanted && !Instances.Values.Any(Running => Running.AppliedSignature != null || Running.Muted))
                    {
                        foreach (Instance Running in Instances.Values) { Running.Limiter?.Dispose(); Running.Process?.Dispose(); }

                        Instances.Clear();

                        return;
                    }
                }

                Scan();
                Scanned = true;
            }
            catch (Exception x) { Program.Logger.Error($"Performance Mode pass failed: {x}"); }
            finally { Volatile.Write(ref Busy, 0); }

            if (Scanned)
                try { Updated?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode update handler failed: {x.Message}"); }
        }

        private static void Scan()
        {
            DateTime Now = DateTime.UtcNow;
            HashSet<int> Alive = new HashSet<int>();

            foreach (Process Found in Process.GetProcessesByName("RobloxPlayerBeta"))
            {
                bool Keep = false;

                try
                {
                    DateTime StartTime = Found.StartTime.ToUniversalTime(); // throws when Roblox is elevated and we are not

                    Alive.Add(Found.Id);

                    lock (Sync)
                    {
                        if (Instances.TryGetValue(Found.Id, out Instance Known) && Known.StartTime != StartTime)
                        {
                            Forget(Known); // the PID was reused by a new instance
                            Known = null;
                        }

                        if (Known == null)
                        {
                            Instances[Found.Id] = new Instance { Pid = Found.Id, StartTime = StartTime, Process = Found, LastCpuSample = Now, NextResolve = Now };
                            Keep = true;
                        }
                    }
                }
                catch (Exception x) when (x is System.ComponentModel.Win32Exception || x is InvalidOperationException || x is NotSupportedException) { }
                finally { if (!Keep) Found.Dispose(); }
            }

            List<Instance> Current;

            lock (Sync)
            {
                foreach (Instance Gone in Instances.Values.Where(Running => !Alive.Contains(Running.Pid)).ToList())
                    Forget(Gone);

                Current = Instances.Values.ToList();
            }

            ResolveAccounts(Current, Now);

            ForgetRemovedMain();

            BackgroundRunning = Current.Any(Running => Running.Account != null && Store.GetPreset(Running.Account.UserID) == PerformancePreset.Background);

            IntPtr Focused = GetForegroundWindow();

            foreach (Instance Running in Current)
            {
                try
                {
                    UpdateStats(Running, Now);
                    Evaluate(Running, Now, Focused);
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // exited mid-pass; removed next time
            }

            if (Store.CloseLeftoverCrashHandlers && Now >= NextCrashHandlerSweep)
            {
                NextCrashHandlerSweep = Now.AddSeconds(30);

                CloseLeftoverCrashHandlers(Alive);
            }
        }

        /// <summary>A main account that was removed from the manager would leave every other account on Background with nothing to make room for.</summary>
        private static void ForgetRemovedMain()
        {
            long? Main = Store.MainUserID;

            if (Main == null) return;

            try
            {
                List<Account> Accounts = AccountManager.AccountsList;

                if (Accounts == null || Accounts.Count == 0 || Accounts.Any(Candidate => Candidate.UserID == Main.Value)) return; // an empty list is one that has not loaded yet
            }
            catch (InvalidOperationException) { return; } // list changed while reading; check again next pass

            Store.SetMain(Main.Value, false);
            Store.Save();

            Program.Logger.Info("The main account is no longer in the manager, so no account is marked as main");

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Performance Mode change handler failed: {x.Message}"); }
        }

        private static void Forget(Instance Gone)
        {
            Gone.Limiter?.Dispose();
            Gone.Process?.Dispose();

            Instances.Remove(Gone.Pid);
        }

        /// <summary>Matches new instances to accounts through the browser tracker id on their command line.</summary>
        private static void ResolveAccounts(List<Instance> Current, DateTime Now)
        {
            List<Instance> Pending = Current.Where(Running => Running.Account == null && Running.ResolveAttempts < 20 && Now >= Running.NextResolve).ToList();

            if (Pending.Count == 0) return;

            Dictionary<int, string> CommandLines = new Dictionary<int, string>();

            try
            {
                using ManagementObjectSearcher Searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'RobloxPlayerBeta.exe'");
                using ManagementObjectCollection Results = Searcher.Get();

                foreach (ManagementBaseObject Result in Results)
                    using (Result)
                        CommandLines[Convert.ToInt32(Result["ProcessId"])] = Result["CommandLine"]?.ToString();
            }
            catch (Exception x) { Program.Logger.Error($"Could not read Roblox command lines: {x.Message}"); }

            List<Account> Accounts = null;

            try { Accounts = AccountManager.AccountsList?.ToList(); } catch (InvalidOperationException) { } // list changed while copying; try again next pass

            foreach (Instance Running in Pending)
            {
                Running.ResolveAttempts++;
                Running.NextResolve = Now.AddSeconds(Running.ResolveAttempts < 5 ? 2 : 15);

                if (Accounts == null || !CommandLines.TryGetValue(Running.Pid, out string CommandLine)) continue;

                string TrackerID = RobloxCommandLine.GetTrackerId(CommandLine);

                if (string.IsNullOrEmpty(TrackerID)) continue;

                Running.Account = Accounts.FirstOrDefault(Candidate => Candidate.BrowserTrackerID == TrackerID);

                if (Running.Account != null) Running.Status = "Off";
            }
        }

        private static void UpdateStats(Instance Running, DateTime Now)
        {
            Running.Process.Refresh();

            TimeSpan CpuTime = Running.Process.TotalProcessorTime;
            double Elapsed = (Now - Running.LastCpuSample).TotalMilliseconds;

            if (Elapsed > 200)
            {
                if (Running.LastCpuTime != TimeSpan.Zero)
                    Running.CpuPercent = Math.Max(0, (CpuTime - Running.LastCpuTime).TotalMilliseconds / Elapsed / Environment.ProcessorCount * 100);

                Running.LastCpuTime = CpuTime;
                Running.LastCpuSample = Now;
            }

            Running.RamMB = Running.Process.WorkingSet64 / 1024 / 1024;
            Running.CommittedMB = Running.Process.PrivateMemorySize64 / 1024 / 1024;
            Running.Window = Running.Process.MainWindowHandle;
        }

        private static void Evaluate(Instance Running, DateTime Now, IntPtr Focused)
        {
            PerformanceSettings Wanted = Running.Account == null ? null : Store.GetEffective(Running.Account.UserID, BackgroundRunning);

            UpdateMute(Running, Wanted != null && Wanted.Mute, Now);

            if (Running.Account == null) return;

            if (Wanted == null)
            {
                RemoveLimits(Running);
                Running.WindowSignature = null;
                Running.Status = "Off";

                return;
            }

            double Age = (Now - Running.StartTime).TotalSeconds;

            if (Age < Wanted.ApplyDelaySeconds)
            {
                Running.Status = $"Starting (limits in {Math.Ceiling(Wanted.ApplyDelaySeconds - Age):0}s)";

                return;
            }

            if (Running.Limiter == null)
            {
                if (Now < Running.NextOpenAttempt) { Running.Status = Running.OpenError ?? "Waiting..."; return; }

                Running.Limiter = PerformanceLimiter.Open(Running.Pid, out Running.OpenError);

                if (Running.Limiter == null)
                {
                    Running.NextOpenAttempt = Now.AddSeconds(15);
                    Running.Status = Running.OpenError;

                    return;
                }
            }

            ApplyWindowMode(Running, Wanted);

            if (Wanted.PauseWhileFocused && Running.Window != IntPtr.Zero && Running.Window == Focused && !PerformanceLimiter.IsMinimized(Running.Window))
            {
                RemoveLimits(Running);
                Running.Status = "Paused (window is focused)";

                return;
            }

            string Signature = Wanted.Signature();

            if (Running.AppliedSignature != Signature)
            {
                Running.Failed = Running.Limiter.Apply(Wanted);
                Running.AppliedSignature = Signature;
                Running.LastTrim = Now;

                Program.Logger.Info($"Performance Mode applied to {Running.Pid} ({Running.Account.Username}){(Running.Failed.Count > 0 ? $", could not set: {string.Join(", ", Running.Failed)}" : "")}");
            }

            if (Wanted.TrimRam && (Now - Running.LastTrim).TotalSeconds >= Wanted.TrimIntervalSeconds)
            {
                Running.Limiter.TrimWorkingSet();
                Running.LastTrim = Now;
            }

            Running.Status = Running.Failed.Count > 0 ? $"Active (could not set: {string.Join(", ", Running.Failed)})" : "Active";

            if (Wanted.RestartOnHighRam && Running.CommittedMB > Wanted.RestartRamMB && Age > MinUptimeBeforeRestart && !Running.Restarting)
                TryRestart(Running, Now);
        }

        private static void RemoveLimits(Instance Running)
        {
            if (Running.AppliedSignature == null) return;

            Running.Limiter?.Revert();
            Running.AppliedSignature = null;
            Running.Failed.Clear();

            Program.Logger.Info($"Performance Mode limits removed from {Running.Pid}");
        }

        private static void ApplyWindowMode(Instance Running, PerformanceSettings Wanted)
        {
            if (Running.Window == IntPtr.Zero) return;

            string Signature = $"{Wanted.WindowMode}:{Wanted.WindowWidth}x{Wanted.WindowHeight}";

            if (Running.WindowSignature == Signature) return; // done once, so the player can still restore or resize the window

            Running.WindowSignature = Signature;

            if (Wanted.WindowMode == PerformanceWindowMode.Minimize)
                PerformanceLimiter.MinimizeWindow(Running.Window);
            else if (Wanted.WindowMode == PerformanceWindowMode.Resize)
                PerformanceLimiter.ResizeWindow(Running.Window, Wanted.WindowWidth, Wanted.WindowHeight);
        }

        private static void UpdateMute(Instance Running, bool WantMute, DateTime Now)
        {
            if (WantMute)
            {
                if (Now < Running.NextMuteAttempt) return;

                if (!Store.MuteUsed) { Store.MuteUsed = true; Store.Save(); }

                bool Done = ProcessAudio.SetMute(Running.Pid, true); // false until Roblox has played its first sound

                Running.Muted |= Done;
                Running.UnmuteDone = false;
                Running.UnmuteAttempts = 0;
                Running.NextMuteAttempt = Now.AddSeconds(Done ? 30 : 5);

                return;
            }

            if (Running.Muted)
            {
                ProcessAudio.SetMute(Running.Pid, false);

                Running.Muted = false;
                Running.UnmuteDone = true;

                return;
            }

            // Windows remembers the mixer's mute per program, so an instance started after a muted one can begin muted.
            // Once the mute option has ever been used, make sure instances that should have sound actually do.
            if (Store.MuteUsed && !Running.UnmuteDone && Now >= Running.NextMuteAttempt)
            {
                Running.UnmuteAttempts++;
                Running.NextMuteAttempt = Now.AddSeconds(5);

                if (ProcessAudio.SetMute(Running.Pid, false) || Running.UnmuteAttempts >= 24)
                    Running.UnmuteDone = true;
            }
        }

        private static void TryRestart(Instance Running, DateTime Now)
        {
            Account Owner = Running.Account;

            if (!LastJoins.TryGetValue(Owner.UserID, out JoinInfo Join))
            {
                Running.Status = "Active (over the memory limit, but it was not launched in this session so it cannot be rejoined)";

                return;
            }

            if (LastRestarts.TryGetValue(Owner.UserID, out DateTime Last) && (Now - Last).TotalSeconds < MinSecondsBetweenRestarts) return;

            LastRestarts[Owner.UserID] = Now;
            Running.Restarting = true;
            Running.Status = "Restarting (memory limit reached)";

            Program.Logger.Info($"Restarting {Running.Pid} ({Owner.Username}): {Running.CommittedMB} MB committed");

            int Pid = Running.Pid;

            Task.Run(async () =>
            {
                try
                {
                    using (Process Target = Process.GetProcessById(Pid))
                    {
                        Target.CloseMainWindow(); // lets Roblox leave the server cleanly first

                        if (!Target.WaitForExit(3000))
                        {
                            Target.Kill();
                            Target.WaitForExit(5000);
                        }
                    }
                }
                catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }

                try
                {
                    await Task.Delay(3000);

                    string Result = await Owner.JoinServer(Join.PlaceID, Join.JobID, Join.FollowUser, Join.JoinVIP);

                    Program.Logger.Info($"Rejoin for {Owner.Username} after memory restart: {Result}");
                }
                catch (Exception x) { Program.Logger.Error($"Failed to rejoin {Owner.Username} after memory restart: {x}"); }
            });
        }

        /// <summary>Closes crash-handler helpers whose Roblox instance has already gone.</summary>
        private static void CloseLeftoverCrashHandlers(HashSet<int> AliveRoblox)
        {
            try
            {
                using ManagementObjectSearcher Searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process WHERE Name = 'RobloxCrashHandler.exe'");
                using ManagementObjectCollection Results = Searcher.Get();

                foreach (ManagementBaseObject Result in Results)
                {
                    using (Result)
                    {
                        int Pid = Convert.ToInt32(Result["ProcessId"]);
                        int Parent = Convert.ToInt32(Result["ParentProcessId"]);

                        if (AliveRoblox.Contains(Parent) || ProcessExists(Parent)) continue; // still attached to something

                        try
                        {
                            using Process Handler = Process.GetProcessById(Pid);

                            if ((DateTime.Now - Handler.StartTime).TotalSeconds < 60) continue;

                            Handler.Kill();

                            Program.Logger.Info($"Closed leftover RobloxCrashHandler {Pid}");
                        }
                        catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
                    }
                }
            }
            catch (Exception x) { Program.Logger.Error($"Crash handler cleanup failed: {x.Message}"); }
        }

        private static bool ProcessExists(int Pid)
        {
            try { using Process Found = Process.GetProcessById(Pid); return !Found.HasExited; }
            catch (ArgumentException) { return false; }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return true; } // exists but is off limits
        }
    }
}
