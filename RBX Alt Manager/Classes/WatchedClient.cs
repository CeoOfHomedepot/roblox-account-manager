using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// One Roblox client the Watcher looks after: reads the log it writes, and closes it when the user's rules say so. A mistake
    /// here closes somebody's game, so whatever is not certain leaves the client open.
    /// </summary>
    internal class WatchedClient
    {
        // The tests make this object without its constructor and without the values given here: what isn't set there has to work from zero.
        private readonly Process Client;
        private FileStream Log; // null until it is found
        private int Looks;      // how often it was looked for
        private volatile bool LogClosed;
        private volatile bool Killed;

        private readonly object Reading = new object(); // held while the log is read, and for everything below that a read changes
        private readonly LostGameDetector LostGame = new LostGameDetector();
        private DateTime? OutSince; // UTC, since when it has no game; null while it is in one. Later than now while it still has time to join its first
        private long LastRead;      // Environment.TickCount64 when a read last got to the end of the log

        // Where reading has got to
        private long NextLine;     // the byte the first line not looked at yet starts at
        private long LastEnd;      // how far the last read got
        private string HeldAfter;  // the line before an unfinished one at the end of the log
        private bool SkippingLine; // in the rest of a line too long to keep
        private bool ReadOnce;     // everything that was in the log when it was found has been looked at
        private bool CatchingUp;   // reading what was written while nobody looked: the Watcher was turned off, or the PC slept
        private DateTime OldUntil; // UTC, when such a read or the first one last ended: what it found has the time it was read, not when it happened

        /// <summary>How long ago the last read has to be for that, in ms. Longer than any read is held up by a busy PC.</summary>
        private const int LongAgo = 10_000;

        // The game that is open in the client, as Roblox's log tells it
        private ulong? Model;
        private bool Paused;

        /// <summary>
        /// Keeps the process id from being given to another program for as long as this object goes by it: .NET's Process only
        /// remembers the number and looks it up each time. Null in the tests, and invalid when Windows refuses it.
        /// </summary>
        private readonly SafeProcessHandle Hold;

        private readonly System.Timers.Timer Ticker;
        private int LetGoOf;       // 1 once this client is no longer watched
        private string LastTrouble;
        private int Told;          // lines about its games in the app's log

        private const int ReadSize = 64 * 1024;

        // The first read goes through all that was in the log, which can take a second or more. With many clients open at the
        // start they take turns: all at once would keep every core and the garbage collector busy.
        private const int FirstReadsAtOnce = 2;
        private static int FirstReads;

        /// <summary>How long a client that was just found may take to join a game.</summary>
        private static readonly TimeSpan TimeToJoin = TimeSpan.FromSeconds(90);

        /// <summary>Watches a client until it closes. The process is this object's from now on.</summary>
        public WatchedClient(Process Client)
        {
            int Pid = Client.Id;

            this.Client = Client;
            Hold = OpenProcess(Synchronize | QueryLimitedInformation, false, Pid);
            OutSince = DateTime.UtcNow + TimeToJoin;

            Program.Logger.Info($"Watching Roblox {Pid}");

            _ = Task.Run(FindLog);

            Ticker = new System.Timers.Timer(500);
            Ticker.Elapsed += (s, e) => Tick();
            Ticker.Start();
        }

        /// <summary>Logs what went wrong, but not the same thing again and again: this is asked twice a second and more.</summary>
        private void Trouble(string What, Exception x)
        {
            string Said = $"{What} {Name}: {x.Message}";

            if (Interlocked.Exchange(ref LastTrouble, Said) != Said) Program.Logger.Error(Said);
        }

        private string Name
        {
            get
            {
                try { return "Roblox " + Client.Id; }
                catch (InvalidOperationException) { return "a Roblox that closed"; }
            }
        }

        /// <summary>For the app's log, up to a point: a game can print the lines this is about without end, and would push everything else out of it.</summary>
        private void Tell(string What)
        {
            const int Most = 20;

            if (Told >= Most) return;

            Program.Logger.Info($"{Name}{What}{(++Told == Most ? " (the last one of these for this client)" : null)}");
        }

        private void Tick()
        {
            if (Volatile.Read(ref LetGoOf) != 0) return;

            try { CheckConnection(); }
            catch (Exception x) { Trouble("Could not check the connection of", x); }

            try { if (Program.Closed || Client.HasExited) LetGo(); }
            catch (Exception x) { Trouble("Could not see whether it is still open:", x); }
        }

        /// <summary>The client closed, or the app does. Ticks overlap while one waits for a long read, so only the first one gets to do it.</summary>
        private void LetGo()
        {
            if (Interlocked.Exchange(ref LetGoOf, 1) != 0) return;

            int Pid = Client.Id;

            Program.Logger.Info($"No longer watching Roblox {Pid}: {(Program.Closed ? "the app is closing" : "it closed")}");

            Ticker?.Dispose();

            lock (ClientWatcher.Sync) ClientWatcher.Watched.Remove(Pid);

            CloseLog();
            Client.Dispose();
            Hold?.Dispose();
        }

        // Only what Roblox gives any program. Process.SafeHandle asks for full access
        private const uint Synchronize = 0x00100000, QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint Access, bool InheritHandle, int ProcessId);

        private void CloseLog()
        {
            lock (Reading) // a read that is going on ends first, unless it is what closes the log
            {
                LogClosed = true;
                Log?.Dispose();
                Log = null;
            }
        }

        /// <summary>When a launch was handed to this client (UTC), if it is Roblox's background process and plays as an account; otherwise null.</summary>
        private DateTime? HandedOverAt()
        {
            try { return RobloxBackground.AdoptedAt(Client.Id)?.ToUniversalTime(); }
            catch (InvalidOperationException) { return null; } // the exit check has let go of it
        }

        /// <summary>Has the client closed when it has been without a game for longer than the user allows.</summary>
        private void CheckConnection()
        {
            // Without its log, whether it is in a game is not known
            if (Killed || Log == null || Client.HasExited) return;

            // Nor when the log was not read lately: the Watcher was turned off, or the PC slept
            System.Timers.Timer Reads = ClientWatcher.ReadTimer;
            long Read = Volatile.Read(ref LastRead);

            if (!Reads.Enabled || Read == 0 || Environment.TickCount64 - Read > Math.Max(2000, 4 * Reads.Interval)) return;

            int Pid = Client.Id;
            DateTime? HandedOver = HandedOverAt();

            if (!Monitor.TryEnter(Reading)) return; // being read right now: asked again in half a second

            bool JustLost;
            DateTime? Out, Lost; // the log says it has no game since then; its game went quiet then
            double Without;      // seconds; below zero while it still has time to join its first game

            try
            {
                DateTime Now = DateTime.UtcNow;

                // Roblox's background process was given a launch after it lost its last game: that one is over, and the new one gets its time to join
                if (HandedOver is DateTime Given && (OutSince ?? LostGame.LostSince) is DateTime Since
                    && (Since < Given || (Since <= OldUntil && Now < Given.Add(TimeToJoin))))
                {
                    LostGame.Reset();
                    OutSince = Given + TimeToJoin;
                }

                JustLost = LostGame.TakeLost(Now);
                Out = OutSince;
                Lost = LostGame.LostSince;
                Without = (Now - (Out ?? Lost ?? Now)).TotalSeconds;
            }
            finally { Monitor.Exit(Reading); }

            if ((Out ?? Lost) != null && Without < 60) FrameThrottle.LetRun(Pid); // loading at a few FPS takes so long that it looks like a lost connection

            if (JustLost) ClientAlerts.LostGame(Pid);

            if (!AccountManager.Watcher.Get<bool>("ExitIfNoConnection")) return;

            double Timeout = AccountManager.Watcher.Get<double>("NoConnectionTimeout");

            if (!(Timeout > 0)) return; // never saved

            // Without that line in the log a teleport looks just like a lost game, until the next server is joined
            double Allowed = Out == null ? Math.Max(Timeout, LostGameDetector.RejoinWithin.TotalSeconds) : Timeout;

            if (Without > Allowed) CloseIt($"Lost connection for more than {Timeout:0} second(s)", Lost != null);
        }

        /// <summary>Reads what Roblox has added to the log. The read timer asks every client in turn, so nothing may be thrown from here.</summary>
        internal void ReadNews()
        {
            if (LogClosed || Log == null) return;

            DateTime? HandedOver = Volatile.Read(ref LastRead) == 0 ? HandedOverAt() : null; // before the lock: others are told when it finds that one is over

            if (!Monitor.TryEnter(Reading)) return; // the last read is still going on: the next tick reads on

            bool First = !ReadOnce;

            try
            {
                if (First && Interlocked.Increment(ref FirstReads) > FirstReadsAtOnce) return; // the next tick asks again

                long Read = Volatile.Read(ref LastRead);

                // A background process has the lines of earlier games in its log when it is found with a launch that was just handed to it
                CatchingUp = Read == 0 ? HandedOver != null : Environment.TickCount64 - Read > Math.Max(LongAgo, 4 * ClientWatcher.ReadTimer.Interval);

                if (!LogClosed && Log != null && ReadLines(Log))
                {
                    Volatile.Write(ref LastRead, Environment.TickCount64);

                    if (First || CatchingUp) OldUntil = DateTime.UtcNow;
                }
            }
            catch (Exception x) { Trouble("Could not read the log of", x); }
            finally
            {
                if (First) Interlocked.Decrement(ref FirstReads);

                Monitor.Exit(Reading);
            }
        }

        /// <summary>
        /// Looks at every line since the last read, a piece of the log at a time. A last line without its line break is left for
        /// the next read, since Roblox may be in the middle of writing it; when nothing was added by then, that was all of it.
        /// False when the client was closed because of a line, or is gone or let go of before the end.
        /// </summary>
        private bool ReadLines(FileStream Log)
        {
            string Previous = HeldAfter ?? string.Empty; // a held line belongs to the read it came with
            byte[] Buffer = ArrayPool<byte>.Shared.Rent(ReadSize);
            int Held = 0; // bytes at the start of the buffer that are not a whole line yet

            HeldAfter = null;

            try
            {
                Log.Position = NextLine;

                int Got;

                while ((Got = Log.Read(Buffer, Held, ReadSize - Held)) > 0)
                {
                    if (Volatile.Read(ref LetGoOf) != 0 || Program.Closed) return false; // letting go waits for this read

                    int Start = 0, End = Held + Got, Break;

                    for (int From = Held; (Break = Array.IndexOf(Buffer, (byte)'\n', From, End - From)) >= 0; From = Start)
                    {
                        int First = Start;

                        Start = Break + 1;
                        NextLine += Start - First; // before it is looked at: a line that fails is not read again

                        if (SkippingLine) SkippingLine = false;
                        else if (ClosedBy(Text(Buffer, First, Break), ref Previous)) return false;
                    }

                    Held = End - Start;

                    if (Start == 0 && Held == ReadSize && !SkippingLine) // a game can print a line without end: its beginning says all there is to know
                    {
                        SkippingLine = true;

                        if (ClosedBy(Text(Buffer, 0, Held), ref Previous)) return false;
                    }

                    if (SkippingLine) { NextLine += Held; Held = 0; }
                    else if (Start > 0 && Held > 0) System.Buffer.BlockCopy(Buffer, Start, Buffer, 0, Held);
                }

                long Until = NextLine + Held;

                if (Held > 0 && Until == LastEnd)
                {
                    NextLine = Until;

                    if (ClosedBy(Text(Buffer, 0, Held), ref Previous)) return false;

                    Held = 0;
                }

                LastEnd = Until;

                if (Held > 0) HeldAfter = Previous;
                else if (Until > 0) ReadOnce = true;

                return true;
            }
            finally { ArrayPool<byte>.Shared.Return(Buffer); }
        }

        private static string Text(byte[] Buffer, int Start, int End)
        {
            if (End > Start && Buffer[End - 1] == '\r') End--;

            return Encoding.UTF8.GetString(Buffer, Start, End - Start);
        }

        /// <summary>Takes in one line of the log. True when the client was closed because of it, or is closed already. Under Reading.</summary>
        private bool ClosedBy(string Line, ref string Previous)
        {
            LostGame.Read(Line, DateTime.UtcNow);

            if (RobloxLines.IsJoin(Line)) { OutSince = null; return false; }
            if (RobloxLines.IsDisconnect(Line)) { OutSince = DateTime.UtcNow; return false; }

            if (Model == null && RobloxLines.StartedModel(Line) is ulong Started)
            {
                Model = Started;
                Paused = false;
                Tell($" opened a game (data model {Started:X})");

                return false;
            }

            if (Model != null && RobloxLines.PausedModel(Line) == Model) { Paused = true; return false; }

            string Before = Previous;

            Previous = Line;

            if (RobloxLines.IsHome(Line) && WentHome(Before)) return true;

            if (Paused && ClientWatcher.VerifyDataModel && RobloxLines.IsSurfaceStop(Line)) Model = null;

            return false;
        }

        /// <summary>
        /// The log says that Roblox went back to its home menu. A game can print that text as well, so with "Verify the closing
        /// signal" it only counts when Roblox paused or left the game right before it. The first line of a read has nothing
        /// before it to check, and counts as it is. An old one closes nothing: it can be in another game since. True when the client was closed for it.
        /// </summary>
        private bool WentHome(string Before)
        {
            Tell($": the log says it went to the home menu (game paused: {Paused})");

            if (ClientWatcher.VerifyDataModel && Before.Length > 0)
            {
                if (!Paused && (Model == null || RobloxLines.LeftModel(Before) != Model)) return false;

                Model = null;
            }

            if (CatchingUp || !AccountManager.Watcher.Get<bool>("ExitOnBeta")) return false;

            return CloseIt("Beta home menu detected");
        }

        /// <summary>
        /// Closes the client and tells the user. True when it is closed or being closed; false when it was left open.
        /// Any thread, also one that is reading the log.
        /// </summary>
        /// <param name="LostItsGame">It was in a game before, so the account may be launched again.</param>
        private bool CloseIt(string Reason, bool LostItsGame = false)
        {
            if (!ClientWatcher.IgnoreExistingProcesses && !ReadOnce) return false; // what a log held when it was found may be long past

            lock (Reading)
            {
                if (Killed) return true;

                Killed = true; // stays when closing it fails: it is tried once
            }

            int Pid = Client.Id;

            Program.Logger.Info($"Closing Roblox {Pid}: {Reason}");

            if (Client.HasExited) return true; // by itself, just now

            // Whose it is can only be told while it is open
            Action<bool> Tell = ClientAlerts.PrepareClosed(Pid, Reason);
            Account Rejoins = LostItsGame && AccountManager.Watcher.Get<bool>("RejoinAfterNoConnection") && AutoRejoin.AnyOn ? ClientAlerts.OwnerOf(Pid) : null;

            if (!RobloxBackground.CloseClient(Client))
            {
                // Roblox's background process: it runs on without a game, and the next launch may be handed to it
                lock (Reading)
                {
                    OutSince = null;
                    LostGame.Reset();
                    Killed = false;
                }

                return false;
            }

            CloseLog();

            bool Told = AutoRejoin.LostGame(Rejoins);

            Tell?.Invoke(!Told); // one Windows notification for both

            return true;
        }

        /// <summary>Finds the log this client writes and opens it. A new client takes a few seconds to make one, so it is looked for a number of times.</summary>
        private async Task FindLog()
        {
            const int Most = 31;

            try
            {
                // Kept, as they can't be asked any more once the exit check lets go of the process
                int Pid = Client.Id;
                DateTime Started = Client.StartTime;
                Dictionary<string, int> NotIts = new Dictionary<string, int>();

                while (!Gone() && Looks < Most)
                {
                    if (RobloxLogs.FindOpen(Pid, Started, NotIts) is string Found && OpenLog(Found))
                    {
                        Program.Logger.Info($"Found the log of {Pid}: {Path.GetFileName(Found)}");
                        return;
                    }

                    if (++Looks < Most) await Task.Delay(1500);
                }

                Program.Logger.Info($"Gave up looking for the log of {Pid}: {(Looks >= Most ? $"not found after {Most} tries" : "it is closed")}");
            }
            catch (InvalidOperationException) when (Gone()) { } // closed already, which the exit check logs
            catch (Exception x) { Trouble("Could not look for the log of", x); }
        }

        private bool OpenLog(string Found)
        {
            FileStream Stream;

            try { Stream = new FileStream(Found, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); } // Roblox goes on writing it, and may delete it
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return false; }

            lock (Reading)
            {
                // Closed in the meantime: nobody would ever close this stream again. There is nothing left to look for either way.
                if (LogClosed) Stream.Dispose();
                else Log = Stream;
            }

            return true;
        }

        private bool Gone()
        {
            try { return LogClosed || Program.Closed || Client.HasExited; }
            catch (InvalidOperationException) { return true; } // the exit check has let go of it
        }
    }
}
