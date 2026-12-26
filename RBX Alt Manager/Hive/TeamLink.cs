using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Hive
{
    internal enum TeamRole { None, Main, Member }

    /// <summary>One account of another PC, as that PC describes it. Never anything to sign in with.</summary>
    internal sealed class TeamAccount
    {
        public string Name = string.Empty, Group, Alias, Description;
        [JsonProperty("UserId")] public long RobloxId;
        public bool Uses, Shared; // its two switches

        /// <summary>Cut to what the app itself would allow, and null when it is not an account at all: the other PC may send anything.</summary>
        public static TeamAccount Checked(TeamAccount Sent)
        {
            if (Sent?.Name == null || Sent.Name.Length is 0 or > 30 || !Sent.Name.All(Each => char.IsAsciiLetterOrDigit(Each) || Each == '_')) return null;

            Sent.Group = Cut(Sent.Group, 100);
            Sent.Alias = Cut(Sent.Alias, 50);
            Sent.Description = Cut(Sent.Description, 2000);
            Sent.RobloxId = Math.Max(0, Sent.RobloxId);

            return Sent;
        }

        internal static string Cut(string Text, int Length)
        {
            Text = HiveServer.CleanLines(Text ?? string.Empty, Length);

            return Text;
        }
    }

    /// <summary>
    /// Several PCs as one team. One is the main PC: its Account Control keeps the locks, the line, the shared values, channels,
    /// jobs, leaders and barriers for everybody. The others are members: what their accounts' scripts ask the team ("Hive."
    /// commands) goes to the main PC, and everything else (panels, statistics, saved settings, scripts, screenshots) stays on
    /// their own PC. The main PC can start and close the accounts a member shares; it cannot run anything there.
    ///
    /// Off until the user sets it up on both PCs. A PC joins with a code that works once and for ten minutes, and only when the
    /// user allows it at the main PC, where its name and a number that both PCs show are on screen. The code also names the
    /// main PC's certificate, so nobody in between can pass for it, and the number tells when the code itself was swapped. From then on the member has a random key of its own, of
    /// which the main PC keeps a fingerprint only.
    ///
    /// Team.dat is encrypted for this Windows account and is not part of a backup.
    /// </summary>
    internal static partial class TeamLink
    {
        public const int DefaultPort = 47863, MaxPcs = 8, MaxAccounts = 500;

        private const int PortsToTry = 20, KeyBytes = 32, SecretBytes = 10, PrintBytes = 16, CodeLength = 4 + 2 + PrintBytes + SecretBytes + 1;
        private const string Version = "1"; // of what the PCs say to each other

        private static readonly TimeSpan CodeTime = TimeSpan.FromMinutes(10), AskTime = TimeSpan.FromMinutes(2);
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Account Manager team of PCs");

        private static string FileName => Path.Combine(Program.DataFolder, "Team.dat");

        private sealed class Saved
        {
            public TeamRole Role;

            // The main PC
            public bool Anywhere; // through Tailscale's private network instead of the home network
            public int Port;
            public byte[] Certificate; // PKCS#12 with its key
            public List<TeamPc> Pcs = new List<TeamPc>();

            // A member
            public string MainName, MainAddress, MainHost;
            public int MainPort;
            public byte[] MainPrint, Key; // the main PC's certificate, and what lets this PC in there
        }

        private static readonly object Sync = new object(); // the saved settings, the roles and the pairing. HiveServer's locks may be taken inside it, never the other way round
        private static Saved Data;
        private static bool Open; // Account Control is running

        /// <summary>The role, a PC, its state or the pairing changed. Any thread.</summary>
        public static event Action Changed;

        private static void Tell()
        {
            HiveServer.Touch();

            try { Changed?.Invoke(); }
            catch (Exception x) { Program.Logger.Error($"Team: a listener failed: {x.Message}"); }
        }

        public static TeamRole Role { get { lock (Sync) return Loaded().Role; } }

        /// <summary>This PC's accounts work in the team of another PC. Read for every message, so without a lock.</summary>
        public static bool IsMember => Membership;
        private static volatile bool Membership;

        /// <summary>What a member says when something is asked here that only the main PC knows, or null on any other PC.</summary>
        public static string AskTheMain => IsMember ? $"This PC is part of the team of {MainName}: locks are kept there." : null;

        public static string MainName { get { lock (Sync) return Loaded().MainName ?? "the main PC"; } }

        /// <summary>Why it does not work right now, or null.</summary>
        public static string Problem { get; private set; }

        #region With Account Control

        /// <summary>Before Account Control restores its locks: the accounts of the other PCs are known from last time.</summary>
        internal static void Prepare()
        {
            lock (Sync)
            {
                Membership = Loaded().Role == TeamRole.Member;

                HiveServer.AccountsChanged -= AccountsChanged;
                HiveServer.AccountsChanged += AccountsChanged;

                MatchAll();
            }
        }

        /// <summary>Account Control started.</summary>
        internal static void Start()
        {
            lock (Sync)
            {
                Open = true;
                Problem = null;

                if (Loaded().Role == TeamRole.Main) OpenMain();
                else if (Data.Role == TeamRole.Member) OpenMember();
            }

            Tell();
        }

        /// <summary>Account Control stopped.</summary>
        internal static void Stop()
        {
            lock (Sync)
            {
                Open = false;
                Problem = null;

                CloseMain();
                CloseMember();
            }

            Tell();
        }

        /// <summary>The accounts on this PC changed: one that is on two PCs only counts on this one.</summary>
        internal static void AccountsChanged()
        {
            lock (Sync) if (Data?.Role == TeamRole.Main) MatchAll();

            Nudge();
        }

        #endregion

        #region Becoming part of a team, and leaving it

        /// <summary>Makes this the main PC, or changes how the others reach it.</summary>
        public static void BecomeMain(bool Anywhere)
        {
            lock (Sync)
            {
                if (Loaded().Role == TeamRole.Member || (Data.Role == TeamRole.Main && Data.Anywhere == Anywhere)) return;

                CloseMain();

                Data.Role = TeamRole.Main;
                Data.Anywhere = Anywhere;
                Problem = null; // of the team before, or of the way before
                Save();

                MatchAll();

                if (Open) OpenMain();
            }

            Tell();
        }

        /// <summary>This PC works on its own again. As the main PC it lets every other PC go, as a member it leaves.</summary>
        public static void Leave()
        {
            List<TeamPc> Others;
            List<ControlledAccount> Gone;

            lock (Sync)
            {
                if (Loaded().Role == TeamRole.None) return;

                Others = Data.Pcs;
                Gone = Others.SelectMany(Each => Each.Here.Values).ToList();
                foreach (TeamPc Each in Others) Each.Here.Clear(); // none of them gets in again before its PC is told
                Data.Pcs = new List<TeamPc>();

                foreach (TeamPc Each in Others) Each.IsOut = true;

                CloseMain();
                CloseMember(true);

                Data = new Saved { Certificate = Data.Certificate, Port = Data.Port }; // the same port again fits the firewall rule that is there
                Problem = null;
                Membership = false;
                Save();

                MatchAll();
            }

            HiveServer.Forget(Gone);

            foreach (TeamPc Each in Others) Each.Goodbye();

            HiveServer.ReconnectClients(); // scripts here ask this PC from now on

            Tell();
        }

        #endregion

        #region The code

        // Letters and digits that cannot be taken for each other
        private const string Digits = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        internal static string WriteCode(uint Address, int Port, ReadOnlySpan<byte> Print, ReadOnlySpan<byte> Secret)
        {
            byte[] All = new byte[CodeLength];

            for (int i = 0; i < 4; i++) All[i] = (byte)(Address >> (24 - 8 * i));

            All[4] = (byte)(Port >> 8);
            All[5] = (byte)Port;
            Print.Slice(0, PrintBytes).CopyTo(All.AsSpan(6));
            Secret.CopyTo(All.AsSpan(6 + PrintBytes));
            All[^1] = SHA256.HashData(All.AsSpan(0, CodeLength - 1))[0];

            StringBuilder Text = new StringBuilder();
            int Bits = 0, Held = 0, Count = 0;

            void Put(int Value)
            {
                if (Count > 0 && Count % 6 == 0) Text.Append('-');

                Text.Append(Digits[Value]);
                Count++;
            }

            foreach (byte Each in All)
            {
                Bits = (Bits << 8 | Each) & 0xFFFF;
                Held += 8;

                while (Held >= 5) { Held -= 5; Put(Bits >> Held & 31); }
            }

            if (Held > 0) Put(Bits << (5 - Held) & 31);

            CryptographicOperations.ZeroMemory(All);

            return Text.ToString();
        }

        /// <summary>False when it is not a whole code: something is missing or mistyped.</summary>
        internal static bool ReadCode(string Text, out uint Address, out int Port, out byte[] Print, out byte[] Secret)
        {
            Address = 0;
            Port = 0;
            Print = Secret = null;

            byte[] All = new byte[CodeLength];
            int Bits = 0, Held = 0, At = 0, Count = 0;

            foreach (char Each in (Text ?? string.Empty).ToUpperInvariant())
            {
                if (Each == '-' || char.IsWhiteSpace(Each)) continue;

                int Value = Digits.IndexOf(Each switch { 'O' => '0', 'I' or 'L' => '1', _ => Each });

                if (Value < 0 || ++Count > (CodeLength * 8 + 4) / 5) return false;

                Bits = (Bits << 5 | Value) & 0xFFFF;
                Held += 5;

                if (Held >= 8 && At < CodeLength) { Held -= 8; All[At++] = (byte)(Bits >> Held); }
            }

            if (Count != (CodeLength * 8 + 4) / 5 || All[^1] != SHA256.HashData(All.AsSpan(0, CodeLength - 1))[0]) return false;

            Address = (uint)(All[0] << 24 | All[1] << 16 | All[2] << 8 | All[3]);
            Port = All[4] << 8 | All[5];
            Print = All.AsSpan(6, PrintBytes).ToArray();
            Secret = All.AsSpan(6 + PrintBytes, SecretBytes).ToArray();

            return Port > 1024;
        }

        /// <summary>
        /// The number both PCs show, each from what it saw itself: the main PC's certificate, the key of the PC that joins, and
        /// something random from the main PC. Somebody in between, for whom the code was swapped on its way, has another
        /// certificate and key. As the key is settled (by its hash) before the random part is known, and shown only after it, they
        /// cannot try until both numbers are the same.
        /// </summary>
        private static string NumberOf(byte[] Print, byte[] Key, byte[] Salt)
        {
            byte[] Mixed = HMACSHA256.HashData(Key, Print.Concat(Salt).ToArray());

            return (1000 + System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(Mixed) % 9000).ToString();
        }

        #endregion

        #region The file

        private static Saved Loaded() // under Sync
        {
            if (Data != null) return Data;

            try
            {
                if (File.Exists(FileName))
                {
                    byte[] Plain = ProtectedData.Unprotect(File.ReadAllBytes(FileName), Entropy, DataProtectionScope.CurrentUser);

                    try { Data = JsonConvert.DeserializeObject<Saved>(Encoding.UTF8.GetString(Plain)); }
                    finally { CryptographicOperations.ZeroMemory(Plain); }
                }
            }
            catch (Exception x) when (x is CryptographicException || x is IOException || x is UnauthorizedAccessException || x is JsonException)
            {
                // Copied from another PC or Windows account, or damaged
                Program.Logger.Warn($"Team: its settings could not be read, so this PC is in no team: {x.Message}");
            }

            Data ??= new Saved();
            Data.Pcs = (Data.Pcs ?? new List<TeamPc>()).Where(Each => Each?.Id != null && Each.KeyHash?.Length == SHA256.HashSizeInBytes).Take(MaxPcs).ToList();

            foreach (TeamPc Each in Data.Pcs)
            {
                Each.Name ??= "PC";
                Each.Names ??= new List<string>();
                Each.Accounts = (Each.Accounts ?? new List<TeamAccount>()).Select(TeamAccount.Checked).Where(One => One != null).Take(MaxAccounts).ToList();
            }

            if (Data.Role == TeamRole.Member && (Data.Key?.Length != KeyBytes || Data.MainPrint?.Length != SHA256.HashSizeInBytes || !IPAddress.TryParse(Data.MainAddress ?? string.Empty, out _))) Data.Role = TeamRole.None;

            return Data;
        }

        private static void Save() // under Sync
        {
            const string What = "the team of PCs";

            byte[] Plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Data));

            try
            {
                string Part = FileName + ".tmp";

                File.WriteAllBytes(Part, ProtectedData.Protect(Plain, Entropy, DataProtectionScope.CurrentUser));
                File.Move(Part, FileName, true); // never half a file
                SaveProblems.Saved(What);
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is CryptographicException)
            {
                Program.Logger.Error($"Team: its settings could not be saved: {x.Message}");
                SaveProblems.Failed(What, x.Message, () => { lock (Sync) Save(); });
            }
            finally { CryptographicOperations.ZeroMemory(Plain); }
        }

        #endregion

        /// <summary>This PC's name as the other one shows it.</summary>
        private static string OwnName => CleanName(Environment.MachineName);

        private static string CleanName(string Sent)
        {
            string Clean = new string((Sent ?? string.Empty).Where(Each => char.IsLetterOrDigit(Each) || Each is '-' or '_' or ' ').Take(32).ToArray()).Trim();

            return Clean.Length == 0 ? "PC" : Clean;
        }

        internal static string SafeError(string Sent) => TeamAccount.Cut(Sent, 300);

        // What starts a script is never taken from the other PC, nor anything else that is not about the team. Each is followed by a space.
        private static readonly string[] TeamMessages = { "hive:reply ", "hive:message ", "hive:event ", "hive:shared ", "hive:ask ", "hive:channel ", "hive:job ", "hive:leader ", "hive:turnover " };

        /// <summary>
        /// Whether a message from the main PC may go to a client here. An answer only to a question that went to the team: those
        /// ids start with a T (see Hive.lua). Otherwise it could answer for this PC, and hand Hive:Load a script of its own.
        /// </summary>
        internal static bool MayTell(ReadOnlySpan<byte> Message)
        {
            foreach (string Each in TeamMessages)
            {
                Span<byte> Start = stackalloc byte[16];

                int Length = Encoding.ASCII.GetBytes(Each, Start);

                if (!Message.StartsWith(Start.Slice(0, Length))) continue;

                return Each != TeamMessages[0] || AnswersTeam(Message.Slice(Length));
            }

            return false;
        }

        private static bool AnswersTeam(ReadOnlySpan<byte> Json)
        {
            try
            {
                System.Text.Json.Utf8JsonReader Reader = new System.Text.Json.Utf8JsonReader(Json);
                int Ids = 0;

                while (Reader.Read())
                {
                    if (Reader.TokenType != System.Text.Json.JsonTokenType.PropertyName || Reader.CurrentDepth != 1 || !Reader.ValueTextEquals("Id"u8)) continue;

                    // Every one of them: a second would count for the script
                    if (!Reader.Read() || Reader.TokenType != System.Text.Json.JsonTokenType.String || !Reader.GetString().StartsWith('T')) return false;

                    Ids++;
                }

                return Ids > 0;
            }
            catch (Exception x) when (x is System.Text.Json.JsonException || x is InvalidOperationException) { return false; }
        }

        /// <summary>Answers a client's question here, without asking the team, with why not. Nothing when it did not ask for an answer.</summary>
        internal static void AnswerNo(HiveConnection To, string Id, string Why)
        {
            if (string.IsNullOrEmpty(Id)) return;

            To.Send("hive:reply " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["Id"] = Id.Length > HiveServer.MaxNameLength ? Id.Substring(0, HiveServer.MaxNameLength) : Id, ["Ok"] = false, ["Error"] = Why }));
        }
    }
}
