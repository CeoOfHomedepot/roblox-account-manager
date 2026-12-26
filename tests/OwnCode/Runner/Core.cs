using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

/// <summary>What is saved: the account file's form, the settings a new folder gets, and the recent games.</summary>
internal static partial class Runner
{
    private static object Core(string Name, params object[] With) => typeof(AccountManager).GetMethods(Any).Single(Each => Each.Name == Name && Each.GetParameters().Length == With.Length).Invoke(null, With);
    private static T CoreField<T>(string Name) => (T)typeof(AccountManager).GetField(Name, Any).GetValue(null);
    private static void SetCore(string Name, object To) => typeof(AccountManager).GetField(Name, Any).SetValue(null, To);

    // Written by version 4.3 with made-up accounts. These texts may never change: every user's file looks like this
    private const string EmptyAccount = "{\"Valid\":false,\"SecurityToken\":null,\"UserID\":0,\"Fields\":{},\"LastAttemptedRefresh\":\"0001-01-01T00:00:00\",\"BrowserTrackerID\":null,\"Username\":null,\"LastUse\":\"0001-01-01T00:00:00\",\"Group\":\"Default\",\"Alias\":\"\",\"Description\":\"\",\"Password\":\"\"}";
    private const string FullAccount = "{\"Valid\":true,\"SecurityToken\":\"MADE-UP-1\",\"UserID\":101,\"Fields\":{\"SavedPlaceId\":\"5\",\"\u00dcn\u00ef\":\"\ud83d\udc3e\",\"q\":\"a\\\"b\"},\"LastAttemptedRefresh\":\"2026-01-02T03:04:05.1234567\",\"BrowserTrackerID\":\"123456234567\",\"Username\":\"Alpha\",\"LastUse\":\"2026-02-03T04:05:06.7654321Z\",\"DisplayName\":\"Al \ud83d\udc3e\",\"Group\":\"001 Farm\",\"Hidden\":true,\"AutoRejoin\":true,\"Alias\":\"a\",\"Description\":\"line1\\nline2\",\"Password\":\"pw\"}";

    private static void SavedForm()
    {
        string Again(string Json) => JsonConvert.SerializeObject(JsonConvert.DeserializeObject<Account>(Json));

        Check("an empty account: " + JsonConvert.SerializeObject(new Account()), JsonConvert.SerializeObject(new Account()) == EmptyAccount && Again(EmptyAccount) == EmptyAccount && Again("{}") == EmptyAccount);
        Check("a full account: " + Again(FullAccount), Again(FullAccount) == FullAccount);

        Account A = new Account { LastUse = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Local).AddTicks(1234567) };
        Check("a date is local with its offset", JsonConvert.SerializeObject(A).Contains("\"LastUse\":\"2026-02-03T04:05:06.1234567" + A.LastUse.ToString("zzz") + "\""));

        A = JsonConvert.DeserializeObject<Account>("{\"Username\":\"N\",\"Fields\":null,\"Group\":null,\"Alias\":null,\"Description\":null,\"Password\":null,\"New\":{\"a\":[1]}}");
        Check("nulls and unknown names", A.Username == "N" && A.GetField("x") == "" && A.Group == "Default" && A.Alias == "" && A.Description == "" && A.Password == "");
        A.SetField("x", "1");
        Check("fields after a null", A.GetField("x") == "1");
        Check("a null user id is an error", Throws(() => JsonConvert.DeserializeObject<Account>("{\"UserID\":null}")) == "JsonSerializationException");

        List<Account> Listed_ = AccountManager.ListedAccounts;
        AccountManager.ListedAccounts = JsonConvert.DeserializeObject<List<Account>>($"[{FullAccount}]");
        AccountManager.ExportAccounts("exported.json", false, out _);
        Check("an export", File.ReadAllText("exported.json").Replace("\r", "").Replace("\n", "").Replace("  ", "") == "[{\"Username\": \"Alpha\",\"UserID\": 101,\"Alias\": \"a\",\"Description\": \"line1\\nline2\",\"Group\": \"001 Farm\",\"Cookie\": \"MADE-UP-1\"}]");
        File.Delete("exported.json");

