using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    internal class RobloxProcess
    {
        private Process RbxProcess;
        private int LogFileRetries = 0;
        public FileInfo LogFile;
        private FileStream LogStream;
        private StreamReader LogReader; // reads on from where it stopped, a line at a time, so a long log never has to fit in memory at once
        private readonly object Reading = new object(); // the 250 ms read timer can fire again while a slow read is still going
        private bool Killed;
        private int Exited; // the exit tick can run twice when the 500 ms timer fires while the last one waits on a long read
        private long LastPosition = 0;
        private long LastRead; // Environment.TickCount64 of the last time the log was read to its end, 0 before that; under Reading
        private long CurrentDataModel;
        private bool IsDMPaused;
        private bool StreamDisposed;
        private bool IsConnected;
        private DateTime DisconnectedTime;
        private string LastLine;
        private readonly LostGameDetector LostGame = new LostGameDetector(); // under Reading; for the Discord alert and the no-connection check
        private System.Timers.Timer WaitForExitTimer;

        const string TimestampRegex = @"[\d+\-]+T[\d+:]+\.\w+Z,[\d.+]+,\w+,\d+[\s+]?";

        // Built in, not downloaded: the app used to replace these at every start with a list from the original author's GitHub
        // Built once and kept, instead of being looked up in Regex's small shared cache for every log line read.
        private static readonly Regex JoiningGame = new Regex($@"^{TimestampRegex}\[FLog::Output\] ! Joining game '[\w+\-]{{36}}' place \d+ at [\d+\.]+");
        private static readonly Regex SendingDisconnect = new Regex($@"^{TimestampRegex}\[FLog::Network\] Sending disconnect with reason: (\d+)");

        private static readonly Dictionary<string, Regex> Matches = new Dictionary<string, string>{
            { "DataModelInit", @"\[FLog::UGCGameController\] UGCGameController, initialized DataModel\((\w+)\)" },
            { "DataModelInit2", @"\[FLog::SurfaceController\] SurfaceController\[_:1\]::start dataModel\((\w+)\)" },
            { "DataModelStop", @"\[FLog::UGCGameController\] UGCGameController::leave \(blocking:\d+\) dataModel\((\w+)\)" },
            { "DataModelStop2", @"\[FLog::SurfaceController\] SurfaceController\[_:1\]::stop" },
            { "DataModelPause", @"\[FLog::SurfaceController\] SurfaceController\[_:1\]::pause dataModel\((\w+)\), view\(\w+\), destroyView:\d+\." },
            { "ReturnToApp1", @"\[FLog::SingleSurfaceApp\] returnToLuaApp: \.\.\. App not yet initialized, returning from game\." },
            { "ReturnToApp2", @"\[FLog::SingleSurfaceApp\] returnToLuaApp: \.\.\. App has been initialized, returning from game\." }
        }.ToDictionary(Pattern => Pattern.Key, Pattern => new Regex(Pattern.Value));

        private static readonly Regex LogFileLine = new Regex(@"\w+: File.+(\w+:.+\\logs\\)([\d+.]+_\w+_Player_[0-9A-Za-z]+_last\.log)");

        public RobloxProcess(Process process)
        {
            Program.Logger.Info($"New RobloxProcess created for {process.Id}");

            RbxProcess = process;

            RobloxWatcher.LogFileRead += ReadLogFile;

            Task.Run(WaitForLogPath).ContinueWith(task => { if (task.IsFaulted) Program.Logger.Error($"WaitForLogPath Error: {task.Exception}"); });

            DisconnectedTime = DateTime.Now.AddSeconds(90);

            WaitForExitTimer = new System.Timers.Timer(500);
            WaitForExitTimer.Elapsed += (s, e) =>
            {
                try
                {
                    // Inside the try: an error here used to stop the exit check below from ever running, so the client was neither closed nor let go.
                    CheckConnection();

                    if (!RbxProcess.HasExited && !Program.Closed)
                        return;

                    if (System.Threading.Interlocked.Exchange(ref Exited, 1) == 1) return;

                    Program.Logger.Info($"{RbxProcess.Id} has exited");

                    RobloxWatcher.LogFileRead -= ReadLogFile;

                    lock (RobloxWatcher.Sync)
                    {
                        RobloxWatcher.Instances.Remove(this);
                        RobloxWatcher.Seen.Remove(RbxProcess.Id);
                    }

                    WaitForExitTimer?.Dispose();

                    lock (Reading)
                    {
                        StreamDisposed = true;
                        LogStream?.Dispose();
                    }

                    RbxProcess.Dispose();
                }
                catch (Exception x) { Program.Logger.Error($"WaitForExit Error: {x}"); }
            };
            WaitForExitTimer.Start();
        }

        /// <summary>Tells Discord once when the client lost its game, and closes it when that lasts longer than "There is no connection to the server" allows.</summary>
        private void CheckConnection()
        {
            // Only once its log was found: without it, whether the client is connected is not known
            if (Killed || LogStream == null || RbxProcess.HasExited || !System.Threading.Monitor.TryEnter(Reading)) return; // busy reading: looked at again in half a second

            bool Tell;
            double Seconds;
            bool Lost, HadGame;

            try
            {
                // With the Watcher off, or before its log was read, what is known here is old: the client may be in a game by now
                if (!RobloxWatcher.ReadTimer.Enabled || LastRead == 0 || Environment.TickCount64 - LastRead > Math.Max(2000, 4 * RobloxWatcher.ReadTimer.Interval)) return;

                DateTime Now = DateTime.UtcNow;

                Tell = LostGame.TakeLost(Now);

                // Never joined a game (counted from 90 seconds after its start), or lost the one it was in. Leaving to
                // Roblox's home page is not a lost connection: "The beta home menu is detected" is for that.
                Lost = IsConnected;
                HadGame = LostGame.LostSince != null;
                Seconds = !IsConnected ? (DateTime.Now - DisconnectedTime).TotalSeconds : LostGame.LostSince is DateTime Since ? (Now - Since).TotalSeconds : 0;
            }
            finally { System.Threading.Monitor.Exit(Reading); }

            // Not in its first game yet, between two (a teleport) or losing one: loading at a few FPS could take so long that it looks like a lost connection
            if ((HadGame || !Lost) && Seconds < 60) FrameThrottle.LetRun(RbxProcess.Id);

            if (Tell) ClientAlerts.LostGame(RbxProcess.Id);

            if (AccountManager.Watcher.Get<bool>("ExitIfNoConnection") && AccountManager.Watcher.Get<double>("NoConnectionTimeout") is double Timeout && Timeout > 0 &&
                Seconds > (Lost ? Math.Max(Timeout, LostGameDetector.RejoinWithin.TotalSeconds) : Timeout)) // a teleport looks like a lost game until it has joined again
                KillProcess($"Lost connection for more than {Timeout:0} second(s)", HadGame);
        }

        private void ReadLogFile(object s, EventArgs e)
        {
            if (StreamDisposed || LogStream == null) return;
            if (!System.Threading.Monitor.TryEnter(Reading)) return; // the last read is still going; the next tick picks up the rest

            try
            {
                if (!StreamDisposed && LogStream.CanRead && LogStream.Length > LastPosition)
                {
                    LogReader ??= new StreamReader(LogStream, new UTF8Encoding(false), false, 4096, true);

                    string Line;

                    for (int i = 0; (Line = LogReader.ReadLine()) != null; i++)
                    {
                        LostGame.Read(Line, DateTime.UtcNow);

                        if (JoiningGame.IsMatch(Line))
                        {
                            IsConnected = true;

                            continue;
                        }

                        if (SendingDisconnect.IsMatch(Line))
                        {
                            IsConnected = false;
                            DisconnectedTime = DateTime.Now;

                            continue;
                        }

                        Match DMI = Matches["DataModelInit"].Match(Line);

                        if (!DMI.Success || DMI.Groups.Count != 2)
                            DMI = Matches["DataModelInit2"].Match(Line);

                        if (CurrentDataModel <= 0 && DMI.Success && DMI.Groups.Count == 2 && long.TryParse(DMI.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out CurrentDataModel))
                        {
                            IsDMPaused = false;

                            Program.Logger.Info($"CurrentDataModel set to {CurrentDataModel} ({DMI})");

                            continue;
                        }

                        long MatchedDataModel = -2;

                        Match PDM = Matches["DataModelPause"].Match(Line);

                        if (PDM.Success && PDM.Groups.Count == 2 && long.TryParse(PDM.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out MatchedDataModel) && MatchedDataModel == CurrentDataModel)
                        {
                            IsDMPaused = true;

                            continue;
                        }

                        Match RTA1 = Matches["ReturnToApp1"].Match(Line);
                        Match RTA2 = Matches["ReturnToApp2"].Match(Line);

                        if (RTA1.Success || RTA2.Success)
                        {
                            Program.Logger.Info($"RTA1: {RTA1}");
                            Program.Logger.Info($"RTA2: {RTA2}");
                            Program.Logger.Info($"Was Paused: {IsDMPaused}");
                            Program.Logger.Info($"Current Line: {i}");

                            if (RobloxWatcher.VerifyDataModel && !string.IsNullOrEmpty(LastLine))
                            {
                                Match DMS = Matches["DataModelStop"].Match(LastLine);

                                if (IsDMPaused || (DMS.Success && DMS.Groups.Count == 2 && long.TryParse(DMS.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out MatchedDataModel) && MatchedDataModel == CurrentDataModel))
                                {
                                    CurrentDataModel = -1;
                                    Program.Logger.Info($"CurrentDataModel set to {CurrentDataModel} ({DMS}) | Position: {LastPosition}");

                                    if (AccountManager.Watcher.Get<bool>("ExitOnBeta") && KillProcess("Beta home menu detected"))
                                        return;
                                }
                            }
                            else
                            {
                                if (AccountManager.Watcher.Get<bool>("ExitOnBeta") && KillProcess("Beta home menu detected"))
                                    return;
                            }
                        }

                        if (RobloxWatcher.VerifyDataModel && IsDMPaused && Matches["DataModelStop2"].IsMatch(Line))
                            CurrentDataModel = -1;

                        LastLine = Line;
                    }

                    LastPosition = LogStream.Position; // the reader has read to the end of what Roblox has written so far

                    // As before: each read started with no previous line (the old split left an empty one after the last line break),
                    // so the beta-menu check below only compares lines that arrived together. Keeps "Exit on beta" closing what it did.
                    LastLine = string.Empty;
                }

                LastRead = Environment.TickCount64;
            }
            catch (Exception x) { Program.Logger.Error($"An error occured while trying to read LogFile of {RbxProcess.Id}: {x}"); }
            finally { System.Threading.Monitor.Exit(Reading); }
        }

        private bool KillProcess(string Reason, bool LostItsGame = false)
        {
            if (!(RobloxWatcher.IgnoreExistingProcesses || (!RobloxWatcher.IgnoreExistingProcesses && LastPosition > 0))) return false;

            if (Killed) return true; // once is enough: the exit check lets go of everything when the process is gone
            Killed = true;

            Program.Logger.Info($"Attempting to kill process {RbxProcess.Id}, reason: {Reason}");

            Action<bool> Tell = ClientAlerts.PrepareClosed(RbxProcess.Id, Reason);
            Account Rejoins = LostItsGame && AccountManager.Watcher.Get<bool>("RejoinAfterNoConnection") && AutoRejoin.AnyOn ? ClientAlerts.OwnerOf(RbxProcess.Id) : null; // asked before it is gone

            // Roblox's background process is only sent back to the tray (see there), or left alone when it has no game open: not told then
            if (!RobloxBackground.CloseClient(RbxProcess))
            {
                lock (Reading) // it runs on and the next launch may be handed to it: keep watching, as a client without a game
                {
                    IsConnected = true;
                    LostGame.Reset();
                    Killed = false;
                }

                return false;
            }

            lock (Reading) // held already when called from a log read
            {
                StreamDisposed = true;
                LogStream?.Dispose();
            }

            bool Notified = AutoRejoin.LostGame(Rejoins); // one notification for both

            Tell?.Invoke(!Notified);

            return true;
        }

        private async Task WaitForLogPath()
        {
            if (LogFileRetries > 30) return;
            if (RbxProcess.HasExited) return;

            Program.Logger.Info($"Attempting to find LogFile for {RbxProcess.Id}, retries: {LogFileRetries}");

            LogFileRetries += 1;

            if (!RobloxWatcher.EnsureHandle()) return;

            FrameThrottle.LetRun(RbxProcess.Id, 7); // Handle can wait on a file that a paused Roblox was busy with

            ProcessStartInfo handle = new ProcessStartInfo(RobloxWatcher.HandlePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                Arguments = "-p " + RbxProcess.Id
            };

            Match LogMatch = Match.Empty;

            // Its output is read as it comes, a line at a time, and it stops at the log: Handle lists every file Roblox has open,
            // often hundreds of KB, which used to be read into one string after waiting the full 6 seconds for Handle to finish.
            using (Process HandleProc = Process.Start(handle))
            using (System.Threading.CancellationTokenSource Limit = new System.Threading.CancellationTokenSource(6000))
            using (Limit.Token.Register(() => { try { HandleProc.Kill(true); } catch { } })) // a read already waiting does not see the token; ending Handle closes its output
            {
                try
                {
                    string Line;

                    while ((Line = await HandleProc.StandardOutput.ReadLineAsync(Limit.Token)) != null)
                        if ((LogMatch = LogFileLine.Match(Line)).Success) break;
                }
                catch (OperationCanceledException) { }

                try { if (!HandleProc.HasExited) HandleProc.Kill(true); } catch { } // stopped reading early: it would wait to write the rest
            }

            if (LogMatch.Success && LogMatch.Groups.Count == 3)
            {
                string ParentDirectory = LogMatch.Groups[1].Value;

                Program.Logger.Info($"Parent Directory: {ParentDirectory}");

                if (ParentDirectory.Contains("?")) // fix for handle returning file paths with question marks (caused by russian/etc usernames), attempts to find the logs folder manually
                {
                    string OldParentDirectory = ParentDirectory;

                    ParentDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");

                    if (!Directory.Exists(ParentDirectory))
                        throw new DirectoryNotFoundException($"Couldn't find Roblox's logs folder [{OldParentDirectory}]");
                }

                LogFile = new FileInfo(Path.Combine(ParentDirectory, LogMatch.Groups[2].Value));
                LogStream = File.Open(LogFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                Program.Logger.Info($"Found LogFile Path: {LogFile}");
            }
            else
            {
                await Task.Delay(1500);

                await Task.Run(WaitForLogPath);
            }
        }
    }
}