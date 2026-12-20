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
                byte[] Expected = Properties.Resources.handle;

                HandleHash ??= LocalFiles.Sha256Of(Expected);

                if (File.Exists(HandlePath) && LocalFiles.Sha256Of(HandlePath) == HandleHash) return true;

                if (File.Exists(HandlePath)) Program.Logger.Warn($"{HandlePath} was not the Handle built into the app; writing it again");

                File.WriteAllBytes(HandlePath, Expected);

                return LocalFiles.Sha256Of(HandlePath) == HandleHash;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not write {HandlePath}: {x.Message}");

                return false;
            }
        }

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

            foreach (var process in Process.GetProcessesByName("RobloxPlayerBeta"))
            {
                if (process.MainWindowHandle == Focused) continue; // Entirely ignore focused windows

                void Kill(string Reason) { Program.Logger.Info($"Attempting to kill process {process.Id}, reason: {Reason}"); try { RobloxBackground.CloseClient(process); } catch { } }

                string CommandLine = process.GetCommandLine();

                // This ignores the second roblox process which would cause 268 (Unexpected client behavior) kicks if it were closed,
                // and anything that was not launched with a login ticket and a place to join.
                // Roblox's idle background process is not a client either; one a launch was handed to is.
                if (!RobloxBackground.IsGameClient(process.Id, CommandLine)) continue;

                try
                {
                    if ((DateTime.Now - (RobloxBackground.AdoptedAt(process.Id) ?? process.StartTime)).TotalSeconds > 30) // Roblox shouldn't take that long to startup, right? Surely nobody will be using a potato with these settings. (A background process started long before its game.)
                    {
                        if (CloseIfMemoryLow && process.WorkingSet64 / 1024 / 1024 < MemoryLowValue)
                            Kill($"Low Memory ({process.WorkingSet64 / 1024 / 1024} < {MemoryLowValue})");

                        if (CloseIfWindowTitle && process.MainWindowTitle != ExpectedWindowTitle && !WindowNames.IsOurs(process.MainWindowHandle, process.MainWindowTitle)) // a title the manager set itself is not "wrong"
                            Kill($"Window Title isn't {ExpectedWindowTitle}, got {process.MainWindowTitle}");
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Error with checking for Memory & Window Title: {x.Message}\n{x.StackTrace}"); }

                if (RememberWindowPositions && (DateTime.Now - process.StartTime).TotalSeconds > 30)
                {
                    string TrackerID = RobloxBackground.TrackerOf(process.Id, CommandLine) ?? string.Empty;

                    if (TrackerID.Length > 0 && AccountManager.AccountsList.FirstOrDefault(Account => Account.BrowserTrackerID == TrackerID) is Account account)
                        try
                        {
                            GetWindowRect(process.MainWindowHandle, out RECT rect);

                            account.SetField("Window_Position_X", $"{rect.Left:0}");
                            account.SetField("Window_Position_Y", $"{rect.Top:0}");
                            account.SetField("Window_Width", $"{rect.Right - rect.Left:0}");
                            account.SetField("Window_Height", $"{rect.Bottom - rect.Top:0}");
                        }
                        catch { }
                }

                if (Seen.Contains(process.Id)) continue;

                try
                {
                    if (process.HasExited) continue; // Will throw an exception if we have no access, wrapped in a try-catch to ignore Roblox's second process which is ran with elevated permissions

                    Instances.Add(new RobloxProcess(process));
                    Seen.Add(process.Id);
                }
                catch (Exception x) { Program.Logger.Error($"Access to Process {process.Id} denied! This may be due to roblox being ran as admin or roblox's second process(This message can be ignored): {x.Message}"); }
            }
        }

        public static bool IsHandleEulaAccepted()
        {
            RegistryKey AcceptedHEULA = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Sysinternals\Handle");
            object EulaObject = AcceptedHEULA?.GetValue("EulaAccepted");

            return AcceptedHEULA != null && EulaObject != null && int.TryParse(EulaObject.ToString(), out int EULA) && EULA == 1;
        }
    }
}