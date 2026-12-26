using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    /// <summary>Another PC of the team, at the main PC. Its accounts take part in the team as controlled accounts of their own, which are in no list but <see cref="TeamLink.Guests"/>.</summary>
    internal sealed class TeamPc
    {
        public string Id, Name, Address; // where it last connected from
        public byte[] KeyHash;
        public DateTime Added, LastSeen; // UTC
        public List<TeamAccount> Accounts = new List<TeamAccount>(); // as it last said, so locks can be picked up again after a restart
        public List<string> Names = new List<string>(); // those of them that take part

        /// <summary>Its accounts that take part, by name. Under TeamLink's lock.</summary>
        [JsonIgnore] public readonly Dictionary<string, ControlledAccount> Here = new Dictionary<string, ControlledAccount>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The connection to it, or null while there is none.</summary>
        [JsonIgnore] public volatile TeamWire Wire;

        /// <summary>Held by the connection that is served: one at a time.</summary>
        [JsonIgnore] public readonly SemaphoreSlim Turn = new SemaphoreSlim(1, 1);

        /// <summary>The last connection that showed its key, served or waiting for its turn.</summary>
        [JsonIgnore] public TeamWire Newest;

        /// <summary>When the last one was served (Environment.TickCount64). Only with the turn.</summary>
        [JsonIgnore] public long Began;

        [JsonIgnore] public bool IsConnected => Wire?.IsClosed == false;

        /// <summary>It is no longer part of the team. Its connection lasts a little longer, to close what it still has open, but nothing it asks counts.</summary>
        [JsonIgnore] public volatile bool IsOut;

        // Its clients by their number there. Of one that is not let into the team: why, and its name. Only the task that reads its messages uses it
        private readonly Dictionary<long, (HiveConnection Client, string Refused, string Name)> Clients = new Dictionary<long, (HiveConnection, string, string)>();

        private sealed class Outcome { public string Result; public bool Refused, JoinsOff; public int Closed; }

        private readonly ConcurrentDictionary<long, TaskCompletionSource<Outcome>> Asked = new ConcurrentDictionary<long, TaskCompletionSource<Outcome>>();
        private static long LastAsked;

        // Freed while the PC could not be reached: their Roblox is closed when it is back, unless that takes long
        private readonly Dictionary<string, DateTime> ToClose = new Dictionary<string, DateTime>(); // under itself
        private static readonly TimeSpan CloseLate = TimeSpan.FromMinutes(10);

        private const int MostClients = 1000;

        private async Task<Outcome> Ask(TeamFrame Kind, object What, TimeSpan Patience)
        {
            TeamWire To = Wire;

            if (To == null || To.IsClosed) return null;

            long Number = Interlocked.Increment(ref LastAsked);
            TaskCompletionSource<Outcome> Answer = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);

            Asked[Number] = Answer;

            try
            {
                To.Send(Kind, Number, JsonConvert.SerializeObject(What));

                if (To.IsClosed) return null; // it may have ended before the question was in the list

                return await Answer.Task.WaitAsync(Patience);
            }
            catch (TimeoutException) { return null; }
            finally { Asked.TryRemove(Number, out _); }
        }

        /// <summary>Has that PC start Roblox for one of its shared accounts, into a place or (with a leader) after that account.</summary>
        public async Task<(string Result, bool Refused, bool JoinsOff)> Launch(ControlledAccount Target, long Place, string Job, Account Leader)
        {
            // Launches there wait for each other, like here
            Outcome Went = await Ask(TeamFrame.Launch, new { Account = Target.Username, Place, Job, Leader = Leader?.Username, LeaderId = Leader?.RobloxId ?? 0 }, TimeSpan.FromMinutes(15));

            return Went == null ? ($"{Name} is not connected.", false, false) : (string.IsNullOrEmpty(Went.Result) ? $"{Name} did not say how it went." : Went.Result, Went.Refused, Went.JoinsOff);
        }

        /// <summary>Has that PC close an account's Roblox. Returns how many were closed.</summary>
        public async Task<int> Close(ControlledAccount Target)
        {
            Outcome Went = await Ask(TeamFrame.Close, new { Account = Target.Username }, TimeSpan.FromSeconds(30));

            if (Went == null) lock (ToClose) ToClose[Target.Username] = DateTime.UtcNow;

            return Math.Max(0, Went?.Closed ?? 0);
        }

        /// <summary>It is no longer part of the team. Told a moment later: first its freed accounts are closed.</summary>
        public void Goodbye()
        {
            static async Task Part(TeamWire From)
            {
                await Task.Delay(1000).ConfigureAwait(false);

                From.Send(TeamFrame.Leave);

                await From.Finish().ConfigureAwait(false);
            }

            if (Wire is TeamWire Open) _ = Part(Open);
        }

        /// <summary>Reads what the PC says until it is gone.</summary>
        public async Task Serve(TeamWire From)
        {
            Wire = From;
            From.Longest = TeamWire.MaxFromMember;

            try
            {
                bool First = true;
                long Told = 0;

                while (await From.Read() is (TeamFrame Kind, long Number, byte[] Content))
                {
                    if (IsOut && Kind is not (TeamFrame.Result or TeamFrame.Ended or TeamFrame.Leave)) continue;

                    switch (Kind)
                    {
                        case TeamFrame.Accounts:
                            // Each is saved and shown: a PC that sends them without end (its own version leaves at least this much between two) is read no faster
                            if (Environment.TickCount64 - Told < 200) await Task.Delay(200);

                            Told = Environment.TickCount64;
                            TeamLink.TakeAccounts(this, Content);

                            if (First) CloseLeft();

                            First = false;
                            break;

                        case TeamFrame.Opened: OpenClient(Number, Content); break;
                        case TeamFrame.Said: Hear(Number, Content); break;
                        case TeamFrame.Ended: EndClient(Number); break;

                        case TeamFrame.Result:
                            if (Asked.TryRemove(Number, out TaskCompletionSource<Outcome> Waiting)) Waiting.TrySetResult(Read<Outcome>(Content) is Outcome Went ? new Outcome { Result = TeamLink.SafeError(Went.Result), Refused = Went.Refused, JoinsOff = Went.JoinsOff, Closed = Math.Min(Went.Closed, 100) } : null);
                            break;

                        case TeamFrame.Leave:
                            TeamLink.Remove(this, false);
                            return;
                    }

                    // Small questions can have large answers: the next is read when this PC has taken in most of them
                    while (From.IsBehind && !From.IsClosed) await Task.Delay(15);
                }
            }
            finally
            {
                From.Close();

                if (ReferenceEquals(Wire, From)) Wire = null;

                foreach (long Each in Clients.Keys.ToList()) EndClient(Each);
                foreach (long Each in Asked.Keys) if (Asked.TryRemove(Each, out TaskCompletionSource<Outcome> Waiting)) Waiting.TrySetResult(null);
            }
        }

        internal static T Read<T>(byte[] Content) where T : class
        {
            try { return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(Content), new JsonSerializerSettings { MaxDepth = 8, TypeNameHandling = TypeNameHandling.None }); }
            catch (Exception x) when (x is JsonException || x is FormatException || x is OverflowException || x is ArgumentException) { return null; }
        }

        private sealed class Opening { public string Name, JobId; }

        private void OpenClient(long Number, byte[] Content)
        {
            EndClient(Number); // a number is used once; whatever had it is over

            if (Clients.Count >= MostClients || Read<Opening>(Content) is not Opening Who || Who.Name == null) return;

            ControlledAccount Account = TeamLink.Guest(this, Who.Name, out string Refused);
            TeamWire To = Wire;
            HiveConnection Client = new HiveConnection(To, Number);

            if (Account != null) Refused = Account.Arrive(Client, TeamAccount.Cut(Who.JobId, 100) is { Length: > 0 } Job ? Job : "UNKNOWN");

            Clients[Number] = (Client, Refused, Account == null ? Who.Name : null);
        }

        private void Hear(long Number, byte[] Content)
        {
            if (Content.Length > HiveConnection.MaxMessageLength || !Clients.TryGetValue(Number, out (HiveConnection Client, string Refused, string Name) Which) || Which.Client.IsClosed) return;

            string Message = Encoding.UTF8.GetString(Content);

            if (HiveServer.ContextList.TryGetValue(Which.Client, out ControlledAccount Account))
                try { Account.Receive(Message, Which.Client); }
                catch (Exception x) { Program.Logger.Error($"Team: {Account.Username}'s message could not be handled: {x}"); }

            // It takes part since: its script connects again, and starts over with whatever it was refused
            else if (Which.Name != null && TeamLink.Guest(this, Which.Name, out _) != null) Which.Client.Close();

            // It is not in the team: whoever waits for an answer gets one
            else if (Message.TryParseJson(out Command Asking) && Asking?.Values != null && Asking.Values.TryGetValue("Id", out string Id))
                TeamLink.AnswerNo(Which.Client, Id, string.IsNullOrEmpty(Which.Refused) ? "This account is not part of the team right now." : Which.Refused);
        }

        private void EndClient(long Number)
        {
            if (!Clients.Remove(Number, out (HiveConnection Client, string Refused, string Name) Which)) return;

            if (HiveServer.ContextList.TryGetValue(Which.Client, out ControlledAccount Account)) Account.Leave(Which.Client);

            Which.Client.Close();
            HiveServer.ConnectionEnded(Which.Client);
        }

        private void CloseLeft()
        {
            List<string> Names;

            lock (ToClose)
            {
                Names = ToClose.Where(Each => DateTime.UtcNow - Each.Value < CloseLate).Select(Each => Each.Key).ToList();
                ToClose.Clear();
            }

            foreach (string Each in Names) if (TeamLink.Guest(this, Each, out _) is ControlledAccount Account) HiveServer.CloseLeftOpen(Account);
        }
    }

    internal static partial class TeamLink
    {
        /// <summary>The other PCs' accounts that take part here. Replaced as a whole and read without a lock: it is asked for under all kinds of locks.</summary>
        internal static ControlledAccount[] Guests { get; private set; } = Array.Empty<ControlledAccount>();

        private static TcpListener Listener;
        private static CancellationTokenSource Listening;
        private static X509Certificate2 Certificate;

        private static byte[] CodeHash; // of the code that is out, or null
        private static long CodeUntil;  // Environment.TickCount64

        // The PC that handed in the code and waits for the user
        private sealed class Request
        {
            public string Name, From, Number; // no number yet: it still has to show its key
            public byte[] KeyHash;
            public long Until;
            public readonly TaskCompletionSource<bool> Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static Request Asking;

        public static bool Anywhere { get { lock (Sync) return Loaded().Anywhere; } }

        /// <summary>The port the other PCs reach, or 0 while it is not listening.</summary>
        public static int Port { get { lock (Sync) return Listener == null ? 0 : ((IPEndPoint)Listener.LocalEndpoint).Port; } }

        /// <summary>The other PCs of this main PC's team.</summary>
        public static List<(string Id, string Name, bool Connected, int Accounts, DateTime LastSeen)> Pcs()
        {
            lock (Sync) return Loaded().Pcs.Select(Each => (Each.Id, Each.Name, Each.IsConnected, Each.Accounts.Count(One => One.Uses || One.Shared), Each.LastSeen)).ToList();
        }

        #region Listening

        private static void OpenMain() // under Sync
        {
            if (Listener != null) return;

            try
            {
                Certificate = LoadCertificate(Data.Certificate);

                if (Certificate == null)
                {
                    Data.Certificate = MakeCertificate();
                    Certificate = LoadCertificate(Data.Certificate) ?? throw new CryptographicException("The new certificate could not be loaded.");
                    Save();
                }

                int First = Data.Port is > 1024 and < 65536 ? Data.Port : DefaultPort;
                int Tries = Data.Pcs.Count > 0 ? 1 : PortsToTry; // PCs that joined look for this one there and nowhere else

                for (int Try = 0; Try < Tries && Listener == null && First + Try < 65536; Try++)
                {
                    TcpListener Made = new TcpListener(ListenOn, First + Try) { ExclusiveAddressUse = true };

                    try { Made.Start(32); Listener = Made; }
                    catch (SocketException) when (Try < Tries - 1) { Made.Stop(); } // taken by another program
                }

                int Taken = ((IPEndPoint)Listener.LocalEndpoint).Port;

                if (Taken != Data.Port)
                {
                    Data.Port = Taken;
                    Save();
                }

                Listening = new CancellationTokenSource();

                _ = Task.Run(() => AcceptLoop(Listener, Certificate, Data.Anywhere, Listening.Token));

                Program.Logger.Info($"Team: listening for the other PCs on port {Taken} ({(Data.Anywhere ? "Tailscale" : "home network")})");
            }
            catch (Exception x) when (x is SocketException || x is CryptographicException || x is NullReferenceException)
            {
                bool Again = x is SocketException && Data.Pcs.Count > 0;
                string Why = Again ? $"Another program uses port {Data.Port}, where the other PCs look for this one. It is tried again until that port is free."
                    : x is CryptographicException ? "It could not be started: " + x.Message : "No free port was found for it on this PC.";

                if (Problem != Why) Program.Logger.Error($"Team: could not start listening: {x}");

                Problem = Why;
                CloseMain();

                if (Again) Task.Delay(5000).ContinueWith(_ => TryAgain(), TaskScheduler.Default);
            }
        }

        private static void TryAgain()
        {
            lock (Sync)
            {
                if (!Open || Listener != null || Data.Role != TeamRole.Main) return;

                OpenMain();

                if (Listener == null) return;

                Problem = null;
            }

            Tell();
        }

        private static void CloseMain() // under Sync
        {
            CodeHash = null;
            Asking?.Answer.TrySetResult(false);
            Asking = null;

            Listening?.Cancel();
            Listening = null;

            try { Listener?.Stop(); } catch (SocketException) { }

            Listener = null;

            foreach (TeamPc Each in Loaded().Pcs) Each.Wire?.Close();

            Certificate = null; // connections that are ending may still use it: let go by the garbage collector
        }

        private static IPAddress ListenOn =>
#if DEBUG
            TestsOnly ? IPAddress.Loopback :
#endif
            IPAddress.Any;

#if DEBUG
        private static readonly bool TestsOnly = Environment.GetEnvironmentVariable("RAM_TEST_PORT") != null; // the test copy is never reachable from the network
#endif

        // Connections that have not shown who they are, and how many of them from one address
#if DEBUG
        private static readonly int MostStrangers = TestsOnly ? 4 : 24, MostStrangersEach = TestsOnly ? 6 : 4; // tests have one address only, and it has to be able to take all places
#else
        private const int MostStrangers = 24, MostStrangersEach = 4;
#endif

        private static async Task AcceptLoop(TcpListener On, X509Certificate2 With, bool Far, CancellationToken Stopping)
        {
            Dictionary<uint, int> Strangers = new Dictionary<uint, int>(); // under itself

            while (!Stopping.IsCancellationRequested)
            {
                Socket Client;

                try { Client = await On.AcceptSocketAsync(Stopping); }
                catch (Exception x) when (x is OperationCanceledException || x is ObjectDisposedException || x is InvalidOperationException) { return; }
                catch (SocketException) { if (Stopping.IsCancellationRequested) return; await Task.Delay(100); continue; }

                uint Address = Client.RemoteEndPoint is IPEndPoint Remote ? PhoneControl.ToNumber(Remote.Address) : 0;
                uint Reached = Client.LocalEndPoint is IPEndPoint Here ? PhoneControl.ToNumber(Here.Address) : 0;
                string From = new IPAddress(new[] { (byte)(Address >> 24), (byte)(Address >> 16), (byte)(Address >> 8), (byte)Address }).ToString();
                bool Admitted;

                lock (Strangers)
                {
                    int Has = Strangers.GetValueOrDefault(Address);

                    Admitted = PhoneControl.IsAllowed(Address, Reached, Far) && Has < MostStrangersEach && (Strangers.Values.Sum() < MostStrangers || IsPcAt(From)); // strangers cannot take the place of a PC of the team

                    if (Admitted) Strangers[Address] = Has + 1;
                }

                if (!Admitted) { Client.Close(0); continue; } // nothing is read or sent

                int Counted = 1;

                void Known() // it showed who it is, or it is gone
                {
                    if (Interlocked.Exchange(ref Counted, 0) == 0) return;

                    // A second later, so nobody keeps this PC busy by connecting over and over
                    Task.Delay(1000).ContinueWith(_ => { lock (Strangers) if (--Strangers[Address] == 0) Strangers.Remove(Address); });
                }

                _ = Task.Run(async () =>
                {
                    try { await Meet(Client, With, From, Known); }
                    catch (Exception x) when (TeamWire.IsGone(x)) { } // gone, too slow, or not one of ours
                    catch (Exception x) { Program.Logger.Error($"Team: a connection failed: {x}"); }
                    finally { Known(); Client.Dispose(); }
                });
            }
        }

        private static bool IsPcAt(string Address) { lock (Sync) return Data.Pcs.Exists(Each => Each.Address == Address); }

        private sealed class Greeting { public string Version, Name; public byte[] Key, Code; }

        private static async Task Meet(Socket Client, X509Certificate2 With, string From, Action Known)
        {
            Client.NoDelay = true;

            using SslStream Secure = new SslStream(new NetworkStream(Client, false), false);
            using CancellationTokenSource Limit = new CancellationTokenSource(10000);

            await Secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = With, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ClientCertificateRequired = false, AllowRenegotiation = false }, Limit.Token);

            TeamWire Wire = new TeamWire(Secure);

            try
            {
                // One message, and only a moment for it, whatever else is sent meanwhile
                Task<(TeamFrame Kind, long Number, byte[] Content)?> Reading = Wire.Read(10000);

                if (await Task.WhenAny(Reading, Task.Delay(10000)) != Reading || await Reading is not (TeamFrame.Hello, _, byte[] Content) || TeamPc.Read<Greeting>(Content) is not Greeting Hello || Hello.Key?.Length != KeyBytes) return;

                if (Hello.Version != Version) { await Refuse(Wire, "version", "Both PCs need the same version of the account manager. Update the older one."); return; }

                if (Hello.Code != null) { await LetJoin(Wire, Hello, SHA256.HashData(With.RawData), From, Known); return; }

                byte[] Hash = SHA256.HashData(Hello.Key);
                TeamPc Pc = null;

                lock (Sync)
                {
                    if (Listener == null || !ReferenceEquals(With, Certificate)) return; // stopped meanwhile. Not refused: it would take that for having been taken out, and leave

                    foreach (TeamPc Each in Data.Pcs) if (CryptographicOperations.FixedTimeEquals(Each.KeyHash, Hash)) Pc = Each;
                }

                if (Pc == null) { await Refuse(Wire, "removed", "This PC is no longer part of the team."); return; }

                Known();

                Interlocked.Exchange(ref Pc.Newest, Wire)?.Close(); // the newest counts: the one before may hang without either side knowing

                await Pc.Turn.WaitAsync();

                bool Served = false;

                try
                {
                    // Each is saved and noted: one that connects over and over is served once a second
                    if (!Wire.IsClosed && Environment.TickCount64 - Pc.Began < 1000) await Task.Delay(1000);
                    if (Wire.IsClosed) return;

                    Pc.Began = Environment.TickCount64;

                    lock (Sync)
                    {
                        if (Listener == null || !ReferenceEquals(With, Certificate) || !Data.Pcs.Contains(Pc)) return;

                        Pc.Name = CleanName(Hello.Name);
                        Pc.Address = From;
                        Pc.LastSeen = DateTime.UtcNow;

                        Wire.Send(TeamFrame.Welcome, 0, JsonConvert.SerializeObject(new { Name = OwnName })); // before anyone can use it: a launch that came first would not be understood

                        Pc.Wire = Wire;
                        Save();
                    }

                    Served = true;

                    HiveServer.Note($"{Pc.Name} is connected to the team.");
                    Tell();

                    await Pc.Serve(Wire);
                }
                finally
                {
                    Interlocked.CompareExchange(ref Pc.Newest, null, Wire);
                    Pc.Turn.Release();

                    if (Served)
                    {
                        lock (Sync)
                        {
                            Pc.LastSeen = DateTime.UtcNow;
                            Served = Data.Pcs.Contains(Pc); // one that left was said to
                        }

                        if (Served) HiveServer.Note($"{Pc.Name} is no longer connected to the team.");

                        Tell();
                    }
                }
            }
            finally { Wire.Close(); }
        }

        private static async Task Refuse(TeamWire Wire, string Reason, string Text)
        {
            Wire.Send(TeamFrame.Refused, 0, JsonConvert.SerializeObject(new { Reason, Text }));

            await Wire.Finish();
        }

        #endregion

        #region Letting a PC join

        /// <summary>The code to type in on the other PC, or null and why there is none. It works once, for ten minutes.</summary>
        public static string BeginJoining(out string Why)
        {
            lock (Sync)
            {
                Why = null;

                if (Listener == null) { Why = Problem ?? "Start Account Control first."; return null; }
                if (Data.Pcs.Count >= MaxPcs) { Why = $"{MaxPcs} PCs are in the team already. Remove one first."; return null; }

                IPAddress Found =
#if DEBUG
                    TestsOnly ? IPAddress.Loopback :
#endif
                    PhoneControl.LocalAddress(Data.Anywhere);

                if (Found == null) { Why = Data.Anywhere ? "Tailscale was not found on this PC. Install it, sign in, and try again." : "This PC is not connected to a home network."; return null; }

                Span<byte> Secret = stackalloc byte[SecretBytes];

                RandomNumberGenerator.Fill(Secret);

                CodeHash = SHA256.HashData(Secret);
                CodeUntil = Environment.TickCount64 + (long)CodeTime.TotalMilliseconds;
                Asking?.Answer.TrySetResult(false);
                Asking = null;

                string Code = WriteCode(PhoneControl.ToNumber(Found), ((IPEndPoint)Listener.LocalEndpoint).Port, SHA256.HashData(Certificate.RawData), Secret);

                CryptographicOperations.ZeroMemory(Secret);

                return Code;
            }
        }

        /// <summary>The code that is out stops working, and a PC that waits is turned away.</summary>
        public static void EndJoining()
        {
            lock (Sync)
            {
                CodeHash = null;
                Asking?.Answer.TrySetResult(false);
                Asking = null;
            }
        }

        /// <summary>The code still works, or a PC that used it waits.</summary>
        public static bool IsCodeOut { get { lock (Sync) return CodeHash != null || Asking != null; } }

        /// <summary>The PC that handed in the code: its name, where it is and the number it shows too. False when none waits.</summary>
        public static bool Waiting(out string Name, out string From, out string Number)
        {
            lock (Sync)
            {
                Request Now = Asking?.Number != null && Environment.TickCount64 < Asking.Until ? Asking : null;

                Name = Now?.Name;
                From = Now?.From;
                Number = Now?.Number;

                return Now != null;
            }
        }

        /// <summary>The user's answer to it. The number is the one that was on screen: false when that PC no longer waits.</summary>
        public static bool Answer(string Number, bool Allowed)
        {
            lock (Sync)
            {
                if (Asking?.Number == null || Asking.Number != Number || Environment.TickCount64 >= Asking.Until) return false;

                Request Who = Asking;

                Asking = null;

                if (Allowed)
                {
                    if (Data.Pcs.Count >= MaxPcs) Allowed = false;
                    else
                    {
                        Data.Pcs.Add(new TeamPc { Id = Guid.NewGuid().ToString("N"), Name = Who.Name, KeyHash = Who.KeyHash, Added = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                        Save();

                        HiveServer.Note($"{Who.Name} joined the team.");
                    }
                }

                Who.Answer.TrySetResult(Allowed);

                if (!Allowed) return true;
            }

            Tell();

            return true;
        }

        // The number is there for the user to see, unless the code was taken back meanwhile
        private static bool Shows(Request Who, string Number)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(Asking, Who)) return false;

                Who.Number = Number;

                return true;
            }
        }

        private static async Task LetJoin(TeamWire Wire, Greeting Hello, byte[] With, string From, Action Known)
        {
            Request Mine = null;

            lock (Sync)
            {
                if (CodeHash != null && Environment.TickCount64 < CodeUntil && Asking == null && CryptographicOperations.FixedTimeEquals(CodeHash, SHA256.HashData(Hello.Code)))
                {
                    CodeHash = null; // once

                    Asking = Mine = new Request { Name = CleanName(Hello.Name), From = From, KeyHash = Hello.Key, Until = Environment.TickCount64 + (long)AskTime.TotalMilliseconds };
                }
            }

            if (Mine == null)
            {
                HiveServer.LogRefusal($"Refused a PC at {From} that wanted to join the team: its code does not work (any more).");
                await Refuse(Wire, "code", "That code does not work any more. Get a new one at the main PC.");
                return;
            }

            Known();

            // It named the hash of its key and gets something random; only then it shows the key, and both work out the number (NumberOf)
            byte[] Salt = RandomNumberGenerator.GetBytes(KeyBytes);

            Wire.Send(TeamFrame.Asked, 0, JsonConvert.SerializeObject(new Question { Salt = Salt }));

            bool Showed = await Wire.Read(10000) is (TeamFrame.Hello, _, byte[] Content) && TeamPc.Read<Greeting>(Content)?.Key is { Length: KeyBytes } Key && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Key), Mine.KeyHash)
                && Shows(Mine, NumberOf(With, Key, Salt));

            if (!Showed)
            {
                lock (Sync) if (ReferenceEquals(Asking, Mine)) Asking = null;

                return;
            }

            Tell();

            // Until the user answers. A PC that is gone meanwhile (its user gave up) is not left on screen
            using CancellationTokenSource Over = new CancellationTokenSource();
            Task Gone = Task.Run(async () => { while (await Wire.Read() != null) { } });

            await Task.WhenAny(Mine.Answer.Task, Gone, Task.Delay(AskTime, Over.Token));

            Over.Cancel();

            lock (Sync) if (ReferenceEquals(Asking, Mine)) { Asking = null; Mine.Answer.TrySetResult(false); }

            if (await Mine.Answer.Task)
            {
                Wire.Send(TeamFrame.Welcome, 0, JsonConvert.SerializeObject(new { Name = OwnName }));
                await Wire.Finish();
            }
            else
            {
                Tell();
                await Refuse(Wire, "denied", "It was not allowed at the main PC.");
            }
        }

        /// <summary>Takes a PC out of the team. Its key opens nothing from then on.</summary>
        public static void Remove(string Id)
        {
            TeamPc Pc;

            lock (Sync) Pc = Loaded().Pcs.Find(Each => Each.Id == Id);

            if (Pc != null) Remove(Pc, true);
        }

        internal static void Remove(TeamPc Pc, bool ByUser)
        {
            List<ControlledAccount> Gone;

            lock (Sync)
            {
                if (Data == null || !Data.Pcs.Remove(Pc)) return;

                Pc.IsOut = true;
                Gone = Pc.Here.Values.ToList();
                Pc.Here.Clear();

                MatchAll();
                Save();
            }

            HiveServer.Note(ByUser ? $"{Pc.Name} was removed from the team." : $"{Pc.Name} left the team.");
            HiveServer.Forget(Gone);

            Pc.Goodbye();
            Tell();
        }

        #endregion

        #region Its accounts

        /// <summary>The account of that PC with this name when it takes part here; otherwise why not.</summary>
        internal static ControlledAccount Guest(TeamPc Pc, string Name, out string Refused)
        {
            lock (Sync)
            {
                Refused = null;

                if (Pc.Here.TryGetValue(Name, out ControlledAccount Found)) return Found;

                Refused = Pc.Accounts.Exists(Each => string.Equals(Each.Name, Name, StringComparison.OrdinalIgnoreCase)) ? $"{Name} is under Account Control on another PC of the team too, and counts there." : "This account is not part of the team yet.";

                return null;
            }
        }

        internal static void TakeAccounts(TeamPc Pc, byte[] Content)
        {
            if (TeamPc.Read<List<TeamAccount>>(Content) is not List<TeamAccount> Sent) return;

            Sent = Sent.Take(MaxAccounts).Select(TeamAccount.Checked).Where(Each => Each != null).DistinctBy(Each => Each.Name.ToLowerInvariant()).ToList();

            lock (Sync)
            {
                if (Data == null || !Data.Pcs.Contains(Pc)) return;

                bool Differs = JsonConvert.SerializeObject(Pc.Accounts) != JsonConvert.SerializeObject(Sent);

                if (Differs) Pc.Accounts = Sent;

                MatchAll();

                if (Differs) Save();
            }

            Tell();
        }

        // Which accounts of the other PCs take part: a name counts once, on this PC first, then on the PC where it takes
        // part already (another one cannot take it over by saying that it has it too), then on the PC that joined first. Under Sync.
        private static void MatchAll()
        {
            HashSet<string> Taken = new HashSet<string>(HiveServer.Everyone().Select(Each => Each.Username), StringComparer.OrdinalIgnoreCase);
            List<ControlledAccount> Now = new List<ControlledAccount>(), Gone = new List<ControlledAccount>();

            if (Loaded().Role == TeamRole.Main)
            {
                Dictionary<string, TeamPc> At = new Dictionary<string, TeamPc>(StringComparer.OrdinalIgnoreCase);

                foreach (TeamPc Pc in Data.Pcs)
                    foreach (string Each in Pc.Names.Intersect(Pc.Accounts.Select(One => One.Name), StringComparer.OrdinalIgnoreCase)) At.TryAdd(Each, Pc);

                foreach (TeamPc Pc in Data.Pcs)
                    foreach (TeamAccount Each in Pc.Accounts) At.TryAdd(Each.Name, Pc);

                foreach (TeamPc Pc in Data.Pcs)
                {
                    Dictionary<string, TeamAccount> Here = Pc.Accounts.Where(Each => At[Each.Name] == Pc && Taken.Add(Each.Name)).ToDictionary(Each => Each.Name, StringComparer.OrdinalIgnoreCase);

                    foreach (string Name in Pc.Here.Keys.Where(Each => !Here.ContainsKey(Each)).ToList()) { Gone.Add(Pc.Here[Name]); Pc.Here.Remove(Name); }

                    foreach (TeamAccount Each in Here.Values)
                    {
                        if (!Pc.Here.TryGetValue(Each.Name, out ControlledAccount Account)) Pc.Here[Each.Name] = Account = new ControlledAccount(AccountOf(Each)) { Elsewhere = Pc };
                        else Account.Listing = AccountOf(Each);

                        // Only a change is news for whoever listens
                        if (Account.CanUseOthers != Each.Uses) Account.CanUseOthers = Each.Uses;
                        if (Account.Shared != Each.Shared) Account.Shared = Each.Shared;

                        Now.Add(Account);
                    }

                    Pc.Names = Here.Keys.ToList();
                }
            }

            Guests = Now.ToArray();
            HiddenNames.Others = Now.Select(Each => Each.Listing).ToArray();

            if (Gone.Count > 0) Task.Run(() => HiveServer.Forget(Gone));
        }

        private static Account AccountOf(TeamAccount From) => Account.OnAnotherPc(From.Name, From.RobloxId, From.Group, From.Alias, From.Description);

        #endregion

        #region The certificate

        private static X509Certificate2 LoadCertificate(byte[] Stored)
        {
            if (Stored == null || Stored.Length == 0) return null;

            try
            {
                // Not EphemeralKeySet: Windows' TLS can't use a key that only exists in memory
                X509Certificate2 Found = X509CertificateLoader.LoadPkcs12(Stored, null, X509KeyStorageFlags.DefaultKeySet);

                if (Found.HasPrivateKey) return Found;

                Found.Dispose();
            }
            catch (CryptographicException) { }

            return null;
        }

        // Signed by nobody, and good for long: the members know it by its fingerprint and look at nothing else
        private static byte[] MakeCertificate()
        {
            using ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            CertificateRequest Made = new CertificateRequest("CN=Team", Key, HashAlgorithmName.SHA256); // not this PC's name: anyone who connects can read it

            Made.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            Made.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

            using X509Certificate2 Whole = Made.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(30));

            return Whole.Export(X509ContentType.Pkcs12);
        }

        #endregion
    }
}
