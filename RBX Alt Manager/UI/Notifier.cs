using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Windows notifications, shown by the icon next to the clock, for what happens while the user is not looking at the app.
    /// Never names an account on the Hidden tab, nor a real username while usernames are hidden, and holds no text of an error.
    ///
    /// Nothing runs here but one timer for a short while after a notification: those of the same kind that come in that time
    /// are counted, and shown as one when it ends. Off or without the icon, nothing is made or kept.
    /// </summary>
    internal static class Notifier
    {
        public const string SettingKey = "Notifications";

        private const int MostNames = 3; // a notification holds 255 characters
        private const int MostFailures = 5; // shown one by one before the rest are counted: Windows shows each for about 6 seconds

        private static TimeSpan Gap = TimeSpan.FromSeconds(30);

        private sealed class Spaced
        {
            public DispatcherTimer Timer;
            public string Title;      // the newest one that was held back
            public Func<string> Text;
            public int Held, Shown;
        }

        private static readonly Dictionary<string, Spaced> Recent = new Dictionary<string, Spaced>(); // by kind (empty for failures), only until its timer ends; interface thread only

        // Replaced by the tests, which have no icon
        internal static Func<bool> HasIcon = () => TrayIcon.IsShowing;
        internal static Func<bool> Looking = InFront;
        internal static Func<string, string, bool> Put = TrayIcon.Notify;

        public static bool On => !Program.Closed && AccountManager.General?.Get<bool>(SettingKey) == true && HasIcon();

        /// <summary>
        /// Shows a notification, unless they are off or the app is in front. Any thread. The text is made on the interface thread, where names can be
        /// asked for. Those of one kind are spaced out; without a kind (something failed) only when many come together.
        /// False when it is not going to be shown.
        /// </summary>
        public static bool Show(string Title, Func<string> Text, string Kind = null)
        {
            if (!On || Looking()) return false;

            // Background: a message box that is opened about the same thing comes first, and then this is not needed if it is in front
            Ui.Dispatcher?.BeginInvoke(DispatcherPriority.Background, () => ShowNow(Title, Text, Kind ?? string.Empty));

            return true;
        }

        private static void ShowNow(string Title, Func<string> Text, string Kind)
        {
            if (!On || Looking()) return;

            if (!Recent.TryGetValue(Kind, out Spaced Last))
            {
                Last = Recent[Kind] = new Spaced { Timer = new DispatcherTimer { Interval = Gap } };

                Last.Timer.Tick += (s, e) => ShowHeld(Kind, Last);
                Last.Timer.Start();
            }

            if (Last.Held == 0 && Last.Shown < (Kind.Length == 0 ? MostFailures : 1) && Put(Title, Text())) { Last.Shown++; return; }

            Last.Title = Title; // held back, or the taskbar did not take it (Explorer hangs or is starting again): it gets another try when the timer ends
            Last.Text = Text;
            Last.Held++;
        }

        private static void ShowHeld(string Kind, Spaced Last)
        {
            if (Last.Held == 0 || !On || Looking())
            {
                Last.Timer.Stop();
                Recent.Remove(Kind);
                return;
            }

            string Text = Last.Text() + (Last.Held > 1 ? $"\n+{Last.Held - 1} more {(Kind.Length == 0 ? "problems" : "like this")}" : string.Empty);

            if (!Put(Last.Title, Text)) return;

            Last.Held = 0;
            Last.Text = null;
            Last.Shown++;
        }

        /// <summary>The account as it may be named in a notification. Interface thread only.</summary>
        public static string NameOf(Account Owner) => Owner == null || HiddenAccounts.IsHidden(Owner) ? "An account" : AccountManager.DisplayName(Owner);

        /// <summary>"A, B, C and 4 more", without those on the Hidden tab: they are only counted. Interface thread only.</summary>
        public static string NamesOf(IReadOnlyCollection<Account> Accounts)
        {
            List<string> Names = Accounts.Where(Each => !HiddenAccounts.IsHidden(Each)).Take(MostNames).Select(AccountManager.DisplayName).ToList();
            int Others = Accounts.Count - Names.Count;

            return Names.Count == 0 ? (Others == 1 ? "1 account" : $"{Others} accounts") : string.Join(", ", Names) + (Others > 0 ? $" and {Others} more" : string.Empty);
        }

        /// <summary>One of the app's windows is the one in front. Not the tray icon's own, which is never visible and can stay in front after its menu was used.</summary>
        private static bool InFront()
        {
            IntPtr Front = GetForegroundWindow();

            return GetWindowThreadProcessId(Front, out int Pid) != 0 && Pid == Environment.ProcessId && IsWindowVisible(Front) && !IsIconic(Front);
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr Window, out int Pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
    }
}
