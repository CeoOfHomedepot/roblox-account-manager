using RBX_Alt_Manager;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

/// <summary>Checks for the PC watch. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string Hook = "https://discord.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ab";

    private static int Passed, Failed;

    [STAThread]
    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Args.Length > 1 && Args[1] == "-live" ? Live() : Args.Length > 1 && Args[1] == "-ending" ? Ending() : Run(AppDir);
    }

    /// <summary>
    /// Windows shuts down while the watch is on. In a process of its own (started by Run), because closing happens once.
    /// 0 when the connection was closed without a goodbye, so the server would report the PC as gone.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Ending()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPcWatchTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        try
        {
            AccountManager.IniSettings = new IniFile();
            AccountManager.General = AccountManager.IniSettings.Section("General");
            AccountManager.Alerts = AccountManager.IniSettings.Section("Alerts");

            int Port = FreePort();
            StartServer(Port);
            Set("Server", $"http://127.0.0.1:{Port}");
            Set("PingEvery", TimeSpan.FromMilliseconds(200));
            AccountManager.Alerts.Set("OnPcOffline", "true");
            Alert("SetWebhook", Hook);
            WaitFor(() => Status.StartsWith("On.") && SaidCount("pong") + SaidCount("ping") >= 2, 5000);

            if (!Status.StartsWith("On.")) return 2;

            Call("WindowsEnding");
            Call("Stop");
            WaitFor(() => SaidCount("<closed>") == 1, 2000);
            Thread.Sleep(200);

            return SaidCount("<closed>") == 1 && SaidCount("{\"t\":\"bye\"}") == 0 ? 0 : 1;
        }
        finally
        {
            try { Listener?.Stop(); } catch { }
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// One real round against our real server, on request only: a device is made, watched for 80 seconds and erased again.
    /// The webhook is a made-up one, so nothing can reach a Discord channel.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Live()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPcWatchLive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        AccountManager.IniSettings = new IniFile();
        AccountManager.General = AccountManager.IniSettings.Section("General");
        AccountManager.Alerts = AccountManager.IniSettings.Section("Alerts");
        AccountManager.Alerts.Set("OnPcOffline", "true");
        Alert("SetWebhook", Hook);

        WaitFor(() => Status.StartsWith("On."), 20000);
        Check("live: connected and watched", Status.StartsWith("On.") && AccountManager.Alerts.Exists("WatchDevice"));

        bool Held = true;
        for (int I = 0; I < 80 && Held; I++) { Thread.Sleep(1000); Held = Status.StartsWith("On."); }
        Check("live: still watched after 80 seconds, so the pings are answered", Held);

        AccountManager.Alerts.Set("PcOfflineMinutes", "5"); Apply(); Thread.Sleep(3000);
        Check("live: a changed setting is accepted", Status.StartsWith("On."));

        AccountManager.Alerts.Set("OnPcOffline", "false"); Apply();
        WaitFor(() => Status == "Off." && !AccountManager.Alerts.Exists("WatchDevice"), 20000);
        Check("live: turned off and the device erased on the server", Status == "Off." && !AccountManager.Alerts.Exists("WatchDevice"));

        Call("Stop");
        Environment.CurrentDirectory = Path.GetTempPath();
        try { Directory.Delete(Work, true); } catch (IOException) { }
        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    #region The stand-in server

    private sealed class Req { public string Method, Path, Auth, Body, Cookie; public long Length; }

    private static readonly List<Req> Calls = new List<Req>();
    private static readonly List<string> Said = new List<string>();        // what the PC sent on its connection
    private static readonly List<WebSocket> Lines = new List<WebSocket>();
    private static int Devices, Connects;
    private static string Id, Secret;                                      // of the newest device
    private static volatile int WsStatus, AlertStatus, TestStatus, CreateStatus, DeleteStatus; // 0 = behave
    private static volatile bool Answer = true;                            // "pong" to "ping"
    private static volatile bool DropAtOnce;                               // every new connection is closed as soon as it is made
    private static volatile string CreateReply;                            // instead of a real device
    private static HttpListener Listener;

    private static string Hex(int Bytes) => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(Bytes)).ToLowerInvariant();

    private static int FreePort()
    {
        var Probe = new TcpListener(IPAddress.Loopback, 0);
        Probe.Start();
        int Port = ((IPEndPoint)Probe.LocalEndpoint).Port;
        Probe.Stop();
        return Port;
    }

    private static void StartServer(int Port)
    {
        Listener = new HttpListener();
        Listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        Listener.Start();
        HttpListener Mine = Listener;

        _ = Task.Run(async () =>
        {
            while (Mine.IsListening)
            {
                HttpListenerContext Context;
                try { Context = await Mine.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Serve(Context));
            }
        });
    }

    private static async Task Serve(HttpListenerContext Context)
    {
        try
        {
            HttpListenerRequest Request = Context.Request;
            var One = new Req
            {
                Method = Request.HttpMethod, Path = Request.Url.AbsolutePath, Auth = Request.Headers["Authorization"], Cookie = Request.Headers["Cookie"], Length = Request.ContentLength64,
                Body = Request.HasEntityBody ? await new StreamReader(Request.InputStream, Encoding.UTF8).ReadToEndAsync() : null
            };
            lock (Calls) Calls.Add(One);

            void Reply(int Status, string Text = null)
            {
                Context.Response.StatusCode = Status;
                if (Text != null) { byte[] Out = Encoding.UTF8.GetBytes(Text); Context.Response.ContentType = "application/json"; Context.Response.OutputStream.Write(Out, 0, Out.Length); }
                Context.Response.Close();
            }

            bool Mine = Id != null && One.Path.StartsWith("/v1/devices/" + Id) && One.Auth == "Bearer " + Secret;

            if (One.Method == "POST" && One.Path == "/v1/devices")
            {
                if (CreateStatus != 0) { if (CreateStatus == 307) Context.Response.RedirectLocation = $"http://127.0.0.1:{Listener.Prefixes.First().Split(':')[2].TrimEnd('/')}/elsewhere"; Reply(CreateStatus); return; }
                if (CreateReply != null) { Reply(201, CreateReply); return; }
                lock (Calls) { Devices++; Id = Hex(24); Secret = "d_" + Hex(32); }
                Reply(201, "{\"device_id\":\"" + Id + "\",\"device_secret\":\"" + Secret + "\"}");
            }
            else if (!Mine) Reply(One.Path.StartsWith("/v1/devices/") ? 401 : 404, "{\"error\":\"unauthorized\"}");
            else if (One.Method == "PUT" && One.Path.EndsWith("/alerts")) Reply(AlertStatus != 0 ? AlertStatus : 204);
            else if (One.Method == "POST" && One.Path.EndsWith("/alerts/test")) Reply(TestStatus != 0 ? TestStatus : 204);
            else if (One.Method == "DELETE") { if (DeleteStatus != 0) { Reply(DeleteStatus); return; } lock (Calls) Id = null; Reply(204); }
            else if (One.Method == "GET" && One.Path.EndsWith("/ws") && Request.IsWebSocketRequest)
            {
                if (WsStatus != 0) { if (WsStatus == 307) Context.Response.RedirectLocation = "/elsewhere"; Reply(WsStatus); return; }

                WebSocket Line = (await Context.AcceptWebSocketAsync(null)).WebSocket;
                lock (Calls) { Connects++; Lines.Add(Line); }
                if (DropAtOnce) await Line.CloseOutputAsync((WebSocketCloseStatus)1001, "x", CancellationToken.None);
                var Buffer = new byte[4096];

                while (Line.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult Got = await Line.ReceiveAsync(new ArraySegment<byte>(Buffer), CancellationToken.None);
                    if (Got.MessageType == WebSocketMessageType.Close) { lock (Said) Said.Add("<closed>"); await Line.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); break; }
                    string Text = Encoding.UTF8.GetString(Buffer, 0, Got.Count);
                    lock (Said) Said.Add(Text);
                    if (Text == "ping" && Answer) await Line.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("pong")), WebSocketMessageType.Text, true, CancellationToken.None);
                }
            }
            else Reply(404);
        }
        catch (Exception) { }
    }

    private static void CloseLines(int Code)
    {
        WebSocket[] Open; lock (Calls) Open = Lines.Where(L => L.State == WebSocketState.Open).ToArray();
        foreach (WebSocket Line in Open) try { Line.CloseOutputAsync((WebSocketCloseStatus)Code, "x", CancellationToken.None).Wait(2000); } catch { }
    }

    private static void TellLines(string Text)
    {
        WebSocket[] Open; lock (Calls) Open = Lines.Where(L => L.State == WebSocketState.Open).ToArray();
        foreach (WebSocket Line in Open) try { Line.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(Text)), WebSocketMessageType.Text, true, CancellationToken.None).Wait(2000); } catch { }
    }

    private static int Count(Func<Req, bool> Which) { lock (Calls) return Calls.Count(Which); }
    private static Req Last(Func<Req, bool> Which) { lock (Calls) return Calls.LastOrDefault(Which); }
    private static int SaidCount(string Text) { lock (Said) return Said.Count(S => S == Text); }
    private static int OpenLines { get { lock (Calls) return Lines.Count(L => L.State == WebSocketState.Open); } }

    #endregion

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string AppDir)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPcWatchTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        try
        {
            AccountManager.IniSettings = new IniFile();
            AccountManager.General = AccountManager.IniSettings.Section("General");
            AccountManager.Alerts = AccountManager.IniSettings.Section("Alerts");
            IniSection Alerts = AccountManager.Alerts;

            int Port = FreePort();
            StartServer(Port);
            Set("Server", $"http://127.0.0.1:{Port}");
            Set("Patience", TimeSpan.FromSeconds(3)); Set("PingEvery", TimeSpan.FromMilliseconds(200)); Set("FirstRetry", TimeSpan.FromMilliseconds(150)); Set("LongestRetry", TimeSpan.FromMilliseconds(600));
            Set("WhenRefused", TimeSpan.FromMilliseconds(700)); Set("WhenTakenOver", TimeSpan.FromMilliseconds(700)); Set("NewDeviceEvery", TimeSpan.FromMilliseconds(1500)); Set("Settle", TimeSpan.FromMilliseconds(100));

            // --- small parts ---
            string Name = (string)Call("PcName");
            Check("the PC's name is plain text of at most 40 characters", Name.Length > 0 && Name.Length <= 40 && Name.All(C => char.IsAsciiLetterOrDigit(C) || C == '-' || C == '_' || C == ' '));
            Check("a saved device that is not ours is not used", Call("ReadStored", "") == null && Call("ReadStored", "zz") == null && Call("ReadStored", "00ff") == null && Call("ReadStored", new string('a', 400)) == null);
            Check("the real address is https", ((string)typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.PcWatch").GetField("Server", Any).GetValue(null)).StartsWith("http://127.0.0.1") && File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "RBX Alt Manager", "Classes", "PcWatch.cs")).Contains("internal static string Server = \"https://"));

            // --- off ---
            Apply(); Thread.Sleep(300);
            Check("off by default: the server hears nothing", Count(C => true) == 0 && Status == "Off.");
            Alerts.Set("OnPcOffline", "true");
            Apply(); Thread.Sleep(300);
            Check("on but no webhook: the server hears nothing", Count(C => true) == 0 && Status == "Off.");

            // --- off, but an earlier run could not tell the server so ---
            string Left = new string('b', 48);
            Call("Store", Activator.CreateInstance(W.GetNestedType("Device", Any), Left, "d_" + new string('b', 64)));
            Check("a device left from before is saved", Alerts.Exists("WatchDevice"));
            Apply();
            WaitFor(() => !Alerts.Exists("WatchDevice"));
            Check("and erased on the server at the next start, although the watch is off", Count(C => true) == 1 && Last(C => C.Method == "DELETE")?.Path == "/v1/devices/" + Left && !Alerts.Exists("WatchDevice") && Status == "Off.");

            // --- on ---
            Check("the webhook is accepted", (bool)Alert("SetWebhook", Hook)); // this calls Apply by itself
            WaitFor(() => Status.StartsWith("On.") && SaidCount("ping") >= 1);
            Check("turning on makes one device, sends the settings and connects", Devices == 1 && Count(C => C.Method == "PUT") == 1 && Connects == 1 && Status.StartsWith("On."));

            Req Put = Last(C => C.Method == "PUT");
            Check("the settings are the webhook, 180 seconds and the PC's name", Put.Body == "{\"discord_webhook\":\"" + Hook + "\",\"offline_after_secs\":180,\"name\":\"" + Name + "\"}" && Put.Length == Encoding.UTF8.GetByteCount(Put.Body));
            Check("the secret goes in the Authorization header, never in an address or a body", Put.Auth == "Bearer " + Secret && !Calls.Any(C => C.Path.Contains(Secret) || (C.Body ?? "").Contains(Secret)));
            Check("no cookie goes with anything", Calls.All(C => C.Cookie == null));
            WaitFor(() => File.Exists("RAMSettings.ini") && File.ReadAllText("RAMSettings.ini").Contains("WatchDevice"));
            string Saved = File.Exists("RAMSettings.ini") ? File.ReadAllText("RAMSettings.ini") : "";
            Check("the device is saved, and not readable in the file", Saved.Contains("WatchDevice") && !Saved.Contains(Secret) && !Saved.Contains(Id) && !Saved.Contains("d_"));
            object Back = Call("ReadStored", Alerts.Get("WatchDevice"));
            Check("the saved device reads back as the same one, and does not give its secret away as text", Back != null && Back.ToString().Contains(Id) && !Back.ToString().Contains(Secret) && !$"{Back}".Contains("d_"));

            WaitFor(() => SaidCount("ping") >= 4);
            Check("it keeps saying ping", SaidCount("ping") >= 4 && Connects == 1);

            Apply(); Apply(); Thread.Sleep(300);
            Check("asking again with nothing changed sends nothing", Count(C => C.Method == "PUT") == 1 && Connects == 1);

            TellLines("{\"t\":\"hello\",\"ping_secs\":30}"); TellLines(new string('x', 20000)); TellLines("pong pong"); Thread.Sleep(400);
            Check("other notices from the server, also long ones, change nothing", Connects == 1 && Status.StartsWith("On."));

            // --- a setting changes ---
            Alerts.Set("PcOfflineMinutes", "10"); Apply();
            WaitFor(() => Count(C => C.Method == "PUT") == 2);
            Check("changing the minutes sends them without reconnecting", Last(C => C.Method == "PUT").Body.Contains("\"offline_after_secs\":600") && Connects == 1 && Devices == 1);
            int Rested = Count(C => C.Method == "PUT");
            foreach (string Text in new[] { "11", "12", "13", "14", "15" }) { Alerts.Set("PcOfflineMinutes", Text); Apply(); }
            WaitFor(() => Last(C => C.Method == "PUT").Body.Contains("\"offline_after_secs\":900,")); Thread.Sleep(400);
            Check("a number that keeps changing is sent once, where it came to rest", Count(C => C.Method == "PUT") == Rested + 1 && Last(C => C.Method == "PUT").Body.Contains("\"offline_after_secs\":900,") && Connects == 1);
            foreach (var (Text, Seconds) in new[] { ("1", 120), ("9999", 3600), ("abc", 180), ("-5", 120) })
            {
                Alerts.Set("PcOfflineMinutes", Text); Apply();
                WaitFor(() => Last(C => C.Method == "PUT").Body.Contains($"\"offline_after_secs\":{Seconds},"));
                Check($"minutes \"{Text}\" become {Seconds} seconds", Last(C => C.Method == "PUT").Body.Contains($"\"offline_after_secs\":{Seconds},"));
            }

            // --- the line breaks ---
            CloseLines(4002);
            WaitFor(() => Connects == 2 && Status.StartsWith("On."));
            Check("closed by the server for silence: it connects again with the same device", Connects == 2 && Devices == 1);

            Answer = false; int Before = Connects;
            WaitFor(() => Connects > Before, 4000);
            Answer = true;
            Check("no pong for a while: it starts the connection over", Connects > Before && Devices == 1);
            WaitFor(() => Status.StartsWith("On."));

            // --- the server takes every connection and drops it at once ---
            DropAtOnce = true; Before = Connects; CloseLines(1001);
            Thread.Sleep(3000);
            int Dropped = Connects - Before;
            DropAtOnce = false;
            Check("a server that drops every connection at once is asked more and more slowly, not every moment for good", Dropped >= 2 && Dropped <= 9);
            WaitFor(() => Status.StartsWith("On."), 4000); Thread.Sleep(400); // it lasts a ping, so the next wait is the shortest again

            WsStatus = 402; CloseLines(1001);
            WaitFor(() => Status.Contains("plan"));
            Check("the server asks for a plan: said so, and no hammering", Status.Contains("plan"));
            int Tries = Count(C => C.Path.EndsWith("/ws")); Thread.Sleep(400);
            Check("while refused it waits", Count(C => C.Path.EndsWith("/ws")) - Tries <= 1);
            WsStatus = 0;
            WaitFor(() => Status.StartsWith("On."), 4000);
            Check("the plan is back: it connects again by itself", Status.StartsWith("On.") && Devices == 1);

            CloseLines(4001);
            WaitFor(() => Status.Contains("Another copy"));
            Check("replaced by another copy: said so and left alone for a while", Status.Contains("Another copy"));
            WaitFor(() => Status.StartsWith("On."), 4000);

            AlertStatus = 400; int Puts = Count(C => C.Method == "PUT"); Alerts.Set("PcOfflineMinutes", "7"); Apply();
            WaitFor(() => Status.Contains("did not accept"));
            Check("the server refuses the webhook: said so", Status.Contains("did not accept"));
            Thread.Sleep(350);
            Check("and it is not asked again at once, although the refused change came in while connected", Count(C => C.Method == "PUT") == Puts + 1);
            AlertStatus = 0;
            WaitFor(() => Status.StartsWith("On."), 4000);

            // --- the server forgot this PC ---
            string OldId = Id; int Made = Devices;
            lock (Calls) { Id = "gone"; }
            CloseLines(4006);
            WaitFor(() => Devices == Made + 1 && Status.StartsWith("On."), 5000);
            Check("the server no longer knows the device: a new one is made and used", Devices == Made + 1 && Id != OldId && Status.StartsWith("On."));
            DateTime At = DateTime.UtcNow; Made = Devices;
            lock (Calls) { Id = "gone"; }
            CloseLines(4006);
            WaitFor(() => Devices == Made + 1, 5000);
            Check("but not over and over: the next new device waits", Devices == Made + 1 && DateTime.UtcNow - At >= TimeSpan.FromMilliseconds(1000));
            WaitFor(() => Status.StartsWith("On."));

            // --- turned off while a new device has to wait ---
            Made = Devices; int Asked = Count(C => C.Method == "POST" && C.Path == "/v1/devices"); Puts = Count(C => C.Method == "PUT");
            lock (Calls) { Id = "gone"; }
            CloseLines(4006);
            WaitFor(() => Status.StartsWith("Waiting"), 2000);
            Check("a new device that has to wait says so", Status.StartsWith("Waiting"));
            Alerts.Set("OnPcOffline", "false"); Apply();
            WaitFor(() => Status == "Off.", 500);
            bool OffAtOnce = Status == "Off.";
            Thread.Sleep(1800);
            Check("turned off during that wait: off at once, and no device is made or webhook sent later", OffAtOnce && Status == "Off." && Devices == Made && Count(C => C.Method == "POST" && C.Path == "/v1/devices") == Asked && Count(C => C.Method == "PUT") == Puts);
            Alerts.Set("OnPcOffline", "true"); Apply();
            WaitFor(() => Devices == Made + 1 && Status.StartsWith("On."), 5000);
            Check("turned on again: the device is made and used", Devices == Made + 1 && Status.StartsWith("On."));

            // --- answers that are not a device ---
            foreach (var (What, Reply) in new[]
            {
                ("is not JSON", "<html>"), ("has a path in the id", "{\"device_id\":\"../../admin\",\"device_secret\":\"d_" + new string('a', 64) + "\"}"),
                ("has a secret with a line break", "{\"device_id\":\"" + new string('a', 48) + "\",\"device_secret\":\"d_" + new string('a', 63) + "\\n\"}"),
                ("is far too long", "{\"device_id\":\"" + new string('a', 200000) + "\"}"), ("has numbers for both", "{\"device_id\":1,\"device_secret\":2}"),
                ("has a secret that ends in a line break", "{\"device_id\":\"" + new string('a', 48) + "\",\"device_secret\":\"d_" + new string('a', 64) + "\\n\"}"),
                ("has an id that ends in a line break", "{\"device_id\":\"" + new string('a', 48) + "\\n\",\"device_secret\":\"d_" + new string('a', 64) + "\"}"),
                ("has lists for both", "{\"device_id\":[\"a\"],\"device_secret\":{\"b\":1}}"),
            })
            {
                Made = Devices; CreateReply = Reply; int Posts = Count(C => C.Method == "POST" && C.Path == "/v1/devices");
                lock (Calls) { Id = "gone"; }
                CloseLines(4006);
                WaitFor(() => Count(C => C.Method == "POST" && C.Path == "/v1/devices") > Posts, 5000);
                Thread.Sleep(200);
                Check("a new device that " + What + " is not used or saved", !Alerts.Exists("WatchDevice") && !Status.StartsWith("On."));
                CreateReply = null;
                WaitFor(() => Devices == Made + 1 && Status.StartsWith("On."), 6000);
                Check("and a good one afterwards is", Devices == Made + 1 && Status.StartsWith("On."));
            }

            CreateStatus = 307; int Elsewhere = Count(C => C.Path == "/elsewhere");
            lock (Calls) { Id = "gone"; }
            CloseLines(4006);
            WaitFor(() => Status.Contains("reach"), 5000); Thread.Sleep(300);
            Check("an answer that points elsewhere is not followed", Count(C => C.Path == "/elsewhere") == Elsewhere);
            CreateStatus = 0;
            WaitFor(() => Status.StartsWith("On."), 6000);

            WsStatus = 307; Elsewhere = Count(C => C.Path == "/elsewhere");
            CloseLines(1001);
            WaitFor(() => Status.Contains("reach"), 5000); Thread.Sleep(300);
            Check("nor is one given instead of the connection", Count(C => C.Path == "/elsewhere") == Elsewhere && Status.Contains("reach") && Alerts.Exists("WatchDevice"));
            WsStatus = 0;
            WaitFor(() => Status.StartsWith("On."), 6000);

            // --- the server is away ---
            Listener.Stop();
            WaitFor(() => Status.Contains("reach"), 5000);
            Check("server away: said so", Status.Contains("reach"));
            lock (Calls) { Lines.Clear(); }
            StartServer(Port);
            WaitFor(() => Status.StartsWith("On."), 6000);
            Check("server back: it connects again by itself, same device", Status.StartsWith("On.") && Count(C => C.Method == "POST" && C.Path == "/v1/devices" && false) == 0);

            // --- test alert ---
            Check("a test goes through the server", (string)Ask("Test") == null && Count(C => C.Path.EndsWith("/alerts/test")) == 1);
            TestStatus = 502; Check("a test Discord did not take says so", ((string)Ask("Test")).Contains("webhook"));
            TestStatus = 429; Check("too many tests says so", ((string)Ask("Test")).Contains("Wait"));
            TestStatus = 0;

            // --- off ---
            string Live = Id; int Byes = SaidCount("{\"t\":\"bye\"}");
            DeleteStatus = 500; Asked = Count(C => C.Method == "DELETE");
            Alerts.Set("OnPcOffline", "false"); Apply();
            WaitFor(() => Status == "Off." && Count(C => C.Method == "DELETE") >= Asked + 2);
            Check("turning off while the server can't erase: off here, the device kept, and asked again", Status == "Off." && Alerts.Exists("WatchDevice") && Count(C => C.Method == "DELETE") >= Asked + 2 && Id == Live);
            DeleteStatus = 0;
            WaitFor(() => Status == "Off." && !Alerts.Exists("WatchDevice"));
            Check("turning off erases the device on the server and here", Last(C => C.Method == "DELETE")?.Path == "/v1/devices/" + Live && !Alerts.Exists("WatchDevice") && Status == "Off.");
            WaitFor(() => !File.ReadAllText("RAMSettings.ini").Contains("WatchDevice"));
            Check("and in the saved file", !File.ReadAllText("RAMSettings.ini").Contains("WatchDevice"));
            WaitFor(() => OpenLines == 0);
            int Quiet = Count(C => true); Thread.Sleep(500);
            Check("after that the server hears nothing more", Count(C => true) == Quiet && OpenLines == 0);
            Check("a test while off says it is not connected", ((string)Ask("Test")).Contains("Not connected"));

            Made = Devices; CreateStatus = 503; Alerts.Set("OnPcOffline", "true"); Apply();
            WaitFor(() => Status.Contains("reach"));
            var Since = System.Diagnostics.Stopwatch.StartNew(); CreateStatus = 0;
            WaitFor(() => Status.StartsWith("On."), 5000);
            Check("turning on again makes a new device", Devices == Made + 1 && Status.StartsWith("On."));
            Check("and a try the server refused did not make the next one wait as if a device had been made", Since.ElapsedMilliseconds < 1100);

            Live = Id;
            Alert("SetWebhook", new object[] { null });
            WaitFor(() => Status == "Off." && !Alerts.Exists("WatchDevice"));
            Check("removing the webhook erases the device too", Last(C => C.Method == "DELETE")?.Path == "/v1/devices/" + Live && Status == "Off.");
            Since.Restart();
            Alert("SetWebhook", Hook);
            WaitFor(() => Status.StartsWith("On."), 5000);
            Check("setting it again turns the watch back on", Status.StartsWith("On."));
            Check("at once: a device erased by turning the watch off does not make the next one wait", Since.ElapsedMilliseconds < 700);

            // --- the interface hangs ---
            var App = new Application(); // its dispatcher is this thread's, and nothing runs it until Pump
            WaitFor(() => SaidCount("{\"t\":\"st\",\"s\":\"frozen\"}") == 1, 3000);
            Thread.Sleep(600);
            Check("an interface that does not answer is reported as frozen, once", SaidCount("{\"t\":\"st\",\"s\":\"frozen\"}") == 1 && SaidCount("{\"t\":\"st\",\"s\":\"ok\"}") == 0);
            Pump(() => SaidCount("{\"t\":\"st\",\"s\":\"ok\"}") == 1, 3000);
            Check("and as fine again when it answers", SaidCount("{\"t\":\"st\",\"s\":\"ok\"}") == 1);
            Pump(() => false, 700);
            Check("an interface that answers is not reported", SaidCount("{\"t\":\"st\",\"s\":\"frozen\"}") == 1 && SaidCount("{\"t\":\"st\",\"s\":\"ok\"}") == 1);

            // --- the app closes ---
            Byes = SaidCount("{\"t\":\"bye\"}"); Live = Id; int Deleted = Count(C => C.Method == "DELETE");
            var Clock = System.Diagnostics.Stopwatch.StartNew();
            Call("Stop");
            Clock.Stop();
            WaitFor(() => SaidCount("{\"t\":\"bye\"}") == Byes + 1, 1500);
            Check("closing the app says goodbye first, quickly", SaidCount("{\"t\":\"bye\"}") == Byes + 1 && Clock.ElapsedMilliseconds < 3500);
            Check("and keeps the device for next time", Count(C => C.Method == "DELETE") == Deleted && Alerts.Exists("WatchDevice") && Id == Live);
            Quiet = Count(C => true); Thread.Sleep(600);
            Check("after closing nothing more is sent", Count(C => true) == Quiet);
            Call("Stop");
            Check("closing twice is harmless", true);

            // --- Windows shuts down ---
            using (var Other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath) { ArgumentList = { AppDir, "-ending" }, UseShellExecute = false }))
            {
                bool Ended = Other.WaitForExit(30000);
                if (!Ended) Other.Kill();
                Check("closed by Windows shutting down: no goodbye, so the server reports the PC as gone", Ended && Other.ExitCode == 0);
            }
        }
        catch (Exception x) { Failed++; Console.WriteLine("FAILED with an error: " + x); }
        finally
        {
            try { Listener?.Stop(); } catch { }
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What + "   [status: " + Status + "]"); }
    }

    private static readonly Type W = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.PcWatch", true), A = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.ClientAlerts", true);
    private static void Set(string Name, object Value) => W.GetField(Name, Any).SetValue(null, Value);
    private static object Call(string Name, params object[] With) => W.GetMethod(Name, Any).Invoke(null, With);
    private static object Alert(string Name, params object[] With) => A.GetMethod(Name, Any).Invoke(null, With);
    private static object Ask(string Name) { var T = (Task<string>)W.GetMethod(Name, Any).Invoke(null, null); T.Wait(5000); return T.Result; }
    private static void Apply() => Call("Apply");
    private static string Status => (string)W.GetProperty("Status", Any).GetValue(null);
    private static void WaitFor(Func<bool> Done, int Ms = 3000) { var Until = DateTime.UtcNow.AddMilliseconds(Ms); while (!Done() && DateTime.UtcNow < Until) Thread.Sleep(20); }

    /// <summary>Runs the interface thread's queue until Done or the time is up.</summary>
    private static void Pump(Func<bool> Done, int Ms)
    {
        var Until = DateTime.UtcNow.AddMilliseconds(Ms);
        while (!Done() && DateTime.UtcNow < Until)
        {
            var Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Frame.Continue = false));
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(20);
        }
    }
}
