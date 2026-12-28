using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.UI;
using Sodium;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Backups of the accounts, settings, themes and scripts in one file that only opens with its password, on any PC
    /// (AccountData.json itself only opens for the Windows user who saved it).
    ///
    /// File: "FAMBACKUP1" | 16-byte salt | 12-byte nonce | 16-byte tag | a zip, sealed with AES-256-GCM. The key is
    /// Argon2id(password, salt). Everything before the tag is authenticated too, so a changed file does not open.
    ///
    /// Restoring adds accounts at once. Settings and other files wait, encrypted for this Windows user, until the next
    /// start: the running app would write its own over them when it closes.
    /// </summary>
    internal static class Backups
    {
        public const string Extension = ".fambackup", SettingsSection = "Backup";
        public const int MinPassword = 8;

        private const string EveryKey = "Every", FolderKey = "Folder", KeyKey = "Key", LastKey = "Last";
        private const int SaltLength = 16, NonceLength = 12, TagLength = 16, KeyLength = 32;
        private const int ArgonPasses = 4, ArgonMemory = 64 * 1024 * 1024; // part of the format: another cost needs another header
        private const long MaxFile = 96L * 1024 * 1024, MaxContents = 128L * 1024 * 1024, MaxExtras = 48L * 1024 * 1024;
        private const int KeepAutomatic = 7, MaxEntries = 2000;

        private static readonly byte[] Header = Encoding.ASCII.GetBytes("FAMBACKUP1");
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Flam's Account Manager backup");
        private static int Overhead => Header.Length + SaltLength + NonceLength + TagLength;

        private const string AccountsEntry = "Accounts.json", SettingsFile = "RAMSettings.ini", PerformanceFile = "PerformanceSettings.json", PlaytimeFile = "Playtime.json";
        private const string PlainWebhookKey = "WebhookAddress"; // only inside a backup: the saved one opens for this Windows user alone

        private static readonly string[] SingleFiles = { "RecentGames.json", "FavoriteGames.json", "LaunchPresets.json", PerformanceFile, "Widgets.json", "AccountControlData.json", "ScriptSettings.json", "StatRules.json", PlaytimeFile };
        private static readonly (string Folder, string[] Types)[] Folders =
        {
            ("Themes", new[] { ".json" }),
            ("Themes/Images", new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico" }),
            ("Scripts", new[] { ".lua" }),
            ("Roblox Scripts", new[] { ".lua" }),
        };

        private static string Here(string Name) => Path.Combine(Program.DataFolder, Name);
        private static string PendingFile => Here("Restore.pending");

        #region Making one

        /// <summary>A password's key with the salt it was made with.</summary>
        private static (byte[] Salt, byte[] Key) NewKey(string Password)
        {
            byte[] Salt = RandomNumberGenerator.GetBytes(SaltLength);

            return (Salt, KeyFor(Password, Salt));
        }

        internal static byte[] KeyFor(string Password, byte[] Salt)
        {
            try { Password = Password.Normalize(NormalizationForm.FormC); } // the same letters typed on another keyboard can be other bytes
            catch (ArgumentException) { } // half a character, which has no other form

            byte[] Text = Encoding.UTF8.GetBytes(Password);

            try { return PasswordHash.ArgonHashBinary(Text, Salt, ArgonPasses, ArgonMemory, KeyLength, PasswordHash.ArgonAlgorithm.Argon_2ID13); }
            finally { CryptographicOperations.ZeroMemory(Text); }
        }

        /// <summary>Saves a backup. Returns how many accounts are in it and how many other files were too large to add. Any thread but the interface's.</summary>
        public static (int Accounts, int LeftOut) Create(string Target, string Password)
        {
            if (AccountManager.SavingIsBlocked) throw new InvalidOperationException("Your accounts could not be read when the app started, so the backup would be without them.");

            (byte[] Salt, byte[] Key) = NewKey(Password);

            try { return Write(Target, Salt, Key); }
            finally { CryptographicOperations.ZeroMemory(Key); }
        }

        private static (int Accounts, int LeftOut) Write(string Target, byte[] Salt, byte[] Key)
        {
            using MemoryStream Buffer = new MemoryStream();

            try
            {
                Buffer.Write(Header);
                Buffer.Write(Salt);
                Buffer.Write(RandomNumberGenerator.GetBytes(NonceLength));
                Buffer.Write(new byte[TagLength]);

                (int Accounts, int LeftOut) Added = Pack(Buffer);

                if (Buffer.Length > MaxFile) throw new IOException("There is too much to fit in one backup.");

                Span<byte> All = Buffer.GetBuffer().AsSpan(0, (int)Buffer.Length), Contents = All.Slice(Overhead);

                using (AesGcm Seal = new AesGcm(Key, TagLength))
                    Seal.Encrypt(All.Slice(Header.Length + SaltLength, NonceLength), Contents, Contents, All.Slice(Overhead - TagLength, TagLength), All.Slice(0, Overhead - TagLength));

                string Part = Target + ".part"; // swapped in when complete, so a full disk never ruins the backup that was there

                try
                {
                    using (FileStream File = new FileStream(Part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough)) File.Write(All);

                    File.Move(Part, Target, true);
                }
                catch { try { File.Delete(Part); } catch { } throw; }

                return Added;
            }
            finally { CryptographicOperations.ZeroMemory(Buffer.GetBuffer()); }
        }

        private static (int Accounts, int LeftOut) Pack(MemoryStream Buffer)
        {
            byte[] Accounts = AccountManager.AccountsAsJson(out int Count);
            int LeftOut = 0, Entries = 2; // the accounts and the settings

            try
            {
                List<string> Names = SingleFiles.Concat(Folders.SelectMany(Each => FilesIn(Each.Folder, ref LeftOut))).ToList();

                // Sized once: growing would copy everything several times and leave the copies in memory
                Buffer.Capacity = (int)Math.Min(MaxFile, Buffer.Length + Accounts.Length + 256 * 1024 + Math.Min(MaxExtras, Names.Sum(Each => new FileInfo(Here(Each)) is { Exists: true } Info ? Info.Length + 256 : 0)));

                using ZipArchive Zip = new ZipArchive(Buffer, ZipArchiveMode.Create, true);

                void Add(string Name, ReadOnlySpan<byte> Data)
                {
                    using Stream Entry = Zip.CreateEntry(Name, CompressionLevel.Fastest).Open();

                    Entry.Write(Data);
                }

                Add(AccountsEntry, Accounts);

                string Settings = null;

                NeedsInterface = true;

                try { Ui.Invoke(() => Settings = PortableSettings()); } // settings are only changed there
                finally { NeedsInterface = false; }

                if (Settings == null) throw new InvalidOperationException("The app is closing."); // never a backup that quietly lacks them

                Add(SettingsFile, Encoding.UTF8.GetBytes(Settings));

                long Extras = 0;

                foreach (string Name in Names)
                {
                    try
                    {
                        FileInfo Info = new FileInfo(Here(Name));

                        if (!Info.Exists) continue;
                        if (Extras + Info.Length > MaxExtras || Entries >= MaxEntries) { LeftOut++; continue; } // more could not be opened again

                        Extras += Info.Length;

                        byte[] Data = new byte[Info.Length];
                        int Length;

                        using (FileStream From = new FileStream(Info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            Length = From.ReadAtLeast(Data, Data.Length, false);

                        Add(Name, Data.AsSpan(0, Length));
                        Entries++;
                    }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                    {
                        Program.Logger.Warn($"Backup: {Name} could not be read: {x.Message}");
                        LeftOut++;
                    }
                }
            }
            finally { CryptographicOperations.ZeroMemory(Accounts); }

            return (Count, LeftOut);
        }

        private static List<string> FilesIn(string Folder, ref int LeftOut)
        {
            string Full = Here(Folder);
            List<string> Found = new List<string>();

            if (!Directory.Exists(Full)) return Found;

            string[] Types = Folders.First(Each => Each.Folder == Folder).Types;

            foreach (string Each in Directory.EnumerateFiles(Full))
                if (Allowed($"{Folder}/{Path.GetFileName(Each)}")) Found.Add($"{Folder}/{Path.GetFileName(Each)}");
                else if (Types.Contains(Path.GetExtension(Each).ToLowerInvariant())) LeftOut++; // one of ours by type, with a name a restore would refuse

            return Found;
        }

        /// <summary>The settings as text, without the backup's own, and with the Discord webhook in a form another PC can read.</summary>
        private static string PortableSettings()
        {
            if (AccountManager.AppSettings == null) return null;

            using StringReader Now = new StringReader(AccountManager.AppSettings.FileText());

            SettingsStore Copy = SettingsStore.Read(Now);
            SettingsGroup Alerts = Copy.Group("Alerts");

            Copy.RemoveGroup(SettingsSection);
            Copy.Group("General").Remove(UserCount.IdKey); // this copy's alone: on another PC it would count two as one and tie them together
            Alerts.Set(PlainWebhookKey, ClientAlerts.ReadStored(Alerts.Get(ClientAlerts.WebhookKey))?.AbsoluteUri);
            Alerts.Remove(ClientAlerts.WebhookKey);
            Alerts.Remove(PcWatch.DeviceKey); // this PC's own place on our server: no use anywhere else

            return Copy.FileText();
        }

        /// <summary>Whether a file in a backup is one the app puts there. Nothing else is ever written to disk, whatever a backup holds.</summary>
        internal static bool Allowed(string Name)
        {
            if (Name == SettingsFile || SingleFiles.Contains(Name)) return true;

            int Slash = Name.LastIndexOf('/');

            if (Slash < 1) return false;

            string File = Name.Substring(Slash + 1);

            return Folders.Any(Each => Each.Folder == Name.Substring(0, Slash) && Each.Types.Contains(Path.GetExtension(File).ToLowerInvariant()))
                && File.Length <= 120 && File == File.Trim() && !File.StartsWith('.') && File.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && !Regex.IsMatch(File, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase);
        }

        #endregion

        #region Opening one

        /// <summary>What a backup holds. Dispose it: it is wiped from memory.</summary>
        internal sealed class Opened : IDisposable
        {
            public List<Account> Accounts = new List<Account>();
            public Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            public void Dispose()
            {
                foreach (byte[] Data in Files.Values) CryptographicOperations.ZeroMemory(Data);

                Files.Clear();
                Accounts.Clear();
            }
        }

        /// <summary>Opens a backup. Throws InvalidDataException when it is not one, and CryptographicException for a wrong password or a damaged file.</summary>
        public static Opened Open(string Source, string Password)
        {
            byte[] All;

            using (FileStream File = new FileStream(Source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (File.Length <= Overhead || File.Length > MaxFile) throw new InvalidDataException("This is not a backup made by this app.");

                All = new byte[File.Length];
                File.ReadExactly(All.AsSpan(0, Header.Length));

                if (!All.AsSpan(0, Header.Length).SequenceEqual(Header)) throw new InvalidDataException("This is not a backup made by this app.");

                File.ReadExactly(All.AsSpan(Header.Length));
            }

            byte[] Key = KeyFor(Password, All.AsSpan(Header.Length, SaltLength).ToArray());

            try
            {
                Span<byte> Contents = All.AsSpan(Overhead);

                using (AesGcm Seal = new AesGcm(Key, TagLength))
                    Seal.Decrypt(All.AsSpan(Header.Length + SaltLength, NonceLength), Contents, All.AsSpan(Overhead - TagLength, TagLength), Contents, All.AsSpan(0, Overhead - TagLength));

                return Unpack(All); // with what comes before the zip: the positions in it count from there
            }
            finally
            {
                CryptographicOperations.ZeroMemory(Key);
                CryptographicOperations.ZeroMemory(All);
            }
        }

        private static Opened Unpack(byte[] Data)
        {
            Opened Found = new Opened();

            try
            {
                using ZipArchive Zip = new ZipArchive(new MemoryStream(Data, false), ZipArchiveMode.Read);
                long Total = 0;

                if (Zip.Entries.Count > MaxEntries) throw new InvalidDataException("This backup holds more files than the app ever puts in one.");

                foreach (ZipArchiveEntry Entry in Zip.Entries)
                {
                    bool IsAccounts = Entry.FullName == AccountsEntry;

                    if (!IsAccounts && !Allowed(Entry.FullName)) continue;

                    using Stream From = Entry.Open();
                    using MemoryStream To = new MemoryStream();
                    byte[] Part = new byte[81920];

                    for (int Read; (Read = From.Read(Part)) > 0; To.Write(Part, 0, Read))
                        if ((Total += Read) > MaxContents) throw new InvalidDataException("This backup is larger than the app ever makes one."); // counted, not taken from the file's own word

                    if (IsAccounts)
                    {
                        using (StreamReader Text = new StreamReader(new MemoryStream(To.GetBuffer(), 0, (int)To.Length), Encoding.UTF8))
                        using (JsonTextReader Json = new JsonTextReader(Text))
                            Found.Accounts = JsonSerializer.CreateDefault().Deserialize<List<Account>>(Json) ?? new List<Account>();

                        Found.Accounts.RemoveAll(Each => string.IsNullOrWhiteSpace(Each?.Username));
                    }
                    else Found.Files[Entry.FullName] = To.ToArray();

                    CryptographicOperations.ZeroMemory(To.GetBuffer());
                    CryptographicOperations.ZeroMemory(Part);
                }

                return Found;
            }
            catch { Found.Dispose(); throw; }
        }

        #endregion

        #region Restoring

        /// <summary>
        /// Adds the accounts that are not in the list and signs in the ones that are not signed in. Nothing that is there is
        /// replaced: a cookie in a backup is older than the one in use. Interface thread.
        /// </summary>
        public static (int Added, int SignedIn) RestoreAccounts(Opened From)
        {
            List<Account> New = new List<Account>();
            Account[] Listed = AccountManager.AccountsSnapshot();
            bool KeepPasswords = AccountManager.General.Get("SavePasswords") != "false";
            int SignedIn = 0;

            foreach (Account Saved in From.Accounts)
            {
                bool Same(Account Other) => Saved.RobloxId > 0 && Other.RobloxId > 0 ? Other.RobloxId == Saved.RobloxId : string.Equals(Other.Username, Saved.Username, StringComparison.OrdinalIgnoreCase);

                if (!KeepPasswords) Saved.Password = string.Empty;

                if (Listed.FirstOrDefault(Same) is Account Here)
                {
                    if (Here.NeedsLogin && !Saved.NeedsLogin)
                    {
                        lock (Here) Here.SignInCookie = Saved.SignInCookie;
                        Here.SignInWorked = true;
                        SignedIn++;
                    }

                    if (Here.RobloxId <= 0) Here.RobloxId = Saved.RobloxId;
                    if (string.IsNullOrEmpty(Here.Alias)) Here.Alias = Saved.Alias;
                    if (string.IsNullOrEmpty(Here.Description)) Here.Description = Saved.Description;
                    if (string.IsNullOrEmpty(Here.Password)) Here.Password = Saved.Password;
                    Here.NotifyChanged();
                }
                else if (!New.Any(Same))
                {
                    Saved.SavedValues ??= new Dictionary<string, string>();
                    if (string.IsNullOrEmpty(Saved.Group)) Saved.Group = "Default";
                    if (Saved.TrackerId != null && !Saved.TrackerId.All(char.IsAsciiDigit)) Saved.TrackerId = null; // it goes into the launch link; a launch makes a new one

                    New.Add(Saved);
                }
            }

            if (New.Count > 0 || SignedIn > 0) AccountManager.AllowSaving(); // the unreadable account file (kept as .bak) is what this backup stands in for

            AccountManager.AddImported(New);
            Program.Logger.Info($"Restored a backup: {New.Count} account(s) added, {SignedIn} signed in");

            return (New.Count, SignedIn);
        }

        /// <summary>Keeps the settings and other files for the next start, encrypted for this Windows user. Returns how many.</summary>
        public static int RestoreFilesNextStart(Opened From)
        {
            if (From.Files.Count == 0) return 0;

            using MemoryStream Buffer = new MemoryStream();

            try
            {
                using (ZipArchive Zip = new ZipArchive(Buffer, ZipArchiveMode.Create, true))
                    foreach (KeyValuePair<string, byte[]> Each in From.Files)
                        using (Stream Entry = Zip.CreateEntry(Each.Key, CompressionLevel.Fastest).Open())
                            Entry.Write(Each.Value);

                byte[] Sealed = ProtectedData.Protect(Buffer.ToArray(), Entropy, DataProtectionScope.CurrentUser);
                string Part = PendingFile + ".part";

                File.WriteAllBytes(Part, Sealed);
                File.Move(Part, PendingFile, true);
            }
            finally { CryptographicOperations.ZeroMemory(Buffer.GetBuffer()); }

            return From.Files.Count;
        }

        /// <summary>Whether a restore waits for the next start.</summary>
        public static bool IsPending => File.Exists(PendingFile);

        /// <summary>
        /// Puts the files of a restore in place. Runs before the settings are read and before the log is set up, so it returns
        /// what to log (null: there was nothing to do). What is replaced is kept in the BeforeRestore folder.
        /// </summary>
        public static string ApplyPending()
        {
            try
            {
                if (!IsPending) return null;

                if (Mutex.TryOpenExisting(Program.InstanceMutexName, out Mutex Running)) // the app is open already: its own files are in use
                {
                    Running.Dispose();
                    return null;
                }

                return ApplyFiles();
            }
            catch (Exception x) { return $"Restoring files from a backup failed: {x.Message}"; }
        }

        private static string ApplyFiles()
        {
            byte[] Data;

            try { Data = ProtectedData.Unprotect(File.ReadAllBytes(PendingFile), Entropy, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { File.Delete(PendingFile); return "The waiting restore could not be read, so it was dropped"; }

            using Opened From = Unpack(Data);

            CryptographicOperations.ZeroMemory(Data);

            string Kept = Here("BeforeRestore");
            List<string> Failed = new List<string>();

            foreach (KeyValuePair<string, byte[]> Each in From.Files)
            {
                string Target = Here(Each.Key), Old = Path.Combine(Kept, Each.Key), Part = Target + ".part";

                try
                {
                    if (File.Exists(Target))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Old));
                        File.Copy(Target, Old, true);
                        if (Each.Key == PlaytimeFile) AccountManager.RestrictToCurrentUser(Old); // who played when: for nobody else, as when the app writes it
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(Target));
                    File.WriteAllBytes(Part, Each.Key == SettingsFile ? Encoding.UTF8.GetBytes(MergeSettings(Each.Value)) : Each.Key == PerformanceFile ? MergePerformance(Each.Value) : Each.Value);
                    if (Each.Key == PlaytimeFile) AccountManager.RestrictToCurrentUser(Part);
                    File.Move(Part, Target, true);
                }
                catch (Exception x) // whatever it was: the rest is still restored, and only once
                {
                    Failed.Add($"{Each.Key} ({x.Message})");
                    try { File.Delete(Part); } catch (Exception y) when (y is IOException || y is UnauthorizedAccessException) { }
                }
            }

            File.Delete(PendingFile); // also when a file failed: trying the rest again at every start would undo later changes

            return $"Restored {From.Files.Count - Failed.Count} file(s) from a backup" + (Failed.Count > 0 ? $"; not restored: {string.Join(", ", Failed)}" : string.Empty);
        }

        /// <summary>
        /// The backup's settings, except the ones that belong to this PC or decide who may control the app: those stay as they are
        /// here, so opening a backup never opens the Web API or points the app at something on another PC.
        /// </summary>
        internal static string MergeSettings(byte[] Saved)
        {
            using StringReader Text = new StringReader(Encoding.UTF8.GetString(Saved).TrimStart('\uFEFF'));

            SettingsStore Merged = SettingsStore.Read(Text), Now = File.Exists(Here(SettingsFile)) ? SettingsStore.Open(SettingsFile) : new SettingsStore();

            foreach (string Section in new[] { "Developer", "WebServer", SettingsSection })
            {
                Merged.RemoveGroup(Section);

                foreach (SavedSetting Each in Now.Group(Section).All) Merged.Group(Section).Set(Each.Name, Each.Value, Each.Note);
            }

            foreach ((string Section, string Key) in new[] { ("AccountControl", "AllowExternalConnections"), ("AccountControl", "ConnectionSalt"), ("AccountControl", "StartOnLaunch"), ("General", "CustomClientSettings"), ("General", "UseProxies"), ("General", "IPApiLink"), ("General", PhoneApi.ScriptsKey), ("General", UserCount.IdKey), ("General", UserCount.SettingKey) })
                Merged.Group(Section).Set(Key, Now.Group(Section).Get(Key));

            Merged.Group("General").Set(Welcome.SettingKey, "false"); // whoever has a backup is not new

            SettingsGroup Alerts = Merged.Group("Alerts");

            Alerts.Set(ClientAlerts.WebhookKey, ClientAlerts.ParseWebhook(Alerts.Get(PlainWebhookKey)) is Uri Webhook ? ClientAlerts.Protect(Webhook) : null);
            Alerts.Remove(PlainWebhookKey);

            // The PC watch stays as it is here. A device from a backup would take the place of the one the server knows, which
            // could then never be erased there; and a backup must not make this PC give its webhook and name to our server.
            foreach (string Key in new[] { PcWatch.DeviceKey, PcWatch.SettingKey }) Alerts.Set(Key, Now.Group("Alerts").Get(Key));

            return Merged.FileText();
        }

        // What the app wrote into Roblox's own files on this PC, and what was there before. From another day or PC it would "put back" the wrong values.
        private static readonly string[] AboutThisPC = { "FpsFlagWritten", "FlagsWritten", "FlagsFolder", "PlayerFlags", "LeftoverFlagsCleaned", "NormalGraphics", "WrittenGraphics", "FpsCapLeftToFlag", "MuteUsed" };

        internal static byte[] MergePerformance(byte[] Saved)
        {
            JObject Merged = JObject.Parse(Encoding.UTF8.GetString(Saved).TrimStart('\uFEFF')), Now = null;

            try { if (File.Exists(Here(PerformanceFile))) Now = JObject.Parse(File.ReadAllText(Here(PerformanceFile))); }
            catch (JsonException) { }

            foreach (string Name in AboutThisPC)
            {
                Merged.Remove(Name);
                if (Now?[Name] is JToken Here) Merged[Name] = Here;
            }

            return Encoding.UTF8.GetBytes(Merged.ToString());
        }

        #endregion

        #region Automatic backups

        public enum Pace { Off, Daily, Weekly }

        private static readonly object Sync = new object();
        private static Timer Due;                   // only while automatic backups are on
        private static int Working;
        private static volatile bool NeedsInterface; // the backup being made waits for the interface thread
        private static string Folder, StoredKey, Trouble;
        private static DateTime Last;               // UTC
        private static readonly Regex OwnName = new Regex(@"^Automatic backup \d{4}-\d\d-\d\d \d{6} ([0-9A-F]{6})\.fambackup(\.part)?$");

        /// <summary>Tells apart the backups of two PCs, or two copies of the app, that share a folder.</summary>
        private static string OwnId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.MachineName}|{Environment.UserName}|{Program.DataFolder}".ToUpperInvariant())), 0, 3);

        /// <summary>Raised from any thread when <see cref="Status"/> may have changed.</summary>
        public static event Action Changed;

        private static SettingsGroup Saved => AccountManager.AppSettings.Group(SettingsSection);

        public static Pace Every { get; private set; }

        public static string Status
        {
            get
            {
                lock (Sync)
                    return Every == Pace.Off ? "Off." : Trouble != null ? $"The last automatic backup failed: {Trouble}" :
                        $"Saved in {Folder}, the newest {KeepAutomatic} are kept. " + (Last == DateTime.MinValue ? "The first one is made shortly." : $"Last one: {Last.ToLocalTime():g}.");
            }
        }

        /// <summary>Reads the settings and starts or stops the timer. Interface thread.</summary>
        public static void LoadSetting()
        {
            lock (Sync)
            {
                Folder = Saved.Get(FolderKey);
                StoredKey = Saved.Get(KeyKey);
                Every = Enum.TryParse(Saved.Get(EveryKey), true, out Pace Pace) && Enum.IsDefined(Pace) && !string.IsNullOrEmpty(Folder) && !string.IsNullOrEmpty(StoredKey) ? Pace : Pace.Off;
                Last = DateTime.TryParse(Saved.Get(LastKey), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime At) && At <= DateTime.UtcNow ? At : DateTime.MinValue;

                if (Every == Pace.Off) { Due?.Dispose(); Due = null; Trouble = null; SaveProblems.Saved(AutomaticOne); }
                else
                {
                    Due ??= new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
                    Due.Change(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)); // start-up is over by then
                }
            }

            Changed?.Invoke();
        }

        /// <summary>Turns automatic backups on. The password itself is not kept: only the key made from it, encrypted for this Windows user. Slow (the key): not on the interface thread.</summary>
        public static void TurnOn(Pace Pace, string Into, string Password)
        {
            (byte[] Salt, byte[] Key) = NewKey(Password);
            byte[] Both = Salt.Concat(Key).ToArray();
            byte[] Sealed = ProtectedData.Protect(Both, Entropy, DataProtectionScope.CurrentUser);

            CryptographicOperations.ZeroMemory(Key);
            CryptographicOperations.ZeroMemory(Both);

            Ui.Invoke(() =>
            {
                Saved.Set(FolderKey, Path.GetFullPath(Into));
                Saved.Set(KeyKey, Convert.ToHexString(AppLock.Wrap(Sealed))); // here: the app password can't change in between
                Saved.Remove(LastKey);
                SetPace(Pace);
            });
        }

        /// <summary>
        /// The key of automatic backups as Windows encrypted it, without the app password around it. It opens every one of those backups, so
        /// it must not lie next to a locked account file unlocked. Null when there is none or it can't be read. See AccountManager.ChangeLock.
        /// </summary>
        internal static byte[] TakeKey()
        {
            try { return Saved.Get(KeyKey) is { Length: > 0 } Stored ? AppLock.Unwrap(Convert.FromHexString(Stored)) : null; }
            catch (Exception x) when (x is CryptographicException || x is FormatException) { return null; }
        }

        /// <summary>Whether there is a key that opens without the app password.</summary>
        internal static bool IsKeyOpen
        {
            get
            {
                try { return Saved.Get(KeyKey) is { Length: > 0 } Stored && !AppLock.IsLocked(Convert.FromHexString(Stored)); }
                catch (FormatException) { return false; }
            }
        }

        /// <summary>Forgets the key, which turns automatic backups off. Interface thread; the caller saves the settings.</summary>
        internal static void DropKey()
        {
            Saved.Set(EveryKey, nameof(Pace.Off));
            Saved.Remove(KeyKey);
            LoadSetting();
        }

        /// <summary>Saves the key again, with the app password that is in use now. Interface thread; the caller saves the settings.</summary>
        internal static void PutKey(byte[] Sealed)
        {
            if (Sealed != null)
            {
                Saved.Set(KeyKey, Convert.ToHexString(AppLock.Wrap(Sealed)));
                LoadSetting();
            }

            if (!AppLock.On) return;

            // The settings from before a restore are kept, and may hold the same key
            string Kept = Path.Combine(Here("BeforeRestore"), SettingsFile);

            try
            {
                if (!File.Exists(Kept)) return;

                SettingsStore Before = SettingsStore.Open(Kept);

                Before.Group(SettingsSection).Remove(KeyKey);
                Before.SaveAs(Kept);
            }
            catch (Exception x) { Program.Logger.Warn($"The backup key could not be taken out of the settings kept from before a restore: {x.Message}"); }
        }

        /// <summary>Whether automatic backups have a folder and a password already.</summary>
        public static bool IsSetUp => !string.IsNullOrEmpty(Saved.Get(FolderKey)) && !string.IsNullOrEmpty(Saved.Get(KeyKey));

        /// <summary>Interface thread. Off also forgets the key.</summary>
        public static void SetPace(Pace Pace)
        {
            Saved.Set(EveryKey, Pace.ToString());
            if (Pace == Pace.Off) Saved.Remove(KeyKey);
            AccountManager.SaveSettings();

            LoadSetting();
        }

        private const string AutomaticOne = "the automatic backup";

        private static void Tick()
        {
            if (Interlocked.Exchange(ref Working, 1) == 1) return;

            byte[] Both = null, Key = null;

            try
            {
                string Into, Stored;

                lock (Sync)
                {
                    // A few minutes early is fine: checked hourly, "a day later" would otherwise move by up to an hour every day
                    if (Program.Closed || Every == Pace.Off || DateTime.UtcNow - Last < TimeSpan.FromDays(Every == Pace.Daily ? 1 : 7) - TimeSpan.FromMinutes(70)) return;

                    Into = Folder;
                    Stored = StoredKey;
                }

                // An empty or unread list must never push the good backups out
                if (AccountManager.SavingIsBlocked || AccountManager.AccountsSnapshot().Length == 0) return;

                if (AppLock.On && !AppLock.IsLocked(Convert.FromHexString(Stored))) throw new CryptographicException("The key is not locked with the app password.");

                Both = ProtectedData.Unprotect(AppLock.Unwrap(Convert.FromHexString(Stored)), Entropy, DataProtectionScope.CurrentUser);
                Key = Both.AsSpan(SaltLength, KeyLength).ToArray();

                Directory.CreateDirectory(Into);

                DateTime Now = DateTime.UtcNow;

                string Target = Path.Combine(Into, FormattableString.Invariant($"Automatic backup {Now.ToLocalTime():yyyy-MM-dd HHmmss} {OwnId}{Extension}"));

                Write(Target, Both.AsSpan(0, SaltLength).ToArray(), Key);
                Prune(Into, Target);

                bool Changed;

                lock (Sync)
                {
                    Changed = Into != Folder || Stored != StoredKey; // set up anew meanwhile: that one still needs its first backup
                    Trouble = null;
                    if (!Changed) Last = Now;
                }

                NeedsInterface = true;

                Ui.Invoke(() =>
                {
                    if (Changed || Every == Pace.Off || Saved.Get(KeyKey) != Stored) return;

                    Saved.Set(LastKey, Now.ToString("o", CultureInfo.InvariantCulture));
                    AccountManager.SaveSettings();
                });

                Program.Logger.Info("Made an automatic backup");
                SaveProblems.Saved(AutomaticOne);
            }
            catch (Exception x)
            {
                lock (Sync) Trouble = x is CryptographicException || x is FormatException ? "its saved password can't be read on this Windows account. Turn automatic backups off and on again." : x.Message;

                Program.Logger.Error($"The automatic backup failed: {x.Message}");
                SaveProblems.Failed(AutomaticOne, $"Automatic backup: {Trouble}");
            }
            finally
            {
                if (Both != null) CryptographicOperations.ZeroMemory(Both);
                if (Key != null) CryptographicOperations.ZeroMemory(Key);

                NeedsInterface = false;
                Volatile.Write(ref Working, 0);
            }

            Changed?.Invoke();
        }

        /// <summary>
        /// Deletes the oldest automatic backups, and what an interrupted one left. Only files with exactly the name this copy of the
        /// app gives them; never one the user saved, nor the newest, whatever its date says (the clock may have been wrong before).
        /// </summary>
        private static void Prune(string Into, string Newest)
        {
            List<string> Own = Directory.EnumerateFiles(Into, "Automatic backup *").Where(Each => OwnName.Match(Path.GetFileName(Each)) is { Success: true } Name && Name.Groups[1].Value == OwnId && Path.GetFileName(Each) != Path.GetFileName(Newest)).ToList();

            foreach (string Old in Own.Where(Each => !Each.EndsWith(Extension)).Concat(Own.Where(Each => Each.EndsWith(Extension)).OrderByDescending(Each => Path.GetFileName(Each), StringComparer.Ordinal).Skip(KeepAutomatic - 1)))
                try { File.Delete(Old); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"An old automatic backup could not be deleted: {x.Message}"); }
        }

        public static void Stop()
        {
            lock (Sync) { Due?.Dispose(); Due = null; }

            SpinWait.SpinUntil(() => Volatile.Read(ref Working) == 0 || NeedsInterface, 3000); // this is the interface thread: a backup that needs it can't go on and ends without a file
        }

        #endregion
    }
}
