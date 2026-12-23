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
        private readonly static string SaveFilePath = Path.Combine(Program.DataFolder, "AccountData.json");
        private readonly static object saveLock = new object();

        /// <summary>Saving everything unencrypted, for people who asked for it by creating this file next to the app.</summary>
        private static string NoEncryptionMarker => Path.Combine(Program.DataFolder, "NoEncryption.IUnderstandTheRisks.iautamor");

        /// <summary>
        /// The account file exists but could not be read (for example it belongs to another Windows user). Nothing is saved
        /// this session, so the file is never replaced by an empty or different list.
        /// </summary>
        private static bool SavingBlocked;

        /// <summary>The next save also rewrites the backup, so accounts that were just removed don't stay in it.</summary>
        private static volatile bool RefreshBackup;

        private static readonly byte[] Entropy = new byte[] { 0x52, 0x4f, 0x42, 0x4c, 0x4f, 0x58, 0x20, 0x41, 0x43, 0x43, 0x4f, 0x55, 0x4e, 0x54, 0x20, 0x4d, 0x41, 0x4e, 0x41, 0x47, 0x45, 0x52, 0x20, 0x7c, 0x20, 0x3a, 0x29, 0x20, 0x7c, 0x20, 0x42, 0x52, 0x4f, 0x55, 0x47, 0x48, 0x54, 0x20, 0x54, 0x4f, 0x20, 0x59, 0x4f, 0x55, 0x20, 0x42, 0x55, 0x59, 0x20, 0x69, 0x63, 0x33, 0x77, 0x30, 0x6c, 0x66 };

        /// <summary>Reads the account file. Returns false only when the file needs a password and the prompt was cancelled.</summary>
        private static bool LoadAccounts()
        {
            bool EnteredPassword = false, WasPlaintext = false;

            if (File.Exists(NoEncryptionMarker))
            {
                Program.Logger.Warn("Account encryption is turned off by NoEncryption.IUnderstandTheRisks.iautamor");

                MessageBox.Show($"Your accounts are being saved WITHOUT encryption, because this file exists:\n\n{NoEncryptionMarker}\n\nAnything that can read the folder can take your accounts. Delete that file and restart to turn encryption back on.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            byte[] Data = File.Exists(SaveFilePath) ? File.ReadAllBytes(SaveFilePath) : Array.Empty<byte>();

            if (Data.Length > 0)
            {
                if (Cryptography.IsPasswordLocked(Data))
                {
                    // Password locking was removed. A file locked by an older version is unlocked one last time and converted below.
                    AccountsList = UnlockLegacyFile(Data);

                    if (AccountsList == null) return false; // the unlock prompt was cancelled

                    EnteredPassword = true;
                }
                else
                    try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(ProtectedData.Unprotect(Data, Entropy, DataProtectionScope.CurrentUser))); }
                    catch (CryptographicException e)
                    {
                        try
                        {
                            AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Data));
                            WasPlaintext = AccountsList != null;
                        }
                        catch
                        {
                            KeptCopyNow = true;
                            File.WriteAllBytes(SaveFilePath + ".bak", Data);
                            RestrictToCurrentUser(SaveFilePath + ".bak");

                            SavingBlocked = true;

                            MessageBox.Show($"Failed to load accounts!\nA backup file was created in case the data can be recovered.\n\nThe file may be damaged, or it was saved by a different Windows user (only the Windows user who saved it can open it). Until it loads, nothing is saved, so it is not overwritten.\n\n{e.Message}");
                        }
                    }
            }

            AccountsList ??= new List<Account>();

            if (AccountsList.Count == 0) KeptCopyNow = true; // the file is missing or empty: a copy may be all there is

            if (!EnteredPassword && AccountsList.Count == 0 && File.Exists($"{SaveFilePath}.backup") && File.ReadAllBytes($"{SaveFilePath}.backup") is byte[] BackupData && BackupData.Length > 0)
            {
                KeepBackupOnce = true; // whatever is in the account file now, it isn't worth replacing this backup with

                if (Cryptography.IsPasswordLocked(BackupData) && MessageBox.Show("The existing backup file is password-locked, would you like to attempt to load it?", "Flam's Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    if (File.Exists(SaveFilePath))
                    {
                        KeptCopyNow = true;

                        if (File.Exists($"{SaveFilePath}.old")) File.Delete($"{SaveFilePath}.old");

                        File.Move(SaveFilePath, $"{SaveFilePath}.old");
                    }

                    File.Move($"{SaveFilePath}.backup", SaveFilePath);

                    return LoadAccounts();
                }

                if (MessageBox.Show("No accounts were loaded but there is a backup file, would you like to load the backup file?", "Flam's Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) == DialogResult.Yes)
                {
                    try
                    {
                        string Decoded = Encoding.UTF8.GetString(ProtectedData.Unprotect(BackupData, Entropy, DataProtectionScope.CurrentUser));

                        AccountsList = JsonConvert.DeserializeObject<List<Account>>(Decoded);
                        SavingBlocked = false; // the backup is good, so saving over the unreadable file is what the user asked for
                    }
                    catch
                    {
                        try
                        {
                            AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(BackupData));
                            WasPlaintext = AccountsList != null;
                            SavingBlocked = false;
                        }
                        catch { MessageBox.Show("Failed to load backup file!", "Flam's Account Manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Error); }
                    }

                    AccountsList ??= new List<Account>();
                }
            }

            RaiseAccountsChanged();

            if (EnteredPassword)
            {
                // Keep the locked original, then rewrite the file with the standard Windows (DPAPI) protection.
                KeptCopyNow = true;

                try
                {
                    File.Copy(SaveFilePath, $"{SaveFilePath}.password-locked", true);
                    RestrictToCurrentUser($"{SaveFilePath}.password-locked");
                }
                catch (Exception x) { Program.Logger.Error($"Could not keep a copy of the password-locked file: {x.Message}"); }

                SaveAccounts(true, true);
                FlushAccounts();
            }
            else if (WasPlaintext && !File.Exists(NoEncryptionMarker))
            {
                // An unencrypted account file is either left over from the "NoEncryption" option or was put there by someone else
                Program.Logger.Warn("AccountData.json was not encrypted; encrypting it now");

                MessageBox.Show("Your account file was not encrypted, so it has been encrypted now.\n\nIf you did not save it that way yourself, check the account list: another program may have replaced it.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);

                SaveWithBackup(); // the backup may be a plain copy too
            }

            // Files saved by older versions were readable by every program of every Windows user on this PC that could open the folder
            foreach (string Copy in OldCopies.Append(SaveFilePath).Append($"{SaveFilePath}.backup"))
                if (File.Exists(Copy)) RestrictToCurrentUser(Copy);

            PickValidAccount();

            return true;
        }

        #region Old copies

        // What LoadAccounts keeps when it converts, can't read or moves aside an account file. Nothing reads them again
        private static readonly string[] OldCopies = { $"{SaveFilePath}.password-locked", $"{SaveFilePath}.bak", $"{SaveFilePath}.old" };
        private const string OldCopiesKept = "OldAccountCopiesKept";
        private static bool KeptCopyNow; // made, or perhaps needed, in this session: whether all is well shows at the next start

        /// <summary>
        /// Asks whether to delete old copies of the account file, which can still sign in to accounts that were removed since.
        /// Only when the accounts loaded without trouble, and once: again only when there are other copies. Interface thread.
        /// </summary>
        internal static void OfferToDeleteOldCopies()
        {
            if (KeptCopyNow || SavingBlocked || AccountsList.Count == 0) return;

            FileInfo[] Found = OldCopies.Select(Each => new FileInfo(Each)).Where(Each => Each.Exists).ToArray();
            string These = string.Join("|", Found.Select(Each => $"{Each.Extension}:{Each.Length}:{Each.LastWriteTimeUtc.Ticks}"));

            if (Found.Length == 0 || General.Get(OldCopiesKept) == These) return;

            KeptCopyNow = true; // not twice while this is open

            int Accounts = AccountsList.Count;
            string Names = string.Join("\n", Found.Select(Each => $"{Each.Name}  ({Each.LastWriteTime:d})"));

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
        private static void PickValidAccount() => LastValidAccount ??= AccountsSnapshot().Where(Each => !Each.NeedsLogin).MaxBy(Each => Each.LastUse);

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

                    try { return Encoding.UTF8.GetString(Cryptography.Decrypt(Data, CryptoHash.Hash(Password))); }
                    catch (Exception x) { MessageBox.Show($"Incorrect Password!\n\n{x.Message}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }

            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Data, Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException)
            {
                if (Data[0] != (byte)'[') throw; // not plain JSON either (the "NoEncryption" option), so it really is unreadable

                return Encoding.UTF8.GetString(Data);
            }
        }

        /// <summary>Asks for the password of a file locked by an older version until it opens. Returns null if the prompt is cancelled.</summary>
        private static List<Account> UnlockLegacyFile(byte[] Data)
        {
            while (true)
            {
                string Password = InputDialog.Ask("This account file was password-locked by an older version.\nEnter its password once to convert it.", MessageBox.DefaultCaption, Kind: InputKind.Password, AcceptLabel: "Unlock");

                if (Password == null) return null;

                try
                {
                    if (Password.Length < 4) throw new Exception("Your password must contain 4 or more characters");

                    return JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Cryptography.Decrypt(Data, CryptoHash.Hash(Password)))) ?? new List<Account>();
                }
                catch (Exception x)
                {
                    MessageBox.Show($"Incorrect Password!\n\n{x.Message}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private static readonly System.Threading.Timer SaveTimer = new System.Threading.Timer(_ => FlushAccounts());
        private static int SavePending;
        private const int SaveDelayMs = 250, SaveRetryMs = 60000;

        /// <summary>
        /// Asks for the accounts to be saved. This returns immediately: the write happens on a background
        /// thread a moment later, and a burst of requests (importing 50 cookies, editing several fields)
        /// collapses into a single write. Call <see cref="FlushAccounts"/> when the file must be on disk now.
        /// </summary>
        public static void SaveAccounts(bool BypassRateLimit = false, bool BypassCountCheck = false)
        {
            if (!BypassCountCheck && (AccountsList == null || AccountsList.Count == 0)) return;

            // A save asked for in the first 2 seconds, while start-up is still settling, waits until they have passed
            // instead of being dropped (a change made then was otherwise lost unless something else saved later).
            int Delay = SaveDelayMs;

            if (!BypassRateLimit) Delay = Math.Max(Delay, (int)Math.Ceiling(2000 - (DateTime.Now - startTime).TotalMilliseconds));

            Interlocked.Exchange(ref SavePending, 1);
            SaveTimer.Change(Delay, Timeout.Infinite); // without saveLock: that is held for as long as a save takes, and this is often the interface thread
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
                    if (Interlocked.Exchange(ref SavePending, 1) == 0) SaveTimer.Change(SaveRetryMs, Timeout.Infinite); // or with the next save (which may have been asked for already) or on exit

                    Program.Logger.Error($"Failed to save accounts: {x}");
                    SaveProblems.Failed(SaveProblems.Accounts, x.Message, () => { SaveAccounts(true, true); FlushAccounts(); });
                }
            }
        }

        /// <summary>The app is about to close: saves, and when that fails asks whether to close all the same. False: stay open. Interface thread.</summary>
        internal static bool MayClose()
        {
            FlushAccounts();

            return SavingBlocked || !SaveProblems.Has(SaveProblems.Accounts) || MessageBox.Ask("Your accounts could not be saved. What changed since the last save, such as added accounts and renewed sign-ins, is lost if the app closes now.\n\nThe reason is shown at the top of the window.",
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

        /// <summary>Accounts came from a backup, so the file that could not be read (kept as .bak) may be replaced.</summary>
        internal static void AllowSaving()
        {
            KeepBackupOnce |= SavingBlocked;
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
            byte[] SaveData = AccountsAsJson(out int Count);

            bool Encrypt = !File.Exists(NoEncryptionMarker);

            byte[] Hash = SHA256.HashData(SaveData);
            FileInfo Current = new FileInfo(SaveFilePath);

            // Nothing changed since the last write (launches, token fetches and refreshes ask for saves that often change nothing)
            if (!WithBackup && LastWrittenHash != null && Current.Exists && Current.Length > 0 && Hash.AsSpan().SequenceEqual(LastWrittenHash) && Encrypt == LastWrittenEncrypted)
                return;

            byte[] Output;

            // CurrentUser: only this Windows user can decrypt it (LocalMachine, used before, let every user of the PC do so).
            // Files saved the old way still load: Unprotect reads both.
            if (Encrypt)
                Output = ProtectedData.Protect(SaveData, Entropy, DataProtectionScope.CurrentUser);
            else
                Output = SaveData;

            FileInfo Backup = new FileInfo($"{SaveFilePath}.backup");

            if (!WithBackup && !KeepBackupOnce && Current.Exists && Current.Length > 0 && (!Backup.Exists || (DateTime.Now - Backup.LastWriteTime).TotalHours > 8) && !(Encrypt && IsPlainJson(Current.FullName)))
            {
                try
                {
                    AllowReplacing(Backup.FullName);
                    File.Copy(Current.FullName, Backup.FullName, true);
                    RestrictToCurrentUser(Backup.FullName);
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"The backup of the accounts could not be renewed: {x.Message}"); } // the accounts themselves are saved all the same
            }

            // Write to a temporary file and swap it in, so a crash or power cut mid-write can never leave a half-written account file.
            string TempPath = $"{SaveFilePath}.tmp";

            WriteRestricted(TempPath, Output);

            AllowReplacing(SaveFilePath);
            File.Move(TempPath, SaveFilePath, true); // the moved file keeps the temporary file's owner-only permissions
            KeepBackupOnce = false;

            LastWrittenHash = Hash;
            LastWrittenEncrypted = Encrypt;

            if (!WithBackup) return;

            // Accounts that were removed must not live on in the backup; with no accounts left there is nothing to back up.
            // After the account file: a backup that can't be written must not keep every later change from being saved.
            AllowReplacing(Backup.FullName);

            if (Count > 0)
            {
                WriteRestricted(TempPath, Output); // swapped in as well: a kill halfway leaves the old backup, not half of one
                File.Move(TempPath, Backup.FullName, true);
            }
            else Backup.Delete();
        }

        /// <summary>Windows refuses to replace a read-only or hidden file (a copy from a CD or a backup is often read-only), and then nothing would be saved any more.</summary>
        internal static void AllowReplacing(string Path)
        {
            if (File.Exists(Path) && (File.GetAttributes(Path) & (FileAttributes.ReadOnly | FileAttributes.Hidden)) != 0) File.SetAttributes(Path, FileAttributes.Normal);
        }

        internal static void WriteRestricted(string Path, byte[] Data)
        {
            AllowReplacing(Path);

            using (var Stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                RestrictToCurrentUser(Path); // while it is empty and nobody else can open it, so its contents are never there for others
                Stream.Write(Data, 0, Data.Length);
            }
        }

        private static bool IsPlainJson(string Path)
        {
            try
            {
                using FileStream Stream = File.OpenRead(Path);

                int First = Stream.ReadByte();

                return First == '[' || First == '{';
            }
            catch (IOException) { return false; }
        }

        /// <summary>
        /// Lets only this Windows user (and the system, for backup programs) open the file, instead of whatever the folder
        /// allows, which for folders like C:\RAM is every user of the PC. Best effort: some drives (FAT32, network shares) have no permissions.
        /// </summary>
        internal static void RestrictToCurrentUser(string Path)
        {
            try
            {
                using WindowsIdentity Me = WindowsIdentity.GetCurrent(); // it holds a handle, one for every save
                FileSecurity Security = new FileSecurity();

                Security.SetAccessRuleProtection(true, false); // drop the permissions inherited from the folder
                Security.AddAccessRule(new FileSystemAccessRule(Me.User, FileSystemRights.FullControl, AccessControlType.Allow));
                Security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));

                new FileInfo(Path).SetAccessControl(Security);
            }
            catch (Exception x) { Program.Logger.Warn($"Could not limit who can read {Path}: {x.Message}"); }
        }
    }
}
