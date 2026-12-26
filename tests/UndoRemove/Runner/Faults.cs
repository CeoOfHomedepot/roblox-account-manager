using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Whatever goes wrong while accounts are saved, none may be lost: the app is killed, a file is locked, read-only, damaged or missing.</summary>
internal static partial class Runner
{
    private const string Main_ = "AccountData.json", Backup_ = "AccountData.json.backup", Temp_ = "AccountData.json.tmp";

    private static void SetStatic(string Name, object To) => typeof(AccountManager).GetField(Name, Any).SetValue(null, To);

    /// <summary>As after a new start of the app: nothing in memory, only what is on disk.</summary>
    private static bool Restart()
    {
        AccountManager.FlushAccounts();
        Call(typeof(AccountManager), "ForgetRemoved");

        SetStatic("SavePending", 0); SetStatic("SavingBlocked", false); SetStatic("RefreshBackup", false); SetStatic("KeepBackupOnce", false); SetStatic("LastWrittenHash", null);
        AccountManager.AnySignedIn = null;
        Listed = new List<Account>();

        // LoadAccounts can ask or tell something: its boxes are answered with Yes (see AnswerBoxes)
        return (bool)Call(typeof(AccountManager), "LoadAccounts");
    }

    private static void SaveNow() { AccountManager.RequestSave(true, true); AccountManager.FlushAccounts(); }

    /// <summary>A clean start: these accounts, saved, with a backup of them from 9 hours ago (so the next save replaces it).</summary>
    private static void Clean(string Names)
    {
        foreach (string Each in Directory.GetFiles(".", "AccountData*")) { File.SetAttributes(Each, FileAttributes.Normal); File.Delete(Each); }

        foreach (string Each in new[] { "RefreshBackup", "SavingBlocked", "MainNotKept", "BackupNotKept" }) SetStatic(Each, false);
        SetStatic("BackupFailedAt", null);
        SetStatic("LastWrittenHash", null);
        Listed = Letters(Names);
        SaveNow();
        File.Copy(Main_, Backup_, true);
        Age();
    }

    private static void Age() => File.SetLastWriteTime(Backup_, DateTime.Now.AddHours(-9));

