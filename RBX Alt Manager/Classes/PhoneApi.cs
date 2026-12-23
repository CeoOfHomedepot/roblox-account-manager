using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// What a phone may ask of the app, and nothing else:
    ///
    ///   GET  /             the remote page
    ///   GET  /app.webmanifest, /icon-192.png, /icon-512.png   for installing the page like an app
    ///   POST /api/pair     hand in the code from the QR code, get a key
    ///   GET  /api/s        the account names with who is in a game, the presets, the games to choose from, the running launch
    ///   POST /api/launch   start a preset, or chosen accounts into one of the listed games
    ///   POST /api/close    close one account's game, or every Roblox
    ///   POST /api/panic    the panic stop
    ///   POST /api/bye      unpair this phone
    ///   and Account Control: see PhoneRemote.cs
    ///
    /// Cookies, passwords, account editing, settings, the text of scripts and private server links are not in any answer and no
    /// request reaches them. Running scripts is only possible while the user has allowed that at the PC. Accounts, presets and games are named by ids made up for this run of the server, so a request can only
    /// name something the phone was shown. A phone can launch only into games the PC already knows.
    ///
    /// Answers are kept small: the lists and the live part each have a mark, a phone says which marks it holds and gets only
    /// what differs (nothing at all when nothing does, after being kept waiting up to 25 seconds for news), and larger
    /// answers are compressed. A page that is still open from before the app was updated is told to load itself again. Looking at the open games happens at most every 3 seconds, and only while a phone is asking.
    /// </summary>
    internal static partial class PhoneApi
    {
        private const int HoldMs = 25000, ScanEveryMs = 3000, ListsEveryMs = 5000, BuildEveryMs = 1000;
        private const int MostNames = 48, MostGames = 24, CompressFrom = 256;
        private const int MostAtOnce = 140; // accounts in one launch: what fits in a request's body (PhoneServer's BodyLimit, 14 bytes each). The page knows the same number.
        // A cookie the page can't read and the browser sends to this server only, never to another site
        private static ReadOnlySpan<byte> CookieRules => "; Path=/; Secure; HttpOnly; SameSite=Strict"u8;

        /// <summary>A Set-Cookie value that gives the phone a key, written as bytes so the key is never held as text; the server wipes it once sent.</summary>
        private static byte[] KeyCookie(string Name, ReadOnlySpan<byte> Key)
        {
            ReadOnlySpan<byte> Life = "; Max-Age=34560000"u8;
            byte[] Made = new byte[Name.Length + 1 + 43 + Life.Length + CookieRules.Length];
            int At = Encoding.ASCII.GetBytes(Name, Made);

            Made[At++] = (byte)'=';

            Base64Url.EncodeToUtf8(Key, Made.AsSpan(At), out _, out int Written);

            At += Written;

            Life.CopyTo(Made.AsSpan(At));
            CookieRules.CopyTo(Made.AsSpan(At + Life.Length));

            return Made;
        }

        /// <summary>A Set-Cookie value that makes the phone drop a key.</summary>
        private static byte[] NoCookie(string Name)
        {
            ReadOnlySpan<byte> Gone = "=; Max-Age=0"u8;
            byte[] Made = new byte[Name.Length + Gone.Length + CookieRules.Length];
            int At = Encoding.ASCII.GetBytes(Name, Made);

            Gone.CopyTo(Made.AsSpan(At));
            CookieRules.CopyTo(Made.AsSpan(At + Gone.Length));

            return Made;
        }

        private static readonly byte[] JsonType = "application/json"u8.ToArray(), PageType = "text/html; charset=utf-8"u8.ToArray();

        #region What the app does for it (replaced by the tests)

        /// <summary>Starts a launch and returns null, or says why not.</summary>
        internal static Func<List<Account>, long, string, string, string> StartLaunch = (Accounts, PlaceId, JobText, Name) =>
            AccountManager.Instance is AccountManager Manager ? Manager.LaunchFromPhone(Accounts, PlaceId, JobText, Name) : "The app is still starting.";

        internal static Action<Account> CloseOne = CloseGame;
        internal static Action CloseAll = () => AccountManager.Instance?.CloseAllRoblox();
        internal static Action Panic = () => AccountManager.Instance?.PanicStop();

        /// <summary>The launch ids of the accounts with a game open.</summary>
        internal static Func<HashSet<string>> OpenGames = ScanOpenGames;

        #endregion

        private static readonly object Sync = new object();
        private static byte[] Secret; // makes this run's ids; null while the server is off
        private static int Port;

        // The page, kept while the server runs
        private static byte[] Page, PageBr, PageHeaders, PageTag;
        private static ulong PageMark; // which page this app has; the page carries it and sends it along when it asks what is new
        private const string PageMarkSpot = "0000000000000000"; // where the page carries it

        // What phones are shown, kept while one is connected. All under Sync.
        private static ArrayBufferWriter<byte> ListsDraft, ChoicesDraft, LiveDraft;
        private static Utf8JsonWriter Json;
        private static Account[] Listed = Array.Empty<Account>();
        private static HashSet<string> OpenNow;
        private static RobloxClients.CommandLineCache CommandLines;
        private static byte[] Lists, Choices, News, NewsBr;
        private static byte[][] More, MoreBr; // answers that carry the accounts (1), the presets and games (2) or both (3), made when a phone needs one
        private static ulong ListsMark, ChoicesMark, LiveMark;
        private static long BuiltAt, ListsAt, ScannedAt;
        private static bool Stale;

        internal static void Begin(int OnPort)
        {
            lock (Sync)
            {
                Port = OnPort;
                Secret = RandomNumberGenerator.GetBytes(32);
            }
        }

        internal static void End()
        {
            lock (Sync)
            {
                Secret = null;
                Page = PageBr = PageHeaders = PageTag = null;

                Forget();
            }
        }

        /// <summary>No phone is connected any more.</summary>
        internal static void Rest() { lock (Sync) Forget(); }

        private static void Forget() // under Sync
        {
            ForgetRemote();
            Json?.Dispose();
            Json = null;
            ListsDraft = ChoicesDraft = LiveDraft = null;
            Listed = Array.Empty<Account>();
            OpenNow = null;
            CommandLines = null;
            Lists = Choices = News = NewsBr = null;
            More = MoreBr = null;
            ListsMark = ChoicesMark = LiveMark = 0;
            BuiltAt = ListsAt = ScannedAt = 0;
        }

        #region Requests

        internal static PhoneReply Handle(byte[] Buffer, in PhoneHead Head, int HeadEnd, int OnPort, uint From, uint Reached, byte[] TrustedHost, CancellationToken Stopping, out PhoneWait Wait)
        {
            Wait = default;

            // The address it arrived at, or exactly the name Tailscale gave this PC; no other name, whatever it points at
            ReadOnlySpan<byte> Asked = Head.Host.In(Buffer);

            if (!PhoneHead.IsOwnAddress(Asked, OnPort, Reached) && !(TrustedHost != null && Ascii.EqualsIgnoreCase(Asked, TrustedHost))) return PhoneReply.Empty(400, true);

            if (!Head.Post && FileReply(Head.Path.In(Buffer), out PhoneReply File)) return File;

            Span<byte> Key = stackalloc byte[PhoneControl.KeyBytes];

            try
            {
                ReadOnlySpan<byte> Given = Head.Key.In(Buffer);
                bool HasKey = Given.Length == 43 && Base64Url.DecodeFromUtf8(Given, Key, out _, out int Decoded) == OperationStatus.Done && Decoded == PhoneControl.KeyBytes;
                PairedPhone Phone = HasKey ? PhoneControl.Find(Key) : null;
                // A phone that handed in the code holds its new key apart from one it may have had before. Until it is allowed at the PC
                // that key opens nothing; once it is, it takes the place of the old one.
                ReadOnlySpan<byte> Fresh = Head.WaitingKey.In(Buffer);
                string Number = null;
                byte[] Moved = null;

                if (Fresh.Length == 43 && Base64Url.DecodeFromUtf8(Fresh, Key, out _, out Decoded) == OperationStatus.Done && Decoded == PhoneControl.KeyBytes)
                {
                    Number = PhoneControl.WaitingNumber(Key);

                    // Allowed in the instant between the two lookups: the entry found by the old key is the one that was just replaced
                    if (Number == null && Phone != null && !PhoneControl.StillPaired(Phone)) Phone = null;

                    if (Number == null && Phone == null && (Phone = PhoneControl.Find(Key)) != null)
                        Moved = KeyCookie(PhoneHead.CookieName, Key);
                }

                // The server this request came in on was stopped while the key was looked up (turned off, or its reach was changed):
                // nothing is done for an answer that can no longer be sent
                if (Stopping.IsCancellationRequested)
                {
                    if (Moved != null) CryptographicOperations.ZeroMemory(Moved);

                    return PhoneReply.Empty(404, true);
                }

                PhoneReply Reply;

                try { Reply = Route(Buffer, in Head, HeadEnd, Phone, Given.Length > 0, Number, From, out Wait); }
                catch
                {
                    if (Moved != null) CryptographicOperations.ZeroMemory(Moved); // never left behind with a key in it

                    throw;
                }

                bool NewlyHandedIn = Reply.Status == 200 && Reply.Cookie != null && Reply.Cookie.AsSpan().StartsWith("__Host-ramw="u8);

                if (Moved != null && Wait.Needed) Wait.Cookie = Moved; // the answer is made after the wait
                else if (Moved != null && Reply.Cookie == null) Reply.Cookie = Moved;
                else if (Moved != null && Reply.Cookie2 == null) Reply.Cookie2 = Moved; // it scanned a new code before its allowed key had moved: both are set, so the allowed one is not lost
                else if (Moved != null) CryptographicOperations.ZeroMemory(Moved); // not sent this time; the next request moves it
                else if (NewlyHandedIn && Phone == null && Given.Length > 0) Reply.Cookie2 = NoCookie(PhoneHead.CookieName); // an old key that opens nothing any more goes

                // Only a paired phone keeps its connection: anyone else has to connect again for each request, so the places can't be held by doing nothing
                if (Phone == null) Reply.Close = true;

                // A key that is not known counts against the address wherever it was sent, so the page's address can't be used to try keys for free
                if (Phone == null && Given.Length > 0 && Number == null && !NewlyHandedIn) Reply.Strike = true; // not a phone whose key ran out and that just handed in the right code

                return Reply;
            }
            finally { CryptographicOperations.ZeroMemory(Key); }
        }

        private static PhoneReply Route(byte[] Buffer, in PhoneHead Head, int HeadEnd, PairedPhone Phone, bool SentKey, string Number, uint From, out PhoneWait Wait)
        {
            Wait = default;

            ReadOnlySpan<byte> Path = Head.Path.In(Buffer), Host = Head.Host.In(Buffer);

            if (Path.SequenceEqual("/"u8)) return Head.Post ? PhoneReply.Empty(405) : PageReply(Head.Match.In(Buffer), Head.Brotli);

            if (!Path.StartsWith("/api/"u8)) return PhoneReply.Empty(404);

            // Only the page itself sends these: another site can neither add the mark nor come from this address
            if (!Head.Marked || Head.CrossSite) return PhoneReply.Empty(403, true);

            ReadOnlySpan<byte> Origin = Head.Origin.In(Buffer);

            if (Head.HasOrigin && (!Origin.StartsWith("https://"u8) || !Origin.Slice(8).SequenceEqual(Host))) return PhoneReply.Empty(403, true);
            if (Head.Post && (!Head.Json || !Head.HasOrigin)) return PhoneReply.Empty(403, true);

            {
                ReadOnlySpan<byte> Body = Buffer.AsSpan(HeadEnd, Head.ContentLength);

                if (Path.SequenceEqual("/api/pair"u8)) return Head.Post ? Pair(Body, Head.Agent.In(Buffer), Phone, From) : PhoneReply.Empty(405);

                // Its key opens nothing until it is allowed at the PC: it is only told the number to compare, and to ask again
                if (Number != null) return Message(202, "n", Number);

                if (Phone == null)
                {
                    PhoneReply Refused = Message(401, "e", "This phone is not paired. Scan the QR code in the app's settings.");

                    Refused.Strike = SentKey; // a key that is not known (a removed phone is told once, then holds none)
                    Refused.Close = true;

                    // Only a phone that sent a key is told to drop it: an answer to a request without one could arrive after a pairing's and take the new key away
                    if (SentKey) Refused.Cookie = NoCookie(PhoneHead.CookieName);

                    return Refused;
                }

                if (Path.SequenceEqual("/api/s"u8))
                {
                    if (Head.Post) return PhoneReply.Empty(405);

                    ReadMarks(Head.Query.In(Buffer), out Wait.Lists, out Wait.Choices, out Wait.Live, out ulong PageHeld, out Wait.Hold);

                    if (NewerPage(PageHeld) is string Newer) { Wait = default; return Message(200, "r", Newer); } // the app was updated while the page was open

                    Wait.Needed = true;
                    Wait.Brotli = Head.Brotli;
                    Wait.Phone = Phone;

                    return default;
                }

                if (Path.SequenceEqual("/api/n"u8)) return Head.Post ? PhoneReply.Empty(405) : RemoteNews(Head.Query.In(Buffer), Head.Brotli);

                if (!Head.Post) return PhoneReply.Empty(IsRemote(Path) || Path.SequenceEqual("/api/launch"u8) || Path.SequenceEqual("/api/close"u8) || Path.SequenceEqual("/api/panic"u8) || Path.SequenceEqual("/api/bye"u8) ? 405 : 404);

                if (Path.SequenceEqual("/api/bye"u8))
                {
                    PhoneControl.Forget(Phone);

                    PhoneReply Gone = Message(200, "m", "This phone is no longer paired.");

                    Gone.Cookie = NoCookie(PhoneHead.CookieName);

                    return Gone;
                }

                bool Launching = Path.SequenceEqual("/api/launch"u8), Closing = Path.SequenceEqual("/api/close"u8);

                if (!Launching && !Closing && !IsRemote(Path) && !Path.SequenceEqual("/api/panic"u8)) return PhoneReply.Empty(404);

                if (!PhoneControl.MayCommand(Phone)) return Message(429, "e", "Too many commands in a minute. Wait a moment.");

                PhoneReply Done;

                if (IsRemote(Path)) return RemoteCommand(Path, Body, Phone);

                if (Launching) Done = ReadCommand(Body, out Command Asked) ? Launch(Asked, Phone) : PhoneReply.Empty(400);
                else if (Closing) Done = ReadCommand(Body, out Command Asked) ? Close(Asked, Phone) : PhoneReply.Empty(400);
                else
                {
                    Program.Logger.Info($"Phone control: \"{Phone.Name}\" pressed the panic stop");

                    // Not on a pool thread, which the stop may have to wait for
                    new Thread(() =>
                    {
                        try { Panic(); }
                        catch (Exception x) { Program.Logger.Error($"The panic stop from a phone failed: {x}"); }
                    }) { IsBackground = true, Name = "Panic stop" }.Start();

                    Done = Message(200, "m", "Panic stop: every Roblox is being closed.");
                }

                lock (Sync) Stale = true; // phones that are waiting are told soon

                return Done;
            }
        }

        private static void ReadMarks(ReadOnlySpan<byte> Query, out ulong ListsHeld, out ulong ChoicesHeld, out ulong LiveHeld, out ulong PageHeld, out bool Hold)
        {
            ListsHeld = ChoicesHeld = LiveHeld = PageHeld = 0;
            Hold = false;

            while (Query.Length > 0)
            {
                int And = Query.IndexOf((byte)'&');
                ReadOnlySpan<byte> Each = And < 0 ? Query : Query.Slice(0, And);

                if (Each.Length > 2 && Each[1] == '=')
                {
                    ReadOnlySpan<byte> Value = Each.Slice(2);

                    if (Each[0] == 'w') Hold = Value.SequenceEqual("1"u8);
                    else if (Value.Length == 16 && Utf8Parser.TryParse(Value, out ulong Mark, out int Used, 'x') && Used == 16)
                    {
                        if (Each[0] == 'a') ListsHeld = Mark;
                        else if (Each[0] == 'c') ChoicesHeld = Mark;
                        else if (Each[0] == 'l') LiveHeld = Mark;
                        else if (Each[0] == 'p') PageHeld = Mark;
                    }
                }

                if (And < 0) break;

                Query = Query.Slice(And + 1);
            }
        }

        private static PhoneReply Pair(ReadOnlySpan<byte> Body, ReadOnlySpan<byte> Agent, PairedPhone Before, uint From)
        {
            const string Refusal = "That code is wrong or has run out. Show a new QR code in the app and scan it.";

            if (!ReadCommand(Body, out Command Asked) || Asked.Code == null) return PhoneReply.Empty(400);

            Span<byte> Code = stackalloc byte[PhoneControl.CodeBytes], Key = stackalloc byte[PhoneControl.KeyBytes];

            try
            {
                bool Whole = Asked.Code.Length == 22 && Base64Url.TryDecodeFromChars(Asked.Code, Code, out int Decoded) && Decoded == PhoneControl.CodeBytes;
                string Number = null, Address = $"{From >> 24}.{(From >> 16) & 255}.{(From >> 8) & 255}.{From & 255}";
                PhoneControl.PairResult Result = Whole ? PhoneControl.TryPair(Code, DeviceName(Agent), BrowserName(Agent), Address, Key, out Number, Before) : PhoneControl.PairResult.Wrong;

                if (Result == PhoneControl.PairResult.Full) return Message(403, "e", "Too many phones are paired. Remove one in the app's settings first.");

                if (Result != PhoneControl.PairResult.Paired)
                {
                    PhoneReply Refused = Message(403, "e", Refusal);

                    Refused.Strike = Refused.Close = Before == null; // a paired phone that opened an old link is neither counted nor cut off

                    return Refused;
                }

                PhoneReply Done = Message(200, "n", Number); // the phone shows this number until it is allowed at the PC, which shows it too

                Done.Cookie = KeyCookie(PhoneHead.WaitingCookieName, Key); // kept apart from a key the phone already has, until it is allowed; kept as long, since the phone may next be opened much later

                return Done;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(Code);
                CryptographicOperations.ZeroMemory(Key);
            }
        }

        // Checked in this order: most browsers also name the ones they are built on
        private static string BrowserName(ReadOnlySpan<byte> Agent) =>
            Agent.IndexOf("EdgiOS"u8) >= 0 || Agent.IndexOf("EdgA"u8) >= 0 || Agent.IndexOf("Edg/"u8) >= 0 ? "Edge" :
            Agent.IndexOf("SamsungBrowser"u8) >= 0 ? "Samsung Internet" :
            Agent.IndexOf("FxiOS"u8) >= 0 || Agent.IndexOf("Firefox"u8) >= 0 ? "Firefox" :
            Agent.IndexOf("OPR"u8) >= 0 || Agent.IndexOf("OPT/"u8) >= 0 ? "Opera" :
            Agent.IndexOf("CriOS"u8) >= 0 || Agent.IndexOf("Chrome"u8) >= 0 ? "Chrome" :
            Agent.IndexOf("Safari"u8) >= 0 ? "Safari" : "another browser";

        private static string DeviceName(ReadOnlySpan<byte> Agent) =>
            Agent.IndexOf("iPhone"u8) >= 0 ? "iPhone" : Agent.IndexOf("iPad"u8) >= 0 ? "iPad" : Agent.IndexOf("Android"u8) >= 0 ? "Android phone" :
            Agent.IndexOf("Windows"u8) >= 0 ? "Windows PC" : Agent.IndexOf("Macintosh"u8) >= 0 ? "Mac" : "Phone";

        private struct Command
        {
            public string Code;
            public ulong Preset, Game;
            public List<ulong> Accounts;
            public bool All;
        }

        // {"c":"code"}, {"p":"preset"}, {"g":"game","a":["account",...]}, {"a":"account"} or {"all":true}; anything else is refused
        private static bool ReadCommand(ReadOnlySpan<byte> Body, out Command Asked)
        {
            Asked = default;

            try
            {
                Utf8JsonReader Reader = new Utf8JsonReader(Body, new JsonReaderOptions { MaxDepth = 3 });

                if (!Reader.Read() || Reader.TokenType != JsonTokenType.StartObject) return false;

                while (Reader.Read() && Reader.TokenType == JsonTokenType.PropertyName)
                {
                    bool Code = Reader.ValueTextEquals("c"u8), Preset = Reader.ValueTextEquals("p"u8), Game = Reader.ValueTextEquals("g"u8), Accounts = Reader.ValueTextEquals("a"u8), All = Reader.ValueTextEquals("all"u8);

                    if (!Reader.Read()) return false;

                    if (Code && Reader.TokenType == JsonTokenType.String && Asked.Code == null)
                    {
                        if (Reader.HasValueSequence || Reader.ValueSpan.Length > 64) return false;

                        Asked.Code = Reader.GetString();
                    }
                    else if (Preset && Asked.Preset == 0 && ReadId(ref Reader, out Asked.Preset)) { }
                    else if (Game && Asked.Game == 0 && ReadId(ref Reader, out Asked.Game)) { }
                    else if (All && Reader.TokenType == JsonTokenType.True) Asked.All = true;
                    else if (Accounts && Asked.Accounts == null)
                    {
                        Asked.Accounts = new List<ulong>();

                        if (ReadId(ref Reader, out ulong One)) Asked.Accounts.Add(One);
                        else if (Reader.TokenType == JsonTokenType.StartArray)
                        {
                            while (Reader.Read() && Reader.TokenType != JsonTokenType.EndArray)
                            {
                                if (!ReadId(ref Reader, out One) || Asked.Accounts.Count >= MostAtOnce) return false;

                                if (!Asked.Accounts.Contains(One)) Asked.Accounts.Add(One);
                            }

                            if (Reader.TokenType != JsonTokenType.EndArray) return false;
                        }
                        else return false;
                    }
                    else return false;
                }

                return Reader.TokenType == JsonTokenType.EndObject && !Reader.Read();
            }
            catch (JsonException) { return false; }
        }

        private static bool ReadId(ref Utf8JsonReader Reader, out ulong Id)
        {
            Id = 0;

            if (Reader.TokenType != JsonTokenType.String || Reader.HasValueSequence || Reader.ValueIsEscaped || Reader.ValueSpan.Length != 11) return false;

            Span<byte> Bytes = stackalloc byte[8];

            if (Base64Url.DecodeFromUtf8(Reader.ValueSpan, Bytes, out _, out int Written) != OperationStatus.Done || Written != 8) return false;

            Id = BinaryPrimitives.ReadUInt64BigEndian(Bytes);

            return Id != 0;
        }

        #endregion

        #region Commands

        private static PhoneReply Launch(Command Asked, PairedPhone Phone)
        {
            List<Account> Accounts;
            long PlaceId;
            string JobText = string.Empty, Where;

            if (Asked.Preset != 0 && Asked.Game == 0 && Asked.Accounts == null && !Asked.All)
            {
                List<LaunchPreset> Presets = LaunchPresets.Snapshot();
                LaunchPreset Wanted = null;

                for (int Index = 0; Index < Presets.Count && Wanted == null; Index++)
                    if (PresetId(Presets[Index], Index) == Asked.Preset) Wanted = Presets[Index];

                if (Wanted == null) return Message(409, "e", "That preset has changed. Pull down to refresh.");

                Accounts = LaunchPresets.AccountsOf(Wanted, out _);
                PlaceId = Wanted.PlaceId;
                JobText = Wanted.JobId; // the preset's own server; the phone never sees it
                Where = string.IsNullOrEmpty(Wanted.PlaceName) ? null : Wanted.PlaceName;

                if (Accounts.Count == 0) return Message(409, "e", "None of that preset's accounts are in the app any more.");
            }
            else if (Asked.Game != 0 && Asked.Accounts?.Count > 0 && Asked.Preset == 0 && !Asked.All)
            {
                (long PlaceId, string Name) Chosen = Games().FirstOrDefault(Each => GameId(Each.PlaceId) == Asked.Game);

                if (Chosen.PlaceId <= 0) return Message(409, "e", "That game is no longer in the list. Pull down to refresh.");

                Account[] All = AccountManager.AccountsSnapshot();

                Accounts = new List<Account>();

                foreach (Account Each in All)
                    if (Each != null && Asked.Accounts.Contains(AccountId(Each)) && !Accounts.Contains(Each)) Accounts.Add(Each);

                if (Accounts.Count != Asked.Accounts.Count) return Message(409, "e", "The account list has changed. Pull down to refresh.");

                PlaceId = Chosen.PlaceId;
                Where = Chosen.Name;
            }
            else return PhoneReply.Empty(400);

            string Problem = StartLaunch(Accounts, PlaceId, JobText, Where);

            if (Problem != null) return Message(409, "e", Problem);

            Program.Logger.Info($"Phone control: \"{Phone.Name}\" launched {Accounts.Count} account(s) into place {PlaceId}");

            return Message(200, "m", Accounts.Count == 1 ? "Launching 1 account" : $"Launching {Accounts.Count} accounts");
        }

        private static PhoneReply Close(Command Asked, PairedPhone Phone)
        {
            if (Asked.All && Asked.Accounts == null && Asked.Preset == 0 && Asked.Game == 0)
            {
                Program.Logger.Info($"Phone control: \"{Phone.Name}\" closed every Roblox");

                Work(CloseAll);

                return Message(200, "m", "Closing every Roblox");
            }

            if (Asked.All || Asked.Accounts?.Count != 1 || Asked.Preset != 0 || Asked.Game != 0) return PhoneReply.Empty(400);

            Account Wanted = AccountManager.AccountsSnapshot().FirstOrDefault(Each => Each != null && AccountId(Each) == Asked.Accounts[0]);

            if (Wanted == null) return Message(409, "e", "The account list has changed. Pull down to refresh.");

            Program.Logger.Info($"Phone control: \"{Phone.Name}\" closed {Wanted.Username}'s game");

            Work(() => CloseOne(Wanted));

            return Message(200, "m", "Closing " + AccountManager.DisplayName(Wanted));
        }

        private static void Work(Action What) => Task.Run(() =>
        {
            try { What(); }
            catch (Exception x) { Program.Logger.Error($"A command from a phone failed: {x}"); }
            finally { lock (Sync) Stale = true; }
        });

        /// <summary>Closes the account's game the way a schedule does: asked first, so Roblox leaves its server properly.</summary>
        private static void CloseGame(Account Owner)
        {
            string Tracker = Owner.BrowserTrackerID;

            Owner.StartedOrClosedAt = DateTime.UtcNow; // also when it crashed and is about to rejoin

            if (string.IsNullOrEmpty(Tracker)) return;

            List<Process> Found = new List<Process>();

            foreach (Process Each in RobloxClients.Shared())
                if (RobloxBackground.TrackerOf(Each.Id, RobloxClients.CommandLineOf(Each)) == Tracker) Found.Add(Each);
                else Each.Dispose();

            try
            {
                if (Found.Count == 0) return;

                Owner.ClosedBySchedule = true; // closed on purpose: Account Control's auto relaunch leaves it closed

                foreach (Process Game in Found)
                    try { RobloxClients.AskToClose(Game); } catch (InvalidOperationException) { }

                Thread.Sleep(1000);

                foreach (Process Game in Found)
                    try { if (!Game.HasExited) RobloxBackground.CloseClient(Game); }
                    catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
            }
            finally { foreach (Process Game in Found) Game.Dispose(); }
        }

        #endregion

        #region What phones are shown

        /// <summary>
        /// The answer for a phone that asked what is new, at once when there is something, otherwise after up to 25 seconds.
        /// Gone ends when the phone hangs up (or sends something out of turn): the wait then ends with it, and nothing is sent.
        /// </summary>
        internal static async Task<PhoneReply> WaitForNews(PhoneWait Wait, Task Gone, CancellationToken Cancel)
        {
            long Until = Environment.TickCount64 + HoldMs;

            while (true)
            {
                if (!PhoneControl.StillPaired(Wait.Phone)) // removed while it waited
                {
                    // Not told to drop its key here: a phone that was just paired again holds a new one by now, which this late answer would take away
                    PhoneReply Refused = Message(401, "e", "This phone is not paired. Scan the QR code in the app's settings.");

                    Refused.Close = true;

                    return Refused;
                }

                if (Answer(Wait, out PhoneReply Reply)) return Reply;

                if (!Wait.Hold || Environment.TickCount64 >= Until) return PhoneReply.Empty(204);

                await Task.WhenAny(Task.Delay(BuildEveryMs, Cancel), Gone);

                if (Gone.IsCompleted) return PhoneReply.Empty(204, true);

                Cancel.ThrowIfCancellationRequested();
            }
        }

        // The answer for a phone that holds these marks; false when it holds everything already
        private static bool Answer(PhoneWait Wait, out PhoneReply Reply)
        {
            Reply = default;

            lock (Sync)
            {
                if (Secret == null) { Reply = PhoneReply.Empty(404, true); return true; }

                long Now = Environment.TickCount64;

                if (News == null || Stale || Now - BuiltAt >= BuildEveryMs) Build(Now);

                int Parts = (Wait.Lists != ListsMark ? 1 : 0) | (Wait.Choices != ChoicesMark ? 2 : 0);

                if (Parts == 0 && Wait.Live == LiveMark) return false;

                byte[] Plain = News, Small = NewsBr;

                if (Parts != 0)
                {
                    More ??= new byte[3][];
                    MoreBr ??= new byte[3][];

                    if (More[Parts - 1] == null)
                    {
                        More[Parts - 1] = Compose(Parts);
                        MoreBr[Parts - 1] = Compress(More[Parts - 1]);
                    }

                    Plain = More[Parts - 1];
                    Small = MoreBr[Parts - 1];
                }

                bool Brotli = Wait.Brotli && Small != null;

                Reply = new PhoneReply { Status = 200, Type = JsonType, Body = Brotli ? Small : Plain, Brotli = Brotli };

                return true;
            }
        }

        private static void Build(long Now) // under Sync
        {
            ListsDraft ??= new ArrayBufferWriter<byte>(1024);
            ChoicesDraft ??= new ArrayBufferWriter<byte>(512);
            LiveDraft ??= new ArrayBufferWriter<byte>(256);
            Json ??= new Utf8JsonWriter(ListsDraft);

            bool Asked = Stale;

            Stale = false;
            BuiltAt = Now;
            More = MoreBr = null; // made again when a phone needs one; let go first, so a build that fails halfway leaves nothing old behind

            ulong ListsBefore = ListsMark, ChoicesBefore = ChoicesMark, LiveBefore = LiveMark;

            if (Lists == null || Asked || Now - ListsAt >= ListsEveryMs)
            {
                ListsAt = Now;
                Listed = AccountManager.AccountsSnapshot();

                ListsDraft.ResetWrittenCount();
                Json.Reset(ListsDraft);

                WriteLists(Json, Listed);

                Json.Flush();

                ListsMark = MarkOf(ListsDraft.WrittenSpan);

                if (Lists == null || ListsMark != ListsBefore) Lists = ListsDraft.WrittenSpan.ToArray();

                // The presets and games have a mark of their own: they change with every launch, the accounts hardly ever
                ChoicesDraft.ResetWrittenCount();
                Json.Reset(ChoicesDraft);

                WriteChoices(Json);

                Json.Flush();

                ChoicesMark = MarkOf(ChoicesDraft.WrittenSpan);

                if (Choices == null || ChoicesMark != ChoicesBefore) Choices = ChoicesDraft.WrittenSpan.ToArray();
            }

            if (OpenNow == null || Asked || Now - ScannedAt >= ScanEveryMs)
            {
                ScannedAt = Now;

                try { OpenNow = OpenGames(); }
                catch (Exception x)
                {
                    Program.Logger.Error($"Phone control: looking at the open games failed: {x.Message}");

                    OpenNow ??= new HashSet<string>();
                }
            }

            LiveDraft.ResetWrittenCount();
            Json.Reset(LiveDraft);

            WriteLive(Json, Listed, OpenNow);

            Json.Flush();

            LiveMark = MarkOf(LiveDraft.WrittenSpan);

            if (News != null && ListsMark == ListsBefore && ChoicesMark == ChoicesBefore && LiveMark == LiveBefore) return;

            News = Compose(0);
            NewsBr = Compress(News);
        }

        private static ulong MarkOf(ReadOnlySpan<byte> Text)
        {
            Span<byte> Hash = stackalloc byte[SHA256.HashSizeInBytes];

            SHA256.HashData(Text, Hash);

            ulong Mark = BinaryPrimitives.ReadUInt64BigEndian(Hash);

            return Mark == 0 ? 1 : Mark; // 0 is a phone that holds nothing
        }

        // {"a":"<accounts mark>","c":"<choices mark>","l":"<live mark>","f":<accounts>,"k":<presets and games>,"v":<live>}; "f" and "k" only for a phone that does not hold them
        private static byte[] Compose(int Parts) // under Sync
        {
            ReadOnlySpan<byte> Live = LiveDraft.WrittenSpan;
            byte[] Whole = new byte[69 + ((Parts & 1) != 0 ? 5 + Lists.Length : 0) + ((Parts & 2) != 0 ? 5 + Choices.Length : 0) + 5 + Live.Length + 1];
            int At = 0;

            void Put(ReadOnlySpan<byte> Text, byte[] Into) { Text.CopyTo(Into.AsSpan(At)); At += Text.Length; }
            void PutMark(ulong Mark, byte[] Into) { Utf8Formatter.TryFormat(Mark, Into.AsSpan(At), out _, new StandardFormat('x', 16)); At += 16; }

            Put("{\"a\":\""u8, Whole);
            PutMark(ListsMark, Whole);
            Put("\",\"c\":\""u8, Whole);
            PutMark(ChoicesMark, Whole);
            Put("\",\"l\":\""u8, Whole);
            PutMark(LiveMark, Whole);
            Put("\""u8, Whole);

            if ((Parts & 1) != 0)
            {
                Put(",\"f\":"u8, Whole);
                Put(Lists, Whole);
            }

            if ((Parts & 2) != 0)
            {
                Put(",\"k\":"u8, Whole);
                Put(Choices, Whole);
            }

            Put(",\"v\":"u8, Whole);
            Put(Live, Whole);
            Put("}"u8, Whole);

            return Whole;
        }

        /// <summary>The text compressed, or null when it is short or would not get smaller.</summary>
        private static byte[] Compress(byte[] Text)
        {
            if (Text.Length < CompressFrom) return null;

            byte[] Buffer = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(Text.Length));

            try
            {
                return BrotliEncoder.TryCompress(Text, Buffer, out int Written, 5, 18) && Written < Text.Length ? Buffer.AsSpan(0, Written).ToArray() : null;
            }
            finally { ArrayPool<byte>.Shared.Return(Buffer); }
        }

        // {"i":[account ids],"n":[account names]}
        private static void WriteLists(Utf8JsonWriter Json, Account[] Accounts)
        {
            Json.WriteStartObject();

            Json.WriteStartArray("i"u8);
            foreach (Account Each in Accounts) WriteId(Json, AccountId(Each));
            Json.WriteEndArray();

            Json.WriteStartArray("n"u8);
            foreach (Account Each in Accounts) Json.WriteStringValue(Short(AccountManager.DisplayName(Each)));
            Json.WriteEndArray();
            Json.WriteEndObject();
        }

        // {"p":[[id,name,game,accounts,server note]],"g":[[id,name]]}
        private static void WriteChoices(Utf8JsonWriter Json)
        {
            Json.WriteStartObject();
            Json.WriteStartArray("p"u8);

            List<LaunchPreset> Presets = LaunchPresets.Snapshot();

            for (int Index = 0; Index < Presets.Count; Index++)
            {
                LaunchPreset Each = Presets[Index];

                Json.WriteStartArray();
                WriteId(Json, PresetId(Each, Index));
                Json.WriteStringValue(Short(string.IsNullOrWhiteSpace(Each.Name) ? "Preset" : Each.Name));
                Json.WriteStringValue(Short(string.IsNullOrWhiteSpace(Each.PlaceName) ? "Place " + Each.PlaceId : Each.PlaceName));
                Json.WriteNumberValue(Each.Accounts.Count);
                Json.WriteStringValue(LaunchPresets.ServerNote(Each.JobId));
                Json.WriteEndArray();
            }

            Json.WriteEndArray();

            Json.WriteStartArray("g"u8);

            foreach ((long PlaceId, string Name) in Games())
            {
                Json.WriteStartArray();
                WriteId(Json, GameId(PlaceId));
                Json.WriteStringValue(Short(Name));
                Json.WriteEndArray();
            }

            Json.WriteEndArray();
            Json.WriteEndObject();
        }

        // {"o":[which of the listed accounts are in a game],"h":panic stop on,"p":[running,title,status,done,of,problems]}
        private static void WriteLive(Utf8JsonWriter Json, Account[] Accounts, HashSet<string> Open)
        {
            Json.WriteStartObject();
            Json.WriteStartArray("o"u8);

            if (Open.Count > 0)
                for (int Index = 0; Index < Accounts.Length; Index++)
                    if (Accounts[Index]?.BrowserTrackerID is string Tracker && Tracker.Length > 0 && Open.Contains(Tracker)) Json.WriteNumberValue(Index);

            Json.WriteEndArray();
            Json.WriteBoolean("h"u8, AccountManager.Halted);

            LaunchProgress Progress = AccountManager.Progress;

            if (Progress.Visible)
            {
                Json.WriteStartArray("p"u8);
                Json.WriteBooleanValue(Progress.Active);
                Json.WriteStringValue(Short(Progress.PhoneTitle, 120));
                Json.WriteStringValue(Short(Progress.Status, 160));
                Json.WriteNumberValue((int)Math.Floor(Progress.Value));
                Json.WriteNumberValue(Progress.Total);
                Json.WriteStringValue(Short(Progress.PhoneProblems, 600)); // which accounts were not started; why is only on the PC, where the reasons can hold more
                Json.WriteEndArray();
            }

            Json.WriteEndObject();
        }

        private static string Short(string Text, int Most = MostNames)
        {
            if (string.IsNullOrEmpty(Text)) return string.Empty;
            if (Text.Length <= Most) return Text;

            int Kept = Most - 1;

            if (char.IsHighSurrogate(Text[Kept - 1])) Kept--; // not between the two halves of an emoji

            return Text.Substring(0, Kept) + "…";
        }

        /// <summary>The games a phone may launch chosen accounts into: the recent ones and the presets'.</summary>
        private static List<(long PlaceId, string Name)> Games()
        {
            List<(long, string)> Found = new List<(long, string)>();
            HashSet<long> Seen = new HashSet<long>();

            foreach (Game Each in AccountManager.RecentGamesNewestFirst())
                if (Found.Count < MostGames && Seen.Add(Each.Details.placeId)) Found.Add((Each.Details.placeId, AccountManager.RecentGameLabel(Each)));

            foreach (LaunchPreset Each in LaunchPresets.Snapshot())
                if (Found.Count < MostGames && Seen.Add(Each.PlaceId)) Found.Add((Each.PlaceId, string.IsNullOrWhiteSpace(Each.PlaceName) ? "Place " + Each.PlaceId : Each.PlaceName));

            return Found;
        }

        private static HashSet<string> ScanOpenGames() // under Sync
        {
            HashSet<string> Open = new HashSet<string>();
            HashSet<int> Ids = new HashSet<int>();

            CommandLines ??= new RobloxClients.CommandLineCache(TimeSpan.FromSeconds(30));

            foreach (Process Each in RobloxClients.OpenShared()) // each is disposed once the loop ends
            {
                int Pid = Each.Id;

                Ids.Add(Pid);

                string CommandLine;

                try { CommandLine = CommandLines.Get(Each); }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is NotSupportedException) { continue; } // closed, or not ours to read

                if (RobloxBackground.IsGameClient(Pid, CommandLine) && RobloxBackground.TrackerOf(Pid, CommandLine) is string Tracker) Open.Add(Tracker);
            }

            CommandLines.KeepOnly(Ids);

            return Open;
        }

        #endregion

        #region Ids

        // 8 bytes of a keyed hash: the same thing gets the same id for as long as the server runs, and an id says nothing about what it names
        private static ulong Id(ReadOnlySpan<byte> What)
        {
            byte[] Key = Secret;

            if (Key == null) return 0;

            Span<byte> Hash = stackalloc byte[HMACSHA256.HashSizeInBytes];

            HMACSHA256.HashData(Key, What, Hash);

            ulong Made = BinaryPrimitives.ReadUInt64BigEndian(Hash);

            return Made == 0 ? 1 : Made;
        }

        private static ulong NumberId(byte Kind, long Number)
        {
            Span<byte> What = stackalloc byte[9];

            What[0] = Kind;
            BinaryPrimitives.WriteInt64BigEndian(What.Slice(1), Number);

            return Id(What);
        }

        private static ulong AccountId(Account Of) => Of == null ? 0 : NumberId((byte)'a', Of.UserID);

        private static ulong GameId(long PlaceId) => NumberId((byte)'g', PlaceId);

        // Its place in the list too: two presets may be alike. A preset that was changed or moved gets a new id, so an old tap can't start something else.
        private static ulong PresetId(LaunchPreset Of, int Index) => Id(Encoding.UTF8.GetBytes($"p{Index}\n{Of.PlaceId}\n{Of.Accounts.Count}\n{Of.Name}\n{Of.JobId}"));

        private static void WriteId(Utf8JsonWriter Json, ulong Id)
        {
            Span<byte> Bytes = stackalloc byte[8], Text = stackalloc byte[11];

            BinaryPrimitives.WriteUInt64BigEndian(Bytes, Id);
            Base64Url.EncodeToUtf8(Bytes, Text, out _, out _);

            Json.WriteStringValue(Text);
        }

        #endregion

        #region The page and short answers

        private static PhoneReply Message(int Status, string Key, string Text)
        {
            ArrayBufferWriter<byte> Into = new ArrayBufferWriter<byte>(64 + Text.Length * 2);

            using (Utf8JsonWriter Writer = new Utf8JsonWriter(Into))
            {
                Writer.WriteStartObject();
                Writer.WriteString(Key, Text);
                Writer.WriteEndObject();
            }

            return new PhoneReply { Status = Status, Type = JsonType, Body = Into.WrittenMemory };
        }

        private static PhoneReply PageReply(ReadOnlySpan<byte> Held, bool Brotli)
        {
            lock (Sync)
            {
                if (Secret == null) return PhoneReply.Empty(404, true);

                if (Page == null) LoadPage();

                if (Held.SequenceEqual(PageTag)) return new PhoneReply { Status = 304, Extra = PageHeaders };

                bool Small = Brotli && PageBr != null;

                return new PhoneReply { Status = 200, Type = PageType, Body = Small ? PageBr : Page, Brotli = Small, Extra = PageHeaders };
            }
        }

        // The mark of the page this app has when the phone shows another one, otherwise null. 0 is a phone that doesn't say.
        private static string NewerPage(ulong Held)
        {
            if (Held == 0) return null;

            lock (Sync)
            {
                if (Secret == null) return null;

                if (Page == null) LoadPage();

                return Held == PageMark ? null : PageMark.ToString("x16");
            }
        }

        /// <summary>
        /// Reads the page out of the app and works out its rules: the browser may run the one script and use the one style
        /// sheet that are in it (named by their fingerprints), talk to this server, and nothing else. No other site can put
        /// it in a frame, and it tells no site where a link came from.
        /// </summary>
        private static void LoadPage() // under Sync
        {
            using (Stream Source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Phone.html"))
            {
                byte[] Raw = new byte[Source.Length];
                int Kept = 0;

                Source.ReadExactly(Raw);

                // Browsers read "\r\n" as "\n" before they take the fingerprints below, so the page is sent that way
                foreach (byte Each in Raw) if (Each != (byte)'\r') Raw[Kept++] = Each;

                Page = Raw.AsSpan(0, Kept).ToArray();
            }

            PageMark = MarkOf(Page); // taken before it is written into the page

            string Mark = PageMark.ToString("x16");

            Encoding.ASCII.GetBytes(Mark, Page.AsSpan(Page.AsSpan().IndexOf(Encoding.ASCII.GetBytes(PageMarkSpot))));

            PageBr = Compress(Page);

            string Tag = "\"" + Mark + "\"";

            PageTag = Encoding.ASCII.GetBytes(Tag);
            PageHeaders = Encoding.ASCII.GetBytes(
                "Cache-Control: no-cache\r\n" +
                $"ETag: {Tag}\r\n" +
                $"Content-Security-Policy: default-src 'none'; script-src 'sha256-{Fingerprint("<script>", "</script>")}'; style-src 'sha256-{Fingerprint("<style>", "</style>")}'; connect-src 'self'; manifest-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "X-Frame-Options: DENY\r\n" +
                "Cross-Origin-Opener-Policy: same-origin\r\n" +
                "Cross-Origin-Resource-Policy: same-origin\r\n");
        }

        /// <summary>
        /// What a phone needs to install the page like an app: its description and icons. The same for everyone, so no key is
        /// looked at; read out of the app each time, as a phone asks for them about once.
        /// </summary>
        private static bool FileReply(ReadOnlySpan<byte> Path, out PhoneReply Reply)
        {
            string Name = Path.SequenceEqual("/app.webmanifest"u8) ? "Phone.webmanifest" : Path.SequenceEqual("/icon-192.png"u8) ? "Phone-192.png" : Path.SequenceEqual("/icon-512.png"u8) ? "Phone-512.png" : null;

            Reply = default;

            if (Name == null) return false;

            using Stream Source = Assembly.GetExecutingAssembly().GetManifestResourceStream(Name);

            byte[] Body = new byte[Source.Length];

            Source.ReadExactly(Body);

            Reply = new PhoneReply { Status = 200, Body = Body, Type = Name.EndsWith(".png", StringComparison.Ordinal) ? PngType : ManifestType, Extra = FileHeaders, Close = true };

            return true;
        }

        private static readonly byte[] PngType = "image/png"u8.ToArray(), ManifestType = "application/manifest+json"u8.ToArray(),
            FileHeaders = "Cache-Control: max-age=86400\r\nCross-Origin-Resource-Policy: same-origin\r\n"u8.ToArray();

        private static string Fingerprint(string Opens, string Closes)
        {
            ReadOnlySpan<byte> All = Page;
            int From = All.IndexOf(Encoding.ASCII.GetBytes(Opens)) + Opens.Length, To = All.IndexOf(Encoding.ASCII.GetBytes(Closes));

            return Convert.ToBase64String(SHA256.HashData(All.Slice(From, To - From)));
        }

        #endregion
    }
}
