using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>A part of the request that is still in the buffer it was read into.</summary>
    internal struct Slice
    {
        public int Start, Length;

        public Slice(int Start, int Length) { this.Start = Start; this.Length = Length; }

        public readonly ReadOnlySpan<byte> In(byte[] Buffer) => Buffer.AsSpan(Start, Length);
    }

    /// <summary>
    /// The first lines of a request, read strictly: anything unusual is refused instead of guessed at. Only what the phone
    /// page sends is understood (GET and POST, a body with a stated length, one of each header that matters).
    /// </summary>
    internal struct PhoneHead
    {
        public const string CookieName = "__Host-ram";

        /// <summary>Holds the key of a phone that handed in the code until it is allowed at the PC, so a key it had before is not lost if it is turned away.</summary>
        public const string WaitingCookieName = "__Host-ramw";

        public bool Post, Close, Brotli, Marked, Json, CrossSite, HasOrigin, HasCookie;
        public Slice Path, Query, Host, Key, WaitingKey, Origin, Agent, Match;
        public int ContentLength;

        private const int LongestTarget = 200, MostHeaders = 64;

        public static bool TryParse(byte[] Buffer, int Length, out PhoneHead Head)
        {
            Head = default;

            ReadOnlySpan<byte> All = Buffer.AsSpan(0, Length);
            int LineEnd = All.IndexOf("\r\n"u8);

            if (LineEnd < 0) return false;

            ReadOnlySpan<byte> Line = All.Slice(0, LineEnd);
            int First = Line.IndexOf((byte)' '), Last = Line.LastIndexOf((byte)' ');

            if (First <= 0 || Last <= First + 1) return false;

            ReadOnlySpan<byte> Method = Line.Slice(0, First), Target = Line.Slice(First + 1, Last - First - 1), Version = Line.Slice(Last + 1);

            if (Method.SequenceEqual("POST"u8)) Head.Post = true;
            else if (!Method.SequenceEqual("GET"u8)) return false;

            if (Version.SequenceEqual("HTTP/1.0"u8)) Head.Close = true;
            else if (!Version.SequenceEqual("HTTP/1.1"u8)) return false;

            if (Target.Length == 0 || Target.Length > LongestTarget || Target[0] != (byte)'/') return false;

            foreach (byte Each in Target) if (Each <= 0x20 || Each >= 0x7F) return false;

            int Question = Target.IndexOf((byte)'?');

            Head.Path = new Slice(First + 1, Question < 0 ? Target.Length : Question);
            Head.Query = Question < 0 ? default : new Slice(First + 2 + Question, Target.Length - Question - 1);

            int At = LineEnd + 2, Count = 0;
            bool SawLength = false, SawHost = false;

            while (true)
            {
                ReadOnlySpan<byte> Rest = All.Slice(At);
                int End = Rest.IndexOf("\r\n"u8);

                if (End == 0) break;
                if (End < 0 || ++Count > MostHeaders) return false;

                Line = Rest.Slice(0, End);

                if (Line.IndexOfAny((byte)'\r', (byte)'\n', (byte)0) >= 0) return false;

                int Colon = Line.IndexOf((byte)':');

                if (Colon <= 0) return false;

                ReadOnlySpan<byte> Name = Line.Slice(0, Colon);

                if (Name.IndexOfAny((byte)' ', (byte)'\t') >= 0) return false; // also a line that carries on the one before

                int From = Colon + 1, To = Line.Length;

                while (From < To && (Line[From] == ' ' || Line[From] == '\t')) From++;
                while (To > From && (Line[To - 1] == ' ' || Line[To - 1] == '\t')) To--;

                ReadOnlySpan<byte> Value = Line.Slice(From, To - From);
                Slice Where = new Slice(At + From, To - From);

                if (Is(Name, "host"u8))
                {
                    if (SawHost) return false;

                    SawHost = true;
                    Head.Host = Where;
                }
                else if (Is(Name, "content-length"u8))
                {
                    if (SawLength || Value.Length == 0 || Value.Length > 5) return false;

                    SawLength = true;

                    foreach (byte Digit in Value)
                    {
                        if (Digit < '0' || Digit > '9') return false;

                        Head.ContentLength = Head.ContentLength * 10 + (Digit - '0');
                    }
                }
                else if (Is(Name, "transfer-encoding"u8)) return false; // a body in pieces is never sent by the page
                else if (Is(Name, "cookie"u8))
                {
                    if (Head.HasCookie) return false;

                    Head.HasCookie = true;
                    Head.Key = FindCookie(Value, At + From, "__Host-ram="u8);
                    Head.WaitingKey = FindCookie(Value, At + From, "__Host-ramw="u8);
                }
                else if (Is(Name, "origin"u8))
                {
                    if (Head.HasOrigin) return false;

                    Head.HasOrigin = true;
                    Head.Origin = Where;
                }
                else if (Is(Name, "user-agent"u8)) Head.Agent = Where;
                else if (Is(Name, "if-none-match"u8)) Head.Match = Where;
                else if (Is(Name, "accept-encoding"u8)) Head.Brotli |= HasWord(Value, "br"u8);
                else if (Is(Name, "connection"u8)) Head.Close |= HasWord(Value, "close"u8);
                else if (Is(Name, "x-phone"u8)) Head.Marked = Value.SequenceEqual("1"u8);
                else if (Is(Name, "content-type"u8)) Head.Json = Value.Length >= 16 && Is(Value.Slice(0, 16), "application/json"u8) && (Value.Length == 16 || Value[16] == ';');
                else if (Is(Name, "sec-fetch-site"u8)) Head.CrossSite |= !Value.SequenceEqual("same-origin"u8) && !Value.SequenceEqual("none"u8);

                At += End + 2;
            }

            return SawHost && At + 2 == Length && (Head.Post || Head.ContentLength == 0);
        }

        private static bool Is(ReadOnlySpan<byte> Text, ReadOnlySpan<byte> Lower) => Ascii.EqualsIgnoreCase(Text, Lower);

        // One of the words of a comma-separated list, with nothing after it but ";..."
        private static bool HasWord(ReadOnlySpan<byte> List, ReadOnlySpan<byte> Word)
        {
            while (List.Length > 0)
            {
                int Comma = List.IndexOf((byte)',');
                ReadOnlySpan<byte> Each = (Comma < 0 ? List : List.Slice(0, Comma)).Trim((byte)' ');

                if (Each.Length >= Word.Length && Is(Each.Slice(0, Word.Length), Word) && (Each.Length == Word.Length || Each[Word.Length] == ';')) return true;
                if (Comma < 0) break;

                List = List.Slice(Comma + 1);
            }

            return false;
        }

        private static Slice FindCookie(ReadOnlySpan<byte> Value, int Offset, ReadOnlySpan<byte> Wanted)
        {
            int At = 0;

            while (At < Value.Length)
            {
                while (At < Value.Length && Value[At] == ' ') At++;

                int End = Value.Slice(At).IndexOf((byte)';');

                End = End < 0 ? Value.Length : At + End;

                if (Value.Slice(At, End - At).StartsWith(Wanted)) return new Slice(Offset + At + Wanted.Length, End - At - Wanted.Length);

                At = End + 1;
            }

            return default;
        }

        /// <summary>
        /// True when Text is "a.b.c.d:port" with this port and the very address the connection arrived at. A name is never
        /// accepted, so a web page can't reach the server through a name that it points at this PC.
        /// </summary>
        public static bool IsOwnAddress(ReadOnlySpan<byte> Text, int Port, uint Reached)
        {
            uint Named = 0;

            int Colon = Text.IndexOf((byte)':');
            ReadOnlySpan<byte> Address = Colon < 0 ? Text : Text.Slice(0, Colon);

            if (Colon >= 0 && (!Utf8Parser.TryParse(Text.Slice(Colon + 1), out int Given, out int Used) || Used != Text.Length - Colon - 1 || Given != Port)) return false;
            if (Colon < 0 && Port != 443) return false;

            int Parts = 0;

            while (true)
            {
                int Dot = Address.IndexOf((byte)'.');
                ReadOnlySpan<byte> Part = Dot < 0 ? Address : Address.Slice(0, Dot);

                if (Part.Length == 0 || Part.Length > 3) return false;

                int Number = 0;

                foreach (byte Digit in Part)
                {
                    if (Digit < '0' || Digit > '9') return false;

                    Number = Number * 10 + (Digit - '0');
                }

                if (Number > 255) return false;

                Named = Named << 8 | (uint)Number;
                Parts++;

                if (Dot < 0) break;

                Address = Address.Slice(Dot + 1);
            }

            return Parts == 4 && Named == Reached;
        }
    }

    /// <summary>What goes back to the phone.</summary>
    internal struct PhoneReply
    {
        public int Status;
        public ReadOnlyMemory<byte> Body;
        public byte[] Type;   // the body's kind, or null without a body
        public byte[] Extra;  // more header lines, each with its line end
        public byte[] Cookie;  // a Set-Cookie value, or null. Made for this answer alone and wiped once it is sent: it may hold a phone's key.
        public byte[] Cookie2; // a second one, or null
        public bool Brotli, Close, Strike;

        public static PhoneReply Empty(int Status, bool Close = false) => new PhoneReply { Status = Status, Close = Close };
    }

    /// <summary>A phone asked for what is new and may be kept waiting for it.</summary>
    internal struct PhoneWait
    {
        public bool Needed, Hold, Brotli;
        public ulong Lists, Choices, Live;
        public PairedPhone Phone;
        public byte[] Cookie; // a Set-Cookie value the answer has to carry, or null
    }

    /// <summary>
    /// The listener for phone control: encrypted connections only, with the app's own certificate, and only from the home
    /// network (and Tailscale's, when that is chosen). Anything from another address is dropped before a byte is read.
    ///
    /// It is built to hold very little: a connection that is waiting for its next request holds no buffer, buffers come
    /// from the shared pool and are wiped when given back, and there are caps on connections (in all and per address), on
    /// how fast one address may connect, on the size of a request, and on how long every step may take. An address that
    /// keeps presenting wrong keys or codes is shut out for a while.
    /// </summary>
    internal sealed class PhoneServer : IDisposable
    {
        private const int MostConnections = 24, MostPerAddress = 8, MostVisitors = 128, HeadLimit = 8192, BodyLimit = 2048;
        private const int ConnectsPerWindow = 60, WindowMs = 10000, StrikesAllowed = 10, StrikeWindowMs = 600000, BlockMs = 600000;

        private static readonly TimeSpan HandshakeTime = TimeSpan.FromSeconds(10), IdleTime = TimeSpan.FromSeconds(40), RequestTime = TimeSpan.FromSeconds(10),
            WorkTime = TimeSpan.FromSeconds(45), WriteTime = TimeSpan.FromSeconds(15);

        private sealed class Visitor
        {
            public int Open, Connects, Strikes;
            public long WindowStart, StrikeStart, BlockedUntil;
        }

        private readonly TcpListener Listener;
        private readonly X509Certificate2 Certificate;
        private readonly SslServerAuthenticationOptions Tls;

        /// <summary>A name this PC has in Tailscale's network, with the certificate for it.</summary>
        internal sealed class Trusted
        {
            public string Name;
            public byte[] Host; // the name and port as a browser sends them
            public string Print; // the certificate's fingerprint and end, kept apart: they are asked for after it may have been let go
            public DateTime Until;
            public X509Certificate2 Certificate;
            public SslServerAuthenticationOptions Tls;
        }

        private volatile Trusted Named; // null while there is none; the address with the app's own certificate always works beside it
        private readonly List<X509Certificate2> Replaced = new List<X509Certificate2>(); // under Visitors: a handshake may still use one, so they are let go with the server
        private bool LetGo;             // under Visitors
        private readonly CancellationTokenSource Ending = new CancellationTokenSource();
        private readonly Dictionary<uint, Visitor> Visitors = new Dictionary<uint, Visitor>();
        private readonly bool Anywhere;
        private int Open; // under Visitors

        public int Port { get; }

        /// <summary>Starts listening, or throws SocketException when the port is taken. The certificate becomes the server's.</summary>
        public PhoneServer(X509Certificate2 Certificate, int Port, bool Anywhere)
        {
            this.Certificate = Certificate;
            this.Anywhere = Anywhere;
            this.Port = Port;

            Tls = OptionsFor(Certificate, null);

            Listener = new TcpListener(IPAddress.Any, Port) { ExclusiveAddressUse = true };
            Listener.Start(16);

            PhoneApi.Begin(Port);

            Accepting = Task.Run(Accept);
        }

        private static SslServerAuthenticationOptions OptionsFor(X509Certificate2 Certificate, X509Certificate2Collection Between) => new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(Certificate, Between, true),
            EnabledSslProtocols = SslProtocols.Tls13, // the newest only; see PhoneControl.Open for Windows versions that lack it
            ClientCertificateRequired = false,
            AllowRenegotiation = false,
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 }
        };

        /// <summary>The trusted name phones can use, or null when there is none or its certificate has run out.</summary>
        public string TrustedName => Named is Trusted Now && DateTime.Now < Now.Until ? Now.Name : null;

        /// <summary>True when this is the name and certificate in use already.</summary>
        public bool Uses(string Name, X509Certificate2 Certificate) => Named is Trusted Now && Now.Name == Name && Now.Print == Certificate.Thumbprint;

        /// <summary>Gets a name ready for <see cref="Use"/>. Takes a moment, so not under a lock.</summary>
        public Trusted Prepare(string Name, X509Certificate2 Certificate, X509Certificate2Collection Between) =>
            new Trusted { Name = Name, Host = Encoding.ASCII.GetBytes($"{Name}:{Port}"), Certificate = Certificate, Print = Certificate.Thumbprint, Until = Certificate.NotAfter, Tls = OptionsFor(Certificate, Between) };

        /// <summary>From now on phones can use this name too; null takes the name away. The certificate becomes the server's.</summary>
        public void Use(Trusted Next)
        {
            lock (Visitors)
            {
                if (LetGo) { Next?.Certificate.Dispose(); return; }

                if (Named != null) Replaced.Add(Named.Certificate);

                Named = Next;
            }
        }

        private void LetCertificatesGo() // under Visitors
        {
            LetGo = true;

            Trusted Last = Named;

            Named = null;
            Last?.Certificate.Dispose();
            Certificate.Dispose();

            foreach (X509Certificate2 Each in Replaced) Each.Dispose();

            Replaced.Clear();
        }

        private readonly Task Accepting;

        public void Dispose()
        {
            try { Ending.Cancel(); } catch (ObjectDisposedException) { }

            Listener.Stop(); // open connections end through Ending

            PhoneApi.End();

            // A moment for the connections to end, so the certificate (and the key file Windows keeps for it) is let go before the app may close
            try { Accepting.Wait(1000); } catch (AggregateException) { }

            for (int Try = 0; Try < 50; Try++)
            {
                lock (Visitors) if (Open == 0) break;

                Thread.Sleep(20);
            }
        }

        private async Task Accept()
        {
            try
            {
                while (!Ending.IsCancellationRequested)
                {
                    Socket Client;

                    try { Client = await Listener.AcceptSocketAsync(Ending.Token); }
                    catch (SocketException) { await Task.Delay(200, Ending.Token); continue; }

                    try
                    {
                        uint Address = Client.RemoteEndPoint is IPEndPoint Remote ? PhoneControl.ToNumber(Remote.Address) : 0;
                        uint Reached = Client.LocalEndPoint is IPEndPoint Here ? PhoneControl.ToNumber(Here.Address) : 0;

                        if (!PhoneControl.IsAllowed(Address, Reached, Anywhere) || !Admit(Address))
                        {
                            Client.Close(0); // dropped at once, nothing is read or sent
                            continue;
                        }

                        _ = Serve(Client, Address, Reached);
                    }
                    catch (Exception x) when (x is SocketException || x is ObjectDisposedException) // one connection going wrong never ends the listening
                    {
                        Client.Dispose();
                    }
                }
            }
            catch (Exception x) when (x is OperationCanceledException || x is ObjectDisposedException) { }
            catch (Exception x) { Program.Logger.Error($"Phone control stopped listening: {x}"); }
            finally
            {
                // Stopped by something else than being turned off: nothing stays bound, and Settings says so
                if (!Ending.IsCancellationRequested)
                {
                    try { Listener.Stop(); } catch (SocketException) { }

                    _ = Task.Run(() => PhoneControl.Failed(this));
                }

                // Only once nothing can use it any more; connections still open end by themselves and need neither
                lock (Visitors)
                {
                    if (Open == 0) LetCertificatesGo();
                    else Abandoned = true;
                }
            }
        }

        private bool Abandoned; // under Visitors: the last connection to end lets go of the certificate

        private bool Admit(uint Address)
        {
            long Now = Environment.TickCount64;

            lock (Visitors)
            {
                if (Open >= MostConnections) return false;

                if (!Visitors.TryGetValue(Address, out Visitor Known))
                {
                    if (Visitors.Count >= MostVisitors) Forget(Now);
                    if (Visitors.Count >= MostVisitors) return false;

                    Visitors[Address] = Known = new Visitor { WindowStart = Now };
                }

                if (Now < Known.BlockedUntil || Known.Open >= MostPerAddress) return false;

                if (Now - Known.WindowStart >= WindowMs) { Known.WindowStart = Now; Known.Connects = 0; }

                if (++Known.Connects > ConnectsPerWindow) return false;

                Known.Open++;
                Open++;

                return true;
            }
        }

        // Addresses with nothing open and nothing held against them; under Visitors
        private void Forget(long Now)
        {
            List<uint> Done = null;

            foreach (KeyValuePair<uint, Visitor> Each in Visitors)
                if (Each.Value.Open == 0 && Now >= Each.Value.BlockedUntil && Now - Each.Value.WindowStart >= WindowMs && (Each.Value.Strikes == 0 || Now - Each.Value.StrikeStart >= StrikeWindowMs))
                    (Done ??= new List<uint>()).Add(Each.Key);

            if (Done != null) foreach (uint Each in Done) Visitors.Remove(Each);
        }

        private void Leave(uint Address)
        {
            bool Idle, Last;

            lock (Visitors)
            {
                if (Visitors.TryGetValue(Address, out Visitor Known)) Known.Open--;

                Idle = --Open == 0;
                Last = Idle && Abandoned;

                if (Idle) Forget(Environment.TickCount64);
            }

            if (Idle) PhoneApi.Rest(); // no phone is looking: what was built for them is let go
            if (Last) lock (Visitors) LetCertificatesGo();
        }

        /// <summary>A wrong key or pairing code came from this address. Too many and it is shut out for ten minutes.</summary>
        private void Strike(uint Address)
        {
            long Now = Environment.TickCount64;

            lock (Visitors)
            {
                if (!Visitors.TryGetValue(Address, out Visitor Known)) return;

                if (Now - Known.StrikeStart >= StrikeWindowMs) { Known.StrikeStart = Now; Known.Strikes = 0; }

                if (++Known.Strikes < StrikesAllowed) return;

                Known.Strikes = 0;
                Known.BlockedUntil = Now + BlockMs;
            }

            Program.Logger.Warn($"Phone control: {new IPAddress(new[] { (byte)(Address >> 24), (byte)(Address >> 16), (byte)(Address >> 8), (byte)Address })} sent too many wrong keys or codes and is shut out for 10 minutes");
        }

        private async Task Serve(Socket Client, uint Address, uint Reached)
        {
            SslStream Secure = null;
            CancellationTokenSource Limit = null;

            try
            {
                Client.NoDelay = true;

                Secure = new SslStream(new NetworkStream(Client, true), false);
                Limit = CancellationTokenSource.CreateLinkedTokenSource(Ending.Token);

                Limit.CancelAfter(HandshakeTime);

                // The certificate that fits what the phone asked for: the trusted one for the trusted name, otherwise the app's own
                await Secure.AuthenticateAsServerAsync((Stream, Hello, State, Cancel) =>
                    new ValueTask<SslServerAuthenticationOptions>(Named is Trusted Now && string.Equals(Hello.ServerName, Now.Name, StringComparison.OrdinalIgnoreCase) ? Now.Tls : Tls), null, Limit.Token);
                await Talk(Secure, Address, Reached, Limit);
            }
            catch (Exception x) when (x is IOException || x is AuthenticationException || x is OperationCanceledException || x is SocketException || x is ObjectDisposedException || x is System.ComponentModel.Win32Exception) { } // gone, too slow, or not speaking TLS
            catch (Exception x) { Program.Logger.Error($"Phone control: a connection failed: {x}"); }
            finally
            {
                if (Secure != null) Secure.Dispose(); // closes the socket too
                else Client.Dispose();

                Limit?.Dispose();

                Leave(Address);
            }
        }

        private async Task Talk(SslStream Secure, uint Address, uint Reached, CancellationTokenSource Limit)
        {
            Task<int> Next = null; // the wait for the phone's next bytes, when it was already begun while a question was held

            try
            {
                while (true)
                {
                    // Waiting for the next request holds no buffer
                    Limit.CancelAfter(IdleTime);

                    await (Next ?? Secure.ReadAsync(Memory<byte>.Empty, Limit.Token).AsTask());

                    Next = null;

                    if (!await Answer(Secure, Address, Reached, Limit, Began => Next = Began)) return;
                }
            }
            finally
            {
                if (Next != null) _ = Next.ContinueWith(Ended => _ = Ended.Exception, TaskContinuationOptions.OnlyOnFaulted); // the connection closed under it
            }
        }

        // One request and its answer; false when the connection is done
        private async Task<bool> Answer(SslStream Secure, uint Address, uint Reached, CancellationTokenSource Limit, Action<Task<int>> Watching)
        {
            {

                Limit.CancelAfter(RequestTime);

                PhoneReply Reply;
                PhoneWait Wait = default;
                bool Close;
                byte[] Buffer = ArrayPool<byte>.Shared.Rent(HeadLimit + BodyLimit);

                try
                {
                    int Filled = 0, HeadEnd = -1;

                    while (HeadEnd < 0)
                    {
                        if (Filled >= HeadLimit) { await Send(Secure, PhoneReply.Empty(431, true), Limit); return false; }

                        int Read = await Secure.ReadAsync(Buffer.AsMemory(Filled, HeadLimit - Filled), Limit.Token);

                        if (Read == 0) return false;

                        int From = Math.Max(0, Filled - 3);

                        Filled += Read;
                        HeadEnd = Buffer.AsSpan(From, Filled - From).IndexOf("\r\n\r\n"u8);

                        if (HeadEnd >= 0) HeadEnd += From + 4;
                    }

                    if (!PhoneHead.TryParse(Buffer, HeadEnd, out PhoneHead Head)) { await Send(Secure, PhoneReply.Empty(400, true), Limit); return false; }

                    bool Code = Head.Post && PhoneApi.TakesCode(Head.Path.In(Buffer));

                    if (Head.ContentLength > (Code ? PhoneApi.CodeBodyLimit : BodyLimit)) { await Send(Secure, PhoneReply.Empty(413, true), Limit); return false; }

                    int Total = HeadEnd + Head.ContentLength;

                    if (Filled > Total) { await Send(Secure, PhoneReply.Empty(400, true), Limit); return false; } // a second request sent before the first was answered: the page never does

                    if (Total > Buffer.Length) // a script
                    {
                        byte[] Larger = ArrayPool<byte>.Shared.Rent(Total);

                        Buffer.AsSpan(0, Filled).CopyTo(Larger);
                        ArrayPool<byte>.Shared.Return(Buffer, true);
                        Buffer = Larger;
                    }

                    while (Filled < Total)
                    {
                        int Read = await Secure.ReadAsync(Buffer.AsMemory(Filled, Total - Filled), Limit.Token);

                        if (Read == 0) return false;

                        Filled += Read;
                    }

                    Reply = PhoneApi.Handle(Buffer, in Head, HeadEnd, Port, Address, Reached, Named?.Host, Ending.Token, out Wait);
                    Close = Head.Close;
                }
                finally { ArrayPool<byte>.Shared.Return(Buffer, true); } // wiped: it held the phone's key

                if (Wait.Needed)
                {
                    Limit.CancelAfter(WorkTime);

                    // A phone that hangs up while its question is held is noticed at once, instead of keeping its place until the wait is over
                    Task<int> Gone = Secure.ReadAsync(Memory<byte>.Empty, Limit.Token).AsTask();

                    Watching(Gone);

                    try { Reply = await PhoneApi.WaitForNews(Wait, Gone, Limit.Token); }
                    catch
                    {
                        if (Wait.Cookie != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(Wait.Cookie); // never left behind with a key in it

                        throw;
                    }

                    bool Hung = Gone.IsCompleted && Reply.Status == 204 && Reply.Close;

                    if (Wait.Cookie != null && !Hung && Reply.Cookie == null && Reply.Status != 401) Reply.Cookie = Wait.Cookie;
                    else if (Wait.Cookie != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(Wait.Cookie); // not sent this time; the next request moves it

                    if (Hung) return false;
                }

                if (Close) Reply.Close = true; // asked for by the request; set here so the answer after a wait keeps it

                if (Reply.Strike) Strike(Address);

                await Send(Secure, Reply, Limit);

                return !Reply.Close;
            }
        }

        private static async Task Send(SslStream Secure, PhoneReply Reply, CancellationTokenSource Limit)
        {
            Limit.CancelAfter(WriteTime);

            int Extra = (Reply.Extra?.Length ?? 0) + (Reply.Cookie?.Length ?? 0) + (Reply.Cookie2?.Length ?? 0) + 16;
            bool Together = Reply.Body.Length <= 4096; // small answers leave as one piece
            byte[] Buffer = ArrayPool<byte>.Shared.Rent(256 + Extra + (Together ? Reply.Body.Length : 0));

            try
            {
                int At = 0;

                Put(Buffer, ref At, "HTTP/1.1 "u8);
                Put(Buffer, ref At, Reply.Status);
                Put(Buffer, ref At, StatusText(Reply.Status));
                Put(Buffer, ref At, Reply.Extra == null ? "\r\nCache-Control: no-store\r\n"u8 : "\r\n"u8); // the page brings its own

                if (Reply.Status != 204 && Reply.Status != 304)
                {
                    Put(Buffer, ref At, "Content-Length: "u8);
                    Put(Buffer, ref At, Reply.Body.Length);
                    Put(Buffer, ref At, "\r\n"u8);
                }

                if (Reply.Type != null)
                {
                    Put(Buffer, ref At, "Content-Type: "u8);
                    Put(Buffer, ref At, Reply.Type);
                    Put(Buffer, ref At, "\r\nX-Content-Type-Options: nosniff\r\n"u8);
                }

                if (Reply.Brotli) Put(Buffer, ref At, "Content-Encoding: br\r\n"u8);
                if (Reply.Extra != null) Put(Buffer, ref At, Reply.Extra);

                if (Reply.Cookie != null)
                {
                    Put(Buffer, ref At, "Set-Cookie: "u8);

                    Put(Buffer, ref At, Reply.Cookie);

                    Put(Buffer, ref At, "\r\n"u8);
                }

                if (Reply.Cookie2 != null)
                {
                    Put(Buffer, ref At, "Set-Cookie: "u8);

                    Put(Buffer, ref At, Reply.Cookie2);

                    Put(Buffer, ref At, "\r\n"u8);
                }

                if (Reply.Close) Put(Buffer, ref At, "Connection: close\r\n"u8);

                Put(Buffer, ref At, "\r\n"u8);

                if (Together)
                {
                    Reply.Body.Span.CopyTo(Buffer.AsSpan(At));
                    At += Reply.Body.Length;
                }

                await Secure.WriteAsync(Buffer.AsMemory(0, At), Limit.Token);

                if (!Together) await Secure.WriteAsync(Reply.Body, Limit.Token);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(Buffer, Reply.Cookie != null || Reply.Cookie2 != null); // wiped when it held a new key

                if (Reply.Cookie != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(Reply.Cookie);
                if (Reply.Cookie2 != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(Reply.Cookie2);
            }
        }

        private static void Put(byte[] Buffer, ref int At, ReadOnlySpan<byte> Text)
        {
            Text.CopyTo(Buffer.AsSpan(At));
            At += Text.Length;
        }

        private static void Put(byte[] Buffer, ref int At, int Number)
        {
            Utf8Formatter.TryFormat(Number, Buffer.AsSpan(At), out int Written);
            At += Written;
        }

        private static ReadOnlySpan<byte> StatusText(int Status) => Status switch
        {
            200 => " OK"u8,
            202 => " Accepted"u8,
            204 => " No Content"u8,
            304 => " Not Modified"u8,
            400 => " Bad Request"u8,
            401 => " Unauthorized"u8,
            403 => " Forbidden"u8,
            404 => " Not Found"u8,
            405 => " Method Not Allowed"u8,
            409 => " Conflict"u8,
            413 => " Content Too Large"u8,
            429 => " Too Many Requests"u8,
            431 => " Request Header Fields Too Large"u8,
            _ => " Error"u8
        };
    }
}
