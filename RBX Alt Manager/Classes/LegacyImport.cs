using Microsoft.Win32;
using Newtonsoft.Json;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Brings accounts over from an existing copy of the original Roblox Account Manager (ic3w0lf22/roblox-account-manager).
    ///
    /// Nothing happens without the user agreeing first: the PC is not even searched until they say yes.
    /// The account details are taken (username, user id, alias, description, group and custom fields) along with any
    /// saved password, which is only used to fill in the login form. Cookies are deliberately left behind, so every
    /// imported account has to be signed in to again by its owner (see <see cref="ReloginDialog"/>).
    /// </summary>
    internal static class LegacyImport
    {
        private const string DataFile = "AccountData.json";
        private const string OfferedSetting = "ImportOffered";
        private const string Caption = "Import accounts";

        private static readonly string[] ExeNames = { "Roblox Account Manager.exe", "RBX Alt Manager.exe" };

        private static bool Busy;

        /// <summary>
        /// The parts of an account that are copied. The original's file also holds SecurityToken (the cookie);
        /// it has no property here, so it is never read into an object, kept or written anywhere.
        /// </summary>
        private sealed class ImportedAccount
        {
            public string Username { get; set; }
            public long UserID { get; set; }
            public string Alias { get; set; }
            public string Description { get; set; }
            public string Password { get; set; }
            public string Group { get; set; }
            public Dictionary<string, string> Fields { get; set; }
        }

        /// <summary>On the very first start with an empty list, asks once whether to import. Declining leaves a clean slate.</summary>
        public static void OfferOnFirstRun()
        {
            if (AccountManager.AccountsList.Count > 0 || AccountManager.General.Get<bool>(OfferedSetting)) return;

            AccountManager.General.Set(OfferedSetting, "true");
            AccountManager.SaveSettings();

            _ = Run();
        }

        /// <summary>The whole flow: ask for permission, find the original, copy the details, offer to sign in. Call on the interface thread.</summary>
        public static async Task Run()
        {
            if (Busy) return;

            Busy = true;

            try
            {
                if (!MessageBox.Ask(
                    "This looks on this PC for the original Roblox Account Manager and copies your account list into this one: usernames, aliases, descriptions, groups and custom fields.\n\n" +
                    "Cookies are not copied. For your security you sign in to each account again, and this app walks you through them one by one. Passwords the original had saved are copied so the sign-in window can fill them in for you.\n\n" +
                    "The original and its files are not changed. If you would rather not, you start with an empty list.",
                    Caption, "Bring your accounts over from Roblox Account Manager?", "Import my accounts", "Start fresh"))
                    return;

                List<string> Installs = await Task.Run(FindInstalls);
                string Folder = Installs.FirstOrDefault();

                // Several copies (old downloads, backups): say which one was picked and let the user point at another.
                if (Installs.Count > 1 && !MessageBox.Ask(
                    $"{Installs.Count} folders with account data were found. This one {(IsOriginal(Folder) ? "holds the original Roblox Account Manager and " : "")}was used most recently:\n\n{Folder}",
                    Caption, "Import from this folder?", "Use this folder", "Choose another"))
                {
                    Folder = PickFolder();

                    if (Folder == null) return;
                }

                if (Folder == null)
                {
                    if (!MessageBox.Ask(
                        "It is a portable app, so it can be in any folder. You can point to the folder that holds its Roblox Account Manager.exe and AccountData.json.",
                        Caption, "The original Roblox Account Manager was not found", "Choose its folder", "Start fresh", MessageBoxIcon.Warning))
                        return;

                    Folder = PickFolder();

                    if (Folder == null) return;
                }

                List<ImportedAccount> Accounts = ReadAccounts(Folder, out string Problem);

                if (Accounts == null)
                {
                    if (Problem != null) MessageBox.Show(Problem, Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);

                    return;
                }

                int Added = Add(Accounts, out int AlreadyHere);
                string From = $"From: {Folder}";

                Program.Logger.Info($"Imported {Added} account(s) without cookies from {Folder} ({AlreadyHere} already in the list)");

                if (Added == 0)
                {
                    MessageBox.Show((AlreadyHere > 0 ? $"All {AlreadyHere} accounts in it are already in your list." : "Its account list is empty.") + $"\n\n{From}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

                    return;
                }

                if (MessageBox.Ask(
                    $"{From}\n\n" + (AlreadyHere > 0 ? $"{AlreadyHere} were skipped because they are already in your list.\n\n" : "") +
                    "They are in your list now but not signed in yet. Signing in opens one window per account with the username, and the password if it was saved, already filled in; you can also do it later from the Accounts page.",
                    Caption, $"Imported {Added} account{(Added == 1 ? "" : "s")}", "Sign in now", "Later", MessageBoxIcon.Information))
                    ReloginDialog.Open(AccountManager.AccountsList.Where(Account => Account.NeedsLogin).ToList());
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Import from the original account manager failed: {x}");

                MessageBox.Show($"The import did not finish.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { Busy = false; }
        }

        #region Finding the original

        /// <summary>
        /// Folders that hold another account manager's AccountData.json: genuine copies of the original first, then most recently used first.
        /// The original has no installer and leaves no "installed" marker, so this looks where it realistically is:
        /// a copy that is running, programs Windows remembers having run, and the usual download folders.
        /// </summary>
        private static List<string> FindInstalls()
        {
            HashSet<string> Found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Own = Normalize(Environment.CurrentDirectory);

            void Consider(string Folder)
            {
                try
                {
                    Folder = Normalize(Folder);

                    if (Folder == null || string.Equals(Folder, Own, StringComparison.OrdinalIgnoreCase)) return;

                    FileInfo Data = new FileInfo(Path.Combine(Folder, DataFile));

                    if (Data.Exists && Data.Length > 0) Found.Add(Folder);
                }
                catch { }
            }

            foreach (string Name in ExeNames)
                foreach (Process Running in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Name)))
                    try { Consider(Path.GetDirectoryName(Running.MainModule?.FileName)); }
                    catch { } // a process we may not inspect
                    finally { Running.Dispose(); }

            // Windows keeps the path of every program it has shown a name or a compatibility prompt for.
            foreach (string Key in new[] { @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store" })
                try
                {
                    using RegistryKey Opened = Registry.CurrentUser.OpenSubKey(Key);

                    if (Opened == null) continue;

                    foreach (string Value in Opened.GetValueNames())
                        foreach (string Name in ExeNames)
                        {
                            int At = Value.IndexOf("\\" + Name, StringComparison.OrdinalIgnoreCase);

                            if (At > 0) Consider(Value.Substring(0, At));
                        }
                }
                catch { }

            string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            int Budget = 6000; // folders looked into at most, so a huge Documents tree cannot stall the search

            foreach (string Root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(Profile, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) }.Distinct(StringComparer.OrdinalIgnoreCase))
                Search(Root, 3, Consider, ref Budget);

            return Found.OrderByDescending(IsOriginal).ThenByDescending(Folder => { try { return File.GetLastWriteTimeUtc(Path.Combine(Folder, DataFile)); } catch { return DateTime.MinValue; } }).ToList();
        }

        /// <summary>
        /// Whether a folder holds the original's program. The original is a .NET Framework program, so its exe is itself managed code;
        /// this app's exe is a native launcher. That tells a real copy of the original apart from a copy of this app.
        /// </summary>
        private static bool IsOriginal(string Folder)
        {
            foreach (string Name in ExeNames)
                try
                {
                    string Exe = Path.Combine(Folder, Name);

                    if (!File.Exists(Exe)) continue;

                    using FileStream Stream = new FileStream(Exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using PEReader Reader = new PEReader(Stream);

                    if (Reader.PEHeaders.CorHeader != null) return true;
                }
                catch { } // not a program we can read; treat it as unknown

            return false;
        }

        private static void Search(string Folder, int Depth, Action<string> Consider, ref int Budget)
        {
            if (string.IsNullOrEmpty(Folder) || Budget-- <= 0) return;

            Consider(Folder);

            if (Depth == 0) return;

            try
            {
                foreach (DirectoryInfo Child in new DirectoryInfo(Folder).EnumerateDirectories())
                    if ((Child.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) == 0)
                        Search(Child.FullName, Depth - 1, Consider, ref Budget);
            }
            catch { } // missing or not readable
        }

        private static string Normalize(string Folder) => string.IsNullOrWhiteSpace(Folder) ? null : Path.GetFullPath(Folder).TrimEnd(Path.DirectorySeparatorChar);

        private static string PickFolder()
        {
            OpenFolderDialog Dialog = new OpenFolderDialog { Title = "Choose the folder of the original Roblox Account Manager" };

            while (Dialog.ShowDialog(Ui.ActiveWindow) == true)
            {
                if (string.Equals(Normalize(Dialog.FolderName), Normalize(Environment.CurrentDirectory), StringComparison.OrdinalIgnoreCase))
                    MessageBox.Show("That is this app's own folder. Choose the folder of the original Roblox Account Manager.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else if (File.Exists(Path.Combine(Dialog.FolderName, DataFile)))
                    return Dialog.FolderName;
                else
                    MessageBox.Show($"There is no {DataFile} in that folder, so there are no accounts to import from it.", Caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            return null;
        }

        #endregion

        #region Reading and adding

        /// <summary>Reads the account details from a folder's AccountData.json. Returns null when cancelled (no Problem) or unreadable (Problem says why).</summary>
        private static List<ImportedAccount> ReadAccounts(string Folder, out string Problem)
        {
            Problem = null;

            try
            {
                // The file is only ever opened for reading, and shared, so a running copy of the original is not disturbed.
                byte[] Data;

                using (FileStream Stream = new FileStream(Path.Combine(Folder, DataFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (MemoryStream Copy = new MemoryStream())
                {
                    Stream.CopyTo(Copy);

                    Data = Copy.ToArray();
                }

                if (Data.Length == 0) return new List<ImportedAccount>();

                string Json = AccountManager.DecodeAccountFile(Data, "The original's account file is locked with a password.\nEnter it to read the account list. The password is not kept.");

                if (Json == null) return null; // the password prompt was cancelled

                return (JsonConvert.DeserializeObject<List<ImportedAccount>>(Json) ?? new List<ImportedAccount>()).Where(Account => Account != null && !string.IsNullOrWhiteSpace(Account.Username)).ToList();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not read {DataFile} in {Folder}: {x.Message}");

                Problem = $"The account file in this folder could not be read:\n{Folder}\n\nWindows protects it for the user account that created it, so it can only be read while logged in to Windows as that same user on the same PC.";

                return null;
            }
        }

        /// <summary>Adds the accounts that are not in the list yet, without a cookie. Returns how many were added.</summary>
        private static int Add(List<ImportedAccount> Imported, out int AlreadyHere)
        {
            List<Account> New = new List<Account>();

            AlreadyHere = 0;

            foreach (ImportedAccount Source in Imported)
            {
                bool Same(Account Other) => (Source.UserID > 0 && Other.UserID == Source.UserID) || string.Equals(Other.Username, Source.Username, StringComparison.OrdinalIgnoreCase);

                if (AccountManager.AccountsList.ToArray().FirstOrDefault(Same) is Account Existing)
                {
                    // Already here (for example from an earlier import): only fill in a saved password it does not have yet.
                    if (string.IsNullOrEmpty(Existing.Password) && !string.IsNullOrEmpty(Source.Password)) Existing.Password = Source.Password;

                    AlreadyHere++;
                    continue;
                }

                if (New.Any(Same)) { AlreadyHere++; continue; }

                Account Created = new Account
                {
                    Valid = true,
                    Username = Source.Username.Trim(),
                    UserID = Source.UserID,
                    Group = string.IsNullOrEmpty(Source.Group) ? "Default" : Source.Group,
                    Fields = Source.Fields != null ? new Dictionary<string, string>(Source.Fields) : new Dictionary<string, string>()
                };

                Created.Alias = Source.Alias ?? string.Empty;
                Created.Description = Source.Description ?? string.Empty;
                Created.Password = Source.Password ?? string.Empty;

                New.Add(Created);
            }

            if (New.Count > 0) AccountManager.AddImported(New);
            else AccountManager.SaveAccounts(true);

            return New.Count;
        }

        #endregion
    }
}
