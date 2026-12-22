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
    /// A phone gets in with a one-time code from the QR code, which ends after two minutes, the first use or five wrong
    /// tries. From then on it holds its own random key, of which the app keeps a fingerprint only.
    /// </summary>
    internal static class PhoneControl
    {
        public const int DefaultPort = 47823, MaxPhones = 8;

        internal const int KeyBytes = 32, CodeBytes = 16;

        private const int PortsToTry = 20, WrongTriesAllowed = 5, CommandsPerMinute = 30;

        private static readonly TimeSpan PairingTime = TimeSpan.FromMinutes(2), CertificateLife = TimeSpan.FromDays(800), RenewBefore = TimeSpan.FromDays(30);
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Account Manager phone control");

        private static string FileName => Path.Combine(Program.DataFolder, "PhoneControl.dat");

        private sealed class Saved
        {
            public bool On, Anywhere;
            public int Port;
            public byte[] Certificate; // PKCS#12 with its key; the file around it is encrypted
            public List<PairedPhone> Phones = new List<PairedPhone>();
        }

        private static readonly object Sync = new object();
        private static Saved Data;          // held only while it is on
        private static PhoneServer Server;
        private static bool Started, Stopped, Unsaved;

        private static byte[] CodeHash;     // the pairing code that is out, or null
        private static long CodeUntil;      // Environment.TickCount64
        private static int CodeWrong;

        /// <summary>It was turned on or off, a phone was added or removed, or the server's state changed. Any thread.</summary>
        public static event Action Changed;

        /// <summary>A phone was paired with the code that was out. Any thread.</summary>
        public static event Action<string> Paired;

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

                    return LocalAddress(Data.Anywhere) is IPAddress Found ? $"https://{Found}:{Server.Port}/" : null;
                }
            }
        }

        public static void Start()
        {
            lock (Sync)
            {
                if (Started) return;

                Started = true;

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
                CodeWrong = 0;

                string Address = $"https://{Found}:{Server.Port}/#{Base64Url.EncodeToString(Code)}";

                CryptographicOperations.ZeroMemory(Code);

                return Address;
            }
        }

        /// <summary>The code that is out stops working.</summary>
        public static void EndPairing() { lock (Sync) CodeHash = null; }

        /// <summary>True while a code is out that has not been used or run out.</summary>
        public static bool Pairing { get { lock (Sync) return CodeHash != null && Environment.TickCount64 < CodeUntil; } }

        internal enum PairResult { Paired, NoCode, Wrong, Full }

        /// <summary>A phone hands in a code. When it is the one that is out, the phone is added and Key is what it keeps.</summary>
        internal static PairResult TryPair(ReadOnlySpan<byte> Code, string Name, Span<byte> Key)
        {
            string Added;

            lock (Sync)
            {
                if (Server == null || CodeHash == null || Environment.TickCount64 >= CodeUntil) { CodeHash = null; return PairResult.NoCode; }

                Span<byte> Hash = stackalloc byte[SHA256.HashSizeInBytes];

                SHA256.HashData(Code, Hash);

                if (!CryptographicOperations.FixedTimeEquals(Hash, CodeHash))
                {
                    if (++CodeWrong >= WrongTriesAllowed)
                    {
                        CodeHash = null;
                        Program.Logger.Warn("Phone control: the pairing code was guessed wrong too often and no longer works");
                    }

                    return PairResult.Wrong;
                }

                CodeHash = null; // one use

                if (Data.Phones.Count >= MaxPhones) return PairResult.Full;

                RandomNumberGenerator.Fill(Key);

                Added = UniqueName(Name, Data.Phones);

                Data.Phones.Add(new PairedPhone { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), Name = Added, KeyHash = SHA256.HashData(Key), Added = DateTime.UtcNow, LastSeen = DateTime.UtcNow });

                Save(Data);

                Program.Logger.Info($"Phone control: paired \"{Added}\"");
            }

            Changed?.Invoke();
            Paired?.Invoke(Added);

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

                if (Now - Found.LastSeen > TimeSpan.FromHours(1) || Now < Found.LastSeen) // written now and then, not on every request
                {
                    Found.LastSeen = Now;
                    Save(Data);
                }
                else if (Now - Found.LastSeen > TimeSpan.FromMinutes(1))
                {
                    Found.LastSeen = Now;
                    Unsaved = true;
                }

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
            Problem = null;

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

            CertificateRequest Request = new CertificateRequest("CN=Account Manager phone control", Key, HashAlgorithmName.SHA256);

            Request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            Request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            Request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // a server's

            SubjectAlternativeNameBuilder Names = new SubjectAlternativeNameBuilder();

            Names.AddIpAddress(IPAddress.Loopback);

            foreach (IPAddress Each in LocalAddresses()) Names.AddIpAddress(Each);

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
            foreach (IPAddress Each in LocalAddresses())
            {
                uint Number = ToNumber(Each);

                if (IsTailscale(Number) == Anywhere && (Anywhere || (Number >> 16) != (169u << 8 | 254))) return Each;
            }

            return null;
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
                    Saved Found = JsonConvert.DeserializeObject<Saved>(Encoding.UTF8.GetString(Plain));

                    if (Found == null) return null;

                    Found.Phones = (Found.Phones ?? new List<PairedPhone>()).Where(Each => Each != null && Each.KeyHash?.Length == SHA256.HashSizeInBytes && !string.IsNullOrEmpty(Each.Id)).Take(MaxPhones).ToList();

                    foreach (PairedPhone Each in Found.Phones) Each.Name ??= string.Empty;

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

            byte[] Plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Now));

            try
            {
                string Part = FileName + ".tmp";

                File.WriteAllBytes(Part, ProtectedData.Protect(Plain, Entropy, DataProtectionScope.CurrentUser));
                File.Move(Part, FileName, true); // never half a file
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is CryptographicException)
            {
                Program.Logger.Error($"Phone control: its settings could not be saved: {x.Message}");
            }
            finally { CryptographicOperations.ZeroMemory(Plain); }
        }

        #endregion
    }
}
