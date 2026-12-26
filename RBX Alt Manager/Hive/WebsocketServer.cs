using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Web;

namespace RBX_Alt_Manager.Hive
{
    // Account Control's websocket server, on .NET's own WebSocket. It replaced websocket-sharp, which under .NET 10 dropped
    // any client that sent a message in the instant it connected (it called Delegate.BeginInvoke, which .NET no longer has),
    // and Hive.lua pings straight away.

    /// <summary>One connected client: what it asked for when it connected, and its socket.</summary>
    public sealed class HiveConnection
    {
        internal const int MaxMessageLength = 256 * 1024;
        private const int SendTimeoutMs = 10000;

        private readonly TcpClient Client; // null for a client of another PC in the team:
        private readonly TeamWire Through;  // it is reached through the connection to that PC
        private readonly long NumberThere;
        private const int MaxQueued = 8000; // more than one round of changed shared values (HiveServer.TellChanges)
        private const long MaxQueuedBytes = 48L * 1024 * 1024; // what waits for one slow client; the largest single answers are a few MB

        private struct Outbound
        {
            public byte[] Data;                 // a text message, or null for:
            public WebSocketCloseStatus Close;  // the goodbye, after which nothing more is sent
        }

        private readonly Channel<Outbound> Outgoing = Channel.CreateBounded<Outbound>(new BoundedChannelOptions(MaxQueued) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private volatile WebSocket Socket;
        private volatile bool Pumping;
        private int Closed;
        private long QueuedBytes;

        /// <summary>The connection has ended or is ending: nothing sent on it arrives any more.</summary>
        public bool IsClosed => Volatile.Read(ref Closed) == 1;

        /// <summary>Much of what was sent still waits for this client to take it in: what can wait should not be added yet.</summary>
        internal bool IsBehind => Through?.IsBehind == true || Volatile.Read(ref QueuedBytes) > 4 * 1024 * 1024 || Outgoing.Reader.Count > 500;

        /// <summary>The values after the ? in the address the client connected to (name, id, jobId, password).</summary>
        public NameValueCollection QueryString { get; private set; } = new NameValueCollection();

        /// <summary>The Origin header. Browsers always send it on websockets; executors don't.</summary>
        public string Origin { get; private set; }

        public IPAddress Address { get; }

        private static long LastNumber;

        /// <summary>Later connections have a higher one, whichever is accepted first: the handshakes run side by side.</summary>
        internal readonly long Number = Interlocked.Increment(ref LastNumber);

        /// <summary>It comes from the Roblox the manager started for its account (<see cref="ConnectionOwner"/>), not only from a client that says so.</summary>
        internal bool IsCertain;

        /// <summary>The connection to the main PC of the team that was told of this client (<see cref="TeamLink"/>).</summary>
        internal object ToldTeam;

        /// <summary>The user was told that its Hive.lua is too old for that team.</summary>
        internal bool ToldTooOld;

        /// <summary>It runs an older Hive.lua than this version of the app has.</summary>
        internal bool HasOldScript;

        /// <summary>Its file gets the newest script each time it runs, so an older one is gone when it joins again.</summary>
        internal bool UpdatesItself;

        /// <summary>It is no account: the start of a saved Hive.lua asks for the newest one, and goes.</summary>
        internal bool WantsScript;

        /// <summary>The account whose Roblox opened it, or null when that cannot be told.</summary>
        internal Account FindOwner() => ConnectionOwner.Of(Client);

        internal HiveConnection(TcpClient Client)
        {
            this.Client = Client;

            Address = (Client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        }

        /// <summary>A client of another PC in the team.</summary>
        internal HiveConnection(TeamWire Through, long NumberThere)
        {
            this.Through = Through;
            this.NumberThere = NumberThere;
        }

        /// <summary>
        /// Queues a text message for this client and returns at once; one task per connection sends them in order. So
        /// nothing that sends (the interface, the lock code) ever waits on a slow client. A client that is so far behind
        /// that its queue is full has stopped reading, and is dropped.
        /// </summary>
        public void Send(string Message)
        {
            if (Message == null || Volatile.Read(ref Closed) == 1) return;

            Send(Encoding.UTF8.GetBytes(Message));
        }

        /// <summary>The same for a text that is UTF-8 already, so one that goes to many clients is kept only once. It may not be changed afterwards.</summary>
        internal void Send(byte[] Data)
        {
            if (Volatile.Read(ref Closed) == 1) return;

            if (Through != null)
            {
                if (Through.IsFull) Close();
                else Through.Send(TeamFrame.Tell, NumberThere, Data);

                return;
            }

            // Counted before it is queued, so what is taken out can never be more than what was put in
            bool Fits = Interlocked.Add(ref QueuedBytes, Data.Length) <= MaxQueuedBytes;

            if (!(Fits && Outgoing.Writer.TryWrite(new Outbound { Data = Data })) && Volatile.Read(ref Closed) == 0) Abort();
        }

        /// <summary>Says goodbye to the client with a close code once what is already queued has been sent, then drops the connection. Safe to call more than once.</summary>
        public void Close(WebSocketCloseStatus Status = WebSocketCloseStatus.NormalClosure)
        {
            if (Interlocked.Exchange(ref Closed, 1) == 1) return;

            if (Through != null) { Through.Send(TeamFrame.Drop, NumberThere); return; }

            bool Queued = Pumping && Outgoing.Writer.TryWrite(new Outbound { Close = Status });

            Outgoing.Writer.TryComplete();

            if (!Queued) { Drop(); return; }

            // The sending task says goodbye and drops the connection; this is only for a client that takes nothing in any more
            Task.Delay(SendTimeoutMs + 3000).ContinueWith(_ => Drop());
        }

        private void Abort()
        {
            Interlocked.Exchange(ref Closed, 1);

            Outgoing.Writer.TryComplete();

            Drop();
        }

        private void Drop()
        {
            try { Socket?.Abort(); } catch { }
            try { Client.Close(); } catch { }
        }

        // Sends what Send and Close queued, one message at a time (a WebSocket takes one send at a time), until the goodbye.
        private async Task Pump()
        {
            try
            {
                await foreach (Outbound Next in Outgoing.Reader.ReadAllAsync())
                {
                    using CancellationTokenSource Timeout = new CancellationTokenSource(SendTimeoutMs);

                    if (Next.Data != null)
                    {
                        await Socket.SendAsync(new ArraySegment<byte>(Next.Data), WebSocketMessageType.Text, true, Timeout.Token);
                        Interlocked.Add(ref QueuedBytes, -Next.Data.Length);
                        continue;
                    }

                    if (Socket.State == WebSocketState.Open || Socket.State == WebSocketState.CloseReceived)
                        await Socket.CloseOutputAsync(Next.Close, string.Empty, Timeout.Token);

                    break;
                }
            }
            catch (Exception x) when (x is WebSocketException || x is OperationCanceledException || x is ObjectDisposedException || x is IOException || x is InvalidOperationException || x is SocketException) { } // the client went away or stopped reading
            catch (Exception x) { Program.Logger.Error($"Account Control: sending to {Address} failed: {x}"); }
            finally
            {
                Interlocked.Exchange(ref Closed, 1);

                Outgoing.Writer.TryComplete();

                Drop();

                // An account keeps its last connection until it connects again: what was still waiting must not stay with it
                while (Outgoing.Reader.TryRead(out _)) { }
            }
        }

        /// <summary>Does the websocket handshake, lets Account Control accept or refuse the client, then reads its messages until it goes.</summary>
        internal async Task Run(CancellationToken Stopping)
        {
            ControlledAccount Account = null;

            try
            {
                Client.NoDelay = true;

                NetworkStream Stream = Client.GetStream();

                if (!await Handshake(Stream, Stopping)) return;

                Socket = WebSocket.CreateFromStream(Stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });

                Pumping = true;

                _ = Task.Run(Pump);

                Account = HiveServer.Accept(this);

                if (WantsScript) { await HandOverScript(Stopping); return; }
                if (Account == null) return; // refused; Accept closed it with the reason

                byte[] Buffer = new byte[16 * 1024];

                using MemoryStream Message = new MemoryStream();

                while (Socket.State == WebSocketState.Open && !Stopping.IsCancellationRequested)
                {
                    WebSocketReceiveResult Result = await Socket.ReceiveAsync(new ArraySegment<byte>(Buffer), Stopping);

                    if (Result.MessageType == WebSocketMessageType.Close) break;

                    Message.Write(Buffer, 0, Result.Count);

                    if (Message.Length > MaxMessageLength) { Close(WebSocketCloseStatus.MessageTooBig); break; }

                    if (!Result.EndOfMessage) continue;

                    if (Result.MessageType == WebSocketMessageType.Text)
                    {
                        string Text = Encoding.UTF8.GetString(Message.GetBuffer(), 0, (int)Message.Length);

                        // Only while this is still the account's connection: a newer one from the same account takes its place
                        // Not while Account Control is stopping: every account looks free then, and would be given away
                        if (HiveServer.Running && HiveServer.ContextList.TryGetValue(this, out ControlledAccount Current))
                            try { Current.Receive(Text, this); }
                            catch (Exception x) { Program.Logger.Error($"Account Control: {Current.Username}'s message could not be handled: {x}"); }
                    }

                    Message.SetLength(0);

                    if (Message.Capacity > 64 * 1024) Message.Capacity = 0; // one large message does not keep its buffer for the whole connection

                    // A small request can have an answer of several MB: the next one is read when this client has taken in most of its answers,
                    // and the main PC of the team most of what the clients here said
                    while ((IsBehind || Account.PanelIsBehind || (ToldTeam != null && TeamLink.IsBehind)) && !IsClosed) await Task.Delay(15, Stopping);
                }
            }
            catch (Exception x) when (x is WebSocketException || x is IOException || x is OperationCanceledException || x is ObjectDisposedException || x is SocketException) { } // the client went away
            catch (Exception x) { Program.Logger.Error($"Account Control: connection from {Address} failed: {x}"); }
            finally
            {
                if (HiveServer.ContextList.TryGetValue(this, out ControlledAccount Mine)) Mine.Leave(this); // does nothing if a newer connection has replaced this one

                Close(); // first, so whoever still counted on this connection sees that it is closed, or is found by the cleaning up

                HiveServer.ConnectionEnded(this);
            }
        }

        // Sent only once the client asks: what comes in the instant it connects can be lost, as it does not listen yet. The client
        // hangs up when it has everything
        private async Task HandOverScript(CancellationToken Stopping)
        {
            using CancellationTokenSource Timeout = CancellationTokenSource.CreateLinkedTokenSource(Stopping);

            Timeout.CancelAfter(20000);

            ArraySegment<byte> Buffer = new ArraySegment<byte>(new byte[256]);

            WebSocketReceiveResult Asked = await Socket.ReceiveAsync(Buffer, Timeout.Token);

            if (Asked.MessageType != WebSocketMessageType.Text || !Asked.EndOfMessage) return;

            Send(QueryString["build"] == HiveServer.ScriptFingerprint ? "hive:same" : HiveServer.ScriptToHandOver);

            await Socket.ReceiveAsync(Buffer, Timeout.Token);
        }

        private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"; // fixed by the websocket standard (RFC 6455)
        private const int MaxRequestLength = 8 * 1024;

        // Reads the HTTP request that asks for a websocket at /Hive and answers it. Anything else gets an error and is dropped.
        private async Task<bool> Handshake(NetworkStream Stream, CancellationToken Stopping)
        {
            using CancellationTokenSource Timeout = CancellationTokenSource.CreateLinkedTokenSource(Stopping);

            Timeout.CancelAfter(10000);

            // One byte at a time up to the blank line, so nothing of the first websocket frame is taken with it
            byte[] Request = new byte[MaxRequestLength];
            int Length = 0;

            while (true)
            {
                if (Length == Request.Length) return await Refuse(Stream, "431 Request Header Fields Too Large");
                if (await Stream.ReadAsync(Request.AsMemory(Length, 1), Timeout.Token) == 0) return false;

                Length++;

                if (Length >= 4 && Request[Length - 4] == '\r' && Request[Length - 3] == '\n' && Request[Length - 2] == '\r' && Request[Length - 1] == '\n') break;
            }

            string[] Lines = Encoding.ASCII.GetString(Request, 0, Length).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            string[] First = Lines.Length > 0 ? Lines[0].Split(' ') : Array.Empty<string>();

            if (First.Length != 3 || First[0] != "GET" || !First[2].StartsWith("HTTP/1.1", StringComparison.Ordinal)) return await Refuse(Stream, "400 Bad Request");

            Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 1; i < Lines.Length; i++)
            {
                int Colon = Lines[i].IndexOf(':');

                if (Colon > 0) Headers[Lines[i].Substring(0, Colon).Trim()] = Lines[i].Substring(Colon + 1).Trim();
            }

            string Target = First[1];
            int Question = Target.IndexOf('?');
            string Path = Question >= 0 ? Target.Substring(0, Question) : Target;

            if (!string.Equals(Path.TrimEnd('/'), "/Hive", StringComparison.OrdinalIgnoreCase)) return await Refuse(Stream, "404 Not Found");

            if (!Headers.TryGetValue("Upgrade", out string Upgrade) || Upgrade.IndexOf("websocket", StringComparison.OrdinalIgnoreCase) < 0
                || !Headers.TryGetValue("Sec-WebSocket-Key", out string Key) || Key.Length == 0
                || !Headers.TryGetValue("Sec-WebSocket-Version", out string Version) || Version != "13")
                return await Refuse(Stream, "400 Bad Request");

            QueryString = Question >= 0 ? HttpUtility.ParseQueryString(Target.Substring(Question + 1), Encoding.UTF8) : new NameValueCollection();
            Origin = Headers.TryGetValue("Origin", out string Sent) ? Sent : null;

            string Accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(Key + HandshakeGuid)));

