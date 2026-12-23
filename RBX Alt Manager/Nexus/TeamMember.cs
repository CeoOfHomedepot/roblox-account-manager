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

namespace RBX_Alt_Manager.Nexus
{
    // A PC that is part of another PC's team.
    internal static partial class TeamLink
    {
        /// <summary>One connection to the main PC, with the clients here that it knows.</summary>
        private sealed class Session
        {
            public TeamWire Wire;
            public readonly ConcurrentDictionary<long, NexusConnection> Clients = new ConcurrentDictionary<long, NexusConnection>();
        }

        private static volatile Session Now;                 // null while the main PC is not connected
        private static CancellationTokenSource Membering;    // ends the task that keeps connecting; under Sync
        private static readonly SemaphoreSlim News = new SemaphoreSlim(0, 1); // an account or a switch may have changed

        // Accounts the main PC started here: it may close them again also when they are not shared any more
        private static readonly ConcurrentDictionary<string, bool> StartedForTeam = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The main PC is connected.</summary>
        public static bool IsConnected => Now?.Wire.IsClosed == false;

        /// <summary>Much of what was said here still waits to be sent to the main PC: the clients here have to wait before they say more.</summary>
        internal static bool IsBehind => Now?.Wire is TeamWire To && To.IsBehind && !To.IsClosed;

        #region What the scripts here ask the team

        /// <summary>A client's "Hive." command goes to the main PC, as it is.</summary>
        internal static void Forward(ControlledAccount Account, Command What, string Message, NexusConnection From)
        {
            string Id = What.Payload.TryGetValue("Id", out string Found) ? Found : null;

            // The user's own page and the app's scripts here hear of it too
            if (What.Name == "Hive.Ready") NexusServer.SetReady(Account, !(What.Payload.TryGetValue("Ready", out string Said) && bool.TryParse(Said, out bool Is)) || Is);

            if (!string.IsNullOrEmpty(Id) && Id[0] != 'T')
            {
                const string Renew = "too old for a team of several PCs. Click \"Get Nexus.lua\" on this PC and put the new file in your executor's autoexec folder.";

                if (!From.ToldTooOld) NexusServer.Note($"{Account.Username}'s Nexus.lua is {Renew}"); // few scripts show the reason they get

                From.ToldTooOld = true;
                AnswerNo(From, Id, $"This Nexus.lua is {Renew}");
                return;
            }

            Session To = Now;

            if (To == null || To.Wire.IsClosed) { AnswerNo(From, Id, $"The main PC of the team ({MainName}) is not connected right now."); return; }

            Introduce(To, Account, From);

            To.Wire.Send(TeamFrame.Said, From.Number, Message);
        }

        /// <summary>A client is still there: the main PC has to know, or it would take its locks away.</summary>
        internal static void Ping(ControlledAccount Account, NexusConnection From)
        {
            if (From == null || Now is not Session To || To.Wire.IsClosed) return;
            if (!Account.InHive && !ReferenceEquals(From.ToldTeam, To)) return; // it takes no part: where it plays is not the team's business

            Introduce(To, Account, From);

            To.Wire.Send(TeamFrame.Said, From.Number, "{\"Name\":\"ping\"}");
        }

        // The first time it is heard of on this connection. A client's messages come one after the other, so this needs no lock
        private static void Introduce(Session To, ControlledAccount Account, NexusConnection From)
        {
            if (ReferenceEquals(From.ToldTeam, To)) return;

            From.ToldTeam = To;
            To.Clients[From.Number] = From;
            To.Wire.Send(TeamFrame.Opened, From.Number, JsonConvert.SerializeObject(new { Name = Account.Username, JobId = Account.InGameJobId }));
        }

        /// <summary>A client here is gone.</summary>
        internal static void ConnectionEnded(NexusConnection Gone)
        {
            if (Gone.ToldTeam is not Session Told) return;

            Told.Clients.TryRemove(Gone.Number, out _);
            Told.Wire.Send(TeamFrame.Ended, Gone.Number);
        }

        #endregion

        #region The connection to the main PC