    private static bool Holds(string File, string Names)
    {
        try { return Names.All(Each => Decoded(File).Contains($"COOKIE-{Each}\"")); }
        catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x.InnerException is CryptographicException) { return false; }
    }

    private static void Faults(string Self, string AppDir)
    {
        // A file that is locked or read-only
        foreach (FileAttributes Kind in new[] { FileAttributes.ReadOnly, FileAttributes.Hidden })
        {
            Clean("AB");
            File.SetAttributes(Main_, Kind);
            Listed.Add(Make("N", 9)); SaveNow();
            Check($"{Kind} account file: a new account is saved", Holds(Main_, "ABN"));

            Clean("AB");
            File.SetAttributes(Backup_, Kind);
            Listed.Add(Make("N", 9)); SaveNow();
            Check($"{Kind} backup, due to be replaced: a new account is saved", Holds(Main_, "ABN"));

            Clean("AB");
            File.SetAttributes(Backup_, Kind);
            Remove("B");
            Check($"{Kind} backup: a removed account leaves it", !OnDisk("COOKIE-B") && Holds(Main_, "A") && Holds(Backup_, "A"));
            AccountManager.UndoRemove();
        }

        Clean("AB");
        using (new FileStream(Backup_, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Listed.Add(Make("N", 9)); SaveNow();
            Check("locked backup, due to be replaced: a new account is saved", Holds(Main_, "ABN"));
        }
        Check("and no unfinished backup is left behind", !File.Exists(Backup_ + ".tmp"));

        Clean("AB");
        using (new FileStream(Main_, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Listed.Add(Make("N", 9)); SaveNow();
            Check("locked account file: still whole", Holds(Main_, "AB"));
        }
        AccountManager.FlushAccounts(); // the retry, or the app's exit
        Check("and the account is saved with the next try", Holds(Main_, "ABN"));

        // A full disk: the new file can't be written
        Clean("AB");
        using (new FileStream(Temp_, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Listed.Add(Make("N", 9)); SaveNow();
            Remove("A");
            AccountManager.UndoRemove();
            Check("nothing can be written: the last save is whole", Holds(Main_, "AB"));
        }
        AccountManager.FlushAccounts();
        Check("saved once it can be again, in order", Holds(Main_, "ABN") && Order == "ABN");

        // What a kill can leave behind
        Clean("AB");
        File.WriteAllBytes(Temp_, File.ReadAllBytes(Main_)[..100]);
        Check("killed while the new file was written: all there", Restart() && Order == "AB");
        Listed.Add(Make("N", 9)); SaveNow();
        Check("and it saves again", Holds(Main_, "ABN"));

        Clean("AB");
        File.WriteAllBytes(Backup_, File.ReadAllBytes(Main_)[..100]);
        Check("killed while the backup was written: all there", Restart() && Order == "AB");

        // The account file is damaged, empty or gone, and the backup is good but old
        foreach ((string What, byte[] Data) in new[] { ("damaged", RandomNumberGenerator.GetBytes(900)), ("full of zeros (a power cut)", new byte[900]), ("empty", Array.Empty<byte>()), ("without accounts", ProtectedData.Protect(Encoding.UTF8.GetBytes("[]"), Static<byte[]>(typeof(AccountManager), "Entropy"), DataProtectionScope.CurrentUser)), ("gone", null) })
        {
            Clean("ABC");
            if (Data == null) File.Delete(Main_); else File.WriteAllBytes(Main_, Data);

            Check($"account file {What}: the backup is loaded", Restart() && Order == "ABC");

            using (new FileStream(Temp_, FileMode.Create, FileAccess.Write, FileShare.None)) // the first save after that goes wrong
            {
                Listed[0].Alias = "x"; SaveNow();
                Check($"account file {What}: the good backup isn't replaced by it", Holds(Backup_, "ABC"));
            }

            AccountManager.FlushAccounts();
            Check($"account file {What}: whole again after a save", Holds(Main_, "ABC") && Restart() && Order == "ABC");
        }

        // Nothing can be read: nothing is saved over it, also not after a removal, until a backup is restored
        Clean("ABC");
        File.WriteAllBytes(Main_, new byte[] { 1, 2, 3 }); File.WriteAllBytes(Backup_, new byte[] { 4, 5, 6 });
        Restart();
        Listed.Add(Make("N", 9)); Remove("N"); SaveNow();
        Check("nothing readable: both files are left as they are", File.ReadAllBytes(Main_).Length == 3 && File.ReadAllBytes(Backup_).Length == 3);
        Call(typeof(AccountManager), "AllowSaving"); AccountManager.AddImported(Letters("AB")); AccountManager.FlushAccounts();
        Check("a restored backup is saved, and that file is not touched by the removal from before", Holds(Main_, "AB") && File.ReadAllBytes(Backup_).Length == 3);

        NotLoaded();
        Races();
        Together();
        Holders();
        Killed(Self, AppDir);

        Restart();
        Asked.Clear();
    }

    /// <summary>Accounts that were on disk but did not get into the list stay on disk, however the list goes on.</summary>
    private static void NotLoaded()
    {
        bool Somewhere(string Names) => Directory.GetFiles(".", "AccountData*").Any(Each => Holds(Each, Names));
        void Twice() { foreach (int Id in new[] { 8, 9 }) { Listed.Add(Make("N" + Id, Id)); SaveNow(); if (File.Exists(Backup_)) Age(); } Listed[0].Alias = "again"; SaveNow(); }

        // Another program has the good account file open
        Clean("AB"); File.Copy(Main_, "older"); Clean("ABC"); File.Copy("older", Backup_, true); File.Delete("older"); Age();
        using (new FileStream(Main_, FileMode.Open, FileAccess.Read, FileShare.None)) Check("account file in use: the backup is loaded", Restart() && Order == "AB");
        Listed.Add(Make("N", 9)); SaveNow();
        Check("and the newer file is kept", Holds(Main_, "ABN") && Holds("AccountData.json.old", "ABC"));
        Pump(3000, () => Asked[^1].Contains("AccountData.json.old"));
        Check("and the user is told: " + Asked[^1], Asked[^1].Contains("could not be opened") && Asked[^1].Contains("AccountData.json.old"));

        Clean("ABC");
        FileStream Busy = new FileStream(Main_, FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Delay(600).ContinueWith(_ => Busy.Dispose());
        Asked.Clear();
        Check("in use for a moment: waited for", Restart() && Order == "ABC" && Asked.Count == 0);

        // A good backup that the user does not want, or that can't be read right now
        foreach (byte[] Data in new[] { null, new byte[500] })
        {
            Clean("ABC");
            if (Data == null) File.Delete(Main_); else File.WriteAllBytes(Main_, Data);
            SayNo = true;
            Check("the backup is refused", Restart() && Listed.Count == 0);
            SayNo = false;
            Check("nothing is saved yet: it is still the backup", Holds(Backup_, "ABC") && !File.Exists("AccountData.json.old"));
            Twice();
            Check("a refused backup stays, under another name", !Holds(Backup_, "ABC") && Holds("AccountData.json.old", "ABC"));
        }

        Clean("ABC"); File.Delete(Main_);
        using (new FileStream(Backup_, FileMode.Open, FileAccess.Read, FileShare.None)) { Restart(); Listed.Add(Make("N", 9)); SaveNow(); }
        Check("a backup in use: nothing takes its place before it is kept", !File.Exists(Main_) && Holds(Backup_, "ABC"));
        AccountManager.FlushAccounts();
        Check("then the new account is saved", Holds(Main_, "N") && Holds("AccountData.json.old", "ABC"));
        Restart(); Age(); Twice();
        Check("and the old ones are still there", Somewhere("ABC"));

        Clean("ABC"); File.Delete(Main_); SayNo = true; Restart(); SayNo = false;
        Listed.Add(Make("N", 9)); Listed.Add(Make("M", 8)); SaveNow(); Remove("M"); AccountManager.UndoRemove();
        Check("also when an account is removed, which rewrites the backup", Holds("AccountData.json.old", "ABC") && Holds(Backup_, "N"));

        // Copies don't replace each other
        Clean("A");
        for (int i = 1; i <= 7; i++) { File.WriteAllBytes(Main_, new byte[] { 1, 2, (byte)i }); File.Delete(Backup_); Restart(); Restart(); Thread.Sleep(20); }
        Check("each unreadable file is kept once, the last five", Directory.GetFiles(".", "AccountData.json.bak*").Select(Each => (int)File.ReadAllBytes(Each)[2]).Order().SequenceEqual(new[] { 3, 4, 5, 6, 7 }));

        // A plain file that somebody put there
        Clean("ABC");
        File.WriteAllText(Main_, " [{\"Username\":\"X\",\"UserID\":77,\"SecurityToken\":\"COOKIE-X\"}]", Encoding.UTF8);
        Check("a plain file beside an encrypted backup: loaded, and the backup is kept", Restart() && Order == "X" && Holds("AccountData.json.old", "ABC") && Holds(Backup_, "X") && !Encoding.Latin1.GetString(File.ReadAllBytes(Backup_)).Contains("COOKIE"));

        // Nothing at all
        byte[] Entropy = Static<byte[]>(typeof(AccountManager), "Entropy");
        Clean("ABC");
        File.WriteAllBytes(Main_, ProtectedData.Protect(Encoding.UTF8.GetBytes("[null]"), Entropy, DataProtectionScope.CurrentUser));
        Check("a list of nothing: the backup is offered", Restart() && Order == "ABC");
        Clean("ABC"); File.Move(Main_, "AccountData.json.old"); File.Delete(Backup_); Asked.Clear();
        Check("missing, with an old copy: told where it is", Restart() && Asked.Count == 1 && Asked[0].Contains("missing") && Asked[0].Contains("AccountData.json.old"));
        Clean("ABC"); File.WriteAllBytes(Main_, new byte[900]); File.Delete(Backup_); Asked.Clear();
        Check("zeros and no backup: told", Restart() && Asked.Count == 1 && Asked[0].Contains("loses power"));
        Clean("ABC"); File.Delete(Main_); File.Delete(Backup_); Asked.Clear();
        Check("a new folder: nothing is said", Restart() && Asked.Count == 0);
        File.WriteAllBytes(Main_, new byte[900]); Restart(); Listed.Add(Make("N", 9)); SaveNow();
        Check("zeros never become the backup", Holds(Main_, "N") && !File.Exists(Backup_));

        // What a kill leaves of a copy, and a marker that somebody makes while the app runs
        Clean("AB"); File.Copy(Main_, "AccountData.json.old.tmp"); File.Copy(Main_, Backup_ + ".tmp"); Restart();
        Check("half copies go at the next start", !Directory.GetFiles(".", "AccountData*.tmp").Any());
        File.WriteAllText(Marker_, ""); File.WriteAllText(Temp_, "planted");
        Listed.Add(Make("N", 9)); SaveNow();
        Check("still encrypted", Holds(Main_, "ABN") && File.ReadAllBytes(Main_)[0] != '[');
        File.Delete(Marker_);
        Check("only this user may open it", !new FileInfo(Main_).GetAccessControl().AreAccessRulesProtected == false && new FileInfo(Main_).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count == 2);

        // The backup can't be rewritten after a removal: the account file is not written over and over for it
        Clean("ABC");
        using (new FileStream(Backup_, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Remove("B");
            DateTime Written = File.GetLastWriteTimeUtc(Main_);
            Thread.Sleep(50); SaveNow();
            Check("removed, with the backup in use", Holds(Main_, "AC") && !Holds(Main_, "B") && File.GetLastWriteTimeUtc(Main_) == Written);
        }
        Check("closing says what it is about", !(bool)typeof(AccountManager).GetMethod("MayClose", Any).Invoke(null, null) || !OnDisk("COOKIE-B"));
        AccountManager.FlushAccounts();
        Check("and it leaves the backup as soon as it can", !OnDisk("COOKIE-B"));

        // A backup that Windows does not let this user open or move, as after a new installation: saving goes on, and it is not touched in any session
        Clean("ABC"); File.Copy(Backup_, "kept"); File.Delete(Main_);
        System.Security.AccessControl.FileSecurity Before = new(), Closed = new(); // before and after: this user's alone, as the app makes them
        Before.SetAccessRuleProtection(true, false);
        Before.AddAccessRule(new(System.Security.Principal.WindowsIdentity.GetCurrent().User, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        Closed.SetAccessRuleProtection(true, false);
        Closed.AddAccessRule(new(System.Security.Principal.WindowsIdentity.GetCurrent().User, System.Security.AccessControl.FileSystemRights.ReadAttributes | System.Security.AccessControl.FileSystemRights.ReadPermissions, System.Security.AccessControl.AccessControlType.Allow));
        System.Security.AccessControl.DirectorySecurity Folder = new DirectoryInfo(".").GetAccessControl();
        SetStatic("BackupNotKept", true); Listed.Clear();
        new FileInfo(Backup_).SetAccessControl(Closed);
        System.Security.AccessControl.FileSystemAccessRule NoDeleting = new(System.Security.Principal.WindowsIdentity.GetCurrent().User, System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles, System.Security.AccessControl.AccessControlType.Deny);
        Folder.AddAccessRule(NoDeleting);
        new DirectoryInfo(".").SetAccessControl(Folder);
        try
        {
            Listed.Add(Make("N", 9)); SaveNow();
            Check("a closed backup: the account is saved", Holds(Main_, "N"));
            Listed.Add(Make("M", 8)); SaveNow(); Remove("N");
            Restart(); // the account file is fine now: only what Windows says about the backup shows that it is another list's
            Listed.Add(Make("L", 7)); SaveNow(); Remove("L"); SaveNow();
            Check("and what comes after it, also in the next session", Holds(Main_, "M") && (bool)typeof(AccountManager).GetMethod("MayClose", Any).Invoke(null, null));
        }
        finally { Folder.RemoveAccessRuleSpecific(NoDeleting); new DirectoryInfo(".").SetAccessControl(Folder); new FileInfo(Backup_).SetAccessControl(Before); }
        SetStatic("BackupFailedAt", Environment.TickCount64 - 11 * 60_000L);
        Listed.Add(Make("K", 6)); SaveNow();
        Check("once it can be moved it is kept", Holds("AccountData.json.old", "ABC") && Holds(Main_, "MK"));
        if (File.Exists("AccountData.json.old")) File.Copy("AccountData.json.old", Backup_, true);
        Check("and it is as it was", File.ReadAllBytes(Backup_).SequenceEqual(File.ReadAllBytes("kept")));
        File.Delete("kept");
        Pump(300, () => false);
        Check("and the user is told", Asked.Any(Each => Each.Contains("does not let the app open or move AccountData.json.backup")));

        // The clock was ahead when the backup was written
        Clean("AB");
        File.SetLastWriteTime(Backup_, DateTime.Now.AddDays(30));
        Listed.Add(Make("N", 9)); SaveNow(); Listed.Add(Make("M", 8)); SaveNow();
        Check("a backup from the future is renewed", File.GetLastWriteTime(Backup_) < DateTime.Now.AddDays(1));
    }

    /// <summary>Two moments that are too short to meet by chance.</summary>
    private static void Races()
    {
        // A save that reads the list while a removal or an undo is halfway
        Clean("ABC");
        List<Account> All = Listed;
        string Seen = null;
        Task Reader;

        lock (Static<object>(typeof(AccountManager), "ListLock"))
        {
            Listed = new List<Account> { All[0] };
            Reader = Task.Run(() => { SaveNow(); Seen = Decoded(Main_); });
            Thread.Sleep(150);
            Listed = All;
        }

        Reader.Wait();
        Check("a save never catches the list halfway through a removal", Seen.Contains("COOKIE-C"));

        // A removal asks for the backup to be rewritten at the moment another save fails
        FieldInfo Request = typeof(AccountManager).GetField("RefreshBackup", Any);
        MethodInfo Write = typeof(AccountManager).GetMethod("WriteAccounts", Any);
        object Saving = Static<object>(typeof(AccountManager), "saveLock");
        int Forgotten = 0;

        using (new FileStream(Temp_, FileMode.Create, FileAccess.Write, FileShare.None))
            for (int i = 0; i < 300; i++)
            {
                Request.SetValue(null, false);
                Task Failing = Task.Run(() => { lock (Saving) for (int Try = 0; Try < 3; Try++) { Listed[0].Alias = "t" + i + Try; try { Write.Invoke(null, null); } catch (TargetInvocationException) { } } });
                SpinWait.SpinUntil(() => false, TimeSpan.FromMicroseconds(i * 7 % 2000));
                Request.SetValue(null, true);
                Failing.Wait();
                lock (Saving) if (!(bool)Request.GetValue(null)) Forgotten++; // under the lock: the timer's own save takes the request while it runs, and gives it back when it fails
            }

        Check($"a removal's request for the backup outlives a save that fails ({Forgotten} of 300 did not)", Forgotten == 0);
    }

    /// <summary>What else holds on to an account that is removed, and signed in to again.</summary>
    private static void Holders()
    {
        Clean("ABC");
        Account B = Listed[1];
        Type Server = App("Hive.HiveServer");

        HiveServerCall("EnsureLoaded");
        HiveServerCall("AddAccounts", new List<Account> { B });
        object Row = ((System.Collections.IList)Server.GetField("Accounts", Any).GetValue(null))[0];
        Account Linked() => Part<Account>(Row, "Listing");

        // Auto relaunch. Launches are only noted in the log here (RAM_TEST_FAKE_LAUNCH)
        Row.GetType().GetProperty("AutoRelaunch").SetValue(Row, true);
        Row.GetType().GetField("LastSign", Any)?.SetValue(Row, DateTime.Now.AddHours(-1));
        Remove("B");
        Server.GetProperty("Running", Any).SetValue(null, true);
        HiveServerCall("RelaunchTick");
        Server.GetProperty("Running", Any).SetValue(null, false);
        Check("Account Control doesn't launch an account that was removed", !Log.GetEvents().Any(Each => Each.RenderedMessage.StartsWith("TEST launch")));

        Account Again = AccountManager.AddByCookie("COOKIE-AGAIN", "", "{\"Name\":\"B\",\"UserId\":2}");
        Check("signed in again: Account Control goes on with it", Again != B && Linked() == Again);
        AccountManager.PickedAccounts = new List<Account> { Again };
        AccountManager.PickedAccount = AccountManager.AnySignedIn = Again;
        Again.LastUse = B.LastUse; // as a copy from a file: its sign-in isn't taken over
        AccountManager.UndoRemove();
        Check("the copy that an undo replaced isn't left selected or used for requests", AccountManager.PickedAccounts.Count == 0 && AccountManager.PickedAccount == null && AccountManager.IsListed(AccountManager.AnySignedIn));
        Remove("B");
        Again = AccountManager.AddByCookie("COOKIE-AGAIN", "", "{\"Name\":\"B\",\"UserId\":2}");
        AccountManager.UndoRemove();
        Check("and after an undo with the one that is back", Linked() == B && B.SignInCookie == "COOKIE-AGAIN");

        // Performance Mode: a Roblox over its memory limit is only closed when it can be brought back
        Type Performance = typeof(PerformanceManager), Kind = Performance.GetNestedType("Instance", Any);
        object Client = Activator.CreateInstance(Kind, true);
        Kind.GetField("Account", Any)?.SetValue(Client, B); Kind.GetProperty("Account", Any)?.SetValue(Client, B);
        Remove("B");
        Call(Performance, "TryRestart", Client, DateTime.UtcNow);
        Check("the open Roblox of a removed account isn't closed to be restarted", ((string)(Kind.GetField("Status", Any)?.GetValue(Client) ?? Kind.GetProperty("Status", Any)?.GetValue(Client))).Contains("was removed"));

        Call(typeof(AccountManager), "ForgetRemoved");
        Check("launched after that: the reason is still that it was removed", B.JoinServer(1).GetAwaiter().GetResult() == "ERROR: The account was removed");
    }

    private static void HiveServerCall(string Name, params object[] With) => Call(App("Hive.HiveServer"), Name, With);

    /// <summary>Saves on several threads, removals, undos and restores at the same time: what is on disk at the end is the list.</summary>
    private static void Together()
    {
        Clean("A");
        Listed = Enumerable.Range(1, 300).Select(i => Make("P" + i, i)).ToList();
        bool Done = false;

        Task[] Savers = Enumerable.Range(0, 3).Select(i => Task.Run(() =>
        {
            for (int Round = 0; !Volatile.Read(ref Done); Round++)
            {
                ((Account[])Call(typeof(AccountManager), "AccountsSnapshot"))[^1].Alias = $"{i}-{Round}";
                AccountManager.RequestSave(true);
                if (Round % 3 == i) AccountManager.FlushAccounts();
            }
        })).ToArray();

        for (int i = 0; i < 40; i++)
        {
            AccountManager.RemoveAccounts(Listed.ToArray().Where(Each => Each.RobloxId <= 20));
            if (i % 4 == 0) AccountManager.AddImported(new List<Account> { Make("P5", 5), Make("R" + i, 1000 + i) }); // a restore meanwhile
            AccountManager.UndoRemove();
        }

        Volatile.Write(ref Done, true);
        Task.WaitAll(Savers);
        AccountManager.FlushAccounts();

        string InMemory = string.Join(",", Listed.Select(Each => Each.Username));
        Check("saves, removals, undos and restores at once: none lost or doubled", Listed.Count == 310 && Listed.Select(Each => Each.RobloxId).Distinct().Count() == 310);
        Check("and the file is the list", Restart() && string.Join(",", Listed.Select(Each => Each.Username)) == InMemory);
    }

    #region Killed while saving

    private const int KeptAccounts = 300;

    /// <summary>The program that is killed: it saves, removes and undoes without end. Accounts from P2 on are never removed.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Saver(string Folder)
    {
        Environment.CurrentDirectory = Folder;
        AccountManager.LoadSettings();
        Listed = Enumerable.Range(1, KeptAccounts).Select(i => Make("P" + i, i)).ToList();

        for (int i = 0; ; i++)
        {
            Listed[^1].Alias = "round " + i;
            if (i % 3 == 0 && File.Exists(Backup_)) Age();
            SaveNow();
            AccountManager.RemoveAccounts(new[] { Listed[0] });
            if (i == 0) File.WriteAllText("started", "");
            AccountManager.UndoRemove();
        }
    }

    private static void Killed(string Self, string AppDir)
    {
        int Rounds = int.TryParse(Environment.GetEnvironmentVariable("RAM_TEST_KILLS"), out int Many) ? Many : 25, Lost = 0, HalfNew = 0, HalfBackup = 0;
        Random Dice = new Random();

        for (int i = 0; i < Rounds; i++)
        {
            foreach (string Each in Directory.GetFiles(".", "AccountData*")) File.Delete(Each);
            File.Delete("started");

            ProcessStartInfo Info = new ProcessStartInfo(Self) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (string Each in new[] { AppDir, "-saver", Environment.CurrentDirectory }) Info.ArgumentList.Add(Each);

            using Process Child = Process.Start(Info);

            bool Started = SpinWait.SpinUntil(() => File.Exists("started") || Child.HasExited, 20000) && !Child.HasExited;

            Thread.Sleep(Dice.Next(60));
            SpinWait.SpinUntil(() => false, TimeSpan.FromMicroseconds(Dice.Next(1000)));
            Child.Kill();
            Child.WaitForExit();

            if (!Started) { Lost++; continue; }

            if (File.Exists(Temp_)) HalfNew++;
            try { if (!Decoded(Backup_).Contains("COOKIE-P2\"")) HalfBackup++; } catch (Exception) { HalfBackup++; }

            bool Whole = File.Exists(Main_) && Restart() && Enumerable.Range(2, KeptAccounts - 1).All(Id => Listed.Exists(Each => Each.RobloxId == Id && Each.SignInCookie == "COOKIE-P" + Id));

            if (Whole) { Listed.Add(Make("N", 9999)); SaveNow(); Whole = Decoded(Main_).Contains("COOKIE-N\""); } // and it goes on from there
            if (!Whole) Lost++;
        }

        Console.WriteLine($"Killed {Rounds} times while saving: {HalfNew} left an unfinished new file, {HalfBackup} an unfinished or missing backup");
        Check($"killed {Rounds} times while saving: every account is there each time ({Lost} not)", Lost == 0);
    }

    #endregion
}
