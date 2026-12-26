using RBX_Alt_Manager;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

/// <summary>What the Watcher makes of a client's log: Roblox's home menu, what a game can fake of it, and lines that are not whole yet.</summary>
internal static partial class Runner
{
    private const string LineStart = "2026-01-01T00:00:00.000Z,1.000000,9e08,6 ";
    private const string Joined = LineStart + "[FLog::Output] ! Joining game '12345678-1234-1234-1234-123456789012' place 1 at 1.1.1.1", Cut = LineStart + "[FLog::Network] Sending disconnect with reason: 277", Other = LineStart + "[FLog::Network] x";
    private const string Home = LineStart + "[FLog::SingleSurfaceApp] returnToLuaApp: ... App has been initialized, returning from game.", HomeToo = LineStart + "[FLog::SingleSurfaceApp] returnToLuaApp: ... App not yet initialized, returning from game.";
    private const string Printed = LineStart + "[FLog::Output] [FLog::SingleSurfaceApp] returnToLuaApp: ... App has been initialized, returning from game.";
    private const string Stopped = LineStart + "[FLog::SurfaceController] SurfaceController[_:1]::stop";

    private static string Model(string Id) => LineStart + $"[FLog::UGCGameController] UGCGameController, initialized DataModel({Id})";
    private static string ModelToo(string Id) => LineStart + $"[FLog::SurfaceController] SurfaceController[_:1]::start dataModel({Id})";
    private static string Pausing(string Id) => LineStart + $"[FLog::SurfaceController] SurfaceController[_:1]::pause dataModel({Id}), view(0000A1), destroyView:0.";
    private static string Leaving(string Id) => LineStart + $"[FLog::UGCGameController] UGCGameController::leave (blocking:1) dataModel({Id})";

    /// <summary>The real reading code on a stand-in process and a log written here, made without the constructor (it would look for a real log).</summary>
    private sealed class Followed : IDisposable
    {
        private static readonly Type Class = T("WatchedClient");
        private static int Made;