        // An account file to import: into a new account, and into one that is here without a cookie
        Type Import = typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.LegacyImport", true), Theirs = typeof(List<>).MakeGenericType(Import.GetNestedType("ImportedAccount", Any));
        int Transfer() => (int)Import.GetMethod("Add", Any).Invoke(null, new object[] { JsonConvert.DeserializeObject($"[{FullAccount}]", Theirs), 0, 0, 0, null });
        bool Whole_(Account Of) => Of.SignInCookie == "MADE-UP-1" && Of.RobloxId == 101 && Of.TrackerId == "123456234567" && Of.SignInWorked;
        AccountManager.ListedAccounts = new List<Account>();
        Check("an imported account", Transfer() == 1 && AccountManager.ListedAccounts[0] is Account Moved && Whole_(Moved) && Moved.Username == "Alpha" && Moved.Group == "001 Farm" && Moved.Alias == "a" && Moved.Description == "line1\nline2" && Moved.GetField("SavedPlaceId") == "5");
        AccountManager.ListedAccounts = new List<Account> { new Account { Username = "alpha" } };
        Check("one that was not signed in gets its cookie", Transfer() == 0 && Whole_(AccountManager.ListedAccounts[0]));
        AccountManager.ListedAccounts[0].SignInCookie = "NEWER";
        Check("one that is keeps its own", Transfer() == 0 && AccountManager.ListedAccounts[0].SignInCookie == "NEWER");
        AccountManager.ListedAccounts = Listed_;

        A.SettingsOpenUntil = A.RequestTokenAt = DateTime.Now; A.RequestToken = "HIDDEN"; A.Presence = new UserWhereabouts();
        string Saved = JsonConvert.SerializeObject(A);
        Check("what is only for this session is not saved", !Saved.Contains("HIDDEN") && !Saved.Contains("Presence") && !Saved.Contains("Pin") && !Saved.Contains("RequestToken") && !Saved.Contains("SettingsOpenUntil") && !Saved.Contains("TokenCookie"));

        A.Alias = "ok"; A.Alias = new string('x', 51); A.Alias = null; A.Description = "ok"; A.Description = new string('x', 5001); A.Password = "ok"; A.Password = new string('x', 5001); A.Password = null;
        Check("too long or null keeps the old text", A.Alias == "ok" && A.Description == "ok" && A.Password == "ok");
        List<string> Told = new List<string>(); A.PropertyChanged += (s, e) => Told.Add(e.PropertyName);
        A.Alias = "1"; A.Description = "2"; A.LastUse = DateTime.Now; A.Presence = null;
        Check("told: " + string.Join(",", Told), string.Join(",", Told) == "Alias,Description,LastUse,Presence");

        byte[] Entropy = CoreField<byte[]>("Entropy");
        Check("the key every account file is encrypted with", Convert.ToHexString(Entropy) == "524F424C4F58204143434F554E54204D414E41474552207C203A29207C2042524F5547485420544F20594F55204255592069633377306C66");

        // The files themselves
        SetCore("SavePending", 0);
        Account[] Load(byte[] File_)
        {
            foreach (string Each in Directory.GetFiles(".", "AccountData.json*")) File.Delete(Each);
            foreach (string Each in new[] { "SavingBlocked", "RefreshBackup", "KeepBackupOnce" }) SetCore(Each, false);
            SetCore("LastWrittenHash", null); AccountManager.AnySignedIn = null;
            if (File_ != null) File.WriteAllBytes("AccountData.json", File_);
            Check("loading goes on", (bool)Core("LoadAccounts"));
            return AccountManager.ListedAccounts.ToArray();
        }
        byte[] Text(string Json) => Encoding.UTF8.GetBytes(Json);
        byte[] Locked(string Json, DataProtectionScope Scope = DataProtectionScope.CurrentUser) => ProtectedData.Protect(Text(Json), Entropy, Scope);
        string List_ = $"[{FullAccount},null,{EmptyAccount}]        ";
        string Whole(IEnumerable<Account> Of) => string.Join(",", Of.Select(JsonConvert.SerializeObject));

