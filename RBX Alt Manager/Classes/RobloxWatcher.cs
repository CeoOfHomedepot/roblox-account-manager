using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Timers;

namespace RBX_Alt_Manager.Classes
{
    internal class RobloxWatcher
    {
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        // Not next to the app: that folder is often Downloads, where a website could drop a "handle.bin" of its own
        public static string HandlePath => Path.Combine(LocalFiles.AppDataFolder, "handle.exe");

        private static string HandleHash;

        /// <summary>
        /// Makes sure the Handle program on disk is exactly the one built into the app, writing it again if it is missing or
        /// was changed. Call right before running it. Returns false if it could not be written.
        /// </summary>
        public static bool EnsureHandle()
        {
            try
            {
                // Hashed and copied straight from the executable: the 760 KB program is not loaded into memory for every look for a log
                if (HandleHash == null)
                    using (Stream Built = Properties.Resources.OpenHandle())
                        HandleHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Built));

                if (File.Exists(HandlePath) && LocalFiles.Sha256Of(HandlePath) == HandleHash) return true;

                if (File.Exists(HandlePath)) Program.Logger.Warn($"{HandlePath} was not the Handle built into the app; writing it again");

                using (Stream Built = Properties.Resources.OpenHandle())
                using (FileStream Written = new FileStream(HandlePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    Built.CopyTo(Written);

                return LocalFiles.Sha256Of(HandlePath) == HandleHash;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not write {HandlePath}: {x.Message}");

                return false;
            }
        }

        // Added to by the process check and removed from by each RobloxProcess's own exit timer, on other threads: both under Sync
        internal static readonly object Sync = new object();
        public static HashSet<int> Seen = new HashSet<int>();
        public static List<RobloxProcess> Instances = new List<RobloxProcess>();
        public static bool VerifyDataModel = true;
        public static bool IgnoreExistingProcesses = true;
        public static bool CloseIfMemoryLow = false;
        public static bool CloseIfWindowTitle = false;
        public static bool RememberWindowPositions = false;
        public static int MemoryLowValue = 200;
        public static string ExpectedWindowTitle = "Roblox";

        public static Timer ReadTimer
        {
            get
            {
                if (readTimer == null)
                {
                    readTimer = new Timer(250);
                    readTimer.Elapsed += (s, e) => LogFileRead?.Invoke(null, new EventArgs());
                }

                return readTimer;
            }
        }
        private static Timer readTimer;

        public static event EventHandler<EventArgs> LogFileRead;

