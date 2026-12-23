using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Puts each account's name in its Roblox window's title ("Roblox - Main (Username)"), so windows and taskbar
    /// buttons can be told apart. Called by Performance Mode's pass over the running instances, which already knows
    /// which account each window belongs to.
    ///
    /// Only a window titled exactly "Roblox", or one still showing the title set here, is renamed: a title Roblox sets
    /// itself (an error or crash screen) is left alone, and the title always starts with "Roblox" so tools that look
    /// for a window whose title begins with it still find it.
    /// </summary>
    internal static class WindowNames
    {
        public const string RobloxTitle = "Roblox";
        public const string SettingKey = "NameRobloxWindows";

        /// <summary>Every title set here starts with this, which is how one left over from an earlier run (or a window that
        /// briefly stopped being its process's main window) is still recognised as ours.</summary>
        private const string OurPrefix = RobloxTitle + " - ";

        /// <summary>A window that refuses a title is tried again after this long, doubling up to the longest wait.</summary>
        private const int FirstRetrySeconds = 3, LongestRetrySeconds = 60;

        /// <summary>The title set on each window by this class, so it can be recognised (Watcher) and put back.</summary>
        private static readonly ConcurrentDictionary<IntPtr, string> Applied = new ConcurrentDictionary<IntPtr, string>();

        /// <summary>Windows that refused a new title (busy loading, hung, or an elevated Roblox): how often, and when to try next.</summary>
        private static readonly ConcurrentDictionary<IntPtr, (int Count, DateTime Next)> Failures = new ConcurrentDictionary<IntPtr, (int, DateTime)>();

        private static volatile bool enabled;
        private static volatile bool HideUsernames;
        private static volatile bool Stopping;

        /// <summary>
        /// True until the first pass after start-up has run: a "Roblox - ..." title left by an earlier run that was killed is
        /// then put right (or back to "Roblox") even if nothing else wants Performance Mode's pass.
        /// </summary>
        private static volatile bool StartupCleanup = true;

        /// <summary>The setting, cached so the background pass never reads the settings file's dictionary while it is being changed.</summary>
        public static bool Enabled => enabled;

        /// <summary>Reads the setting again. Called at start-up and when it is switched in Settings.</summary>
        public static void LoadSetting()
        {
            enabled = AccountManager.General != null && AccountManager.General.Get<bool>(SettingKey);
            HideUsernames = AccountManager.General != null && AccountManager.General.Get<bool>("HideUsernames");
        }

        /// <summary>True while a pass is needed: some window still has a title set here (put back once the setting is off), or start-up cleanup is due.</summary>
        public static bool AnyApplied => !Applied.IsEmpty || StartupCleanup;

        /// <summary>Called after each full pass over the running instances.</summary>
        public static void PassDone() => StartupCleanup = false;

        /// <summary>The manager is closing: no more titles are set, so the ones restored on the way out stay restored.</summary>
        public static void Stop() => Stopping = true;

        /// <summary>"Roblox - Alias (Username)", or with usernames hidden "Roblox - Alias" (or a masked name).</summary>
        public static string TitleFor(Account Owner)
        {
            string Name;

            // Same as PerformanceActions.DisplayName, but from the cached setting: this runs on the background pass.
            if (HideUsernames) Name = !string.IsNullOrEmpty(Owner.Alias) ? Owner.Alias : (Owner.Username.Length > 2 ? Owner.Username.Substring(0, 2) : "") + "****";
            else if (!string.IsNullOrWhiteSpace(Owner.Alias) && Owner.Alias.Trim() != Owner.Username) Name = $"{Owner.Alias.Trim()} ({Owner.Username})";
            else Name = Owner.Username;

            Name = Name.Replace('\r', ' ').Replace('\n', ' ');

            if (Name.Length > 100) Name = Name.Substring(0, 100);

            return $"{RobloxTitle} - {Name}";
        }

        /// <summary>Brings the window's title in line with the setting. Owner is null when the window's account is not known.</summary>
        public static void Update(IntPtr Window, Account Owner)
        {
            if (Window == IntPtr.Zero || Stopping) return;

            string Current = GetTitle(Window);

            if (Current == null) return;

            Applied.TryGetValue(Window, out string Ours);

            bool Original = Current == RobloxTitle;
            bool StillOurs = (Ours != null && Current == Ours) || Current.StartsWith(OurPrefix, StringComparison.Ordinal);

            if (!Original && !StillOurs)
            {
                Applied.TryRemove(Window, out _); // Roblox set a title of its own: leave it
                return;
            }

            if (StillOurs && Ours == null) Applied[Window] = Current; // left by an earlier run: tracked, so it is retried until put right

            string Wanted = Enabled && Owner != null ? TitleFor(Owner) : RobloxTitle;

            if (Current == Wanted)
            {
                if (Original) Applied.TryRemove(Window, out _);
                return;
            }

            DateTime Now = DateTime.UtcNow;

            if (Failures.TryGetValue(Window, out var Failed) && Now < Failed.Next) return; // backing off; tried again later, never given up on

            if (SetTitle(Window, Wanted))
            {
                Failures.TryRemove(Window, out _);

                if (Wanted == RobloxTitle) Applied.TryRemove(Window, out _);
                else Applied[Window] = Wanted;
            }
            else
            {
                int Count = Failed.Count + 1;

                Failures[Window] = (Count, Now.AddSeconds(Math.Min(LongestRetrySeconds, FirstRetrySeconds << Math.Min(Count - 1, 5))));

                if (Count == 4) Program.Logger.Warn($"Roblox window {Window} keeps refusing a new title (still loading, not responding, or running as administrator); still trying now and then");
            }
        }

        /// <summary>The window has gone; forget what was set on it.</summary>
        public static void Forget(IntPtr Window)
        {
            if (Window == IntPtr.Zero) return;

            Applied.TryRemove(Window, out _);
            Failures.TryRemove(Window, out _);
        }

        /// <summary>True when the title is the one this class set on the window (the Watcher's "wrong title" check accepts it).</summary>
        public static bool IsOurs(IntPtr Window, string Title) =>
            Title != null && ((Window != IntPtr.Zero && Applied.TryGetValue(Window, out string Ours) && Ours == Title) || Title.StartsWith(OurPrefix, StringComparison.Ordinal));

        /// <summary>Puts "Roblox" back on a window this class renamed (the manager is closing).</summary>
        public static void Restore(IntPtr Window)
        {
            if (Window == IntPtr.Zero) return;

            string Current = GetTitle(Window);

            if (Current != null && IsOurs(Window, Current)) SetTitle(Window, RobloxTitle);

            Forget(Window);
        }

        /// <summary>
        /// The main window of the account's running Roblox (the newest, if it has several), or zero. Uses what Performance Mode
        /// already tracks, else reads the Roblox command lines for the account's launch id. Slow (WMI): call off the UI thread.
        /// </summary>
        public static IntPtr FindWindow(Account Owner, Func<IntPtr, bool> BelongsToAnother)
        {
            IntPtr Known = PerformanceManager.WindowOf(Owner.UserID);

            if (Known != IntPtr.Zero && IsWindow(Known)) return Known;

            if (string.IsNullOrEmpty(Owner.BrowserTrackerID)) return IntPtr.Zero;

            IntPtr Best = IntPtr.Zero;
            DateTime BestStart = DateTime.MinValue;

            try
            {
                foreach ((int Pid, string CommandLine) in RobloxClients.CommandLines())
                {
                    if (CommandLine == null || !RobloxBackground.IsGameClient(Pid, CommandLine) || RobloxBackground.TrackerOf(Pid, CommandLine) != Owner.BrowserTrackerID) continue;

                    try
                    {
                        using Process Found = Process.GetProcessById(Pid);

                        // Two accounts can share a launch id from before this session: skip a window already shown as the other one's.
                        if (Found.MainWindowHandle != IntPtr.Zero && Found.StartTime > BestStart && !BelongsToAnother(Found.MainWindowHandle))
                        {
                            Best = Found.MainWindowHandle;
                            BestStart = Found.StartTime;
                        }
                    }
                    catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // exited, or elevated
                }
            }
            catch (Exception x) { Program.Logger.Error($"Could not look for {Owner.Username}'s Roblox window: {x.Message}"); }

            return Best;
        }

        /// <summary>
        /// Every open Roblox game window whose account is known and not hidden (<see cref="UI.HiddenAccounts"/>), by the
        /// account's name. For the interface's thread, and quick enough for it: a command line Windows won't give (Roblox's
        /// helper process, or an elevated Roblox) is not asked for through WMI.
        /// </summary>
        public static List<(string Name, IntPtr Window)> AccountWindows()
        {
            List<(string Name, IntPtr Window)> Found = new List<(string, IntPtr)>();

            foreach (Process Each in RobloxClients.OpenShared(RobloxBackground.ProcessName))
            {
                int Pid = Each.Id;
                string CommandLine = Utilities.ReadCommandLine(Pid);

                if (!RobloxBackground.IsGameClient(Pid, CommandLine)) continue;

                // Performance Mode's match is the surer one: it tells apart accounts that share an old launch id
                Account Owner = PerformanceManager.AccountOf(Pid) ?? ClientMonitor.OwnerOf(RobloxBackground.TrackerOf(Pid, CommandLine));

                if (Owner == null || UI.HiddenAccounts.IsHidden(Owner)) continue; // the menu can be opened while the screen is shared

                try { if (Each.MainWindowHandle != IntPtr.Zero) Found.Add((AccountManager.DisplayName(Owner), Each.MainWindowHandle)); }
                catch (InvalidOperationException) { } // closed while it was looked at
            }

            Found.Sort((One, Other) => string.Compare(One.Name, Other.Name, StringComparison.CurrentCultureIgnoreCase));

            return Found;
        }

        /// <summary>Restores and focuses a Roblox window. Returns false if there is no such window.</summary>
        public static bool BringToFront(IntPtr Window)
        {
            if (Window == IntPtr.Zero || !IsWindow(Window)) return false;

            FrameThrottle.LetRun(Window, 2); // or the interface would wait for it

            if (IsIconic(Window)) ShowWindow(Window, SW_RESTORE);

            SetForegroundWindow(Window);

            return true;
        }

        private static string GetTitle(IntPtr Window)
        {
            if (!IsWindow(Window)) return null;

            // GetWindowText reads another process's top-level title without sending it a message, so a hung Roblox can't block this.
            StringBuilder Text = new StringBuilder(256);
            GetWindowText(Window, Text, Text.Capacity);

            return Text.ToString();
        }

        private static bool SetTitle(IntPtr Window, string Title)
        {
            FrameThrottle.LetRun(Window, 2);

            // WM_SETTEXT with a timeout, so a frozen Roblox can't stall Performance Mode's pass.
            IntPtr Sent = SendMessageTimeout(Window, WM_SETTEXT, IntPtr.Zero, Title, SMTO_ABORTIFHUNG | SMTO_BLOCK, 500, out IntPtr Result);

            return Sent != IntPtr.Zero && Result != IntPtr.Zero;
        }

        private const uint WM_SETTEXT = 0x000C;
        private const uint SMTO_BLOCK = 0x0001;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr Window, uint Message, IntPtr WParam, string LParam, uint Flags, uint Timeout, out IntPtr Result);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr Window, StringBuilder Text, int MaxCount);

        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr Window, int Command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr Window);
    }
}