        private readonly Process Stand = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });
        private readonly string Log = $"followed-{++Made}.log";
        private readonly object Client = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Class);

        public Followed()
        {
            File.WriteAllText(Log, "");
            Set("Client", Process.GetProcessById(Stand.Id));
            Set("Reading", new object());
            Set("LostGame", Activator.CreateInstance(T("LostGameDetector"), true));
            Set("OutSince", DateTime.UtcNow.AddSeconds(90));
            Set("Log", new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        }

        public void Set(string Name, object Value) => Class.GetField(Name, Any).SetValue(Client, Value);
        public object Get(string Name) => Class.GetField(Name, Any).GetValue(Client);
        public void Call(string Name, params object[] Args) => Class.GetMethod(Name, Any).Invoke(Client, Args);

        public void Write(string Text) { using FileStream To = new FileStream(Log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite); To.Write(Encoding.UTF8.GetBytes(Text)); }
        public void Read() => Call("ReadNews");

        /// <summary>Writes whole lines and has them read in one go.</summary>
        public Followed Read(params string[] Lines) { Write(string.Concat(Lines.Select(Line => Line + "\r\n"))); Read(); return this; }

        public bool Connected => Get("OutSince") == null;
        public bool Closed => (bool)Get("Killed") && (bool)Get("LogClosed") && Stand.WaitForExit(3000);
        public bool Open => !(bool)Get("Killed") && !(bool)Get("LogClosed") && !Stand.HasExited;

        public void Dispose()
        {
            (Get("Log") as FileStream)?.Dispose();
            if (!Stand.HasExited) Stand.Kill(true);
            Stand.WaitForExit();
            Stand.Dispose();
        }
    }

    private static void WatcherLog()
    {
        Type Settings = T("ClientWatcher");
        void Option(string Name, bool On) => Settings.GetField(Name, Any).SetValue(null, On);

        AccountManager.Watcher.Set("ExitIfNoConnection", "false");
        AccountManager.Watcher.Set("ExitOnBeta", "true");

        // One read of these lines
        void Is(string What, bool Closes, params string[] Lines)
        {
            using Followed Client = new Followed();
            Client.Read(Lines);
            Check($"home menu: {What}", Closes ? Client.Closed : Client.Open);
        }

        Is("a game prints it: stays", false, Joined, Model("A1"), Other, Home);
        Is("a game prints it behind its own tag: stays", false, Joined, Model("A1"), Other, Printed);
        Is("no game was ever open: stays", false, Other, Home);
        Is("paused, then home: closed", true, Model("A1"), Pausing("A1"), Other, Home);
        Is("the other wording: closed", true, ModelToo("00000000000000a1"), Pausing("A1"), Other, HomeToo);
        Is("another game paused: stays", false, Model("A1"), Pausing("B2"), Other, Home);
        Is("left, then home: closed", true, Model("A1"), Leaving("A1"), Home);
        Is("another game left: stays", false, Model("A1"), Leaving("B2"), Home);
        Is("left, but not right before: stays", false, Model("A1"), Leaving("A1"), Other, Home);
        Is("left without a known game: stays", false, Leaving("A1"), Home);
        Is("an id that is too long is none: stays", false, Model("11112222333344445"), Leaving("11112222333344445"), Home);
        Is("a second game while one is known does not count: stays", false, Model("A1"), Model("B2"), Leaving("B2"), Home);
        Is("nor does it end a pause: closed", true, Model("A1"), Pausing("A1"), Model("B2"), Other, Home);
        Is("paused, stopped, then a new game: stays", false, Model("A1"), Pausing("A1"), Stopped, Model("B2"), Other, Home);
        Is("stopped without a pause forgets nothing: closed", true, Model("A1"), Stopped, Leaving("A1"), Home);
        Is("lines about joining are not \"the line before\": closed", true, Model("A1"), Leaving("A1"), Joined, Cut, Home);
        Is("the first line of a read counts unchecked: closed", true, Home);
        Is("so does one after an empty line: closed", true, Model("A1"), Other, "", Home);

        using (Followed Client = new Followed())
            Check("home menu: also in a later read: closed", Client.Read(Joined, Model("A1"), Other).Open && Client.Read(Home).Closed);

        Option("VerifyDataModel", false);
        Is("not verified, a game prints it: closed", true, Model("A1"), Other, Home);
        Is("not verified, behind a game's own tag: closed", true, Model("A1"), Other, Printed);
        Option("VerifyDataModel", true);

        AccountManager.Watcher.Set("ExitOnBeta", "false");
        Is("turned off: stays", false, Model("A1"), Leaving("A1"), Home);
        using (Followed Client = new Followed())
        {
            Client.Read(Joined, Model("A1"), Leaving("A1"), Home);
            Check("home menu: it does not count as disconnected", Client.Connected);
            AccountManager.Watcher.Set("ExitOnBeta", "true");
            Check("home menu: forgotten with it, so the next game is known", Client.Read(Model("B2"), Leaving("B2"), Home).Closed);
        }

        // "Ignore clients that were already open": on closes for old lines too, off never for what the first read finds
        Option("IgnoreExistingProcesses", false);
        using (Followed Client = new Followed())
            Check("old lines: off closes nothing for the first read, then does", Client.Read(Model("A1"), Pausing("A1"), Other, Home).Open && Client.Read(Model("A2"), Pausing("A2"), Other, Home).Closed);
        using (Followed Client = new Followed())
        {
            Client.Write(Other + "\r\n" + Home); // no line break yet: judged by the second read, but it was there for the first
            Client.Read(); Client.Read();
            Check("old lines: nor for one that was not whole", Client.Open && Client.Read(Home).Closed);
        }
        Option("IgnoreExistingProcesses", true);
        Is("old lines: on closes for them", true, Model("A1"), Pausing("A1"), Other, Home);

        // Connected or not, which only Roblox's own lines say
        using (Followed Client = new Followed())
        {
            Check("not connected at first", !Client.Read(Other).Connected);
            Check("a game can't print that it joined", !Client.Read(LineStart + "[FLog::Output] x " + Joined, "x" + Joined, LineStart + "[FLog::Output] ! Joining game '1' place 1 at 1.1.1.1").Connected);
            Check("joined", Client.Read(Joined).Connected);
            Check("nor that it was cut off", Client.Read(LineStart + "[FLog::Output] " + Cut).Connected);
            Check("cut off", !Client.Read(Cut).Connected && DateTime.UtcNow - (DateTime)Client.Get("OutSince") < TimeSpan.FromSeconds(5));
            Check("joined, a server behind a name with + and _", Client.Read(Joined.Replace("12345678-1234-1234", "1234_678+1234-1234").Replace("6 [", "6[")).Connected);
        }

        // Roblox is in the middle of writing a line
        using (Followed Client = new Followed())
        {
            Client.Read(Other);
            Client.Write(Joined.Substring(0, 60)); Client.Read();
            bool Early = Client.Connected;
            Client.Write(Joined.Substring(60) + "\r"); Client.Read();
            Early |= Client.Connected;
            Client.Write("\n" + Other + "\r\n"); Client.Read();
            Check("a line that comes in pieces is taken whole", !Early && Client.Connected);

            Client.Write(Cut); Client.Read();
            Check("one without its line break waits", Client.Connected);
            Client.Read();
            Check("and counts when nothing more comes", !Client.Connected);
            Client.Read(); Client.Write("\r\n" + Joined + "\r\n"); Client.Read();
            Check("what follows it is read on", Client.Connected);
        }
        using (Followed Client = new Followed())
        {
            Client.Write(Model("A1") + "\r\n" + Other + "\r\n" + Home.Substring(0, 70)); Client.Read();
            Client.Write(Home.Substring(70) + "\r\n"); Client.Read();
            Check("a printed home line in two reads is still checked against the line before it", Client.Open);
        }
        using (Followed Client = new Followed())
        {
            Client.Write(Model("A1") + "\r\n" + Leaving("A1") + "\r\n" + Home); Client.Read();
            bool Waits = Client.Open;
            Client.Read();
            Check("a real one is still seen", Waits && Client.Closed);
        }

        // Large logs, read a piece at a time
        using (Followed Client = new Followed())
        {
            StringBuilder Many = new StringBuilder();
            for (int i = 0; i < 30000; i++) Many.Append(Other).Append(' ', i % 97).Append("é€😀").Append(i % 3 == 0 ? "\n" : "\r\n");
            Client.Write(Many + new string('x', 200_000) + Cut + "\r\n" + Joined + "\r\n");
            long Before = GC.GetTotalAllocatedBytes(true);
            Client.Read();
            Check("a large log, with a line that is far too long", Client.Connected && (long)Client.Get("LastRead") != 0 && GC.GetTotalAllocatedBytes(true) - Before < 40_000_000);
            Client.Write(new string('y', 150_000)); Client.Read(); Client.Read(); Client.Write("y\r\n" + Cut + "\r\n"); Client.Read();
            Check("one that has no end yet", !Client.Connected);
        }

        // The Watcher was off for a while: what happened meanwhile closes nothing, what happens now does
        foreach (bool Ignore in new[] { true, false })
        {
            Option("IgnoreExistingProcesses", Ignore);
            using Followed Client = new Followed();
            Client.Read(Joined, Model("A1"), Other);
            Client.Set("LastRead", Environment.TickCount64 - 600_000);
            Client.Read(Pausing("A1"), Other, Home, Stopped, Model("B2"), Joined);
            Check("home menu: an old line is not what the client does now", Client.Open && Client.Connected);
            Check("home menu: a new one after it is: closed", Client.Read(Pausing("B2"), Other, Home).Closed);
        }
        Option("IgnoreExistingProcesses", true);

        // Printed again and again, they must not push everything else out of the app's log
        using (Followed Client = new Followed())
        {
            Client.Read(Joined, Model("A1"), Other).Read(new[] { Other }.Concat(Enumerable.Repeat(Home, 200)).ToArray());
            Check("home menu: a game that prints it without end is logged a few times", Client.Open && (int)Client.Get("Told") == 20);
        }

        // First reads take turns, later ones don't, and one that was let go of is not read to its end
        using (Followed Client = new Followed())
        {
            void Busy(int Others) => T("WatchedClient").GetField("FirstReads", Any).SetValue(null, Others);
            int Left() => (int)T("WatchedClient").GetField("FirstReads", Any).GetValue(null);

            Busy(2);
            Client.Read(Joined);
            bool Waits = !Client.Connected && (long)Client.Get("LastRead") == 0 && Left() == 2;
            Busy(1);
            Client.Read();
            Check("a first read waits for its turn", Waits && Client.Connected && Left() == 1);
            Busy(2);
            Check("a later one does not", !Client.Read(Cut).Connected && Left() == 2);
            Busy(0);
            long Last = (long)Client.Get("LastRead");
            Client.Set("LetGoOf", 1);
            Thread.Sleep(30);
            Check("nothing is read for a client that was let go of", !Client.Read(Joined).Connected && (long)Client.Get("LastRead") == Last);
        }

        // Another read is still going on
        using (Followed Client = new Followed())
        {
            Client.Write(Joined + "\r\n");
            object Reading = Client.Get("Reading");
            using ManualResetEventSlim Held = new ManualResetEventSlim(), Go = new ManualResetEventSlim();
            Thread Reader = new Thread(() => { lock (Reading) { Held.Set(); Go.Wait(); } });
            Reader.Start(); Held.Wait();
            Client.Read();
            System.Timers.Timer Reads = (System.Timers.Timer)Settings.GetProperty("ReadTimer").GetValue(null);
            Reads.Interval = 60_000; Reads.Start(); // the connection is only looked at while logs are read; nothing listens to it here
            Client.Set("LastRead", Environment.TickCount64);
            bool Asked = System.Threading.Tasks.Task.Run(() => Client.Call("CheckConnection")).Wait(2000);
            Reads.Stop(); Reads.Interval = 250; Client.Set("LastRead", 0L);
            Check("the connection check doesn't wait for a read either", Asked);
            bool Skipped = !Client.Connected && (long)Client.Get("LastRead") == 0;
            Go.Set(); Reader.Join();
            Client.Read();
            Check("a read that finds another one going on is skipped", Skipped && Client.Connected);

            long Last = (long)Client.Get("LastRead");
            Thread.Sleep(30); Client.Read();
            Check("a read counts when there was nothing new", (long)Client.Get("LastRead") > Last);
            ((FileStream)Client.Get("Log")).Dispose(); Last = (long)Client.Get("LastRead");
            Thread.Sleep(30); Client.Read();
            Check("one that fails does not, and throws nothing", (long)Client.Get("LastRead") == Last);
        }

        AccountManager.Watcher.Set("ExitOnBeta", "false");
        HandedOver(Settings);
    }

    /// <summary>A launch that is handed to Roblox's background process is not closed for the game that was lost before it.</summary>
    private static void HandedOver(Type Settings)
    {
        Type Background = T("RobloxBackground"), Adopted = Background.GetNestedType("Adoption", Any);
        System.Collections.IDictionary Adoptions = (System.Collections.IDictionary)Background.GetField("Adoptions", Any).GetValue(null);
        System.Timers.Timer Reads = (System.Timers.Timer)Settings.GetProperty("ReadTimer").GetValue(null);
        AccountManager.Watcher.Set("ExitIfNoConnection", "true");
        AccountManager.Watcher.Set("NoConnectionTimeout", "1");
        Reads.Interval = 60_000; Reads.Start();

        void HandTo(Followed Client, int Ago)
        {
            object Of = Activator.CreateInstance(Adopted, true);
            void Put(string Name, object Value) => Adopted.GetField(Name).SetValue(Of, Value);
            int Pid = ((Process)Client.Get("Client")).Id;
            Put("Process", Process.GetProcessById(Pid)); Put("Tracker", "990000000003"); Put("AccountId", 1L); Put("At", DateTime.Now.AddSeconds(-Ago)); Put("NextWindowCheck", DateTime.MaxValue);
            Adoptions[Pid] = Of;
        }

        // What becomes of one that lost its game 40 seconds ago, by either kind of line, when a launch was handed to it this many
        // seconds ago. JustFound: all of that was in the log already when it was found.
        string Now(int? Handed, bool OldLine, bool Joins = false, bool JustFound = false)
        {
            using Followed Client = new Followed();
            string[] Lines = { Joined, OldLine ? Cut : LineStart + "[DFLog::NetworkClient] Client:Disconnect" };
            if (!JustFound) Client.Read(Lines);
            object Detector = Client.Get("LostGame");
            if (!JustFound) Detector.GetType().GetField("LostAt", Any).SetValue(Detector, DateTime.UtcNow.AddSeconds(-40));
            if (OldLine && !JustFound) Client.Set("OutSince", DateTime.UtcNow.AddSeconds(-40));

            if (Handed is int Ago) HandTo(Client, Ago);

            if (JustFound) { Client.Read(Lines); Thread.Sleep(1200); }
            if (Joins) Client.Read(Joined);
            try { Client.Call("CheckConnection"); Client.Call("CheckConnection"); return (bool)Client.Get("Killed") && Client.Closed ? "closed" : Client.Connected ? "in game" : "joining"; }
            finally { Adoptions.Clear(); }
        }

        try
        {
            Check("handed over: without a new launch it is closed", Now(null, false) == "closed" && Now(null, true) == "closed");
            Check("handed over: a launch after the lost game gets its time to join", Now(5, false) == "joining" && Now(5, true) == "joining");
            Check("handed over: one from before it does not", Now(300, false) == "closed" && Now(300, true) == "closed");
            Check("handed over: one that has joined is left alone", Now(5, false, true) == "in game" && Now(5, true, true) == "in game");
            Check("handed over: a game lost before it was found does not count", Now(5, false, JustFound: true) == "joining" && Now(5, true, JustFound: true) == "joining");
            Check("handed over: long ago, the loss is the new game's", Now(300, false, JustFound: true) == "in game" && Now(300, true, JustFound: true) == "closed");

            AccountManager.Watcher.Set("ExitOnBeta", "true");
            foreach (bool Handed in new[] { true, false })
                using (Followed Client = new Followed())
                {
                    if (Handed) HandTo(Client, 5);
                    Client.Read(Model("A1"), Pausing("A1"), Other, Home);
                    Check($"handed over: an old home line {(Handed ? "closes nothing" : "counts without a launch")}", Handed ? Client.Open : Client.Closed);
                    Adoptions.Clear();
                }
        }
        finally { Reads.Stop(); Reads.Interval = 250; AccountManager.Watcher.Set("ExitIfNoConnection", "false"); AccountManager.Watcher.Set("ExitOnBeta", "false"); }
    }
}