        public static void CheckProcesses()
        {
            IntPtr Focused = GetForegroundWindow();

            foreach (var process in RobloxClients.Shared()) // not OpenShared: a new one is kept in Instances
            {
                bool Kept = false; // only a process handed to a RobloxProcess is kept; the others used to wait for the finalizer to close their handles

                try
                {
                    if (process.MainWindowHandle == Focused) continue; // Entirely ignore focused windows

                    bool Closed = false;

                    void Kill(string Reason, string ForLog = null) // ForLog is not told to anyone
                    {
                        Program.Logger.Info($"Attempting to kill process {process.Id}, reason: {Reason}{ForLog}");

                        try
                        {
                            Action<bool> Tell = ClientAlerts.PrepareClosed(process.Id, Reason);

                            if (Closed = RobloxBackground.CloseClient(process)) Tell?.Invoke(true);
                        }
                        catch { }
                    }

                    string CommandLine = process.GetCommandLine();

                    // This ignores the second roblox process which would cause 268 (Unexpected client behavior) kicks if it were closed,
                    // and anything that was not launched with a login ticket and a place to join.
                    // Roblox's idle background process is not a client either; one a launch was handed to is.
                    if (!RobloxBackground.IsGameClient(process.Id, CommandLine)) continue;

                    try
                    {
                        if ((DateTime.Now - (RobloxBackground.AdoptedAt(process.Id) ?? process.StartTime)).TotalSeconds > 30) // Roblox shouldn't take that long to startup, right? Surely nobody will be using a potato with these settings. (A background process started long before its game.)
                        {
                            if (CloseIfMemoryLow)
                            {
                                // Performance Mode empties a limited client's working set on purpose every so often, so for those
                                // the most it filled back up to in the last minute or so is measured instead (see LimitedPeakMB).
                                long? LimitedMB = PerformanceManager.LimitedPeakMB(process.Id, out bool CanTell);
                                // Asked of the process itself: WorkingSet64 on a refreshed Process lists every process on the PC again.
                                long MemoryMB = LimitedMB ?? (Utilities.ReadMemory(process.Id, out long WorkingSet, out _) ? WorkingSet : process.WorkingSet64) / 1024 / 1024;

                                if (CanTell && MemoryMB < MemoryLowValue)
                                    Kill($"Low Memory ({MemoryMB}{(LimitedMB.HasValue ? " MB at most in the last minute, under Performance Mode" : "")} < {MemoryLowValue})");
                            }

                            if (!Closed && CloseIfWindowTitle && process.MainWindowTitle != ExpectedWindowTitle && !WindowNames.IsOurs(process.MainWindowHandle, process.MainWindowTitle)) // a title the manager set itself is not "wrong"
                                Kill("Window title isn't the expected one", $": {ExpectedWindowTitle}, got {process.MainWindowTitle}"); // a title can hold a username
                        }
                    }
                    catch (Exception x) { Program.Logger.Error($"Error with checking for Memory & Window Title: {x.Message}\n{x.StackTrace}"); }

                    if (Closed) continue;

                    if (RememberWindowPositions && (DateTime.Now - process.StartTime).TotalSeconds > 30)
                    {
                        string TrackerID = RobloxBackground.TrackerOf(process.Id, CommandLine) ?? string.Empty;

                        if (TrackerID.Length > 0 && AccountManager.AccountsList.FirstOrDefault(Account => Account.BrowserTrackerID == TrackerID) is Account account)
                            try { RememberPosition(account, process.MainWindowHandle); }
                            catch { }
                    }

                    lock (Sync)
                        if (Seen.Contains(process.Id)) continue;

                    try
                    {
                        if (process.HasExited) continue; // Will throw an exception if we have no access, wrapped in a try-catch to ignore Roblox's second process which is ran with elevated permissions

                        RobloxProcess Watched = new RobloxProcess(process);
                        Kept = true;

                        lock (Sync)
                        {
                            Instances.Add(Watched);
                            Seen.Add(process.Id);
                        }
                    }
                    catch (Exception x) { Program.Logger.Error($"Access to Process {process.Id} denied! This may be due to roblox being ran as admin or roblox's second process(This message can be ignored): {x.Message}"); }
                }
                finally { if (!Kept) process.Dispose(); }
            }
        }

        /// <summary>
        /// Saves where the account's Roblox window is, for "Save window positions". Minimized windows (Performance Mode
        /// minimizes background clients; Windows parks them at -32000) and windows on no screen are skipped, so a client
        /// is never put back off-screen. The accounts file is only written when the position actually changed.
        /// </summary>
        private static void RememberPosition(Account Owner, IntPtr Window)
        {
            if (Window == IntPtr.Zero || IsIconic(Window) || !GetWindowRect(Window, out RECT Rect)) return;
            if (Rect.Right <= Rect.Left || Rect.Bottom <= Rect.Top || MonitorFromRect(ref Rect, MONITOR_DEFAULTTONULL) == IntPtr.Zero) return;

            bool Changed = false;

            void Keep(string Name, int Value)
            {
                string Text = Value.ToString();

                if (Owner.GetField(Name) == Text) return;

                Owner.Fields[Name] = Text;
                Changed = true;
            }

            Keep("Window_Position_X", Rect.Left);
            Keep("Window_Position_Y", Rect.Top);
            Keep("Window_Width", Rect.Right - Rect.Left);
            Keep("Window_Height", Rect.Bottom - Rect.Top);

            if (Changed) AccountManager.SaveAccounts();
        }

        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

        private const uint MONITOR_DEFAULTTONULL = 0;

        public static bool IsHandleEulaAccepted()
        {
            RegistryKey AcceptedHEULA = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Sysinternals\Handle");
            object EulaObject = AcceptedHEULA?.GetValue("EulaAccepted");

            return AcceptedHEULA != null && EulaObject != null && int.TryParse(EulaObject.ToString(), out int EULA) && EULA == 1;
        }
    }
}