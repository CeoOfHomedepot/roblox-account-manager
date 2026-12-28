using RBX_Alt_Manager;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

/// <summary>The optional app password: nobody may lose accounts by setting, changing or removing it, and nothing may stay behind that opens without it.</summary>
internal static partial class Runner
{
    private static Type LockType => App("Classes.AppLock");
    private static object LockNow { get => LockType.GetField("Current", Any).GetValue(null); set => LockType.GetField("Current", Any).SetValue(null, value); }
    private static bool IsLocked(string Name) => File.Exists(Name) && (bool)Call(LockType, "IsLocked", File.ReadAllBytes(Name));

    private static bool Change(string Password, out string Problem)
    {
        object[] With = { Password == null ? null : Call(LockType, "Make", Password), null };
        bool Done = (bool)Call(typeof(AccountManager), "ChangeLock", With);

        Problem = (string)With[1];
        return Done;
    }

    private static void AppPassword()
    {
        Queue<string> Typed = new Queue<string>();
        List<string> Questions = new List<string>();
        object Before = LockType.GetField("Prompt", Any).GetValue(null);

        LockType.GetField("Prompt", Any).SetValue(null, (Func<string, string>)(Question => { Questions.Add(Question); return Typed.Count > 0 ? Typed.Dequeue() : null; }));

        // As after a start, with these typed when the app asks
        bool Start(params string[] Passwords)
        {
            Typed.Clear(); Questions.Clear(); Asked.Clear();
            foreach (string Each in Passwords) Typed.Enqueue(Each);
            return Restart();
        }
        void Fresh(string Names) { LockNow = null; AccountManager.General.Remove("OldAccountCopiesKept"); Clean(Names); }
        bool Blocked() => (bool)typeof(AccountManager).GetField("SavingBlocked", Any).GetValue(null);
        bool Is(string Path, byte[] Data) => File.Exists(Path) && File.ReadAllBytes(Path).SequenceEqual(Data);
        const string First = "first password é", Second = "second password";

        try
        {
            Fresh("ABC");
            Check("without one: nothing is asked and nothing is locked", Start() && Order == "ABC" && Questions.Count == 0 && !IsLocked(Main_));

            Check("set", Change(First, out string Problem) && Problem == null);
            Check("set: the account file and the backup are both locked", IsLocked(Main_) && IsLocked(Backup_));
            Check("set: no file opens without it", !Directory.GetFiles(".", "AccountData*").Any(Each => !IsLocked(Each)));

            bool Bare; // what another program of the same Windows user could do
            try { ProtectedData.Unprotect(File.ReadAllBytes(Main_), (byte[])typeof(AccountManager).GetField("Entropy", Any).GetValue(null), DataProtectionScope.CurrentUser); Bare = true; } catch (CryptographicException) { Bare = false; }
            Check("set: Windows' own encryption alone does not open it", !Bare);

            Listed.Add(Make("N", 9)); SaveNow();
            Check("a later save is locked as well, and holds the new account", IsLocked(Main_) && Holds(Main_, "ABCN"));

            byte[] Main = File.ReadAllBytes(Main_), Backup = File.ReadAllBytes(Backup_);
            Check("cancelled: the app closes and nothing changed", !Start() && Is(Main_, Main) && Is(Backup_, Backup) && Directory.GetFiles(".", "AccountData*").Length == 2);
            Check("two wrong ones, then cancelled: nothing changed", !Start("nope nope", "") && Questions.Count == 3 && Is(Main_, Main) && Is(Backup_, Backup));
            Check("the third try is right", Start("nope", First.ToUpperInvariant(), First) && Order == "ABCN" && Questions.Count == 3 && !Blocked());
            Check("typed on a keyboard that makes the é of two characters", Start(First.Normalize(NormalizationForm.FormD)) && Order == "ABCN");
            Check("the password in use is known, another is not", (bool)Call(LockType, "IsRight", First) && !(bool)Call(LockType, "IsRight", Second));

            Check("changed", Change(Second, out Problem) && Problem == null && IsLocked(Main_) && IsLocked(Backup_));
            Check("changed: the old one no longer opens it", !Start(First) && Questions.Count == 2);
            Check("changed: the new one does", Start(Second) && Order == "ABCN");
            File.Delete(Main_);
            Check("changed: the backup as well", Start(Second) && Order == "ABCN" && !Blocked());
            SaveNow();
            Check("changed: loaded from the backup, the next save is locked", IsLocked(Main_) && Holds(Main_, "ABCN"));

            Check("removed", Change(null, out Problem) && Problem == null && !IsLocked(Main_) && !IsLocked(Backup_));
            Check("removed: opens by itself, encrypted for this Windows user", Start() && Questions.Count == 0 && Order == "ABCN" && !Encoding.Latin1.GetString(File.ReadAllBytes(Main_)).Contains("COOKIE"));

            // Damage
            Fresh("ABC"); Change(First, out _);
            byte[] Damaged = File.ReadAllBytes(Main_);
            Damaged[^20] ^= 1;
            File.WriteAllBytes(Main_, Damaged);
            Check("damaged: the right password is not refused, and the backup is loaded", Start(First) && Questions.Count == 1 && Order == "ABC" && !Blocked() && IsLocked(Main_));
            Check("damaged: a copy is kept", Is(Bak_, Damaged));

            Fresh("ABC"); Change(First, out _);
            byte[] Cut = File.ReadAllBytes(Main_)[..40];
            File.WriteAllBytes(Main_, Cut);
            Check("cut off in its first bytes: the locked backup asks and is loaded", Start(First) && Order == "ABC" && !Blocked());
            SaveNow();
            Check("and the next save is locked", IsLocked(Main_) && Holds(Main_, "ABC"));

            Fresh("ABC"); Change(First, out _);
            File.WriteAllBytes(Main_, Cut); byte[] Kept = File.ReadAllBytes(Backup_);
            Check("the same, cancelled at the backup: nothing is lost", !Start() && Is(Main_, Cut) && Is(Backup_, Kept));

            // The app was killed between the two files
            Fresh("ABC"); byte[] Open = File.ReadAllBytes(Backup_);
            Change(First, out _); File.WriteAllBytes(Backup_, Open);
            Check("killed while it was set: the next start locks the backup", Start(First) && Order == "ABC" && IsLocked(Backup_) && Holds(Backup_, "ABC"));

            Fresh("ABC"); Change(First, out _); byte[] OldLock = File.ReadAllBytes(Backup_);
            Change(Second, out _); File.WriteAllBytes(Backup_, OldLock);
            Check("killed while it was changed: the account file opens with the new one", Start(Second) && Order == "ABC" && Questions.Count == 1);
            File.Delete(Main_);
            Check("and the backup has the new one as well by then", Start(Second) && Order == "ABC");

            Fresh("ABC"); Change(First, out _);
            using (new FileStream(Backup_, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check("changed while the backup is in use: it says that the backup has the one before", Change(Second, out Problem) && Problem?.Contains("from before") == true);
            SaveNow();

            foreach (int At in new[] { 10, 30 }) // the salt, and the check
            {
                Fresh("ABC"); Change(First, out _);
                byte[] Bad = File.ReadAllBytes(Main_); Bad[At] ^= 1; File.WriteAllBytes(Main_, Bad);
                Check($"damaged at {At}: the right password still gets the backup, after it was said", Start(First, First) && Questions.Count == 2 && Questions[1].Contains("only the backup") && Order == "ABC" && !Blocked() && Is(Bak_, Bad));
            }

            Fresh("ABC"); Change(First, out _); File.Delete(Main_); byte[] Declined = File.ReadAllBytes(Backup_);
            SayNo = true; bool Went = Start(); SayNo = false;
            Check("a locked backup that is declined: it is said that the password is off", Went && Listed.Count == 0 && Asked.Any(Each => Each.Contains("no password now")));
            Listed.Add(Make("N", 9)); SaveNow();
            Check("and that backup is kept", Is(Old_, Declined));

            // The file can't be written
            Fresh("ABC"); byte[] Was = File.ReadAllBytes(Main_);
            using (new FileStream(Main_, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check("the account file is in use: not set, and it says so", !Change(First, out Problem) && Problem != null && LockNow == null && Is(Main_, Was));
            SaveNow();
            Check("and it still opens without a password", Start() && Order == "ABC" && Questions.Count == 0);

            Fresh("ABC"); Change(First, out _);
            using (new FileStream(Main_, FileMode.Open, FileAccess.Read, FileShare.Read)) Check("in use: not removed either", !Change(null, out Problem) && LockNow != null);
            Check("and nothing unlocked is left next to it", !File.Exists(Temp_));
            SaveNow();
            Check("and it still opens with the password", IsLocked(Main_) && Start(First) && Order == "ABC");

            Fresh("ABC");
            using (new FileStream(Backup_, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check("only the backup is in use: set, with a warning", Change(First, out Problem) && Problem?.Contains(Backup_) == true && IsLocked(Main_));
            SaveNow();
            Check("and the backup is locked by the next save", IsLocked(Backup_));

            // Old copies, the file that turns encryption off, an empty list
            Fresh("ABC"); File.WriteAllBytes(Old_, File.ReadAllBytes(Main_)); AccountManager.General.Set("OldAccountCopiesKept", "x");
            Check("an old copy: it is told, and asked about at the next start", Change(First, out Problem) && Problem?.Contains("older copies") == true && AccountManager.General.Get("OldAccountCopiesKept") == null);

            Fresh("ABC"); Change(First, out _); File.WriteAllText(Marker_, "");
            Check("the NoEncryption file does not take the lock off", Start(First) && Order == "ABC" && Asked.Count == 0);
            Listed.Add(Make("N", 9)); SaveNow();
            Check("also not with a later save", IsLocked(Main_) && IsLocked(Backup_));
            File.Delete(Marker_);

            Fresh("AB"); Change(First, out _); Remove("AB"); Call(typeof(AccountManager), "ForgetRemoved");
            Check("every account removed: still locked, and nothing is left", IsLocked(Main_) && !File.Exists(Backup_) && Start(First) && Listed.Count == 0);

            // The key of automatic backups opens those: it must not lie there unlocked
            Type Backups = App("Classes.Backups");
            byte[] Key = RandomNumberGenerator.GetBytes(60);
            string Saved() => AccountManager.AppSettings.Group("Backup").Get("Key");
            Fresh("AB"); AccountManager.AppSettings.Group("Backup").Set("Key", Convert.ToHexString(Key));
            Directory.CreateDirectory("BeforeRestore"); File.WriteAllText("BeforeRestore/RAMSettings.ini", $"[General]\r\nA=1\r\n[Backup]\r\nKey={Convert.ToHexString(Key)}\r\n");
            Change(First, out _);
            Check("the backup key is locked, also in the settings file", (bool)Call(LockType, "IsLocked", Convert.FromHexString(Saved())) && !File.ReadAllText("RAMSettings.ini").Contains(Convert.ToHexString(Key)));
            Check("and gone from the settings kept before a restore", File.ReadAllText("BeforeRestore/RAMSettings.ini") is string Text && !Text.Contains("Key=") && Text.Contains("A=1"));
            AccountManager.AppSettings.Group("Backup").Set("Key", Convert.ToHexString(Key));
            Check("a key that is not locked, perhaps another program's: never used, and it is told", Start(First) && Saved() == null && Asked.Any(Each => Each.Contains("Automatic backups are turned off")) && AccountManager.AppSettings.Group("Backup").Get("Every") == "Off" && !File.ReadAllText("RAMSettings.ini").Contains(Convert.ToHexString(Key)));
            Change(null, out _); AccountManager.AppSettings.Group("Backup").Set("Key", Convert.ToHexString(Key)); Change(First, out _);
            Change(Second, out _);
            Check("the backup key survives a change", ((byte[])Call(Backups, "TakeKey"))?.SequenceEqual(Key) == true);
            Change(null, out _);
            Check("and is as it was after removing", Saved() == Convert.ToHexString(Key));
            AccountManager.AppSettings.Group("Backup").Remove("Key"); Directory.Delete("BeforeRestore", true);

            // Neither the password nor the key made from it is anywhere on disk, in any form it could be written in
            Fresh("ABC"); Change(First, out _); Listed.Add(Make("N", 9)); SaveNow(); AccountManager.SaveSettings(); Start("a wrong one", First);
            byte[] TheKey = (byte[])LockNow.GetType().GetProperty("Key").GetValue(LockNow);
            byte[][] Forms = { Encoding.UTF8.GetBytes(First), Encoding.Unicode.GetBytes(First), Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(First))), TheKey, Encoding.UTF8.GetBytes(Convert.ToHexString(TheKey)), Encoding.UTF8.GetBytes(Convert.ToBase64String(TheKey)) };
            string[] Files = Directory.GetFiles(".", "*", SearchOption.AllDirectories);
            Check($"the password and its key are in none of the {Files.Length} files, nor in the log", Files.Length > 2 && !Files.Any(Each => Forms.Any(Form => File.ReadAllBytes(Each).AsSpan().IndexOf(Form) >= 0)) && !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains(First)));

            // An older account file is put back: the newer backup must not be lost
            Fresh("A"); Change(First, out _); byte[] Older = File.ReadAllBytes(Main_);
            Listed.Add(Make("N", 9)); Change(Second, out _); byte[] Newer = File.ReadAllBytes(Backup_);
            File.WriteAllBytes(Main_, Older);
            Check("an older file with the password from before: the newer backup is kept", Start(First) && Order == "A" && Is(Old_, Newer));
            Fresh("A"); Change(First, out _); Older = File.ReadAllBytes(Main_);
            Listed.Add(Make("N", 9)); Change(null, out _); Newer = File.ReadAllBytes(Backup_);
            File.WriteAllBytes(Main_, Older);
            Check("the same, with a newer backup that has no password", Start(First) && Is(Old_, Newer) && IsLocked(Backup_));

            // A change was cut short, and the old password is typed
            Fresh("ABC"); Change(First, out _); byte[] Earlier = File.ReadAllBytes(Backup_);
            Listed.Add(Make("N", 9)); Change(Second, out _); File.WriteAllBytes(Backup_, Earlier);
            Check("the old password after a change that was cut short: it says so, and the new one still opens everything", Start(First, Second) && Questions.Count == 2 && Questions[1].Contains("enter the new one") && Order == "ABCN" && Asked.Count == 0);

            // The password can't be checked, and Windows can't open what is inside
            Fresh("ABC"); Change(First, out _); int Tries = 0;
            object Normal = LockType.GetField("Prompt", Any).GetValue(null);
            FieldInfo Slow = LockType.GetField("KeyMaker", Any); object Real_ = Slow.GetValue(null);
            Slow.SetValue(null, (Func<string, byte[], byte[]>)((Password, Salt) => Tries++ == 0 ? throw new OutOfMemoryException("no memory") : ((Func<string, byte[], byte[]>)Real_)(Password, Salt)));
            try { Check("no memory to check it: asked again instead of closing", Start(First, First) && Order == "ABC" && Questions.Count == 2 && Questions[1].Contains("could not be checked")); }
            finally { Slow.SetValue(null, Real_); }

            byte[] Foreign = (byte[])Call(LockType, "Wrap", RandomNumberGenerator.GetBytes(300));
            File.WriteAllBytes(Main_, Foreign); File.WriteAllBytes(Backup_, Foreign);
            Check("Windows can't decrypt it: the password is said to be right, and the file stays", Start(First) && Asked.Any(Each => Each.Contains("Your app password is right")) && Blocked() && Is(Main_, Foreign));

            // Another program puts an unlocked list in the locked one's place
            foreach (bool Trust in new[] { false, true })
            {
                Fresh("Z"); byte[] Planted = File.ReadAllBytes(Main_);
                Fresh("ABC"); Change(First, out _); byte[] Real = File.ReadAllBytes(Backup_);
                File.WriteAllBytes(Main_, Planted); Age();
                SayNo = Trust; bool Up = Start(First); SayNo = false;

                if (Trust)
                {
                    Listed.Add(Make("N", 9)); SaveNow();
                    Check("an unlocked file in its place, kept: the locked backup is not lost", Up && Order == "ZN" && LockNow == null && Is(Old_, Real));
                    Check("and it is not asked again", Start() && Asked.Count == 0 && Order == "ZN");
                }
                else
                {
                    SaveNow();
                    Check("an unlocked file in its place: it is told, and the backup opens with the password", Up && Order == "ABC" && Asked.Any(Each => Each.Contains("opened without your app password")) && IsLocked(Main_) && Holds(Main_, "ABC"));
                    Check("and the other file is kept", Is(Old_, Planted));
                }
            }

            foreach (string Easy in new[] { "password", "Password123!", "11111111", "12345678", "roblox2026", "QWERTYUIOP" }) Check($"too easy: {Easy}", (bool)Call(LockType, "IsTooEasy", Easy));
            foreach (string Fine in new[] { First, Second, "correct horse battery", "пароль и ключ" }) Check($"not too easy: {Fine}", !(bool)Call(LockType, "IsTooEasy", Fine));

            // Saved passwords that come in while saving them is off
            void Ask(bool Found) => Call(typeof(AccountManager), "AskToKeepPasswords", Found, "Test");
            bool Keeps() => AccountManager.General.Get("SavePasswords") == "true";
            int Told = 0;
            AccountManager.PasswordsAllowed += () => Told++;
            Asked.Clear(); Ask(true);
            Check("saving is on: nothing is asked", Asked.Count == 0 && Keeps());
            AccountManager.General.Set("SavePasswords", "false"); Ask(false);
            Check("no passwords come in: nothing is asked", Asked.Count == 0 && !Keeps());
            SayNo = true; Ask(true); SayNo = false;
            Check("left out: it stays off", Asked.Count == 1 && !Keeps() && Told == 0);
            Ask(true);
            Check("kept: it is turned on, and Settings hears of it", Asked.Count == 2 && Keeps() && Told == 1);

            Check("no password in the settings or the log", !File.ReadAllText("RAMSettings.ini").Contains("password é") && !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains(First) || Each.RenderedMessage.Contains(Second)));
        }
        finally
        {
            LockType.GetField("Prompt", Any).SetValue(null, Before);
            File.Delete(Marker_);
            Fresh("ABC");
        }
    }
}
