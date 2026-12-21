using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Hands the app's memory back to Windows while nobody is using it.
    ///
    /// The manager spends most of its life in the background next to Roblox clients that want the RAM more.
    /// Once none of its windows has been in the foreground for a little while, the working set is released;
    /// Windows pages back in whatever is touched afterwards, so the cost is a brief hitch on return.
    /// Turn it off with TrimMemoryWhenIdle=false under [General] in RAMSettings.ini.
    /// </summary>
    internal static class MemoryTrimmer
    {
        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr Process);

        private const int CheckIntervalMs = 5000;
        private static readonly TimeSpan IdleBeforeTrim = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RepeatWhileIdle = TimeSpan.FromMinutes(5); // background timers slowly page things back in

        private static DispatcherTimer Checker;
        private static DateTime LastActive = DateTime.UtcNow, LastTrim = DateTime.MinValue;
        private static bool TrimmedSinceActive;

        public static void Start()
        {
            if (Checker != null) return;

            Checker = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(CheckIntervalMs) };
            Checker.Tick += (s, e) => Check();
            Checker.Start();
        }

        public static void Stop()
        {
            Checker?.Stop();
            Checker = null;
        }

        private static void Check()
        {
            DateTime Now = DateTime.UtcNow;

            if (Application.Current != null && Application.Current.Windows.OfType<Window>().Any(Open => Open.IsActive)) // one of our windows is in the foreground
            {
                LastActive = Now;
                TrimmedSinceActive = false;

                return;
            }

            if (Now - LastActive < IdleBeforeTrim) return;
            if (TrimmedSinceActive && Now - LastTrim < RepeatWhileIdle) return;

            TrimmedSinceActive = true;
            LastTrim = Now;

            try
            {
                // A full collection that also closes up the gaps big objects (downloads, pictures, saves) leave behind: measured,
                // about 9 of the 25 MB the app's objects took up were such gaps, which an ordinary collection never gives back.
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);

                using Process Current = Process.GetCurrentProcess();

                EmptyWorkingSet(Current.Handle);
            }
            catch (Exception x) { Program.Logger.Error($"Failed to trim memory: {x.Message}"); }
        }
    }
}
