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
    /// On the very first start (empty list) the PC is searched for the original; only if a copy with account data is
    /// found does the app ask whether to transfer it. Nothing is read from the original's file until the user agrees.
    /// Everything is taken: username, user id, alias, description, group, custom fields, saved password and the cookie,
    /// so transferred accounts are signed in straight away. An account whose cookie is missing in the original is added
    /// as "sign in needed" (see <see cref="ReloginDialog"/>). The original and its files are never changed.
    /// </summary>
    internal static class LegacyImport
    {
        private const string DataFile = "AccountData.json";
        private const string OfferedSetting = "ImportOffered";
        private const string Caption = "Transfer accounts";

        private static readonly string[] ExeNames = { "Roblox Account Manager.exe", "RBX Alt Manager.exe" };

        private static bool Busy;
        private static bool AskedFor; // the user has gone for it, so no question comes up by itself any more

        /// <summary>The parts of an account in the original's file that are copied.</summary>
        private sealed class ImportedAccount
        {
            [JsonProperty("Username")] public string Name { get; set; }
            [JsonProperty("UserID")] public long Id { get; set; }
            [JsonProperty("SecurityToken")] public string Cookie { get; set; }
            [JsonProperty("BrowserTrackerID")] public string Tracker { get; set; }
            [JsonProperty("Password")] public string TypedPassword { get; set; }
            [JsonProperty("Alias")] public string OwnName { get; set; }
            [JsonProperty("Description")] public string Notes { get; set; }
            [JsonProperty("Group")] public string InGroup { get; set; }
            [JsonProperty("Fields")] public Dictionary<string, string> Values { get; set; }
        }

        /// <summary>
        /// On the very first start with an empty list, looks for the original in the background and, only if a copy with
        /// account data is found, asks once whether to transfer its accounts and cookies. Nothing is shown otherwise.
        /// While the welcome shows the offer it is not answered yet, and is made again at the next start (see <see cref="SetAnswered"/>).
        /// </summary>
        public static void OfferOnFirstRun()
        {
            if (AccountManager.ListedAccounts.Count > 0 || AccountManager.General.Get<bool>(OfferedSetting)) return;

            SetAnswered(true);

            _ = Run(FirstRun: true);
        }

        /// <summary>Remembers whether the offer of the first start is over with, so it is not made again.</summary>
        public static void SetAnswered(bool Answered)
        {
            AccountManager.General.Set(OfferedSetting, Answered ? "true" : "false");
            AccountManager.SaveSettings();
        }

        /// <summary>
        /// The whole flow: find the original, ask, copy the accounts with their cookies. Call on the interface thread.
        /// FirstRun searches first and stays silent when nothing is found; otherwise (the menu beside "Add account") it asks first and offers a folder picker.
        /// Chosen: the folder the user has just agreed to, in the welcome; nothing is asked then.
        /// </summary>
        public static async Task Run(bool FirstRun = false, string Chosen = null)
        {
            string Folder = Chosen;

            // Not busy yet: this search takes a while, and somebody who asks for the transfer meanwhile must not be ignored
            if (FirstRun)
            {
                Folder = await FindOriginal();

                if (Folder == null || Welcome.Offer(Folder) || AskedFor) return; // the welcome has a button for it, which comes back here
            }

            if (Busy) return;

            Busy = AskedFor = true;

            try
            {
                if (Chosen != null) Program.Logger.Info($"Transferring from the original Roblox Account Manager in {Folder}");
                else if (FirstRun)
                {
                    if (!MessageBox.Ask(
                        "The original Roblox Account Manager is on this PC with saved accounts.\n\n" +
                        "Transferring copies every account with its cookie, so they are signed in here straight away, along with aliases, descriptions, groups, custom fields and saved passwords.\n\n" +
                        "The original and its files are not changed. You can also do this later on the Accounts page, with the arrow beside \"Add account\".",
                        Caption, "Transfer your accounts from Roblox Account Manager?", "Transfer my accounts", "Start fresh"))
                        return;
                }
                else
                {
                    if (!MessageBox.Ask(
                        "This looks on this PC for the original Roblox Account Manager and copies every account into this one with its cookie, so they are signed in straight away, along with aliases, descriptions, groups, custom fields and saved passwords.\n\n" +
                        "Accounts already in your list are skipped; if one of them is not signed in yet, it gets the original's cookie. The original and its files are not changed.",
                        Caption, "Transfer your accounts from Roblox Account Manager?", "Transfer my accounts", "Cancel"))
                        return;

                    List<string> Installs = await Task.Run(FindInstalls);
                    Folder = Installs.FirstOrDefault();

                    // Several copies (old downloads, backups): say which one was picked and let the user point at another.
                    if (Installs.Count > 1 && !MessageBox.Ask(
                        $"{Installs.Count} folders with account data were found. This one {(IsOriginal(Folder) ? "holds the original Roblox Account Manager and " : "")}was used most recently:\n\n{Folder}",
                        Caption, "Transfer from this folder?", "Use this folder", "Choose another"))
                    {
                        Folder = PickFolder();

                        if (Folder == null) return;
                    }

                    if (Folder == null)
                    {
                        if (!MessageBox.Ask(
                            "It is a portable app, so it can be in any folder. You can point to the folder that holds its Roblox Account Manager.exe and AccountData.json.",
                            Caption, "The original Roblox Account Manager was not found", "Choose its folder", "Cancel", MessageBoxIcon.Warning))
                            return;

                        Folder = PickFolder();

                        if (Folder == null) return;
                    }
                }

                List<ImportedAccount> Accounts = ReadAccounts(Folder, out string Problem);

                if (Accounts == null)
                {
                    if (Problem != null) MessageBox.Show(Problem, Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);

                    return;
                }

                AccountManager.AskToKeepPasswords(Accounts.Exists(Each => !string.IsNullOrEmpty(Each.TypedPassword)), Caption);

                int Added = Add(Accounts, out int AlreadyHere, out int SignedIn, out int CookiesFilled, out List<string> Shortened);
                string From = $"From: {Folder}";

                Program.Logger.Info($"Transferred {Added} account(s) ({SignedIn} with a cookie) from {Folder}; {AlreadyHere} already in the list, {CookiesFilled} of those got the original's cookie");

                if (Added == 0)
                {
                    string Text = AlreadyHere == 0 ? "Its account list is empty."
                        : $"All {AlreadyHere} accounts in it are already in your list." + (CookiesFilled > 0 ? $" {CookiesFilled} of them were not signed in and are now, with the original's cookie." : "");

                    MessageBox.Show($"{Text}\n\n{From}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

                    return;
                }

                int Waiting = Added - SignedIn;
                string Summary = $"{From}\n\n" +
                    (SignedIn > 0 ? $"{SignedIn} {(SignedIn == 1 ? "is" : "are")} signed in with the cookie from the original.\n" : "") +
                    (AlreadyHere > 0 ? $"{AlreadyHere} were skipped because they are already in your list{(CookiesFilled > 0 ? $" ({CookiesFilled} of them got the original's cookie)" : "")}.\n" : "") +
                    (Shortened.Count > 0 ? $"\n{Account.ShortenedNote(Shortened)}\n" : "");

                if (Waiting == 0)
                {
                    MessageBox.Show(Summary.TrimEnd(), Caption, $"Transferred {Added} account{(Added == 1 ? "" : "s")}", MessageBoxButtons.OK, MessageBoxIcon.Information, false, out _);

                    return;
                }

                if (MessageBox.Ask(
                    Summary + $"\n{Waiting} had no cookie in the original, so {(Waiting == 1 ? "it needs" : "they need")} signing in. Signing in opens one window per account with the username, and the password if it was saved, already filled in; you can also do it later from the Accounts page.",
                    Caption, $"Transferred {Added} account{(Added == 1 ? "" : "s")}", "Sign in now", "Later", MessageBoxIcon.Information))
                    ReloginDialog.Open(AccountManager.ListedAccounts.Where(Account => Account.NeedsLogin).ToList());
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Transfer from the original account manager failed: {x}");

                MessageBox.Show($"The transfer did not finish.\n\n{x.Message}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { Busy = false; }
        }

        #region Finding the original

        /// <summary>
        /// The search at the first start. A genuine copy of the original is required here, so a stray AccountData.json (for example
        /// an old copy of this app) does not trigger a prompt. Null when there is none, or when it could not be looked for.
        /// </summary>
        private static async Task<string> FindOriginal()
        {
            try
            {
                string Folder = await Task.Run(() => FindInstalls().FirstOrDefault(IsOriginal));

                Program.Logger.Info(Folder == null ? "First start: no copy of the original Roblox Account Manager with accounts was found" : $"First start: the original Roblox Account Manager was found in {Folder}");

                return Folder;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"First start: could not look for the original Roblox Account Manager: {x}");

                return null;
            }
        }

        /// <summary>
        /// Folders that hold another account manager's AccountData.json: genuine copies of the original first, then most recently used first.
        /// The original has no installer and leaves no "installed" marker, so this looks where it realistically is:
        /// a copy that is running, programs Windows remembers having run, and the usual download folders.
        /// </summary>
        private static List<string> FindInstalls()
        {
            HashSet<string> Found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Own = Normalize(Program.DataFolder);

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
                if (string.Equals(Normalize(Dialog.FolderName), Normalize(Program.DataFolder), StringComparison.OrdinalIgnoreCase))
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

                return (JsonConvert.DeserializeObject<List<ImportedAccount>>(Json) ?? new List<ImportedAccount>()).Where(Account => Account != null && !string.IsNullOrWhiteSpace(Account.Name)).ToList();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not read {DataFile} in {Folder}: {(x is JsonException ? "it is damaged" : x.Message)}");

                Problem = $"The account file in this folder could not be read:\n{Folder}\n\nWindows protects it for the user account that created it, so it can only be read while logged in to Windows as that same user on the same PC.";

                return null;
            }
        }

        /// <summary>
        /// Adds the accounts that are not in the list yet, with their cookie when the original had one. Returns how many were added.
        /// SignedIn is how many of those came with a cookie; CookiesFilled is how many accounts already here, not signed in, got the original's cookie.
        /// Shortened names each alias and description that was too long and had its end cut off.
        /// </summary>
        private static int Add(List<ImportedAccount> Imported, out int AlreadyHere, out int SignedIn, out int CookiesFilled, out List<string> Shortened)
        {
            List<Account> New = new List<Account>();
            bool KeepPasswords = AccountManager.General.Get<bool>("SavePasswords"); // Settings > Accounts > Save passwords

            AlreadyHere = SignedIn = CookiesFilled = 0;
            Shortened = new List<string>();

            foreach (ImportedAccount Source in Imported)
            {
                bool Same(Account Other) => (Source.Id > 0 && Other.RobloxId == Source.Id) || string.Equals(Other.Username, Source.Name, StringComparison.OrdinalIgnoreCase);

                string Cookie = Source.Cookie?.Trim();

                if (AccountManager.ListedAccounts.ToArray().FirstOrDefault(Same) is Account Existing)
                {
                    // Already here (for example from an earlier import without cookies): fill in what it is missing, never overwrite.
                    if (KeepPasswords && string.IsNullOrEmpty(Existing.Password) && !string.IsNullOrEmpty(Source.TypedPassword)) Existing.Password = Source.TypedPassword;

                    if (GiveCookie(Existing, Cookie))
                    {
                        Existing.SignInWorked = true;
                        if (Existing.RobloxId <= 0 && Source.Id > 0) Existing.RobloxId = Source.Id;
                        if (Existing.TrackerId is null or "") Existing.TrackerId = Source.Tracker;
                        Existing.NotifyChanged();

                        CookiesFilled++;
                    }

                    AlreadyHere++;
                    continue;
                }

                if (New.Any(Same)) { AlreadyHere++; continue; }

                Account Created = new Account
                {
                    SignInWorked = true,
                    Username = Source.Name.Trim(),
                    RobloxId = Source.Id,
                    Group = string.IsNullOrEmpty(Source.InGroup) ? "Default" : Source.InGroup,
                    SavedValues = Source.Values != null ? new Dictionary<string, string>(Source.Values) : new Dictionary<string, string>(),
                    SignInCookie = string.IsNullOrEmpty(Cookie) ? null : Cookie,
                    TrackerId = Source.Tracker
                };

                Created.ImportTexts(Source.OwnName, Source.Notes, Shortened);
                Created.Password = KeepPasswords ? Source.TypedPassword ?? string.Empty : string.Empty;

                if (!Created.NeedsLogin) SignedIn++;

                New.Add(Created);
            }

            if (New.Count > 0) AccountManager.AddImported(New);
            else AccountManager.RequestSave(true);

            return New.Count;
        }

        /// <summary>Signs in an account that is not signed in. False when it already is, or there is no cookie to give it.</summary>
        private static bool GiveCookie(Account To, string Cookie)
        {
            if (string.IsNullOrEmpty(Cookie)) return false;

            lock (To) // as everything that changes a cookie: it may be signed in at this very moment
            {
                if (!To.NeedsLogin) return false;

                To.SignInCookie = Cookie;

                return true;
            }
        }

        #endregion
    }
}
