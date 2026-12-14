using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using Sodium;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager
{
    // Reading and writing AccountData.json.
    public sealed partial class AccountManager
    {
        private readonly static string SaveFilePath = Path.Combine(Environment.CurrentDirectory, "AccountData.json");
        private readonly static object saveLock = new object();

        private static readonly byte[] Entropy = new byte[] { 0x52, 0x4f, 0x42, 0x4c, 0x4f, 0x58, 0x20, 0x41, 0x43, 0x43, 0x4f, 0x55, 0x4e, 0x54, 0x20, 0x4d, 0x41, 0x4e, 0x41, 0x47, 0x45, 0x52, 0x20, 0x7c, 0x20, 0x3a, 0x29, 0x20, 0x7c, 0x20, 0x42, 0x52, 0x4f, 0x55, 0x47, 0x48, 0x54, 0x20, 0x54, 0x4f, 0x20, 0x59, 0x4f, 0x55, 0x20, 0x42, 0x55, 0x59, 0x20, 0x69, 0x63, 0x33, 0x77, 0x30, 0x6c, 0x66 };

        /// <summary>Reads the account file. Returns false only when the file needs a password and the prompt was cancelled.</summary>
        private static bool LoadAccounts()
        {
            bool EnteredPassword = false;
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
                        try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Data)); }
                        catch
                        {
                            File.WriteAllBytes(SaveFilePath + ".bak", Data);

                            MessageBox.Show($"Failed to load accounts!\nA backup file was created in case the data can be recovered.\n\n{e.Message}");
                        }
                    }
            }

            AccountsList ??= new List<Account>();

            if (!EnteredPassword && AccountsList.Count == 0 && File.Exists($"{SaveFilePath}.backup") && File.ReadAllBytes($"{SaveFilePath}.backup") is byte[] BackupData && BackupData.Length > 0)
            {
                if (Cryptography.IsPasswordLocked(BackupData) && MessageBox.Show("The existing backup file is password-locked, would you like to attempt to load it?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    if (File.Exists(SaveFilePath))
                    {
                        if (File.Exists($"{SaveFilePath}.old")) File.Delete($"{SaveFilePath}.old");

                        File.Move(SaveFilePath, $"{SaveFilePath}.old");
                    }

                    File.Move($"{SaveFilePath}.backup", SaveFilePath);

                    return LoadAccounts();
                }

                if (MessageBox.Show("No accounts were loaded but there is a backup file, would you like to load the backup file?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) == DialogResult.Yes)
                {
                    try
                    {
                        string Decoded = Encoding.UTF8.GetString(ProtectedData.Unprotect(BackupData, Entropy, DataProtectionScope.CurrentUser));

                        AccountsList = JsonConvert.DeserializeObject<List<Account>>(Decoded);
                    }
                    catch
                    {
                        try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(BackupData)); }
                        catch { MessageBox.Show("Failed to load backup file!", "Roblox Account Manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Error); }
                    }
                }
            }

            RaiseAccountsChanged();

            if (EnteredPassword)
            {
                // Keep the locked original, then rewrite the file with the standard Windows (DPAPI) protection.
                try { File.Copy(SaveFilePath, $"{SaveFilePath}.password-locked", true); } catch (Exception x) { Program.Logger.Error($"Could not keep a copy of the password-locked file: {x.Message}"); }

                SaveAccounts(true, true);
                FlushAccounts();
            }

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
            if ((!BypassRateLimit && (DateTime.Now - startTime).TotalSeconds < 2) || (!BypassCountCheck && (AccountsList == null || AccountsList.Count == 0))) return;

            Interlocked.Exchange(ref SavePending, 1);

            lock (saveLock)
            {
                SaveTimer ??= new System.Threading.Timer(_ => FlushAccounts(), null, Timeout.Infinite, Timeout.Infinite);
                SaveTimer.Change(SaveDelayMs, Timeout.Infinite);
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

        private static void WriteAccounts()
        {
            lock (saveLock)
            {
                string SaveData = null;

                for (int Attempt = 0; SaveData == null; Attempt++) // the list can be edited by the UI while we serialize; just take another snapshot
                    try { SaveData = JsonConvert.SerializeObject(AccountsList.ToArray()); }
                    catch (Exception x) when ((x is InvalidOperationException || x is ArgumentException) && Attempt < 5) { Thread.Sleep(15); }

                byte[] Output;

                if (File.Exists(Path.Combine(Environment.CurrentDirectory, "NoEncryption.IUnderstandTheRisks.iautamor")))
                    Output = Encoding.UTF8.GetBytes(SaveData);
                else
                    Output = ProtectedData.Protect(Encoding.UTF8.GetBytes(SaveData), Entropy, DataProtectionScope.LocalMachine);

                FileInfo Current = new FileInfo(SaveFilePath);
                FileInfo Backup = new FileInfo($"{SaveFilePath}.backup");

                if (Current.Exists && Current.Length > 0 && (!Backup.Exists || (DateTime.Now - Backup.LastWriteTime).TotalHours > 8))
                    File.Copy(Current.FullName, Backup.FullName, true);

                // Write to a temporary file and swap it in, so a crash or power cut mid-write can never leave a half-written account file.
                string TempPath = $"{SaveFilePath}.tmp";

                using (var Stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    Stream.Write(Output, 0, Output.Length);

                File.Move(TempPath, SaveFilePath, true);
            }
        }
    }
}
