using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

/// <summary>Checks for ClientAlerts, LostGameDetector, Hotkeys and ClientMonitor. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string Token = "abcDEF_ghi-JKLmnopqrstuvwxyz0123456789";
    private const string Hook = "https://discord.com/api/webhooks/123456789012345678/" + Token;

    private static int Passed, Failed;
    private static MemoryAppender Log;
    private static Assembly App;

    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false }; // anything not answered here fails at once

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Args.Contains("-reallogs"));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(bool RealLogs)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMAlertTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        Log = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(App), Log);

        try
        {
            AccountManager.LoadSettings();

            Webhooks();
            Sending();
            Detector();
            if (RealLogs) Real();
            Keys();
            Panic();
            Watcher();
            Monitor();

            Check("the webhook is never in the log", !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains(Token)));
        }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static Type T(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static object Call(string Class, string Method, params object[] Args) => T(Class).GetMethod(Method, Any).Invoke(null, Args);
    private static object Field(string Class, string Name) => T(Class).GetField(Name, Any).GetValue(null);
    private static void SetField(string Class, string Name, object Value) => T(Class).GetField(Name, Any).SetValue(null, Value);
    private static string Status => (string)T("ClientAlerts").GetProperty("Status", Any).GetValue(null);
    private static bool Until(Func<bool> Done, int Ms = 5000) => SpinWait.SpinUntil(Done, Ms);

    private static void Webhooks()
    {
        foreach (string Good in new[] { Hook, " " + Hook + "/ ", Hook.Replace("discord.com", "discordapp.com"), Hook.Replace("discord.com", "ptb.discord.com"), Hook.Replace("/api/", "/api/v10/"), Hook + "?wait=true" })
            Check("accepts " + Good.Replace(Token, "..."), Call("ClientAlerts", "ParseWebhook", Good) is Uri Made && Made.AbsoluteUri == Hook);

        foreach (string Bad in new[] { null, "", "hello", Hook.Replace("https", "http"), Hook.Replace("discord.com", "discord.com.evil.net"), Hook.Replace("discord.com", "evil.net"), Hook.Replace("discord.com", "discord.com@evil.net"),
            Hook.Replace("https://", "https://user:pass@"), Hook.Replace("discord.com", "discord.com:8443"), Hook + "/../../../users/@me", "https://discord.com/api/webhooks/123456/short", "file:///c:/x", Hook.Replace("/api/", "/apiv2/"), Hook + "/slack", Hook + "\n/x" })
            Check("refuses " + Bad?.Replace(Token, "..."), Call("ClientAlerts", "ParseWebhook", Bad) == null);

        Check("refuses to save a bad one", !(bool)Call("ClientAlerts", "SetWebhook", "https://evil.net/x") && Status == "Not connected.");
        Check("saves a good one", (bool)Call("ClientAlerts", "SetWebhook", Hook) && Status.StartsWith("Connected"));
        Check("the file has it, encrypted", File.ReadAllText("RAMSettings.ini") is string Saved && Saved.Contains("Webhook") && !Saved.Contains(Token) && !Saved.Contains("123456789012345678"));

        IniSection Reread = new IniFile("RAMSettings.ini").Section("Alerts");
        Check("it survives the ini file", Reread.Get("Webhook") == AccountManager.Alerts.Get("Webhook"));

        AccountManager.Alerts.Set("Webhook", "00FF00");
        Call("ClientAlerts", "LoadSetting");
        Check("one from another PC is said to be unreadable", Status.Contains("can't be read"));
        Call("ClientAlerts", "SetWebhook", Hook);
    }

    private static readonly List<string> Sent = new List<string>();

    private static void Sending()
    {
        Queue<Func<HttpResponseMessage>> Replies = new Queue<Func<HttpResponseMessage>>();
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer = async (Request, Stop) =>
        {
            string Body = await Request.Content.ReadAsStringAsync(Stop);
            lock (Sent) { Sent.Add(Body); return Replies.Count > 0 ? Replies.Dequeue()() : new HttpResponseMessage(HttpStatusCode.NoContent); }
        };

        SetField("ClientAlerts", "Send", Answer);
        SetField("ClientAlerts", "Gather", TimeSpan.FromMilliseconds(150));
        SetField("ClientAlerts", "Between", TimeSpan.FromMilliseconds(100));

        int Count() { lock (Sent) return Sent.Count; }
        bool Idle() => !(bool)Field("ClientAlerts", "Sending");
        Account Named = new Account { Username = "_under_*star*", UserID = 7, SecurityToken = "COOKIE" };

        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Call("ClientAlerts", "Crashed", null, 0xC0000005);
        Call("ClientAlerts", "SignedOut", Named);
        Call("ClientAlerts", "SignedOut", Named);
        Call("ClientAlerts", "SignedOut", new Account { Username = "Gone", UserID = 9 }); // removed while its request ran: no cookie any more
        Check("the sender ends by itself", Until(Idle));
        Check("alerts together are one message", Count() == 1);
        Check("names are escaped", Sent[0].Contains(@"\\_under\\_\\*star\\*"));
        Check("nobody can be pinged", Sent[0].Contains("\"allowed_mentions\":{\"parse\":[]}"));
        Check("signed out is told once", Sent[0].Split("signed out").Length == 2);

        AccountManager.State.HideUsernames = true;
        Sent.Clear();
        Call("ClientAlerts", "Crashed", new Account { Username = "SecretName", UserID = 8 }, 0xC0000005);
        Until(() => Count() == 1 && Idle());
        Check("hidden usernames stay hidden", Sent.Count == 1 && !Sent[0].Contains("SecretName") && Sent[0].Contains("Se"));
        AccountManager.State.HideUsernames = false;

        Sent.Clear();
        for (int i = 0; i < 5000; i++) Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Check("a flood holds at most 50", ((ICollection)Field("ClientAlerts", "Waiting")).Count <= 50);
        Check("a flood ends", Until(Idle));
        Check("messages fit in Discord's limit", Sent.All(Each => Newtonsoft(Each).Length <= 2000));
        Check("the rest is counted", Sent.Any(Each => Each.Contains("4950 more")));

        Sent.Clear();
        byte[] Jpeg = Encoding.ASCII.GetBytes("PICTURE");
        object[] Note(byte[] Picture, string Text = "found *it*") { object[] Args = { Named, "x", Text, Picture }; Args = Args.Append(Call("ClientAlerts", "FromScript", Args)).ToArray(); return Args; }
        Note(null);
        Note(Jpeg);
        Note(null);
        Until(() => Count() == 2 && Idle());
        Check("a picture goes with its own message", Count() == 2 && Sent[0].Contains("payload_json") && Sent[0].Contains("PICTURE") && Sent[0].Contains("files[0]") && !Sent[1].Contains("PICTURE"));
        Check("a script's text is escaped", Sent[1].Contains(@"found \\*it\\*"));
        List<object[]> Many = Enumerable.Range(0, 8).Select(_ => Note(Jpeg)).ToList();
        Check("at most 5 pictures wait, the others go without", Many.All(Each => (bool)Each[4]) && Many.Count(Each => Each[3] != null) == 5);
        Until(Idle, 10000);
        Sent.Clear();
        Note(null, new string('*', 3000));
        Until(() => Count() == 1 && Idle());
        Check("a long text fits", Newtonsoft(Sent[0]).Length <= 2000);

        Sent.Clear();
        List<object[]> Flood = Enumerable.Range(0, 60).Select(_ => Note(null)).ToList();
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Until(Idle, 20000);
        Check("scripts cannot push out the app's own alerts", Sent.Any(Each => Each.Contains("crashed")) && Flood.Count(Each => (bool)Each[4]) == 20);

        Sent.Clear();
        Replies.Enqueue(() => { HttpResponseMessage Slow = new HttpResponseMessage((HttpStatusCode)429); Slow.Headers.Add("Retry-After", "1"); return Slow; });
        Stopwatch Took = Stopwatch.StartNew();
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Check("a rate limit is waited out, then sent", Until(() => Count() == 2 && Idle()) && Took.ElapsedMilliseconds >= 1000 && Sent[0] == Sent[1] && Status.StartsWith("Connected"));

        // The pictures themselves, not only their messages: what was sent, tried again, failed or not wanted any more is let go of
        List<WeakReference> Pictures = new List<WeakReference>(), Bodies = new List<WeakReference>();
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Watched = (Request, Stop) => { lock (Bodies) Bodies.Add(new WeakReference(Request.Content)); return Answer(Request, Stop); };
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void Big() { byte[] Large = new byte[300_000]; Pictures.Add(new WeakReference(Large)); Note(Large); }
        bool LetGo() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return !Pictures.Concat(Bodies).Any(Each => Each.IsAlive); }

        SetField("ClientAlerts", "Send", Watched);
        Sent.Clear();
        Replies.Enqueue(() => { HttpResponseMessage Slow = new HttpResponseMessage((HttpStatusCode)429); Slow.Headers.Add("Retry-After", "1"); return Slow; });
        Replies.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
        Replies.Enqueue(() => throw new InvalidOperationException("made up"));
        for (int i = 0; i < 20; i++) { Big(); Thread.Sleep(20); }
        Check("the pictures are sent", Until(Idle, 15000) && Count() >= 3);
        Check("and none is kept afterwards", Until(LetGo));

        Sent.Clear();
        Replies.Clear();
        Replies.Enqueue(() => { HttpResponseMessage Slow = new HttpResponseMessage((HttpStatusCode)429); Slow.Headers.Add("Retry-After", "2"); return Slow; });
        Big();
        Until(() => Count() == 1);
        Call("ClientAlerts", "SetWebhook", new object[] { null });
        Check("a picture that waits to be sent again is not, once its webhook is removed", Until(Idle, 6000) && Count() == 1 && Until(LetGo));
        Call("ClientAlerts", "SetWebhook", Hook);
        SetField("ClientAlerts", "Send", Answer);

        Sent.Clear();
        Replies.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Until(() => Count() == 1 && Idle());
        Check("a refused message is not repeated", Count() == 1 && Status.Contains("400"));

        Sent.Clear();
        Replies.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Until(() => Count() == 1 && Idle());
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Thread.Sleep(400);
        Check("nor by a script", !(bool)Note(null)[4]);
        Check("a deleted webhook is not used again", Count() == 1 && Status.Contains("no longer exists"));

        Call("ClientAlerts", "SetWebhook", Hook);
        Notifying(Named, Jpeg, Idle);

        Call("ClientAlerts", "SetWebhook", new object[] { null });
        Check("a picture nobody gets says why", Notify(Named, true) is var (NoHook, NoHookError, NoHookMore) && !NoHook && NoHookError.Contains("not set up") && NoHookMore.TryGetValue("ScreenshotError", out object NoHookPicture) && ((string)NoHookPicture).Contains("Discord"));
        Check("removing it empties the setting", !AccountManager.Alerts.Exists("Webhook") && Status == "Not connected.");
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Check("nothing is collected without one", ((ICollection)Field("ClientAlerts", "Waiting")).Count == 0);
    }

    private static Type Controlled => App.GetType("RBX_Alt_Manager.Nexus.ControlledAccount", true);

    // Nexus:Notify as Account Control handles it, without a connection
    private static (bool Ok, string Error, Dictionary<string, object> More) Notify(Account Who, bool Screenshot, string Text = "hello")
    {
        (bool, string, Dictionary<string, object>) Answer = default;
        Action<bool, string, Dictionary<string, object>> Reply = (Ok, Error, More) => Answer = (Ok, Error, More);
        Func<string, string> Value = Key => Key == "Text" ? Text : Key == "Screenshot" && Screenshot ? "true" : null;

        Controlled.GetMethod("HandleNotify", Any).Invoke(Activator.CreateInstance(Controlled, Who), new object[] { "Notify", Value, null, Reply });

        return Answer;
    }

    private static void Notifying(Account Named, byte[] Jpeg, Func<bool> Idle)
    {
        string Last() { lock (Sent) return Sent.Count == 0 ? "" : Sent[^1]; }

        Sent.Clear();
        Notify(Named, false, new string('*', 500));
        Until(Idle);
        Check("500 characters arrive whole, also when each is escaped", Last().Contains(string.Concat(Enumerable.Repeat(@"\\*", 500))));

        SetField("HiddenNames", "On", true);
        SetField("HiddenNames", "Known", new[] { new Account { Username = "SecretName", UserID = 8 } });
        Sent.Clear();
        Notify(Named, false, "SecretName died");
        Until(Idle);
        Check("a hidden username in a script's text stays hidden", Last().Contains("died") && !Last().Contains("SecretName"));
        SetField("HiddenNames", "On", false);

        (bool, string, Dictionary<string, object> More) Told = default;
        Action<bool, string, Dictionary<string, object>> Reply = (Ok, Error, More) => Told = (Ok, Error, More);
        void Tell(byte[] Picture) => Controlled.GetMethod("TellUser", Any).Invoke(Activator.CreateInstance(Controlled, Named), new object[] { "hello", Picture, null, Reply });

        for (int i = 0; i < 6; i++) Tell(Jpeg);
        Check("a picture left out because too many wait says so", Told.Item1 && !(bool)Told.More["Screenshot"] && Told.More.ContainsKey("ScreenshotError"));
        for (int i = 0; i < 60; i++) Tell(null);
        Check("too many waiting: the script hears that, not that nothing is set up", !Told.Item1 && Told.Item2.Contains("waiting"));
        Sent.Clear();
        Call("ClientAlerts", "Crashed", Named, 0xC0000005);
        Until(Idle, 15000);
        Check("scripts leave room for the app's own alerts", Sent.Exists(Each => Each.Contains("crashed")) && !Sent.Exists(Each => Each.Contains("more\"")));
    }

    private static string Newtonsoft(string Json) => System.Text.Json.JsonDocument.Parse(Json).RootElement.GetProperty("content").GetString();

    private sealed class Reader
    {
        private readonly object Detector = Activator.CreateInstance(T("LostGameDetector"), true);
        private readonly MethodInfo ReadLine = T("LostGameDetector").GetMethod("Read", Any), Take = T("LostGameDetector").GetMethod("TakeLost", Any);

        public void Read(string Line, DateTime At) => ReadLine.Invoke(Detector, new object[] { Line, At });
        public object Since => T("LostGameDetector").GetProperty("LostSince", Any).GetValue(Detector);
        public bool Lost(DateTime At) => (bool)Take.Invoke(Detector, new object[] { At });
    }

    private static void Detector()
    {
        const string Join = "[FLog::Output] ! Joining game 'x' place 1 at 1.1.1.1", Gone = "[DFLog::NetworkClient] Client:Disconnect", Data = "[FLog::Network] Time to disconnect replication data: 0.7",
            Remove = "[FLog::Network] NetworkClient:Remove", Leave = "[FLog::SingleSurfaceApp] leaveUGCGameInternal", Shut = "[FLog::SingleSurfaceApp] shutDown: x";
        DateTime Start = new DateTime(2026, 1, 1);

        bool Lost(params string[] Lines)
        {
            Reader Log = new Reader();
            DateTime At = Start;

            foreach (string Line in Lines) Log.Read("2026-01-01T00:00:00.000Z,1.0,9e08,6,Info " + Line, At = At.AddSeconds(1));

            bool Early = Log.Lost(At.AddSeconds(5)), Late = Log.Lost(At.AddSeconds(60)), Again = Log.Lost(At.AddSeconds(120));

            return !Early && Late && !Again;
        }

        Check("kicked: the client stays open", Lost(Join, Gone) && Lost(Join, Gone, Data) && Lost(Join, Gone, Data, Gone, Remove));
        Check("a teleport", !Lost(Join, Gone, Data, Gone, Remove, Join) && !Lost(Join, Gone, Data, Join, Gone, Remove));
        Check("closing Roblox", !Lost(Join, Shut, Leave, Gone, Data));
        Check("leaving to the home page", !Lost(Join, Leave, Shut, Gone, Data));
        Check("what a game prints does not count", !Lost(Join, "[FLog::Output] [DFLog::NetworkClient] Client:Disconnect"));
        Reader Kicked = new Reader();
        Kicked.Read(Join, Start); Kicked.Read(Gone, Start); Kicked.Lost(Start.AddSeconds(40)); Kicked.Read(Remove, Start.AddSeconds(41));
        Check("still lost after it was told", Kicked.Since != null);
        Kicked.Read(Join, Start.AddSeconds(50));
        Check("reconnecting ends it", Kicked.Since == null);
        Check("kicked after a teleport", Lost(Join, Gone, Data, Join, Gone, Remove, Gone, Data));
    }

    // Every recorded session on this PC: how many would have raised an alert while the log still went on afterwards
    private static void Real()
    {
        int Files = 0, Joins = 0, Alerts = 0;

        foreach (string Path in Directory.GetFiles(Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Roblox\logs"), "*_last.log"))
        {
            Reader Log = new Reader();
            Files++;

            using StreamReader Text = new StreamReader(new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

            for (string Line; (Line = Text.ReadLine()) != null;)
            {
                string[] Parts = Line.Split(',', 3);

                if (Parts.Length < 3 || !double.TryParse(Parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double Seconds)) continue;
                if (Line.Contains("! Joining game")) Joins++;

                DateTime At = DateTime.UnixEpoch.AddSeconds(Seconds);

                if (Log.Lost(At)) Alerts++;

                Log.Read(Line, At);
            }
        }

        Console.WriteLine($"Real logs: {Files} files, {Joins} joins, {Alerts} disconnect alerts");
    }

    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint ThreadId, uint Message, IntPtr WParam, IntPtr LParam);

    private static void Keys()
    {
        Type Action = T("HotkeyAction");

        bool Parses(string Text, out string Back)
        {
            object[] Args = { Text, null, null };
            bool Ok = (bool)T("Hotkeys").GetMethod("TryParse", Any).Invoke(null, Args);
            Back = Ok ? (string)Call("Hotkeys", "Format", Args[1], Args[2]) : null;
            return Ok;
        }

        foreach (string Good in new[] { "Ctrl+Alt+K", "Ctrl+Shift+1", "F9", "Pause", "Ctrl+F9", "Alt+Shift+Left", "Ctrl+Alt+Shift+OemComma" }) Check("hotkey " + Good, Parses(Good, out string Back) && Back == Good);
        foreach (string Bad in new[] { null, "", "K", "Ctrl+C", "Shift+A", "Alt+F4", "Ctrl+Alt+Delete", "Ctrl+Alt+Escape", "Win+K", "Ctrl+", "Ctrl+Alt+999", "Space", "Alt+Tab", "Ctrl+Alt+LeftShift" }) Check("not a hotkey: " + Bad, !Parses(Bad, out _));

        // Keys nobody has: F20 and up are not on keyboards
        AccountManager.General.Set("HotkeyShowWindow", "Ctrl+Alt+Shift+F22");
        AccountManager.General.Set("HotkeyLaunchSelected", "Ctrl+Alt+Shift+F22"); // the same: the second one is refused

        Call("Hotkeys", "Start");
        bool Refused(string Name) => (bool)Call("Hotkeys", "IsRefused", Enum.Parse(Action, Name));
        Check("keys used twice: one is refused and said so", Refused("ShowWindow") != Refused("LaunchSelected"));

        AccountManager.General.Set("HotkeyLaunchSelected", null);
        Call("Hotkeys", "Apply");
        Check("free again afterwards", !Refused("ShowWindow") && !Refused("LaunchSelected"));

        object Listener = Field("Hotkeys", "Current");
        PostThreadMessage((uint)Listener.GetType().GetField("ThreadId", Any).GetValue(Listener), 0x0312, (IntPtr)3, IntPtr.Zero);
        Check("a press arrives", Until(() => Log.GetEvents().Any(Each => Each.RenderedMessage == "Hotkey pressed: ShowWindow")));

        using Process Me = Process.GetCurrentProcess();
        int Handles() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Me.Refresh(); return Me.HandleCount; }

        for (int i = 0; i < 20; i++) Call("Hotkeys", "Apply");
        int Before = Handles();
        for (int i = 0; i < 300; i++) Call("Hotkeys", "Apply");
        int After = Handles();
        Check($"no handles or threads left behind ({Before} -> {After})", After - Before < 20);

        Call("Hotkeys", "Pause");
        Check("paused: no thread", Field("Hotkeys", "Current") == null);
        Call("Hotkeys", "Stop");
        Call("Hotkeys", "Apply");
        Check("stopped for good", Field("Hotkeys", "Current") == null);
    }

    // The real reading and closing code, on a stand-in process and a log written here. Its constructor is skipped: it would look for a real log with Handle.
    private static void Watcher()
    {
        AccountManager.Watcher.Set("ExitIfNoConnection", "true");
        AccountManager.Watcher.Set("NoConnectionTimeout", "1");

        const string At = "2026-01-01T00:00:00.000Z,1.000000,9e08,6 ";
        const string Join = At + "[FLog::Output] ! Joining game '12345678-1234-1234-1234-123456789012' place 1 at 1.1.1.1", Gone = At + "[DFLog::NetworkClient] Client:Disconnect", Data = At + "[FLog::Network] Time to disconnect replication data: 0.7",
            Leave = At + "[FLog::SingleSurfaceApp] leaveUGCGameInternal";
        Type Class = T("RobloxProcess");

        System.Timers.Timer Reads = (System.Timers.Timer)T("RobloxWatcher").GetProperty("ReadTimer", Any).GetValue(null);
        Reads.Interval = 250;
        Reads.Enabled = true; // nothing listens: the reads are called below

        bool Closes(bool On, params string[] Lines) => Run(On, "", true, true, out _, Lines);

        bool Run(bool On, string Arguments, bool Backdate, bool ReadIt, out bool Watched, params string[] Lines)
        {
            AccountManager.Watcher.Set("ExitIfNoConnection", On ? "true" : "false");

            using Process Stand = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause & rem " + Arguments) { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });
            string Path = "stand-in.log";
            File.WriteAllLines(Path, Lines);

            object Client = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Class);
            void Set(string Name, object Value) => Class.GetField(Name, Any).SetValue(Client, Value);
            Set("RbxProcess", Process.GetProcessById(Stand.Id));
            Set("Reading", new object());
            Set("LostGame", Activator.CreateInstance(T("LostGameDetector"), true));
            Set("DisconnectedTime", DateTime.Now.AddSeconds(90));
            using FileStream Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Set("LogStream", Stream);

            void Call(string Name, params object[] Args) => Class.GetMethod(Name, Any).Invoke(Client, Args);
            if (ReadIt) Call("ReadLogFile", null, EventArgs.Empty);
            Call("CheckConnection");
            bool Early = Stand.HasExited;
            Thread.Sleep(1300);
            object Detector = Class.GetField("LostGame", Any).GetValue(Client);
            FieldInfo LostAt = Detector.GetType().GetField("LostAt", Any);
            if (Backdate && LostAt.GetValue(Detector) is DateTime Since) LostAt.SetValue(Detector, Since.AddSeconds(-40)); // instead of waiting that long
            if (!ReadIt) Set("DisconnectedTime", DateTime.Now.AddSeconds(-500));
            Call("CheckConnection");
            Watched = !(bool)Class.GetField("Killed", Any).GetValue(Client) && !(bool)Class.GetField("StreamDisposed", Any).GetValue(Client) && LostAt.GetValue(Detector) == null;
            bool Closed = Stand.WaitForExit(500);
            if (!Closed) { Stand.Kill(true); Stand.WaitForExit(); }

            Check("not closed before its time", !Early);
            return Closed;
        }

        Check("watcher: kicked is closed", Closes(true, Join, Gone, Data));
        Check("watcher: in game stays", !Closes(true, Join));
        Check("watcher: a teleport stays", !Closes(true, Join, Gone, Data, Join));
        Check("watcher: left on purpose stays", !Closes(true, Join, Leave, Gone, Data));
        Check("watcher: still loading stays", !Closes(true, At + "[FLog::Network] x"));
        Check("watcher: the old line still counts", Closes(true, Join, At + "[FLog::Network] Sending disconnect with reason: 277"));
        Check("watcher: a lost game gets 30 seconds, whatever the setting", !Run(true, "", false, true, out _, Join, Gone, Data));
        Check("watcher: a log not read yet closes nothing", !Run(true, "", true, false, out _, Join));
        Check("watcher: Roblox's idle background process stays, and stays watched", !Run(true, "launch-to-tray", true, true, out bool Watching, Join, Gone, Data) && Watching);
        Reads.Enabled = false;
        Check("watcher: turned off meanwhile closes nothing", !Closes(true, Join, Gone, Data));
        Reads.Enabled = true;
        Check("watcher: off closes nothing", !Closes(false, Join, Gone, Data));
    }

    // Only the bookkeeping: PanicStop itself would close the Roblox that is open on this PC
    private static void Panic()
    {
        Type Manager = typeof(AccountManager);
        string Why(DateTime Asked) => (string)Manager.GetMethod("WhyStopped", Any).Invoke(null, new object[] { Asked });
        DateTime Before = DateTime.UtcNow;

        Check("no panic: launches go", Why(Before) == null && !AccountManager.Halted);
        Manager.GetField("PanicAt", Any).SetValue(null, DateTime.UtcNow);
        Manager.GetField("halted", Any).SetValue(null, true);
        Check("panic: everything is stopped, also what is asked for later", Why(Before) != null && Why(DateTime.UtcNow.AddMinutes(5)) != null);
        DateTime During = DateTime.UtcNow;
        Thread.Sleep(2);
        DateTime Asked = AccountManager.Resume();
        Check("the user launches: that goes, what was asked for earlier does not", Why(Asked) == null && Why(Before) != null && Why(During) != null && !AccountManager.Halted);

        Check("Alt+letter types nothing, Ctrl+Alt+F9 neither", !(bool)Call("Hotkeys", "TypesText", ModifierKeys.Alt | ModifierKeys.Shift, Key.Q) && !(bool)Call("Hotkeys", "TypesText", ModifierKeys.Control | ModifierKeys.Alt, Key.F9));
    }

    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr Handle, uint Code);

    private static void Monitor()
    {
        bool Crash(uint Code) => (bool)Call("ClientMonitor", "IsCrash", Code);
        Check("crash codes", Crash(0xC0000005) && Crash(0xC0000409) && !Crash(0) && !Crash(1) && !Crash(uint.MaxValue) && !Crash(0xC000013A) && !Crash(259) && Crash(0x80000003));

        // A stand-in ends with a crash's exit code. It is put into the list by hand, since nothing here may look like Roblox to a manager that is running.
        Sent.Clear();
        Call("ClientAlerts", "SetWebhook", Hook);
        Type Game = T("ClientMonitor").GetNestedType("Game", Any);
        IDictionary Games = (IDictionary)Field("ClientMonitor", "Games");

        foreach (uint Code in new[] { 0xC0000005, 0u, uint.MaxValue })
        {
            using Process Stand = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause") { CreateNoWindow = true, RedirectStandardInput = true, UseShellExecute = false });
            object Handle = Call("ClientMonitor", "OpenProcess", 0x101000u, false, Stand.Id);
            object Each = Activator.CreateInstance(Game, true);
            Game.GetField("Handle", Any).SetValue(Each, Handle);
            Game.GetField("Owner", Any).SetValue(Each, new Account { Username = "Tester", UserID = 9 });
            Games[Stand.Id] = Each;

            Call("ClientMonitor", "NoticeEnded");
            Check("still open: kept", Games.Count == 1);
            TerminateProcess(Stand.Handle, Code);
            Stand.WaitForExit();
            Call("ClientMonitor", "NoticeEnded");
            Check("ended: let go, handle closed", Games.Count == 0 && ((SafeHandle)Handle).IsClosed);
        }

        Until(() => Sent.Count > 0);
        Thread.Sleep(400);
        Check("only the crash is told", Sent.Count == 1 && Sent[0].Contains("Tester") && Sent[0].Split("crashed").Length == 2);

        bool Awake() => (bool)T("ClientMonitor").GetProperty("Awake", Any).GetValue(null);
        Call("ClientMonitor", "SetAwake", true);
        Check("Windows takes the keep-awake request", Awake());
        Call("ClientMonitor", "SetAwake", false);
        Check("and it is given back", !Awake());

        using Process Me = Process.GetCurrentProcess();
        int Before = Me.HandleCount;
        for (int i = 0; i < 500; i++) { Call("ClientMonitor", "SetAwake", true); Call("ClientMonitor", "SetAwake", false); }
        Me.Refresh();
        Check($"no handles left behind ({Before} -> {Me.HandleCount})", Me.HandleCount - Before < 20);

        // The real loop, looking at whatever is open here (it only looks)
        AccountManager.General.Set("KeepAwake", "true");
        Call("ClientMonitor", "Start");
        Check("it runs while wanted", Until(() => Field("ClientMonitor", "Ticker") != null));
        AccountManager.General.Set("KeepAwake", "false");
        AccountManager.General.Set("CountPlaytime", "false"); // it looks at open games as well: at your own, when one is open
        Call("Playtime", "LoadSetting");
        Call("ClientAlerts", "SetWebhook", new object[] { null });
        Check("off: nothing is held", Until(() => !(bool)Field("ClientMonitor", "Busy") && Games.Count == 0 && !Awake()));
        Call("ClientMonitor", "Stop");
        Check("stopped: no timer", Field("ClientMonitor", "Ticker") == null);
        Check("no pass failed", !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains("Looking at the open Roblox games failed")));
    }
}
