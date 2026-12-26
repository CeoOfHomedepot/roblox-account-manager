using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    // Hive:Screenshot(): an account's script asks for a picture of its own Roblox window. It cannot ask for another
    // account's, so this needs none of the switches for working together.
    public partial class ControlledAccount
    {
        private int TakingPicture;

        private void TakeScreenshot(Func<string, string> Value, HiveConnection Asker, Action<bool, string, Dictionary<string, object>> Reply)
        {
            string Format = (Value("Format") ?? "jpeg").Trim().ToLowerInvariant();

            if (Format == "jpg") Format = "jpeg";
            if (Format != "jpeg" && Format != "png") { Reply(false, "Format must be jpeg or png.", null); return; }

            int MaxSize = ReadWhole(Value("MaxSize"), WindowCapture.DefaultMaxSize, WindowCapture.MinSize, WindowCapture.LargestSize);
            int Quality = ReadWhole(Value("Quality"), WindowCapture.DefaultQuality, 1, 100);

            Account Owner = Listing;

            if (Owner == null) { Reply(false, $"{Username} is not in the account list.", null); return; }

            // One at a time per account, so a script in a tight loop cannot pile them up
            if (Interlocked.Exchange(ref TakingPicture, 1) == 1) { Reply(false, "A screenshot of this account is already being taken.", null); return; }

            // Its own thread: with many accounts asking at once, most of them wait for their turn
            OnOwnThread(() =>
            {
                string Error;
                Dictionary<string, object> Taken = null;

                try { Taken = PictureOf(Owner, MaxSize, Format, Quality, () => Asker?.IsClosed != true, out Error); }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: the screenshot of {Username} failed: {x}");
                    Error = "Account Control could not take the screenshot.";
                }

                Volatile.Write(ref TakingPicture, 0); // before answering: the script may ask for the next one straight away

                Reply(Taken != null, Error, Taken);
            });
        }

        // For work that mostly waits: it would keep a thread of the pool from everything else
        private static void OnOwnThread(Action Work) => new Task(Work, TaskCreationOptions.LongRunning).Start(TaskScheduler.Default);

        private static Dictionary<string, object> PictureOf(Account Owner, int MaxSize, string Format, int Quality, Func<bool> StillWanted, out string Error)
        {
            WindowCapture.Picture Taken = Capture(Owner, MaxSize, Format == "png", Quality, StillWanted, out Error);

            return Taken == null ? null : new Dictionary<string, object>
            {
                ["Data"] = Convert.ToBase64String(Taken.Data),
                ["MediaType"] = "image/" + Format,
                ["Width"] = Taken.Width,
                ["Height"] = Taken.Height,
            };
        }

        private static WindowCapture.Picture Capture(Account Owner, int MaxSize, bool Png, int Quality, Func<bool> StillWanted, out string Error)
        {
            // Accounts from an older version can share a launch id until their next launch. Then nobody can tell which window
            // is whose, and one account must never be given another's picture.
            if (!string.IsNullOrEmpty(Owner.TrackerId) && AccountManager.AccountsSnapshot().Any(Other => Other != Owner && Other.TrackerId == Owner.TrackerId))
            {
                Error = $"Cannot tell {Owner.Username}'s Roblox window from another account's. Launch it again from the account manager.";
                return null;
            }

            IntPtr Window = WindowToCapture(Owner);

            if (Window == IntPtr.Zero) { Error = $"Could not find {Owner.Username}'s Roblox window. It has to be launched from the account manager."; return null; }

            return WindowCapture.Take(Window, MaxSize, Png, Quality, StillWanted, out Error);
        }

        private static IntPtr WindowToCapture(Account Owner)
        {
#if DEBUG
            // Tests only: a file with "username window" per line stands in for looking through the running Roblox processes
            if (Environment.GetEnvironmentVariable("RAM_TEST_WINDOWS") is string Listed)
            {
                if (System.IO.File.Exists(Listed))
                    foreach (string Line in System.IO.File.ReadAllLines(Listed))
                        if (Line.Split(' ') is { Length: 2 } Parts && Parts[0] == Owner.Username) return new IntPtr(long.Parse(Parts[1], CultureInfo.InvariantCulture));

                return IntPtr.Zero;
            }
#endif
            return WindowNames.FindWindow(Owner, Window => PerformanceManager.IsWindowOfOtherAccount(Window, Owner.RobloxId));
        }

        private static int ReadWhole(string Text, int Usual, int Least, int Most) =>
            double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double Asked) && !double.IsNaN(Asked) ? (int)Math.Clamp(Asked, Least, Most) : Usual;
    }
}
