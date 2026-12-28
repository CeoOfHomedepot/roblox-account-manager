using log4net;
using log4net.Appender;
using log4net.Config;
using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for undoing the removal of accounts. See run-tests.ps1.</summary>
internal static partial class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static readonly MemoryAppender Log = new MemoryAppender();
    private static MainWindow Shell;

    [STAThread]
    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        if (Args.Length == 3 && Args[1] == "-saver") return Saver(Args[2]);
        if (Args.Length == 3 && Args[1] == "-password-saver") return PasswordSaver(Args[2]);

        return Run(AppDir, Args.Length > 1 ? Path.GetFullPath(Args[1]) : null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string AppDir, string Picture)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMUndoTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        Environment.SetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH", "1"); // Account Control starts nothing
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\nSavePasswords=true\r\nHiddenGroups=[\"Hush\"]\r\n");

        BasicConfigurator.Configure(LogManager.GetRepository(typeof(AccountManager).Assembly), Log);

        try
        {
            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            bool OnlyPassword = Environment.GetEnvironmentVariable("RAM_TEST_ONLY_PASSWORD") is "1" or "screens" or "kills", Whole = !OnlyPassword;
            string Only = Environment.GetEnvironmentVariable("RAM_TEST_ONLY_PASSWORD");

            if (!OnlyPassword)
            {
                Exact();
                Disk();
                SaveFails();
                Dropped();
                NothingLeft();
                AddedAgain();
                ChangedMeanwhile();
                Followers();
                Progress();
                ScriptTexts();
                Busy();
            }

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); // as while the app runs
            AnswerBoxes();

            if (Only is not ("screens" or "kills")) AppPassword();
            if (Only == "screens") PasswordScreens(Ours, Picture); // a window of its own, so not in the same run as Bar
            if (Whole || Only == "kills") PasswordKills(Environment.ProcessPath, AppDir, int.TryParse(Environment.GetEnvironmentVariable("RAM_TEST_KILLS"), out int Many) ? Many : 15);

            if (!OnlyPassword)
            {
                Faults(Environment.ProcessPath, AppDir);
                OldFiles();
                Bar(Ours, Picture);
            }

            string[] Errors = Log.GetEvents().Where(Each => Each.Level >= log4net.Core.Level.Error && !Each.RenderedMessage.Contains("Failed to look up") && !Each.RenderedMessage.StartsWith("Health check of") && !Each.RenderedMessage.StartsWith("Failed to save accounts: System.")).Select(Each => Each.RenderedMessage).ToArray();
            Check("nothing went wrong in the app: " + string.Join(" | ", Errors), Errors.Length == 0);
            Check("no cookie in the log", !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains("COOKIE")));
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (IOException x) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static bool Pump(int Ms, Func<bool> Until = null)
    {
        Stopwatch Time = Stopwatch.StartNew();

        while (Time.ElapsedMilliseconds < Ms && Until?.Invoke() != true)
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }

        return Until?.Invoke() != false;
    }

    #region The app's insides

    private static List<Account> Listed { get => AccountManager.ListedAccounts; set => AccountManager.ListedAccounts = value; }
    private static T Static<T>(Type Of, string Name) => (T)Of.GetField(Name, Any).GetValue(null);
    private static T Part<T>(object Of, string Name) => (T)Of.GetType().GetField(Name, Any).GetValue(Of);
    private static object Call(Type Of, string Name, params object[] With) => Of.GetMethod(Name, Any).Invoke(null, With);
    private static Type App(string Name) => typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager." + Name, true);
    private static DispatcherTimer Clock => Static<DispatcherTimer>(typeof(AccountManager), "UndoTimer");

    private static Account Make(string Name, long Id, string Group = "Default") => new Account { Username = Name, RobloxId = Id, Group = Group, SignInCookie = "COOKIE-" + Name, SignInWorked = true };
    private static List<Account> Letters(string Names) => Names.Select((Each, i) => Make(Each.ToString(), i + 1)).ToList();
    private static string Order => string.Concat(Listed.Select(Each => Each.Username));
    private static void Remove(string Names) => AccountManager.RemoveAccounts(Listed.Where(Each => Names.Contains(Each.Username)).ToList());

    /// <summary>What an account file holds, as text; empty when it isn't there.</summary>
    private static string Decoded(string Name) => File.Exists(Name) ? (string)Call(typeof(AccountManager), "DecodeAccountFile", File.ReadAllBytes(Name), "") : "";

    /// <summary>Whether any file in the app's folder holds the text, as it is or inside an account file.</summary>
    private static bool OnDisk(string Text) => Directory.GetFiles(".", "*", SearchOption.AllDirectories).Any(Each =>
        Encoding.Latin1.GetString(File.ReadAllBytes(Each)).Contains(Text) || (Path.GetFileName(Each).StartsWith("AccountData") && Decoded(Each).Contains(Text)));

    #endregion

    private static void Exact()
    {
        Random Dice = new Random(7);
        int Wrong = 0;

        for (int Round = 0; Round < 300; Round++)
        {
            List<Account> All = Enumerable.Range(1, Dice.Next(1, 14)).Select(i => Make("P" + i, i, "G" + i % 3)).ToList();

            foreach (Account Each in All)
            {
                Each.Alias = "alias " + Each.RobloxId; Each.Description = "about"; Each.Password = "pw"; Each.Hidden = Dice.Next(4) == 0; Each.AutoRejoin = Dice.Next(4) == 0;
                Each.SavedValues["SavedPlaceId"] = "12"; Each.TrackerId = "9" + Each.RobloxId; Each.LastUse = new DateTime(2026, 1, 1).AddDays(Each.RobloxId); Each.RequestToken = "t";
            }

            Listed = new List<Account>(All);
            string Before = JsonConvert.SerializeObject(All);
            List<Account> Gone = All.Where(Each => Dice.Next(3) == 0).OrderBy(Each => Dice.Next()).ToList();

            AccountManager.RemoveAccounts(Gone);
            if (Listed.Count != All.Count - Gone.Count) Wrong++;
            if (AccountManager.UndoRemove().Count != Gone.Count || !Listed.SequenceEqual(All) || JsonConvert.SerializeObject(Listed) != Before) Wrong++;
        }

        Check($"300 random removals are put back exactly ({Wrong} wrong)", Wrong == 0);

        // The same account listed twice from before (an old file): both are back, no more and no less
        Listed = Letters("ABC");
        Listed.Add(Make("A", 1));
        List<Account> Twice = new List<Account>(Listed);
        AccountManager.RemoveAccounts(new[] { Listed[0], Listed[3] }); AccountManager.UndoRemove();
        Check("a double from before comes back as it was", Listed.SequenceEqual(Twice));
        AccountManager.RemoveAccounts(new[] { Listed[0] }); AccountManager.UndoRemove();
        Check("one half of a double too", Listed.SequenceEqual(Twice));

        Check("undo twice does nothing", AccountManager.UndoRemove().Count == 0 && Listed.Count == 4);

        Listed = Enumerable.Range(1, 5000).Select(i => Make("P" + i, i)).ToList();
        List<Account> Many = new List<Account>(Listed);
        AccountManager.RemoveAccounts(Many.Where(Each => Each.RobloxId % 2 == 0));
        Stopwatch Took = Stopwatch.StartNew();
        AccountManager.UndoRemove();
        Check($"2500 of 5000 are put back quickly, saving included ({Took.ElapsedMilliseconds} ms)", Listed.SequenceEqual(Many) && Took.ElapsedMilliseconds < 2000);
    }

    private static void Disk()
    {
        foreach (string Each in Directory.GetFiles(".", "AccountData*")) File.Delete(Each);

        Listed = Letters("ABC");
        AccountManager.AnySignedIn = Listed[0];
        AccountManager.RequestSave(true, true); AccountManager.FlushAccounts();
        File.Copy("AccountData.json", "AccountData.json.backup", true);
        Check("the test sees what is on disk", OnDisk("COOKIE-B"));

        bool Right = true;

        for (int i = 0; i < 16; i++) // whatever the length, one that Windows encrypts quickly, and read back the same
        {
            Listed[0].Alias = new string('x', i);
            byte[] Text = (byte[])typeof(AccountManager).GetMethod("AccountsAsJson", Any).Invoke(null, new object[] { 0 });
            Right &= Text.Length % 16 >= 8 && JsonConvert.SerializeObject(JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Text))) == JsonConvert.SerializeObject(Listed);
        }

        Check("the saved text reads back the same at every length", Right);
        Listed[0].Alias = "";

        Remove("B");
        Check("removed: in no file from that moment, others still are", !OnDisk("COOKIE-B") && Decoded("AccountData.json").Contains("COOKIE-A") && Decoded("AccountData.json.backup").Contains("COOKIE-C"));

        Listed[0].Alias = "changed"; AccountManager.RequestSave(true); AccountManager.FlushAccounts();
        Check("nor after another save while it can be undone", !OnDisk("COOKIE-B") && Decoded("AccountData.json").Contains("changed"));

        object Json = typeof(AccountManager).GetMethod("AccountsAsJson", Any).Invoke(null, new object[] { 0 });
        Check("nor in what a password backup would hold", !Encoding.UTF8.GetString((byte[])Json).Contains("COOKIE-B"));

        AccountManager.UndoRemove();
        Check("undone: in the file and its backup again", Decoded("AccountData.json").Contains("COOKIE-B") && Decoded("AccountData.json.backup").Contains("COOKIE-B"));

        Remove("ABC");
        Check("all removed: an empty file and no backup", Decoded("AccountData.json").Trim() == "[]" && !File.Exists("AccountData.json.backup") && AccountManager.AnySignedIn == null);
        AccountManager.UndoRemove();
        Check("and all back", Order == "ABC" && Decoded("AccountData.json").Contains("COOKIE-C"));

        Remove("C");
        Call(typeof(AccountManager), "ForgetRemoved"); // what closing the app does
        AccountManager.RequestSave(true, true); AccountManager.FlushAccounts();
        Check("after the app closed nothing can be undone, and it is in no file", AccountManager.UndoRemove().Count == 0 && !OnDisk("COOKIE-C"));
    }

    /// <summary>The backup can't be written as an account is removed (another program has it open): the next save still cleans it.</summary>
    private static void SaveFails()
    {
        Listed = Letters("ABC");
        AccountManager.RequestSave(true, true); AccountManager.FlushAccounts();
        File.Copy("AccountData.json", "AccountData.json.backup", true);

        using (new FileStream("AccountData.json.backup", FileMode.Open, FileAccess.Read, FileShare.None)) Remove("B");
        Check("the test sees the save fail", Decoded("AccountData.json.backup").Contains("COOKIE-B"));
        Check("the account file is saved all the same", !Decoded("AccountData.json").Contains("COOKIE-B"));
        ((System.Threading.Timer)typeof(AccountManager).GetField("SaveTimer", Any).GetValue(null)).Change(20, Timeout.Infinite); // the retry, without its minute
        SpinWait.SpinUntil(() => (int)typeof(AccountManager).GetField("SavePending", Any).GetValue(null) == 0, 3000);
        AccountManager.FlushAccounts(); // waits for the save that has begun. Not by reading the file: it can't be replaced meanwhile
        Check("a removal that could not be saved leaves nothing after the next save", !OnDisk("COOKIE-B"));
        AccountManager.UndoRemove();

        // A removal while another thread is saving: with the save's list read before it and its backup written after
        Listed = Enumerable.Range(1, 1500).Select(i => Make("P" + i, i)).ToList();
        int Left = 0;

        for (int i = 1; i <= 40; i++)
        {
            Listed[^1].Alias = "a" + i;
            Task Saving = Task.Run(() => { AccountManager.RequestSave(true); AccountManager.FlushAccounts(); });
            Thread.Sleep(i % 8);
            string Name = Listed[0].Username + "\"";
            AccountManager.RemoveAccounts(new[] { Listed[0] });
            Saving.Wait();
            AccountManager.FlushAccounts();
            if (Decoded("AccountData.json").Contains("COOKIE-" + Name) || Decoded("AccountData.json.backup").Contains("COOKIE-" + Name)) Left++;
        }

        Check($"nor does one while another save is running ({Left} of 40 left something)", Left == 0);

        // Exit right after: another thread took the save, and is still writing
        using ManualResetEventSlim Writing = new ManualResetEventSlim();
        Task Writer = Task.Run(() => { lock (typeof(AccountManager).GetField("saveLock", Any).GetValue(null)) { Writing.Set(); Thread.Sleep(300); } });
        Writing.Wait();
        System.Diagnostics.Stopwatch Waited = System.Diagnostics.Stopwatch.StartNew();
        AccountManager.FlushAccounts();
        Check("saving now waits for a save that is being written", Waited.ElapsedMilliseconds > 150);
        Writer.Wait();

        Writing.Reset();
        Writer = Task.Run(() => { lock (typeof(AccountManager).GetField("saveLock", Any).GetValue(null)) { Writing.Set(); Thread.Sleep(300); } });
        Writing.Wait();
        Waited.Restart();
        AccountManager.RequestSave(true);
        Check("only asking for a save doesn't", Waited.ElapsedMilliseconds < 150);
        Writer.Wait();
    }

    /// <summary>Something still holds the removed account (a window, its open Roblox, a launch): it can't be used once the undo is over.</summary>
    private static void NothingLeft()
    {
        bool Empty(Account Of) => Of.SignInCookie == null && Of.RequestToken == null && Of.Password == "" && Of.GetType().GetField("TokenCookie", Any).GetValue(Of) == null;
        void Fill(Account Of) { Of.Password = "pw"; Of.RequestToken = "t"; Of.GetType().GetField("TokenCookie", Any).SetValue(Of, Of.SignInCookie); }

        Listed = Letters("ABCD");
        Account A = Listed[0], B = Listed[1], C = Listed[2], D = Listed[3];
        foreach (Account Each in Listed) Fill(Each);

        Remove("A");
        Check("whole while it can be undone", A.SignInCookie == "COOKIE-A" && A.Password == "pw");
        AccountManager.AnySignedIn = D;
        Call(typeof(AccountManager), "Used", A);
        Check("a request of it that ends late doesn't make the app use it", AccountManager.AnySignedIn == D);
        Call(typeof(AccountManager), "Used", B);
        Check("one of a listed account does", AccountManager.AnySignedIn == B);
        Check("a launch it was waiting in leaves it out", A.JoinServer(1).GetAwaiter().GetResult() == "ERROR: The account was removed");
        AccountManager.UndoRemove();
        Check("undone: nothing is taken off it", A.SignInCookie == "COOKIE-A" && A.Password == "pw");

        Remove("A"); Remove("B");
        Check("a newer removal empties the one before, not itself", Empty(A) && B.SignInCookie == "COOKIE-B");
        Clock.Stop(); Clock.Interval = TimeSpan.FromMilliseconds(60); Clock.Start();
        Check("the time being up empties it", Pump(2000, () => AccountManager.Undoable.Count == 0) && Empty(B));
        Clock.Interval = TimeSpan.FromSeconds(10); Clock.Stop();
        Remove("C"); Call(typeof(AccountManager), "ForgetRemoved");
        Check("and closing the app", Empty(C) && D.SignInCookie == "COOKIE-D");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RemoveFirst()
    {
        AccountManager.PickedAccount = AccountManager.AnySignedIn = Listed[0];
        AccountManager.PickedAccounts = new List<Account> { Listed[0], Listed[1] };
        WeakReference First = new WeakReference(Listed[0]);
        AccountManager.RemoveAccounts(new[] { Listed[0] });
        return First;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // so no account stays on the caller's stack
    private static bool NotUsed(string Name) => AccountManager.PickedAccount == null && AccountManager.PickedAccounts.Count == 1 && AccountManager.PickedAccounts.Append(AccountManager.AnySignedIn).All(Each => Each.Username != Name);

    private static bool IsGone(WeakReference Of) { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } return !Of.IsAlive; }

    private static void Dropped()
    {
        Listed = Letters("ABCD");
        int Told = 0;
        Action Count = () => Told++;
        AccountManager.UndoChanged += Count;

        WeakReference First = RemoveFirst();
        Check("for 10 seconds", Clock.Interval == TimeSpan.FromSeconds(10) && Clock.IsEnabled);
        Check("it is not selected or used for requests any more", NotUsed("A"));
        Check("kept meanwhile", !IsGone(First) && Told == 1);

        Clock.Interval = TimeSpan.FromMilliseconds(80);
        Check("then the time is up", Pump(2000, () => AccountManager.Undoable.Count == 0) && Told == 2);
        Check("nothing runs on", !Clock.IsEnabled);
        Check("and it is gone from memory", IsGone(First));
        Check("too late to undo", AccountManager.UndoRemove().Count == 0 && Order == "BCD");

        Clock.Interval = TimeSpan.FromSeconds(10);
        First = RemoveFirst(); // B
        Remove("C");
        Check("a newer removal lets go of the one before", IsGone(First) && AccountManager.UndoRemove().Single().Username == "C" && Order == "CD");
        Check("nothing runs after an undo", !Clock.IsEnabled);

        Remove("C");
        AccountManager.RemoveAccounts(new[] { Make("X", 99) });
        Check("removing what isn't there changes nothing", AccountManager.UndoRemove().Count == 1);

        AccountManager.UndoChanged -= Count;
        AccountManager.PickedAccounts = new List<Account>();
    }

    private static void AddedAgain()
    {
        Listed = Letters("ABCD");
        Account B = Listed[1];
        B.Alias = "Farmer"; B.Group = "Mine"; B.Password = "typed"; B.SavedValues["x"] = "1"; B.LastUse = new DateTime(2026, 1, 1);

        Remove("BC");
        AccountManager.AddByCookie("COOKIE-NEW", "", "{\"Name\":\"B2\",\"UserId\":2}"); // signed in again, and renamed on Roblox
        AccountManager.UndoRemove();
        Check("signed in again meanwhile: once, in its old place, with the new sign-in and everything it had", Order == "AB2CD" && Listed[1] == B && B.SignInCookie == "COOKIE-NEW" && B.Alias == "Farmer" && B.Group == "Mine" && B.Password == "typed" && B.SavedValues["x"] == "1");
        Check("the last account used is the listed one", Listed.Contains(AccountManager.AnySignedIn));

        B.LastUse = DateTime.Now;
        Remove("B2");
        AccountManager.AddImported(new List<Account> { new Account { Username = "b2", SignInCookie = "COOKIE-OLD", LastUse = new DateTime(2020, 1, 1) }, Make("E", 5) }); // what restoring an older backup adds
        AccountManager.UndoRemove();
        Check("an older copy from a file doesn't replace its sign-in", Order == "AB2CDE" && Listed[1] == B && B.SignInCookie == "COOKIE-NEW");

        B.SignInCookie = null;
        Remove("B2");
        AccountManager.AddImported(new List<Account> { new Account { Username = "B2", RobloxId = 2, SignInCookie = "COOKIE-OLD", LastUse = new DateTime(2020, 1, 1) } });
        AccountManager.UndoRemove();
        Check("unless it had none", Order == "AB2CDE" && B.SignInCookie == "COOKIE-OLD");

        B.SignInCookie = null;
        Remove("B2");
        AccountManager.AddImported(new List<Account> { new Account { Username = "B2", SignInCookie = "COOKIE-NAMED" } });
        AccountManager.UndoRemove();
        Check("a copy without a user id doesn't take the one it had", B.SignInCookie == "COOKIE-NAMED" && B.RobloxId == 2);

        Remove("AC");
        AccountManager.AddImported(new List<Account> { Make("C", 3), Make("A", 1) });
        AccountManager.UndoRemove();
        Check("two added again in another order", Order == "AB2CDE");
    }

    private static void ChangedMeanwhile()
    {
        Listed = Letters("ABCDE");
        Remove("BC"); AccountManager.MoveAccounts(new List<Account> { Listed[0] }, Listed[2], true); // A to the end
        AccountManager.UndoRemove();
        Check("moved: they follow the one they came after: " + Order, Order == "DEABC");

        Listed = Letters("DACB");
        Remove("C"); AccountManager.SortAccountsAlphabetically();
        AccountManager.UndoRemove();
        Check("sorted: " + Order, Order == "ACBD");

        Listed = Letters("ABC");
        Remove("A"); Listed.Add(Make("N", 9)); AccountManager.UndoRemove();
        Check("one added at the end stays there", Order == "ABCN");

        // Passwords deleted from Settings
        Listed = Letters("AB"); Listed[1].Password = "pw-horse";
        Remove("B");
        Check("deleting saved passwords covers it", AccountManager.ForgetPasswords() == 1 && AccountManager.UndoRemove().Single().Password == "");
    }

    private static void Followers()
    {
        // Hidden and collapsed groups, and their order
        Listed = Letters("ABC");
        Listed[1].Group = "Hush"; Listed[2].Group = "Other";
        Account B = Listed[1];
        AccountGroups.For("Hush").IsCollapsed = true;
        AccountGroups.MoveGroup("Hush", "Default", false);

        Remove("B");
        HiddenAccounts.HideGroups(new[] { "Other" }); AccountGroups.For("Other").IsCollapsed = true; AccountGroups.MoveGroup("Other", "Default", false);
        Check("what is saved about its group is kept", HiddenAccounts.IsGroupHidden("Hush") && AccountManager.General.Get("CollapsedGroups").Contains("Hush") && AccountManager.General.Get("GroupOrder").Contains("Hush"));
        AccountManager.UndoRemove();
        Check("back on the Hidden tab, in its group", HiddenAccounts.IsHidden(B) && !B.Hidden && AccountGroups.For("Hush").IsCollapsed);

        Account Mate = Make("M", 8, "Hush");
        Listed.Add(Mate);
        Remove("B"); HiddenAccounts.Unhide(new[] { Mate }); AccountManager.UndoRemove();
        Check("still hidden when its group stopped being", HiddenAccounts.IsHidden(B) && !HiddenAccounts.IsHidden(Mate));

        // Roblox renews the cookie of an account that was just removed
        Remove("B");
        bool Took = (bool)Call(typeof(CookieRotation), "Accept", "COOKIE-B", "COOKIE-RENEWED", "a test");
        AccountManager.FlushAccounts();
        Check("a renewed cookie reaches it, not the disk", Took && B.SignInCookie == "COOKIE-RENEWED" && !OnDisk("COOKIE-RENEWED"));
        AccountManager.UndoRemove();
        Check("and is saved once it is back", Decoded("AccountData.json").Contains("COOKIE-RENEWED"));
        Remove("B"); Call(typeof(AccountManager), "ForgetRemoved");
        Check("after that a renewal is nobody's", !(bool)Call(typeof(CookieRotation), "Accept", "COOKIE-RENEWED", "COOKIE-LATE", "a test") && !OnDisk("COOKIE-LATE"));

        // Main account and performance settings
        Listed = Letters("ABC");
        B = Listed[1];
        PerformanceStore Store = new PerformanceStore();
        typeof(PerformanceManager).GetProperty("Store").SetValue(null, Store);
        Store.SetMain(2, true); Store.SetPreset(3, PerformancePreset.Background);
        void Pass() => Call(typeof(PerformanceManager), "ForgetRemovedMain");

        Remove("BC"); Pass();
        Check("still the main account while it can be undone", Store.IsMain(2));
        AccountManager.UndoRemove(); Pass();
        Check("main account and preset are back", Store.IsMain(2) && Store.GetPreset(3) == PerformancePreset.Background);
        Remove("B"); Call(typeof(AccountManager), "ForgetRemoved"); Pass();
        Check("not the main account any more once it is over", !Store.IsMain(2));

        // Presets (and the schedules that start them), Roblox that is running
        Listed = Letters("ABC");
        B = Listed[1]; B.TrackerId = "777"; B.AutoRejoin = true;
        LaunchPreset Preset = LaunchPresets.Create("Farm", Listed, 5, "Game", "");
        Remove("B");
        LaunchPresets.AccountsOf(Preset, out int Missing);
        Check("a preset starts without it", Missing == 1);
        Check("its open Roblox is still known as its own", Call(App("Classes.ClientMonitor"), "OwnerOf", "777") == B);

        // Crash rejoin: the monitor may have stopped looking. Marked as busy, so it only notes that it was asked, and looks at no real Roblox
        Type Monitor = App("Classes.ClientMonitor");
        foreach (string Each in new[] { "Started", "Busy" }) Monitor.GetField(Each, Any).SetValue(null, true);
        Check("nobody wants crashes noticed meanwhile", !(bool)App("Classes.AutoRejoin").GetProperty("AnyOn").GetValue(null));
        AccountManager.UndoRemove();
        Check("crashes are looked for again", Static<bool>(Monitor, "Again"));
        Check("and the preset is whole", LaunchPresets.AccountsOf(Preset, out Missing).Count == 3 && Missing == 0);
        foreach (string Each in new[] { "Started", "Busy", "Again" }) Monitor.GetField(Each, Any).SetValue(null, false);
    }

    /// <summary>Other threads read, renew and add while accounts are removed and put back.</summary>
    private static void Busy()
    {
        Listed = Enumerable.Range(1, 200).Select(i => Make("P" + i, i)).ToList();
        bool Done = false;
        int Renewed = 0;
        Exception Wrong = null;

        Task Others = Task.Run(() =>
        {
            try
            {
                for (int i = 0; !Volatile.Read(ref Done); i++)
                {
                    Account Row = ((Account[])Call(typeof(AccountManager), "AccountsAndRemoved")).First(Each => Each.RobloxId == 7);
                    if ((bool)Call(typeof(CookieRotation), "Accept", Row.SignInCookie, "COOKIE-7-" + i, "a test")) Renewed++; else throw new Exception("a renewal was lost");
                    if (i % 50 == 0) AccountManager.AddByCookie("COOKIE-9", "", "{\"Name\":\"P9\",\"UserId\":9}");
                }
            }
            catch (Exception x) { Wrong = x; }
        });

        for (int i = 0; i < 60; i++) { AccountManager.RemoveAccounts(Listed.ToArray().Where(Each => Each.RobloxId < 20)); Thread.Sleep(3); AccountManager.UndoRemove(); }

        Volatile.Write(ref Done, true);
        Others.Wait();
        Check($"60 times over while other threads are busy: no renewal lost ({Renewed}), nothing doubled {Wrong?.Message}", Wrong == null && Listed.Select(Each => Each.RobloxId).SequenceEqual(Enumerable.Range(1, 200).Select(i => (long)i)));
    }

    #region On screen

    private static readonly List<string> Asked = new List<string>();

    private static bool SayNo;

    private static void AnswerBoxes() // with Yes, or No while SayNo is set
    {
        DispatcherTimer Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Timer.Tick += (s, e) =>
        {
            foreach (MessageDialog Box in Application.Current.Windows.OfType<MessageDialog>().ToList())
            {
                Asked.Add(Part<string>(Box, "PlainText"));
                Click(Part<Panel>(Box, "ButtonRow").Children.OfType<Button>().ElementAtOrDefault(SayNo ? 1 : 0) ?? Part<Panel>(Box, "ButtonRow").Children.OfType<Button>().First());
            }
        };
        Timer.Start();
    }

    private static void Click(ButtonBase On) => On.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static AccountsPage Page => (AccountsPage)typeof(MainWindow).GetMethod("ShowPage", Any).Invoke(Shell, new object[] { AppPage.Accounts });
    private static ListView List => Part<ListView>(Page, "AccountsView");
    private static UndoBar On(object Of) => Part<UndoBar>(Of, "Undo");
    private static string Says(object Of) { UndoBar Bar = On(Of); return Bar.IsVisible ? Part<TextBlock>(Bar, "What").Text : null; }
    private static void Undo(object Of) => Click(Ui.Descendants<Button>(On(Of)).Single());

    private static void Delete(params Account[] Rows)
    {
        List.SelectedItems.Clear();
        foreach (Account Each in Rows) List.SelectedItems.Add(Each);
        typeof(AccountsPage).GetMethod("Remove_Click", Any).Invoke(Page, new object[] { null, null });
        Pump(80);
    }

    private static void Bar(Application Ours, string Picture)
    {
        Listed = new List<Account> { Make("Alpha_real", 1), Make("Bravo_real", 2), Make("Carol_real", 3), Make("Dan_real", 4), Make("Secret_real", 5), Make("Quiet_real", 6, "Hush") };
        Account Alpha = Listed[0], Bravo = Listed[1], Carol = Listed[2], Dan = Listed[3], Secret = Listed[4];
        Secret.Hidden = true;
        HiddenAccounts.HideGroups(new[] { "Hush" });
        List<Account> All = new List<Account>(Listed);

        Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false, ShowActivated = false };
        typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
        Ours.MainWindow = Shell;
        Shell.Show();
        Pump(300);

        IEnumerable<Account> Rows() => List.Items.Cast<Account>();
        bool AllBack() => Listed.SequenceEqual(All) && Rows().SequenceEqual(All.Where(Each => !HiddenAccounts.IsHidden(Each)));

        Check("no bar to begin with", Says(Page) == null);
        Delete(Bravo);
        Check("asked first: " + Asked.LastOrDefault(), Asked.Count == 1 && !Listed.Contains(Bravo));
        Check("one removed: " + Says(Page), Says(Page) == "Removed Bravo_real" && !Rows().Contains(Bravo));

        if (Picture != null) { Pump(300); Save(Shell, Picture); }

        Part<CheckBox>(Page, "HideUsernamesBox").IsChecked = true;
        typeof(AccountsPage).GetMethod("HideUsernames_Click", Any).Invoke(Page, new object[] { null, null });
        Check("usernames hidden meanwhile: " + Says(Page), Says(Page) == "Removed Br****");

        Undo(Page); Pump(80);
        Check("undo puts it back in the list, selected, and the bar goes", AllBack() && Says(Page) == null && List.SelectedItems.Cast<Account>().SequenceEqual(new[] { Bravo }) && AccountManager.PickedAccount == Bravo);
        AccountManager.State.HideUsernames = false;

        Delete(Alpha, Carol);
        Check("two removed: " + Says(Page), Says(Page) == "Removed 2 accounts" && AccountManager.PickedAccounts.Count == 0);
        List.SelectedItem = Bravo;
        Undo(Page); Pump(80);
        Check("something else selected since stays selected", AllBack() && AccountManager.PickedAccount == Bravo);

        // Another page and back
        Delete(Carol);
        Shell.Navigate(AppPage.Logs); Pump(80);
        AccountsPage Kept = (AccountsPage)typeof(MainWindow).GetField("Pages", Any).GetValue(Shell).GetType().GetProperty("Item").GetValue(typeof(MainWindow).GetField("Pages", Any).GetValue(Shell), new object[] { AppPage.Accounts });
        Check("another page doesn't show it", !On(Kept).IsVisible);
        Shell.Navigate(AppPage.Accounts); Pump(80);
        Check("back in time it is still offered", Says(Page) == "Removed Carol_real");
        Shell.Navigate(AppPage.Logs); Pump(80);
        Call(typeof(AccountManager), "ForgetRemoved");
        Shell.Navigate(AppPage.Accounts); Pump(80);
        Check("back too late it is not", Says(Page) == null && !Rows().Contains(Carol));
        Listed.Insert(2, Carol); AccountManager.RaiseAccountsChanged(); Pump(80);

        // The Hidden tab
        Part<RadioButton>(Page, "HiddenTab").IsChecked = true; Pump(80);
        Delete(Secret);
        Check("on the Hidden tab: " + Says(Page), Says(Page) == "Removed Secret_real");
        Part<RadioButton>(Page, "AccountsTab").IsChecked = true; Pump(80);
        Check("the Accounts tab says nothing of it", Says(Page) == null && Part<TextBlock>(On(Page), "What").Text == "");
        Part<RadioButton>(Page, "HiddenTab").IsChecked = true; Pump(80);
        Undo(Page); Pump(80);
        Part<RadioButton>(Page, "AccountsTab").IsChecked = true; Pump(80);
        Check("and it goes back to the Hidden tab", AllBack());

        // Its group is hidden while the bar shows
        Delete(Bravo);
        Bravo.Group = "Shy"; Dan.Group = "Shy"; HiddenAccounts.HideGroups(new[] { "Shy" }); Pump(80);
        Check("a removed account whose group is hidden now is not named on the Accounts tab", Says(Page) == null && Part<TextBlock>(On(Page), "What").Text == "");
        HiddenAccounts.UnhideGroups(new[] { "Shy" }); Pump(80);
        Check("and is again when the group is shown", Says(Page) == "Removed Bravo_real");
        Undo(Page); Bravo.Group = Dan.Group = "Default"; AccountManager.RaiseAccountsChanged(); Pump(80);

        Shuffle(AllBack);

        // It runs out
        Delete(Bravo);
        Clock.Stop(); Clock.Interval = TimeSpan.FromMilliseconds(100); Clock.Start();
        Check("the bar goes when the time is up", Pump(2000, () => Says(Page) == null) && !Listed.Contains(Bravo));
        Clock.Interval = TimeSpan.FromSeconds(10); Clock.Stop();
        Listed.Insert(1, Bravo); AccountManager.RaiseAccountsChanged(); Pump(80);

        // Check Health (its checks can't reach anything here)
        Type Health = typeof(AccountHealthDialog);
        Health.GetMethod("Open").Invoke(null, new object[] { new List<Account> { Carol, Bravo }, null });
        AccountHealthDialog Dialog = Ours.Windows.OfType<AccountHealthDialog>().Single();
        Dialog.Left = -6000; Pump(150);
        IEnumerable<string> Shown() => Ui.Descendants<TextBlock>(Dialog).Select(Each => Each.Text);
        AccountManager.State.HideUsernames = true; Pump(80);
        Check("usernames hidden: the health window shows none", Shown().Contains("Ca****") && !Shown().Any(Each => Each.Contains("_real")) && !Part<System.Collections.IEnumerable>(Dialog, "Reports").Cast<HealthReport>().Any(Each => Each.ToText().Contains("_real")));
        AccountManager.State.HideUsernames = false; Pump(80);
        Check("and again when they are shown", Shown().Contains("Carol_real"));
        Delete(Alpha);
        Check("the health window says nothing of what the list removed", Says(Dialog) == null && Says(Page) == "Removed Alpha_real");
        Undo(Page); Pump(80);
        Button Bin = Ui.Descendants<Button>(Dialog).First(Each => Each.ToolTip as string == "Remove this account from the app" && ((HealthReport)Each.DataContext).Account == Bravo);
        Click(Bin); Pump(150);
        Check("removed there: offered there and in the list", Says(Dialog) == "Removed Bravo_real" && Says(Page) == "Removed Bravo_real" && !Listed.Contains(Bravo));
        Undo(Dialog); Pump(150);
        System.Collections.IEnumerable Reports = Part<System.Collections.IEnumerable>(Dialog, "Reports");
        Check("undone there: back in the list and among the checked accounts", AllBack() && Says(Dialog) == null && Says(Page) == null && Reports.Cast<HealthReport>().Count(Each => Each.Account == Bravo) == 1);
        Dialog.Close(); Pump(80);
        Check("a closed health window listens to nothing", !((Delegate)typeof(LaunchState).GetField("PropertyChanged", Any).GetValue(AccountManager.State)).GetInvocationList().Any(Each => Each.Target == Dialog));

        int Listening() => ((Delegate)typeof(AccountManager).GetField("UndoChanged", Any).GetValue(null))?.GetInvocationList().Length ?? 0;
        Check($"only the page on screen listens ({Listening()})", Listening() == 1);
        Shell.Navigate(AppPage.Logs); Pump(80);
        Check($"nothing listens from another page ({Listening()})", Listening() == 0);

        typeof(MainWindow).GetProperty("Exiting").SetValue(Shell, true);
    }

    /// <summary>Removing and undoing between tab switches, searches, folded groups and sorting, in any order.</summary>
    private static void Shuffle(Func<bool> AllBack)
    {
        Random Dice = new Random(11);
        TextBox Search = Part<TextBox>(Page, "SearchBox");
        List<Account> Whole = new List<Account>(Listed);
        string Wrong = null, Did = "";
        string[] Groups = Whole.Select(Each => Each.Group).Distinct().ToArray();
        GridViewColumnHeader Head = new GridViewColumnHeader { Tag = "Username" };

        for (int i = 0; i < 250 && Wrong == null; i++)
        {
            string Step;

            switch (Dice.Next(7))
            {
                case 0:
                case 1:
                    Account[] Rows = List.Items.Cast<Account>().Where(Each => Dice.Next(3) == 0).ToArray();
                    AccountManager.RemoveAccounts(Rows); Step = "remove " + string.Join("+", Rows.Select(Each => Each.Username[0])); break;
                case 2: if (AccountManager.Undoable.Count > 0) Click(Ui.Descendants<Button>(On(Page)).FirstOrDefault() ?? new Button()); AccountManager.UndoRemove(); Step = "undo"; break;
                case 3: Part<RadioButton>(Page, Dice.Next(2) == 0 ? "HiddenTab" : "AccountsTab").IsChecked = true; Step = "tab"; break;
                case 4: Search.Text = new[] { "", "a", "real", "zz" }[Dice.Next(4)]; Step = "search " + Search.Text; break;
                case 5: AccountGroup Group = AccountGroups.For(Groups[Dice.Next(Groups.Length)]); Group.IsCollapsed = !Group.IsCollapsed; Step = "fold " + Group.Name; break;
                default: typeof(AccountsPage).GetMethod("Header_Click", Any).Invoke(Page, new object[] { Head, null }); Step = "sort"; break;
            }

            if (Dice.Next(3) == 0) List.SelectAll();
            if (Dice.Next(3) > 0) Pump(10); // or the next step comes before the list was drawn again

            Did += Step + "; ";

            if (i % 5 > 0) continue;

            Pump(30);

            bool Hidden = Part<RadioButton>(Page, "HiddenTab").IsChecked == true;
            Account[] Chosen = List.SelectedItems.Cast<Account>().ToArray();

            if (!List.Items.Cast<Account>().ToHashSet().SetEquals(Listed.Where(Each => HiddenAccounts.IsHidden(Each) == Hidden && (Search.Text == "" || (bool)Call(typeof(AccountsPage), "Matches", Each, Search.Text))))) Wrong = "another list on screen";
            else if (Chosen.Any(Each => !Listed.Contains(Each) || AccountGroups.For(Each.Group).IsCollapsed) || !Chosen.ToHashSet().SetEquals(AccountManager.PickedAccounts)) Wrong = $"another selection: on screen {string.Join("+", Chosen.Select(Each => Each.Username[0]))}, in use {string.Join("+", AccountManager.PickedAccounts.Select(Each => Each.Username[0]))}, listed {string.Join("+", Listed.Select(Each => Each.Username[0]))}, {(Hidden ? "Hidden" : "Accounts")} tab";
            else if (Listed.Concat(AccountManager.Undoable).Distinct().Count() != Listed.Count + AccountManager.Undoable.Count) Wrong = "listed and removed";
            else if (Says(Page) != null && AccountManager.Undoable.Any(Each => HiddenAccounts.IsHidden(Each) != Hidden)) Wrong = "the bar on the wrong tab";

            foreach (Account Each in Whole.Where(Each => !Listed.Contains(Each) && !AccountManager.Undoable.Contains(Each)).ToList()) // gone for good: there again for the next steps
            {
                Listed.Add(Each);
                Each.SignInCookie = "COOKIE-" + Each.Username;
            }

            AccountManager.RaiseAccountsChanged();
        }

        Check($"250 removals, undos, tabs, searches, folds and sorts in any order: {Wrong} {(Wrong == null ? "" : "after " + Did)}", Wrong == null);

        AccountManager.UndoRemove();
        Search.Text = "";
        foreach (string Each in Groups) AccountGroups.For(Each).IsCollapsed = false;
        while (Part<string>(Part<object>(Page, "Order"), "Column") != null) typeof(AccountsPage).GetMethod("Header_Click", Any).Invoke(Page, new object[] { Head, null });
        Part<RadioButton>(Page, "AccountsTab").IsChecked = true;
        List.SelectedItems.Clear();
        Listed.Clear(); Listed.AddRange(Whole);
        AccountManager.RaiseAccountsChanged(); Pump(80);
        Check("and all is as it was", AllBack());
    }

    private static void Save(FrameworkElement Of, string File)
    {
        RenderTargetBitmap Drawn = new RenderTargetBitmap((int)Of.ActualWidth, (int)Of.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        Drawn.Render(Of);
        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(Drawn));
        using FileStream To = System.IO.File.Create(File);
        Png.Save(To);
    }

    #endregion
}
