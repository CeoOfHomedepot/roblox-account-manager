using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using Sodium;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager
{
    // Reading and writing AccountData.json.
    public sealed partial class AccountManager
    {
        private static readonly string SaveFilePath = Path.Combine(Program.DataFolder, "AccountData.json");
        private static readonly string BackupPath = $"{SaveFilePath}.backup";
        private static readonly object saveLock = new object(); // held for as long as the files are being written

        /// <summary>
        /// Part of the key every account file is encrypted with, so it belongs to the file format: with one byte changed, nobody's
        /// accounts can be opened any more. That is why the text stays as it always was, spelling included.
        /// </summary>
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("ROBLOX ACCOUNT MANAGER | :) | BROUGHT TO YOU BUY ic3w0lf");

        /// <summary>Saving everything unencrypted, for people who asked for it by creating this file next to the app.</summary>
        private static string NoEncryptionMarker => Path.Combine(Program.DataFolder, "NoEncryption.IUnderstandTheRisks.iautamor");

        /// <summary>Read once, when the user is told what it means: a file that somebody puts there later changes nothing before the next start.</summary>
        private static bool PlainAllowed;

        private static bool OnlyBackupFailed; // the last save wrote the accounts, but not the backup
        private static long? BackupFailedAt;  // Environment.TickCount64: when the backup could last not be kept or renewed
        private static bool BackupTriedNow => Environment.TickCount64 - BackupFailedAt < 600_000; // not again with every save of a launch

        /// <summary>
        /// The account file exists but could not be read (for example it belongs to another Windows user). Nothing is saved
        /// this session, so the file is never replaced by an empty or different list.
        /// </summary>
        private static bool SavingBlocked;

        // There may be accounts in the account file, or in its backup, that were not loaded and that nothing else holds: no copy could be made of
        // it. The first save keeps the file under another name before anything takes its place. Set while loading, then used under saveLock
        private static bool MainNotKept, BackupNotKept;

        /// <summary>The next save also rewrites the backup, so accounts that were just removed don't stay in it.</summary>
        private static volatile bool RefreshBackup;

        #region Loading

        /// <summary>
        /// Loads the account file, whichever version wrote it, or its backup. Returns false only when a password prompt was cancelled:
        /// nothing has changed then and the app closes. Interface thread, before anything else runs.
        ///
        /// Whatever goes wrong, an empty or wrong list must never replace a good file: see <see cref="SavingBlocked"/>, <see cref="KeepBackupOnce"/>
        /// and <see cref="RequestSave"/>, which skips an empty list.
        /// </summary>
        private static bool LoadAccounts()
        {
            bool WasPlain = false;

            PlainAllowed = File.Exists(NoEncryptionMarker);
            BackupFailedAt = null;
            AppLock.Current = null;

            List<Account> Loaded = null;
            byte[] Data = null, Locked = null; // Locked: a file that was opened with its password
            string Problem = null;

            MainNotKept = BackupNotKept = false;

            try { Data = ReadPatiently(SaveFilePath); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Problem = x.Message; }

            if (AppLock.IsLocked(Data))
            {
                PlainAllowed = false; // the app password was asked for later than that file, and nothing is saved without it

                byte[] Backup = null;

                try { Backup = ReadPatiently(BackupPath); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }

                if (!AppLock.Ask(Data, Backup)) return false;
            }

            if (PlainAllowed)
            {
                Program.Logger.Warn("Accounts are saved without encryption: the NoEncryption file is there");
                MessageBox.Show($"Your accounts are saved WITHOUT encryption, because the file \"{Path.GetFileName(NoEncryptionMarker)}\" is in the app's folder. Any program or person that can open AccountData.json can sign in to your accounts.\n\nTo encrypt them again, delete that file and restart the app.",
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (Data?.Length > 0)
            {
                if (Cryptography.IsPasswordLocked(Data))
                {
                    Loaded = UnlockLegacyFile(Data, out Problem);

                    if (Loaded == null && Problem == null) return false;
                    if (Loaded != null) Locked = Data;
                }
                else Loaded = ReadAccounts(Data, out WasPlain, out Problem);
            }

            if (Problem != null) KeepUnreadable(Data, Problem);

            Loaded ??= new List<Account>();

            if (Loaded.Count == 0)
            {
                KeptCopyNow = true; // a copy may be all there is: not the time to offer deleting them
                KeepBackupOnce |= Data != null; // nothing in it is worth a backup

                if (Locked != null) BackupNotKept = true; // it has a password and opened, so nothing is asked, but what is in the backup is not in it
                else if (!LoadBackup(ref Loaded, ref Locked, ref WasPlain)) return false;
            }

            else if (!AppLock.On && Locked == null && !UseLockedBackup(ref Loaded, ref WasPlain)) return false;

            if (Loaded.Count == 0 && Problem == null && Locked == null) TellIfLost(Data);

            lock (ListLock) ListedAccounts = Loaded;

            RaiseAccountsChanged();

            if (Locked != null) ConvertLocked(Locked);
            else if (WasPlain && !PlainAllowed && Loaded.Count > 0)
            {
                // An encrypted backup beside a plain file: if somebody put that file there, the backup has the user's own accounts
                bool Suspicious = new FileInfo(BackupPath) is { Exists: true, Length: > 0 } && !IsPlainJson(BackupPath);

                if (Suspicious) BackupNotKept = true;

                Program.Logger.Warn("The account file was not encrypted. It is from now on");
                MessageBox.Show("Your account file was not encrypted. It is encrypted from now on.\n\nIf you did not remove the encryption yourself, another program may have replaced the file: check that the accounts in the list are yours."
                    + (Suspicious ? " The backup from before is kept next to it, with a name that ends in \".old\"." : ""),
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);

                SaveWithBackup(); // the backup may be plain as well
            }

            // Not this list's, or the app could have opened it: see WriteFiles. Before the next step, which may open it
            if (!SavingBlocked && IsRefused(BackupPath)) BackupNotKept = true;

            // The app was closed halfway through setting or changing its password: the backup opens without it or with the one before
            if (AppLock.On && !SavingBlocked && !BackupNotKept && Loaded.Count > 0 && IsLockedOtherwise(BackupPath))
            {
                BackupNotKept = MayHoldMore(BackupPath, Loaded); // then it is kept under another name first
                SaveWithBackup();
            }


            // Never locked and used from now on: another program may have put a key of its own there, and would then be given a backup it can open
            if (AppLock.On && Backups.IsKeyOpen)
            {
                Backups.DropKey();
                SaveSettings();
                Program.Logger.Warn("Automatic backups were turned off: their key was not locked with the app password");
                MessageBox.Show("Automatic backups are turned off, because their key was not protected by your app password. This can happen when the app was closed while the password was being set. It can also mean that another program changed the settings.\n\nTo turn them on again, go to Settings > General > Backup and choose a new password for them.",
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // Older versions let every user of the PC open these. Not a file that could not be read: it may be another user's, who would be locked out
            foreach (string Each in OldCopies.Concat(SavingBlocked ? Array.Empty<string>() : new[] { SaveFilePath, BackupPath }).Where(File.Exists)) RestrictToCurrentUser(Each);

            // What a kill left behind while the backup was renewed or a copy was made
            if (!SavingBlocked) foreach (string Each in CopyKinds.SelectMany(CopyNames).Append(BackupPath)) DeleteQuietly(Each + ".tmp");
            if (!SavingBlocked && File.Exists(SaveFilePath)) DeleteQuietly(SaveFilePath + ".tmp"); // may be without the app password

            PickValidAccount();

            return true;
        }

        /// <summary>
        /// Whether a backup may have something that this list does not: when the account file is an older one that somebody put back, the
        /// backup is the newer of the two. After a password change that was cut short it is older and has the same accounts.
        /// </summary>
        private static bool MayHoldMore(string Path, List<Account> Than)
        {
            try
            {
                return File.GetLastWriteTimeUtc(Path) > File.GetLastWriteTimeUtc(SaveFilePath) || ReadAccounts(File.ReadAllBytes(Path), out _, out _) is not { } Found || Found.Exists(Old => !Than.Exists(Each => IsSame(Each, Old)));
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return true; }
        }

        /// <summary>
        /// The accounts opened without a password, but their backup has one: removing the password was cut short, or another program put an
        /// unlocked file there to be rid of it. Asks which to use, and keeps the other. False: the password question was cancelled.
        /// </summary>
        private static bool UseLockedBackup(ref List<Account> Loaded, ref bool WasPlain)
        {
            byte[] Data;

            try { Data = ReadPatiently(BackupPath); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return true; }

            if (!AppLock.IsLocked(Data)) return true;

            BackupNotKept = true; // whatever is answered, this list must not simply take its place
            Program.Logger.Warn("The account file has no app password, but its backup has one");

            if (!MessageBox.Ask("Your account file opened without your app password, but its backup still has one.\n\nIf you just removed the password, this is fine: go on without it. If you did not, another program may have replaced your account file to get rid of the password. Open the backup then. The other file is kept either way.",
                MessageBox.DefaultCaption, "Did you remove your app password?", "No, open the backup", "Yes, I removed it", MessageBoxIcon.Warning))
            {
                RefreshBackup = true; // after it was kept, or this would be asked at every start
                RequestSave(true);

                return true;
            }

            if (!AppLock.Ask(Data)) return false;

            if (ReadAccounts(Data, out bool Plain, out string Problem) is not { } Found)
            {
                AppLock.Current = null;
                MessageBox.Show($"The backup could not be opened, so the account file is used.\n\n{Problem}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);

                return true;
            }

            Loaded = Found;
            WasPlain = Plain;
            PlainAllowed = BackupNotKept = false;

            try { Keep(SaveFilePath); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { MainNotKept = true; }

            RequestSave(true); // locked again

            return true;
        }

        /// <summary>True for a file with something in it that is not locked as it should be now: with the app password in use, or not at all without one.</summary>
        private static bool IsLockedOtherwise(string Path)
        {
            try { return File.Exists(Path) && File.ReadAllBytes(Path) is { Length: > 0 } Data && (AppLock.IsLocked(Data) ? !AppLock.IsOpen(Data) : AppLock.On); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return true; } // it can't be told, so nobody is told that it is safe
        }

        /// <summary>
        /// Sets, changes or removes (null) the app password and writes the account file and its backup anew. False with a Problem when that
        /// failed: the password is then what it was. Interface thread.
        /// </summary>
        /// <param name="Problem">Also after a change that worked, when something was left behind.</param>
        internal static bool ChangeLock(AppLock.Secret New, out string Problem)
        {
            Problem = null;

            lock (saveLock)
            {
                if (SavingBlocked) { Problem = "Your account file could not be read when the app started, so nothing is saved now."; return false; }
                if (PlainAllowed) { Problem = $"The file \"{Path.GetFileName(NoEncryptionMarker)}\" in the app's folder turns encryption off. Delete it and restart the app first."; return false; }

                AppLock.Secret Old = AppLock.Current;
                byte[] ForBackups = Backups.TakeKey(); // with the old password, while it is still there

                AppLock.Current = New;
                LastWrittenHash = null; // the same accounts, but another file
                SaveWithBackup();

                if (SaveProblems.Has(SaveProblems.Accounts) && !OnlyBackupFailed)
                {
                    AppLock.Current = Old;
                    LastWrittenHash = null;
                    DeleteQuietly(SaveFilePath + ".tmp"); // locked the other way, or not at all
                    Problem = "The account file could not be written. The reason is shown at the top of the window.";

                    return false;
                }

                // The new password is in the file by now: whatever goes wrong from here on, nobody may be told that it was not changed
                try { Backups.PutKey(ForBackups); }
                catch (Exception x) { Program.Logger.Error($"The key of automatic backups could not be locked again: {x}"); }

                if (IsLockedOtherwise(BackupPath))
                    Problem = $"{Path.GetFileName(BackupPath)} could not be written, so it still {(Old == null ? "opens without a password" : "has the password from before")}. The app keeps trying. To be sure, delete that file.";
            }

            SaveSettings(); // the key of automatic backups is in there

            if (Backups.IsSetUp && SaveProblems.Has(SettingsProblem))
                Problem = (Problem == null ? "" : Problem + "\n\n") + "Your settings could not be saved, so automatic backups may stop working, or their key may still be readable. Turn them off and on again. The reason is shown at the top of the window.";

            if (New != null && OldCopies.Any())
            {
                General.Remove(OldCopiesKept); // they open without the password: the next start asks about them again
                Problem = (Problem == null ? "" : Problem + "\n\n") + "The app's folder also has older copies of your account file, which may open without this password. The app offers to delete them the next time it starts.";
                SaveSettings();
            }

            return true;
        }

        /// <summary>True for a file that Windows does not let this user read.</summary>
        private static bool IsRefused(string Path)
        {
            try { if (File.Exists(Path)) using (File.OpenRead(Path)) { } }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { }

            return false;
        }

        /// <summary>The bytes of a file, or null when there is none. Another program may have it open for a moment (a virus scanner, a sync or backup program): that is waited out.</summary>
        private static byte[] ReadPatiently(string Path)
        {
            for (int Left = 10; ; Left--)
                try { return File.Exists(Path) ? File.ReadAllBytes(Path) : null; }
                catch (IOException) when (Left > 0) { Thread.Sleep(200); }
        }

        /// <summary>There is no account file, or nothing in it, and no backup was loaded. Says so when there must have been accounts: a new user hears nothing.</summary>
        private static void TellIfLost(byte[] Data)
        {
            if (Data != null && Data.AsSpan().ContainsAnyExcept((byte)0)) return; // a list without accounts: the user removed them

            string[] Copies = OldCopies.Where(File.Exists).Select(Path.GetFileName).ToArray();

            if (Data == null && Copies.Length == 0) return;

            Program.Logger.Warn($"No accounts were loaded: the account file {(Data == null ? "is missing" : "has nothing in it")}");
            MessageBox.Show((Data == null ? "Your account file is missing, so the list is empty." : "Your account file has nothing in it, so the list is empty. This can happen when the PC loses power.")
                + (Copies.Length > 0 ? $"\n\nOlder copies are still in the app's folder: {string.Join(", ", Copies)}. To use one, close the app and rename it to {Path.GetFileName(SaveFilePath)}." : "")
                + "\n\nIf you made a backup in Settings, you can restore it there.",
                MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>The accounts in a file that has no password: encrypted by Windows, or plain JSON. Null with a Problem when it is neither.</summary>
        private static List<Account> ReadAccounts(byte[] Data, out bool Plain, out string Problem)
        {
            byte[] Json;

            Plain = false;
            Problem = null;

            bool HadPassword = AppLock.IsLocked(Data);

            try { Data = AppLock.Unwrap(Data); }
            catch (CryptographicException x) { Problem = x.Message; return null; }

            try { Json = ProtectedData.Unprotect(Data, Entropy, DataProtectionScope.CurrentUser); } // opens files saved for the whole PC as well
            catch (CryptographicException x)
            {
                if (HadPassword)
                {
                    Problem = $"Your app password is right, but Windows could not decrypt what is inside ({x.Message.Trim()}). That happens after Windows was reinstalled or its password was reset by somebody else, or on another PC. If it does not go away, restore a backup you made in Settings, or sign in to your accounts again.";
                    return null;
                }

                Json = Data;
                Plain = true;
                Problem = x.Message.Trim();
            }

            List<Account> Found = ReadJson(Json, out string Damage);

            if (Found != null) Problem = null;
            else
            {
                if (!Plain) Problem = Damage;

                Plain = false;
            }

            return Found;
        }

        /// <summary>The accounts in a file's JSON, or null with a Problem.</summary>
        private static List<Account> ReadJson(byte[] Json, out string Problem)
        {
            Problem = null;

            try
            {
                using StreamReader Reader = new StreamReader(new MemoryStream(Json), Encoding.UTF8);
                using JsonTextReader Tokens = new JsonTextReader(Reader);

                // Nothing but zeros, which a power cut can leave behind, reads as no list at all
                List<Account> Found = JsonSerializer.CreateDefault(new JsonSerializerSettings { CheckAdditionalContent = true }).Deserialize<List<Account>>(Tokens) ?? new List<Account>();

                Found.RemoveAll(Each => Each == null);

                return Found;
            }
            catch (Exception x)
            {
                // Not the message: it can quote what it could not read, and that may be a cookie
                Problem = x is JsonReaderException At ? $"The accounts in it are damaged at position {At.LinePosition}." : "The accounts in it are damaged.";

                return null;
            }
        }

        /// <summary>The account file is there but can't be read: keeps a copy, and from here on nothing is saved over it.</summary>
        private static void KeepUnreadable(byte[] Data, string Problem)
        {
            string Copy = null;

            SavingBlocked = true;
            KeptCopyNow = true;

            if (Data?.Length > 0)
                try { Copy = KeepCopy("bak", Data); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"No copy could be made of the unreadable account file: {x.Message}"); }

            MainNotKept = Copy == null; // it may be a good file that another program has open: a backup that is loaded now must not cost what is in it

            Program.Logger.Warn($"The account file could not be loaded, so nothing is saved: {Problem}");

            MessageBox.Show($"Your account file could not be loaded.\n\n{Problem}\n\n" + (Copy != null ? $"A copy was made: {Path.GetFileName(Copy)}. " : "")
                + $"The file may be damaged, or belong to another Windows user: only the one who saved it can open it.{(Data == null ? " If another program has it open, close that program and start the app again." : "")}\n\nThe file is left as it is, and no accounts are saved until they can be loaded.",
                MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>No accounts were loaded: offers the backup, if there is one. Returns false when its password prompt was cancelled.</summary>
        private static bool LoadBackup(ref List<Account> Loaded, ref byte[] Locked, ref bool WasPlain)
        {
            byte[] Data = null;

            if (!File.Exists(BackupPath) || new FileInfo(BackupPath).Length == 0) return true;

            KeepBackupOnce = true; // first of all: the next save must not copy the poor file over this one

            try { Data = ReadPatiently(BackupPath); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"The backup of the accounts could not be read: {x.Message}"); }

            bool IsLocked = Data != null && Cryptography.IsPasswordLocked(Data);
            string Problem = null;

            if (IsLocked && Says("The existing backup file is password-locked, would you like to attempt to load it?"))
            {
                List<Account> Opened = UnlockLegacyFile(Data, out Problem);

                if (Opened == null && Problem == null) return false;

                if (Opened == null)
                {
                    BackupNotKept = true;
                    MessageBox.Show($"Failed to load backup file!\n\n{Problem}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return true;
                }

                Loaded = Opened;
                Locked = Data;

                try
                {
                    if (File.Exists(SaveFilePath))
                    {
                        SetAside(SaveFilePath);
                        KeptCopyNow = true;
                        MainNotKept = false;
                    }

                    File.Move(BackupPath, SaveFilePath);

                    SavingBlocked = false;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"The backup could not take the account file's place: {x.Message}"); } // an unreadable file that is still there stays safe

                return true;
            }

            bool Plain = false, NeedsPassword = AppLock.IsLocked(Data) && !AppLock.IsOpen(Data);
            List<Account> Found = Data == null || IsLocked || NeedsPassword ? null : ReadAccounts(Data, out Plain, out _);

            if (Says("No accounts were loaded but there is a backup file, would you like to load the backup file?"))
            {
                if (NeedsPassword)
                {
                    if (!AppLock.Ask(Data)) return false;

                    PlainAllowed = false;
                    Found = ReadAccounts(Data, out Plain, out _);
                }

                if (Found?.Count > 0)
                {
                    Loaded = Found;
                    WasPlain = Plain;
                    SavingBlocked = false; // replacing the file that could not be read is what the user wants now

                    return true;
                }

                MessageBox.Show("Failed to load backup file!", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            if (NeedsPassword)
                MessageBox.Show("The backup is locked with your app password. It is left as it is, and kept when the app saves a new account list.\n\nThe app has no password now. You can set one again in Settings.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Information);

            BackupNotKept = Found == null || Found.Count > 0; // the list that is begun now would take its place sooner or later

            return true;

            static bool Says(string Question) => MessageBox.Show(Question, MessageBox.DefaultCaption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        /// <summary>A file with a password was opened: it is kept as it was, and saved from now on without one.</summary>
        private static void ConvertLocked(byte[] Original)
        {
            KeptCopyNow = true;

            try { KeepCopy("password-locked", Original); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"No copy could be kept of the password-locked account file: {x.Message}"); }

            RequestSave(true, true);
            FlushAccounts();
        }

        #endregion

        #region Old copies

        // What is kept when an account file is converted, can't be read or has to make room. Only for the user: no accounts are loaded from them
        private static IEnumerable<string> OldCopies => CopyKinds.SelectMany(CopyNames).Where(File.Exists);
        private static readonly string[] CopyKinds = { "password-locked", "bak", "old" };

        // ".old", ".old2" and so on: one that is there may hold accounts that the next one doesn't
        private static IEnumerable<string> CopyNames(string Kind) => Enumerable.Range(1, 5).Select(i => $"{SaveFilePath}.{Kind}{(i == 1 ? "" : i)}");

        /// <summary>A name for another copy; when all are taken that of the oldest.</summary>
        private static string FreeCopyName(string Kind) => CopyNames(Kind).FirstOrDefault(Each => !File.Exists(Each)) ?? CopyNames(Kind).MinBy(File.GetLastWriteTimeUtc);

        /// <summary>Keeps these bytes of an account file in a copy, unless there is one already. Returns its path.</summary>
        private static string KeepCopy(string Kind, byte[] Data)
        {
            bool IsSame(string Path)
            {
                try { return new FileInfo(Path) is { Exists: true } Found && Found.Length == Data.Length && File.ReadAllBytes(Path).AsSpan().SequenceEqual(Data); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return false; }
            }

            if (CopyNames(Kind).FirstOrDefault(IsSame) is string Kept) return Kept;

            string Copy = FreeCopyName(Kind), Part = Copy + ".tmp";

            WriteRestricted(Part, Data);

            try { MoveOver(Part, Copy); }
            catch { DeleteQuietly(Part); throw; }

            return Copy;
        }

        /// <summary>Moves a file out of the way, to the name of an old copy, which it returns.</summary>
        private static string SetAside(string Path)
        {
            string Aside = FreeCopyName("old");

            MoveOver(Path, Aside);
            RestrictToCurrentUser(Aside);

            return Aside;
        }

        /// <summary>Keeps an account file that was not loaded, before something takes its place: a copy, or the file itself when it can't be read. Throws when neither works.</summary>
        private static string Keep(string Path)
        {
            string Kept;

            try { Kept = KeepCopy("old", File.ReadAllBytes(Path)); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Kept = SetAside(Path); } // needs no room on the disk either

            KeptCopyNow = true;

            return Kept;
        }
        private const string OldCopiesKept = "OldAccountCopiesKept";
        private static bool KeptCopyNow; // made, or perhaps needed, in this session: whether all is well shows at the next start

        /// <summary>
        /// Asks whether to delete old copies of the account file, which can still sign in to accounts that were removed since.
        /// Only when the accounts loaded without trouble, and once: again only when there are other copies. Interface thread.
        /// </summary>
        internal static void OfferToDeleteOldCopies()
        {
            if (KeptCopyNow || SavingBlocked || ListedAccounts.Count == 0) return;

            FileInfo[] Found = OldCopies.Select(Each => new FileInfo(Each)).ToArray();
            string These = string.Join("|", Found.Select(Each => $"{Each.Extension}:{Each.Length}:{Each.LastWriteTimeUtc.Ticks}"));

            if (Found.Length == 0 || General.Get(OldCopiesKept) == These) return;

            KeptCopyNow = true; // not twice while this is open

            Account[] Listed = AccountsSnapshot();
            int Accounts = Listed.Length;
            string Names = string.Join("\n", Found.Select(Each => $"{Each.Name}  ({Each.LastWriteTime:d}){MissingFrom(Each)}"));

            string MissingFrom(FileInfo Copy)
            {
                const string Unknown = ": could not be opened to see which accounts are in it";

                try
                {
                    if (ReadAccounts(File.ReadAllBytes(Copy.FullName), out _, out _) is not { } Kept) return Unknown;

                    int Missing = Kept.Count(Old => !Array.Exists(Listed, Each => IsSame(Each, Old)));

                    return Missing == 0 ? "" : $": has {Missing} account{(Missing == 1 ? "" : "s")} that {(Missing == 1 ? "is" : "are")} not in your list";
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return Unknown; }
            }

            if (!MessageBox.Ask($"The app kept these when it converted, replaced or could not read your account file:\n\n{Names}\n\nThey may still sign in to accounts you have removed since, and the app does not use them any more.\n\n" +
                $"Your list has {Accounts} account{(Accounts == 1 ? "" : "s")} now. If any are missing, keep the copies. Deleting them can't be undone. Your account file and backups are not touched.",
                MessageBox.DefaultCaption, "Delete old copies of your accounts?", "Delete them", "Keep them", MessageBoxIcon.Question, PreferNo: true))
            {
                if (Program.Closed) return; // the app closed with the question open: that is no answer

                General.Set(OldCopiesKept, These);
                SaveSettings();
                return;
            }

            List<string> Left = new List<string>();

            foreach (FileInfo Each in Found)
                try
                {
                    AllowReplacing(Each.FullName);
                    Each.Delete();
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Could not delete {Each.Name}: {x.Message}");
                    Left.Add($"{Each.Name}: {x.Message}");
                }

            if (Left.Count > 0) MessageBox.Show($"Not deleted:\n\n{string.Join("\n", Left)}\n\nYou are asked again the next time the app starts.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        #endregion

        /// <summary>With none yet: the most recently used account that is signed in (imported accounts have no cookie until their owner signs in).</summary>
        private static void PickValidAccount() => AnySignedIn ??= AccountsSnapshot().Where(Each => !Each.NeedsLogin).MaxBy(Each => Each.LastUse);

        /// <summary>
        /// Turns the bytes of an account file (this app's or the original's) into its JSON text.
        /// Asks for the password if the file is password-locked and returns null if that prompt is cancelled.
        /// </summary>
        internal static string DecodeAccountFile(byte[] Data, string PasswordPrompt)
        {
            if (Cryptography.IsPasswordLocked(Data))
                while (true)
                {
                    string Password = InputDialog.Ask(PasswordPrompt, MessageBox.DefaultCaption, Kind: InputKind.Password, AcceptLabel: "Unlock");

                    if (Password == null) return null;

                    try { return Encoding.UTF8.GetString(Cryptography.Unlock(Data, CryptoHash.Hash(Password))); }
                    catch (Exception x) { MessageBox.Show($"Incorrect Password!\n\n{x.Message}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }

            if (AppLock.IsLocked(Data) && (Data = AppLock.AskAndOpen(Data, "This account file is locked with an app password.\nEnter it to read the account list. The password is not kept.")) == null) return null;

            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Data, Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException)
            {
                if (Data[0] != (byte)'[') throw; // not plain JSON either (the "NoEncryption" option), so it really is unreadable

                return Encoding.UTF8.GetString(Data);
            }
        }

        /// <summary>
        /// Asks for the password of a file locked by an older version until it opens. Returns null if the prompt is cancelled, and null with a
        /// Problem when what is in it can't be read: then no password helps.
        /// </summary>
        private static List<Account> UnlockLegacyFile(byte[] Data, out string Problem)
        {
            Problem = null;

            while (true)
            {
                string Password = InputDialog.Ask("This account file was password-locked by an older version.\nEnter its password once to convert it.", MessageBox.DefaultCaption, Kind: InputKind.Password, AcceptLabel: "Unlock");

                if (Password == null) return null;

                byte[] Json = null;

                if (Password.Length >= 4)
                    try { Json = Cryptography.Unlock(Data, CryptoHash.Hash(Password)); }
                    catch (Exception x) { Program.Logger.Warn($"A password-locked account file did not open: {x.GetType().Name}"); }

                if (Json != null) return ReadJson(Json, out Problem);

                MessageBox.Show("Incorrect Password!\n\n" + (Password.Length < 4 ? "Your password must contain 4 or more characters." : "The file did not open with it. If you are sure that it is right, the file is damaged."),
                    MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static readonly System.Threading.Timer SaveTimer = new System.Threading.Timer(_ => SaveInBackground());
        private static int SavePending;
        private const int SaveDelayMs = 250, SaveRetryMs = 60000;

        private const int MostSaveDelayMs = 2000, StartUpMs = 2000;
        private static long WaitingSince; // Environment.TickCount64 when the first change that is not written yet asked for a save

        /// <summary>
        /// Asks for a save and returns at once. A moment later everything is written in one go, however many asked. Any thread, also
        /// one that holds the list's or an account's lock, so this never waits for a save that is being written.
        /// </summary>
        /// <param name="AtOnce">Also in the app's first seconds, when many things ask that change nothing.</param>
        /// <param name="EvenEmpty">Also an empty list: the last account was removed. Otherwise one is never written, as it can mean the accounts did not load.</param>
        public static void RequestSave(bool AtOnce = false, bool EvenEmpty = false)
        {
            if (!EvenEmpty && !(ListedAccounts?.Count > 0)) return;

            long Now = Environment.TickCount64;

            if (Interlocked.Exchange(ref SavePending, 1) == 0) Volatile.Write(ref WaitingSince, Now);

            // Each request puts the save off a little, so a burst becomes one save, but requests that never end can't put it off for ever
            long Due = Math.Min(Now + SaveDelayMs, Volatile.Read(ref WaitingSince) + MostSaveDelayMs);

            if (!AtOnce) Due = Math.Max(Due, AppStarted + StartUpMs);

            SaveTimer.Change(Math.Max(0, Due - Now), Timeout.Infinite);
        }

        /// <summary>The timer's save. While another is still being written (a disk can hang) it comes back later instead of holding a thread for every request.</summary>
        private static void SaveInBackground()
        {
            if (!Monitor.TryEnter(saveLock)) { SaveTimer.Change(SaveDelayMs, Timeout.Infinite); return; }

            try { FlushAccounts(); }
            finally { Monitor.Exit(saveLock); }
        }

        /// <summary>Writes any pending changes to disk right now, on the calling thread, or waits for the thread that is already writing them.</summary>
        public static void FlushAccounts()
        {
            lock (saveLock)
            {
                if (Interlocked.Exchange(ref SavePending, 0) == 0) return;

                try
                {
                    WriteAccounts();

                    if (SavingBlocked) SaveProblems.Failed(SaveProblems.Accounts, "The account file could not be read when the app started, so it is not overwritten. Restore a backup in Settings.");
                    else SaveProblems.Saved(SaveProblems.Accounts);
                }
                catch (Exception x)
                {
                    Volatile.Write(ref WaitingSince, Environment.TickCount64); // the wait begins anew, or every request from now on would try at once

                    if (Interlocked.Exchange(ref SavePending, 1) == 0) SaveTimer.Change(SaveRetryMs, Timeout.Infinite); // or with the next save (which may have been asked for already) or on exit

                    Program.Logger.Error($"Failed to save accounts: {(SaveProblems.Has(SaveProblems.Accounts) ? $"{x.GetType()}: {x.Message}" : x)}");
                    SaveProblems.Failed(SaveProblems.Accounts, x.Message, () => { RequestSave(true, true); FlushAccounts(); });
                }
            }
        }

        /// <summary>The app is about to close: saves, and when that fails asks whether to close all the same. False: stay open. Interface thread.</summary>
        internal static bool MayClose()
        {
            FlushAccounts();

            if (SavingBlocked || !SaveProblems.Has(SaveProblems.Accounts)) return true;

            if (OnlyBackupFailed)
                return MessageBox.Ask("Your accounts are saved, but accounts you removed are still in the backup file, which could not be written. They can still be signed in to from there until the backup is next renewed.\n\nThe reason is shown at the top of the window.",
                    MessageBox.DefaultCaption, "Close the app now?", "Close anyway", "Keep it open", MessageBoxIcon.Warning);

            return MessageBox.Ask("Your accounts could not be saved. What changed since the last save, such as added accounts and renewed sign-ins, is lost if the app closes now.\n\nThe reason is shown at the top of the window.",
                MessageBox.DefaultCaption, "Close without saving?", "Close anyway", "Keep it open", MessageBoxIcon.Warning);
        }

        /// <summary>A hash of the accounts as last written, so a save with nothing changed skips the encrypt and the disk write.</summary>
        private static byte[] LastWrittenHash;
        private static bool LastWrittenEncrypted;

        /// <summary>The accounts as UTF-8 JSON, written straight to bytes: the text JsonConvert.SerializeObject gives, without a string copy first.</summary>
        private static byte[] SerializeAccounts(Account[] Snapshot)
        {
            using MemoryStream Buffer = new MemoryStream();

            using (StreamWriter Writer = new StreamWriter(Buffer, new UTF8Encoding(false), 16384, leaveOpen: true))
                JsonSerializer.CreateDefault().Serialize(Writer, Snapshot);

            // Windows takes about eight times as long to encrypt a length that is under 8 past a multiple of 16 (71 ms instead of 8 for 1000 accounts).
            // Spaces after the JSON mean nothing to whatever reads it.
            if (Buffer.Length % 16 < 8) Buffer.Write("        "u8);

            return Buffer.ToArray();
        }

        /// <summary>Every account, cookies included, as UTF-8 JSON. Any thread.</summary>
        internal static byte[] AccountsAsJson(out int Count)
        {
            for (int Attempt = 0; ; Attempt++) // an account can be edited by the UI while we serialize; just take another snapshot
                try
                {
                    Account[] Snapshot = AccountsSnapshot(); // never a list that is halfway through a removal or an undo

                    Count = Snapshot.Length;

                    return SerializeAccounts(Snapshot);
                }
                catch (Exception x) when ((x is InvalidOperationException || x is ArgumentException) && Attempt < 5) { Thread.Sleep(15); }
        }

        internal static bool SavingIsBlocked => SavingBlocked;

        /// <summary>Accounts came from a backup, so the file that could not be read may be replaced.</summary>
        internal static void AllowSaving()
        {
            KeepBackupOnce |= SavingBlocked; // of a file without a copy one is made first, see MainNotKept
            SavingBlocked = false;
        }

        private static bool KeepBackupOnce; // the next save must not copy the file that could not be read over a good .backup

        private static void WriteAccounts() // under saveLock
        {
            if (SavingBlocked)
            {
                RefreshBackup = false; // what was removed was never on disk, and the backup may be all there is

                Program.Logger.Warn("Not saving accounts: the account file could not be read this session");
                return;
            }

            // Taken before the list is read: a removal while this save runs asks again, and must not have its request
            // used up by a backup that still holds the removed account. Kept for the next try when this one fails.
            bool WithBackup = RefreshBackup;

            RefreshBackup = false;

            try { WriteFiles(WithBackup); }
            catch { if (WithBackup) RefreshBackup = true; throw; } // not "|=": that could undo a request made at this very moment
        }

        private static void WriteFiles(bool WithBackup) // under saveLock
        {
            OnlyBackupFailed = false;

            byte[] SaveData = AccountsAsJson(out int Count);

            bool Encrypt = AppLock.On || !PlainAllowed || !File.Exists(NoEncryptionMarker);

            byte[] Hash = SHA256.HashData(SaveData);
            FileInfo Current = new FileInfo(SaveFilePath);

            // Nothing changed since the last write (launches, token fetches and refreshes ask for saves that often change nothing)
            bool Unchanged = LastWrittenHash != null && Current.Exists && Current.Length > 0 && Hash.AsSpan().SequenceEqual(LastWrittenHash) && Encrypt == LastWrittenEncrypted;

            if (Unchanged && !WithBackup) return;

            byte[] Output;

            // CurrentUser: only this Windows user can decrypt it (LocalMachine, used before, let every user of the PC do so).
            // Files saved the old way still load: Unprotect reads both.
            if (Encrypt)
                Output = AppLock.Wrap(ProtectedData.Protect(SaveData, Entropy, DataProtectionScope.CurrentUser)); // the app password goes around it, if there is one
            else
                Output = SaveData;

            FileInfo Backup = new FileInfo(BackupPath);

            // A backup with accounts that were not loaded is kept under another name first: from now on this list takes its place. When that can't
            // be done nothing is saved, and the reason is shown: at the next start nobody would know any more that the backup had something else in it
            if (BackupNotKept && !BackupTriedNow)
                try
                {
                    if (Backup.Exists && Backup.Length > 0) Keep(BackupPath);

                    BackupNotKept = false;
                }
                catch (UnauthorizedAccessException x)
                {
                    // Not a reason to save nothing for ever: what may not be moved can't be replaced either. It is left alone, and tried again later
                    if (BackupFailedAt == null)
                        Ui.Post(() => MessageBox.Show($"Windows does not let the app open or move {Backup.Name}, a backup of an account list from before. It is left as it is, so your accounts have no new backup.\n\nIf you need what is in it, copy it to another folder. If not, delete it.",
                            MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning));

                    BackupFailedAt = Environment.TickCount64;
                    Program.Logger.Warn($"{Backup.Name} was not loaded and can't be kept under another name, so it stays as it is: {x.Message}");
                }

            string BackupPart = BackupPath + ".tmp", TempPath = SaveFilePath + ".tmp";

            // Now and then the file as it was goes to the backup, before it is replaced
            if (!WithBackup && !KeepBackupOnce && !BackupNotKept && !BackupTriedNow && Current.Exists && Current.Length > 0 && (!Backup.Exists || (DateTime.UtcNow - Backup.LastWriteTimeUtc).Duration() > TimeSpan.FromHours(8))
                && !(Encrypt && IsPlainJson(SaveFilePath))) // no plain copy beside an encrypted file
                try
                {
                    WriteRestricted(BackupPart, File.ReadAllBytes(SaveFilePath));
                    MoveOver(BackupPart, BackupPath); // in one step, like the account file below
                    BackupFailedAt = null;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) // no reason not to save them
                {
                    Program.Logger.Warn($"The backup of the accounts could not be renewed: {x.Message}");
                    BackupFailedAt = Environment.TickCount64;
                    DeleteQuietly(BackupPart); // it would outlive accounts that are removed, and takes room on a full disk
                }

            if (!Unchanged)
            {
                // Write to a temporary file and swap it in, so a crash or power cut mid-write can never leave a half-written account file.
                WriteRestricted(TempPath, Output);

                if (MainNotKept && Current.Exists && Current.Length > 0)
                {
                    string Kept = Path.GetFileName(Keep(SaveFilePath)); // when that fails nothing is saved, and the reason is shown

                    Program.Logger.Warn($"The account file that could not be opened at the start is kept as {Kept}");
                    Ui.Post(() => MessageBox.Show($"Your account file could not be opened when the app started, so your list came from a backup. That file is kept as {Kept}. It may be newer than the backup.\n\nIf accounts are missing from your list, close the app, give {Path.GetFileName(SaveFilePath)} another name, and rename {Kept} to {Path.GetFileName(SaveFilePath)}.",
                        MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }

                MainNotKept = false;

                MoveOver(TempPath, SaveFilePath); // the moved file keeps the temporary file's owner-only permissions
                KeepBackupOnce = false;

                LastWrittenHash = Hash;
                LastWrittenEncrypted = Encrypt;
            }

            if (!WithBackup || BackupNotKept) return;

            // Accounts that were removed must not live on in the backup; with no accounts left there is nothing to back up.
            // After the account file: a backup that can't be written must not keep every later change from being saved.
            try
            {
                if (Count > 0)
                {
                    WriteRestricted(TempPath, Output); // swapped in as well: a kill halfway leaves the old backup, not half of one
                    MoveOver(TempPath, BackupPath);
                }
                else
                {
                    AllowReplacing(BackupPath);
                    File.Delete(BackupPath);
                }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { OnlyBackupFailed = true; throw new IOException($"The accounts are saved, but what was removed is still in the backup. {x.Message}", x); }

            DeleteQuietly(BackupPart);
        }

        /// <summary>Puts a finished file in the place of another, in one step. A scanner that has one of them open for a moment is waited out.</summary>
        private static void MoveOver(string From, string To)
        {
            for (int Left = 3; ; Left--)
                try
                {
                    AllowReplacing(To);
                    File.Move(From, To, true);
                    return;
                }
                catch (Exception x) when ((x is IOException && !(x is FileNotFoundException) || x is UnauthorizedAccessException) && Left > 0) { Thread.Sleep(100); }
        }

        private static void DeleteQuietly(string Path)
        {
            try { File.Delete(Path); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"A file that is not needed could not be deleted: {x.Message}"); }
        }

        /// <summary>Windows refuses to replace a read-only or hidden file (a copy from a CD or a backup is often read-only), and then nothing would be saved any more.</summary>
        internal static void AllowReplacing(string Path)
        {
            if (File.Exists(Path) && (File.GetAttributes(Path) & (FileAttributes.ReadOnly | FileAttributes.Hidden)) != 0) File.SetAttributes(Path, FileAttributes.Normal);
        }

        /// <summary>Writes a file that only this Windows user can open. See <see cref="WriteToDisk"/>.</summary>
        internal static void WriteRestricted(string Path, byte[] Data) => WriteToDisk(Path, Data, true);

        /// <summary>
        /// Writes a file and returns once the disk itself has it: a file that is moved into place while its contents are still in a
        /// cache is full of zeros after a power cut. (A few milliseconds more.) When it goes wrong no half a file is left, which
        /// could hold the room the next try needs.
        /// </summary>
        internal static void WriteToDisk(string Path, byte[] Data, bool Restricted)
        {
            AllowReplacing(Path);

            using FileStream Stream = Restricted ? CreateRestricted(Path) : new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Delete, 1);

            try
            {
                Stream.Write(Data, 0, Data.Length);
                Stream.Flush(true);
            }
            catch
            {
                DeleteQuietly(Path); // goes as soon as it is closed
                throw;
            }
        }

        /// <summary>A new file that has its permissions from its first moment. Never one that is there already: whoever made that could still open it.</summary>
        private static FileStream CreateRestricted(string Path)
        {
            File.Delete(Path);

            try { return new FileInfo(Path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Delete, FileShare.Delete, 1, FileOptions.None, OnlyMe()); }
            catch (Exception x)
            {
                if (File.Exists(Path)) throw; // somebody was faster

                Program.Logger.Warn($"{System.IO.Path.GetFileName(Path)} could not be created with its own permissions: {x.Message}"); // some drives have none

                FileStream Stream = new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 1);

                RestrictToCurrentUser(Path);

                return Stream;
            }
        }

        private static bool IsPlainJson(string Path)
        {
            try
            {
                using FileStream Stream = File.OpenRead(Path);

                int First;

                do First = Stream.ReadByte();
                while (First == 0xEF || First == 0xBB || First == 0xBF || First == ' ' || First == '\t' || First == '\r' || First == '\n'); // an editor's mark in front, or blanks

                return First == '[' || First == '{';
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return false; }
        }

        /// <summary>
        /// Lets only this Windows user (and the system, for backup programs) open the file, instead of whatever the folder
        /// allows, which for folders like C:\RAM is every user of the PC. Best effort: some drives (FAT32, network shares) have no permissions.
        /// </summary>
        internal static void RestrictToCurrentUser(string Path)
        {
            try
            {
                new FileInfo(Path).SetAccessControl(OnlyMe());
            }
            catch (Exception x) { Program.Logger.Warn($"Could not limit who can read {Path}: {x.Message}"); }
        }

        private static FileSecurity OnlyMe()
        {
            using WindowsIdentity Me = WindowsIdentity.GetCurrent(); // it holds a handle, one for every save
            FileSecurity Security = new FileSecurity();

            Security.SetAccessRuleProtection(true, false); // drop the permissions inherited from the folder
            Security.AddAccessRule(new FileSystemAccessRule(Me.User, FileSystemRights.FullControl, AccessControlType.Allow));
            Security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));

            return Security;
        }
    }
}
