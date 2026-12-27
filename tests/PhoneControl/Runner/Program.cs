using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Checks for phone control. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;
    private static string Work, Root;
    private static HttpClient Http;

    private static readonly List<string> Launched = new List<string>(), Closed = new List<string>();
    private static readonly HashSet<string> Open = new HashSet<string>();
    private static string Refuse;
    private static volatile bool AllowAll = true;
    private static int Panics, ClosedAll;

    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        if (Args.Length > 1 && Args[1] == "qr") return Qr(Args[2]);
        if (Args.Length > 2 && Args[1] == "shots") ShotsInto = Args[2];
        if (Args.Length > 1 && Args[1] == "qrpng") return QrPicture(Args[2], Args[3]);

        return Run(Args.Length > 1 && Args[1] == "serve", Args.Length > 1 && int.TryParse(Args[1], out int Part) ? Part : 0);
    }

    // For checking a code with a real QR reader: prints it as rows of 0 and 1
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Qr(string Text)
    {
        bool[,] Code = (bool[,])typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.QrCode", true).GetMethod("Encode", Any).Invoke(null, new object[] { Text });

        for (int Y = 0; Y < Code.GetLength(0); Y++)
        {
            StringBuilder Row = new StringBuilder();

            for (int X = 0; X < Code.GetLength(1); X++) Row.Append(Code[Y, X] ? '1' : '0');

            Console.WriteLine(Row);
        }

        return 0;
    }

    // The code as the pairing window draws it, saved as a picture: for checking with a real QR reader
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int QrPicture(string Text, string SaveAs)
    {
        int Result = 1;

        Thread Drawing = new Thread(() =>
        {
            Assembly From = typeof(AccountManager).Assembly;
            bool[,] Code = (bool[,])From.GetType("RBX_Alt_Manager.Classes.QrCode", true).GetMethod("Encode", Any).Invoke(null, new object[] { Text });
            int Size = Code.GetLength(0), Scale = Math.Max(3, 270 / (Size + 8)), Whole = (Size + 8) * Scale;
            System.Windows.Media.Brush Picture = (System.Windows.Media.Brush)From.GetType("RBX_Alt_Manager.UI.PhonePairDialog", true).GetMethod("Draw", Any).Invoke(null, new object[] { Code, Size });
            System.Windows.Media.DrawingVisual Visual = new System.Windows.Media.DrawingVisual();

            using (System.Windows.Media.DrawingContext Pen = Visual.RenderOpen())
            {
                Pen.DrawRectangle(System.Windows.Media.Brushes.White, null, new System.Windows.Rect(0, 0, Whole, Whole));
                Pen.DrawRectangle(Picture, null, new System.Windows.Rect(4 * Scale, 4 * Scale, Size * Scale, Size * Scale));
            }

            System.Windows.Media.Imaging.RenderTargetBitmap Bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(Whole, Whole, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);

            Bitmap.Render(Visual);

            System.Windows.Media.Imaging.PngBitmapEncoder Encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();

            Encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Bitmap));

            using (FileStream To = File.Create(SaveAs)) Encoder.Save(To);

            Result = 0;
        });

        Drawing.SetApartmentState(ApartmentState.STA);
        Drawing.Start();
        Drawing.Join();

        return Result;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(bool Serve, int Part)
    {
        Work = Path.Combine(Path.GetTempPath(), "RAMPhoneTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        BasicConfigurator.Configure(LogManager.GetRepository(App), new MemoryAppender());

        Http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.Zero, // a connection for each request, so a closed one is never reused
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (a, b, c, d) => true }
        }) { Timeout = TimeSpan.FromSeconds(40) };

        try
        {
            AccountManager.LoadSettings();
            AccountManager.ListedAccounts = new List<Account>
            {
                new Account { Username = "Alpha", RobloxId = 1, SignInCookie = "COOKIE-SECRET-ONE", TrackerId = "111", Password = "PASSWORD-SECRET" },
                new Account { Username = "Bravo", RobloxId = 2, SignInCookie = "COOKIE-SECRET-TWO", TrackerId = "222" },
                new Account { Username = "Charlie", RobloxId = 3, SignInCookie = "COOKIE-SECRET-THREE", TrackerId = "333" }
            };

            LaunchPresets.Add(new LaunchPreset { Name = "Farm", Game = 1234, PlaceName = "Farm Game", JobId = "VIP:PRIVATE-LINK-SECRET", Accounts = { new PresetAccount { Id = 1, Username = "Alpha" }, new PresetAccount { Id = 2, Username = "Bravo" } } });
            LaunchPresets.Add(new LaunchPreset { Name = "Solo", Game = 5678, PlaceName = "Other Game", Accounts = { new PresetAccount { Id = 3, Username = "Charlie" } } });

            Hook("StartLaunch", new Func<List<Account>, long, string, string, string>((Accounts, Place, Job, Name) =>
            {
                if (Refuse != null) return Refuse;

                lock (Launched) Launched.Add($"{string.Join(",", Accounts.Select(Each => Each.Username))}>{Place}>{Job}>{Name}");

                return null;
            }));
            Hook("CloseOne", new Action<Account>(Who => { lock (Closed) Closed.Add(Who.Username); }));
            Hook("CloseAll", new Action(() => Interlocked.Increment(ref ClosedAll)));
            Hook("Panic", new Action(() => Interlocked.Increment(ref Panics)));
            Hook("OpenGames", new Func<HashSet<string>>(() => { lock (Open) return new HashSet<string>(Open); }));

            // A phone that hands in the right code is allowed at once, as if the user pressed Allow, except where a check says otherwise
            T("PhoneControl").GetEvent("Asked", Any).AddEventHandler(null, new Action(() => { if (AllowAll) Control("Allow"); }));

            if (Serve) return ServeForAPerson();
            if (ShotsInto != null) return Shots(ShotsInto);

            // In three parts that don't depend on each other, each with a port of its own, so they can run side by side. 0: all of them.
            if (Part <= 1) { Addresses(); Codes(); OffByDefault(); Pairing(); Allowing(); Limits(); }
            else TurnOn(48000 + Part * 100);

            if (Part == 0 || Part == 2) { Shown(); Commands(); Remote(); RemoteAttacks(); OneMessage(); ManyFigures(); LastPrinted(); }
            if (Part == 0 || Part == 3) { Requests(); AsAnApp(); Restart(); Firewall(); Backup(); }
        }
        finally
        {
            try { Control("Stop"); } catch { }

            Environment.CurrentDirectory = Path.GetTempPath();

            try { Directory.Delete(Work, true); } catch (IOException) { }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    // Keeps the server up with made-up accounts so the page can be looked at in a browser: Runner.exe <app folder> serve
    private static int ServeForAPerson()
    {
        MadeUpControl();
        lock (Open) Open.Add("222");

        Control("SetOn", true);

        Pair(out string Code);

        Console.WriteLine($"https://127.0.0.1:{Port}/#{Code}");
        Console.WriteLine("Press Enter to stop.");
        Console.Out.Flush();

        if (Console.ReadLine() == null) Thread.Sleep(Timeout.Infinite); // started without a keyboard: runs until it is ended


        return 0;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    #region Reaching into the app

    private static Type T(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static object Control(string Method, params object[] Args) => T("PhoneControl").GetMethods(Any).First(Each => Each.Name == Method && Each.GetParameters().Length == Args.Length).Invoke(null, Args);
    private static object Value(string Type, string Name) => T(Type).GetField(Name, Any) is FieldInfo Field ? Field.GetValue(null) : T(Type).GetProperty(Name, Any).GetValue(null);
    private static void Put(string Type, string Name, object To) => T(Type).GetField(Name, Any).SetValue(null, To);
    private static void Hook(string Name, Delegate To) => Put("PhoneApi", Name, To);
    private static object Server => Value("PhoneControl", "Server");
    private static int Port => (int)Server.GetType().GetProperty("Port").GetValue(Server);

    /// <summary>The server forgets who connected: every check starts with a clean slate for 127.0.0.1.</summary>
    private static void Pardon()
    {
        object Visitors = Server.GetType().GetField("Visitors", Any).GetValue(Server);

        lock (Visitors)
            foreach (object Each in ((IDictionary)Visitors).Values)
                foreach (string Field in new[] { "Connects", "Strikes" }) Each.GetType().GetField(Field).SetValue(Each, 0);

        lock (Visitors)
            foreach (object Each in ((IDictionary)Visitors).Values) Each.GetType().GetField("BlockedUntil").SetValue(Each, 0L);

        // The 10-second window for connecting starts again too: one that ended in the middle of a check would start the count over there
        lock (Visitors)
            foreach (object Each in ((IDictionary)Visitors).Values) Each.GetType().GetField("WindowStart").SetValue(Each, Environment.TickCount64);
    }

    /// <summary>The phones' count of commands in the last minute starts again.</summary>
    private static void Rested()
    {
        object Data = Value("PhoneControl", "Data");

        foreach (object Each in (IList)Data.GetType().GetField("Phones").GetValue(Data)) Each.GetType().GetField("Commands").SetValue(Each, 0);
    }

    private static IList Phones => (IList)Control("Phones");
    private static string PhoneId(int Index) => (string)Phones[Index].GetType().GetField("Id").GetValue(Phones[Index]);
    private static string PhoneName(int Index) => (string)Phones[Index].GetType().GetField("Name").GetValue(Phones[Index]);

    /// <summary>A new pairing address, and the code in it.</summary>
    private static string Pair(out string Code)
    {
        object[] Args = { null };
        string Address = (string)T("PhoneControl").GetMethod("BeginPairing", Any).Invoke(null, Args);

        Code = Address?.Substring(Address.IndexOf('#') + 1);

        // The tests reach it at 127.0.0.1 whatever this PC's network is
        return Address;
    }

    #endregion

    #region Talking to the server

    private sealed class Answer
    {
        public int Status;
        public string Text = string.Empty, Cookie, Cookies, Encoding, Policy, Tag;
        public JsonElement Json => JsonDocument.Parse(Text).RootElement;
    }

    private static Answer Ask(string Path, string Body = null, string Key = null, bool Mark = true, string Origin = "", string Host = null, bool Brotli = false, string Site = null, string Match = null, string Type = "application/json", string Waiting = null, string Agent = "Mozilla/5.0 (iPhone; CPU iPhone OS 19_0 like Mac OS X)")
    {
        using HttpRequestMessage Request = new HttpRequestMessage(Body == null ? HttpMethod.Get : HttpMethod.Post, Root + Path);

        if (Body != null) Request.Content = new StringContent(Body, Encoding.UTF8, Type);
        if (Mark) Request.Headers.TryAddWithoutValidation("X-Phone", "1");
        if (Key != null || Waiting != null) Request.Headers.TryAddWithoutValidation("Cookie", "other=1" + (Key != null ? "; __Host-ram=" + Key : string.Empty) + (Waiting != null ? "; __Host-ramw=" + Waiting : string.Empty));
        if (Origin == "" && Body != null) Origin = Root;
        if (!string.IsNullOrEmpty(Origin)) Request.Headers.TryAddWithoutValidation("Origin", Origin);
        if (Host != null) Request.Headers.Host = Host;
        if (Brotli) Request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
        if (Site != null) Request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", Site);
        if (Match != null) Request.Headers.TryAddWithoutValidation("If-None-Match", Match);

        Request.Headers.TryAddWithoutValidation("User-Agent", Agent);

        try
        {
            using HttpResponseMessage Response = Http.Send(Request);

            Answer Got = new Answer { Status = (int)Response.StatusCode };

            byte[] Bytes = Response.Content.ReadAsByteArrayAsync().Result;

            Got.Encoding = Response.Content.Headers.ContentEncoding.FirstOrDefault();

            if (Got.Encoding == "br")
            {
                using BrotliStream Small = new BrotliStream(new MemoryStream(Bytes), CompressionMode.Decompress);
                using MemoryStream Plain = new MemoryStream();

                Small.CopyTo(Plain);
                Bytes = Plain.ToArray();
            }

            Got.Text = Encoding.UTF8.GetString(Bytes);
            Got.Cookie = Response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string> Cookies) ? Cookies.First() : null;
            Got.Cookies = Cookies == null ? string.Empty : string.Join("\n", Cookies);
            Got.Policy = Response.Headers.TryGetValues("Content-Security-Policy", out IEnumerable<string> Policies) ? Policies.First() : null;
            Got.Tag = Response.Headers.ETag?.Tag;

            return Got;
        }
        catch (Exception x) when (x is HttpRequestException || x is IOException || x is AggregateException) { return new Answer { Status = 0, Text = x.GetBaseException().Message }; }
    }

    private static string KeyOf(Answer Paired) => Paired.Cookie?.Split(';')[0].Split('=')[1];

    /// <summary>Pairs a phone and returns its key.</summary>
    private static string NewPhone()
    {
        Pair(out string Code);

        return KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));
    }

    /// <summary>Sends bytes as they are over an encrypted connection and returns what comes back (empty when the server hangs up).</summary>
    private static string Raw(string Request, bool Encrypted = true, int WaitMs = 4000)
    {
        try
        {
            using TcpClient Client = new TcpClient();

            Client.Connect(IPAddress.Loopback, Port);
            Client.ReceiveTimeout = WaitMs;

            Stream Line = Client.GetStream();

            if (Encrypted)
            {
                SslStream Secure = new SslStream(Line, false, (a, b, c, d) => true);

                Secure.AuthenticateAsClient("127.0.0.1");
                Line = Secure;
            }

            byte[] Bytes = Encoding.Latin1.GetBytes(Request);

            Line.Write(Bytes, 0, Bytes.Length);
            Line.Flush();

            using MemoryStream Got = new MemoryStream();
            byte[] Buffer = new byte[4096];

            while (true)
            {
                int Read = Line.Read(Buffer, 0, Buffer.Length);

                if (Read <= 0) break;

                Got.Write(Buffer, 0, Read);

                if (Encoding.Latin1.GetString(Got.ToArray()).Contains("\r\n\r\n")) break;
            }

            return Encoding.Latin1.GetString(Got.ToArray());
        }
        catch (Exception x) when (x is IOException || x is SocketException || x is System.Security.Authentication.AuthenticationException) { return string.Empty; }
    }

    // Account Control with Alpha connected and Bravo not, and two saved scripts
    private static readonly List<string> RanCode = new List<string>(), Switched = new List<string>();
    private static bool MayRun = true;
    private static Func<string, bool, string> RealSwitchScript; // the app's own
    private static Func<List<Account>, string, int> RealRunCode;

    private static void MadeUpControl()
    {
        Type Of(string Name) => App.GetType("RBX_Alt_Manager.Hive." + Name, true);
        FieldInfo Field(string Type, string Name) => Of(Type).GetField(Name, Any);
        object Listed = Field("HiveServer", "Accounts").GetValue(null);

        void Fill()
        {
            foreach (Account Each in AccountManager.ListedAccounts.Take(2))
            {
                object Made = Activator.CreateInstance(Of("ControlledAccount"), Any, null, new object[] { Each }, null);

                if (Each.Username == "Alpha") { PropertyInfo Status = Of("ControlledAccount").GetProperty("IsOnline", Any); Status.SetValue(Made, true); }

                ((IList)Listed).Add(Made);
            }
        }

        Fill();

        RealSwitchScript ??= (Func<string, bool, string>)Value("PhoneApi", "SwitchScript");
        Hook("ScriptsAllowed", new Func<bool>(() => MayRun));
        Hook("SwitchControl", new Action<bool>(On => { lock (Switched) Switched.Add("control " + On); }));
        RealRunCode ??= (Func<List<Account>, string, int>)Value("PhoneApi", "RunCode");
        Hook("RunCode", new Func<List<Account>, string, int>((Accounts, Code) =>
        {
            int Online = Accounts.Count(Each => Each.Username == "Alpha");

            if (Online > 0) lock (RanCode) RanCode.Add($"{string.Join(",", Accounts.Select(Each => Each.Username))}>{Code}");

            return Online;
        }));
        Hook("SavedScripts", new Func<List<string>>(() => new List<string> { "Farm all", "Trade to main" }));
        Hook("SwitchScript", new Func<string, bool, string>((Name, On) => { lock (Switched) Switched.Add($"{Name} {On}"); return Name == "Trade to main" && On ? "It is running already." : null; }));

        Field("AppScripts", "LastLines").SetValue(null, new[] { "[Farm all] 12:01  Alpha is ready", "[Farm all] 12:02  waiting for Bravo" });
    }

    private static string Head(string Path = "/", string More = "") => $"GET {Path} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n{More}\r\n";

    #endregion

    private static void Addresses()
    {
        MethodInfo Allowed = T("PhoneControl").GetMethods(Any).First(Each => Each.Name == "IsAllowed" && Each.GetParameters().Length == 2);

        bool Is(string Address, bool Anywhere)
        {
            byte[] B = IPAddress.Parse(Address).GetAddressBytes();

            return (bool)Allowed.Invoke(null, new object[] { (uint)(B[0] << 24 | B[1] << 16 | B[2] << 8 | B[3]), Anywhere });
        }

        Check("the home network is let in", Is("192.168.1.20", false) && Is("10.0.0.5", false) && Is("172.16.0.1", false) && Is("172.31.255.255", false) && Is("127.0.0.1", false));
        Check("the internet is not let in", !Is("8.8.8.8", true) && !Is("172.32.0.1", true) && !Is("172.15.0.1", true) && !Is("192.169.0.1", true) && !Is("11.0.0.1", true) && !Is("100.128.0.1", true) && !Is("100.63.255.255", true) && !Is("0.0.0.0", true));
        Check("Tailscale is let in only with Anywhere", Is("100.64.0.1", true) && Is("100.127.255.254", true) && !Is("100.64.0.1", false) && !Is("100.100.100.100", false));

        MethodInfo Arrived = T("PhoneControl").GetMethods(Any).First(Each => Each.Name == "IsAllowed" && Each.GetParameters().Length == 3);

        bool From(string Address, string Reached, bool Anywhere)
        {
            byte[] B = IPAddress.Parse(Address).GetAddressBytes(), R = IPAddress.Parse(Reached).GetAddressBytes();

            return (bool)Arrived.Invoke(null, new object[] { (uint)(B[0] << 24 | B[1] << 16 | B[2] << 8 | B[3]), (uint)(R[0] << 24 | R[1] << 16 | R[2] << 8 | R[3]), Anywhere });
        }

        Check("a connection has to arrive through the right adapter", From("192.168.1.20", "192.168.1.5", false) && From("127.0.0.1", "127.0.0.1", false)
            && !From("100.64.0.9", "100.127.250.250", true) && !From("100.64.0.9", "192.168.1.5", true) && !From("192.168.1.20", "100.101.102.103", true) && !From("100.64.0.9", "100.101.102.103", false) && !From("100.64.0.9", "100.101.102.103", true) && !From("192.168.1.20", "8.8.4.4", true) && !From("8.8.8.8", "192.168.1.5", true));

        MethodInfo Own = T("PhoneHead").GetMethod("IsOwnAddress", Any);

        // Spans can't be passed through reflection: the same rule is checked through real requests in Requests()
        Check("the address rule is there", Own != null);
    }

    private static void Codes()
    {
        MethodInfo Encode = T("QrCode").GetMethod("Encode", Any);
        bool[,] Make(string Text) => (bool[,])Encode.Invoke(null, new object[] { Text });

        const string Address = "https://100.101.102.103:47823/#AAAAAAAAAAAAAAAAAAAAAA";
        bool[,] Code = Make(Address);

        Check("a pairing address fits a QR code", Code != null && Code.GetLength(0) == Code.GetLength(1) && Code.GetLength(0) == 33);
        Check("a text that is too long gives no code", Make(new string('x', 107)) == null && Make(new string('x', 106)) != null);
        Check("the smallest code is 21 squares", Make("hi").GetLength(0) == 21);

        bool Corner(bool[,] Of, int X, int Y)
        {
            for (int Row = 0; Row < 7; Row++)
                for (int Column = 0; Column < 7; Column++)
                {
                    int Ring = Math.Max(Math.Abs(Row - 3), Math.Abs(Column - 3));

                    if (Of[Y + Row, X + Column] != (Ring != 2)) return false;
                }

            return true;
        }

        Check("the three corner squares are drawn", Corner(Code, 0, 0) && Corner(Code, 26, 0) && Corner(Code, 0, 26));

        StringBuilder Text = new StringBuilder();

        foreach (bool Each in Code) Text.Append(Each ? '1' : '0');

        // This exact pattern was read back with a QR reader (zxing) when the code was written; a change here means the encoder changed
        Check("the code is the one that was read back with a real QR reader", Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Text.ToString()))) == KnownCode);
    }

    private const string KnownCode = "43D78A4CDBDD85D2F01B1CA74D7E468FD3C67BF747BD5823E41998769DA59532";

    private static void OffByDefault()
    {
        Control("Start");

        Check("it is off until it is turned on", !(bool)Value("PhoneControl", "On") && !(bool)Value("PhoneControl", "Running") && Server == null);
        Check("nothing is written while it is off", !File.Exists(Path.Combine(Work, "PhoneControl.dat")));
        Check("nothing is kept in memory while it is off", Value("PhoneControl", "Data") == null && Value("PhoneApi", "Secret") == null && Value("PhoneApi", "Page") == null);
        Check("no code can be made while it is off", Pair(out _) == null);

        Control("SetOn", true);

        Check("turning it on starts the server", (bool)Value("PhoneControl", "On") && (bool)Value("PhoneControl", "Running") && Server != null && Value("PhoneControl", "Problem") == null);

        Root = $"https://127.0.0.1:{Port}";

        byte[] Saved = File.ReadAllBytes(Path.Combine(Work, "PhoneControl.dat"));
        string AsText = Encoding.UTF8.GetString(Saved);

        Check("its file is encrypted", !AsText.Contains("Phones") && !AsText.Contains("Certificate") && !AsText.Contains("\"On\""));

        Control("SetOn", false);

        Check("turning it off stops the server and lets go of everything", !(bool)Value("PhoneControl", "Running") && Value("PhoneControl", "Data") == null && Value("PhoneApi", "Secret") == null && Value("PhoneApi", "Page") == null && Value("PhoneApi", "Lists") == null);
        Check("nothing listens while it is off", !CanConnect(int.Parse(Root.Split(':')[2])));

        Control("SetOn", true);

        Root = $"https://127.0.0.1:{Port}";
    }

    private static void TurnOn(int OnPort)
    {
        object Kept = Activator.CreateInstance(T("PhoneControl").GetNestedType("Saved", Any), true);

        Kept.GetType().GetField("Port").SetValue(Kept, OnPort);
        Control("Save", Kept);
        Control("Start");
        Control("SetOn", true);

        Root = $"https://127.0.0.1:{Port}";
    }

    #region As an app, with a trusted name

    private const string TrustedName = "my-pc.tail123.ts.net";
    private static byte[] TrustedPem;
    private static string TrustedProblem;
    private static bool TrustedSwitch;
    private static readonly HashSet<string> MadeSigners = new HashSet<string>(); // fingerprints

    private static Task<TAnswer> FakeAsk<TAnswer>(CancellationToken Cancel) => Task.FromResult((TAnswer)MakeAnswer());

    private static Type AnswerType => T("PhoneTailscale").GetNestedType("Answer", Any);
    private static object Of(object From, string Field) => From.GetType().GetField(Field).GetValue(From);

    private static object MakeAnswer(string Name = TrustedName)
    {
        object Made = Activator.CreateInstance(AnswerType, true);

        AnswerType.GetField("Name").SetValue(Made, Name);
        AnswerType.GetField("Problem").SetValue(Made, TrustedProblem);
        AnswerType.GetField("HttpsOff").SetValue(Made, TrustedSwitch);

        if (TrustedProblem == null) T("PhoneTailscale").GetMethod("Read", Any).Invoke(null, new object[] { (ReadOnlyMemory<byte>)TrustedPem, Made });

        return Made;
    }

    // What Tailscale gives: the PC's certificate, the one that signed it, then the key
    private static byte[] MakePem(string Name, DateTimeOffset Until)
    {
        using ECDsa RootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), CaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        System.Security.Cryptography.X509Certificates.CertificateRequest Root = new("CN=Phone test root", RootKey, HashAlgorithmName.SHA256), Ca = new("CN=Phone test signer", CaKey, HashAlgorithmName.SHA256), Own = new("CN=" + Name, Key, HashAlgorithmName.SHA256);

        Root.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        Ca.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));

        System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder Names = new();

        Names.AddDnsName(Name);
        Own.CertificateExtensions.Add(Names.Build());

        using System.Security.Cryptography.X509Certificates.X509Certificate2 Top = Root.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(500));
        using System.Security.Cryptography.X509Certificates.X509Certificate2 Bare = Ca.Create(Top, DateTimeOffset.UtcNow.AddDays(-20), DateTimeOffset.UtcNow.AddDays(400), RandomNumberGenerator.GetBytes(8));
        using System.Security.Cryptography.X509Certificates.X509Certificate2 Signer = System.Security.Cryptography.X509Certificates.ECDsaCertificateExtensions.CopyWithPrivateKey(Bare, CaKey);
        using System.Security.Cryptography.X509Certificates.X509Certificate2 Signed = Own.Create(Signer, DateTimeOffset.UtcNow.AddDays(-10), Until, RandomNumberGenerator.GetBytes(8));

        MadeSigners.Add(Signer.Thumbprint);

        return Encoding.ASCII.GetBytes(Signed.ExportCertificatePem() + "\n" + Signer.ExportCertificatePem() + "\n" + Key.ExportECPrivateKeyPem() + "\n");
    }

    /// <summary>Asks for a name like a browser does: the subject of the certificate it is shown, and the answer.</summary>
    private static (string Subject, string Text) AskAs(string Name, string Host)
    {
        using TcpClient Client = new TcpClient();

        Client.Connect(IPAddress.Loopback, Port);
        Client.ReceiveTimeout = 4000;

        string Subject = null;

        using SslStream Secure = new SslStream(Client.GetStream(), false, (a, Shown, c, d) => { Subject = Shown.Subject; return true; });

        Secure.AuthenticateAsClient(Name);
        Secure.Write(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {Host}\r\n\r\n"));

        byte[] Buffer = new byte[4096];
        int Read = Secure.Read(Buffer, 0, Buffer.Length);

        return (Subject, Encoding.ASCII.GetString(Buffer, 0, Read));
    }

    // .NET keeps the signers in the PC's list of certificates when it may (as administrator), else in this Windows account's:
    // only those made here are taken out again. The PC's comes first, because the account's list shows those too but can't remove them
    private static void ForgetSigners()
    {
        foreach (var Where in new[] { System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine, System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser })
        {
            using System.Security.Cryptography.X509Certificates.X509Store Kept = new(System.Security.Cryptography.X509Certificates.StoreName.CertificateAuthority, Where);

            try { Kept.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite); }
            catch (System.Security.Cryptography.CryptographicException) when (Where == System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine) { continue; } // not an administrator, so nothing was put there

            foreach (System.Security.Cryptography.X509Certificates.X509Certificate2 Each in Kept.Certificates.Where(Each => MadeSigners.Contains(Each.Thumbprint)).ToList()) Kept.Remove(Each);
        }
    }

    private static object[] LookTrusted()
    {
        object[] Seen = { false, null, null, false };

        T("PhoneControl").GetMethod("LookTrusted", Any).Invoke(null, Seen);

        return Seen;
    }

    private static void AsAnApp()
    {
        Pardon();

        // The files a phone installs it with
        Answer Described = Ask("/app.webmanifest", Mark: false), Icon = Ask("/icon-512.png", Mark: false);

        Check("the app's description is served to a phone without a key", Described.Status == 200 && Described.Json.GetProperty("display").GetString() == "standalone" && Described.Json.GetProperty("start_url").GetString() == "/" && Described.Json.GetProperty("icons").GetArrayLength() == 3);
        Check("each icon it names is there", Described.Json.GetProperty("icons").EnumerateArray().All(Each => Ask(Each.GetProperty("src").GetString(), Mark: false) is { Status: 200 } Got && Got.Text.Contains("PNG")));
        Check("the page names the description and may load it", Ask("/").Text.Contains("rel=\"manifest\" href=\"/app.webmanifest\"") && Ask("/").Policy.Contains("manifest-src 'self'"));
        Check("nothing can be posted to them", Ask("/app.webmanifest", "{}").Status != 200);

        Pardon();

        // What Tailscale says about this PC
        object Status(string Json) => T("PhoneTailscale").GetMethod("ReadStatus", Any).Invoke(null, new object[] { (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(Json) });

        object On = Status("{\"BackendState\":\"Running\",\"Self\":{\"DNSName\":\"My-PC.tail123.ts.net.\"},\"CertDomains\":[\"my-pc.tail123.ts.net\"]}"), Off = Status("{\"BackendState\":\"Running\",\"Self\":{\"DNSName\":\"my-pc.tail123.ts.net.\"},\"CertDomains\":null}");

        Check("this PC's name is read from Tailscale", (string)Of(On, "Name") == TrustedName && Of(On, "Problem") == null);
        Check("certificates that are not turned on yet are noticed", (bool)Of(Off, "HttpsOff") && Of(Off, "Problem") != null);
        Check("so is Tailscale being signed out", Of(Status("{\"BackendState\":\"NeedsLogin\"}"), "Problem") != null && !(bool)Of(Status("{\"BackendState\":\"NeedsLogin\"}"), "HttpsOff"));

        bool Name(string Text) => (bool)T("PhoneTailscale").GetMethod("IsName", Any).Invoke(null, new object[] { Text });

        Check("only a plain name of Tailscale's is used", Name(TrustedName) && !Name("my-pc.evil.com") && !Name("--serve-demo.a.ts.net") && !Name("a b.tail.ts.net") && !Name("a.tail.ts.net\n") && !Name("a\".tail.ts.net") && !Name(null) && !Name("ts.net"));

        // A program that hangs is ended, by the time limit and when phone control is turned off
        (string Error, double Seconds, bool Cancelled) Hang(double Longest, double CancelAfter)
        {
            using CancellationTokenSource Off = new CancellationTokenSource(TimeSpan.FromSeconds(CancelAfter));
            Stopwatch Took = Stopwatch.StartNew();
            Task Running = (Task)T("PhoneTailscale").GetMethod("Run", Any).Invoke(null, new object[] { Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 20 127.0.0.1", TimeSpan.FromSeconds(Longest), Off.Token });

            try { Running.Wait(); }
            catch (AggregateException x) when (x.InnerException is OperationCanceledException) { return (null, Took.Elapsed.TotalSeconds, true); }

            return ((string)Of(Running.GetType().GetProperty("Result").GetValue(Running), "Item3"), Took.Elapsed.TotalSeconds, false);
        }

        (string Error, double Seconds, bool Cancelled) Slow = Hang(1, 60), Ended = Hang(60, 1);

        Check("a Tailscale that hangs is given up on", Slow.Error == "it took too long" && Slow.Seconds < 5);
        Check("and is ended when phone control is turned off", Ended.Cancelled && Ended.Seconds < 5);

        // Certificates that must not be used
        TrustedPem = MakePem("other.tail123.ts.net", DateTimeOffset.UtcNow.AddDays(80));
        Check("a certificate for another name is not used", Of(MakeAnswer(), "Certificate") == null && Of(MakeAnswer(), "Problem") != null);
        TrustedPem = MakePem(TrustedName, DateTimeOffset.UtcNow.AddDays(-1));
        Check("nor one that has run out", Of(MakeAnswer(), "Certificate") == null);

        // Turned on, while certificates are still off at Tailscale
        System.Reflection.FieldInfo Hook = T("PhoneTailscale").GetField("Ask", Any);
        object Real = Hook.GetValue(null);

        Hook.SetValue(null, typeof(Runner).GetMethod("FakeAsk", Any).MakeGenericMethod(AnswerType).CreateDelegate(Hook.FieldType));

        try
        {
            // While it is on the home network: with Anywhere, a PC without Tailscale has no address to pair a phone at
            string Key = NewPhone() ?? string.Empty;

            Check("a phone is paired before Tailscale comes into it", Key.Length > 0);
            Pardon();

            TrustedPem = MakePem(TrustedName, DateTimeOffset.UtcNow.AddDays(80));
            TrustedProblem = "One step left";
            TrustedSwitch = true;

            Control("SetTrusted", true);

            Check("without Anywhere, Tailscale is not asked", Value("PhoneControl", "Naming") == null);

            Control("SetAnywhere", true);

            Check("the user is told what is left to do", WaitFor(() => LookTrusted() is object[] Now && (bool)Now[0] && Now[1] == null && (string)Now[2] == "One step left" && (bool)Now[3], 3000));
            Check("a name that is not set up is refused", AskAs(TrustedName, $"{TrustedName}:{Port}").Text.StartsWith("HTTP/1.1 400"));

            TrustedProblem = null;
            TrustedSwitch = false;

            Control("SetTrusted", true); // looks again at once

            Check("the name is used as soon as there is a certificate", WaitFor(() => (string)LookTrusted()[1] == TrustedName && LookTrusted()[2] == null, 5000));

            (string Subject, string Text) ByName = AskAs(TrustedName, $"{TrustedName}:{Port}"), ByAddress = AskAs("127.0.0.1", $"127.0.0.1:{Port}");

            Check("asked by name, the trusted certificate is shown", ByName.Subject == "CN=" + TrustedName && ByName.Text.StartsWith("HTTP/1.1 200"));

            // Windows sends it along only when it trusts the end of the chain, which a made-up one is not: checked with a real certificate by hand
            object Tls = Of(Server.GetType().GetField("Named", Any).GetValue(Server), "Tls");

            Check("the one that signed it is handed to Windows to send along", ((SslServerAuthenticationOptions)Tls).ServerCertificateContext.IntermediateCertificates.Any(Each => Each.Subject == "CN=Phone test signer"));
            Check("asked by address, the app's own still is", ByAddress.Subject == "CN=Phone control" && ByAddress.Text.StartsWith("HTTP/1.1 200"));
            Check("no other name or port is accepted", AskAs(TrustedName, $"evil.tail123.ts.net:{Port}").Text.StartsWith("HTTP/1.1 400") && AskAs(TrustedName, TrustedName).Text.StartsWith("HTTP/1.1 400") && AskAs(TrustedName, $"{TrustedName}:1").Text.StartsWith("HTTP/1.1 400") && AskAs(TrustedName, $"{TrustedName}.evil.com:{Port}").Text.StartsWith("HTTP/1.1 400"));

            Pardon();

            if (T("PhoneControl").GetMethod("LocalAddress", Any).Invoke(null, new object[] { true }) != null) // only on a PC with Tailscale
            {
                string Shown = Pair(out string Code);

                Check("the QR code holds the trusted name", Shown == $"https://{TrustedName}:{Port}/#{Code}");
                Control("EndPairing");
            }
            else Console.WriteLine("Skipped: the QR code's trusted name (no Tailscale on this PC)");

            Check("a phone's commands work by name, from the page at that name only", RawAs(Key, $"https://{TrustedName}:{Port}").StartsWith("HTTP/1.1 409") && RawAs(Key, $"https://127.0.0.1:{Port}").StartsWith("HTTP/1.1 403"));

            Pardon();

            // Renewed
            object Before = Value("PhoneControl", "Server").GetType().GetField("Named", Any).GetValue(Server);

            Control("SetTrusted", true);
            Thread.Sleep(500);

            Check("the same certificate is not taken again", ReferenceEquals(Before, Server.GetType().GetField("Named", Any).GetValue(Server)));

            TrustedPem = MakePem(TrustedName, DateTimeOffset.UtcNow.AddDays(85));
            Control("SetTrusted", true);

            Check("a renewed one replaces it while the server runs", WaitFor(() => !ReferenceEquals(Before, Server.GetType().GetField("Named", Any).GetValue(Server)), 5000) && AskAs(TrustedName, $"{TrustedName}:{Port}").Text.StartsWith("HTTP/1.1 200"));

            // Renewing fails: the earlier certificate goes on working, and the user is told
            TrustedProblem = "no luck";
            Control("SetTrusted", true);

            Check("when renewing fails, the name goes on working and the user is told", WaitFor(() => (string)LookTrusted()[2] == "no luck", 3000) && (string)LookTrusted()[1] == TrustedName);

            TrustedProblem = null;

            Control("SetTrusted", false);

            Check("turned off, the name is refused again and the address still works", LookTrusted()[1] == null && AskAs(TrustedName, $"{TrustedName}:{Port}").Text.StartsWith("HTTP/1.1 400") && AskAs("127.0.0.1", $"127.0.0.1:{Port}").Text.StartsWith("HTTP/1.1 200"));

            Control("SetTrusted", true);
            WaitFor(() => LookTrusted()[1] != null, 5000);
            Control("SetOn", false);

            Check("nothing of it is left while phone control is off", Value("PhoneControl", "Naming") == null && Server == null);

            Control("SetOn", true);
            Root = $"https://127.0.0.1:{Port}";

            Check("and it comes back by itself", WaitFor(() => (string)LookTrusted()[1] == TrustedName, 5000));
        }
        finally
        {
            Control("SetTrusted", false);
            Control("SetAnywhere", false);
            Hook.SetValue(null, Real);

            ForgetSigners();

            while (Phones.Count > 0) Control("Remove", PhoneId(0));
        }

        Pardon();
    }

    // A command that names nothing real, sent to the trusted name from a page at Origin
    private static string RawAs(string Key, string Origin)
    {
        const string Body = "{\"a\":\"AAAAAAAAAAE\"}";

        return Raw($"POST /api/close HTTP/1.1\r\nHost: {TrustedName}:{Port}\r\nOrigin: {Origin}\r\nX-Phone: 1\r\nContent-Type: application/json\r\nContent-Length: {Body.Length}\r\nCookie: __Host-ramw={Key}\r\n\r\n{Body}");
    }

    #endregion

    #region Pictures of the windows, for looking at them without starting the app: Runner.exe <app folder> shots <folder>

    private static string ShotsInto;

    private static void Pump(int Ms = 150)
    {
        Stopwatch Waited = Stopwatch.StartNew();

        while (Waited.ElapsedMilliseconds < Ms)
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Thread.Sleep(15);
        }
    }

    private static void Shot(System.Windows.Window Shown, string Name, bool AsItIs = false)
    {
        if (!AsItIs) Pump();

        Shown.UpdateLayout();

        System.Windows.FrameworkElement Root = (System.Windows.FrameworkElement)Shown.Content;

        Save(Root, (int)Math.Ceiling(Root.ActualWidth + Root.Margin.Left + Root.Margin.Right), (int)Math.Ceiling(Root.ActualHeight + Root.Margin.Top + Root.Margin.Bottom), Name);
    }

    private static void Save(System.Windows.Media.Visual Root, int Width, int Height, string Name)
    {
        System.Windows.Media.DrawingVisual Behind = new System.Windows.Media.DrawingVisual();

        using (System.Windows.Media.DrawingContext Pen = Behind.RenderOpen())
            Pen.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(32, 32, 32)), null, new System.Windows.Rect(0, 0, Width, Height));

        System.Windows.Media.Imaging.RenderTargetBitmap Bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(Width, Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);

        Bitmap.Render(Behind);
        Bitmap.Render(Root); // where it lies in its window, margin included

        System.Windows.Media.Imaging.PngBitmapEncoder Encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();

        Encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Bitmap));

        using FileStream To = File.Create(Path.Combine(ShotsInto, Name + ".png"));

        Encoder.Save(To);
        Console.WriteLine($"{Name}: {Width}x{Height}");
    }

    private static System.Windows.Window OpenWindow(string Type)
    {
        System.Windows.Window Made = (System.Windows.Window)Activator.CreateInstance(App.GetType("RBX_Alt_Manager.UI." + Type, true), true);

        Made.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        Made.Left = -20000;
        Made.ShowActivated = false;
        Made.Show();

        return Made;
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int RegLoadAppKey(string File, out IntPtr Key, int Access, int Options, int Reserved);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern int RegOverridePredefKey(IntPtr Key, IntPtr With);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr Key);

    /// <summary>Does something with a throw-away registry in the place of this user's own. False, with nothing done, when that can't be had.</summary>
    private static bool WithOwnRegistry(Action Do)
    {
        IntPtr User = unchecked((IntPtr)(int)0x80000001);

        if (RegLoadAppKey(Path.GetFullPath($"user-{Guid.NewGuid():N}.hive"), out IntPtr Hive, 0xF003F, 1, 0) != 0) return false;

        try
        {
            if (RegOverridePredefKey(User, Hive) != 0) return false;

            using (Microsoft.Win32.RegistryKey Windows = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software"))
                if (Windows != null) return false; // still this user's own

            Do();

            return true;
        }
        finally { RegOverridePredefKey(User, IntPtr.Zero); RegCloseKey(Hive); }
    }

    private static int Shots(string Into)
    {
        int Result = 1;

        Thread Drawing = new Thread(() =>
        {
            Directory.CreateDirectory(Into);

            // As in the app: what is awaited on this thread comes back to it
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());

            System.Windows.Application Ours = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };

            App.GetType("RBX_Alt_Manager.UI.AppTheme", true).GetMethod("Apply", Any).Invoke(null, new object[] { Ours });

            System.Reflection.FieldInfo Hook = T("PhoneTailscale").GetField("Ask", Any);
            object Real = Hook.GetValue(null);

            Hook.SetValue(null, typeof(Runner).GetMethod("FakeAsk", Any).MakeGenericMethod(AnswerType).CreateDelegate(Hook.FieldType));
            TrustedPem = MakePem(TrustedName, DateTimeOffset.UtcNow.AddDays(80));
            TrustedProblem = "One step left";
            TrustedSwitch = true;

            try
            {
                Type Setup = App.GetType("RBX_Alt_Manager.UI.PhoneSetupDialog", true), Pages = Setup.GetNestedType("Page", Any);
                void Set(object On, string Field, object To) => On.GetType().GetField(Field, Any).SetValue(On, To);
                void Go(object On, string To) { Setup.GetMethod("Go", Any).Invoke(On, new object[] { Enum.Parse(Pages, To) }); }
                void Draw(object On) => Setup.GetMethod("Draw", Any).Invoke(On, null);
                void Pick(object On, string Radio) => ((System.Windows.Controls.RadioButton)Setup.GetField(Radio, Any).GetValue(On)).IsChecked = true;

                // Before anything is set up
                System.Windows.Window First = OpenWindow("PhoneSetupDialog");

                Shot(First, "1-where-nothing-chosen");
                Pick(First, "Far"); Pump(1500); Set(First, "TailscaleAsked", true); Set(First, "TailscaleReady", false); Draw(First);
                Shot(First, "2-where-tailscale-missing", true);
                Set(First, "TailscaleReady", true); Set(First, "TailscaleName", TrustedName); Draw(First);
                Shot(First, "3-where-anywhere-ready");
                Go(First, "TurnOn");
                Shot(First, "4-turn-on");
                Set(First, "Working", true); Draw(First);
                Shot(First, "5-turning-on");
                First.Close();

                TurnOn(48500);
                Control("SetAnywhere", true);

                System.Windows.Window Second = OpenWindow("PhoneSetupDialog");

                Set(Second, "TailscaleAsked", true); Set(Second, "TailscaleReady", true); Set(Second, "TailscaleName", TrustedName);
                Go(Second, "Trusted");
                Shot(Second, "6-trusted-offer");
                Set(Second, "TrustedBegun", true);
                Control("SetTrusted", true);
                WaitFor(() => { Pump(50); return (bool)LookTrusted()[3]; }, 3000);
                Draw(Second);
                Shot(Second, "7-trusted-needs-tailscale-switch");
                Go(Second, "Phone");
                Shot(Second, "8-add-phone");
                Set(Second, "Added", "Galaxy phone"); Go(Second, "Done");
                Shot(Second, "9-done");
                Second.Close();

                // The pairing window: the code, then a phone asking
                AllowAll = false;

                System.Windows.Window Pairing = OpenWindow("PhonePairDialog");

                Shot(Pairing, "10-pair-code");

                string Code = null;

                // The code is in the window's hands only; a new one for the made-up phone
                Pairing.Close();
                Pair(out Code);

                System.Windows.Window Asking = OpenWindow("PhonePairDialog");

                Asking.GetType().GetMethod("NewCode", Any); // it made its own code on opening; hand that one in
                Pump();

                Task<Answer> Sent = Task.Run(() => { Pair(out string Mine); return Ask("/api/pair", $"{{\"c\":\"{Mine}\"}}", Agent: "Mozilla/5.0 (Linux; Android 16; SM-G998B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Mobile Safari/537.36"); });

                WaitFor(() => { Pump(50); return Sent.IsCompleted; }, 5000);
                Asking.GetType().GetMethod("OnAsked", Any).Invoke(Asking, null);
                Pump(300);
                Shot(Asking, "11-pair-allow");
                Asking.Close();
                Control("Allow");

                // The section in Settings, once set up and before
                void Section(string Name)
                {
                    System.Windows.Controls.UserControl Settings = (System.Windows.Controls.UserControl)Activator.CreateInstance(App.GetType("RBX_Alt_Manager.UI.SettingsPage", true));
                    System.Windows.Window Holder = new System.Windows.Window { Content = Settings, Width = 860, Height = 1400, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, ShowActivated = false };

                    Holder.Show();
                    Pump();

                    System.Windows.Controls.TabControl Tabs = (System.Windows.Controls.TabControl)Settings.GetType().GetField("Tabs", Any).GetValue(Settings);

                    Tabs.SelectedItem = Tabs.Items.Cast<System.Windows.Controls.TabItem>().First(Each => (string)Each.Tag == "Alerts");
                    Pump(1500);

                    System.Windows.Controls.ScrollViewer Scroll = (System.Windows.Controls.ScrollViewer)((System.Windows.Controls.TabItem)Tabs.SelectedItem).Content;
                    System.Windows.Controls.StackPanel Body = (System.Windows.Controls.StackPanel)((System.Windows.Controls.Grid)Scroll.Content).Children[0];
                    System.Windows.FrameworkElement Card = (System.Windows.FrameworkElement)Body.Children[Body.Children.Count - 1], Title = (System.Windows.FrameworkElement)Body.Children[Body.Children.Count - 3];

                    Scroll.ScrollToBottom();
                    Pump(300);

                    System.Windows.Point At = Title.TranslatePoint(new System.Windows.Point(0, 0), Holder);
                    System.Windows.Media.DrawingVisual Part = new System.Windows.Media.DrawingVisual();
                    int Width = (int)Card.ActualWidth + 40, Height = (int)(Card.TranslatePoint(new System.Windows.Point(0, Card.ActualHeight), Holder).Y - At.Y) + 30;

                    using (System.Windows.Media.DrawingContext Pen = Part.RenderOpen())
                        Pen.DrawRectangle(new System.Windows.Media.VisualBrush((System.Windows.Media.Visual)Holder.Content) { Viewbox = new System.Windows.Rect(At.X - 20, At.Y - 15, Width, Height), ViewboxUnits = System.Windows.Media.BrushMappingMode.Absolute, Stretch = System.Windows.Media.Stretch.None }, null, new System.Windows.Rect(0, 0, Width, Height));

                    Save(Part, Width, Height, Name);
                    Holder.Close();
                }

                TrustedProblem = null; TrustedSwitch = false;
                Control("SetTrusted", true);
                WaitFor(() => { Pump(50); return LookTrusted()[1] != null; }, 4000);
                if (!WithOwnRegistry(() => Section("12-settings-set-up"))) throw new Exception("The throw-away registry could not be used"); // Settings may correct the start-up entry

                Control("SetOn", false);
                File.Delete(Path.Combine(Work, "PhoneControl.dat"));
                if (!WithOwnRegistry(() => Section("13-settings-first-time"))) throw new Exception("The throw-away registry could not be used");

                Result = 0;
            }
            catch (Exception x) { Console.WriteLine(x.InnerException ?? x); }
            finally
            {
                Hook.SetValue(null, Real);
                ForgetSigners();
            }
        });

        Drawing.SetApartmentState(ApartmentState.STA);
        Drawing.Start();
        Drawing.Join();

        return Result;
    }

    #endregion

    private static bool CanConnect(int OnPort)
    {
        try
        {
            using TcpClient Client = new TcpClient();

            return Client.ConnectAsync(IPAddress.Loopback, OnPort).Wait(1500) && Client.Connected;
        }
        catch (Exception x) when (x is SocketException || x is AggregateException) { return false; }
    }

    private static void Pairing()
    {
        Check("a phone without a key is refused", Ask("/api/s").Status == 401);
        Check("no code is out: pairing is refused", Ask("/api/pair", "{\"c\":\"AAAAAAAAAAAAAAAAAAAAAA\"}").Status == 403);

        string Address = Pair(out string Code);

        Check("the pairing address ends in a 22-letter code after #", Address != null && Address.StartsWith("https://") && Code.Length == 22 && Address.IndexOf('#') == Address.Length - 23);
        Check("the code is not sent as part of the address", !Address.Contains("?"));

        Pardon();

        Check("a wrong code is refused", Ask("/api/pair", "{\"c\":\"AAAAAAAAAAAAAAAAAAAAAA\"}").Status == 403);
        Check("a code of the wrong length is refused", Ask("/api/pair", "{\"c\":\"short\"}").Status == 403 && Ask("/api/pair", "{\"c\":\"" + new string('A', 60) + "\"}").Status == 403);
        Check("a request without a code is refused", Ask("/api/pair", "{}").Status == 400 && Ask("/api/pair", "{\"c\":5}").Status == 400 && Ask("/api/pair", "nonsense").Status == 400);

        Answer Paired = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}");

        Check("the right code pairs the phone, even after wrong tries", Paired.Status == 200 && Paired.Cookie != null && Phones.Count == 1);
        Check("the phone is named after what it is", PhoneName(0) == "iPhone");
        Check("its key is kept from the page and from other sites", Paired.Cookie.StartsWith("__Host-ramw=") && Paired.Cookie.Contains("HttpOnly") && Paired.Cookie.Contains("Secure") && Paired.Cookie.Contains("SameSite=Strict") && Paired.Cookie.Contains("Path=/") && !Paired.Cookie.Contains("Domain"));

        string Key = KeyOf(Paired);

        Check("the key is 32 random bytes", Key.Length == 43);
        Check("the key is not in the answer's text", !Paired.Text.Contains(Key));
        Check("a code works once", Ask("/api/pair", $"{{\"c\":\"{Code}\"}}").Status == 403 && Phones.Count == 1);
        Check("the paired phone is let in", Ask("/api/s", Key: Key).Status == 200);
        Check("a made-up key is refused", Ask("/api/s", Key: new string('A', 43)).Status == 401 && Ask("/api/s", Key: "x").Status == 401 && Ask("/api/s", Key: Key.Substring(0, 42) + (Key[42] == 'A' ? 'E' : 'A')).Status == 401);

        Pardon();

        // The file holds a fingerprint of the key, never the key
        object Data = Value("PhoneControl", "Data");
        IList Kept = (IList)Data.GetType().GetField("Phones").GetValue(Data);
        byte[] KeyBytes = System.Buffers.Text.Base64Url.DecodeFromChars(Key);
        byte[] Hash = (byte[])Kept[0].GetType().GetField("KeyHash").GetValue(Kept[0]);

        Check("the app keeps a fingerprint of the key, not the key", Hash.SequenceEqual(SHA256.HashData(KeyBytes)) && !Kept[0].GetType().GetFields(Any).Any(Each => Each.GetValue(Kept[0]) is byte[] Held && Held.SequenceEqual(KeyBytes)));

        // Run out
        Pair(out Code);
        Put("PhoneControl", "CodeUntil", Environment.TickCount64 - 1);

        Check("a code that has run out is refused", Ask("/api/pair", $"{{\"c\":\"{Code}\"}}").Status == 403 && Phones.Count == 1 && !(bool)Value("PhoneControl", "Pairing"));

        // Too many wrong tries end the code
        Pardon();
        Pair(out Code);

        for (int Try = 0; Try < 5; Try++) Ask("/api/pair", "{\"c\":\"AAAAAAAAAAAAAAAAAAAAAA\"}");

        // Somebody else's wrong tries must not keep the real phone from being paired; their address is counted against instead
        Answer AfterWrong = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Agent: "Mozilla/5.0 (iPad; CPU OS 19_0 like Mac OS X)");

        Check("wrong tries do not end the code for the real phone", AfterWrong.Status == 200 && Phones.Count == 2);

        Control("Remove", PhoneId(1));

        // A new code ends the one before
        Pardon();
        Pair(out string Old);
        Pair(out Code);

        Check("a new code ends the one before", Ask("/api/pair", $"{{\"c\":\"{Old}\"}}").Status == 403);

        Answer Second = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Agent: "Mozilla/5.0 (Linux; Android 16; Pixel 10)");

        Check("a second phone can be paired", Second.Status == 200 && Phones.Count == 2 && PhoneName(1) == "Android phone" && KeyOf(Second) != Key);

        // The same phone again: its old key goes
        Pair(out Code);

        Answer Again = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Key: Key);

        Check("pairing a phone again replaces its old key", Again.Status == 200 && Phones.Count == 2 && Ask("/api/s", Key: Key).Status == 401 && Ask("/api/s", Key: KeyOf(Again)).Status == 200);
        Check("and it keeps its name", PhoneName(0) == "Android phone" && PhoneName(1) == "iPhone");

        Pardon();

        // Removed in Settings
        string Gone = KeyOf(Second);

        Control("Remove", PhoneId(0));

        Check("a removed phone is refused at once", Phones.Count == 1 && Ask("/api/s", Key: Gone).Status == 401 && Ask("/api/close", "{\"all\":true}", Key: Gone).Status == 401 && ClosedAll == 0);
        Check("the other phone still works", Ask("/api/s", Key: KeyOf(Again)).Status == 200);

        Answer Refused = Ask("/api/s", Key: Gone);

        Check("a refused phone is told to drop its key", Refused.Cookie != null && Refused.Cookie.StartsWith("__Host-ram=;") && Refused.Cookie.Contains("Max-Age=0"));

        // A request without a key may be answered after a pairing's answer: it must not take the new key away
        Answer Keyless = Ask("/api/s");

        Check("a phone that sent no key is not told to drop one", Keyless.Status == 401 && Keyless.Cookie == null);

        // A phone that is waiting for news when it is removed
        string Waiting = KeyOf(Again);
        JsonElement Now = Ask("/api/s", Key: Waiting).Json;
        Task<Answer> Held = Task.Run(() => Ask($"/api/s?a={Now.GetProperty("a").GetString()}&c={Now.GetProperty("c").GetString()}&l={Now.GetProperty("l").GetString()}&w=1", Key: Waiting));

        Thread.Sleep(500);
        Control("Remove", PhoneId(0));

        Check("a phone removed while it waits is refused within moments", Held.Wait(4000) && Held.Result.Status == 401 && Phones.Count == 0);

        // Eight at most
        Pardon();

        for (int Index = 0; Index < 8; Index++) { NewPhone(); Pardon(); }

        Check("eight phones can be paired", Phones.Count == 8);
        Check("a ninth gets no code", Pair(out _) == null);

        while (Phones.Count > 0) Control("Remove", PhoneId(0));

        // Too many wrong keys shut the address out
        Pardon();

        for (int Try = 0; Try < 10; Try++) Ask("/api/s", Key: new string('B', 43));

        string Key2Code;

        Pair(out Key2Code);

        Check("ten wrong keys shut the address out", Ask("/api/pair", $"{{\"c\":\"{Key2Code}\"}}").Status == 0 && Ask("/").Status == 0 && Phones.Count == 0);

        Pardon();

        Check("and it is let in again afterwards", Ask("/").Status == 200);

        Control("EndPairing");
    }

    private static void Allowing()
    {
        Pardon();

        AllowAll = false;

        try
        {
            Pair(out string Code);

            Answer Handed = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Agent: "Mozilla/5.0 (Linux; Android 16; Pixel 10) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Mobile Safari/537.36");
            string Key = KeyOf(Handed), Number = Handed.Status == 200 ? Handed.Json.GetProperty("n").GetString() : null;

            Check("the right code alone does not pair a phone", Handed.Status == 200 && Key != null && Phones.Count == 0);
            Check("the phone is given a number to compare", Number != null && Number.Length == 4 && int.TryParse(Number, out int Shown) && Shown >= 1000);

            object[] Seen = { null, null, null, null };
            bool Waits = (bool)T("PhoneControl").GetMethod("Waiting", Any).Invoke(null, Seen);

            Check("the PC is shown what the phone is, its browser, where it comes from and the same number", Waits && (string)Seen[0] == "Android phone" && (string)Seen[1] == "Chrome" && (string)Seen[2] == "127.0.0.1" && (string)Seen[3] == Number);

            Check("the new key is kept apart from one the phone may already have", Handed.Cookie.StartsWith("__Host-ramw=") && Handed.Cookie.Contains("HttpOnly") && Handed.Cookie.Contains("Secure") && Handed.Cookie.Contains("SameSite=Strict"));

            Answer Early = Ask("/api/s", Waiting: Key);

            Check("until it is allowed, its key opens nothing", Early.Status == 202 && Early.Json.GetProperty("n").GetString() == Number && !Early.Text.Contains("Alpha") && Early.Cookie == null);
            Check("nor can it send commands", Ask("/api/panic", "{}", Waiting: Key).Status == 202 && Ask("/api/close", "{\"all\":true}", Waiting: Key).Status == 202 && Ask("/api/launch", "{}", Waiting: Key).Status == 202 && Ask("/api/bye", "{}", Waiting: Key).Status == 202 && Ask("/api/panic", "{}", Key: Key).Status == 401 && Panics == 0 && ClosedAll == 0);
            Check("another key is still refused while one waits", Ask("/api/s", Key: new string('C', 43)).Status == 401);

            Pardon();

            Thread.Sleep(300);

            Check("none of those did anything, and the wait is still on", Panics == 0 && ClosedAll == 0 && Ask("/api/s", Waiting: Key).Status == 202);

            Pardon();

            Check("allowing it at the PC pairs it", (bool)Control("Allow") && Phones.Count == 1 && PhoneName(0) == "Android phone");

            Answer Moved = Ask("/api/s", Waiting: Key);

            Check("its key then becomes the phone's own", Moved.Status == 200 && Moved.Cookie != null && Moved.Cookie.StartsWith("__Host-ram=" + Key + ";") && Ask("/api/s", Key: Key).Status == 200);
            Check("it can be allowed only once", !(bool)Control("Allow") && Phones.Count == 1);

            Control("Remove", PhoneId(0));

            // Turned away
            Pair(out Code);

            Key = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));

            Control("Refuse");

            Check("a phone that is turned away is not paired", !(bool)Control("Allow") && Phones.Count == 0 && Ask("/api/s", Waiting: Key).Status == 401 && Ask("/api/s", Key: Key).Status == 401);

            Pardon();

            // Nobody answers
            Pair(out Code);

            Key = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));

            object Request = Value("PhoneControl", "Asking");

            Request.GetType().GetField("Until").SetValue(Request, Environment.TickCount64 - 1);

            Check("a phone nobody answers in time is not paired", Ask("/api/s", Waiting: Key).Status == 401 && !(bool)Control("Allow") && Phones.Count == 0);

            Pardon();

            // A new code, or closing the window, turns a waiting phone away
            Pair(out Code);

            Key = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));

            Pair(out _);

            Check("showing a new code turns a waiting phone away", !(bool)Control("Allow") && Ask("/api/s", Waiting: Key).Status == 401 && Phones.Count == 0);

            Pardon();
            Pair(out Code);

            Key = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));

            Control("EndPairing");

            Check("closing the window turns a waiting phone away", !(bool)Control("Allow") && Ask("/api/s", Waiting: Key).Status == 401 && Phones.Count == 0);

            Pardon();

            // A paired phone that scans again keeps working with nothing lost until it is allowed
            AllowAll = true;

            string Old = NewPhone();

            AllowAll = false;

            // Turned away: the key it had before still works, as the browser still holds it
            Pair(out Code);

            string Tried = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Key: Old));

            Check("while a paired phone waits to be allowed again, it shows the number too", Ask("/api/s", Key: Old, Waiting: Tried).Status == 202 && Phones.Count == 1);

            Control("Refuse");

            Answer Kept2 = Ask("/api/s", Key: Old, Waiting: Tried);

            Check("a paired phone that is turned away keeps its old pairing", Kept2.Status == 200 && Kept2.Cookie == null && Phones.Count == 1 && Ask("/api/s", Waiting: Tried).Status == 401);

            Pardon();
            Pair(out Code);

            string Fresh = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Key: Old));

            Check("a phone that pairs again is not replaced before it is allowed", Phones.Count == 1 && Ask("/api/s", Key: Old, Waiting: Fresh).Status == 202);
            Check("once allowed, the new key takes the old one's place", (bool)Control("Allow") && Phones.Count == 1 && Ask("/api/s", Key: Old, Waiting: Fresh).Status == 200 && Ask("/api/s", Key: Fresh).Status == 200);

            Pardon();

            Check("and its old key is gone", Ask("/api/s", Key: Old).Status == 401);

            Pardon();

            // The waiting key is kept as long as a phone's own: a phone opened again much later still finds it
            Check("the waiting key is kept long enough for a phone that is opened later", Handed.Cookie.Contains("Max-Age=34560000"));

            // A phone whose old key no longer opens anything hands in the right code: it is not counted against, and the old key goes
            object Visitors = Server.GetType().GetField("Visitors", Any).GetValue(Server);
            int Strikes() { lock (Visitors) return ((IDictionary)Visitors).Values.Cast<object>().Sum(Each => (int)Each.GetType().GetField("Strikes").GetValue(Each)); }

            Pair(out Code);

            Answer Stale = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Key: Old);

            Check("a phone with a dead key that hands in the right code is not counted against", Stale.Status == 200 && Strikes() == 0);
            Check("and is told to drop the dead key", Stale.Cookies.Contains("__Host-ramw=") && Stale.Cookies.Contains("__Host-ram=; Max-Age=0"));

            // It scans yet another code before its allowed key has moved: both keys are set, so the allowed one is not lost
            string Second = KeyOf(Stale);

            Control("Allow");
            Pair(out Code);

            Answer Twice = Ask("/api/pair", $"{{\"c\":\"{Code}\"}}", Waiting: Second);

            Check("an allowed key is not lost when the phone scans again", Twice.Status == 200 && Twice.Cookies.Contains("__Host-ram=" + Second + ";") && Twice.Cookies.Contains("__Host-ramw=") && !Twice.Cookies.Contains("__Host-ramw=" + Second));

            Control("Refuse");

            Check("and still works when the new try is turned away", Ask("/api/s", Key: Second, Waiting: KeyOf(Twice)).Status == 200);

            foreach (object Each in Phones.Cast<object>().ToList()) if ((string)Each.GetType().GetField("Name").GetValue(Each) != PhoneName(0)) Control("Remove", (string)Each.GetType().GetField("Id").GetValue(Each));

            while (Phones.Count > 1) Control("Remove", PhoneId(1));

            Pardon();

            // Not used for 30 days
            object Data = Value("PhoneControl", "Data");
            object Kept = ((IList)Data.GetType().GetField("Phones").GetValue(Data))[0];

            Kept.GetType().GetField("LastSeen").SetValue(Kept, DateTime.UtcNow.AddDays(-29));

            Check("a phone used within 30 days still works", Ask("/api/s", Key: Fresh).Status == 200 && Phones.Count == 1);

            // The PC's clock was ahead for a while: the phone is not set back, so it can't look unused once the clock is right
            Kept.GetType().GetField("LastSeen").SetValue(Kept, DateTime.UtcNow.AddDays(3));

            Check("a clock that was ahead does not hurt", Ask("/api/s", Key: Fresh).Status == 200 && (DateTime)Kept.GetType().GetField("LastSeen").GetValue(Kept) > DateTime.UtcNow.AddDays(2));

            // Gone from the list in Settings without having to connect first
            Kept.GetType().GetField("LastSeen").SetValue(Kept, DateTime.UtcNow.AddDays(-31));

            object[] Looked = { false, false, false, null, null };

            Check("a phone not used for 30 days leaves the list in Settings", ((IList)T("PhoneControl").GetMethod("Look", Any).Invoke(null, Looked)).Count == 0);

            AllowAll = true;
            Fresh = NewPhone();
            AllowAll = false;
            Kept = ((IList)Data.GetType().GetField("Phones").GetValue(Data))[0];

            Kept.GetType().GetField("LastSeen").SetValue(Kept, DateTime.UtcNow.AddDays(-31));

            Answer Late = Ask("/api/s", Key: Fresh);

            Check("a phone not used for 30 days is no longer paired", Late.Status == 401 && Phones.Count == 0 && Late.Cookie != null && Late.Cookie.Contains("Max-Age=0"));
            Check("and stays unpaired", Ask("/api/s", Key: Fresh).Status == 401);

            Pardon();
        }
        finally { AllowAll = true; }
    }

    // Account Control and scripts from the phone (PhoneRemote.cs)
    private static void Remote()
    {
        Pardon();

        string Key = NewPhone();
        Answer Say(string Path, string Body) { Rested(); return Ask(Path, Body, Key: Key); }

        Check("without the user's yes, a phone gets no scripts", Ask("/api/n", Key: Key) is { Status: 200 } Off && !Off.Json.GetProperty("x").GetBoolean() && !Off.Text.Contains("\"s\"") && !Off.Text.Contains("\"o\""));

        string Alpha = Ask("/api/s", Key: Key).Json.GetProperty("f").GetProperty("i")[0].GetString(), Bravo = Ask("/api/s", Key: Key).Json.GetProperty("f").GetProperty("i")[1].GetString();

        Answer Early = Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"print(1)\"}}");

        Check("and can run none", Early.Status == 403 && Early.Text.Contains("Phone control") && Say("/api/script", $"{{\"s\":\"{Alpha}\",\"on\":true}}").Status == 403);

        Func<string, bool, string> RealSwitch = (Func<string, bool, string>)Value("PhoneApi", "SwitchScript");

        MadeUpControl();

        Answer News = Ask("/api/n", Key: Key);

        Thread.Sleep(1100); // what was made a moment ago is sent for a second
        News = Ask("/api/n", Key: Key);

        JsonElement Seen = News.Json;
        string Farm = Seen.GetProperty("s")[0][0].GetString(), Trade = Seen.GetProperty("s")[1][0].GetString();

        Check("the phone sees Account Control's accounts", Seen.GetProperty("i").GetArrayLength() == 2 && Seen.GetProperty("i")[0][1].GetString() == "Alpha" && Seen.GetProperty("i")[0][2].GetBoolean() && !Seen.GetProperty("i")[1][2].GetBoolean() && Seen.GetProperty("i")[0][0].GetString() == Alpha);
        Check("and the scripts and what they printed", Seen.GetProperty("x").GetBoolean() && Seen.GetProperty("s")[0][1].GetString() == "Farm all" && Seen.GetProperty("o").GetArrayLength() == 2);
        Check("no secrets are in it", !News.Text.Contains("SECRET") && !News.Text.Contains("\"111\""));
        Check("nothing is sent again when nothing changed", Ask("/api/n?m=" + Seen.GetProperty("m").GetString(), Key: Key).Status == 204 && Ask("/api/n?m=0000000000000000", Key: Key).Status == 200 && Ask("/api/n?m=x", Key: Key).Status == 200);
        Check("a phone without a key gets none of it", Ask("/api/n").Status == 401 && Ask("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\"}}").Status == 401 && Ask("/api/n", Key: Key, Mark: false).Status == 403);
        Pardon();
        Check("compressed, it is the same", Ask("/api/n", Key: Key, Brotli: true) is { Encoding: "br" } Small && Small.Json.GetProperty("i").GetArrayLength() == 2);

        Answer Ran = Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"print('hé')\\nprint(2)\"}}");

        Check("code runs on the chosen account", Ran.Status == 200 && Ran.Text.Contains("1 account") && RanCode.SequenceEqual(new[] { "Alpha>print('hé')\nprint(2)" }));
        Check("an account that is not connected is said to be so", Say("/api/run", $"{{\"a\":[\"{Bravo}\"],\"x\":\"a()\"}}").Status == 409);

        string Long = new string('a', 19990);

        Check("a long script arrives whole", Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"{Long}\"}}").Status == 200 && RanCode.Last() == "Alpha>" + Long);

        string Wide = new string('\u6f22', 20000);

        Check("also one in letters that take more room", Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"{Wide}\"}}").Status == 200 && RanCode.Last() == "Alpha>" + Wide);

        Account Gone = AccountManager.ListedAccounts[0];

        AccountManager.ListedAccounts.RemoveAt(0);
        Check("an account that was removed from the app but is still shown and connected can be chosen", Say("/api/run", $"{{\"a\":[\"{Alpha}\",\"{Bravo}\"],\"x\":\"a()\"}}").Status == 200);
        AccountManager.ListedAccounts.Insert(0, Gone);

        int Before = RanCode.Count;

        Check("one that is too long does not", Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"{new string('a', 20001)}\"}}").Status == 409 && Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"{new string('a', 70000)}\"}}").Status is 413 or 0);
        Pardon();
        Check("only that request may be long", Ask("/api/script", $"{{\"s\":\"{new string('a', 3000)}\"}}", Key: Key).Status is 413 or 0);
        Pardon();

        foreach (string Bad in new[] { "{}", "[]", "nonsense", $"{{\"a\":[\"{Alpha}\"]}}", "{\"x\":\"a()\"}", "{\"a\":[],\"x\":\"a()\"}", "{\"a\":[\"short\"],\"x\":\"a()\"}", "{\"a\":[5],\"x\":\"a()\"}", $"{{\"a\":[\"{Alpha}\"],\"x\":5}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"  \"}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"\\ud800\"}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\",\"x\":\"b()\"}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\",\"z\":1}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\"}} {{}}", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\",\"on\":true}}", new string('[', 500) })
        {
            int Got = Say("/api/run", Bad).Status;

            if (Got != 400) Check($"refused: {Bad}", false);
            Pardon();
        }

        Check("broken requests run nothing", RanCode.Count == Before);
        Check("an account that is gone is not guessed at", Say("/api/run", "{\"a\":[\"AAAAAAAAAAE\"],\"x\":\"a()\"}").Status == 409 && RanCode.Count == Before);

        Switched.Clear();
        Check("Account Control can be switched on and off", Say("/api/control", "{\"on\":true}").Status == 200 && Say("/api/control", "{\"on\":false}").Status == 200 && Say("/api/control", "{}").Status == 400 && Say("/api/control", "{\"on\":1}").Status == 400 && Switched.SequenceEqual(new[] { "control True", "control False" }));

        Switched.Clear();
        Check("a saved script can be started and stopped", Say("/api/script", $"{{\"s\":\"{Farm}\",\"on\":true}}").Text.Contains("Started Farm all") && Say("/api/script", $"{{\"s\":\"{Farm}\",\"on\":false}}").Status == 200 && Switched.SequenceEqual(new[] { "Farm all True", "Farm all False" }));
        Check("why one can't start is told", Say("/api/script", $"{{\"s\":\"{Trade}\",\"on\":true}}") is { Status: 409 } No && No.Text.Contains("running already"));
        Check("a script is only found by its number", Say("/api/script", "{\"s\":\"Farm all\",\"on\":true}").Status == 400 && Say("/api/script", $"{{\"s\":\"{Alpha}\",\"on\":true}}").Status == 409);
        Check("a command can't be sent as a link", Ask("/api/run", Key: Key).Status == 405 && Ask("/api/script", Key: Key).Status == 405 && Ask("/api/control", Key: Key).Status == 405 && Ask("/api/n", "{}", Key: Key).Status == 405);

        Rested();

        int Taken = Enumerable.Range(0, 35).Count(_ => { Pardon(); return Ask("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\"}}", Key: Key).Status == 200; });

        Check("running counts towards the phone's commands in a minute", Taken == 30);

        MayRun = false;
        Before = RanCode.Count;
        Check("taking the permission back works at once", Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\"}}").Status == 403 && Say("/api/script", $"{{\"s\":\"{Farm}\",\"on\":true}}").Status == 403 && RanCode.Count == Before);
        MayRun = true;

        Type Scripts = App.GetType("RBX_Alt_Manager.Hive.AppScripts", true), Hive = App.GetType("RBX_Alt_Manager.Hive.HiveServer", true);
        IDictionary Runs = (IDictionary)Scripts.GetField("Runs", Any).GetValue(null);
        JsonElement Now() { Thread.Sleep(1100); return Ask("/api/n", Key: Key).Json; }

        lock (Runs) Runs["Renamed since"] = null;
        JsonElement[] All = Now().GetProperty("s").EnumerateArray().ToArray();
        Switched.Clear();
        Check("a running script whose file is gone can be stopped", All.Length == 3 && All.FirstOrDefault(Each => Each[1].GetString() == "Renamed since") is { ValueKind: JsonValueKind.Array } Left && Left[2].GetBoolean()
            && Say("/api/script", $"{{\"s\":\"{Left[0].GetString()}\",\"on\":false}}").Status == 200 && Switched.SequenceEqual(new[] { "Renamed since False" }));
        lock (Runs) Runs.Clear();

        Scripts.GetField("LastLines", Any).SetValue(null, new[] { "half \ud83d of one", "\0\u0007 <b>" });
        Hook("SavedScripts", new Func<List<string>>(() => new List<string> { "\ud800 odd", "it's #1 & <b>\u6f22</b> 100%" }));
        Check("odd characters break nothing", Now() is var Odd && Odd.GetProperty("s")[1][1].GetString() == "it's #1 & <b>\u6f22</b> 100%" && Odd.GetProperty("o").GetArrayLength() == 2
            && Say("/api/script", $"{{\"s\":\"{Odd.GetProperty("s")[0][0].GetString()}\",\"on\":true}}").Status == 200 && Switched.Last() == "\ud800 odd True");

        Scripts.GetMethod("ClearOutput", Any).Invoke(null, null);
        Check("output cleared at the PC is gone from the phone", Now().GetProperty("o").GetArrayLength() == 0);

        // Script settings
        Type Settings = App.GetType("RBX_Alt_Manager.Hive.ScriptSettings", true);
        string SettingsPath = (string)Settings.GetField("FilePath", Any).GetValue(null);

        File.WriteAllText(SettingsPath, "{\"Farm\":{\"List\":[{\"Name\":\"On\",\"Default\":true},{\"Name\":\"At\",\"Default\":5,\"Min\":0,\"Max\":10},{\"Name\":\"Area\",\"Default\":\"Cave\",\"Options\":[\"Cave\",\"Forest\"]},{\"Name\":\"Says\",\"Default\":\"half \\ud83d <b>\"}]}}");
        Settings.GetField("Scripts", Any).SetValue(null, null);

        JsonElement Farming = Now().GetProperty("c")[0], Whom = Farming[3][0];
        string One(int Which) => Farming[2][Which][0].GetString();
        string Put(int Which, string Value) => $"{{\"s\":\"{Farming[0].GetString()}\",\"g\":\"{Whom[0].GetString()}\",\"n\":\"{One(Which)}\",\"v\":{Value}}}";
        JsonElement Has(int Which) => Now().GetProperty("c")[0][3][0][2][Which];

        Check("the phone sees what a script's settings are", Farming[1].GetString() == "Farm" && Whom[1].GetString() == "Every account" && string.Concat(Farming[2].EnumerateArray().Select(Each => Each[2].GetString())) == "bnot" && Whom[2][1][0].GetDouble() == 5 && !Whom[2][1][1].GetBoolean());
        Check("and can change one, which is saved", Say("/api/setting", Put(1, "7")).Status == 200 && Has(1) is var Seven && Seven[0].GetDouble() == 7 && Seven[1].GetBoolean() && File.ReadAllText(SettingsPath).Contains("\"At\":7"));
        Check("a number stays within its limits", Say("/api/setting", Put(1, "70")).Status == 200 && Has(1)[0].GetDouble() == 10);
        Check("and can be reset", Say("/api/setting", Put(1, "null")).Status == 200 && Has(1) is var Back && Back[0].GetDouble() == 5 && !Back[1].GetBoolean());
        Check("what does not fit is refused", Say("/api/setting", Put(1, "\"7\"")).Status == 409 && Say("/api/setting", Put(1, "1e999")).Status is 409 or 400 && Say("/api/setting", Put(2, "\"Moon\"")).Status == 409 && Say("/api/setting", Put(0, "1")).Status == 409 && Say("/api/setting", Put(0, "[true]")).Status == 400);
        Check("a broken or unknown setting is refused", Say("/api/setting", "{}").Status == 400 && Say("/api/setting", Put(1, "7").Replace(One(1), Alpha)).Status == 409 && Say("/api/setting", Put(1, "7").Replace("\"v\":7", "\"on\":true")).Status == 400 && Say("/api/run", $"{{\"a\":[\"{Alpha}\"],\"x\":\"a()\",\"v\":1}}").Status == 400);
        Check("one of a list is picked by its id", Say("/api/setting", Put(2, Farming[2][2][3][1][0].GetRawText())).Status == 200 && Has(2)[0].GetString() == Farming[2][2][3][1][0].GetString() && File.ReadAllText(SettingsPath).Contains("\"Area\":\"Forest\"") && Say("/api/setting", Put(2, "\"Cave\"")).Status == 409 && Say("/api/setting", Put(2, $"\"{Farming[0].GetString()}\"")).Status == 409);
        MayRun = false;
        Check("without the user's yes, settings are not shown or changed", !Now().TryGetProperty("c", out _) && Say("/api/setting", Put(1, "7")).Status == 403);
        MayRun = true;

        // An account that is put in another group gets that group's values with the next sweep, and nobody is told anything for no reason
        Type Connection = App.GetType("RBX_Alt_Manager.Hive.HiveConnection", true);
        Account Mover = new Account { Username = "Mover", RobloxId = 7001, Group = "Mains" };
        object Moving = Activator.CreateInstance(App.GetType("RBX_Alt_Manager.Hive.ControlledAccount", true), Any, null, new object[] { Mover }, null), Line = Activator.CreateInstance(Connection, Any, null, new object[] { new TcpClient() }, null);
        object Waiting = Connection.GetField("Outgoing", Any).GetValue(Line);
        int Messages() { object Reader = Waiting.GetType().GetProperty("Reader").GetValue(Waiting); return (int)Reader.GetType().GetProperty("Count").GetValue(Reader); }
        bool SetFor(string Scope, int To) => (bool)Settings.GetMethod("Set", Any).Invoke(null, new object[] { "Farm", Scope, "At", Activator.CreateInstance(Settings.GetMethod("Set", Any).GetParameters()[3].ParameterType.Assembly.GetType("Newtonsoft.Json.Linq.JValue"), (long)To) });
        void Sweep() => Settings.GetMethod("Sweep", Any).Invoke(null, null);

        object Problem = Settings.GetMethod("Open", Any).Invoke(null, new object[] { Line, Moving, "Farm", "[{\"Name\":\"At\",\"Default\":5}]", null });
        SetFor("g:Farmers", 8);
        Sweep();
        Check("another group's value is not told", Problem == null && Messages() == 0);
        Mover.Group = "Farmers";
        Sweep();
        Sweep();
        Check("an account that changes its group is told once", Messages() == 1);
        SetFor("a:7001/", 9);
        App.GetType("RBX_Alt_Manager.Hive.HiveServer", true).GetMethod("ForgetStates", Any).Invoke(null, new object[] { new[] { Mover } });
        Thread.Sleep(1500);
        Check("what was set for an account goes with it, and nothing else", !File.ReadAllText(SettingsPath).Contains("a:7001/") && File.ReadAllText(SettingsPath).Contains("g:Farmers"));
        Settings.GetMethod("Forget", Any).Invoke(null, new[] { Line });

        // What a script can list to be in the way: 20 of the most text there can be, before the user's own
        string Lengthy = "[" + string.Join(",", Enumerable.Range(0, 40).Select(Each => $"{{\"Name\":\"n{Each}\",\"Default\":\"{new string('漢', 500)}\"}}")) + "]";
        File.WriteAllText(SettingsPath, "{" + string.Join(",", Enumerable.Range(0, 19).Select(Each => $"\"A{Each:00}\":{{\"List\":{Lengthy}}}")) + ",\"Farm\":{\"List\":[{\"Name\":\"Says\",\"Default\":5}]}}");
        Settings.GetField("Scripts", Any).SetValue(null, null);
        Thread.Sleep(1100);

        Answer Large = Ask("/api/n", Key: Key);

        Check("a phone is not sent more settings than it can take, and still gets the others", Large.Status == 200 && Large.Text.Length < 1024 * 1024 && Large.Json.GetProperty("c").EnumerateArray().Any(Each => Each[1].GetString() == "Farm"));

        File.WriteAllText(SettingsPath, "{\"Farm\":{\"List\":[{\"Name\":\"Main\",\"Default\":\"alpha\",\"Text\":\"alpha or bravo\",\"Options\":[\"alpha\",\"Bravo\"]}]}}");
        Settings.GetField("Scripts", Any).SetValue(null, null);

        FieldInfo Halted = typeof(AccountManager).GetField("halted", Any);

        Scripts.GetMethod("Save", Any).Invoke(null, new object[] { "Late", "while true do wait(1) end" });
        Halted.SetValue(null, true);
        Check("a script that a phone starts in the moment of the panic stop is stopped, and does not end the panic stop", RealSwitch("Late", true)?.Contains("panic stop") == true && AccountManager.Halted && WaitFor(() => { lock (Runs) return Runs.Count == 0; }, 5000));
        Halted.SetValue(null, false);
        Check("without one it starts", RealSwitch("Late", true) == null && Runs.Contains("Late") && RealSwitch("Late", true).Contains("already") && RealSwitch("Late", false) == null && WaitFor(() => { lock (Runs) return Runs.Count == 0; }, 5000));

        TcpListener Other = new TcpListener(IPAddress.Loopback, 0);

        Other.Start();
        AccountManager.AccountControl.Set("HivePort", ((IPEndPoint)Other.LocalEndpoint).Port.ToString());
        Check("no reason is given while there is none", !Now().TryGetProperty("w", out _));
        Hive.GetMethod("Start", Any).Invoke(null, new object[] { true });
        Check("the phone is told why Account Control could not start", Now() is var Not && !Not.GetProperty("on").GetBoolean() && Not.GetProperty("w").GetString().Contains(((IPEndPoint)Other.LocalEndpoint).Port.ToString()));
        Other.Stop();
        AccountManager.AccountControl.Set("PasswordNoticeShown", "true");
        Hive.GetMethod("Start", Any).Invoke(null, new object[] { true });
        Check("and that nobody can connect without a password", Now() is var Open && Open.GetProperty("on").GetBoolean() && Open.GetProperty("w").GetString().Contains("password"));
        Hive.GetMethod("Stop", Any).Invoke(null, null);
        Check("stopped, there is nothing to explain", Now() is var Off2 && !Off2.GetProperty("on").GetBoolean() && !Off2.TryGetProperty("w", out _));

        AccountManager.State.HideUsernames = true;
        Thread.Sleep(1100);
        Check("hidden usernames stay hidden", !Ask("/api/n", Key: Key).Json.GetProperty("i").GetRawText().Contains("Alpha"));
        AccountManager.State.HideUsernames = false;

        Pardon();
        Rested();
    }

    // The same, from someone who means harm, and at bad moments
    private static void RemoteAttacks()
    {
        Pardon();

        string Key = NewPhone(), Alpha = Ask("/api/s", Key: Key).Json.GetProperty("f").GetProperty("i")[0].GetString();
        string Run = $"{{\"a\":[\"{Alpha}\"],\"x\":\"MARKER()\"}}", Large = $"{{\"a\":[\"{Alpha}\"],\"x\":\"{new string('b', 19000)}\"}}";
        string Farm = Ask("/api/n", Key: Key).Json.GetProperty("s")[0][0].GetString();
        int Before = RanCode.Count;

        void Rest() { Pardon(); Rested(); }

        // A phone that waits to be allowed, and none at all
        Switched.Clear();
        AllowAll = false;
        Rest();
        Pair(out string Code);

        string Waiting = KeyOf(Ask("/api/pair", $"{{\"c\":\"{Code}\"}}"));

        Check("a phone that waits to be allowed sees and runs nothing", new[] { Ask("/api/n", Waiting: Waiting), Ask("/api/run", Run, Waiting: Waiting), Ask("/api/run", Large, Waiting: Waiting), Ask("/api/script", $"{{\"s\":\"{Farm}\",\"on\":true}}", Waiting: Waiting), Ask("/api/control", "{\"on\":true}", Waiting: Waiting) }.All(Each => Each.Status == 202 && !Each.Text.Contains("Alpha")));
        Control("Refuse");
        AllowAll = true;
        Rest();
        Check("nor does one without a key, with a large request", Ask("/api/run", Large).Status == 401 && Ask("/api/run", Large, Key: new string('C', 43)).Status == 401);
        Rest();

        // Another website, with the phone's own key
        Check("another website can't run anything", Ask("/api/run", Run, Key: Key, Origin: "https://evil.example").Status == 403 && Ask("/api/run", Run, Key: Key, Site: "cross-site").Status == 403 && Ask("/api/run", Run, Key: Key, Mark: false).Status == 403 && Ask("/api/run", Run, Key: Key, Type: "text/plain").Status == 403 && Ask("/api/run", Run, Key: Key, Origin: null).Status == 403 && Ask("/api/run", Run, Key: Key, Host: "evil.example:" + Port).Status == 400 && Ask("/api/n", Key: Key, Site: "same-site").Status == 403);
        Rest();
        Check("none of those did anything", RanCode.Count == Before && Switched.Count == 0);

        // Permission taken back, or the phone removed, while its script is still on its way
        string Halfway(string From, Action Meanwhile)
        {
            using TcpClient Client = new TcpClient();

            Client.Connect(IPAddress.Loopback, Port);
            Client.ReceiveTimeout = 15000;

            using SslStream Line = new SslStream(Client.GetStream(), false, (a, b, c, d) => true);

            Line.AuthenticateAsClient("127.0.0.1");
            Line.Write(Encoding.ASCII.GetBytes($"POST /api/run HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nX-Phone: 1\r\nOrigin: {Root}\r\nContent-Type: application/json\r\nCookie: __Host-ram={From}\r\nContent-Length: {Large.Length}\r\n\r\n{Large.Substring(0, 15000)}"));
            Line.Flush();
            Thread.Sleep(200);
            Meanwhile?.Invoke();

            if (Meanwhile != null) Line.Write(Encoding.ASCII.GetBytes(Large.Substring(15000)));

            byte[] Got = new byte[4096];

            try { return Encoding.Latin1.GetString(Got, 0, Line.Read(Got, 0, Got.Length)); }
            catch (IOException) { return string.Empty; }
        }

        Check("a script sent in two parts runs", Halfway(Key, () => { }).StartsWith("HTTP/1.1 200") && RanCode.Count == Before + 1);
        Before = RanCode.Count;
        Check("not when the permission is taken back in between", Halfway(Key, () => MayRun = false).StartsWith("HTTP/1.1 403") && RanCode.Count == Before);
        MayRun = true;

        string Second = NewPhone();

        Check("nor when the phone is removed in between", Halfway(Second, () => Control("Remove", PhoneId(Phones.Count - 1))).StartsWith("HTTP/1.1 401") && RanCode.Count == Before);
        Rest();

        Stopwatch Slow = Stopwatch.StartNew();

        Check("a phone that never sends the rest is cut off", Halfway(Key, null) == string.Empty && Slow.ElapsedMilliseconds < 14000 && RanCode.Count == Before);

        // What a phone is shown right after the permission is taken back
        using TcpClient Other = new TcpClient(); // while any phone is connected, what was made for it is kept for a second

        Other.Connect(IPAddress.Loopback, Port);

        bool Had = Ask("/api/n", Key: Key).Json.TryGetProperty("o", out _);

        MayRun = false;

        Answer After = Ask("/api/n", Key: Key);

        Check("taking the permission back also takes the scripts and their output away at once", Had && After.Status == 200 && !After.Json.GetProperty("x").GetBoolean() && !After.Text.Contains("\"s\"") && !After.Text.Contains("\"o\""));
        MayRun = true;

        // Hidden usernames, everywhere a name can be; and text that is broken or looks like code
        FieldInfo Lines = App.GetType("RBX_Alt_Manager.Hive.AppScripts", true).GetField("LastLines", Any);
        IList Listed = (IList)App.GetType("RBX_Alt_Manager.Hive.HiveServer", true).GetField("Accounts", Any).GetValue(null);
        Type Figures = App.GetType("RBX_Alt_Manager.Hive.HiveServer", true);
        object Names = Value("PhoneApi", "SavedScripts");

        MethodInfo SetStats = Figures.GetMethod("SetStats", Any);
        SetStats.Invoke(null, new[] { Listed[0], SetStats.GetParameters()[1].ParameterType.GetMethod("Parse", new[] { typeof(string) }).Invoke(null, new object[] { "{\"Trading with bravo\":\"ALPHA first\",\"</script><b>\":\"\\\"],x\\ud83d\"}" }) });
        Lines.SetValue(null, new[] { "12:01  alpha gave Bravo 5", "half \ud83d", "\udc00</script><img src=x onerror=alert(1)>\0" });
        Hook("SavedScripts", new Func<List<string>>(() => new List<string> { "Farm all", "Give to Bravo" }));
        Listed[0].GetType().GetProperty("LockedBy", Any).SetValue(Listed[0], "Bravo");
        AccountManager.State.HideUsernames = true;
        T("HiddenNames").GetMethod("ListChanged", Any).Invoke(null, null);
        Put("HiddenNames", "On", true);
        Thread.Sleep(1100);

        Answer Hidden = Ask("/api/n", Key: Key);

        Check("broken text does not keep the rest from the phone", Hidden.Status == 200 && Hidden.Json.GetProperty("o").GetArrayLength() == 3 && !Hidden.Text.Contains("<"));

        string Give = Hidden.Status == 200 ? Hidden.Json.GetProperty("s")[1][0].GetString() : Farm;
        Answer Begun = Ask("/api/script", $"{{\"s\":\"{Give}\",\"on\":true}}", Key: Key);

        Check("hidden usernames are nowhere in it, nor in what a command answers", Begun.Status == 200 && !new[] { "alpha", "bravo" }.Any(Each => (Hidden.Text + Begun.Text).Contains(Each, StringComparison.OrdinalIgnoreCase)));
        Put("HiddenNames", "On", false);
        AccountManager.State.HideUsernames = false;
        Listed[0].GetType().GetProperty("LockedBy", Any).SetValue(Listed[0], null);
        Hook("SavedScripts", (Delegate)Names);

        // The panic stop, used at the moment a phone's command is being done
        FieldInfo Halted = typeof(AccountManager).GetField("halted", Any);
        Type Scripts = App.GetType("RBX_Alt_Manager.Hive.AppScripts", true);
        bool IsRunning() => (bool)Scripts.GetMethod("IsRunning", Any).Invoke(null, new object[] { "Endless" });
        bool Until(Func<bool> True) => SpinWait.SpinUntil(True, 3000);

        Scripts.GetMethod("Save", Any).Invoke(null, new object[] { "Endless", "while true do end" });

        Check("a phone can really start a saved script", RealSwitchScript("Endless", true) == null && IsRunning());
        Check("and stop it", RealSwitchScript("Endless", false) == null && Until(() => !IsRunning()));

        Halted.SetValue(null, true);

        string Told = RealSwitchScript("Endless", true);

        Check("a script a phone asked for just before the panic stop does not end it", Told != null && Told.Contains("panic") && AccountManager.Halted && !IsRunning());

        int Ended = 0, Left = 0;

        for (int i = 0; i < 200; i++)
        {
            Halted.SetValue(null, false);

            using Barrier Both = new Barrier(2);
            Task Phone = Task.Run(() => { Both.SignalAndWait(); RealSwitchScript("Endless", true); });

            Both.SignalAndWait();
            Halted.SetValue(null, true); // as PanicStop does it
            Scripts.GetMethod("StopAll", Any).Invoke(null, null);
            Phone.Wait();

            if (!AccountManager.Halted) Ended++;
            if (!Until(() => !IsRunning())) { Left++; Scripts.GetMethod("StopAll", Any).Invoke(null, null); break; }
        }

        Check($"nor at the same moment, 200 times ({Ended} ended it, {Left} kept running)", Ended == 0 && Left == 0);

        Halted.SetValue(null, true);
        T("PhoneApi").GetMethod("SwitchControlNow", Any).Invoke(null, new object[] { true });
        Check("Account Control stays off when the panic stop came before it was switched on", !(bool)Figures.GetProperty("Running", Any).GetValue(null));
        Halted.SetValue(null, false);

        // What is written down
        string Log = string.Join("\n", ((MemoryAppender)LogManager.GetRepository(App).GetAppenders()[0]).GetEvents().Select(Each => Each.RenderedMessage));

        Rest();
        Check("a phone's script is logged by its length only", Ask("/api/run", Run, Key: Key).Status == 200 && Log.Contains("ran a script of 19000 characters") && !Log.Contains("bbbbbbbb") && !Log.Contains(Key));

        // Many at once
        Rest();

        long Memory = GC.GetTotalMemory(true);

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i => { if (i % 20 == 0) Pardon(); Ask("/api/run", Large); });
        Pardon();
        Check("large requests without a key leave no memory behind", GC.GetTotalMemory(true) - Memory < 5_000_000 && Ask("/api/n", Key: Key).Status == 200);

        Pardon();
        Rested();
    }

    private static Type Hive(string Name) => App.GetType("RBX_Alt_Manager.Hive." + Name, true);

    /// <summary>Account Control with this many made-up accounts, all connected.</summary>
    private static IList Crowd(int Many)
    {
        IList Listed = (IList)Hive("HiveServer").GetField("Accounts", Any).GetValue(null);
        PropertyInfo Status = Hive("ControlledAccount").GetProperty("IsOnline", Any);

        Listed.Clear();

        for (int i = 1; i <= Many; i++)
        {
            object Made = Activator.CreateInstance(Hive("ControlledAccount"), Any, null, new object[] { new Account { Username = "Player" + i, RobloxId = i } }, null);

            Status.SetValue(Made, true);
            Listed.Add(Made);
        }

        return Listed;
    }

    // A script for many accounts waits for each of them, but is kept only once
    private static void OneMessage()
    {
        IList Listed = Crowd(3);
        FieldInfo Context = Hive("ControlledAccount").GetField("Context", Any), Linked = Hive("ControlledAccount").GetField("Listing", Any), Outgoing = Hive("HiveConnection").GetField("Outgoing", Any);

        foreach (object Each in Listed) Context.SetValue(Each, Activator.CreateInstance(Hive("HiveConnection"), Any, null, new object[] { new TcpClient() }, null));

        int Sent = RealRunCode(Listed.Cast<object>().Take(2).Select(Each => (Account)Linked.GetValue(Each)).ToList(), "print('hé')");

        byte[] Waiting(object Of)
        {
            object Reader = Outgoing.GetValue(Context.GetValue(Of)).GetType().GetProperty("Reader").GetValue(Outgoing.GetValue(Context.GetValue(Of)));
            object[] Args = { null };

            return (bool)Reader.GetType().GetMethod("TryRead").Invoke(Reader, Args) ? (byte[])Args[0].GetType().GetField("Data", Any).GetValue(Args[0]) : null;
        }

        byte[] First = Waiting(Listed[0]), Second = Waiting(Listed[1]);

        Check("a script reaches the chosen accounts and no other", Sent == 2 && First != null && Encoding.UTF8.GetString(First) == "execute print('hé')" && Second != null && Waiting(Listed[2]) == null);
        Check("and is kept once for all of them", ReferenceEquals(First, Second));

        Listed.Clear();
    }

    // 200 accounts that each name their 30 figures differently: the answer is made every second, so it may not need a table of all of them
    private static void ManyFigures()
    {
        IList Listed = Crowd(200);
        MethodInfo Set = Hive("HiveServer").GetMethod("SetStats", Any), Make = T("PhoneApi").GetMethod("MakeRemote", Any);
        MethodInfo Read = Set.GetParameters()[1].ParameterType.GetMethod("Parse", new[] { typeof(string) });

        void Figures(int Of, string Json) => Set.Invoke(null, new[] { Listed[Of], Read.Invoke(null, new object[] { Json }) });
        string Note(int Of) => JsonDocument.Parse((byte[])Make.Invoke(null, new object[] { true })).RootElement.GetProperty("i")[Of][3].GetString();

        Figures(0, "{\"Cash\":1500,\"Level\":7}");
        Figures(1, "{\"Level\":8,\"Zone\":\"Desert\",\"Cash\":5}");

        Check("figures are shown in the same order for every account", Note(0).EndsWith($"Cash {1500.ToString("#,0")}  ·  Level 7") && Note(1).EndsWith("Cash 5  ·  Level 8  ·  Zone Desert"));

        for (int i = 0; i < 200; i++) Figures(i, "{" + string.Join(",", Enumerable.Range(0, 28).Select(Each => $"\"{i}-{Each}\":{Each}")) + "}");

        Make.Invoke(null, new object[] { true });

        long Before = GC.GetAllocatedBytesForCurrentThread();

        Make.Invoke(null, new object[] { true });

        long Used = (GC.GetAllocatedBytesForCurrentThread() - Before) / 1024;

        Check($"many different figures cost little memory ({Used} KB)", Used < 3000);
        Check("six of them are shown", Note(5).Split("  ·  ").Count(Each => Each.StartsWith("5-")) == 6);

        Listed.Clear();
    }

    private static void LastPrinted()
    {
        MethodInfo Print = Hive("AppScripts").GetMethod("Print", Any), Flush = Hive("AppScripts").GetMethod("Flush", Any);
        string[] Last() => (string[])Hive("AppScripts").GetField("LastLines", Any).GetValue(null);

        for (int i = 0; i < 100; i++)
        {
            for (int Line = 0; Line < 50; Line++) Print.Invoke(null, new object[] { "Farm", $"line {i * 50 + Line}", false });

            Flush.Invoke(null, null);
        }

        Check("of a script that prints without end only the newest lines are kept for a phone", Last().Length == 15 && Last()[14].EndsWith("line 4999") && Last()[0].EndsWith("line 4985"));

        Hive("AppScripts").GetMethod("ClearOutput", Any)?.Invoke(null, null);

        Check("output that was cleared at the PC is gone from the phone too", Last().Length == 0);
    }

    private static void Requests()
    {
        int PanicsBefore = Panics;

        Pardon();

        string Key = NewPhone();

        Answer Page = Ask("/");

        Check("the page is served", Page.Status == 200 && Page.Text.StartsWith("<!doctype html>") && Page.Text.Contains("Panic stop"));
        Check("the page has no line ends a browser would change", !Page.Text.Contains("\r"));

        string Script = Page.Text.Substring(Page.Text.IndexOf("<script>") + 8, Page.Text.IndexOf("</script>") - Page.Text.IndexOf("<script>") - 8);
        string Style = Page.Text.Substring(Page.Text.IndexOf("<style>") + 7, Page.Text.IndexOf("</style>") - Page.Text.IndexOf("<style>") - 7);
        string Hash(string Of) => "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Of))) + "'";

        Check("the page may only run its own script and style", Page.Policy != null && Page.Policy.Contains("default-src 'none'") && Page.Policy.Contains("script-src " + Hash(Script)) && Page.Policy.Contains("style-src " + Hash(Style)) && Page.Policy.Contains("frame-ancestors 'none'") && !Page.Policy.Contains("unsafe"));
        Check("the page loads nothing from elsewhere", !Page.Text.Contains("http://") && !Page.Text.Contains("https://") && !Page.Text.Contains("src=") && !Page.Text.Contains("innerHTML") && !Page.Text.Contains("eval("));
        Check("an unchanged page is not sent again", Page.Tag != null && Ask("/", Match: Page.Tag).Status == 304 && Ask("/", Match: Page.Tag).Text.Length == 0);

        // A page that was open while the app was updated
        string Edition = Page.Tag?.Trim('"');

        Check("the page carries its own mark", Edition?.Length == 16 && Page.Text.Contains($"var edition = \"{Edition}\"") && !Page.Text.Contains("0000000000000000"));

        Answer Outdated = Ask("/api/s?a=&c=&l=&p=00000000000000ab&w=1", Key: Key), Current = Ask($"/api/s?a=&c=&l=&p={Edition}", Key: Key);

        Check("an older page is told to load the new one, at once", Outdated.Status == 200 && Outdated.Text == $"{{\"r\":\"{Edition}\"}}");
        Check("the current page is not", Current.Status == 200 && Current.Json.TryGetProperty("f", out _) && !Current.Json.TryGetProperty("r", out _));
        Check("nor is a page that doesn't say which it is", !Ask("/api/s?a=&c=&l=&p=", Key: Key).Json.TryGetProperty("r", out _) && !Ask("/api/s", Key: Key).Json.TryGetProperty("r", out _));
        Check("a phone that is not paired is not told either", Ask("/api/s?p=00000000000000ab").Status == 401);

        Pardon();

        Answer Small = Ask("/", Brotli: true);

        Check("the page is sent compressed", Small.Encoding == "br" && Small.Text == Page.Text);
        Check("the page does not ask for news while it is pairing", Page.Text.Contains("pairing = true;") && Page.Text.Contains("pairing = false;") && Page.Text.Contains("if (ended || pairing || document.hidden) return;"));
        Check("the page's hidden search box is emptied", Page.Text.Contains("if ($(\"find\").hidden) $(\"find\").value = \"\";"));
        Check("an unknown address is not found", Ask("/other").Status == 404 && Ask("/api/other", Key: Key).Status == 404 && Ask("/api/other", "{}", Key: Key).Status == 404 && Ask("/favicon.ico").Status == 404);
        Check("the page is only read, never posted to", Ask("/", "{}").Status == 405);

        Pardon();

        // Only the page's own requests are accepted
        Check("a request without the page's mark is refused", Ask("/api/s", Key: Key, Mark: false).Status == 403 && Ask("/api/panic", "{}", Key: Key, Mark: false).Status == 403);
        Check("a request from another site is refused", Ask("/api/panic", "{}", Key: Key, Origin: "https://evil.example").Status == 403 && Ask("/api/panic", "{}", Key: Key, Origin: null).Status == 403 && Ask("/api/s", Key: Key, Origin: "https://evil.example").Status == 403 && Ask("/api/panic", "{}", Key: Key, Site: "cross-site").Status == 403 && Ask("/api/s", Key: Key, Site: "same-site").Status == 403);
        Check("a request that names the PC instead of its address is refused", Ask("/", Host: "evil.example").Status == 400 && Ask("/api/s", Key: Key, Host: "localhost:" + Port).Status == 400 && Ask("/", Host: "127.0.0.1:1").Status == 400 && Ask("/", Host: "127.0.0.1").Status == 400);
        Check("a command that is not JSON is refused", Ask("/api/panic", "{}", Key: Key, Type: "text/plain").Status == 403 && Ask("/api/panic", "{}", Key: Key, Type: "application/x-www-form-urlencoded").Status == 403);
        Check("none of those pressed the panic stop", Panics == PanicsBefore);
        Check("a command can't be sent as a link", Ask("/api/panic", Key: Key).Status == 405 && Ask("/api/launch", Key: Key).Status == 405 && Ask("/api/close", Key: Key).Status == 405 && Ask("/api/bye", Key: Key).Status == 405 && Ask("/api/pair", Key: Key).Status == 405);
        Check("the same site and a typed address are accepted", Ask("/api/s", Key: Key, Site: "same-origin").Status == 200 && Ask("/", Site: "none").Status == 200);

        Pardon();

        // Broken or oversized requests
        Check("a plain, unencrypted request gets nothing", Raw(Head(), false, 1500) == string.Empty);
        Check("a well-formed request by hand works", Raw(Head()).StartsWith("HTTP/1.1 200 OK\r\n"));
        Check("a connection without a phone's key is closed after its answer", Raw(Head()).Contains("Connection: close\r\n") && Raw(Head("/missing")).Contains("Connection: close\r\n") && !Raw(Head("/missing", $"Cookie: __Host-ram={Key}\r\n")).Contains("Connection: close"));
        Check("an unknown method is refused", Raw($"DELETE / HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"OPTIONS /api/s HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("an unknown version is refused", Raw($"GET / HTTP/2.0\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("a request without a host is refused", Raw("GET / HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("two hosts are refused", Raw(Head("/", "Host: evil.example\r\n")).StartsWith("HTTP/1.1 400"));
        Check("a body in pieces is refused", Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("two lengths are refused", Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 2\r\nContent-Length: 2\r\n\r\n{{}}").StartsWith("HTTP/1.1 400"));
        Check("a length that is not a number is refused", Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: -1\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 0x10\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("a body that is too large is refused", Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 2049\r\n\r\n").StartsWith("HTTP/1.1 413") && Raw($"POST /api/panic HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 99999\r\n\r\n").StartsWith("HTTP/1.1 413"));
        Check("a GET with a body is refused", Raw($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 2\r\n\r\n{{}}").StartsWith("HTTP/1.1 400"));
        Check("headers that are too long are refused", Raw(Head("/", "X-Long: " + new string('a', 9000) + "\r\n")).StartsWith("HTTP/1.1 431"));
        Check("a header carried over a line is refused", Raw(Head("/", "X-A: b\r\n c\r\n")).StartsWith("HTTP/1.1 400"));
        Check("a bare line feed is refused", Raw($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nX-A: b\nX-B: c\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("an address with odd characters is refused", Raw($"GET /\x01 HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"GET /a b HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"GET {new string('/', 300)} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400"));
        Check("two requests sent at once are refused", Raw(Head() + Head()).StartsWith("HTTP/1.1 400"));
        Check("two cookies headers are refused", Raw(Head("/", "Cookie: a=b\r\nCookie: c=d\r\n")).StartsWith("HTTP/1.1 400"));
        Check("an old browser's request is answered and closed", Raw($"GET / HTTP/1.0\r\nHost: 127.0.0.1:{Port}\r\n\r\n").Contains("Connection: close"));

        string News = Raw(Head("/api/s", $"X-Phone: 1\r\nCookie: __Host-ram={Key}\r\nConnection: close\r\n"));

        Check("a request for news that asks to be closed is closed too", News.StartsWith("HTTP/1.1 200 OK\r\n") && News.Contains("Connection: close"));

        Pardon();

        // Keeping a connection open
        using (TcpClient Client = new TcpClient())
        {
            Client.Connect(IPAddress.Loopback, Port);
            Client.ReceiveTimeout = 5000;

            using SslStream Secure = new SslStream(Client.GetStream(), false, (a, b, c, d) => true);

            Secure.AuthenticateAsClient("127.0.0.1");

            bool Both = true;

            for (int Turn = 0; Turn < 3; Turn++)
            {
                byte[] Bytes = Encoding.ASCII.GetBytes(Head("/missing", $"Cookie: __Host-ram={Key}\r\n"));

                Secure.Write(Bytes, 0, Bytes.Length);

                byte[] Buffer = new byte[2048];
                int Read = Secure.Read(Buffer, 0, Buffer.Length);

                Both &= Encoding.ASCII.GetString(Buffer, 0, Read).StartsWith("HTTP/1.1 404 Not Found\r\n");
            }

            Check("a paired phone's connection carries several requests", Both);
            Check("the encryption is TLS 1.3", Secure.SslProtocol == System.Security.Authentication.SslProtocols.Tls13);
        }

        // Older encryption is not accepted
        bool Refused = false;

        try
        {
            using TcpClient Old = new TcpClient();

            Old.Connect(IPAddress.Loopback, Port);

            using SslStream Secure = new SslStream(Old.GetStream(), false, (a, b, c, d) => true);

            Secure.AuthenticateAsClient(new SslClientAuthenticationOptions { TargetHost = "127.0.0.1", EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 });
        }
        catch (Exception x) when (x is IOException || x is System.Security.Authentication.AuthenticationException || x is SocketException || x is System.ComponentModel.Win32Exception) { Refused = true; }

        Check("a connection with older encryption (TLS 1.2) is refused", Refused);

        Pardon();

        // The address in the request has to be the one the connection arrived at
        Check("a request that names another address of the PC is refused", Raw($"GET / HTTP/1.1\r\nHost: 127.0.0.2:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"GET / HTTP/1.1\r\nHost: 192.168.1.5:{Port}\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n\r\n").StartsWith("HTTP/1.1 200"));

        Pardon();

        // A slow sender is hung up on
        Stopwatch Slow = Stopwatch.StartNew();

        Check("a request that never finishes is hung up on", Raw("GET / HTTP/1.1\r\nHost: 127.0", true, 20000) == string.Empty && Slow.Elapsed < TimeSpan.FromSeconds(15) && Slow.Elapsed > TimeSpan.FromSeconds(5));

        Pardon();

        Control("Remove", PhoneId(0));
    }

    private static void Shown()
    {
        Pardon();

        string Key = NewPhone();

        lock (Open) { Open.Clear(); Open.Add("222"); }

        Answer First = Ask("/api/s", Key: Key);
        JsonElement All = First.Json, Lists = All.GetProperty("f"), Choices = All.GetProperty("k"), Live = All.GetProperty("v");

        Check("the accounts are listed by name", Lists.GetProperty("n").GetArrayLength() == 3 && Lists.GetProperty("n")[0].GetString() == "Alpha" && Lists.GetProperty("n")[2].GetString() == "Charlie" && Lists.GetProperty("i").GetArrayLength() == 3);
        Check("the presets are listed", Choices.GetProperty("p").GetArrayLength() == 2 && Choices.GetProperty("p")[0][1].GetString() == "Farm" && Choices.GetProperty("p")[0][2].GetString() == "Farm Game" && Choices.GetProperty("p")[0][3].GetInt32() == 2 && Choices.GetProperty("p")[0][4].GetString() == "Private server");
        Check("the games to choose from are the presets' and the recent ones", Choices.GetProperty("g").GetArrayLength() == 2 && Choices.GetProperty("g")[0][1].GetString() == "Farm Game");
        Check("who is in a game is shown", Live.GetProperty("o").GetArrayLength() == 1 && Live.GetProperty("o")[0].GetInt32() == 1 && !Live.GetProperty("h").GetBoolean());

        foreach (string Secret in new[] { "COOKIE-SECRET", "PASSWORD-SECRET", "PRIVATE-LINK-SECRET", "VIP:", "111", "222", "333", "1234", "5678", "SecurityToken", "Password" })
            Check($"nothing private is in what the phone gets ({Secret})", !(Secret.All(char.IsDigit) ? System.Text.RegularExpressions.Regex.IsMatch(First.Text, $@"(?<![\w-]){Secret}(?![\w-])") : First.Text.Contains(Secret))); // a number on its own: the random ids can hold any digits

        Check("ids say nothing about what they name", Lists.GetProperty("i")[0].GetString().Length == 11 && Lists.GetProperty("i")[0].GetString() != Lists.GetProperty("i")[1].GetString());

        string A = All.GetProperty("a").GetString() + "&c=" + All.GetProperty("c").GetString(), L = All.GetProperty("l").GetString();

        Check("a phone that holds everything gets nothing more", Ask($"/api/s?a={A}&l={L}", Key: Key).Status == 204 && Ask($"/api/s?a={A}&l={L}", Key: Key).Text.Length == 0);

        // Only what changed is sent
        lock (Open) Open.Add("333");

        Thread.Sleep(3200); // the open games are looked at every 3 seconds at most

        Answer Next = Ask($"/api/s?a={A}&l={L}", Key: Key);

        Check("when a game opens, only the live part is sent", Next.Status == 200 && !Next.Json.TryGetProperty("f", out _) && !Next.Json.TryGetProperty("k", out _) && Next.Json.GetProperty("v").GetProperty("o").GetArrayLength() == 2 && Next.Json.GetProperty("a").GetString() + "&c=" + Next.Json.GetProperty("c").GetString() == A && Next.Json.GetProperty("l").GetString() != L);
        Check("that answer is small", Next.Text.Length < 120);

        L = Next.Json.GetProperty("l").GetString();

        // Kept waiting until there is news
        Stopwatch Waited = Stopwatch.StartNew();
        Task<Answer> Held = Task.Run(() => Ask($"/api/s?a={A}&l={L}&w=1", Key: Key));

        Thread.Sleep(1500);

        Check("a phone that asks to wait is kept waiting", !Held.IsCompleted);

        lock (Open) Open.Clear();

        Check("and is answered when something changes", Held.Wait(6000) && Held.Result.Status == 200 && Held.Result.Json.GetProperty("v").GetProperty("o").GetArrayLength() == 0 && Waited.Elapsed < TimeSpan.FromSeconds(7));

        // A preset changes: the presets and games are sent again, the accounts are not
        JsonElement Held2 = Held.Result.Json;
        string Marks = $"a={Held2.GetProperty("a").GetString()}&c={Held2.GetProperty("c").GetString()}&l={Held2.GetProperty("l").GetString()}";
        LaunchPreset Solo = LaunchPresets.Snapshot()[1];

        Solo.Name = "Solo run";
        LaunchPresets.Save();

        Thread.Sleep(5200);

        Answer Changed = Ask("/api/s?" + Marks, Key: Key);

        Check("when a preset changes, the account list is not sent again", Changed.Status == 200 && Changed.Json.TryGetProperty("k", out JsonElement NewChoices) && NewChoices.GetProperty("p")[1][1].GetString() == "Solo run" && !Changed.Json.TryGetProperty("f", out _) && Changed.Json.GetProperty("a").GetString() == Held2.GetProperty("a").GetString());

        Solo.Name = "Solo";
        LaunchPresets.Save();

        // What a launch says goes to the phone without another user's name or the text of an error
        LaunchProgress Progress = AccountManager.Progress;
        object Launch = new object();

        typeof(LaunchProgress).GetMethod("Begin", Any).Invoke(Progress, new object[] { Launch, "Launching Alpha to join SECRET-FRIEND", 2, "Launching Alpha to join a user" });
        typeof(LaunchProgress).GetMethod("End", Any).Invoke(Progress, new object[] { Launch, "1 of 2 started  ·  1 failed", "Bravo: C:\\Users\\SECRET-PATH\\x was not found", "details", false, "Not started: Bravo. The PC shows why." });

        Thread.Sleep(1200);

        Answer Told = Ask("/api/s", Key: Key);

        Check("the phone is told how a launch went", Told.Status == 200 && Told.Json.GetProperty("v").TryGetProperty("p", out JsonElement Run) && Run[1].GetString() == "Launching Alpha to join a user" && Run[2].GetString().StartsWith("1 of 2 started") && Run[5].GetString() == "Not started: Bravo. The PC shows why.");
        Check("without another user's name or the text of an error", !Told.Text.Contains("SECRET"));

        Progress.Dismiss();

        // A long list is sent compressed
        List<Account> Many = Enumerable.Range(10, 300).Select(Index => new Account { Username = "Account" + Index, RobloxId = Index, SignInCookie = "COOKIE-SECRET", TrackerId = "9" + Index }).ToList();
        List<Account> Before = AccountManager.ListedAccounts;

        AccountManager.ListedAccounts = Many;

        Thread.Sleep(5200); // the lists are read every 5 seconds at most

        Answer Plain = Ask("/api/s", Key: Key), Small = Ask("/api/s", Key: Key, Brotli: true);

        Check("a long account list is sent", Plain.Status == 200 && Plain.Json.GetProperty("f").GetProperty("n").GetArrayLength() == 300 && Plain.Encoding == null);
        Check("and compressed for a browser that can read that", Small.Encoding == "br" && Small.Text == Plain.Text);
        Check("still with nothing private in it", !Plain.Text.Contains("COOKIE-SECRET"));

        AccountManager.ListedAccounts = Before;

        Thread.Sleep(5200);

        // Hidden usernames stay hidden
        AccountManager.General.Set("HideUsernames", "true");

        Thread.Sleep(5200);

        Answer Hidden = Ask("/api/s", Key: Key);

        Check("hidden usernames are hidden on the phone too", Hidden.Status == 200 && !Hidden.Text.Contains("Alpha") && !Hidden.Text.Contains("Bravo"));

        AccountManager.General.Set("HideUsernames", "false");

        Thread.Sleep(5200);

        Check("the server lets go of what it built once no phone is connected", WaitFor(() => Value("PhoneApi", "Lists") == null && Value("PhoneApi", "News") == null && Value("PhoneApi", "Json") == null, 3000));

        Control("Remove", PhoneId(0));
    }

    private static bool WaitFor(Func<bool> What, int Ms)
    {
        Stopwatch Waited = Stopwatch.StartNew();

        while (Waited.ElapsedMilliseconds < Ms)
        {
            if (What()) return true;

            Thread.Sleep(50);
        }

        return What();
    }

    private static void Commands()
    {
        Pardon();

        string Key = NewPhone();
        JsonElement Shown = Ask("/api/s", Key: Key).Json, Lists = Shown.GetProperty("f"), Choices = Shown.GetProperty("k");
        string Id(int Index) => Lists.GetProperty("i")[Index].GetString();
        string Preset(int Index) => Choices.GetProperty("p")[Index][0].GetString();
        string Game(int Index) => Choices.GetProperty("g")[Index][0].GetString();

        Answer Done = Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\"}}", Key: Key);

        Check("a preset is launched with its own accounts, game and server", Done.Status == 200 && Launched.Count == 1 && Launched[0] == "Alpha,Bravo>1234>VIP:PRIVATE-LINK-SECRET>Farm Game");
        Check("the answer does not carry the preset's server", !Done.Text.Contains("PRIVATE"));

        Done = Ask("/api/launch", $"{{\"g\":\"{Game(1)}\",\"a\":[\"{Id(2)}\",\"{Id(0)}\"]}}", Key: Key);

        Check("chosen accounts are launched into a listed game, without a server", Done.Status == 200 && Launched.Count == 2 && Launched[1] == "Alpha,Charlie>5678>>Other Game");

        Done = Ask("/api/launch", $"{{\"g\":\"{Game(1)}\",\"a\":\"{Id(1)}\"}}", Key: Key);

        Check("one chosen account can be launched", Done.Status == 200 && Launched.Count == 3 && Launched[2] == "Bravo>5678>>Other Game");

        int Before = Launched.Count;

        Check("an unknown preset is not launched", Ask("/api/launch", "{\"p\":\"AAAAAAAAAAE\"}", Key: Key).Status == 409);
        Check("an unknown game is not launched", Ask("/api/launch", $"{{\"g\":\"AAAAAAAAAAE\",\"a\":[\"{Id(0)}\"]}}", Key: Key).Status == 409);
        Check("a game can't be named by its number", Ask("/api/launch", $"{{\"g\":\"1234\",\"a\":[\"{Id(0)}\"]}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"g\":1234,\"a\":[\"{Id(0)}\"]}}", Key: Key).Status == 400);
        Check("an unknown account is not launched, nor the others with it", Ask("/api/launch", $"{{\"g\":\"{Game(0)}\",\"a\":[\"{Id(0)}\",\"AAAAAAAAAAE\"]}}", Key: Key).Status == 409);
        Check("an account's id is not a game's or a preset's", Ask("/api/launch", $"{{\"p\":\"{Id(0)}\"}}", Key: Key).Status == 409 && Ask("/api/launch", $"{{\"g\":\"{Id(0)}\",\"a\":[\"{Id(0)}\"]}}", Key: Key).Status == 409);
        Check("a launch that names nothing, or too much, is refused", Ask("/api/launch", "{}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"g\":\"{Game(0)}\"}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"g\":\"{Game(0)}\",\"a\":[]}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\",\"g\":\"{Game(0)}\",\"a\":[\"{Id(0)}\"]}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\",\"all\":true}}", Key: Key).Status == 400);
        Check("extra fields are refused", Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\",\"job\":\"x\"}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\",\"place\":99}}", Key: Key).Status == 400 && Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\",\"p\":\"{Preset(1)}\"}}", Key: Key).Status == 400);
        Check("text that is not a command is refused", Ask("/api/launch", "[]", Key: Key).Status == 400 && Ask("/api/launch", "{\"p\":{\"a\":{\"b\":{\"c\":1}}}}", Key: Key).Status == 400 && Ask("/api/launch", "{\"p\":\"" + Preset(0) + "\"} extra", Key: Key).Status == 400 && Ask("/api/launch", "", Key: Key).Status == 400);
        Check("none of those launched anything", Launched.Count == Before);

        Rested();

        Refuse = "The panic stop is on. Launch an account at the PC to allow launches again.";

        Done = Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\"}}", Key: Key);

        Check("a launch the app refuses is passed on with the reason", Done.Status == 409 && Done.Json.GetProperty("e").GetString().StartsWith("The panic stop is on") && Launched.Count == Before);

        Refuse = null;

        // A preset that changed since the phone saw it
        LaunchPreset Farm = LaunchPresets.Snapshot()[0];

        Farm.Game = 4321;
        LaunchPresets.Save();

        Check("a preset that changed since the phone saw it is not launched", Ask("/api/launch", $"{{\"p\":\"{Preset(0)}\"}}", Key: Key).Status == 409 && Launched.Count == Before);

        Farm.Game = 1234;
        LaunchPresets.Save();

        // Closing
        Rested();

        Done = Ask("/api/close", $"{{\"a\":\"{Id(1)}\"}}", Key: Key);

        Check("one account's game is closed", Done.Status == 200 && WaitFor(() => Closed.Count == 1, 2000) && Closed[0] == "Bravo" && ClosedAll == 0);
        Check("closing names one account or all, nothing else", Ask("/api/close", "{}", Key: Key).Status == 400 && Ask("/api/close", $"{{\"a\":[\"{Id(0)}\",\"{Id(1)}\"]}}", Key: Key).Status == 400 && Ask("/api/close", $"{{\"a\":\"{Id(0)}\",\"all\":true}}", Key: Key).Status == 400 && Ask("/api/close", "{\"all\":false}", Key: Key).Status == 400 && Ask("/api/close", "{\"a\":\"AAAAAAAAAAE\"}", Key: Key).Status == 409);

        Thread.Sleep(300);

        Check("none of those closed anything", Closed.Count == 1 && ClosedAll == 0);

        Done = Ask("/api/close", "{\"all\":true}", Key: Key);

        Check("every Roblox is closed", Done.Status == 200 && WaitFor(() => ClosedAll == 1, 2000) && Closed.Count == 1);

        Done = Ask("/api/panic", "{}", Key: Key);

        Check("the panic stop is pressed", Done.Status == 200 && WaitFor(() => Panics == 1, 2000));

        // As many accounts at once as a request holds, and a long name with an emoji where it is cut
        Pardon();
        Rested();

        List<Account> Few = AccountManager.ListedAccounts;
        List<Account> Many = Enumerable.Range(10, 300).Select(Index => new Account { Username = "Account" + Index, RobloxId = Index, TrackerId = "9" + Index }).ToList();

        Many[0].Username = new string('x', 46) + "\U0001F600" + "yy";
        AccountManager.ListedAccounts = Many;

        WaitFor(() => Value("PhoneApi", "Lists") == null, 3000); // no phone is connected, so the lists are made anew for the next one

        Answer Long = Ask("/api/s", Key: Key);
        JsonElement Ids = Long.Json.GetProperty("f").GetProperty("i");
        string Chosen(int Count) => string.Join(",", Enumerable.Range(1, Count).Select(Index => "\"" + Ids[Index].GetString() + "\""));

        Check("a name is not cut in the middle of an emoji", Ids.GetArrayLength() == 300 && !Long.Text.Contains("uFFFD") && !Long.Text.Contains("\uFFFD") && Long.Json.GetProperty("f").GetProperty("n")[0].GetString() == new string('x', 46) + "…");

        int Sent = Launched.Count;

        Done = Ask("/api/launch", $"{{\"g\":\"{Game(1)}\",\"a\":[{Chosen(140)}]}}", Key: Key);

        Check("140 chosen accounts are launched at once", Done.Status == 200 && Launched.Count == Sent + 1 && Launched[Sent].Split('>')[0].Split(',').Length == 140);

        Done = Ask("/api/launch", $"{{\"g\":\"{Game(1)}\",\"a\":[{Chosen(141)}]}}", Key: Key);

        Check("one more than that is refused, and nothing is launched", Done.Status == 400 && Launched.Count == Sent + 1);
        Check("the page knows that number", Ask("/").Text.Contains("if (ids.length > 140)"));

        AccountManager.ListedAccounts = Few;

        // Too many commands
        Pardon();
        Rested();

        int Refused = 0, Accepted = 0;

        for (int Index = 0; Index < 40; Index++)
        {
            int Status = Ask("/api/close", "{\"a\":\"AAAAAAAAAAE\"}", Key: Key).Status;

            if (Status == 429) Refused++;
            else if (Status == 409) Accepted++;

            if (Index % 20 == 19) Pardon();
        }

        Check("a phone that sends too many commands in a minute is slowed down", Refused > 0 && Accepted > 0 && Accepted + Refused == 40 && Accepted <= 30);
        Check("looking is still allowed then", Ask("/api/s", Key: Key).Status == 200);

        Pardon();

        // Unpairing from the phone
        Answer Bye = Ask("/api/bye", "{}", Key: Key);

        Check("a phone can unpair itself", Bye.Status == 200 && Bye.Cookie != null && Bye.Cookie.Contains("Max-Age=0") && Phones.Count == 0 && Ask("/api/s", Key: Key).Status == 401);

        Pardon();
    }

    private static void Limits()
    {
        Pardon();

        // Eight connections from one address, and the ninth is dropped
        List<TcpClient> Held = new List<TcpClient>();
        List<SslStream> Lines = new List<SslStream>();

        try
        {
            for (int Index = 0; Index < 8; Index++)
            {
                TcpClient Client = new TcpClient();

                Client.Connect(IPAddress.Loopback, Port);

                SslStream Secure = new SslStream(Client.GetStream(), false, (a, b, c, d) => true);

                Secure.AuthenticateAsClient("127.0.0.1");

                Held.Add(Client);
                Lines.Add(Secure);
            }

            Check("a ninth connection from one address is dropped", Raw(Head(), true, 1500) == string.Empty);
        }
        finally
        {
            foreach (SslStream Each in Lines) Each.Dispose();
            foreach (TcpClient Each in Held) Each.Dispose();
        }

        Check("and room is made again when they close", WaitFor(() => Raw(Head()).StartsWith("HTTP/1.1 200"), 3000));

        Pardon();

        // Connecting too fast
        int Dropped = 0;

        for (int Index = 0; Index < 70; Index++)
        {
            try
            {
                using TcpClient Client = new TcpClient();

                Client.Connect(IPAddress.Loopback, Port);
                Client.ReceiveTimeout = 1000;

                using SslStream Secure = new SslStream(Client.GetStream(), false, (a, b, c, d) => true);

                Secure.AuthenticateAsClient("127.0.0.1");
            }
            catch (Exception x) when (x is IOException || x is SocketException || x is System.Security.Authentication.AuthenticationException) { Dropped++; }
        }

        Check("an address that connects too fast is dropped for a moment", Dropped >= 5 && Dropped <= 15);

        Pardon();

        // A phone that hangs up while its question is held gives its place back at once, not when the wait is over
        string Key = NewPhone();
        JsonElement Now = Ask("/api/s", Key: Key).Json;

        Check("nothing is open before the phone asks", WaitFor(() => (int)Server.GetType().GetField("Open", Any).GetValue(Server) == 0, 5000));

        using (TcpClient Client = new TcpClient())
        {
            Client.Connect(IPAddress.Loopback, Port);

            using SslStream Secure = new SslStream(Client.GetStream(), false, (a, b, c, d) => true);

            Secure.AuthenticateAsClient("127.0.0.1");

            byte[] Bytes = Encoding.ASCII.GetBytes(Head($"/api/s?a={Now.GetProperty("a").GetString()}&c={Now.GetProperty("c").GetString()}&l={Now.GetProperty("l").GetString()}&w=1", $"X-Phone: 1\r\nCookie: __Host-ram={Key}\r\n"));

            Secure.Write(Bytes, 0, Bytes.Length);
            Secure.Flush();

            Thread.Sleep(1500);

            Check("a question is held while there is no news", (int)Server.GetType().GetField("Open", Any).GetValue(Server) == 1);
        }

        Check("a phone that hangs up while it waits gives its place back at once", WaitFor(() => (int)Server.GetType().GetField("Open", Any).GetValue(Server) == 0, 3000));

        Control("Remove", PhoneId(0));
        Pardon();

        Check("idle connections hold no buffers and end by themselves", WaitFor(() => (int)Server.GetType().GetField("Open", Any).GetValue(Server) == 0, 5000));
    }

    private static void Restart()
    {
        Pardon();

        string Key = NewPhone();
        int Before = Port;
        string Certificate = Convert.ToHexString((byte[])Value("PhoneControl", "Data").GetType().GetField("Certificate").GetValue(Value("PhoneControl", "Data")));

        Control("Stop");

        Check("closing the app stops the server", Server == null && !CanConnect(Before));

        // The app starts again
        Put("PhoneControl", "Started", false);
        Put("PhoneControl", "Stopped", false);

        Control("Start");

        Check("it is on again after a restart, on the same port", (bool)Value("PhoneControl", "Running") && Port == Before);
        Check("with the same certificate, so the phone does not warn again", Convert.ToHexString((byte[])Value("PhoneControl", "Data").GetType().GetField("Certificate").GetValue(Value("PhoneControl", "Data"))) == Certificate);
        Check("and the phone is still paired", Phones.Count == 1 && Ask("/api/s", Key: Key).Status == 200);

        Answer First = Ask("/api/s", Key: Key);
        string Old = First.Json.GetProperty("k").GetProperty("p")[0][0].GetString();

        Control("SetOn", false);
        Control("SetOn", true);

        Root = $"https://127.0.0.1:{Port}";

        Check("turned off and on, the phone is still paired", Ask("/api/s", Key: Key).Status == 200);

        // Turned on in Settings before the start-up work ran: that work must leave the phones in memory alone
        object Held = Value("PhoneControl", "Data");

        Put("PhoneControl", "Started", false);
        Control("Start");

        Check("starting up after it was turned on changes nothing", ReferenceEquals(Value("PhoneControl", "Data"), Held) && (bool)Value("PhoneControl", "Running") && Ask("/api/s", Key: Key).Status == 200);
        Check("ids are new each time the server starts", Ask("/api/s", Key: Key).Json.GetProperty("k").GetProperty("p")[0][0].GetString() != Old && Ask("/api/launch", $"{{\"p\":\"{Old}\"}}", Key: Key).Status == 409);

        // Reaching it from anywhere is a setting of its own
        Control("SetAnywhere", true);

        Check("the Anywhere setting is kept", (bool)Value("PhoneControl", "Anywhere") && (bool)Value("PhoneControl", "Running") && Ask("/api/s", Key: Key).Status == 200);

        Control("SetAnywhere", false);

        // A file from another PC, or a damaged one
        Control("Stop");

        File.WriteAllBytes(Path.Combine(Work, "PhoneControl.dat"), RandomNumberGenerator.GetBytes(600));

        Put("PhoneControl", "Started", false);
        Put("PhoneControl", "Stopped", false);

        Control("Start");

        Check("a file from another PC leaves it off with no phones", !(bool)Value("PhoneControl", "On") && !(bool)Value("PhoneControl", "Running") && Phones.Count == 0);

        Control("SetOn", true);

        Root = $"https://127.0.0.1:{Port}";

        Check("and it can be turned on again, with the old key refused", (bool)Value("PhoneControl", "Running") && Ask("/api/s", Key: Key).Status == 401);
    }

    private static void Firewall()
    {
        MethodInfo Arguments = T("PhoneFirewall").GetMethod("AddArguments", Any);
        string For(int OnPort, bool Anywhere, string Program) => (string)Arguments.Invoke(null, new object[] { OnPort, Anywhere, Program, false });

        string Home = For(47823, false, @"C:\Program Files\Account Manager\Roblox Account Manager.exe"), Far = For(47900, true, @"C:\Apps\Manager.exe");

        Check("the firewall rule opens one port for this app, from the home network only", Home != null && System.Text.RegularExpressions.Regex.Replace(Home, "-home-[0-9A-F]{8} ", "-home ") == "advfirewall firewall add rule name=FlamsAccountManagerPhone-47823-home dir=in action=allow program=\"C:\\Program Files\\Account Manager\\Roblox Account Manager.exe\" protocol=TCP localport=47823 profile=private remoteip=LocalSubnet");
        Check("or from Tailscale's addresses only", Far != null && Far.Contains("name=FlamsAccountManagerPhone-47900-tailscale-") && Far.EndsWith("localport=47900 profile=any remoteip=100.64.0.0/10") && !Far.Contains("LocalSubnet"));
        Check("a copy of the app in another folder needs its own rule", For(47823, false, @"C:\One\a.exe").Split(' ')[4] != For(47823, false, @"C:\Two\a.exe").Split(' ')[4]);
        Check("nothing can be slipped into the rule through the app's path or the port", For(47823, false, "C:\\a\" dir=out \"b.exe") == null && For(47823, false, @"C:\%TEMP%\a.exe") == null && For(47823, false, "relative.exe") == null && For(47823, false, null) == null && For(80, false, @"C:\a.exe") == null && For(70000, false, @"C:\a.exe") == null);
    }

    private static void Backup()
    {
        Type Backups = T("Backups");
        string[] Single = (string[])Backups.GetField("SingleFiles", Any).GetValue(null);

        Check("its file is not part of a backup", !Single.Any(Each => Each.Contains("Phone", StringComparison.OrdinalIgnoreCase)));

        MethodInfo Allowed = Backups.GetMethods(Any).FirstOrDefault(Each => Each.ReturnType == typeof(bool) && Each.GetParameters().Length == 1 && Each.GetParameters()[0].ParameterType == typeof(string) && Each.Name.Contains("Allow", StringComparison.OrdinalIgnoreCase));

        if (Allowed != null) Check("and a backup can't bring one in", !(bool)Allowed.Invoke(null, new object[] { "PhoneControl.dat" }));

        string Merged = (string)Backups.GetMethod("MergeSettings", Any).Invoke(null, new object[] { Encoding.UTF8.GetBytes("[General]\nPhoneScripts=true\nHideUsernames=true\n") });

        Check("a backup can't allow phones to run scripts", Merged.Contains("HideUsernames=true") && !Merged.Contains("PhoneScripts=true"));

        Check("its switch is not in the settings file", !File.Exists(Path.Combine(Work, "RAMSettings.ini")) || !File.ReadAllText(Path.Combine(Work, "RAMSettings.ini")).Contains("Phone", StringComparison.OrdinalIgnoreCase));
    }
}
