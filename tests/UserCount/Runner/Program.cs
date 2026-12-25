using RBX_Alt_Manager;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Checks for the anonymous user count. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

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

        return Run();
    }

    private sealed class Seen
    {
        public string Method, Url, Body, Type;
        public long? Length;
        public List<string> Headers;
    }

    private static readonly List<Seen> Sent = new List<Seen>();
    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMUserCountTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        try
        {
            AccountManager.IniSettings = new IniFile();
            AccountManager.General = AccountManager.IniSettings.Section("General");

            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Real = Static<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>("Send");

            Set("Send", (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)(async (Request, Token) =>
            {
                var One = new Seen
                {
                    Method = Request.Method.Method, Url = Request.RequestUri.AbsoluteUri, Body = await Request.Content.ReadAsStringAsync(),
                    Type = Request.Content.Headers.ContentType?.ToString(), Length = Request.Content.Headers.ContentLength,
                    Headers = Request.Headers.Select(H => H.Key).Concat(Request.Content.Headers.Select(H => H.Key)).ToList()
                };
                lock (Sent) Sent.Add(One);
                return Answer != null ? await Answer(Request, Token) : new HttpResponseMessage(HttpStatusCode.NoContent);
            }));
            Set("Wait", (Func<int, TimeSpan>)(N => TimeSpan.FromMilliseconds(40)));
            Set("Patience", TimeSpan.FromMilliseconds(300));

            string Server = (string)U.GetField("Server", Any).GetRawConstantValue();

            // --- what counts as an id ---
            Check("a made id is accepted", IsId(new string('a', 32)) && IsId("0123456789abcdef0123456789abcdef"));
            Check("wrong ids are refused", !IsId(null) && !IsId("") && !IsId(new string('a', 31)) && !IsId(new string('a', 33)) && !IsId(new string('A', 32)) && !IsId(new string('g', 32))
                && !IsId(new string('a', 31) + "\"") && !IsId(new string('a', 31) + "\u0661"));
            Check("the address is https and has no path of its own", Server.StartsWith("https://") && !Server.EndsWith("/") && new Uri(Server).AbsolutePath == "/");
            Check("the version is one the server accepts", Regex.IsMatch((string)U.GetProperty("VersionText", Any).GetValue(null), "^[A-Za-z0-9][A-Za-z0-9.-]{0,15}$"));

            // --- a build that is not a release never counts ---
            Check("a build from source is not counted", !Available);
            General.Set("CountMeAsUser", "true");
            General.Set("UserCountId", new string('b', 32));
            Start(); Thread.Sleep(250);
            Check("not available: nothing sent, and the number is kept for when a release runs again", Count == 0 && Id == null && General.Get("UserCountId") == new string('b', 32));
            General.Set("CountMeAsUser", "false"); Start();
            Check("not available and turned off: the number is forgotten", !General.Exists("UserCountId"));
            General.Set("CountMeAsUser", "true");

            // --- on ---
            Available = true;
            Start();
            string First = General.Get("UserCountId");
            Check("turning on makes a number", IsId(First) && Id == First);
            WaitFor(() => Count >= 3);
            Check("it keeps pinging", Count >= 3);

            Seen One; lock (Sent) One = Sent[0];
            Check("the ping is a POST to /v1/ping on our server", One.Method == "POST" && One.Url == Server + "/v1/ping");
            Check("the body is the number and the version and nothing else", One.Body == "{\"id\":\"" + First + "\",\"v\":\"" + U.GetProperty("VersionText", Any).GetValue(null) + "\"}");
            Check("the body says how long it is", One.Length == Encoding.UTF8.GetByteCount(One.Body) && One.Type.StartsWith("application/json"));
            Check("no sign-in or cookie goes with it", !One.Headers.Any(H => H.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || H.Equals("Authorization", StringComparison.OrdinalIgnoreCase)));

            Start();
            Check("starting again keeps the number", General.Get("UserCountId") == First && Id == First);

            General.Set("UserCountId", First.ToUpperInvariant() + "x");
            Start();
            string Second = General.Get("UserCountId");
            Check("a hand-edited number is replaced", IsId(Second) && Second != First);

            var Many = new HashSet<string>();
            for (int I = 0; I < 50; I++) { General.RemoveProperty("UserCountId"); Start(); Many.Add(General.Get("UserCountId")); }
            Check("every new number is different", Many.Count == 50 && Many.All(IsId));

            // --- only one loop at a time ---
            Set("Wait", (Func<int, TimeSpan>)(N => TimeSpan.FromMilliseconds(100)));
            for (int I = 0; I < 20; I++) Start();
            Thread.Sleep(150); Clear(); Thread.Sleep(1000);
            Check("starting many times leaves one loop", Count >= 5 && Count <= 12);
            Set("Wait", (Func<int, TimeSpan>)(N => TimeSpan.FromMilliseconds(40)));

            // --- the server misbehaves ---
            foreach (var (Name, Reply) in new (string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)[]
            {
                ("refuses (429)", (R, T) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)429))),
                ("fails (500)", (R, T) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(new string('x', 100000)) })),
                ("cannot be reached", (R, T) => throw new HttpRequestException("no route")),
                ("breaks off", (R, T) => throw new IOException("reset")),
                ("never answers", async (R, T) => { await Task.Delay(Timeout.Infinite, T); return null; }),
            })
            {
                Answer = Reply; Clear();
                WaitFor(() => Count >= 2, 3000);
                Check("pinging goes on when the server " + Name, Count >= 2);
            }
            Answer = null;

            // --- off ---
            General.Set("CountMeAsUser", "false");
            Call("SettingChanged");
            Thread.Sleep(150); Clear(); Thread.Sleep(400);
            Check("turning off stops it at once", Count == 0 && Id == null);
            Check("turning off forgets the number, also in the saved file", !General.Exists("UserCountId") && File.Exists("RAMSettings.ini") && !File.ReadAllText("RAMSettings.ini").Contains("UserCountId"));
            Call("PingOnce", CancellationToken.None); Thread.Sleep(100);
            Check("no ping while off, even when asked", Count == 0);

            General.Set("CountMeAsUser", "true");
            Call("SettingChanged");
            Check("turning on again makes a new number and saves it", IsId(General.Get("UserCountId")) && General.Get("UserCountId") != Second && File.ReadAllText("RAMSettings.ini").Contains(General.Get("UserCountId")));

            foreach (string Odd in new[] { "TRUE", "True" })
            {
                General.Set("CountMeAsUser", Odd); Start();
                Check($"\"{Odd}\" counts as on", Id != null);
            }
            foreach (string Odd in new[] { "yes", "1", "truee", "false", " " })
            {
                General.Set("CountMeAsUser", Odd); Start();
                Check($"\"{Odd}\" counts as off and nothing breaks", Id == null && !General.Exists("UserCountId"));
            }
            AccountManager.General = null; Start();
            Check("no settings yet: off and nothing breaks", Id == null);
            AccountManager.General = AccountManager.IniSettings.Section("General");

            // --- the request as it really goes out ---
            var Listener = new TcpListener(IPAddress.Loopback, 0);
            Listener.Start();
            int Port = ((IPEndPoint)Listener.LocalEndpoint).Port;
            string Raw = null; bool Closed = false;
            Task Serve = Task.Run(() =>
            {
                using TcpClient Client = Listener.AcceptTcpClient();
                Client.ReceiveTimeout = 3000;
                NetworkStream Stream = Client.GetStream();
                var Buffer = new byte[8192]; var Text = new StringBuilder();
                try { while (!Regex.IsMatch(Text.ToString(), "\r\n\r\n\\{.*\\}$", RegexOptions.Singleline)) { int N = Stream.Read(Buffer, 0, Buffer.Length); if (N <= 0) break; Text.Append(Encoding.ASCII.GetString(Buffer, 0, N)); } } catch (IOException) { }
                Raw = Text.ToString();
                byte[] Out = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nSet-Cookie: a=b\r\n\r\n"); // no "Connection: close": the app must hang up by itself
                Stream.Write(Out, 0, Out.Length);
                Client.ReceiveTimeout = 6000;
                try { Closed = Stream.Read(Buffer, 0, Buffer.Length) == 0; } catch (IOException) { } // still open: kept for a ping that is ten minutes away
            });
            Set("Send", (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)((Request, Token) => { Request.RequestUri = new Uri($"http://127.0.0.1:{Port}/v1/ping"); return Real(Request, Token); }));
            General.Set("CountMeAsUser", "true"); Set("Wait", (Func<int, TimeSpan>)(N => N == 0 ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromHours(1)));
            Start();
            Serve.Wait(12000);
            Raw ??= "";
            string Head = Raw.Split(new[] { "\r\n\r\n" }, 2, StringSplitOptions.None)[0];
            Check("on the wire: POST /v1/ping with the length given and not sent in pieces", Head.StartsWith("POST /v1/ping HTTP/1.1\r\n") && Regex.IsMatch(Head, "(?im)^Content-Length: \\d+\\r?$") && !Regex.IsMatch(Head, "(?i)Transfer-Encoding"));
            Check("on the wire: no cookie, sign-in or other id", !Regex.IsMatch(Head, "(?im)^(Cookie|Authorization|X-|Referer|Origin)"));
            Check("on the wire: the body is the number and the version only", Raw.EndsWith("{\"id\":\"" + General.Get("UserCountId") + "\",\"v\":\"" + U.GetProperty("VersionText", Any).GetValue(null) + "\"}"));
            Check("on the wire: the connection is closed soon after the ping, not kept open", Closed);
            Listener.Stop();

            // --- a reply that points somewhere else is not followed: the number would go there too ---
            var Trap = new TcpListener(IPAddress.Loopback, 0);
            Trap.Start();
            int TrapPort = ((IPEndPoint)Trap.LocalEndpoint).Port, Calls = 0;
            Task Lure = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        using TcpClient Client = Trap.AcceptTcpClient();
                        Interlocked.Increment(ref Calls);
                        Client.ReceiveTimeout = 3000;
                        NetworkStream Stream = Client.GetStream();
                        var Buffer = new byte[8192]; var Text = new StringBuilder();
                        try { while (!Regex.IsMatch(Text.ToString(), "\r\n\r\n\\{.*\\}$", RegexOptions.Singleline)) { int N = Stream.Read(Buffer, 0, Buffer.Length); if (N <= 0) break; Text.Append(Encoding.ASCII.GetString(Buffer, 0, N)); } } catch (IOException) { }
                        byte[] Out = Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{TrapPort}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        Stream.Write(Out, 0, Out.Length);
                    }
                }
                catch (SocketException) { } // stopped
            });
            Set("Send", (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)((Request, Token) => { Request.RequestUri = new Uri($"http://127.0.0.1:{TrapPort}/v1/ping"); return Real(Request, Token); }));
            Start();
            WaitFor(() => Volatile.Read(ref Calls) >= 1);
            Thread.Sleep(600);
            Check("on the wire: a reply that points elsewhere is not followed", Volatile.Read(ref Calls) == 1);
            Trap.Stop();
            Lure.Wait(3000);

            // --- a backup neither carries the number to another PC nor brings one here ---
            Type Backups = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.Backups", true);
            string Own = General.Get("UserCountId");
            AccountManager.SaveSettings();
            Check("a backup leaves the number out", IsId(Own) && !((string)Backups.GetMethod("PortableSettings", Any).Invoke(null, null)).Contains("UserCountId"));
            string Restored = (string)Backups.GetMethod("MergeSettings", Any).Invoke(null, new object[] { Encoding.UTF8.GetBytes("[General]\nCountMeAsUser=true\nUserCountId=" + new string('c', 32) + "\n") });
            Check("opening a backup keeps this PC's own number", Restored.Contains(Own) && !Restored.Contains(new string('c', 32)));

            General.Set("CountMeAsUser", "false"); Start();
        }
        catch (Exception x) { Failed++; Console.WriteLine("FAILED with an error: " + x); }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static readonly Type U = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.UserCount", true);
    private static IniSection General => AccountManager.General;
    private static T Static<T>(string Name) => (T)U.GetField(Name, Any).GetValue(null);
    private static void Set(string Name, object Value) => U.GetField(Name, Any).SetValue(null, Value);
    private static object Call(string Name, params object[] With) => U.GetMethod(Name, Any).Invoke(null, With);
    private static void Start() => Call("Start");
    private static bool IsId(string Text) => (bool)Call("IsId", Text);
    private static string Id => Static<string>("Id");
    private static bool Available { get => (bool)U.GetProperty("Available", Any).GetValue(null); set => U.GetProperty("Available", Any).SetValue(null, value); }
    private static int Count { get { lock (Sent) return Sent.Count; } }
    private static void Clear() { lock (Sent) Sent.Clear(); }
    private static void WaitFor(Func<bool> Done, int Ms = 3000) { var Until = DateTime.UtcNow.AddMilliseconds(Ms); while (!Done() && DateTime.UtcNow < Until) Thread.Sleep(20); }
}