            await Stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {Accept}\r\n\r\n"), Timeout.Token);

            return true;
        }

        private static async Task<bool> Refuse(NetworkStream Stream, string Status)
        {
            try { await Stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {Status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")); }
            catch { }

            return false;
        }
    }

    /// <summary>Listens for Account Control's clients and gives each its own <see cref="HiveConnection"/>.</summary>
    internal sealed class HiveListener
    {
        private const int MaxConnections = 1000;

        private readonly TcpListener Door;
        private readonly CancellationTokenSource Stopping = new CancellationTokenSource();
        private readonly ConcurrentDictionary<HiveConnection, bool> Connections = new ConcurrentDictionary<HiveConnection, bool>();

        /// <summary>Takes the port; throws when it cannot be used. Nobody gets in before <see cref="Begin"/>: until then they wait.</summary>
        public HiveListener(IPAddress Address, int Port)
        {
            Door = new TcpListener(Address, Port) { ExclusiveAddressUse = true }; // or another program could take 127.0.0.1 on this port, and the clients with it
            Door.Start();
        }

        public void Begin() => Task.Run(AcceptLoop);

        private async Task AcceptLoop()
        {
            while (!Stopping.IsCancellationRequested)
            {
                TcpClient Client;

                try { Client = await Door.AcceptTcpClientAsync(Stopping.Token); }
                catch (Exception x) when (x is OperationCanceledException || x is ObjectDisposedException || x is SocketException)
                {
                    if (Stopping.IsCancellationRequested) return;

                    await Task.Delay(100); // Windows may be out of sockets, which it would say again at once
                    continue;
                }

                if (Connections.Count >= MaxConnections) { Client.Close(); continue; }

                HiveConnection Connection = new HiveConnection(Client);

                Connections[Connection] = true;

                _ = Task.Run(async () =>
                {
                    try { await Connection.Run(Stopping.Token); }
                    finally { Connections.TryRemove(Connection, out _); }
                });
            }
        }

        /// <summary>Stops listening and closes every client.</summary>
        public void End()
        {
            Stopping.Cancel();

            try { Door.Stop(); } catch { }

            foreach (HiveConnection Connection in Connections.Keys) Connection.Close(WebSocketCloseStatus.EndpointUnavailable);
        }
    }

    public static partial class HiveServer
    {
        /// <summary>
        /// Decides whether a client that just connected gets in, and as which account. Returns the account, or null after
        /// closing the connection with the reason.
        /// </summary>
        internal static ControlledAccount Accept(HiveConnection Connection)
        {
            NameValueCollection Said = Connection.QueryString;
            (string Name, string Id, string Job) = (Said["name"], Said["id"], Said["jobId"]);
            bool WantsScript = Said["get"] == "script";

            if (!WantsScript && (string.IsNullOrEmpty(Name) || string.IsNullOrEmpty(Id)))
            {
                Connection.Close(); // nobody that Hive.lua connects: not worth a line in the output

                return null;
            }

            // Every client must send the key made from the Web API password (the Hive.lua from "Get Hive.lua" has it built in), even from this PC.
            // Web pages are refused as well, password or not: a browser always sends the page's Origin (http, https, "null" or
            // an extension), never a ws:// one. Some executors send no Origin, others send the websocket address itself.
            string Refusal = null;

            if (FromWebPage(Connection.Origin))
                Refusal = $"Refused a connection from a web page ({Shorten(Printable(Connection.Origin))}).";
            else if (!HasPassword)
                Refusal = "Refused a connection: Account Control is locked until you set a Web API password (at least 6 characters) in Settings > Developer > Local web server. Then click \"Get Hive.lua\" again.";
            else if (!IsConnectionKey(Connection.QueryString["key"]))
                Refusal = $"Refused a connection from {Connection.Address} without the right key. Click \"Get Hive.lua\" and put the new file in your executor's autoexec folder (the key changes when the Web API password does).";

            if (Refusal != null)
            {
                LogRefusal(Refusal);

                Connection.Close(WebSocketCloseStatus.PolicyViolation);
                return null;
            }

            if (WantsScript) { Connection.WantsScript = true; return null; }

            if (string.IsNullOrEmpty(Job)) Job = "UNKNOWN"; // some script tools cannot tell which server they are in

            if (!long.TryParse(Id, out long UserId)) UserId = 0; // then it is no account's

            ControlledAccount Account = Find(Name);

            if (Account != null && Account.Username != Name) Relink(); // renamed on Roblox, and this client is the first with the new name

            // Only the name the client sent is logged (shortened): never the key or anything else from the address
            if (Account == null)
                Refusal = $"Refused a connection from {Connection.Address} for \"{Shorten(Printable(Name))}\": that account is not under Account Control. Add it on the Account Control page first.";

            // The client says which user it is; it must be the account's own user id when that is known
            else if (Account.Listing != null && Account.Listing.RobloxId > 0 && UserId != Account.Listing.RobloxId)
            {
                Refusal = $"Refused a connection from {Connection.Address} for {Account.Username}: the user id it sent is not that account's.";
                Account = null;
            }
            else if (Connection.FindOwner() is Account Real)
            {
                if (Real == Account.Listing || (Account.Listing?.RobloxId > 0 && Real.RobloxId == Account.Listing.RobloxId)) // never by the id the client sent
                    Connection.IsCertain = true;
                else
                {
                    Refusal = $"Refused a connection for {Account.Username}: it came from {UI.Notifier.NameOf(Real)}'s Roblox. If you switched accounts inside Roblox, launch {Account.Username} from the account manager instead.";
                    Account = null;
                }
            }

            if (Account == null)
            {
                LogRefusal(Refusal);

                Connection.Close();
                return null;
            }

            Connection.HasOldScript = Connection.QueryString["build"] != ScriptFingerprint;
            Connection.UpdatesItself = Connection.QueryString["updates"] == "1";

            Refusal = Account.Arrive(Connection, Job);

            if (Refusal == null)
            {
                bool Listed;

                lock (Accounts) Listed = Accounts.Contains(Account);

                if (!Listed) { Account.Kick(); return null; } // it was removed since it was looked up

                ScriptCame(Account, Connection);

                return Account;
            }

            if (Refusal.Length > 0) LogRefusal(Refusal);

            Connection.Close();

            return null;
        }

        /// <summary>
        /// True when the Origin header says a web page opened the connection. Executors send none, or the ws:// address
        /// they connect to; a browser never sends a ws or wss origin.
        /// </summary>
        internal static bool FromWebPage(string Origin)
        {
            if (string.IsNullOrWhiteSpace(Origin)) return false;

            string Sent = Origin.Trim();

            return !(Sent.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) || Sent.StartsWith("wss://", StringComparison.OrdinalIgnoreCase));
        }

        private static string Shorten(string Text) => Text.Length > 100 ? Text.Substring(0, 100) + "..." : Text;

        // What a client sent, without line breaks or other control characters, so it can't fake extra lines in the output
        private static string Printable(string Text)
        {
            StringBuilder Kept = new StringBuilder(Text.Length);

            foreach (char Each in Text) Kept.Append(char.IsControl(Each) ? '?' : Each);

            return Kept.ToString();
        }
    }
}
