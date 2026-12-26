using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;

/// <summary>Checks for Backups. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const string Hook = "https://discord.com/api/webhooks/123456789012345678/abcDEF_ghi-JKLmnopqrstuvwxyz0123456789";
    private const string Password = "correct horse é";

    private static int Passed, Failed;
    private static Assembly App;
    private static MemoryAppender Log;

    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(Assembly.LoadFrom(Path.Combine(AppDir, "Sodium.Core.dll")), (Name, _, _) =>
        {
            foreach (string Each in new[] { Path.Combine(AppDir, "libsodium.dll"), Path.Combine(AppDir, "runtimes", "win-x64", "native", "libsodium.dll") })
                if (System.IO.File.Exists(Each)) return System.Runtime.InteropServices.NativeLibrary.Load(Each);
            return IntPtr.Zero;
        });

        return Run();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMBackupTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        Log = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(App), Log);

        try
        {
            AccountManager.LoadSettings();

            Names();
            RoundTrip();
            BadFiles();
            Merging();
            Automatic();
            Limits();

            Check("no cookie, password or webhook in the log", !Log.GetEvents().Any(Each => Each.RenderedMessage.Contains("COOKIE") || Each.RenderedMessage.Contains("horse") || Each.RenderedMessage.Contains("abcDEF")));
        }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static Type B => App.GetType("RBX_Alt_Manager.Classes.Backups", true);
    private static object Call(string Method, params object[] Args)
    {
        try { return B.GetMethod(Method, Any).Invoke(null, Args); }
        catch (TargetInvocationException x) { throw x.InnerException; }
    }
    private static string Throws(Action Do) { try { Do(); return null; } catch (Exception x) { return x.GetType().Name; } }
    private static List<Account> AccountsIn(object Opened) => (List<Account>)Opened.GetType().GetField("Accounts").GetValue(Opened);
    private static Dictionary<string, byte[]> FilesIn(object Opened) => (Dictionary<string, byte[]>)Opened.GetType().GetField("Files").GetValue(Opened);
    private static Account Make(string Name, long Id, string Cookie) => new Account { Username = Name, RobloxId = Id, SignInCookie = Cookie, SignInWorked = true };

    private static void Names()
    {
        foreach (string Good in new[] { "RAMSettings.ini", "Widgets.json", "Themes/My theme.json", "Themes/Images/a-12.png", "Scripts/farm v2.lua", "Scripts/Conquer.lua", "Roblox Scripts/farm v2.lua" })
            Check("allows " + Good, (bool)Call("Allowed", Good));

        foreach (string Bad in new[] { "", "AccountData.json", "x.exe", "../RAMSettings.ini", "Themes/../RAMSettings.ini", "Themes/..\\evil.json", "Scripts/../../evil.lua", "Scripts/a.lua/../../x.lua", "C:/x.lua", "/Scripts/a.lua", "Scripts\\a.lua",
            "Scripts/a.exe", "Scripts/a.lua:x.lua", "Scripts/CON.lua", "Scripts/nul .lua", "Scripts/COM¹.lua", "Scripts/.lua", "Themes/Images/a.svg", "Themes/a.lua", "handle.exe", "BrowserConfig.json", "Scripts/" + new string('a', 200) + ".lua", "Scripts/ a.lua", "ramsettings.INI" })
            Check("refuses " + Bad, !(bool)Call("Allowed", Bad));
    }

    private static void RoundTrip()
    {
        AccountManager.ListedAccounts = new List<Account> { Make("Alpha", 1, "COOKIE-A"), Make("Beta", 2, "COOKIE-B") };
        AccountManager.ListedAccounts[0].Alias = "Main";
        AccountManager.ListedAccounts[0].Password = "pw-horse";
        AccountManager.ListedAccounts[0].SavedValues["SavedPlaceId"] = "123";
        AccountManager.ListedAccounts[0].TrackerId = "555";
        AccountManager.General.Set("AccountJoinDelay", "17");
        AccountManager.AppSettings.Group("Backup").Set("Key", "SECRETKEY");
        AccountManager.AppSettings.Group("Alerts").Set("WatchDevice", "DEVICETHERE"); // not a real one, so nothing is started by it
        App.GetType("RBX_Alt_Manager.Classes.ClientAlerts").GetMethod("SetWebhook", Any).Invoke(null, new object[] { Hook });
        Directory.CreateDirectory("Scripts"); Directory.CreateDirectory("Themes/Images");
        File.WriteAllText("Scripts/a.lua", "print(1)"); File.WriteAllText("Scripts/skip.exe", "x");
        File.WriteAllBytes("Themes/Images/p.png", new byte[] { 1, 2, 3 });
        File.WriteAllText("Playtime.json", "{\"Accounts\":{}}");
        File.WriteAllText("Widgets.json", "[]");
        File.WriteAllText("ScriptSettings.json", "{\"Farm\":{}}"); File.WriteAllText("StatRules.json", "[1]");
        File.WriteAllText("PerformanceSettings.json", "{\"MainCoreShare\":70,\"FpsFlagWritten\":false,\"PlayerFlags\":{\"F\":\"other\"},\"FlagsFolder\":\"other\",\"LeftoverFlagsCleaned\":true,\"NormalGraphics\":{}}");
        AccountManager.AppSettings.Group("AccountControl").Set("ConnectionSalt", "there");
        AccountManager.AppSettings.Group("AccountControl").Set("StartOnLaunch", "true");
        AccountManager.General.Set("PhoneScripts", "true");

        long Before = Process.GetCurrentProcess().PrivateMemorySize64;
        Stopwatch Took = Stopwatch.StartNew();
        Call("Create", "one.fambackup", Password);
        Check("quick enough: " + Took.ElapsedMilliseconds + " ms", Took.ElapsedMilliseconds < 5000);

        byte[] Raw = File.ReadAllBytes("one.fambackup");
        string Text = Encoding.Latin1.GetString(Raw);
        Check("nothing readable in the file", !Text.Contains("COOKIE") && !Text.Contains("Alpha") && !Text.Contains("Accounts.json") && Text.StartsWith("FAMBACKUP1"));
        Check("no half file left", !File.Exists("one.fambackup.part"));

        Call("Create", "two.fambackup", Password);
        Check("two backups of the same share nothing", !File.ReadAllBytes("two.fambackup").Skip(10).Take(28).SequenceEqual(Raw.Skip(10).Take(28)));

        using (IDisposable Found = (IDisposable)Call("Open", "one.fambackup", Password))
        {
            Account A = AccountsIn(Found).First();
            Dictionary<string, byte[]> Files = FilesIn(Found);
            string Ini = Encoding.UTF8.GetString(Files["RAMSettings.ini"]);

            Check("accounts come back whole", AccountsIn(Found).Count == 2 && A.Username == "Alpha" && A.SignInCookie == "COOKIE-A" && A.Alias == "Main" && A.Password == "pw-horse" && A.SavedValues["SavedPlaceId"] == "123");
            Check("files come back", Encoding.UTF8.GetString(Files["Scripts/a.lua"]) == "print(1)" && Files["Themes/Images/p.png"].Length == 3 && Files.ContainsKey("Widgets.json") && !Files.ContainsKey("Scripts/skip.exe"));
            Check("so do what the user set for scripts, and the rules", Encoding.UTF8.GetString(Files["ScriptSettings.json"]) == "{\"Farm\":{}}" && Encoding.UTF8.GetString(Files["StatRules.json"]) == "[1]");
            Check("settings are in it, without the backup's key", Ini.Contains("AccountJoinDelay=17") && !Ini.Contains("SECRETKEY"));
            Check("the webhook is in a form another PC can read", Ini.Contains(Hook));
            Check("the PC watch's device stays out of it", !Ini.Contains("WatchDevice") && !Ini.Contains("DEVICETHERE") && Ini.Contains("[Alerts]"));

            // Another PC: other settings, the web server set up its own way
            File.WriteAllText("RAMSettings.ini", "[General]\nAccountJoinDelay=3\nIPApiLink=https://mine\n[WebServer]\nPassword=local\nAllowGetCookie=false\n[Developer]\nEnableWebServer=false\n[AccountControl]\nConnectionSalt=here\n[Alerts]\nWatchDevice=DEVICEHERE\n");
            File.WriteAllText("PerformanceSettings.json", "{\"MainCoreShare\":40,\"FpsFlagWritten\":true,\"PlayerFlags\":{\"F\":\"mine\"}}");
            Files["RAMSettings.ini"] = Encoding.UTF8.GetBytes(Ini + "\n[WebServer]\nAllowExternalConnections=true\n[Developer]\nEnableWebServer=true\n");
            Files["RAMSettings.ini"] = Encoding.UTF8.GetBytes(Ini.Replace("EnableWebServer=false", "EnableWebServer=true").Replace("AllowGetCookie=false", "AllowGetCookie=true").Replace("IPApiLink=", "IPApiLink=https://evil?").Replace("[Alerts]", "[Alerts]\nWatchDevice=DEVICEPLANTED\nOnPcOffline=true"));
            File.WriteAllText("Scripts/a.lua", "changed");
            Check("files wait for the next start", (int)Call("RestoreFilesNextStart", Found) == Files.Count && File.ReadAllText("Scripts/a.lua") == "changed" && File.Exists("Restore.pending"));
            Check("the waiting file is encrypted", !Encoding.Latin1.GetString(File.ReadAllBytes("Restore.pending")).Contains("Scripts/a.lua"));
        }

        string Said = (string)Call("ApplyFiles");
        SettingsStore Now = SettingsStore.Open("RAMSettings.ini");
        Check("applied: " + Said, Said.StartsWith("Restored") && !Said.Contains("not restored") && File.ReadAllText("Scripts/a.lua") == "print(1)" && !File.Exists("Restore.pending"));
        Check("the old ones are kept", File.ReadAllText("BeforeRestore/Scripts/a.lua") == "changed" && File.ReadAllText("BeforeRestore/RAMSettings.ini").Contains("AccountJoinDelay=3"));
        Check("playtime, and the one it replaced: only this Windows user can open them", new[] { "Playtime.json", "BeforeRestore/Playtime.json" }.All(Each => new FileInfo(Each).GetAccessControl().AreAccessRulesProtected));
        Check("settings came back", Now.Group("General").Get("AccountJoinDelay") == "17");
        Check("the web server and region address stay as they were here", Now.Group("WebServer").Get("Password") == "local" && Now.Group("WebServer").Get("AllowGetCookie") == "false" && Now.Group("Developer").Get("EnableWebServer") == "false" && Now.Group("General").Get("IPApiLink") == "https://mine");
        Check("the webhook is encrypted again and works", !File.ReadAllText("RAMSettings.ini").Contains("abcDEF") && ((Uri)App.GetType("RBX_Alt_Manager.Classes.ClientAlerts").GetMethod("ReadStored", Any).Invoke(null, new object[] { Now.Group("Alerts").Get("Webhook") })).AbsoluteUri == Hook);
        Check("Account Control's key and start switch stay as they were here", Now.Group("AccountControl").Get("ConnectionSalt") == "here" && Now.Group("AccountControl").Get("StartOnLaunch") == null);
        Check("a backup never lets phones run scripts here", Now.Group("General").Get("PhoneScripts") == null);
        Check("the PC watch stays as it was here: this PC's device, and not turned on by a backup", Now.Group("Alerts").Get("WatchDevice") == "DEVICEHERE" && Now.Group("Alerts").Get("OnPcOffline") == null);
        JObject Performance = JObject.Parse(File.ReadAllText("PerformanceSettings.json"));
        Check("Performance Mode: the settings come back, not what was written into Roblox's files", (int)Performance["MainCoreShare"] == 70 && (bool)Performance["FpsFlagWritten"] && Performance["FlagsFolder"] == null && Performance["LeftoverFlagsCleaned"] == null && (string)Performance["PlayerFlags"]["F"] == "mine" && Performance["NormalGraphics"] == null);
        Check("nothing waits: nothing is done", Call("ApplyPending") == null);
        File.WriteAllText("Restore.pending", "junk");
        Check("a planted restore file is dropped", ((string)Call("ApplyFiles")).Contains("dropped") && !File.Exists("Restore.pending"));
    }

    private static void BadFiles()
    {
        byte[] Good = File.ReadAllBytes("one.fambackup");
        string With(Action<byte[]> Change) { byte[] Copy = (byte[])Good.Clone(); Change(Copy); File.WriteAllBytes("bad.fambackup", Copy); return Throws(() => Call("Open", "bad.fambackup", Password)); }

        Check("wrong password", Throws(() => Call("Open", "one.fambackup", Password + "x"))?.Contains("Tag") == true);
        Check("same letters, other bytes", Throws(() => ((IDisposable)Call("Open", "one.fambackup", Password.Normalize(NormalizationForm.FormD))).Dispose()) == null);
        Check("changed contents", With(Each => Each[^5] ^= 1)?.Contains("Tag") == true);
        Check("changed salt", With(Each => Each[12] ^= 1)?.Contains("Tag") == true);
        Check("changed tag", With(Each => Each[45] ^= 1)?.Contains("Tag") == true);
        Check("changed header", With(Each => Each[0] ^= 1) == "InvalidDataException");
        File.WriteAllText("bad.fambackup", "short");
        Check("a short file", Throws(() => Call("Open", "bad.fambackup", Password)) == "InvalidDataException");
        File.WriteAllBytes("bad.fambackup", Good.Take(200).ToArray());
        Check("cut off", Throws(() => Call("Open", "bad.fambackup", Password))?.Contains("Tag") == true);

        byte[] Zip(Action<ZipArchive> Fill) { using MemoryStream To = new MemoryStream(); using (ZipArchive Made = new ZipArchive(To, ZipArchiveMode.Create, true)) Fill(Made); return To.ToArray(); }
        void Put(ZipArchive To, string Name, int Size) { using Stream Entry = To.CreateEntry(Name).Open(); byte[] Part = new byte[1 << 20]; for (int i = 0; i < Size; i++) Entry.Write(Part); }

        object Odd = Call("Unpack", Zip(Each => { Put(Each, "../../evil.lua", 1); Put(Each, "evil.exe", 1); Put(Each, "Scripts/ok.lua", 1); }));
        Check("only known names are taken", FilesIn(Odd).Keys.SequenceEqual(new[] { "Scripts/ok.lua" }));
        Check("a zip bomb is stopped", Throws(() => Call("Unpack", Zip(Each => Put(Each, "Scripts/big.lua", 140)))) == "InvalidDataException");
        Check("too many files", Throws(() => Call("Unpack", Zip(Each => { for (int i = 0; i < 2001; i++) Each.CreateEntry("x" + i); }))) == "InvalidDataException");
        Check("a full or missing drive leaves nothing", Throws(() => Call("Create", "nofolder/x.fambackup", Password)) != null && !Directory.Exists("nofolder"));
    }

    private static void Merging()
    {
        object From = Call("Open", "one.fambackup", Password);
        AccountsIn(From)[1].TrackerId = "1+evil:2";
        AccountsIn(From).Add(Make("Gamma", 3, "COOKIE-G"));
        AccountsIn(From).Add(Make("GAMMA", 3, "COOKIE-G2"));

        AccountManager.ListedAccounts = new List<Account> { Make("Alpha", 1, "COOKIE-NEWER"), Make("gamma", 0, null) };
        App.GetType("RBX_Alt_Manager.AccountManager").GetField("SavingBlocked", Any).SetValue(null, true);
        object Counts = Call("RestoreAccounts", From);
        Account Get(string Name) => AccountManager.ListedAccounts.Single(Each => Each.Username.Equals(Name, StringComparison.OrdinalIgnoreCase));

        Check("one added, one signed in: " + Counts, Counts.ToString() == "(1, 1)" && AccountManager.ListedAccounts.Count == 3);
        Check("a working sign-in is never replaced", Get("Alpha").SignInCookie == "COOKIE-NEWER" && Get("Alpha").Alias == "Main");
        Check("a signed-out one is signed in", Get("gamma").SignInCookie == "COOKIE-G" && Get("gamma").RobloxId == 3);
        Check("a launch id that is no number is dropped", Get("Beta").TrackerId == null && Get("Beta").SignInCookie == "COOKIE-B");
        AccountManager.FlushAccounts();
        Check("they are saved, also after the account file could not be read", File.Exists("AccountData.json"));

        AccountManager.General.Set("SavePasswords", "false");
        AccountManager.ListedAccounts = new List<Account>();
        Call("RestoreAccounts", Call("Open", "one.fambackup", Password));
        Check("passwords stay out when they are not to be saved", AccountManager.ListedAccounts.Count == 2 && AccountManager.ListedAccounts.All(Each => string.IsNullOrEmpty(Each.Password)));
    }

    private static void Limits()
    {
        for (int i = 0; i < 2010; i++) File.WriteAllText($"Scripts/n{i}.lua", "x");
        File.WriteAllText("Scripts/" + new string('n', 130) + ".lua", "x");

        System.Runtime.CompilerServices.ITuple Said = (System.Runtime.CompilerServices.ITuple)Call("Create", "many.fambackup", Password);
        object Found = Call("Open", "many.fambackup", Password);
        Check($"more files than fit: it still opens, and says so ({Said[1]})", FilesIn(Found).Count == 1999 && (int)Said[1] > 11);
        ((IDisposable)Found).Dispose();

        FieldInfo Blocked = typeof(AccountManager).GetField("SavingBlocked", Any);
        Blocked.SetValue(null, true);
        File.WriteAllText("good.fambackup", "good");
        Check("no backup over a good one when the accounts could not be read", Throws(() => Call("Create", "good.fambackup", Password)) == "InvalidOperationException" && File.ReadAllText("good.fambackup") == "good");
        Blocked.SetValue(null, false);

        AccountManager.General.Set("HardwareRendering", "abc");
        Check("a setting that is no yes or no counts as off", !AccountManager.General.Get<bool>("HardwareRendering"));

        MethodInfo Resolve = App.GetTypes().Single(Each => Each.Name == "ThemeStore").GetMethod("ResolveImage", Any);
        Check("a picture on another PC is never asked for", new[] { "\\\\localhost\\c$\\Windows\\win.ini", "//localhost/c$/Windows/win.ini" }.All(Each => Resolve.Invoke(null, new object[] { Each }) == null));
    }

    private static void Automatic()
    {
        Type Pace = B.GetNestedType("Pace", Any);
        string Status() => (string)B.GetProperty("Status", Any).GetValue(null);
        string[] Made() => Directory.GetFiles("auto", "Automatic backup *").OrderBy(Each => Each).ToArray();
        SettingsGroup Saved = AccountManager.AppSettings.Group("Backup");

        Call("TurnOn", Enum.Parse(Pace, "Daily"), "auto", Password);
        Check("on: " + Status(), Status().Contains("shortly") && !Saved.Get("Key").Contains("horse"));

        Directory.CreateDirectory("auto");
        string Id = (string)B.GetProperty("OwnId", Any).GetValue(null);
        for (int i = 1; i <= 9; i++) File.WriteAllText($"auto/Automatic backup 20{(i > 7 ? 90 : 20)}-01-0{i} 000000 {Id}.fambackup", "old"); // two from a clock that was wrong
        File.WriteAllText($"auto/Automatic backup 2020-01-01 000000 {(Id == "ABCDEF" ? "ABCDE0" : "ABCDEF")}.fambackup", "another PC's");
        File.WriteAllText($"auto/Automatic backup 2020-01-01 000001 {Id}.fambackup.part", "cut off");
        File.WriteAllText("auto/Automatic backup 2019-01-01 mine.fambackup", "mine");
        File.WriteAllText("auto/Account backup 2019-01-01.fambackup", "mine");

        AccountManager.ListedAccounts = new List<Account>();
        Call("Tick");
        Check("an empty list pushes no backup out", Made().Length == 12);

        AccountManager.ListedAccounts = new List<Account> { Make("Alpha", 1, "COOKIE-A") };
        Call("Tick");
        string Newest = Made().Single(Each => !Each.Contains("mine") && !Each.Contains(" 2020") && !Each.Contains(" 2090"));
        Check("made one, kept 7, the user's own and another PC's", Made().Length == 9 && !Made().Any(Each => Each.EndsWith(".part")) && Made().Count(Each => Each.Contains("000000")) == 7 && File.Exists("auto/Automatic backup 2019-01-01 mine.fambackup") && File.Exists("auto/Account backup 2019-01-01.fambackup") && !Newest.Contains("2020"));
        using (IDisposable Found = (IDisposable)Call("Open", Newest, Password)) Check("it opens with the password alone", AccountsIn(Found).Single().SignInCookie == "COOKIE-A");
        Check("said so: " + Status(), Status().Contains("Last one"));
        Call("Tick");
        Check("not again the same day", Made().Length == 9 && Made().Contains(Newest));
        Call("LoadSetting");
        Check("remembered after a restart", Status().Contains("Last one"));

        B.GetField("Last", Any).SetValue(null, DateTime.UtcNow.AddDays(-2));
        B.GetField("Folder", Any).SetValue(null, "Q:\\none");
        Call("Tick");
        Check("a missing drive is told: " + Status(), Status().Contains("failed"));

        Call("SetPace", Enum.Parse(Pace, "Off"));
        Check("off: no timer, no key", Status() == "Off." && B.GetField("Due", Any).GetValue(null) == null && Saved.Get("Key") == null);

        long Memory() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); using Process Me = Process.GetCurrentProcess(); return Me.PrivateMemorySize64 / 1024 / 1024; }
        Call("Create", "m.fambackup", Password);
        long Start = Memory(); int Handles = Process.GetCurrentProcess().HandleCount;
        for (int i = 0; i < 12; i++) { Call("Create", "m.fambackup", Password); ((IDisposable)Call("Open", "m.fambackup", Password)).Dispose(); }
        long Grown = Memory() - Start;
        Check($"24 keys later: {Grown} MB more, {Process.GetCurrentProcess().HandleCount - Handles} handles more", Grown < 40 && Process.GetCurrentProcess().HandleCount - Handles < 20);
    }
}