        try
        {
            foreach ((string What, byte[] Data) in new[] { ("this user's", Locked(List_)), ("the whole PC's", Locked(List_, DataProtectionScope.LocalMachine)), ("plain", Text(List_)), ("plain with a mark in front", Encoding.UTF8.GetPreamble().Concat(Text(List_)).ToArray()) })
            {
                Account[] Loaded = Load(Data);
                Check($"{What} file, without the null: " + Loaded.Length, Loaded.Length == 2 && Whole(Loaded) == FullAccount + "," + EmptyAccount && !CoreField<bool>("SavingBlocked") && AccountManager.AnySignedIn == Loaded[0]);
                AccountManager.RequestSave(true); AccountManager.FlushAccounts();
                Check($"{What} file, saved again", Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes("AccountData.json"), Entropy, DataProtectionScope.CurrentUser)).TrimEnd() == $"[{FullAccount},{EmptyAccount}]");
            }

            foreach ((string What, byte[] Data) in new[] { ("encrypted but no JSON", Locked("[{\"SecurityToken\":\"COOKIE-QUOTED")), ("encrypted, something else", Locked("{\"a\":\"COOKIE\"}")), ("a value of the wrong kind", Locked("[{\"UserID\":\"COOKIE-QUOTED\"}]")), ("text behind the list", Text("[]COOKIE")), ("noise", RandomNumberGenerator.GetBytes(300)) })
            {
                int Accounts = Load(Data).Length;
                Check($"{What}: nothing loaded, a copy, no saving", Accounts == 0 && CoreField<bool>("SavingBlocked") && File.ReadAllBytes("AccountData.json.bak").SequenceEqual(Data));
                AccountManager.ListedAccounts.Add(new Account { Username = "New" });
                AccountManager.RequestSave(true, true); AccountManager.FlushAccounts();
                Check($"{What}: the file stays as it is", File.ReadAllBytes("AccountData.json").SequenceEqual(Data));
            }

            Check("no file: an empty list, and saving works", Load(null).Length == 0 && !CoreField<bool>("SavingBlocked") && !File.Exists("AccountData.json.bak"));
            Check("an empty file", Load(Array.Empty<byte>()).Length == 0 && !CoreField<bool>("SavingBlocked"));

            // Another program has it open
            Load(Locked(List_));
            using (new FileStream("AccountData.json", FileMode.Open, FileAccess.Read, FileShare.None))
                Check("a file in use: nothing loaded, no saving", (bool)Core("LoadAccounts") && AccountManager.ListedAccounts.Count == 0 && CoreField<bool>("SavingBlocked"));

            // Saves asked for without end still reach the disk
            Load(Locked($"[{EmptyAccount}]"));
            DateTime Until_ = DateTime.UtcNow.AddSeconds(6);
            bool Written = false;
            for (int i = 0; DateTime.UtcNow < Until_ && !Written; i++)
            {
                AccountManager.ListedAccounts[0].Alias = "a" + i;
                System.Threading.Thread.Sleep(20);
                Written = CoreField<byte[]>("LastWrittenHash") != null;
            }
            Check("a save is not put off for ever", Written);
            AccountManager.FlushAccounts();
        }
        finally
        {
            Load(null);
            File.Delete("AccountData.json.bak");
        }
    }

    // Exactly what a new folder's file holds, comments included
    private const string NewSettings = @"[General]
AccountJoinDelay=8
AsyncJoin=false
# Show the Account Control page in the sidebar
ShowAccountControl=false
# Show the Watcher and Developer tabs in Settings
ShowAdvancedSettings=false
# Let more than one Roblox window be open at the same time
EnableMultiRbx=true
LaunchBatchSize=0
LaunchBatchPause=30
DisableAgingAlert=false
SavePasswords=true
# Visit https://ipwho.is to see available format options
ServerRegionFormat=<city>, <countryCode>
MaxRecentGames=8
CacheWarning=true
CacheWarningMB=2048
ShuffleChoosesLowestServer=false
ShufflePageCount=5
# Browser windows use the first working proxy listed in proxies.txt next to the app
UseProxies=false
# How long each proxy gets to answer when it is tested, in milliseconds
ProxyTimeout=3000
# How many proxies from proxies.txt are tested before giving up
ProxyTestLimit=10
IPApiLink=https://ipwho.is/<ip>
AutoCookieRefresh=true
AutoCloseLastProcess=true
# Turn off Roblox's own ""run in the background"" and ""start with Windows"" options before each launch
StopRobloxBackground=true
ShowPresence=true
# Show the app's icon next to the clock
ShowTrayIcon=true
# Closing the window hides it; the app keeps running next to the clock
CloseToTray=false
# When Windows starts the app, it stays next to the clock instead of opening its window
StartInTray=false
# Windows notifications while you are not looking at the app (they need the icon next to the clock)
Notifications=true
NameRobloxWindows=false
# Keep idle Roblox accounts from being kicked after 20 minutes
AntiAfk=false
AntiAfkMinutes=10
# Camera (turn the camera a little and back) or Jump
AntiAfkKey=Camera
# Accounts connected to Account Control keep themselves awake from inside the game
AntiAfkUseScript=true
PresenceUpdateRate=5
UnlockFPS=false
MaxFPSValue=120
# Release memory back to Windows while the account manager is in the background
TrimMemoryWhenIdle=true
# Run browser windows without GPU acceleration, which uses roughly 20% less memory
BrowserLowMemory=true
# Draw the interface with the graphics card: smoother, but uses roughly 25 MB more memory
HardwareRendering=false
# Dark, Light or System (follow Windows)
Theme=Dark
# When GIFs in themes and widgets move: InUse (while the account manager is the window in use), Always or Never
PlayGifs=InUse
# When several accounts are launched without a Job ID, send them all to one server that has room for them
LaunchSameServer=true
# Download new versions in the background and install them when the app closes
AutoUpdate=true
# Keep the PC from going to sleep while a Roblox game is open
KeepAwake=false
# Count how long each account has a game open (kept in Playtime.json, and in backups)
CountPlaytime=true
# Count this copy in the anonymous total of people using the app. Sends a random number and the app version, nothing else
CountMeAsUser=true

