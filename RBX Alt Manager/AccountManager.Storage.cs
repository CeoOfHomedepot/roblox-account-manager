using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using Sodium;
using System;
using System.Collections.Generic;
using System.IO;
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
        private static bool RefreshBackup;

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
                            File.WriteAllBytes(SaveFilePath + ".bak", Data);
                            RestrictToCurrentUser(SaveFilePath + ".bak");

                            SavingBlocked = true;

                            MessageBox.Show($"Failed to load accounts!\nA backup file was created in case the data can be recovered.\n\nThe file may be damaged, or it was saved by a different Windows user (only the Windows user who saved it can open it). Until it loads, nothing is saved, so it is not overwritten.\n\n{e.Message}");
                        }
                    }
            }

            AccountsList ??= new List<Account>();

            if (!EnteredPassword && AccountsList.Count == 0 && File.Exists($"{SaveFilePath}.backup") && File.ReadAllBytes($"{SaveFilePath}.backup") is byte[] BackupData && BackupData.Length > 0)
            {
                if (Cryptography.IsPasswordLocked(BackupData) && MessageBox.Show("The existing backup file is password-locked, would you like to attempt to load it?", "Flam's Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    if (File.Exists(SaveFilePath))
                    {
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

                RefreshBackup = true; // the backup may be a plain copy too
                SaveAccounts(true, true);
                FlushAccounts();
            }

            // Files saved by older versions were readable by every program of every Windows user on this PC that could open the folder
            foreach (string Copy in new[] { SaveFilePath, $"{SaveFilePath}.backup", $"{SaveFilePath}.password-locked", $"{SaveFilePath}.bak", $"{SaveFilePath}.old" })
                if (File.Exists(Copy)) RestrictToCurrentUser(Copy);

            // The most recently used account that is signed in (imported accounts have no cookie until their owner signs in).
            foreach (Account account in AccountsList)
                if (!account.NeedsLogin && (LastValidAccount == null || account.LastUse > LastValidAccount.LastUse))
                    LastValidAccount = account;

            return true;
        }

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

        private static System.Threading.Timer SaveTimer;
        private static int SavePending;
        private const int SaveDelayMs = 250;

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

            lock (saveLock)
            {
                SaveTimer ??= new System.Threading.Timer(_ => FlushAccounts(), null, Timeout.Infinite, Timeout.Infinite);
                SaveTimer.Change(Delay, Timeout.Infinite);
            }
        }

        /// <summary>Writes any pending changes to disk right now, on the calling thread.</summary>
        public static void FlushAccounts()
        {
            if (Interlocked.Exchange(ref SavePending, 0) == 0) return;

            try { WriteAccounts(); }
            catch (Exception x)
            {
                Interlocked.Exchange(ref SavePending, 1); // keep it pending so the next save or exit retries

                Program.Logger.Error($"Failed to save accounts: {x}");
            }
        }

        /// <summary>A hash of the accounts as last written, so a save with nothing changed skips the encrypt and the disk write.</summary>
        private static byte[] LastWrittenHash;
        private static bool LastWrittenEncrypted;

        /// <summary>The accounts as UTF-8 JSON, written straight to bytes: the same text JsonConvert.SerializeObject gave, without a string copy first.</summary>
        private static byte[] SerializeAccounts(Account[] Snapshot)
        {
            using MemoryStream Buffer = new MemoryStream();

            using (StreamWriter Writer = new StreamWriter(Buffer, new UTF8Encoding(false), 16384, leaveOpen: true))
                JsonSerializer.CreateDefault().Serialize(Writer, Snapshot);

            return Buffer.ToArray();
        }

        /// <summary>Every account, cookies included, as UTF-8 JSON. Any thread.</summary>
        internal static byte[] AccountsAsJson(out int Count)
        {
            for (int Attempt = 0; ; Attempt++) // the list can be edited by the UI while we serialize; just take another snapshot
                try
                {
                    Account[] Snapshot = AccountsList.ToArray();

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

        private static void WriteAccounts()
        {
            if (SavingBlocked)
            {
                Program.Logger.Warn("Not saving accounts: the account file could not be read this session");
                return;
            }

            lock (saveLock)
            {
                byte[] SaveData = AccountsAsJson(out _);

                bool Encrypt = !File.Exists(NoEncryptionMarker);

                byte[] Hash = SHA256.HashData(SaveData);
                FileInfo Current = new FileInfo(SaveFilePath);

                // Nothing changed since the last write (launches, token fetches and refreshes ask for saves that often change nothing)
                if (!RefreshBackup && LastWrittenHash != null && Current.Exists && Current.Length > 0 && Hash.AsSpan().SequenceEqual(LastWrittenHash) && Encrypt == LastWrittenEncrypted)
                    return;

                byte[] Output;

                // CurrentUser: only this Windows user can decrypt it (LocalMachine, used before, let every user of the PC do so).
                // Files saved the old way still load: Unprotect reads both.
                if (Encrypt)
                    Output = ProtectedData.Protect(SaveData, Entropy, DataProtectionScope.CurrentUser);
                else
                    Output = SaveData;

                FileInfo Backup = new FileInfo($"{SaveFilePath}.backup");

                if (RefreshBackup)
                {
                    RefreshBackup = false;

                    // Accounts that were removed must not live on in the backup; with no accounts left there is nothing to back up
                    if (AccountsList.Count == 0) { if (Backup.Exists) Backup.Delete(); }
                    else WriteRestricted(Backup.FullName, Output);
                }
                else if (!KeepBackupOnce && Current.Exists && Current.Length > 0 && (!Backup.Exists || (DateTime.Now - Backup.LastWriteTime).TotalHours > 8) && !(Encrypt && IsPlainJson(Current.FullName)))
                {
                    File.Copy(Current.FullName, Backup.FullName, true);
                    RestrictToCurrentUser(Backup.FullName);
                }

                // Write to a temporary file and swap it in, so a crash or power cut mid-write can never leave a half-written account file.
                string TempPath = $"{SaveFilePath}.tmp";

                WriteRestricted(TempPath, Output);

                File.Move(TempPath, SaveFilePath, true); // the moved file keeps the temporary file's owner-only permissions
                KeepBackupOnce = false;

                LastWrittenHash = Hash;
                LastWrittenEncrypted = Encrypt;
            }
        }

        private static void WriteRestricted(string Path, byte[] Data)
        {
            using (var Stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                Stream.Write(Data, 0, Data.Length);

            RestrictToCurrentUser(Path);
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
                FileSecurity Security = new FileSecurity();

                Security.SetAccessRuleProtection(true, false); // drop the permissions inherited from the folder
                Security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
                Security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));

                new FileInfo(Path).SetAccessControl(Security);
            }
            catch (Exception x) { Program.Logger.Warn($"Could not limit who can read {Path}: {x.Message}"); }
        }
    }
}
