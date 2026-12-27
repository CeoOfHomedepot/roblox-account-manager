using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The live FPS limit: holds a running Roblox near a frame rate that can change at any moment, with no restart.
    /// Roblox only reads its own FPS cap while starting, so this works from the outside: each frame period the process runs
    /// for about one frame and is paused for the rest. At 5 FPS that is about 10 ms running and 190 ms paused.
    /// A run can also draw no frame or two, so the frames drawn are counted (<see cref="FrameCounter"/>) and the next run comes sooner or later.
    ///
    /// It is not an official Roblox feature, and how Roblox takes being paused is not known. If Windows refuses to pause a
    /// Roblox, that is the end of it for that one: nothing is tried to get around it.
    ///
    /// One thread and one timer serve every limited client, and only while one is being limited: otherwise nothing runs.
    /// </summary>
    /// <remarks>
    /// A Roblox must never stay paused:
    /// - Windows 11 ties the pause to a handle this app holds, so it lifts the pause itself when the app ends in any way.
    /// - Older Windows does not. There the app resumes everything when it closes or crashes, and one that was killed is made
    ///   up for at the next start (<see cref="RecoverLeftovers"/>), from the process ids and start times in FrameThrottle.json.
    ///   Windows 11 needs no such file, so none is written there.
    /// - A pause that takes too long, or never returns, ends every limit instead of holding up the app (<see cref="Enter"/>).
    /// - Whatever asks a Roblox to close or presses keys in it calls <see cref="LetRun(int, int)"/> first. Killing it works while paused.
    /// </remarks>
    internal static class FrameThrottle
    {
        /// <summary>Above 60 the pauses get too short to be worth their cost: Roblox's own cap (Performance Mode) does that better.</summary>
        public const int MinFps = 1, MaxFps = 60;

        #region Timing

        /// <summary>
        /// When one client is to be paused and resumed, in Stopwatch ticks. Only the arithmetic, so it can be tested without a process.
        /// </summary>
        internal sealed class Cycle
        {
            /// <summary>Nothing to do until something changes.</summary>
            public const long Never = long.MaxValue;

            /// <summary>Shortest time to run, so a frame has time to finish on a busy PC.</summary>
            private const double MinRunMs = 8;

            /// <summary>How much of one of its own frames it runs. A full one can fit two: one at once (it is late after the pause) and the next as the time ends. Real Roblox mostly draws one even in 8 ms at 144 FPS.</summary>
            private const double RunShare = 0.7;

            /// <summary>Longest time from one run to the next: the connection to the game has to survive it.</summary>
            private const double MaxPeriodMs = 1000;

            private static readonly long Millisecond = Stopwatch.Frequency / 1000;

            public long Run, Period; // Period 0: it already runs at the limit or less
            public long Next = Never; // when to look at it again
            public bool Paused;
            private long Resume;     // when the pause of this period ends
            private bool Counted;    // its frames are known, see RunNow
            private long One, Due;   // from one frame to the next at the limit; when the next frame is due by the frames drawn so far

            /// <param name="Own">The frame rate it runs at by itself.</param>
            public void Set(int Fps, int Own)
            {
                if (Fps >= Own) { Run = Period = 0; return; }

                double RunMs = Math.Max(MinRunMs, RunShare * 1000 / Own);
                int Frames = Math.Max(1, (int)Math.Round(RunMs * Own / 1000)); // about how many the shortest run fits, for a client whose frames can't be counted
                double PeriodMs = Math.Min(MaxPeriodMs, 1000.0 * Frames / Fps);

                Run = (long)(Math.Min(RunMs, PeriodMs * 0.9) * Millisecond);
                Period = (long)(PeriodMs * Millisecond);
                One = (long)(1000.0 / Fps * Millisecond);
            }

            /// <param name="Phase">0 to 1: how much of the first pause is made, so clients don't all run at the same moment.</param>
            public void Start(long Now, double Phase)
            {
                Paused = false;
                Next = Period == 0 ? Never : Now + Run;
                Resume = Now + Run + (long)((Period - Run) * Phase);
            }

            /// <param name="Drawn">The frames it drew in this run, or <see cref="FrameCounter.Unknown"/>.</param>
            public void Pausing(long Now, int Drawn)
            {
                long Run = RunNow;

                Counted = Drawn != FrameCounter.Unknown;

                if (Drawn != FrameCounter.Unknown)
                {
                    // At most one frame is made up for, so a client that was too slow for a while doesn't rush afterwards. And no pause is much longer
                    // than by time alone, so where Windows counts something else than frames, it still gets at least two thirds of the runs
                    long Longest = Math.Min((long)(MaxPeriodMs * Millisecond), Period * 3 / 2) - Run;

                    Due = Math.Min(Math.Max(Due, Now - One) + Drawn * One, Now + 3 * One);
                    Resume = Math.Min(Math.Max(Due, Now + Math.Min(Run, Math.Max(Millisecond, One - Run))), Now + Longest);
                }
                else
                {
                    if (Resume < Now + Millisecond) Resume = Now + Period - Run; // it was let run in between, or this comes far too late

                    Due = Resume;
                }

                Paused = true;
                Next = Resume;
            }

            /// <summary>
            /// A longer run lets a client with a low cap of its own catch up, and draw more than one frame. The shortest is only used where there is
            /// time for a second one before the next frame is due (limits to about 30), for a frame that takes longer.
            /// </summary>
            private long RunNow => Counted && One >= 4 * MinRunMs * Millisecond ? Math.Min(Run, (long)(MinRunMs * Millisecond)) : Run;

            /// <summary>Always leaves it its full run, however late this comes (a busy PC, or one that slept).</summary>
            public void Resuming(long Now)
            {
                Paused = false;
                Next = Now + RunNow;
                Resume += Period; // from when it was due, so small delays don't add up

                if (Resume < Next + Millisecond) Resume = Now + Period;
            }
        }

        #endregion

        private sealed class Client
        {
            public int Pid;
            public SafeProcessHandle Handle;
            public SafeWaitHandle Pause; // Windows 11: the pause ends with this handle. Null on older Windows
            public long Created;         // FILETIME, UTC
            public IntPtr Window;
            public int Fps, Own;
            public bool WhileFocused, Lifted;
            public long RunUntil;        // Stopwatch ticks, see LetRun
            public string Error;         // Windows refused: not tried again for this process
            public readonly Cycle Cycle = new Cycle();
            public FrameCounter Counter;
            public bool Uncounted;       // counting failed: by time from now on
            public bool Freed;           // it ran at full speed since the last pause, so what it drew says nothing about a run
        }

        private static readonly object Gate = new object(); // everything below
        private static readonly Dictionary<int, Client> Clients = new Dictionary<int, Client>();
        private static Thread Worker; // null while nothing is being limited
        private static TimerHandle Timer; // the thread's; set to go off now, it looks at everything again
        private static volatile bool Closed, Stuck; // also set without it
        private static bool CrashHooked;
        private static int Started;
        private static EventWaitHandle OnlyCopy; // held while the thread runs, see BeOnlyCopy

        private static readonly long LookAgain = Stopwatch.Frequency / 4, Together = Stopwatch.Frequency / 5000; // 250 ms; 0.2 ms

        /// <summary>
        /// Waits for Gate, but not for ever: Performance Mode's pass, the interface and closing the app come through here. False when it is
        /// still taken, so a pause doesn't return: then the thread resumes everything and ends every limit as soon as it can.
        /// </summary>
        private static bool Enter()
        {
            if (Monitor.TryEnter(Gate, Stuck ? 50 : 2000)) return true;

            if (!Stuck) Program.Logger.Error("The live FPS limit hangs: every limit ends");
            Stuck = true;

            return false;
        }

        private static string OnlyCopyName = "{93b3858f-3dac-4dc0-99cb-0476efc5adce}-livefps"; // the tests take another, so they and the app the user has open leave each other alone

        /// <summary>
        /// Two copies of the app (a test build next to the real one) must not limit at the same time: a Roblox only runs while neither pauses it,
        /// and their short runs hardly ever fall together. So the name is the same in every build,
        /// unlike Program.InstanceMutexName. Windows gives the name back when a copy ends in any way.
        /// </summary>
        private static bool BeOnlyCopy()
        {
            try
            {
                OnlyCopy = new EventWaitHandle(false, EventResetMode.ManualReset, OnlyCopyName, out bool First);

                if (First) return true;

                OnlyCopy.Dispose();
            }
            catch (Exception x) when (x is UnauthorizedAccessException || x is WaitHandleCannotBeOpenedException || x is IOException) { } // the other one runs as administrator

            OnlyCopy = null;

            return false;
        }

        /// <summary>
        /// Limits the process, or changes its limit, within one frame. Safe to call again and again: nothing happens when nothing changed.
        /// Returns why it can't be limited, or null.
        /// </summary>
        /// <param name="StartTime">UTC, so a process id Windows gave to another program is never touched.</param>
        /// <param name="Own">The frame rate it runs at by itself.</param>
        /// <param name="WhileFocused">Also while its window is the one being used.</param>
        /// <param name="Lifted">Let it run for now.</param>
        public static string Set(int Pid, DateTime StartTime, IntPtr Window, int Fps, int Own, bool WhileFocused, bool Lifted)
        {
            Client Wanted;
            bool New;

            if (!Enter()) return Hangs;

            try
            {
                if (Closed) return "the app is closing";

                New = !Clients.TryGetValue(Pid, out Wanted);

                if (New) Clients[Pid] = Wanted = Open(Pid, StartTime);
            }
            finally { Monitor.Exit(Gate); }

            bool Written = !New || Wanted.Error != null || Wanted.Pause != null || Save(); // before the first pause

            if (!Written) Wanted.Error ??= "FrameThrottle.json can't be written, so it could stay paused if the app was killed"; // before a wait that can fail: it must never be tried without the file

            if (!Enter()) return Hangs;

            try
            {
                if (Wanted.Error != null || Closed) return Wanted.Error;

                Wanted.Window = Window;
                Wanted.WhileFocused = WhileFocused;

                if (!New && Wanted.Fps == Fps && Wanted.Own == Own && Wanted.Lifted == Lifted) return null;

                if (Worker == null && !Lifted && Fps < Own && !BeOnlyCopy()) return "another copy of the app is limiting Roblox"; // asked again at the next pass

                Wanted.Fps = Fps;
                Wanted.Own = Own;
                Wanted.Lifted = Lifted;

                Resume(Wanted);
                Wanted.Cycle.Set(Fps, Own);
                Wanted.Freed = true;

                if (Lifted) Wanted.Cycle.Next = Cycle.Never;
                else Wanted.Cycle.Start(Stopwatch.GetTimestamp(), Started++ * 0.618 % 1); // spreads any number of them evenly

                if (Worker != null) Timer?.Arm(0);
                else if (Wanted.Cycle.Next != Cycle.Never)
                {
                    if (!CrashHooked) AppDomain.CurrentDomain.UnhandledException += (s, e) => StopAll();

                    CrashHooked = true;
                    Stuck = false;
                    Worker = new Thread(Run) { IsBackground = true, Name = "Live FPS limit", Priority = ThreadPriority.AboveNormal };
                    Worker.Start();
                }

                return null;
            }
            finally { Monitor.Exit(Gate); }
        }

        /// <summary>Takes the limit off. The process is running when this returns.</summary>
        public static void Remove(int Pid)
        {
            if (!Enter()) return;

            try
            {
                if (!Clients.Remove(Pid, out Client Gone)) return;

                Release(Gone);
                Timer?.Arm(0); // the last one: the thread ends now, not when it was next due

                if (Gone.Pause != null) return;
            }
            finally { Monitor.Exit(Gate); }

            Save();
        }

        /// <summary>
        /// Has the process run at full speed from now on, for a few seconds: call before asking it to close, asking its window for something, or
        /// pressing a key in it. It ends by itself, so nothing can forget to. Costs nothing for a process without a limit.
        /// </summary>
        public static void LetRun(int Pid, int Seconds = 15) => LetRun(Seconds, (Each, Of) => Each == Pid);

        /// <summary><see cref="LetRun(int, int)"/> for the Roblox with this window.</summary>
        public static void LetRun(IntPtr Window, int Seconds) => LetRun(Seconds, (Each, Of) => Of.Window == Window);

        /// <summary><see cref="LetRun(int, int)"/> for every Roblox.</summary>
        public static void LetAllRun(int Seconds) => LetRun(Seconds, (Each, Of) => true);

        private static void LetRun(int Seconds, Func<int, Client, bool> Which)
        {
            if (!Enter()) return;

            try
            {
                foreach ((int Pid, Client Of) in Clients)
                {
                    if (!Which(Pid, Of)) continue;

                    Of.RunUntil = Math.Max(Of.RunUntil, Stopwatch.GetTimestamp() + Seconds * Stopwatch.Frequency);

                    if (!Of.Cycle.Paused) continue;

                    Resume(Of);
                    Of.Cycle.Next = Of.RunUntil;
                    Of.Freed = true;
                }
            }
            finally { Monitor.Exit(Gate); }
        }

        /// <summary>Resumes every process and ends the limits for good: the app is closing, or crashing.</summary>
        public static void StopAll()
        {
            Closed = true;

            if (!Enter()) return; // Windows 11 resumes them once the app is gone, FrameThrottle.json has them on older Windows

            try
            {
                foreach (Client Each in Clients.Values) Release(Each);

                if (Clients.Count == 0) return;

                Clients.Clear();
                Timer?.Arm(0); // the thread ends
            }
            finally { Monitor.Exit(Gate); }

            Save();
        }

        private static void Run()
        {
            TimerHandle Due = null;

            try
            {
                Due = new TimerHandle();

                while (true)
                {
                    long Next = Cycle.Never;

                    lock (Gate)
                    {
                        long Now = Stopwatch.GetTimestamp();

                        foreach (Client Each in Clients.Values)
                        {
                            if (Stuck) throw new TimeoutException("a pause took more than 2 seconds");
                            if (Each.Cycle.Next <= Now + Together) Step(Each, Now);

                            Next = Math.Min(Next, Each.Cycle.Next);
                        }

                        if (Next == Cycle.Never) { Ended(); return; } // nothing is limited any more

                        Timer = Due;
                        Due.Arm(Next - Stopwatch.GetTimestamp()); // inside the lock: never over a change made meanwhile
                    }

                    Due.WaitOne();
                }
            }
            catch (Exception x)
            {
                lock (Gate)
                {
                    foreach (Client Each in Clients.Values) { Resume(Each); Each.Cycle.Next = Cycle.Never; Each.Error ??= "it stopped because of an error"; }

                    Ended();
                }

                Program.Logger.Error($"The live FPS limit stopped: {x}");
            }
            finally { Due?.Dispose(); } // last: nothing can set it any more
        }

        private static void Ended()
        {
            Worker = null;
            Timer = null;
            OnlyCopy.Dispose();
        }

        private static void Step(Client Of, long Now)
        {
            if (Of.Cycle.Paused) { Resume(Of); Of.Cycle.Resuming(Now); }
            else if (Of.RunUntil > Now) { Of.Cycle.Next = Of.RunUntil; Of.Freed = true; }
            else if (!Of.WhileFocused && IsInFront(Of) && !PerformanceLimiter.IsMinimized(Of.Window)) { Of.Cycle.Next = Now + LookAgain; Of.Freed = true; } // clicked just now: Performance Mode's next pass lifts it
            else if (Suspend(Of))
            {
                Of.Cycle.Paused = true; // first of all: whatever goes wrong below, it gets resumed
                Of.Cycle.Pausing(Now, DrawnBy(Of));
                Of.Freed = false;
            }
            else { Of.Cycle.Next = Cycle.Never; Of.Error = Refusal; } // or it has just closed
        }

        private static int DrawnBy(Client Of)
        {
            if (Of.Uncounted) return FrameCounter.Unknown;

            try { return (Of.Counter ??= FrameCounter.Of(Of.Pid)).Drawn(Of.Freed); }
            catch (Exception x)
            {
                Of.Uncounted = true;
                Program.Logger.Warn($"The live FPS limit can't count frames, so it goes by time: {x.Message}");

                return FrameCounter.Unknown;
            }
        }

        private static bool IsInFront(Client Of)
        {
            IntPtr Front = GetForegroundWindow();

            return Front == Of.Window || Win32.IsOf(Front, Of.Pid);
        }

        #region One process

        private const string Refusal = "Windows does not let the app pause it", Hangs = "pausing it hangs";

        // Nothing more than is needed: suspend and resume, the start time, and "set information", without which Windows 11 won't tie the pause to a handle
        private static Client Open(int Pid, DateTime StartTime)
        {
            Client Opened = new Client { Pid = Pid, Handle = OpenProcess(PROCESS_SUSPEND_RESUME | PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, Pid) };

            if (Opened.Handle.IsInvalid) Opened.Error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            else if (!GetProcessTimes(Opened.Handle, out Opened.Created, out _, out _, out _) || DateTime.FromFileTimeUtc(Opened.Created) != StartTime) Opened.Error = "it has closed";
            else
                try { if (NtCreateProcessStateChange(out Opened.Pause, PROCESS_STATE_CHANGE_STATE, IntPtr.Zero, Opened.Handle, 0) < 0) Opened.Error = Refusal; } // a refusal is final: the older way is not tried after it
                catch (EntryPointNotFoundException) { } // before Windows 11

            if (Opened.Error != null) { Opened.Pause?.Dispose(); Opened.Handle.Dispose(); }

            return Opened;
        }

        private static bool Suspend(Client Of) => (Of.Pause != null ? NtChangeProcessState(Of.Pause, Of.Handle, ProcessStateChangeSuspend, IntPtr.Zero, IntPtr.Zero, 0) : NtSuspendProcess(Of.Handle)) >= 0;

        /// <summary>Only undoes a pause made here, so one made by something else is left as it is.</summary>
        private static void Resume(Client Of)
        {
            if (!Of.Cycle.Paused) return;

            Of.Cycle.Paused = false;

            if (Of.Pause == null) NtResumeProcess(Of.Handle);
            else NtChangeProcessState(Of.Pause, Of.Handle, ProcessStateChangeResume, IntPtr.Zero, IntPtr.Zero, 0);
        }

        private static void Release(Client Of)
        {
            Resume(Of);
            Of.Counter?.Dispose();
            Of.Pause?.Dispose();
            Of.Handle.Dispose();
        }

        #endregion

        #region After the app was killed

        private sealed class Leftover
        {
            public int Pid;
            public long Created;
        }

        private static readonly string LeftoversPath = Path.Combine(Program.DataFolder, "FrameThrottle.json");
        private static readonly object FileLock = new object(); // taken before Gate, never inside it

        /// <summary>Writes down the ones whose pause would outlive the app. False when that failed.</summary>
        private static bool Save()
        {
            lock (FileLock)
                try
                {
                    List<Leftover> Entries;

                    if (!Enter()) return false;
                    try { Entries = Clients.Where(Each => Each.Value.Error == null && Each.Value.Pause == null).Select(Each => new Leftover { Pid = Each.Key, Created = Each.Value.Created }).ToList(); }
                    finally { Monitor.Exit(Gate); }

                    if (Entries.Count == 0) { File.Delete(LeftoversPath); return true; }

                    string Temp = LeftoversPath + ".tmp"; // moved into place, so a half-written file never hides who to resume

                    File.WriteAllText(Temp, JsonConvert.SerializeObject(Entries));
                    File.Move(Temp, LeftoversPath, true);

                    return true;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not save FrameThrottle.json: {x.Message}"); return false; }
        }

        /// <summary>
        /// Resumes the Roblox that were left paused because the app was killed while it paused them (Windows 11 has done so already).
        /// Only a Roblox with the id and start time that were written down, and only if it is paused: a file made by hand can't have
        /// the app resume another program.
        /// </summary>
        public static void RecoverLeftovers(string Name = RobloxClients.ProcessName)
        {
            List<Leftover> Entries = null;

            try
            {
                if (!File.Exists(LeftoversPath)) return;

                Entries = JsonConvert.DeserializeObject<List<Leftover>>(File.ReadAllText(LeftoversPath));
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is JsonException) { Program.Logger.Error($"FrameThrottle.json could not be read, so a Roblox may have been left paused ({x.GetType().Name})"); }

            foreach (Leftover Entry in Entries ?? new List<Leftover>())
            {
                if (Entry == null) continue;

                using SafeProcessHandle Handle = OpenProcess(PROCESS_SUSPEND_RESUME | PROCESS_QUERY_LIMITED_INFORMATION, false, Entry.Pid);

                if (Handle.IsInvalid || !GetProcessTimes(Handle, out long Created, out _, out _, out _) || Created != Entry.Created || !string.Equals(RobloxClients.NameOf(Entry.Pid), Name, StringComparison.OrdinalIgnoreCase) || !IsPaused(Entry.Pid)) continue;

                if (NtResumeProcess(Handle) >= 0) Program.Logger.Info($"Resumed Roblox {Entry.Pid}, which was left paused when the app was killed");
                else Program.Logger.Error($"Roblox {Entry.Pid} was left paused when the app was killed, and Windows would not resume it");
            }

            Save(); // nothing is limited yet: removes the file
        }

        /// <summary>A pause covers every thread. Most of them is enough here: another program may have added one since, and a running program may hold a few paused itself.</summary>
        private static bool IsPaused(int Pid)
        {
            try
            {
                using Process Found = Process.GetProcessById(Pid);
                ProcessThreadCollection Threads = Found.Threads;

                return Threads.Cast<ProcessThread>().Count(Each => Each.ThreadState == System.Diagnostics.ThreadState.Wait && Each.WaitReason == ThreadWaitReason.Suspended) * 2 > Threads.Count;
            }
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is Win32Exception) { return false; } // closed
        }

        #endregion

        #region Windows

        /// <summary>A timer more exact than Windows' usual 15 ms, where Windows has it (10 version 1803 and later).</summary>
        private sealed class TimerHandle : WaitHandle
        {
            public TimerHandle()
            {
                SafeWaitHandle Made = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_MODIFY_STATE | SYNCHRONIZE);

                if (Made.IsInvalid) { Made.Dispose(); Made = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_MODIFY_STATE | SYNCHRONIZE); }
                if (Made.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

                SafeWaitHandle = Made;
            }

            /// <param name="Ticks">Of the Stopwatch, from now.</param>
            public void Arm(long Ticks)
            {
                long Due = -Math.Max(1, (long)(Ticks * (10_000_000.0 / Stopwatch.Frequency))); // negative: from now, in 100 ns

                if (!SetWaitableTimer(SafeWaitHandle, ref Due, 0, IntPtr.Zero, IntPtr.Zero, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        private const uint PROCESS_SET_INFORMATION = 0x0200, PROCESS_SUSPEND_RESUME = 0x0800, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_STATE_CHANGE_STATE = 0x0001;
        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2, TIMER_MODIFY_STATE = 0x2, SYNCHRONIZE = 0x100000;
        private const int ProcessStateChangeSuspend = 0, ProcessStateChangeResume = 1;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint Access, bool Inherit, int ProcessId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle Handle, out long Created, out long Exited, out long Kernel, out long User);
        [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(SafeProcessHandle Handle);
        [DllImport("ntdll.dll")] private static extern int NtResumeProcess(SafeProcessHandle Handle);
        [DllImport("ntdll.dll")] private static extern int NtCreateProcessStateChange(out SafeWaitHandle StateChange, uint Access, IntPtr Attributes, SafeProcessHandle Process, ulong Reserved);
        [DllImport("ntdll.dll")] private static extern int NtChangeProcessState(SafeWaitHandle StateChange, SafeProcessHandle Process, int Action, IntPtr Extended, IntPtr ExtendedLength, ulong Reserved);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr Attributes, string Name, uint Flags, uint Access);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(SafeWaitHandle Timer, ref long DueTime, int Period, IntPtr Routine, IntPtr Argument, bool Resume);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

        #endregion
    }
}