";

    private static void FirstSettings()
    {
        const string Path_ = "RAMSettings.ini";

        string Section(string Name) { string All = AccountManager.AppSettings.FileText(); int At = All.IndexOf($"[{Name}]"); return At < 0 ? "" : All.Substring(At, All.IndexOf("\r\n\r\n", At) + 4 - At); }

        File.Delete(Path_); File.Delete("AccountControlData.json");
        AccountManager.LoadSettings();
        Check("a new folder: [General]", Section("General") == NewSettings.ReplaceLineEndings("\r\n"));
        Check("a new folder: [Developer]", Section("Developer") == "[Developer]\r\nDevMode=false\r\nEnableWebServer=false\r\n\r\n");
        Check("a new folder: [WebServer], all off: " + Section("WebServer"), Section("WebServer") == "[WebServer]\r\nWebServerPort=7963\r\nAllowGetCookie=false\r\nAllowGetAccounts=false\r\nAllowLaunchAccount=false\r\nAllowAccountEditing=false\r\nAllowExternalConnections=false\r\n\r\n");
        Check("a new folder: [AccountControl]", Section("AccountControl") == "[AccountControl]\r\nAllowExternalConnections=false\r\nRelaunchDelay=60\r\nLauncherDelayNumber=9\r\nHivePort=5242\r\n\r\n");
        Check("a new folder: [Alerts]", string.Join(",", AccountManager.Alerts.All.Select(Each => Each.Name + "=" + Each.Value)) == "OnCrash=true,OnDisconnect=true,OnClosed=true,OnSignedOut=true,OnPcOffline=false,PcOfflineMinutes=3");

        File.WriteAllText("AccountControlData.json", "[]");
        AccountManager.LoadSettings();
        Check("Account Control was used: its page is there", AccountManager.General.Get<bool>("ShowAccountControl") && !AccountManager.General.Get<bool>("ShowAdvancedSettings"));
        File.Delete("AccountControlData.json");

        File.WriteAllText(Path_, "[General]\r\n");
        AccountManager.LoadSettings();
        Check("an older version was used: both are", AccountManager.General.Get<bool>("ShowAccountControl") && AccountManager.General.Get<bool>("ShowAdvancedSettings"));

        // Every value the user changed stays
        string[] Names = AccountManager.AppSettings.All.SelectMany(Of => Of.All.Select(Each => Of.Heading + "|" + Each.Name)).ToArray();
        SettingsStore Changed = new SettingsStore();
        foreach (string Each in Names) Changed.Group(Each.Split('|')[0]).Set(Each.Split('|')[1], "mine");
        Changed.Group("Mine").Set("a", "b"); Changed.Group("General").Set("Own", "c");
        Changed.SaveAs(Path_);
        AccountManager.LoadSettings();
        Check($"an existing file keeps every value ({Names.Length}): " + string.Join(",", Names.Where(Each => AccountManager.AppSettings.Group(Each.Split('|')[0]).Get(Each.Split('|')[1]) != "mine")), Names.Length == 63 && Names.All(Each => AccountManager.AppSettings.Group(Each.Split('|')[0]).Get(Each.Split('|')[1]) == "mine") && AccountManager.AppSettings.Group("Mine").Get("a") == "b" && AccountManager.General.Get("Own") == "c");

        File.WriteAllText(Path_, "[General]\r\n# Visit http://ip-api.com/ to see available format options\r\nServerRegionFormat=<x>\r\nIPApiLink=http://ip-api.com/json/<ip>\r\n");
        AccountManager.LoadSettings();
        SavedSetting Format = AccountManager.General.All.Single(Each => Each.Name == "ServerRegionFormat");
        Check("moved: the region format's comment, not its value", Format.Value == "<x>" && Format.Note == "Visit https://ipwho.is to see available format options");
        Check("moved: the old lookup address", AccountManager.General.Get("IPApiLink") == AccountManager.DefaultRegionLookup);
        File.WriteAllText(Path_, "[General]\r\nServerRegionFormat=\r\nIPApiLink=http://ip-api.com/json/<ip>?mine\r\n");
        AccountManager.LoadSettings();
        Check("moved: a blank format, and an address of the user's own stays", AccountManager.General.Get("ServerRegionFormat") == "<city>, <countryCode>" && AccountManager.General.Get("IPApiLink").EndsWith("?mine"));

        File.Delete(Path_);
        AccountManager.LoadSettings();
    }

    private static void RecentOnes()
    {
        const string Path_ = "RecentGames.json";
        List<RecentGame> Before = AccountManager.LatestGames;
        RecentGame Known(long Place, string Name) => new RecentGame { Place = new PlaceInfo { PlaceId = Place, Name = Name } };
        string Now() => string.Join(",", AccountManager.LatestGames.Select(Each => $"{Each.Place.PlaceId}{Each.Place.Name}"));
        string Saved() => string.Join(",", JsonConvert.DeserializeObject<List<RecentGame>>(File.ReadAllText(Path_)).Select(Each => $"{Each.Place.PlaceId}{Each.Place.Name}"));
        void Load(string Json, params RecentGame[] Joined)
        {
            if (Json == null) File.Delete(Path_); else File.WriteAllText(Path_, Json);
            AccountManager.LatestGames = Joined.ToList();
            Core("LoadRecentGames");
        }
        void Add(RecentGame G) => AccountManager.AddRecentGame(G).Wait();

        try
        {
            Load(null);
            Check("no file: none", Now() == "" && !File.Exists(Path_));

            Load("[{\"Details\":{\"placeId\":1,\"name\":\"A\",\"filteredName\":\"A\",\"price\":0}},null,{},{\"Details\":null},{\"Details\":{\"placeId\":0,\"name\":\"none\"}},{\"Details\":{\"placeId\":2,\"name\":\"B\"}},{\"Details\":{\"placeId\":1,\"name\":\"A2\"}}]");
            Check("read, one per place, the newest: " + Now(), Now() == "2B,1A2");

            Load("[{\"Details\":{\"placeId\":1,\"name\":\"A\"}},{\"Details\":{\"placeId\":2,\"name\":\"B\"}}]", Known(1, "Now"), Known(3, "C"));
            Check("joined while it was read: newer: " + Now(), Now() == "2B,1Now,3C");

            Add(Known(2, "B2"));
            Check("added: the newest, and saved: " + Now(), Now() == "1Now,3C,2B2" && Saved() == Now() && !File.Exists(Path_ + ".tmp"));
            Add(Known(3, "Unknown"));
            Check("a name that is not known does not replace one that is: " + Now(), Now() == "1Now,2B2,3C");
            Add(new RecentGame { Place = new PlaceInfo { PlaceId = 0, Name = "x" } });
            Check("no place: not added", Now() == "1Now,2B2,3C");

            for (int i = 10; i < 20; i++) Add(Known(i, "n"));
            Check("at most 8: " + Now(), Now() == "12n,13n,14n,15n,16n,17n,18n,19n" && Saved() == Now());
            AccountManager.General.Set("MaxRecentGames", "0"); Add(Known(5, "last"));
            Check("at least one", Now() == "5last");
            AccountManager.General.Set("MaxRecentGames", "8");

            Load("[{\"Details\":{\"placeId\":1,");
            Check("damaged: none, and the file stays", Now() == "" && File.ReadAllText(Path_).EndsWith("1,"));
            Add(Known(4, "D"));
            Check("until a game is added", Saved() == "4D");

            using (new FileStream(Path_, FileMode.Open, FileAccess.Read, FileShare.None)) Add(Known(6, "E"));
            Check("a file in use: nothing thrown, still in the list", Now() == "4D,6E");
            Core("SaveRecentGames");
            Check("saved the next time", Saved() == "4D,6E");
        }
        finally { AccountManager.LatestGames = Before; File.Delete(Path_); File.Delete(Path_ + ".tmp"); }
    }
}
