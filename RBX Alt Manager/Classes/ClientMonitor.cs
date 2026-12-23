using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Keeps an eye on which Roblox games are open, for "Keep the PC awake", and to notice a crash for the
    /// Discord alert and "Rejoin if Roblox Crashes".
    ///
    /// One look every 5 seconds, from the process listing every other periodic check shares, and only while one of them
    /// is on; otherwise the timer is not running and nothing is held. Each open game is held with one handle that can only
    /// wait for it to end and read its exit code (which also keeps Windows from giving its process id to another program).
    /// </summary>
    internal static class ClientMonitor
    {
        public const string KeepAwakeKey = "KeepAwake";

        private const int EveryMs = 5000;

        private sealed class Game
        {
            public SafeProcessHandle Handle; // null when Windows would not open it (Roblox run as administrator)
            public string Tracker;
            public Account Owner;            // null when it was not launched by one of the accounts here
        }

        // Only touched by the pass, which never runs twice at once
        private static readonly Dictionary<int, Game> Games = new Dictionary<int, Game>();
        private static readonly HashSet<int> Open = new HashSet<int>();
        private static readonly RobloxClients.CommandLineCache CommandLines = new RobloxClients.CommandLineCache(TimeSpan.FromSeconds(30));

        private static readonly object Sync = new object(); // the fields below
        private static Timer Ticker;
        private static bool Started, Stopped, Busy, Again;
        private static bool KeepAwake;
        private static SafeWaitHandle AwakeRequest; // open while the PC is being kept awake
        private static bool AwakeFailed;

        /// <summary>True while a game is open and the PC is kept from going to sleep.</summary>
        public static bool Awake { get { lock (Sync) return AwakeRequest != null; } }

        public static void Start()
        {
            lock (Sync) Started = true;

            LoadSetting();
        }

        /// <summary>Reads the settings again: call when "Keep the PC awake", the crash alert or an account's rejoining is turned on or off.</summary>
        public static void LoadSetting()
        {
            bool Wanted = string.Equals(AccountManager.General?.Get(KeepAwakeKey), "true", StringComparison.OrdinalIgnoreCase); // not Get<bool>: that throws on a hand-edited value

            lock (Sync)
            {
                KeepAwake = Wanted;

                if (!Started || Stopped) return;
                if (Ticker == null && !IsWanted) return;
                if (Busy) { Again = true; return; }

                Ticker ??= new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
                Ticker.Change(0, Timeout.Infinite); // also when both are off now: that pass lets go of everything and the timer stays still
            }
        }

        private static bool IsWanted => KeepAwake || ClientAlerts.WantsCrashes || AutoRejoin.AnyOn;

        /// <summary>The manager is closing: the PC may sleep again.</summary>
        public static void Stop()
        {
            lock (Sync)
            {
                Stopped = true;
                Ticker?.Dispose();
                Ticker = null;
                SetAwake(false);
            }
        }

        private static void Tick()
        {
            bool Wanted;

            lock (Sync)
            {
                if (Stopped || Busy) return;

                Busy = true;
                Again = false;
                Wanted = IsWanted;
            }

            try
            {
                if (Wanted) Look();
                else LetGo();
            }
            catch (Exception x) { Program.Logger.Error($"Looking at the open Roblox games failed: {x}"); }

            lock (Sync)
            {
                Busy = false;

                if (Stopped) return;

                SetAwake(Wanted && KeepAwake && Games.Count > 0);

                if (Again) Ticker.Change(0, Timeout.Infinite);
                else if (Wanted) Ticker.Change(EveryMs, Timeout.Infinite);
            }
        }

        private static void LetGo()
        {
            foreach (Game Each in Games.Values) Each.Handle?.Dispose();

            Games.Clear();
            Open.Clear();
            CommandLines.KeepOnly(Open);
        }

        private static void Look()
        {
            NoticeEnded();

            Open.Clear();

            foreach (Process Found in RobloxClients.OpenShared()) // each is disposed once the loop ends
            {
                int Pid = Found.Id;

                Open.Add(Pid);

                string CommandLine;

                try { CommandLine = CommandLines.Get(Found); }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { continue; } // closed, or not ours to read

                // Not Roblox's helper process, nor its idle background process; one a launch was handed to is a game until it goes back to the tray
                if (!RobloxBackground.IsGameClient(Pid, CommandLine)) { Forget(Pid); continue; }

                // One that is known already can only become another account's if it is Roblox's background process
                if (Games.TryGetValue(Pid, out Game Known) && !RobloxBackground.IsBackgroundCommandLine(CommandLine)) continue;

                string Tracker = RobloxBackground.TrackerOf(Pid, CommandLine);

                if (Known != null)
                {
                    if (Known.Tracker != Tracker) { Known.Tracker = Tracker; Known.Owner = OwnerOf(Tracker); } // it was handed another launch

                    continue;
                }

                SafeProcessHandle Handle = OpenProcess(Synchronize | QueryLimitedInformation, false, Pid);

                if (Handle.IsInvalid) { Handle.Dispose(); Handle = null; }

                Games[Pid] = new Game { Handle = Handle, Tracker = Tracker, Owner = OwnerOf(Tracker) };
            }

            // Those without a handle are only known to have closed by not being listed any more. One with a handle that is still
            // running but not listed is not Roblox: its process id was given to another program before the handle was opened.
            List<int> Gone = null;

            foreach (KeyValuePair<int, Game> Each in Games)
                if (!Open.Contains(Each.Key) && (Each.Value.Handle == null || WaitForSingleObject(Each.Value.Handle, 0) != 0)) (Gone ??= new List<int>()).Add(Each.Key);

            if (Gone != null) foreach (int Pid in Gone) Forget(Pid);

            CommandLines.KeepOnly(Open);
        }

        private static void NoticeEnded()
        {
            List<int> Ended = null;

            foreach (KeyValuePair<int, Game> Each in Games)
                if (Each.Value.Handle != null && WaitForSingleObject(Each.Value.Handle, 0) == 0) (Ended ??= new List<int>()).Add(Each.Key);

            if (Ended == null) return;

            foreach (int Pid in Ended)
            {
                Games.Remove(Pid, out Game Closed); // first: whatever goes wrong below, a crash is told once

                using SafeProcessHandle Handle = Closed.Handle;

                // One a schedule or a phone was closing may crash on its way out: closed on purpose all the same
                if (GetExitCodeProcess(Handle, out uint Code) && IsCrash(Code) && Closed.Owner?.ClosedBySchedule != true)
                {
                    ClientAlerts.Crashed(Closed.Owner, Code);
                    AutoRejoin.Crashed(Closed.Owner, Code, GetProcessTimes(Handle, out _, out long EndedAt, out _, out _) ? DateTime.FromFileTimeUtc(EndedAt) : DateTime.UtcNow);
                }
            }
        }

        private static void Forget(int Pid)
        {
            if (Games.Remove(Pid, out Game Closed)) Closed.Handle?.Dispose();
        }

        /// <summary>
        /// Windows ends a crashed program with the error as its exit code (0xC0000005 and the like). Closing Roblox gives 0,
        /// this app closing it gives -1 and Task Manager gives 1, so none of those is taken for a crash.
        /// </summary>
        internal static bool IsCrash(uint ExitCode) => (ExitCode >= 0xC0000000 && ExitCode != uint.MaxValue && ExitCode != ControlCExit) || ExitCode == Breakpoint;

        private const uint Breakpoint = 0x80000003; // a program that stopped itself over an error it noticed
        private const uint ControlCExit = 0xC000013A; // ended from outside (also at Windows sign-out), not a crash

        /// <summary>The account a launch id belongs to (also one just removed: an undo may put it back), or null.</summary>
        internal static Account OwnerOf(string Tracker) =>
            string.IsNullOrEmpty(Tracker) ? null : AccountManager.AccountsAndRemoved().FirstOrDefault(Each => Each.BrowserTrackerID == Tracker);

        #region Keeping the PC awake

        // A power request instead of SetThreadExecutionState: that one belongs to a thread, and this runs on pool threads.
        // It is listed by "powercfg /requests" with the reason below, and Windows drops it if the app ends in any way.
        private static void SetAwake(bool On) // under Sync
        {
            if (On == (AwakeRequest != null)) return;

            if (!On)
            {
                AwakeRequest.Dispose(); // closing it ends the request
                AwakeRequest = null;
                Program.Logger.Info("No Roblox game is open (or the setting is off): the PC may go to sleep again");
                return;
            }

            IntPtr Reason = Marshal.StringToHGlobalUni("A Roblox game is open");

            try
            {
                ReasonContext Context = new ReasonContext { Version = 0, Flags = SimpleReason, Text = Reason };
                SafeWaitHandle Request = PowerCreateRequest(ref Context);

                if (!Request.IsInvalid && PowerSetRequest(Request, SystemRequired))
                {
                    AwakeRequest = Request;
                    AwakeFailed = false;
                    Program.Logger.Info("A Roblox game is open: the PC is kept from going to sleep");
                    return;
                }

                int Error = Marshal.GetLastWin32Error();

                Request.Dispose();

                if (!AwakeFailed) Program.Logger.Warn($"Windows would not keep the PC awake (error {Error})"); // tried again every pass, said once

                AwakeFailed = true;
            }
            finally { Marshal.FreeHGlobal(Reason); }
        }

        private const uint SimpleReason = 1;
        private const int SystemRequired = 1;

        [StructLayout(LayoutKind.Explicit, Size = 32)] // REASON_CONTEXT on 64-bit Windows, as large as its bigger form
        private struct ReasonContext
        {
            [FieldOffset(0)] public uint Version;
            [FieldOffset(4)] public uint Flags;
            [FieldOffset(8)] public IntPtr Text;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeWaitHandle PowerCreateRequest(ref ReasonContext Context);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerSetRequest(SafeWaitHandle Request, int Type);

        #endregion

        private const uint Synchronize = 0x100000, QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint Access, bool Inherit, int ProcessId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle Handle, uint Milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(SafeProcessHandle Handle, out uint ExitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle Handle, out long Created, out long Exited, out long Kernel, out long User);
    }
}
