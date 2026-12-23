using Newtonsoft.Json;
using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>A phone that was paired with the QR code. Only a fingerprint of its key is kept: the key itself exists on the phone alone.</summary>
    internal sealed class PairedPhone
    {
        public string Id = string.Empty;
        public string Name = string.Empty;
        public byte[] KeyHash;
        public DateTime Added, LastSeen; // UTC

        // How many commands it sent in the running minute; under PhoneControl's lock
        [JsonIgnore] public long MinuteStart;
        [JsonIgnore] public int Commands;
    }

    /// <summary>
    /// Phone control: a small remote page for the phone's browser (see PhoneServer and PhoneApi), with its switch, the paired
    /// phones and the pairing code.
    ///
    /// Off by default. While it is off nothing listens, no timer runs and nothing of it is held in memory: PhoneControl.dat
    /// is read when the app starts (or Settings asks) and let go again. That file is encrypted for this Windows account, is
    /// not part of a backup and is never restored from one, so a phone can only be paired at this PC.
    ///
    /// A phone gets in with a one-time code from the QR code, which ends after two minutes or its first use, and only once
    /// it has been allowed at the PC, where its kind, browser, address and a number that the phone shows too are put on
    /// screen. From then on it holds its own random key, of which the app keeps a fingerprint only. A phone that has not
    /// been used for 30 days is unpaired by itself.
    /// </summary>
    internal static class PhoneControl
    {
        public const int DefaultPort = 47823, MaxPhones = 8;

        internal const int KeyBytes = 32, CodeBytes = 16;

        private const int PortsToTry = 20, CommandsPerMinute = 30;

        /// <summary>A phone that has not opened the page for this long is no longer paired.</summary>
        public static readonly TimeSpan UnusedLife = TimeSpan.FromDays(30);

        private static readonly TimeSpan PairingTime = TimeSpan.FromMinutes(2), CertificateLife = TimeSpan.FromDays(800), RenewBefore = TimeSpan.FromDays(30);
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Account Manager phone control");

        private static string FileName => Path.Combine(Program.DataFolder, "PhoneControl.dat");

        private sealed class Saved
        {
            public bool On, Anywhere;
            public bool Trusted; // the user wants Tailscale's name and certificate used
            public int Port;
            [JsonIgnore] public byte[] Certificate; // PKCS#12 with its key. Kept beside the settings in the file, not in their text, so it is never held as a string.
            public List<PairedPhone> Phones = new List<PairedPhone>();
        }

        private static readonly object Sync = new object();
        private static Saved Data;          // held only while it is on
        private static PhoneServer Server;
        private static bool Started, Stopped, Unsaved;
        private static long SavedAt; // Environment.TickCount64

        private static byte[] CodeHash;     // the pairing code that is out, or null
        private static long CodeUntil;      // Environment.TickCount64

        // The phone that handed in the code and waits to be allowed at the PC, or null. It holds its key already, which opens nothing yet.
        private sealed class Request
        {
            public byte[] KeyHash;
            public string Name, Browser, From, Number;
            public PairedPhone Replaces; // its own earlier entry, when it was paired before
            public long Until;           // Environment.TickCount64
        }

        private static Request Asking;

        /// <summary>It was turned on or off, a phone was added or removed, or the server's state changed. Any thread.</summary>
        public static event Action Changed;

        /// <summary>A phone was allowed at the PC and is paired now. Any thread.</summary>
        public static event Action<string> Paired;

        /// <summary>A phone handed in the code and waits to be allowed: see <see cref="Waiting"/>. Any thread.</summary>
        public static event Action Asked;

        /// <summary>Why it is on but can't be reached, or null.</summary>
        public static string Problem { get; private set; }

        public static bool Running { get { lock (Sync) return Server != null; } }

        public static bool On { get { lock (Sync) return (Data ?? Load())?.On == true; } }

        /// <summary>True when phones reach it through Tailscale's private network, false for the home network only.</summary>
        public static bool Anywhere { get { lock (Sync) return (Data ?? Load())?.Anywhere == true; } }

        /// <summary>The address phones open, or null while it is not running.</summary>
        public static string Address
        {
            get
            {
                lock (Sync)
                {
                    if (Server == null) return null;

                    return AddressNow();
                }
            }
        }

        // The trusted name when there is one, else this PC's address. Under Sync, with Server set.
        private static string AddressNow() => AddressNow(LocalAddress(Data.Anywhere));

        private static string AddressNow(IPAddress Found) => Found == null ? null : $"https://{(Data.Anywhere && Server.TrustedName is string Name ? Name : Found.ToString())}:{Server.Port}/";

        #region The trusted name

        private static CancellationTokenSource Naming; // the task below, while it runs; under Sync
        private static string NameProblem;             // why there is no trusted name yet; under Sync
        private static bool NameNeedsSwitch;

        /// <summary>Uses Tailscale's name and certificate from now on, or stops using them.</summary>
        public static void SetTrusted(bool Wanted)
        {
            lock (Sync)
            {
                if (Stopped) return;

                Saved Now = Data ?? Load() ?? new Saved();

                Now.Trusted = Wanted;
                Save(Now);

                if (!Wanted)
                {
                    EndNaming();
                    Server?.Use(null);
                }
                else BeginNaming();
            }

            Changed?.Invoke();
        }

        /// <summary>Whether the trusted name is wanted, works (Name), or why not yet.</summary>
        public static void LookTrusted(out bool Wanted, out string Name, out string Why, out bool NeedsSwitch)
        {
            lock (Sync)
            {
                Wanted = (Data ?? Load())?.Trusted == true;
                Name = Server?.TrustedName;
                Why = NameProblem; // also while an earlier certificate still works
                NeedsSwitch = Name == null && NameNeedsSwitch;
            }
        }

        /// <summary>
        /// Asks Tailscale again now instead of at the next turn, for a window that waits for the user to turn certificates on.
        /// What is shown stays as it is until the answer is there.
        /// </summary>
        public static void LookAgainForName()
        {
            lock (Sync)
                if (Naming != null && NameNeedsSwitch) BeginNaming(true);
        }

        private static void EndNaming(bool KeepShown = false) // under Sync
        {
            Naming?.Cancel();
            Naming = null;

            if (KeepShown) return;

            NameProblem = null;
            NameNeedsSwitch = false;
        }

        private static void BeginNaming(bool KeepShown = false) // under Sync; also to look again at once
        {
            EndNaming(KeepShown);

            if (Server == null || !Data.Anywhere || !Data.Trusted) return;

            CancellationTokenSource Mine = Naming = new CancellationTokenSource();
            PhoneServer For = Server;

            _ = System.Threading.Tasks.Task.Run(() => KeepNamed(For, Mine));
        }

        // Gets the certificate and looks every hour whether Tailscale has renewed it or the PC has another name. While Tailscale is
        // not ready it looks again after 10 seconds, then less and less often, up to every 5 minutes; after a certificate was
        // refused only after 10 minutes, up to every 6 hours, as too many requests make the certificate's maker refuse all of them.
        private static async System.Threading.Tasks.Task KeepNamed(PhoneServer For, CancellationTokenSource Mine)
        {
            double Soon = 10, Later = 600; // seconds

            try
            {
                while (true)
                {
                    PhoneTailscale.Answer Found = null;
                    PhoneServer.Trusted Ready = null;

                    try
                    {
                        Found = await PhoneTailscale.Ask(Mine.Token);

                        if (Found.Certificate != null && $"https://{Found.Name}:{For.Port}/#".Length + 22 > QrCode.Longest)
                        {
                            Found.Certificate.Dispose();
                            Found.Certificate = null;
                            Found.Problem = "This PC's name is too long for a QR code. Give it a shorter name in Tailscale.";
                        }

                        if (Found.Certificate != null)
                        {
                            if (For.Uses(Found.Name, Found.Certificate)) Found.Certificate.Dispose();
                            else Ready = For.Prepare(Found.Name, Found.Certificate, Found.Between);
                        }
                    }
                    catch (Exception x) when (x is not OperationCanceledException) // tried again like any other problem
                    {
                        Program.Logger.Error($"Phone control: getting the trusted name failed: {x}");

                        Found?.Certificate?.Dispose();
                        Found = new PhoneTailscale.Answer { Refused = true, Problem = "It could not be set up: " + x.Message };
                    }

                    if (Found.Between != null) foreach (X509Certificate2 Each in Found.Between) Each.Dispose();

                    bool News;

                    lock (Sync)
                    {
                        if (Naming != Mine) { Ready?.Certificate.Dispose(); return; } // turned off meanwhile

                        News = Ready != null || Found.Problem != NameProblem;

                        if (Ready != null)
                        {
                            For.Use(Ready);
                            Program.Logger.Info("Phone control: using the name and certificate Tailscale gave this PC");
                        }
                        else if (Found.Problem != null && News) Program.Logger.Info($"Phone control: no new trusted name: {Found.Problem}");

                        NameProblem = Found.Problem;
                        NameNeedsSwitch = Found.HttpsOff;
                    }

                    if (News) Changed?.Invoke();

                    double Wait;

                    if (Found.Problem == null) { Wait = 3600; Soon = 10; Later = 600; }
                    else if (Found.Refused) { Wait = Later; Later = Math.Min(21600, Later * 2); }
                    else { Wait = Soon; Soon = Math.Min(300, Soon * 2); }

                    // By the clock on the wall, in steps: a long wait does not count the time the PC was asleep
                    DateTime Begun = DateTime.UtcNow;

                    do await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(Math.Min(300, Wait)), Mine.Token);
                    while (DateTime.UtcNow >= Begun && (DateTime.UtcNow - Begun).TotalSeconds < Wait - 1);
                }
            }
            catch (OperationCanceledException) { }
        }

        #endregion

        public static void Start()
        {
            lock (Sync)
            {
                if (Started) return;

                Started = true;

                if (Data != null) return; // turned on in Settings before this ran: the phones in memory are the ones connections hold

                Saved Found = Load();

                if (Found?.On != true) return; // nothing is kept while it is off

                Data = Found;
                Open();
            }

            Changed?.Invoke();
        }

        /// <summary>The manager is closing.</summary>
        public static void Stop()
        {
            lock (Sync)
            {
                Stopped = true;

                if (Unsaved && Data != null) Save(Data);

                Close();
                Data = null;
            }
        }

        public static void SetOn(bool Wanted)
        {
            lock (Sync)
            {
                if (Stopped) return;

                Saved Now = Data ?? Load() ?? new Saved();

                if (Now.On == Wanted && (Server != null) == Wanted) return;

                Now.On = Wanted;

                if (Wanted)
                {
                    Data = Now;
                    Open();
                }
                else
                {
                    Close();
                    Data = null;
                }

                Save(Now);
            }

            Changed?.Invoke();
        }

        public static void SetAnywhere(bool Wanted)
        {
            lock (Sync)
            {
                if (Stopped) return;

                Saved Now = Data ?? Load() ?? new Saved();

                if (Now.Anywhere == Wanted) return;

                Now.Anywhere = Wanted;
                Save(Now);

                if (Server != null) // the addresses it lets in change with this
                {
                    Close();
                    Open();
                }
            }

            Changed?.Invoke();
        }

        /// <summary>The paired phones, as copies.</summary>
        public static List<PairedPhone> Phones()
        {
            lock (Sync)
                return ((Data ?? Load())?.Phones ?? new List<PairedPhone>())
                    .Select(Each => new PairedPhone { Id = Each.Id, Name = Each.Name, Added = Each.Added, LastSeen = Each.LastSeen }).ToList();
        }

        /// <summary>Takes a phone's key away: it is refused from its next request on.</summary>
        public static void Remove(string Id)
        {
            lock (Sync)
            {
                Saved Now = Data ?? Load();

                if (Now == null || Now.Phones.RemoveAll(Each => Each.Id == Id) == 0) return;

                Save(Now);
            }

            Changed?.Invoke();
        }

        #region Pairing

        /// <summary>
        /// Makes a new one-time code (the one before stops working) and returns the address to show as a QR code, or null
        /// with the reason. The code is the part after "#", which a browser keeps to itself: it is never sent as part of the
        /// address, only by the page.
        /// </summary>
        public static string BeginPairing(out string Why)
        {
            lock (Sync)
            {
                Why = null;

                if (Server == null) { Why = Problem ?? "Phone control is turned off."; return null; }

                Sweep(Data);

                if (Data.Phones.Count >= MaxPhones) { Why = $"{MaxPhones} phones are paired already. Remove one first."; return null; }

                IPAddress Found = LocalAddress(Data.Anywhere);

                if (Found == null)
                {
                    Why = Data.Anywhere ? "Tailscale was not found on this PC. Install it, sign in, and try again." : "This PC is not connected to a home network.";
                    return null;
                }

                Span<byte> Code = stackalloc byte[CodeBytes];

                RandomNumberGenerator.Fill(Code);

                CodeHash = SHA256.HashData(Code);
                CodeUntil = Environment.TickCount64 + (long)PairingTime.TotalMilliseconds;
                Asking = null; // a phone that was waiting for the code before is not allowed any more

                string Address = AddressNow(Found) + "#" + Base64Url.EncodeToString(Code);

                CryptographicOperations.ZeroMemory(Code);

                return Address;
            }
        }

        /// <summary>The code that is out stops working, and a phone that waits to be allowed is turned away.</summary>
        public static void EndPairing() { lock (Sync) { CodeHash = null; Asking = null; } }

        /// <summary>True while a code is out that has not been used or run out.</summary>
        public static bool Pairing { get { lock (Sync) return CodeHash != null && Environment.TickCount64 < CodeUntil; } }

        /// <summary>
        /// The phone that waits to be allowed, to show at the PC: what it is, its browser, the address it came from and the
        /// number it shows on its own screen. False when none is waiting (any more).
        /// </summary>
        public static bool Waiting(out string Name, out string Browser, out string From, out string Number)
        {
            lock (Sync)
            {
                Request Now = Asking != null && Environment.TickCount64 < Asking.Until ? Asking : Asking = null;

                Name = Now?.Name;
                Browser = Now?.Browser;
                From = Now?.From;
                Number = Now?.Number;

                return Now != null;
            }
        }

        /// <summary>The user allows the waiting phone at the PC: it is paired from now on. False when none was waiting any more.</summary>
        public static bool Allow()
        {
            string Added;

            lock (Sync)
            {
                Request Now = Asking;

                Asking = null;

                if (Now == null || Server == null || Environment.TickCount64 >= Now.Until) return false;

                if (Now.Replaces != null) Data.Phones.Remove(Now.Replaces); // the same phone, paired again: its old key goes, and it is neither counted nor in the way of its own name

                if (Data.Phones.Count >= MaxPhones) return false;

                Added = UniqueName(Now.Name, Data.Phones);

                Data.Phones.Add(new PairedPhone { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), Name = Added, KeyHash = Now.KeyHash, Added = DateTime.UtcNow, LastSeen = DateTime.UtcNow });

                Save(Data);

                Program.Logger.Info($"Phone control: paired \"{Added}\" ({Now.Browser}, from {Now.From})");
            }

            Changed?.Invoke();
            Paired?.Invoke(Added);

            return true;
        }

        /// <summary>The user turns the waiting phone away. Its key never opened anything.</summary>
        public static void Refuse()
        {
            lock (Sync)
            {
                if (Asking != null) Program.Logger.Info($"Phone control: a phone was not allowed ({Asking.Name}, {Asking.Browser}, from {Asking.From})");

                Asking = null;
            }
        }

        /// <summary>The number a waiting phone shows, when Key is that phone's; otherwise null.</summary>
        internal static string WaitingNumber(ReadOnlySpan<byte> Key)
        {
            Span<byte> Hash = stackalloc byte[SHA256.HashSizeInBytes];

            SHA256.HashData(Key, Hash);

            lock (Sync)
            {
                if (Asking == null) return null;
                if (Environment.TickCount64 >= Asking.Until) { Asking = null; return null; }

                return CryptographicOperations.FixedTimeEquals(Hash, Asking.KeyHash) ? Asking.Number : null;
            }
        }

        internal enum PairResult { Paired, NoCode, Wrong, Full }

        /// <summary>
        /// A phone hands in a code. When it is the one that is out, Key is what the phone keeps, but it opens nothing until
        /// the phone has been allowed at the PC (<see cref="Allow"/>); Number is what both show meanwhile, so the user can
        /// tell it is their own phone that asks. Before is the entry of a phone that is paired already and pairs again.
        /// </summary>
        internal static PairResult TryPair(ReadOnlySpan<byte> Code, string Name, string Browser, string From, Span<byte> Key, out string Number, PairedPhone Before = null)
        {
            Number = null;

            lock (Sync)
            {
                if (Server == null || CodeHash == null || Environment.TickCount64 >= CodeUntil) { CodeHash = null; return PairResult.NoCode; }

                Span<byte> Hash = stackalloc byte[SHA256.HashSizeInBytes];

                SHA256.HashData(Code, Hash);

                // A wrong try does not end the code: that would let anyone on the network keep a phone from being paired. The code can't
                // be guessed (16 random bytes), and the address that sent it is counted against and shut out by the server.
                if (!CryptographicOperations.FixedTimeEquals(Hash, CodeHash)) return PairResult.Wrong;

                CodeHash = null; // one use

                if (Data.Phones.Count - (Before != null && Data.Phones.Contains(Before) ? 1 : 0) >= MaxPhones) return PairResult.Full;

                RandomNumberGenerator.Fill(Key);

                Number = RandomNumberGenerator.GetInt32(1000, 10000).ToString(System.Globalization.CultureInfo.InvariantCulture);

                Asking = new Request { KeyHash = SHA256.HashData(Key), Name = Name, Browser = Browser, From = From, Number = Number, Replaces = Before, Until = Environment.TickCount64 + (long)PairingTime.TotalMilliseconds };
            }

            Asked?.Invoke();

            return PairResult.Paired;
        }

        private static string UniqueName(string Name, List<PairedPhone> Others)
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Phone" : Name.Trim();

            if (!Others.Any(Each => Each.Name == Name)) return Name;

            for (int Number = 2; ; Number++)
                if (!Others.Any(Each => Each.Name == $"{Name} ({Number})")) return $"{Name} ({Number})";
        }

        /// <summary>The phone this key belongs to, or null. Key is the 32 bytes the phone was given.</summary>
        internal static PairedPhone Find(ReadOnlySpan<byte> Key)
        {
            PairedPhone Known = FindNow(Key, out bool Expired);

            if (Expired) Changed?.Invoke(); // outside the lock

            return Known;
        }

        private static PairedPhone FindNow(ReadOnlySpan<byte> Key, out bool Expired)
        {
            Expired = false;

            Span<byte> Hash = stackalloc byte[SHA256.HashSizeInBytes];

            SHA256.HashData(Key, Hash);

            lock (Sync)
            {
                if (Data == null) return null;

                PairedPhone Found = null;

                foreach (PairedPhone Each in Data.Phones) // every one is compared, so the time taken says nothing
                    if (Each.KeyHash != null && CryptographicOperations.FixedTimeEquals(Hash, Each.KeyHash)) Found = Each;

                if (Found == null) return null;

                DateTime Now = DateTime.UtcNow;

                if (Now - Found.LastSeen > UnusedLife) // forgotten or lost: it has to be paired again at the PC
                {
                    Data.Phones.Remove(Found);
                    Save(Data);

                    Program.Logger.Info($"Phone control: \"{Found.Name}\" was not used for {UnusedLife.TotalDays:0} days and is no longer paired");

                    Expired = true;

                    return null;
                }

                if (Now - Found.LastSeen > TimeSpan.FromMinutes(1)) // never set back: a PC clock that is wrong for a while must not make a phone look unused later
                {
                    Found.LastSeen = Now;
                    Unsaved = true;
                }

                if (Unsaved && Environment.TickCount64 - SavedAt >= 3600000) Save(Data); // written now and then, not on every request

                return Found;
            }
        }

        /// <summary>False when the phone was removed since it was found.</summary>
        internal static bool StillPaired(PairedPhone Phone) { lock (Sync) return Data != null && Data.Phones.Contains(Phone); }

        /// <summary>Counts a command of the phone's; false when it has sent too many in the last minute.</summary>
        internal static bool MayCommand(PairedPhone Phone)
        {
            lock (Sync)
            {
                long Now = Environment.TickCount64;

                if (Now - Phone.MinuteStart >= 60000) { Phone.MinuteStart = Now; Phone.Commands = 0; }

                return ++Phone.Commands <= CommandsPerMinute;
            }
        }

        /// <summary>The phone unpairs itself.</summary>
        internal static void Forget(PairedPhone Phone)
        {
            lock (Sync)
            {
                if (Data == null || !Data.Phones.Remove(Phone)) return;

                Save(Data);
            }

            Program.Logger.Info($"Phone control: \"{Phone.Name}\" disconnected itself");

            Changed?.Invoke();
        }

        #endregion

        #region The server

        private static void Open() // under Sync, with Data set and On
        {
            if (Server != null || Stopped) return;

            Problem = null;

            // Only the newest encryption (TLS 1.3) is offered, which Windows has had since Windows 11
            if (!Supported)
            {
                Problem = "Phone control needs Windows 11: older versions of Windows lack the encryption it uses (TLS 1.3).";

                Program.Logger.Warn("Phone control was not started: this Windows has no TLS 1.3");

                return;
            }

            X509Certificate2 Certificate = null;

            try
            {
                Certificate = LoadCertificate(Data.Certificate);

                if (Certificate == null)
                {
                    Data.Certificate = MakeCertificate();
                    Certificate = LoadCertificate(Data.Certificate) ?? throw new CryptographicException("The new certificate could not be loaded");

                    Save(Data);
                }

                int First = Data.Port is > 1024 and < 65536 ? Data.Port : DefaultPort;

                for (int Try = 0; Try < PortsToTry && Server == null; Try++)
                {
                    int Port = First + Try;

                    if (Port > 65535) break;

                    try { Server = new PhoneServer(Certificate, Port, Data.Anywhere); }
                    catch (SocketException) when (Try < PortsToTry - 1) { } // taken by another program
                }

                if (Server == null) throw new SocketException((int)SocketError.AddressAlreadyInUse);

                Certificate = null; // the server's now

                if (Server.Port != Data.Port)
                {
                    Data.Port = Server.Port;
                    Save(Data);
                }

                BeginNaming();

                Program.Logger.Info($"Phone control: listening on port {Server.Port} ({(Data.Anywhere ? "home network and Tailscale" : "home network only")})");
            }
            catch (Exception x)
            {
                Problem = x is SocketException ? "No free port was found for it on this PC." : "It could not be started: " + x.Message;

                Program.Logger.Error($"Phone control could not be started: {x}");
            }
            finally { Certificate?.Dispose(); }
        }

        private static void Close() // under Sync
        {
            CodeHash = null;
            Asking = null;
            Problem = null;
            EndNaming();

            if (Server == null) return;

            Server.Dispose();
            Server = null;

            Program.Logger.Info("Phone control: stopped");
        }

        private static X509Certificate2 LoadCertificate(byte[] Stored)
        {
            if (Stored == null || Stored.Length == 0) return null;

            X509Certificate2 Found = null;

            try
            {
                // Not EphemeralKeySet: Windows' TLS can't use a key that only exists in memory. Windows keeps this one in a file of its own until the certificate is let go.
                Found = X509CertificateLoader.LoadPkcs12(Stored, null, X509KeyStorageFlags.DefaultKeySet);

                DateTime Now = DateTime.Now;

                if (Found.HasPrivateKey && Now >= Found.NotBefore && Now + RenewBefore < Found.NotAfter) return Found;
            }
            catch (CryptographicException) { }

            Found?.Dispose();

            return null;
        }

        /// <summary>
        /// The app's own certificate: made here, signed by nobody, so a phone warns about it the first time. It follows what
        /// phones ask of any certificate (a short life, server use, the addresses named) so that warning is the only one.
        /// </summary>
        private static byte[] MakeCertificate()
        {
            using ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            CertificateRequest Request = new CertificateRequest("CN=Phone control", Key, HashAlgorithmName.SHA256);

            Request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            Request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            Request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // a server's

            SubjectAlternativeNameBuilder Names = new SubjectAlternativeNameBuilder();

            Names.AddDnsName("phone-control.local"); // not this PC's addresses: anyone who connects can read the certificate

            Request.CertificateExtensions.Add(Names.Build());

            DateTimeOffset Now = DateTimeOffset.UtcNow;

            using X509Certificate2 Made = Request.CreateSelfSigned(Now.AddDays(-1), Now + CertificateLife);

            return Made.Export(X509ContentType.Pkcs12);
        }

        #endregion

        #region Addresses

        /// <summary>True for an address of the home network (or this PC itself), and with Anywhere also for one of Tailscale's. Everything else is the internet.</summary>
        internal static bool IsAllowed(uint Address, bool Anywhere)
        {
            uint A = Address >> 24, B = (Address >> 16) & 0xFF;

            return A == 127 || A == 10 || (A == 172 && B >= 16 && B <= 31) || (A == 192 && B == 168) || (A == 169 && B == 254) || (Anywhere && IsTailscale(Address));
        }

        /// <summary>
        /// The same for a connection that arrived at this PC's address Reached: one from Tailscale has to come in through
        /// Tailscale's own adapter, and one from the home network through another. An internet provider that uses the same
        /// numbers as Tailscale for its customers is not let in that way.
        /// </summary>
        internal static bool IsAllowed(uint Address, uint Reached, bool Anywhere) =>
            Address != 0 && Reached != 0 && IsAllowed(Address, Anywhere) && IsAllowed(Reached, Anywhere) && IsTailscale(Address) == IsTailscale(Reached) &&
            (!IsTailscale(Reached) || ReachedThroughTailscale(Reached));

        private static bool IsTailscale(uint Address) => Address >> 22 == (100u << 2 | 1); // 100.64.0.0/10

        internal static uint ToNumber(IPAddress Address)
        {
            Span<byte> Bytes = stackalloc byte[4];

            return Address.AddressFamily == AddressFamily.InterNetwork && Address.TryWriteBytes(Bytes, out _) ? (uint)(Bytes[0] << 24 | Bytes[1] << 16 | Bytes[2] << 8 | Bytes[3]) : 0;
        }

        private static List<IPAddress> LocalAddresses()
        {
            List<IPAddress> Found = new List<IPAddress>();

            try
            {
                foreach (NetworkInterface Each in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (Each.OperationalStatus != OperationalStatus.Up || Each.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties Properties = Each.GetIPProperties();
                    bool Routed = Properties.GatewayAddresses.Any(Gate => Gate.Address.AddressFamily == AddressFamily.InterNetwork && !Gate.Address.Equals(IPAddress.Any));

                    foreach (UnicastIPAddressInformation Address in Properties.UnicastAddresses)
                    {
                        uint Number = ToNumber(Address.Address);

                        if (Number == 0 || Number >> 24 == 127 || !IsAllowed(Number, true)) continue;

                        // The one with a way out (the router's network) comes before virtual ones
                        if (Routed && !IsTailscale(Number)) Found.Insert(0, Address.Address);
                        else Found.Add(Address.Address);
                    }
                }
            }
            catch (NetworkInformationException x) { Program.Logger.Error($"Phone control: the network adapters could not be read: {x.Message}"); }

            return Found;
        }

        /// <summary>This PC's address for phones: Tailscale's with Anywhere, else the home network's. Null when there is none.</summary>
        internal static IPAddress LocalAddress(bool Anywhere)
        {
            if (!Anywhere && OutwardAddress() is IPAddress Main) return Main;

            foreach (IPAddress Each in LocalAddresses())
            {
                uint Number = ToNumber(Each);

                if (IsTailscale(Number) == Anywhere && (Anywhere || (Number >> 16) != (169u << 8 | 254))) return Each;
            }

            return null;
        }

        // The address Windows itself would send from: with several adapters (a VPN, virtual machines) that is the home network's.
        // Nothing is sent: "connecting" a UDP socket only picks the route.
        private static IPAddress OutwardAddress()
        {
            try
            {
                using Socket Probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                Probe.Connect(new IPAddress(new byte[] { 192, 0, 2, 1 }), 9); // an address set aside for examples

                if (Probe.LocalEndPoint is IPEndPoint Here)
                {
                    uint Number = ToNumber(Here.Address);

                    if (Number >> 24 != 127 && (Number >> 16) != (169u << 8 | 254) && IsAllowed(Number, false) && IsHomeAdapter(Here.Address)) return Here.Address;
                }
            }
            catch (SocketException) { } // no network

            return null;
        }

        // A network card or Wi-Fi with a router behind it. A VPN that takes all traffic is neither, and a phone at home can't reach its address.
        private static bool IsHomeAdapter(IPAddress Address)
        {
            try
            {
                foreach (NetworkInterface Each in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (Each.OperationalStatus != OperationalStatus.Up) continue;
                    if (Each.NetworkInterfaceType != NetworkInterfaceType.Ethernet && Each.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 && Each.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet) continue;

                    IPInterfaceProperties Properties = Each.GetIPProperties();

                    if (Properties.UnicastAddresses.Any(Own => Own.Address.Equals(Address)))
                        return Properties.GatewayAddresses.Any(Gate => Gate.Address.AddressFamily == AddressFamily.InterNetwork && !Gate.Address.Equals(IPAddress.Any));
                }
            }
            catch (NetworkInformationException) { }

            return false;
        }

        /// <summary>The listener ended by itself. Any thread.</summary>
        internal static void Failed(PhoneServer Which)
        {
            lock (Sync)
            {
                if (Server != Which) return;

                Close();

                Problem = "It stopped unexpectedly. Turn it off and on again.";
            }

            Changed?.Invoke();
        }

        // Phones that were not used for too long are taken off the list where it is shown or counted, not only when they next connect. Under Sync.
        private static void Sweep(Saved Now)
        {
            DateTime Limit = DateTime.UtcNow - UnusedLife;

            if (Now.Phones.RemoveAll(Each => Each.LastSeen < Limit) == 0) return;

            Save(Now);

            _ = System.Threading.Tasks.Task.Run(() => Changed?.Invoke()); // not under the lock; whoever shows the list reads it again
        }

        /// <summary>True once it has been set up at some time: its file is there.</summary>
        public static bool HasSetup { get { lock (Sync) return Data != null || File.Exists(FileName); } }

        /// <summary>False on a Windows without TLS 1.3 (before Windows 11), where it can't be started.</summary>
        public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

        // Whether a connection that reached this address of the PC came in through Tailscale's own adapter. Some internet providers
        // give their customers addresses from the same range, and a PC plugged straight into one must not take those for Tailscale.
        private static uint AdapterAsked;
        private static bool AdapterIsTailscale;
        private static long AdapterAskedAt;

        internal static bool ReachedThroughTailscale(uint Reached)
        {
            lock (Entropy) // any private object: only these three fields
            {
                long Now = Environment.TickCount64;

                if (Reached == AdapterAsked && Now - AdapterAskedAt < 60000) return AdapterIsTailscale;

                bool Found = false;

                try
                {
                    foreach (NetworkInterface Each in NetworkInterface.GetAllNetworkInterfaces())
                        if (Each.GetIPProperties().UnicastAddresses.Any(Own => ToNumber(Own.Address) == Reached))
                            Found = Each.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) || Each.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
                }
                catch (NetworkInformationException) { }

                AdapterAsked = Reached;
                AdapterIsTailscale = Found;
                AdapterAskedAt = Now;

                return Found;
            }
        }

        /// <summary>The port it listens on, or will: the one in use, else the one it used last, else the usual one.</summary>
        public static int Port
        {
            get
            {
                lock (Sync)
                {
                    if (Server != null) return Server.Port;

                    int Kept = (Data ?? Load())?.Port ?? 0;

                    return Kept is > 1024 and < 65536 ? Kept : DefaultPort;
                }
            }
        }

        /// <summary>Everything Settings shows, read once.</summary>
        public static List<PairedPhone> Look(out bool IsOn, out bool IsRunning, out bool IsAnywhere, out string At, out string Why)
        {
            lock (Sync)
            {
                Saved Now = Data ?? Load();

                if (Now != null) Sweep(Now);

                IsOn = Now?.On == true;
                IsAnywhere = Now?.Anywhere == true;
                IsRunning = Server != null;
                Why = Problem;
                At = Server != null ? AddressNow() : null;

                return (Now?.Phones ?? new List<PairedPhone>()).Select(Each => new PairedPhone { Id = Each.Id, Name = Each.Name, Added = Each.Added, LastSeen = Each.LastSeen }).ToList();
            }
        }

        #endregion

        #region The file

        private static Saved Load()
        {
            try
            {
                if (!File.Exists(FileName)) return null;

                byte[] Plain = ProtectedData.Unprotect(File.ReadAllBytes(FileName), Entropy, DataProtectionScope.CurrentUser);

                try
                {
                    // The length of the settings' text, the text, then the certificate as it is
                    if (Plain.Length < 4) return null;

                    int Length = BitConverter.ToInt32(Plain, 0);

                    if (Length < 2 || Length > Plain.Length - 4) return null;

                    Saved Found = JsonConvert.DeserializeObject<Saved>(Encoding.UTF8.GetString(Plain, 4, Length));

                    if (Found == null) return null;

                    Found.Certificate = Plain.AsSpan(4 + Length).ToArray();

                    Found.Phones = (Found.Phones ?? new List<PairedPhone>()).Where(Each => Each != null && Each.KeyHash?.Length == SHA256.HashSizeInBytes && !string.IsNullOrEmpty(Each.Id)).Take(MaxPhones).ToList();

                    foreach (PairedPhone Each in Found.Phones) Each.Name ??= string.Empty;

                    Found.Phones.RemoveAll(Each => DateTime.UtcNow - Each.LastSeen > UnusedLife); // gone for good the next time the file is written

                    return Found;
                }
                finally { CryptographicOperations.ZeroMemory(Plain); }
            }
            catch (Exception x) when (x is CryptographicException || x is IOException || x is UnauthorizedAccessException || x is JsonException)
            {
                // Copied from another PC or Windows account, or damaged: it starts off, with no phones
                Program.Logger.Warn($"Phone control: its settings could not be read, so it is off and no phone is paired: {x.Message}");

                return null;
            }
        }

        private static void Save(Saved Now) // under Sync
        {
            Unsaved = false;
            SavedAt = Environment.TickCount64;

            byte[] Text = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Now)), Certificate = Now.Certificate ?? Array.Empty<byte>();
            byte[] Plain = new byte[4 + Text.Length + Certificate.Length];

            BitConverter.TryWriteBytes(Plain, Text.Length);
            Text.CopyTo(Plain, 4);
            Certificate.CopyTo(Plain, 4 + Text.Length);

            try
            {
                string Part = FileName + ".tmp";

                File.WriteAllBytes(Part, ProtectedData.Protect(Plain, Entropy, DataProtectionScope.CurrentUser));
                File.Move(Part, FileName, true); // never half a file
                SaveProblems.Saved("the phone control settings");
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is CryptographicException)
            {
                Program.Logger.Error($"Phone control: its settings could not be saved: {x.Message}");
                Unsaved = true;
                SaveProblems.Failed("the phone control settings", x.Message, () => { lock (Sync) if (Unsaved) Save(Data ?? Now); });
            }
            finally { CryptographicOperations.ZeroMemory(Plain); }
        }

        #endregion
    }
}
