using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>The Roblox Watcher: looks for open clients every few seconds and has each one's log followed. WatcherControl runs it.</summary>
    internal static class ClientWatcher
    {
        // Set from the Watcher's settings (WatcherControl, SettingsPage)
        public static bool VerifyDataModel = true, IgnoreExistingProcesses = true, CloseIfMemoryLow, CloseIfWindowTitle, RememberWindowPositions;
        public static int LeastMemoryMB = 200;
        public static string RightTitle = "Roblox";

        /// <summary>The clients that are looked after, by process id. Only under <see cref="Sync"/>: the scan adds on the interface thread, clients take themselves out on others.</summary>
        public static readonly Dictionary<int, WatchedClient> Watched = new Dictionary<int, WatchedClient>();
        public static readonly object Sync = new object();

        private static readonly HashSet<int> Refused = new HashSet<int>(); // process ids Windows would not tell about, so that is logged once. Interface thread

        /// <summary>Has every watched client read its log. WatcherControl starts it and sets how often.</summary>
        public static System.Timers.Timer ReadTimer { get; } = MakeReadTimer();

        private static System.Timers.Timer MakeReadTimer()
        {
            System.Timers.Timer Made = new System.Timers.Timer(250);

            Made.Elapsed += (s, e) => ReadLogs();

            return Made;
        }

        private static void ReadLogs()
        {
            WatchedClient[] Now;

            lock (Sync) Now = Watched.Values.ToArray(); // not held while they read: a client that closes takes itself out under it

            foreach (WatchedClient Each in Now) Each.ReadNews();
        }

        /// <summary>A client younger than this may still be starting: it has little memory, and no title or place of its own yet.</summary>
        private static readonly TimeSpan StartingFor = TimeSpan.FromSeconds(30);

        /// <summary>One look at every open Roblox: closes those that break the memory or title rule, remembers window positions and starts watching new ones. Interface thread.</summary>
        public static void LookAtAll()
        {
            IntPtr Front = Win32.WindowInFront();
            HashSet<int> Open = new HashSet<int>();

            string Expected = RightTitle?.Trim() ?? string.Empty;

            if (LastTitle != Expected) { TitleCountsFrom = LastTitle == null ? 0 : Environment.TickCount64 + 30_000; LastTitle = Expected; }

            foreach (Process Client in RobloxClients.Shared()) // not OpenShared: a watched one is kept
            {
                bool Kept = false;

                Open.Add(Client.Id);

                try { Kept = Look(Client, Front); }
                catch (Exception x) { Program.Logger.Error($"The Watcher could not look at a Roblox, which may just have closed: {x.Message}"); }
                finally { if (!Kept) Client.Dispose(); }
            }

            foreach (int Gone in AskedSlowly.Keys.Where(Each => !Open.Contains(Each)).ToList()) AskedSlowly.Remove(Gone); // the id can be another process's next
            Refused.IntersectWith(Open);

            if (!Asking && AskedSlowly.Values.Any(Each => Each.Line == null && Each.Times < 3)) AskSlowly();
        }

        // The title is taken over with every key pressed in Settings: half of one must not close anybody's game, so a changed one
        // counts after half a minute
        private static string LastTitle;
        private static long TitleCountsFrom; // Environment.TickCount64

        // Command lines Windows would not give, by process id, and how often WMI was asked. Interface thread
        private static readonly Dictionary<int, (string Line, int Times)> AskedSlowly = new Dictionary<int, (string Line, int Times)>();
        private static bool Asking;

        private static async void AskSlowly()
        {
            Asking = true;

            try
            {
                Dictionary<int, string> Lines = await Task.Run(() =>
                {
                    try { return RobloxClients.CommandLinesByWmi(); }
                    catch (Exception x) { Program.Logger.Error($"The Watcher could not ask for command lines: {x.Message}"); return new Dictionary<int, string>(); }
                });

                foreach (int Pid in AskedSlowly.Keys.ToList())
                    if (AskedSlowly[Pid] is (null, int Times)) AskedSlowly[Pid] = (Lines.GetValueOrDefault(Pid), Times + 1);
            }
            finally { Asking = false; }
        }

        /// <summary>
        /// Its command line, or null. Windows doesn't give that of Roblox's helper process, and WMI, which does, takes a third of a
        /// second or more. So it is asked in the background, for all of them at once and three times at most, and the next look has the answer.
        /// </summary>
        private static string CommandLineOf(int Pid)
        {
            if (ProcessReader.ReadCommandLine(Pid) is string Quick) return Quick;

            if (AskedSlowly.TryGetValue(Pid, out (string Line, int Times) Known)) return Known.Line;

            AskedSlowly[Pid] = (null, 0);

            return null;
        }

        /// <summary>True when a WatchedClient has taken the process over.</summary>
        private static bool Look(Process Client, IntPtr Front)
        {
            IntPtr Window = Client.MainWindowHandle;

            int Pid = Client.Id;

            if (InFront(Window, Pid, Front)) return false; // the user is in it, in whichever of its windows. With the PC locked nothing is in front

            string CommandLine = CommandLineOf(Pid);

            // Roblox runs a helper process next to the game, and closing that one gets the player kicked (error 268)
            if (!RobloxBackground.IsGameClient(Pid, CommandLine)) return false;

            if ((CloseIfMemoryLow || CloseIfWindowTitle) && PlayingFor(Client, Pid) > StartingFor
                && BrokenRule(Client, Pid, Window) is string Reason && !InFront(Window, Pid, Win32.WindowInFront()) && Close(Client, Pid, Reason)) return false;

            if (RememberWindowPositions && DateTime.Now - Client.StartTime > StartingFor)
                try
                {
                    string Tracker = RobloxBackground.TrackerOf(Pid, CommandLine);
                    Account Owner = string.IsNullOrEmpty(Tracker) ? null : AccountManager.AccountsSnapshot().FirstOrDefault(Each => Each.TrackerId == Tracker);

                    if (Owner != null) RememberPosition(Owner, Window);
                }
                catch (Exception) { } // only the window's place, and it is looked at again in a few seconds

            return StartWatching(Client, Pid);
        }

        private static bool InFront(IntPtr Window, int Pid, IntPtr Front) => Front != IntPtr.Zero && (Window == Front || Win32.IsOf(Front, Pid));

        /// <summary>How long it has had its game. A background process can have been running for hours before a launch was handed to it.</summary>
        private static TimeSpan PlayingFor(Process Client, int Pid) => DateTime.Now - (RobloxBackground.AdoptedAt(Pid) ?? Client.StartTime);

        /// <summary>Why the user's rules say this client has to be closed, or null.</summary>
        private static string BrokenRule(Process Client, int Pid, IntPtr Window)
        {
            if (CloseIfMemoryLow && TooLittleMemory(Client, Pid) is string Low) return Low;

            if (!CloseIfWindowTitle || Environment.TickCount64 < TitleCountsFrom) return null;

            string Title = Client.MainWindowTitle;

            if (!IsWrongTitle(Window, Title)) return null;

            Program.Logger.Info($"Roblox {Pid} has the window title \"{Title}\" instead of \"{RightTitle}\"");

            return "Window title isn't the expected one"; // the user is told this, so without the title: it can hold a username
        }

        /// <summary>Not without a window, as it may still be opening, nor while no title is set to compare with. A blank around either can't be seen, so it doesn't count.</summary>
        private static bool IsWrongTitle(IntPtr Window, string Title) =>
            Window != IntPtr.Zero && RightTitle?.Trim() is { Length: > 0 } Expected && (Title ?? string.Empty).Trim() != Expected && !WindowNames.IsOurs(Window, Title);

        private static string TooLittleMemory(Process Client, int Pid)
        {
            // Performance Mode empties the memory of a limited client on purpose: only the most it had lately says anything
            if (PerformanceManager.LimitedPeakMB(Pid, out bool CanTell) is long Peak)
                return CanTell && Peak < LeastMemoryMB ? $"Low Memory ({Peak} MB at most in the last minute, under Performance Mode < {LeastMemoryMB})" : null;

            if (!CanTell) return null;

            // WorkingSet64 has Windows list every process on the PC, so it is only the way out
            long Used = (ProcessReader.ReadMemory(Pid, out long WorkingSet, out _) ? WorkingSet : Client.WorkingSet64) / 1024 / 1024;

            return Used < LeastMemoryMB ? $"Low Memory ({Used} < {LeastMemoryMB})" : null;
        }

        /// <summary>False when it is still running: closing failed, or it is Roblox's background process and only its game was closed.</summary>
        private static bool Close(Process Client, int Pid, string Reason)
        {
            Program.Logger.Info($"Closing Roblox {Pid}: {Reason}");

            try
            {
                Action<bool> Tell = ClientAlerts.PrepareClosed(Pid, Reason); // whose it is can only be told while it is open

                if (!RobloxBackground.CloseClient(Client)) return false;

                Tell?.Invoke(true);

                return true;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not close Roblox {Pid}: {x.Message}");

                return false;
            }
        }

        private static bool StartWatching(Process Client, int Pid)
        {
            lock (Sync) if (Watched.ContainsKey(Pid)) return false;

            try { if (Client.HasExited) return false; }
            catch (Exception x) when (x is Win32Exception || x is InvalidOperationException || x is NotSupportedException)
            {
                if (Refused.Add(Pid)) Program.Logger.Info($"Not watching Roblox {Pid}, which does no harm: Windows won't tell about it, probably because it runs as administrator ({x.Message})");

                return false;
            }

            lock (Sync) // made under it as well, so a client that closes at once can't take itself out before it is in
                Watched[Pid] = new WatchedClient(Client);

            return true;
        }

        /// <summary>
        /// Saves where the account's Roblox window is, for "Save window positions". Minimized windows (Performance Mode
        /// minimizes background clients; Windows parks them at -32000) and windows on no screen are skipped, so a client
        /// is never put back off-screen. The accounts file is only written when the position actually changed.
        /// </summary>
        private static void RememberPosition(Account Owner, IntPtr Window)
        {
            if (Window == IntPtr.Zero || Win32.IsMinimized(Window) || !Win32.PlaceOf(Window, out Win32.Area Place)) return;
            if (Place.Width <= 0 || Place.Height <= 0 || ScreenAt(ref Place, OnNone) == IntPtr.Zero) return;

            bool Changed = false;

            void Keep(string Name, int Value)
            {
                string Text = Value.ToString();

                if (Owner.GetField(Name) == Text) return;

                Owner.ChangeField(Name, Text);
                Changed = true;
            }

            Keep("Window_Position_X", Place.Left);
            Keep("Window_Position_Y", Place.Top);
            Keep("Window_Width", Place.Width);
            Keep("Window_Height", Place.Height);

            if (Changed) AccountManager.RequestSave();
        }

        private const uint OnNone = 0; // zero for a place that is on no screen

        [DllImport("user32.dll", EntryPoint = "MonitorFromRect")] private static extern IntPtr ScreenAt(ref Win32.Area Place, uint Otherwise);
    }
}