        private static void OpenMember() // under Sync
        {
            if (Membering != null) return;

            Membership = true;
            Membering = new CancellationTokenSource();

            CancellationToken Stopping = Membering.Token;

            NexusServer.LetGoOfLocks(); // they are kept at the main PC from now on
            NexusServer.HiveChanged += Nudge;

            Task.Run(() => KeepConnected(Stopping));
        }

        private static void CloseMember(bool Leaving = false) // under Sync
        {
            if (Membering == null) return;

            Membering.Cancel();
            Membering = null;
            NexusServer.HiveChanged -= Nudge;

            Session Had = Now;

            Now = null;

            if (Had == null) return;

            if (Leaving) Had.Wire.Send(TeamFrame.Leave);

            _ = Had.Wire.Finish();
        }

        private static void Nudge()
        {
            if (Membership && News.CurrentCount == 0)
                try { News.Release(); } catch (SemaphoreFullException) { }
        }

        private static async Task KeepConnected(CancellationToken Stopping)
        {
            int Wait = 2;

            while (!Stopping.IsCancellationRequested)
            {
                bool Was = false;

                try { Was = await Work(Stopping); }
                catch (Exception x) when (TeamWire.IsGone(x)) { SetProblem($"{MainName} cannot be reached. Is it on, and is Account Control started there?", Stopping); }
                catch (Exception x)
                {
                    Program.Logger.Error($"Team: the connection to the main PC failed: {x}");
                    SetProblem("The connection failed: " + x.Message, Stopping);
                }

                if (Stopping.IsCancellationRequested) return;

                Wait = Was ? 2 : Math.Min(15, Wait + 2);

                try { await Task.Delay(TimeSpan.FromSeconds(Wait), Stopping); }
                catch (OperationCanceledException) { return; }
            }
        }

        private static void SetProblem(string What, CancellationToken Stopping)
        {
            lock (Sync)
            {
                if (Stopping.IsCancellationRequested || Problem == What) return;

                Problem = What;
            }

            if (What != null) Program.Logger.Info($"Team: {What}");

            Tell();
        }

