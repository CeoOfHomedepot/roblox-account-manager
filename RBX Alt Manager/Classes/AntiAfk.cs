using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Keeps Roblox from kicking idle accounts (Roblox disconnects a player after 20 minutes without input).
    ///
    /// Two ways, chosen per window:
    /// <list type="bullet">
    /// <item>An account connected to Account Control is told to keep itself awake from inside the game ("hive:antiafk on" to
    /// Nexus.lua), which needs no window at all. Only accounts whose script answered are counted as covered, so an older
    /// Nexus.lua that does not know the command falls back to the second way.</item>
    /// <item>Every other Roblox window gets a small key press now and then. Roblox ignores keys sent to a window that is not in
    /// front, so the window is made fully see-through, given focus for about a fifth of a second, pressed, and put back exactly
    /// as it was (minimized, place in the stack of windows, the window you were using back in front). This only happens once
    /// you have left the keyboard and mouse alone for a few seconds, and never while a full-screen program is in front.</item>
    /// </list>
    /// Runs on its own background thread; nothing here touches the UI thread.
    /// </summary>
    internal static class AntiAfk
    {
        public const string SettingKey = "AntiAfk";
        public const string MinutesKey = "AntiAfkMinutes";
        public const string KeyKey = "AntiAfkKey";
        public const string UseScriptKey = "AntiAfkUseScript";

        public const int DefaultMinutes = 10, MinMinutes = 1, MaxMinutes = 18; // Roblox kicks at 20: the longest leaves room to wait for you to stop typing

        /// <summary>What is pressed in the window. Both are harmless in nearly every game.</summary>
        public enum NudgeKey { Camera, Jump }

        /// <summary>You must have left the keyboard and mouse alone this long before a window is borrowed.</summary>
        private const int UserIdleMs = 3000;

        /// <summary>
        /// A window this long without input is pressed even while you keep using the PC (or a macro keeps sending input), since
        /// Roblox kicks at 20 minutes. Held keys or mouse buttons and full-screen programs still make it wait.
        /// </summary>
        private static volatile int LastResortMinutes = 17;

        /// <summary>Windows that were already open when anti-AFK started are pressed this soon, as they may have been idle for a while.</summary>
        private static readonly TimeSpan FirstNudgeOfOpenWindows = TimeSpan.FromSeconds(30);

        /// <summary>How long to wait for an answer from Nexus.lua before asking again.</summary>
        private static readonly TimeSpan ScriptAskEvery = TimeSpan.FromSeconds(60);

        private static readonly TimeSpan CoveredWindowLookupEvery = TimeSpan.FromSeconds(60);

        /// <summary>The Roblox client's process name. The tests point a Debug build at a stand-in, so a real Roblox open on the PC is never pressed.</summary>
        private static readonly string RobloxProcess =
#if DEBUG
            Environment.GetEnvironmentVariable("RAM_TEST_ROBLOX_PROCESS") ??
#endif
            RobloxClients.ProcessName;

        private static volatile bool enabled, UseScript = true;
        private static volatile int Minutes = DefaultMinutes;
        private static volatile NudgeKey Key = NudgeKey.Camera;

        private static Thread Worker;
        private static readonly AutoResetEvent WakeUp = new AutoResetEvent(false);
        private static volatile bool Stopping;
        private static volatile bool NudgeAllSoon;

        /// <summary>The Roblox windows of the batch being pressed now (empty otherwise). Any of them can be in front for a moment.</summary>
        private static volatile IntPtr[] Borrowing = Array.Empty<IntPtr>();

        /// <summary>True for a Roblox window that is only in front because anti-AFK borrowed it: Performance Mode does not count it as "in use".</summary>
        public static bool IsBorrowed(IntPtr Window) => Window != IntPtr.Zero && Array.IndexOf(Borrowing, Window) >= 0;

        private sealed class Tracked
        {
            public DateTime Due;
            public int Pid;
            public int Failures;
            public bool Elevated;

            /// <summary>When the window last had input: pressed here, or used by you while it was in front.</summary>
            public DateTime LastAwake;
        }

        // Only the worker thread touches these.
        private static readonly Dictionary<IntPtr, Tracked> Windows = new Dictionary<IntPtr, Tracked>();
        private static readonly Dictionary<long, (IntPtr Window, DateTime Found)> CoveredWindows = new Dictionary<long, (IntPtr, DateTime)>();
        private static bool FirstScan = true;
        private static DateTime NextScan = DateTime.MinValue, NextScriptPass = DateTime.MinValue;
        private static string WaitingReason;
        private static int LastMinutes = DefaultMinutes;

        private static readonly object StatusLock = new object();
        private static string status = "Off";

        /// <summary>What anti-AFK did last, for the Settings page.</summary>
        public static string Status { get { lock (StatusLock) return status; } }

        /// <summary>Raised from the worker thread when <see cref="Status"/> changes.</summary>
        public static event Action StatusChanged;

        public static bool Enabled => enabled;

        /// <summary>Reads the settings again. Called at start-up and whenever they are changed in Settings.</summary>
        public static void LoadSetting()
        {
            IniSection General = AccountManager.General;

            if (General == null) return;

            bool Was = enabled, Now = General.Get<bool>(SettingKey);

            if (Now && !Was) FirstScan = true; // set first, so the worker never sees "on" without it: windows already open get their first press soon

            enabled = Now;
            UseScript = !General.Exists(UseScriptKey) || General.Get<bool>(UseScriptKey);
            Minutes = int.TryParse(General.Get(MinutesKey), out int Saved) ? Math.Clamp(Saved, MinMinutes, MaxMinutes) : DefaultMinutes;
            Key = Enum.TryParse(General.Get(KeyKey), true, out NudgeKey Chosen) && Enum.IsDefined(Chosen) ? Chosen : NudgeKey.Camera;
#if DEBUG
            if (int.TryParse(General.Get("AntiAfkLastResortMinutes"), out int LastResort)) LastResortMinutes = Math.Clamp(LastResort, 1, 19); // the tests wait less
#endif

            if (!enabled) SetStatus("Off");
            else if (!Was) SetStatus("On: watching for Roblox windows");

            WakeUp.Set();
        }

        /// <summary>Starts the background thread. Safe to call more than once.</summary>
        public static void Start()
        {
            if (Worker != null) return;

            Worker = new Thread(Run) { IsBackground = true, Name = "Anti-AFK", Priority = ThreadPriority.AboveNormal };
            Worker.Start();
        }

        /// <summary>The manager is closing. Waits briefly so a window in the middle of a key press is put back first.</summary>
        public static void Stop()
        {
            Stopping = true;
            WakeUp.Set();

            try { Worker?.Join(3000); } catch { }
        }

        /// <summary>Presses every window as soon as you leave the keyboard and mouse alone (the Settings page's button).</summary>
        public static void NudgeNow()
        {
            NudgeAllSoon = true;
            WakeUp.Set();
        }

        private static void SetStatus(string Text)
        {
            lock (StatusLock)
            {
                if (status == Text) return;

                status = Text;
            }

            try { StatusChanged?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Anti-AFK status handler failed: {x.Message}"); }
        }

        private static void Run()
        {
            while (!Stopping)
            {
                // Off, with no script connected to tell: each pass then only checks that, so it looks every 5 seconds instead of
                // every second. Turning anti-AFK on (or stopping) wakes it at once.
                WakeUp.WaitOne(!enabled && Nexus.NexusServer.ContextList.IsEmpty ? 5000 : 1000);

                if (Stopping) break;

                try { Pass(); }
                catch (Exception x) { Program.Logger.Error($"Anti-AFK pass failed: {x}"); }
            }
        }

        private static void Pass()
        {
            DateTime Now = DateTime.UtcNow;

            if (Now >= NextScriptPass)
            {
                NextScriptPass = Now.AddSeconds(5);

                UpdateScripts(Now);
            }

            if (!enabled)
            {
                Windows.Clear();
                CoveredWindows.Clear();
                NudgeAllSoon = false;

                return;
            }

            int Interval = Minutes;

            if (Interval != LastMinutes)
            {
                foreach (Tracked Each in Windows.Values)
                    if (Each.Due > Now.AddMinutes(Interval)) Each.Due = Now.AddMinutes(Interval); // a shorter interval counts from now

                LastMinutes = Interval;
            }

            if (Now >= NextScan || NudgeAllSoon)
            {
                NextScan = Now.AddSeconds(5);

                Scan(Now);
            }

            HashSet<IntPtr> Covered = FindCoveredWindows(Now);

            Covered.IntersectWith(Windows.Keys); // only windows that are tracked count (and are shown)

            // A screenshot (WindowCapture) may have one of these windows open for a moment. Waited for before looking at what you
            // are doing, and kept until the window you were using is back in front. Never waited for long: keeping an account
            // from being kicked matters more.
            using WindowTurn Turn = Windows.Values.Any(Each => !Each.Elevated && (NudgeAllSoon || Now >= Each.Due)) ? new WindowTurn(5000) : default;

            if (Stopping) return;

            IntPtr Front = GetForegroundWindow();
            uint Idle = IdleMs();

            List<IntPtr> Due = new List<IntPtr>();

            foreach (KeyValuePair<IntPtr, Tracked> Each in Windows)
            {
                if (Covered.Contains(Each.Key)) { Each.Value.Due = Now.AddMinutes(Minutes); continue; } // kept awake by its script
                if (Each.Value.Elevated) continue; // keys cannot reach a Roblox run as administrator from here

                // You are using this one yourself: your own input keeps it awake.
                if (Each.Key == Front && Idle < UserIdleMs) { Each.Value.Due = Now.AddMinutes(Minutes); Each.Value.LastAwake = Now; continue; }

                if (NudgeAllSoon || Now >= Each.Value.Due) Due.Add(Each.Key);
            }

            if (Due.Count == 0)
            {
                NudgeAllSoon = false;
                WaitingReason = null;

                ShowIdleStatus(Covered.Count);

                return;
            }

            string Blocked = WhyNotNow(Idle, out bool OnlyBusy);
            bool LastResort = false;

            if (Blocked != null)
            {
                // You (or a macro) keep using the keyboard or mouse: a window close to being kicked is pressed anyway.
                TimeSpan Limit = TimeSpan.FromMinutes(Math.Max(Minutes, LastResortMinutes));
                List<IntPtr> Urgent = OnlyBusy ? Due.Where(Window => Now - Windows[Window].LastAwake >= Limit).ToList() : new List<IntPtr>();

                if (Urgent.Count == 0)
                {
                    if (WaitingReason != Blocked) Program.Logger.Info($"Anti-AFK is waiting to press {Due.Count} Roblox window(s): {Blocked}");

                    WaitingReason = Blocked;
                    SetStatus($"Waiting: {Blocked}");

                    return;
                }

                Program.Logger.Info($"Anti-AFK is pressing {Urgent.Count} Roblox window(s) while the keyboard or mouse is in use: they are close to being kicked for being idle");

                Due = Urgent;
                LastResort = true;
            }

            WaitingReason = null;
            if (!LastResort) NudgeAllSoon = false;

            Nudge(Due, Now, Covered.Count, LastResort);
        }

        private static void ShowIdleStatus(int CoveredCount)
        {
            int Open = Windows.Count;

            if (Open == 0) { SetStatus("On: no Roblox windows open"); return; }

            DateTime Next = Windows.Where(Each => Each.Value.Due > DateTime.UtcNow && !Each.Value.Elevated).Select(Each => Each.Value.Due).DefaultIfEmpty(DateTime.UtcNow).Min();
            int Elevated = Windows.Values.Count(Each => Each.Elevated);
            string Script = (CoveredCount > 0 ? $", {CoveredCount} kept awake by Account Control" : "") + (Elevated > 0 ? $", {Elevated} cannot be pressed (Roblox is running as administrator)" : "");
            int Pressed = Open - CoveredCount - Elevated;

            SetStatus(Pressed > 0
                ? $"On: {Open} Roblox window{(Open == 1 ? "" : "s")}{Script}. Next press at {Next.ToLocalTime():HH:mm}"
                : $"On: {Open} Roblox window{(Open == 1 ? "" : "s")}{Script}");
        }

        /// <summary>Null when windows may be borrowed now, otherwise what is being waited for.</summary>
        /// <param name="OnlyBusy">True when the only reason is that the keyboard or mouse was used in the last few seconds.</param>
        private static string WhyNotNow(uint Idle, out bool OnlyBusy)
        {
            OnlyBusy = false;

            foreach (int Held in new[] { VK_LBUTTON, VK_RBUTTON, VK_MBUTTON, VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN })
                if ((GetAsyncKeyState(Held) & 0x8000) != 0) return "for a held key or mouse button to be let go";

            if (SHQueryUserNotificationState(out int State) == 0)
            {
                if (State == QUNS_NOT_PRESENT) return "the screen is locked or the screen saver is on";
                if (State == QUNS_PRESENTATION_MODE) return "presentation mode is on";

                // A full-screen program other than Roblox is never interrupted (it could be a game played with a controller,
                // which does not count as keyboard or mouse input). A full-screen Roblox is fine to borrow from.
                if ((State == QUNS_BUSY || State == QUNS_RUNNING_D3D_FULL_SCREEN) && !IsRobloxWindow(GetForegroundWindow()))
                    return "a full-screen program is in front";
            }

            if (Idle < UserIdleMs)
            {
                OnlyBusy = true;
                return "for you to leave the keyboard and mouse for a few seconds";
            }

            return null;
        }

        #region Finding windows

        /// <summary>Finds the Roblox game windows that are open now and forgets the ones that closed.</summary>
        private static void Scan(DateTime Now)
        {
            HashSet<IntPtr> Seen = new HashSet<IntPtr>();

            foreach (Process Found in RobloxClients.OpenShared(RobloxProcess))
                try
                {
                    IntPtr Window = Found.MainWindowHandle;

                    if (Window == IntPtr.Zero || !IsRobloxWindow(Window)) continue;

                    Seen.Add(Window);

                    if (Windows.TryGetValue(Window, out Tracked Known) && Known.Pid == Found.Id) continue;

                    RepairLeftInvisible(Window);

                    bool Elevated = IsElevated(Found.Id);

                    if (Elevated) Program.Logger.Warn($"Anti-AFK cannot press Roblox window {Window} (process {Found.Id}): it runs as administrator and the manager does not");

                    // A window that opens while anti-AFK is on was just used (launched); one already open may have sat idle.
                    Windows[Window] = FirstScan
                        ? new Tracked { Pid = Found.Id, Elevated = Elevated, Due = Now + FirstNudgeOfOpenWindows, LastAwake = Now.AddMinutes(-Minutes) }
                        : new Tracked { Pid = Found.Id, Elevated = Elevated, Due = Now.AddMinutes(Minutes), LastAwake = Now };
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { } // exited, or elevated

            foreach (IntPtr Gone in Windows.Keys.Where(Window => !Seen.Contains(Window)).ToList())
                Windows.Remove(Gone);

            FirstScan = false;
        }

        /// <summary>
        /// A Roblox window that is layered and fully see-through was left so by a manager that closed in the middle of a press
        /// (Roblox never does that itself): it is made visible again.
        /// </summary>
        private static void RepairLeftInvisible(IntPtr Window)
        {
            int Style = GetWindowLong(Window, GWL_EXSTYLE);

            if ((Style & WS_EX_LAYERED) == 0 || !GetLayeredWindowAttributes(Window, out _, out byte Alpha, out uint Flags)) return;
            if ((Flags & LWA_ALPHA) == 0 || Alpha != 0) return;

            SetWindowLong(Window, GWL_EXSTYLE, Style & ~WS_EX_LAYERED);
            RedrawWindow(Window, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_FRAME | RDW_ALLCHILDREN);

            Program.Logger.Info($"Anti-AFK made Roblox window {Window} visible again (it was left see-through)");
        }

        private static readonly bool SelfElevated = IsElevatedToken(Environment.ProcessId) == true;

        /// <summary>
        /// Whether a process runs as administrator. Windows silently drops keys sent to it from a program that does not, so
        /// it cannot be pressed. When its token cannot be read, it counts as one only if its start time cannot be read either
        /// (as for any process run as administrator); otherwise it is pressed as usual.
        /// </summary>
        private static bool IsElevated(int Pid)
        {
            if (SelfElevated) return false; // run as administrator ourselves: every window can be reached

            bool? Token = IsElevatedToken(Pid);

            if (Token != null) return Token.Value;

            try
            {
                using Process Found = Process.GetProcessById(Pid);
                _ = Found.StartTime;

                return false;
            }
            catch (System.ComponentModel.Win32Exception) { return true; } // access denied
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException) { return false; } // exited
        }

        private static bool? IsElevatedToken(int Pid)
        {
            IntPtr Process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, Pid);

            if (Process == IntPtr.Zero) return null;

            try
            {
                if (!OpenProcessToken(Process, TOKEN_QUERY, out IntPtr Token)) return null;

                try { return GetTokenInformation(Token, TokenElevation, out int Elevation, sizeof(int), out _) ? Elevation != 0 : null; }
                finally { CloseHandle(Token); }
            }
            finally { CloseHandle(Process); }
        }

        /// <summary>A Roblox game window: owned by RobloxPlayerBeta, titled "Roblox" (or a title the manager gave it).</summary>
        private static bool IsRobloxWindow(IntPtr Window)
        {
            if (Window == IntPtr.Zero || !IsWindow(Window)) return false;

            GetWindowThreadProcessId(Window, out uint Pid);

            if (Pid == 0) return false;

            StringBuilder Title = new StringBuilder(256);
            GetWindowText(Window, Title, Title.Capacity);

            if (!Title.ToString().StartsWith(WindowNames.RobloxTitle, StringComparison.Ordinal)) return false;

            // Asked of the process itself: Process.ProcessName lists every process on the PC (about 10 ms), once per window per pass.
            return string.Equals(RobloxClients.NameOf((int)Pid), RobloxProcess, StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Account Control (Nexus.lua)

        /// <summary>Tells connected scripts to switch their own anti-AFK on or off, to match the settings.</summary>
        private static void UpdateScripts(DateTime Now)
        {
            bool Want = enabled && UseScript;

            foreach (ControlledAccount Each in NexusServer.ContextList.Values.Distinct())
            {
                if (!Each.IsOnline || !Each.ClientCanReceive || Each.Elsewhere != null) continue; // another PC sees to its own

                int State = Each.ScriptAntiAfkState; // what the script last said: unknown, off or on

                if (State == (Want ? ControlledAccount.AntiAfkOn : ControlledAccount.AntiAfkOff)) continue;

                // Asked for this already and waiting for an answer (an older Nexus.lua never gives one: asked again now and then).
                // A script that has not said anything is told "off" only once per connection, since off is what it starts with.
                if (Each.AntiAfkAskedFor == Want && (Now - Each.AntiAfkAsked < ScriptAskEvery || (!Want && State == ControlledAccount.AntiAfkUnknown))) continue;

                Each.AntiAfkAsked = Now;
                Each.AntiAfkAskedFor = Want;

                try { Each.SendMessage("hive:antiafk " + (Want ? "on" : "off")); }
                catch (Exception x) { Program.Logger.Error($"Could not tell {Each.Username}'s script about anti-AFK: {x.Message}"); }
            }
        }

        /// <summary>The windows of accounts whose script said it keeps them awake. Those are never borrowed.</summary>
        private static HashSet<IntPtr> FindCoveredWindows(DateTime Now)
        {
            HashSet<IntPtr> Covered = new HashSet<IntPtr>();

            if (!UseScript) { CoveredWindows.Clear(); return Covered; }

            HashSet<long> Online = new HashSet<long>();

            foreach (ControlledAccount Each in NexusServer.ContextList.Values.Distinct())
            {
                Account Linked = Each.LinkedAccount;

                if (Linked == null || Each.Elsewhere != null || !Each.IsOnline || !Each.ScriptAntiAfk) continue;

                Online.Add(Linked.UserID);

                if (!CoveredWindows.TryGetValue(Linked.UserID, out var Known) || Now - Known.Found > CoveredWindowLookupEvery || (Known.Window != IntPtr.Zero && !IsWindow(Known.Window)))
                {
                    IntPtr Found = WindowNames.FindWindow(Linked, Window => PerformanceManager.IsWindowOfOtherAccount(Window, Linked.UserID));

                    Known = (Found, Now);
                    CoveredWindows[Linked.UserID] = Known;
                }

                if (Known.Window != IntPtr.Zero) Covered.Add(Known.Window);
            }

            foreach (long Gone in CoveredWindows.Keys.Where(UserID => !Online.Contains(UserID)).ToList())
                CoveredWindows.Remove(Gone);

            return Covered;
        }

        #endregion

        #region Pressing

        /// <param name="LastResort">Pressing while you use the PC: your input does not stop the batch.</param>
        private static void Nudge(List<IntPtr> Due, DateTime Now, int CoveredCount, bool LastResort)
        {
            IntPtr Previous = GetForegroundWindow();
            int Done = 0, Failed = 0;
            bool Interrupted = false;

            LastOwnInput = Environment.TickCount64; // any input from here on that is not ours is yours
            Borrowing = Due.ToArray();

            try
            {
                foreach (IntPtr Window in Due)
                {
                    if (Stopping) break;

                    // Our own presses count as input too, so input newer than the last one we sent is yours: stop at once.
                    if (!LastResort && UserTouchedSince(LastOwnInput))
                    {
                        Interrupted = true;
                        break;
                    }

                    if (!Windows.TryGetValue(Window, out Tracked State)) continue;

                    bool Pressed = NudgeOne(Window, Window == Previous);

                    if (Pressed)
                    {
                        State.Failures = 0;
                        State.Due = Now.AddMinutes(Minutes);
                        State.LastAwake = DateTime.UtcNow;
                        Done++;
                    }
                    else
                    {
                        State.Failures++;
                        State.Due = DateTime.UtcNow.AddSeconds(Math.Min(60, 10 * State.Failures)); // tried again soon, never given up on
                        Failed++;

                        if (State.Failures == 3) Program.Logger.Warn($"Anti-AFK keeps failing to press Roblox window {Window} (process {State.Pid}): it may be frozen or running as administrator");
                    }
                }
            }
            finally
            {
                RestoreForeground(Previous);
                Borrowing = Array.Empty<IntPtr>();
            }

            if (Done > 0 || Failed > 0)
                Program.Logger.Info($"Anti-AFK pressed {Done} Roblox window(s){(Failed > 0 ? $", {Failed} could not be pressed" : "")}{(Interrupted ? " (stopped early: you used the keyboard or mouse)" : "")}");

            string Script = CoveredCount > 0 ? $"; {CoveredCount} kept awake by Account Control" : "";

            if (Interrupted && Done == 0) SetStatus("Waiting: you used the keyboard or mouse");
            else SetStatus($"Pressed {Done} window{(Done == 1 ? "" : "s")} at {DateTime.Now:HH:mm}{(Failed > 0 ? $", {Failed} could not be pressed (frozen or run as administrator?)" : "")}{Script}");
        }

        /// <summary>Holds <see cref="WindowCapture.WindowGate"/> until disposed, or nothing when it was not free in time.</summary>
        private readonly struct WindowTurn : IDisposable
        {
            private readonly bool Held;

            public WindowTurn(int WaitMs) => Held = Monitor.TryEnter(WindowCapture.WindowGate, WaitMs);

            public void Dispose() { if (Held) Monitor.Exit(WindowCapture.WindowGate); }
        }

        /// <summary>Gives one window focus while it is see-through, presses the key, and puts it back as it was.</summary>
        /// <param name="InFront">The window you were already looking at: it is pressed as it is, not hidden.</param>
        private static bool NudgeOne(IntPtr Window, bool InFront)
        {
            FrameThrottle.LetRun(Window, 5); // it has to be running to take the focus and the key

            if (!IsWindow(Window) || IsHungAppWindow(Window) || !IsWindowVisible(Window)) return false;

            bool WasMinimized = IsIconic(Window);
            IntPtr Above = WasMinimized ? IntPtr.Zero : GetWindow(Window, GW_HWNDPREV); // its place in the stack of windows

            int Style = GetWindowLong(Window, GWL_EXSTYLE);
            bool WasLayered = (Style & WS_EX_LAYERED) != 0;
            uint OldKey = 0, OldFlags = 0;
            byte OldAlpha = 255;

            // A window that is already see-through in some other way (UpdateLayeredWindow) cannot be put back exactly: leave its look alone.
            bool CanHide = !InFront && (!WasLayered || GetLayeredWindowAttributes(Window, out OldKey, out OldAlpha, out OldFlags));

            try
            {
                if (CanHide)
                {
                    if (!WasLayered) SetWindowLong(Window, GWL_EXSTYLE, Style | WS_EX_LAYERED);

                    SetLayeredWindowAttributes(Window, 0, 0, LWA_ALPHA);
                }

                if (WasMinimized)
                {
                    ShowWindow(Window, SW_SHOWNOACTIVATE);
                    Thread.Sleep(120); // Roblox needs a moment after being restored before it takes input
                }

                if (!Activate(Window)) return false;

                Thread.Sleep(WasMinimized ? 120 : 50); // lets Roblox see that it has focus before the key arrives

                bool Sent = Key == NudgeKey.Jump
                    ? Press(Window, VK_SPACE, false)
                    : Press(Window, VK_LEFT, true) && Press(Window, VK_RIGHT, true); // turns the camera a little and back

                Thread.Sleep(50); // and the key up before focus moves on

                return Sent;
            }
            finally
            {
                try
                {
                    if (WasMinimized) ShowWindow(Window, SW_SHOWMINNOACTIVE);
                    else if (Above != IntPtr.Zero && IsWindow(Above))
                        SetWindowPos(Window, Above, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

                    if (CanHide)
                    {
                        if (WasLayered) SetLayeredWindowAttributes(Window, OldKey, OldAlpha, OldFlags);
                        else
                        {
                            SetWindowLong(Window, GWL_EXSTYLE, GetWindowLong(Window, GWL_EXSTYLE) & ~WS_EX_LAYERED);
                            RedrawWindow(Window, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_FRAME | RDW_ALLCHILDREN);
                        }
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Anti-AFK could not put Roblox window {Window} back as it was: {x.Message}"); }
            }
        }

        /// <summary>Brings a window to the front from the background. Windows only allows that to the program you are using, unless asked through its input queue.</summary>
        private static bool Activate(IntPtr Window)
        {
            if (GetForegroundWindow() == Window) return true;

            IntPtr Front = GetForegroundWindow();
            uint FrontThread = Front != IntPtr.Zero ? GetWindowThreadProcessId(Front, out _) : 0;
            uint TargetThread = GetWindowThreadProcessId(Window, out _);
            uint Own = GetCurrentThreadId();

            bool AttachedFront = FrontThread != 0 && FrontThread != Own && AttachThreadInput(Own, FrontThread, true);
            bool AttachedTarget = TargetThread != 0 && TargetThread != Own && TargetThread != FrontThread && AttachThreadInput(Own, TargetThread, true);

            try
            {
                BringWindowToTop(Window);
                SetForegroundWindow(Window);
            }
            finally
            {
                if (AttachedTarget) AttachThreadInput(Own, TargetThread, false);
                if (AttachedFront) AttachThreadInput(Own, FrontThread, false);
            }

            if (GetForegroundWindow() != Window) SwitchToThisWindow(Window, true);

            for (int Waited = 0; Waited < 120 && GetForegroundWindow() != Window; Waited += 15) Thread.Sleep(15);

            return GetForegroundWindow() == Window;
        }

        /// <summary>Puts the window you were using back in front.</summary>
        private static void RestoreForeground(IntPtr Previous)
        {
            if (Previous == IntPtr.Zero || !IsWindow(Previous)) return; // nothing was in front (a window had just closed): nothing to put back

            IntPtr Front = GetForegroundWindow();

            // Only take the front back from a window we borrowed: if you switched to something else meanwhile, that stays.
            if (Front == Previous || !IsBorrowed(Front)) return;

            uint FrontThread = Front != IntPtr.Zero ? GetWindowThreadProcessId(Front, out _) : 0;
            uint Own = GetCurrentThreadId();
            bool Attached = FrontThread != 0 && FrontThread != Own && AttachThreadInput(Own, FrontThread, true);

            try
            {
                SetForegroundWindow(Previous);
            }
            finally
            {
                if (Attached) AttachThreadInput(Own, FrontThread, false);
            }

            if (GetForegroundWindow() != Previous)
            {
                Thread.Sleep(30);
                SetForegroundWindow(Previous);
            }

            if (GetForegroundWindow() != Previous) Program.Logger.Warn("Anti-AFK could not put the window you were using back in front");
        }

        private static long LastOwnInput = Environment.TickCount64;

        /// <summary>Presses and lets go of one key, but only while the window is still the one in front.</summary>
        private static bool Press(IntPtr Window, ushort VirtualKey, bool Extended)
        {
            if (GetForegroundWindow() != Window) return false;

            ushort Scan = (ushort)MapVirtualKey(VirtualKey, MAPVK_VK_TO_VSC);
            uint Flags = Extended ? KEYEVENTF_EXTENDEDKEY : 0;

            if (!Send(VirtualKey, Scan, Flags)) return false;

            Thread.Sleep(40); // held for a couple of frames, so even a slowed-down Roblox sees it

            bool Up = Send(VirtualKey, Scan, Flags | KEYEVENTF_KEYUP); // always sent, so a key is never left held down

            LastOwnInput = Environment.TickCount64;

            if (GetForegroundWindow() != Window)
            {
                // Something took the front during the press, so the key-up went there: tell Roblox directly, or it may think the key is still held.
                long LParam = 1L | ((long)Scan << 16) | (Extended ? 1L << 24 : 0) | (1L << 30) | (1L << 31);
                PostMessage(Window, WM_KEYUP, (IntPtr)VirtualKey, (IntPtr)LParam);
                Program.Logger.Warn("Anti-AFK: another window took the front during a key press");

                return false;
            }

            return Up;
        }

        private static bool Send(ushort VirtualKey, ushort Scan, uint Flags)
        {
            INPUT[] Inputs = { new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = VirtualKey, wScan = Scan, dwFlags = Flags } } } };

            bool Sent = SendInput(1, Inputs, Marshal.SizeOf<INPUT>()) == 1;

            LastOwnInput = Environment.TickCount64;

            return Sent;
        }

        #endregion

        #region Input idle time

        /// <summary>How long since the last keyboard or mouse input anywhere (ours included).</summary>
        private static uint IdleMs()
        {
            LASTINPUTINFO Info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };

            if (!GetLastInputInfo(ref Info)) return uint.MaxValue;

            return unchecked((uint)Environment.TickCount - Info.dwTime);
        }

        /// <summary>True when there was keyboard or mouse input after the given moment (with a little room for our own presses to land).</summary>
        private static bool UserTouchedSince(long Moment)
        {
            uint Idle = IdleMs();

            if (Idle == uint.MaxValue) return false;

            long LastInput = Environment.TickCount64 - Idle;

            return LastInput > Moment + 50;
        }

        #endregion

        #region Win32

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const uint LWA_ALPHA = 0x2;
        private const int SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7;
        private const uint GW_HWNDPREV = 3;
        private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
        private const uint INPUT_KEYBOARD = 1, KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2;
        private const uint MAPVK_VK_TO_VSC = 0;
        private const ushort VK_SPACE = 0x20, VK_LEFT = 0x25, VK_RIGHT = 0x27;
        private const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_MBUTTON = 0x04, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
        private const uint RDW_INVALIDATE = 0x1, RDW_ALLCHILDREN = 0x80, RDW_FRAME = 0x400;
        private const uint WM_KEYUP = 0x0101;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x8;
        private const int TokenElevation = 20;
        private const int QUNS_NOT_PRESENT = 1, QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public InputUnion U; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO Info);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int Key);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int State);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr Window);
        [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr Window, bool AltTab);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr Window, out uint Pid);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint Attach, uint To, bool DoAttach);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr Window, int Command);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr Window, uint Relation);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr Window, IntPtr InsertAfter, int X, int Y, int Width, int Height, uint Flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr Window, int Index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr Window, int Index, int Value);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr Window, IntPtr Rect, IntPtr Region, uint Flags);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr Window, uint Message, IntPtr WParam, IntPtr LParam);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint Access, bool Inherit, int Pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr Handle);
        [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr Process, uint Access, out IntPtr Token);
        [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr Token, int Class, out int Value, int Length, out int Returned);
        [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr Window, out uint Key, out byte Alpha, out uint Flags);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr Window, uint Key, byte Alpha, uint Flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr Window, StringBuilder Text, int MaxCount);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint Code, uint MapType);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint Count, INPUT[] Inputs, int Size);

        #endregion
    }
}
