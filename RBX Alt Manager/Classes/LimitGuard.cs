using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Takes Performance Mode's limits off when the app is ended from outside (Task Manager) and can't do it itself. A CPU cap is the
    /// reason: Windows leaves it on until the game closes, and only who still holds its job can take it off, so a new start of the app can't.
    ///
    /// While there are limits, a second, windowless copy of the app holds the same handles and waits on a pipe. The pipe ends when the app
    /// does, in whatever way: then it takes the limits off and ends as well. It does nothing else and opens no process itself.
    /// </summary>
    internal static class LimitGuard
    {
        private const string Flag = "-limits-guard";
        private const int RestAfterMs = 120_000, FirstRetryMs = 5_000, LongestRetryMs = 600_000, FineAfterMs = 300_000;

        private static readonly object Gate = new object(); // everything below
        private static readonly Dictionary<int, PerformanceLimiter> Held = new Dictionary<int, PerformanceLimiter>();
        private static readonly HashSet<int> Muted = new HashSet<int>();
        private static NamedPipeServerStream Pipe; // null while no guard is running
        private static StreamWriter Orders;
        private static SafeProcessHandle Guard;
        private static bool Enabled, Starting;
        private static int Failures;
        private static long NeededAt, StartedAt, RetryAt; // Environment.TickCount64

        #region In the app

        /// <summary>Until this is called nothing is started: the tests use the limits without the app around them.</summary>
        public static void Enable() { lock (Gate) Enabled = true; }

        /// <summary>Call after limits were put on. Never waits for the guard to start.</summary>
        public static void Hold(PerformanceLimiter Limits)
        {
            lock (Gate)
            {
                Held[Limits.Pid] = Limits;

                if (Pipe != null) Send(() => SendHold(Limits)); else StartSoon();
            }
        }

        /// <summary>Call before the limits' handles are closed, and once they were taken off.</summary>
        public static void Drop(int Pid)
        {
            lock (Gate) if (Held.Remove(Pid) && Pipe != null) Send(() => Orders.WriteLine($"drop {Pid}"));
        }

        public static void SetMuted(int Pid, bool Mute)
        {
            lock (Gate)
            {
                if (!(Mute ? Muted.Add(Pid) : Muted.Remove(Pid))) return;

                if (Pipe != null) Send(() => Orders.WriteLine($"{(Mute ? "mute" : "unmute")} {Pid}")); else if (Mute) StartSoon();
            }
        }

        /// <summary>Called every few seconds: starts another guard when it was ended or did not start, and lets it end once nothing has been limited for a while.</summary>
        public static void Rest()
        {
            lock (Gate)
            {
                if (Held.Count + Muted.Count > 0)
                {
                    NeededAt = Environment.TickCount64;

                    if (Pipe != null && HasEnded) { Failed(); Close(); Program.Logger.Warn("The guard of the limits was ended: another one is started"); }
                    if (Pipe == null) StartSoon();
                }
                else if (Pipe != null && Environment.TickCount64 - NeededAt > RestAfterMs) Close();
            }
        }

        /// <summary>The app is closing and has taken every limit off: ends the guard, and waits a moment for it, because an update replaces the file it runs from.</summary>
        public static void Stop()
        {
            SafeProcessHandle Ending;

            lock (Gate)
            {
                Enabled = false;
                Held.Clear();
                Muted.Clear();
                Ending = Guard;
                Guard = null;
                Close();
            }

            if (Ending == null) return;

            WaitForSingleObject(Ending, 3000);
            Ending.Dispose();
        }

        private static bool HasEnded => WaitForSingleObject(Guard, 0) == 0;

        /// <summary>Waits longer each time, so something that keeps ending the guard is not fought.</summary>
        private static void Failed()
        {
            if (Pipe != null && Environment.TickCount64 - StartedAt > FineAfterMs) Failures = 0;

            RetryAt = Environment.TickCount64 + Math.Min(LongestRetryMs, FirstRetryMs << Math.Min(Failures++, 10));
        }

        private static void StartSoon()
        {
            if (!Enabled || Starting || Environment.TickCount64 < RetryAt) return;

            Starting = true;

            _ = Task.Run(Start);
        }

        private static void Start()
        {
            NamedPipeServerStream Made = null;

            try
            {
                string Name = "RAM-limits-" + Guid.NewGuid().ToString("N");

                Made = new NamedPipeServerStream(Name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, 65536);

                Run(Name).Dispose();

                using (CancellationTokenSource Late = new CancellationTokenSource(20_000)) Made.WaitForConnectionAsync(Late.Token).GetAwaiter().GetResult();

                if (!GetNamedPipeClientProcessId(Made.SafePipeHandle, out int Pid)) throw new IOException("Windows does not say which process it is");

                SafeProcessHandle Opened = OpenProcess(PROCESS_DUP_HANDLE | SYNCHRONIZE, false, Pid);

                if (Opened.IsInvalid) { Opened.Dispose(); throw new IOException("Windows does not let the app hand it the limits"); }

                lock (Gate)
                {
                    Starting = false;

                    if (!Enabled) { Opened.Dispose(); Made.Dispose(); return; } // the app is closing

                    Guard = Opened;
                    Pipe = Made;
                    Orders = new StreamWriter(Made) { AutoFlush = true };
                    NeededAt = StartedAt = Environment.TickCount64;

                    Send(() =>
                    {
                        foreach (PerformanceLimiter Each in Held.Values) SendHold(Each);
                        foreach (int Each in Muted) Orders.WriteLine($"mute {Each}");
                    });
                }
            }
            catch (Exception x)
            {
                Made?.Dispose();

                lock (Gate) { Starting = false; Failed(); }

                Program.Logger.Warn($"The limits would stay on if the app was force-closed: their guard did not start ({x.Message})");
            }
        }

        /// <summary>A pipe that broke means the guard was ended: <see cref="Rest"/> starts another, with all the limits there are.</summary>
        private static void Send(Action What)
        {
            try { What(); }
            catch (Exception x) when (x is IOException || x is ObjectDisposedException || x is InvalidOperationException)
            {
                Program.Logger.Warn($"The guard of the limits is gone: {x.Message}");

                Failed();
                Close();
            }
        }

        private static void SendHold(PerformanceLimiter Limits)
        {
            if (HasEnded) throw new IOException("it was ended");

            (IntPtr Process, IntPtr Job) = Limits.CopyHandlesTo(Guard);

            if (Process == IntPtr.Zero) Program.Logger.Warn($"Windows does not let the guard have the limits of {Limits.Pid}");
            else Orders.WriteLine($"hold {Limits.Pid} {(long)Process} {(long)Job}");
        }

        private static void Close()
        {
            Pipe?.Dispose(); // not the writer: flushing a broken pipe throws
            Pipe = null;
            Orders = null;
            Guard?.Dispose();
            Guard = null;
        }

        private static Process Run(params string[] With)
        {
            ProcessStartInfo Info = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };

            Info.ArgumentList.Add(Flag);
            foreach (string Each in With) Info.ArgumentList.Add(Each);

            return Process.Start(Info);
        }

        #endregion

        #region In the second copy

        /// <summary>True when this copy was only started to be the guard: it is done and has to end.</summary>
        public static bool RunAsGuard(string[] Arguments)
        {
            if (Arguments.Length < 2 || Arguments[0] != Flag) return false;

            try
            {
                // Started once more and then gone, so the guard doesn't belong to the app: ending the app with everything it started would end it too
                if (Arguments.Length == 2) Run(Arguments[1], "stay").Dispose();
                else Watch(Arguments[1]);
            }
            catch (Exception x) when (x is IOException || x is TimeoutException || x is UnauthorizedAccessException || x is System.ComponentModel.Win32Exception) { } // the app is gone already, or says so in its log

            return true;
        }

        private static void Watch(string Name)
        {
            Dictionary<int, PerformanceLimiter> Limited = new Dictionary<int, PerformanceLimiter>();
            HashSet<int> Silent = new HashSet<int>();

            using (NamedPipeClientStream App = new NamedPipeClientStream(".", Name, PipeDirection.In, PipeOptions.CurrentUserOnly))
            {
                App.Connect(3_000); // the app made the pipe first

                using StreamReader Orders = new StreamReader(App);

                try
                {
                    while (Orders.ReadLine() is string Line)
                    {
                        string[] Parts = Line.Split(' ');
                        int Pid = int.Parse(Parts[1]);

                        if (Parts[0] == "mute") Silent.Add(Pid);
                        else if (Parts[0] == "unmute") Silent.Remove(Pid);
                        else
                        {
                            if (Limited.Remove(Pid, out PerformanceLimiter Old)) Old.Dispose();
                            if (Parts[0] == "hold") Limited[Pid] = PerformanceLimiter.FromHandles(Pid, (IntPtr)long.Parse(Parts[2]), (IntPtr)long.Parse(Parts[3]));
                        }
                    }
                }
                catch (IOException) { } // the app was ended
            }

            foreach (PerformanceLimiter Each in Limited.Values) { Each.Revert(); Each.Dispose(); }
            foreach (int Pid in Silent.Where(Each => RobloxClients.NameOf(Each) == RobloxClients.ProcessName)) ProcessAudio.SetMute(Pid, false);
        }

        #endregion

        private const uint PROCESS_DUP_HANDLE = 0x0040, SYNCHRONIZE = 0x100000;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint Access, bool Inherit, int ProcessId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle Pipe, out int ProcessId);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle Handle, uint Ms);
    }
}