        // One connection, from beginning to end. True when it was in the team for a while
        private static async Task<bool> Work(CancellationToken Stopping)
        {
            string Address, Host;
            int Port;
            byte[] Print, Key;

            lock (Sync) (Address, Host, Port, Print, Key) = (Data.MainAddress, Data.MainHost, Data.MainPort, Data.MainPrint, Data.Key);

            (TcpClient Client, TeamWire Wire, byte[] _) = await Reach(Address, Host, Port, Seen => CryptographicOperations.FixedTimeEquals(Seen, Print), Stopping);

            using (Client)
            using (Stopping.Register(() => { if (Now?.Wire != Wire) Wire.Close(); })) // one that is in the team is finished by CloseMember
            {
                Session Mine = new Session { Wire = Wire };

                try
                {
                    Wire.Send(TeamFrame.Hello, 0, JsonConvert.SerializeObject(new Greeting { Version = Version, Name = OwnName, Key = Key }));

                    if (await Wire.Read() is not (TeamFrame Kind, _, byte[] Content)) throw new SocketException((int)SocketError.ConnectionReset);

                    if (Kind == TeamFrame.Refused)
                    {
                        Refusal Why = TeamPc.Read<Refusal>(Content);

                        if (Why?.Reason == "removed") RemovedByMain(Stopping);
                        else SetProblem(SafeError(Why?.Text), Stopping);

                        return false;
                    }

                    if (Kind != TeamFrame.Welcome) throw new SocketException((int)SocketError.ConnectionReset);

                    Wire.Longest = TeamWire.MaxFromMain;

                    string Told = SendAccounts(Wire, null);

                    lock (Sync)
                    {
                        if (Stopping.IsCancellationRequested) return false;

                        string Reached = (Client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(), Name = CleanName(TeamPc.Read<Welcome>(Content)?.Name);

                        if (Reached != null && (Reached != Data.MainAddress || Name != Data.MainName)) { Data.MainAddress = Reached; Data.MainName = Name; Data.MainHost = Name; Save(); } // the router gave it another address

                        Problem = null;
                        Now = Mine;
                    }

                    NexusServer.Note($"Connected to the team of {MainName}.");
                    NexusServer.ReconnectClients(); // their scripts join channels, watch values and so on once, when they connect
                    Tell();

                    Task Describing = Describe(Wire, Told);

                    while (await Wire.Read() is (TeamFrame What, long Number, byte[] Body))
                    {
                        switch (What)
                        {
                            case TeamFrame.Tell:
                                if (Mine.Clients.TryGetValue(Number, out NexusConnection To) && MayTell(Body)) To.Send(Body);
                                break;

                            case TeamFrame.Drop:
                                if (Mine.Clients.TryGetValue(Number, out NexusConnection Ending)) Ending.Close();
                                break;

                            case TeamFrame.Launch:
                            case TeamFrame.Close:
                                // Read here: it can wait for long, and what was sent must not stay in memory with it
                                Order Ordered = Body.Length > MaxOrder ? null : TeamPc.Read<Order>(Body);

                                _ = Task.Run(() => Act(Wire, Number, Ordered, What == TeamFrame.Launch ? Launch : CloseRoblox));
                                break;

                            case TeamFrame.Leave: RemovedByMain(Stopping); return true;
                        }
                    }

                    return true;
                }
                finally
                {
                    Wire.Close();

                    bool Mattered = false;

                    lock (Sync) if (ReferenceEquals(Now, Mine)) { Now = null; Mattered = Membership; }

                    if (Mattered)
                    {
                        SetProblem($"The connection to {MainName} was lost. Trying again.", Stopping);
                        NexusServer.Note($"The connection to {MainName} was lost.");
                        NexusServer.ReconnectClients(); // whatever they were waiting for will not come any more
                    }
                }
            }
        }

        private sealed class Refusal { public string Reason, Text; }
        private sealed class Welcome { public string Name; }
        private sealed class Question { public byte[] Salt; }

        private static void RemovedByMain(CancellationToken Stopping)
        {
            if (Stopping.IsCancellationRequested) return;

            string Main = MainName;

            Leave();

            lock (Sync) Problem = $"{Main} took this PC out of its team.";

            NexusServer.Note($"{Main} took this PC out of its team.");
            Tell();
        }

        /// <summary>
        /// Connects to the main PC, at its address or else by its name. Only to addresses of a home network or Tailscale, and only
        /// when it shows the certificate that is expected: nothing is sent to anyone else.
        /// </summary>
        private static async Task<(TcpClient, TeamWire, byte[] Print)> Reach(string Address, string Host, int Port, Func<byte[], bool> Expected, CancellationToken Stopping)
        {
            List<IPAddress> Places = new List<IPAddress>();
            Exception Last = null;

            if (IPAddress.TryParse(Address, out IPAddress Known)) Places.Add(Known);

            for (int i = 0; i < Places.Count || Host != null; i++)
            {
                if (i >= Places.Count)
                {
                    string Name = Host;

                    Host = null;

                    try { Places.AddRange((await Dns.GetHostAddressesAsync(Name, AddressFamily.InterNetwork, Stopping).WaitAsync(TimeSpan.FromSeconds(5), Stopping)).Where(Each => !Places.Contains(Each)).Take(4)); }
                    catch (Exception x) when (x is SocketException || x is TimeoutException || x is ArgumentException) { }

                    if (i >= Places.Count) break;
                }

                if (!PhoneControl.IsAllowed(PhoneControl.ToNumber(Places[i]), true)) continue;

                TcpClient Client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };

                try
                {
                    using CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Stopping);

                    Limit.CancelAfter(6000);

                    await Client.ConnectAsync(Places[i], Port, Limit.Token);

                    byte[] Print = null;
                    SslStream Secure = new SslStream(Client.GetStream(), false);

                    await Secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "team",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (Sender, Shown, Chain, Errors) => Shown != null && Expected(Print = SHA256.HashData(Shown.GetRawCertData())),
                    }, Limit.Token);

                    return (Client, new TeamWire(Secure), Print);
                }
                catch (Exception x) when (TeamWire.IsGone(x) && !Stopping.IsCancellationRequested)
                {
                    Client.Dispose();
                    Last = x;
                }
                catch { Client.Dispose(); throw; }
            }

            throw Last ?? new SocketException((int)SocketError.HostUnreachable);
        }

        #endregion

        #region Joining

        private static CancellationTokenSource Joining; // under Sync

        /// <summary>
        /// Joins the team the code is for: asks the main PC and waits until its user allows it. Shown gets the number both PCs
        /// show. Returns null when it worked, otherwise why not.
        /// </summary>
        public static async Task<string> Join(string Code, Action<string> Shown)
        {
            if (!ReadCode(Code, out uint Address, out int Port, out byte[] Print, out byte[] Secret)) return "That is not a whole code. Copy it again, or check it for typing mistakes.";
            if (!PhoneControl.IsAllowed(Address, true)) return "That code is not for a PC on your home network or Tailscale.";

            CancellationTokenSource Mine = new CancellationTokenSource();

            lock (Sync)
            {
                if (!Open) return "Start Account Control first.";
                if (Loaded().Role != TeamRole.None) return "This PC is part of a team already.";

                Joining?.Cancel();
                Joining = Mine;
            }

            string Where = new IPAddress(new[] { (byte)(Address >> 24), (byte)(Address >> 16), (byte)(Address >> 8), (byte)Address }).ToString();
            byte[] Key = RandomNumberGenerator.GetBytes(KeyBytes);

            try
            {
                (TcpClient Client, TeamWire Wire, byte[] Whole) = await Reach(Where, null, Port, Seen => CryptographicOperations.FixedTimeEquals(Seen.AsSpan(0, PrintBytes), Print), Mine.Token);

                using (Client)
                using (Mine.Token.Register(Wire.Close))
                    try
                    {
                        Wire.Send(TeamFrame.Hello, 0, JsonConvert.SerializeObject(new Greeting { Version = Version, Name = OwnName, Key = SHA256.HashData(Key), Code = Secret }));

                        bool Asked = false;

                        while (await Wire.Read() is (TeamFrame Kind, _, byte[] Content))
                        {
                            if (Kind == TeamFrame.Asked)
                            {
                                // Once: whoever knows the key could look for something random that gives the number it wants
                                if (Asked || TeamPc.Read<Question>(Content)?.Salt is not { Length: KeyBytes } Salt) return "The main PC did not answer as it should.";

                                Asked = true;
                                Wire.Send(TeamFrame.Hello, 0, JsonConvert.SerializeObject(new Greeting { Version = Version, Key = Key }));
                                Shown(NumberOf(Whole, Key, Salt));
                            }
                            else if (Kind == TeamFrame.Refused) return SafeError(TeamPc.Read<Refusal>(Content)?.Text);
                            else if (Kind == TeamFrame.Welcome && Asked)
                            {
                                lock (Sync)
                                {
                                    if (Mine.IsCancellationRequested || Data.Role != TeamRole.None) return "It was cancelled.";

                                    string Name = CleanName(TeamPc.Read<Welcome>(Content)?.Name);

                                    Data.Role = TeamRole.Member;
                                    Data.MainName = Data.MainHost = Name;
                                    Data.MainAddress = Where;
                                    Data.MainPort = Port;
                                    Data.MainPrint = Whole;
                                    Data.Key = Key;
                                    Problem = null;
                                    Save();

                                    Membership = true;

                                    if (Open) OpenMember();
                                }

                                Tell();

                                return null;
                            }
                        }

                        return Mine.IsCancellationRequested ? "It was cancelled." : "The main PC ended the connection.";
                    }
                    finally { Wire.Close(); }
            }
            catch (Exception x) when (TeamWire.IsGone(x)) { return Mine.IsCancellationRequested ? "It was cancelled." : "The main PC could not be reached. Is the code still on its screen, and are both PCs on the same network? Its Windows Firewall has to let the account manager in too."; }
            finally { lock (Sync) if (ReferenceEquals(Joining, Mine)) Joining = null; }
        }

        public static void StopJoining() { lock (Sync) Joining?.Cancel(); }

        #endregion

        #region What the main PC may have done here

        private static string SendAccounts(TeamWire To, string Before)
        {
            string Now = JsonConvert.SerializeObject(NexusServer.Everyone().Take(MaxAccounts).Select(Each => new TeamAccount
            {
                Name = Each.Username, // of one that takes no part this is all, so its script can be told why
                UserId = Each.InHive ? Each.LinkedAccount?.UserID ?? 0 : 0,
                Group = !Each.InHive ? null : Each.LinkedAccount?.Group,
                Alias = !Each.InHive ? null : Each.LinkedAccount?.Alias,
                Description = !Each.InHive ? null : Each.LinkedAccount?.Description is { Length: > 2000 } Long ? Long.Substring(0, 2000) : Each.LinkedAccount?.Description,
                Uses = Each.CanUseOthers,
                Shared = Each.Shared,
            }));

            if (Now != Before) To.Send(TeamFrame.Accounts, 0, Now);

            return Now;
        }

        // Tells the main PC when an account or a switch here changes. Looked at now and then as well: a new alias or group says nothing
        private static async Task Describe(TeamWire To, string Told)
        {
            while (!To.IsClosed)
            {
                await News.WaitAsync(5000);

                if (To.IsClosed) return;

                try { Told = SendAccounts(To, Told); }
                catch (Exception x) { Program.Logger.Error($"Team: the accounts could not be told: {x.Message}"); }

                await Task.Delay(200); // several switches at once are one message
            }
        }

        private sealed class Order { public string Account, Job, Leader; public long Place, LeaderId; }

        private const int MaxOrder = 4 * 1024;
        private static int Acting; // orders that are being carried out
        private static readonly ConcurrentDictionary<string, bool> Launching = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // accounts whose launch for the team has not ended

        private static async Task Act(TeamWire To, long Number, Order What, Func<Order, Task<object>> Do)
        {
            object Answer;

            try
            {
                if (Interlocked.Increment(ref Acting) > 2 * MaxAccounts) Answer = new { Result = "Too many launches are waiting there." };
                else Answer = What?.Account != null ? await Do(What) : new { Result = "That was not understood." };
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Team: what the main PC asked for failed: {x}");
                Answer = new { Result = x.Message };
            }
            finally { Interlocked.Decrement(ref Acting); }

            To.Send(TeamFrame.Result, Number, JsonConvert.SerializeObject(Answer));
        }

        private static async Task<object> Launch(Order What)
        {
            ControlledAccount Target = NexusServer.Find(What.Account);

            if (!IsMember || Target == null || !Target.Shared) return new { Result = $"{What.Account} is not shared on {OwnName}." };

            TeamAccount Leader = What.Leader == null ? null : TeamAccount.Checked(new TeamAccount { Name = What.Leader, UserId = What.LeaderId });

            if (What.Leader != null ? Leader == null || Leader.UserId <= 0 : What.Place <= 0) return new { Result = "There is no place to launch it into." };
            if (What.Job?.Length > 200) return new { Result = "That is not a server id." };

            // Once at a time, or they would pile up here and go on long after this PC left the team
            if (!Launching.TryAdd(Target.Username, true)) return new { Result = $"{Target.Username} is being launched on {OwnName} already." };

            try
            {
                StartedForTeam[Target.Username] = true;

                (string Result, bool Refused, bool JoinsOff) = await NexusServer.LaunchForTeam(Target, What.Place, What.Job, Leader);

                return new { Result, Refused, JoinsOff };
            }
            finally { Launching.TryRemove(Target.Username, out _); }
        }

        private static async Task<object> CloseRoblox(Order What)
        {
            ControlledAccount Target = NexusServer.Find(What.Account);

            if (Target == null || !(StartedForTeam.TryRemove(Target.Username, out _) || Target.Shared)) return new { Closed = 0 };

            int Closed = await NexusServer.CloseClientFully(Target);

            if (Closed > 0) NexusServer.Note($"Closed {Target.Username}'s Roblox for the team.");

            return new { Closed };
        }

        #endregion
    }
}
