using Newtonsoft.Json.Linq;
using RBX_Alt_Manager;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Checks for the browser windows (BrowserWindow.cs), start-up (Program.cs), the favourites file (ServerList.cs), the Servers tab and buying a missing item.</summary>
internal static partial class Runner
{
    private static object Static(Type Class, string Name, params object[] Args) => Class.GetMethod(Name, Any).Invoke(null, Args);
    private static int Logged(string Text) => Log.GetEvents().Count(Each => Each.RenderedMessage.Contains(Text));

    private static void Browser()
    {
        Type Class = T("BrowserWindow");

        (bool Is, bool WithPassword) SignIn(string Address, string Method = "POST", int Status = 200)
        {
            object[] Args = { Method, Address, Status, null };
            return ((bool)Class.GetMethod("IsSignIn", Any).Invoke(null, Args), (bool)Args[3]);
        }

        Check("sign-ins", SignIn("https://auth.roblox.com/v2/login") == (true, true) && SignIn("https://auth.roblox.com/v2/signup?x=1") == (true, true) && SignIn("https://auth.roblox.com/v3/users/12/two-step-verification/login") == (true, false));
        Check("not sign-ins", new[] { "https://auth.roblox.com/v2/login/x", "https://auth.roblox.com/v2/logout", "https://auth.roblox.com/v1/users/x/two-step-verification/login", "https://auth.roblox.com.evil.com/v2/login", "https://evil.com/?https://auth.roblox.com/v2/login", "https://www.roblox.com/v2/login", "x", "" }.All(Each => !SignIn(Each).Is)
            && !SignIn("https://auth.roblox.com/v2/login", "GET").Is && !SignIn("https://auth.roblox.com/v2/login", "POST", 403).Is);

        (string Name, string Password)? Typed(string Body) => ((string, string)?)Static(Class, "TypedIn", Body);
        Check("a password typed with a username", Typed("{\"ctype\":\"Username\",\"cvalue\":\" n \",\"password\":\"p\\\"w\"}") == ("n", "p\"w"));
        Check("no other", new[] { "{\"ctype\":\"Email\",\"cvalue\":\"n\",\"password\":\"p\"}", "{\"ctype\":\"username\",\"password\":\"p\"}", "{\"ctype\":\"username\",\"cvalue\":5,\"password\":\"p\"}", "{\"password\":\"p\"}", "{\"ctype\":\"username\",\"password\":\"\"}", "{\"ctype\":\"username\",\"password\":null}", "{\"ctype\":\"username\",\"password\":5}", "{\"ctype\":\"username\"}", "[]", "null", "x", "", null }.All(Each => Typed(Each) == null));
        bool Same(string Name, string Username) => (bool)Static(Class, "IsSameName", Name, Username);
        Check("only saved with the account it was typed for", Same("Someone", "someone") && !Same("Someone", "Another") && !Same("", "") && !Same(null, null));

        bool Home(string Address) => (bool)Static(Class, "IsHomePage", Address);
        Check("the home page", new[] { "https://www.roblox.com/home", "https://roblox.com/home?nu=true", "https://www.roblox.com/home/", "https://www.roblox.com/de/home", "https://www.roblox.com/pt-br/home#x", "https://web.roblox.com/Home" }.All(Home));
        Check("another page", !new[] { "https://www.roblox.com/", "https://www.roblox.com/login?returnUrl=/home", "https://www.roblox.com/games/1/home", "https://www.roblox.com/homes", "https://evil.com/home", "https://notroblox.com/home", "https://roblox.com.evil.com/home", "about:blank", "", null }.Any(Home));

        bool Own(string Address) => (bool)Static(Class, "IsRobloxPage", Address);
        Check("only Roblox's own pages get a password or give a cookie", new[] { "https://roblox.com", "https://www.roblox.com/login", "https://AUTH.Roblox.com/x" }.All(Own) && !new[] { "http://www.roblox.com/login", "https://notroblox.com/", "https://roblox.com.evil.com/", "https://evil.com/roblox.com", "https://www.roblox.com@evil.com/", "about:blank", "", null }.Any(Own));
        Check("no private server's code in the log", (string)Static(Class, "WithoutDetails", "https://www.roblox.com/games/1/x?privateServerLinkCode=2#3") == "www.roblox.com/games/1/x" && !((string)Static(Class, "WithoutDetails", "x?code=2")).Contains('2'));

        (string Address, string User, string Secret) Proxy(string Line)
        {
            object[] Args = { Line, null, null };
            bool Read = (bool)Class.GetMethod("TryReadProxy", Any).Invoke(null, Args);
            NetworkCredential Login = (NetworkCredential)Args[2];
            if (Read != (Args[1] != null)) return ("?", null, null);
            return ((string)Args[1], Login?.UserName, Login?.Password);
        }

        Check("proxy lines", Proxy("1.2.3.4:80") == ("http://1.2.3.4:80", null, null) && Proxy(" SOCKS5://1.2.3.4:1080@me:a:b@c ") == ("socks5://1.2.3.4:1080", "me", "a:b@c") && Proxy("https://proxy.example.com:443@me") == ("https://proxy.example.com:443", null, null) && Proxy("1.2.3.4:80@u:x://y") == ("http://1.2.3.4:80", "u", "x://y") && Proxy("socks5://[2001:db8::1]:80") == ("socks5://[2001:db8::1]:80", null, null));
        Check("bad ones", new[] { "", null, "x", "1.2.3.4", ":80", "1.2.3.4:0", "1.2.3.4:99999", "1.2.3.4:x", "ftp://1.2.3.4:80", "1.2.3.4 --x:80", "1.2.3.4:80 --remote-debugging-port=1", "a\"b:80", "@u:p", "[::1%x --y]:80", "[2001:db8::1%25a --x]:80", "socks4a://1.2.3.4:80" }.All(Each => Proxy(Each) == (null, null, null)));

        bool IsIt(string Asking) => (bool)Static(Class, "IsProxy", Asking, "socks5://1.2.3.4:1080");
        Check("only the proxy gets its password", IsIt("http://1.2.3.4:1080/") && IsIt("https://1.2.3.4:1080") && !IsIt("http://1.2.3.4/") && !IsIt("https://www.roblox.com/") && !IsIt("https://evil.com/?1.2.3.4:1080") && !IsIt("") && !IsIt(null));

        // Picking one: nothing is reachable here
        object Window = Activator.CreateInstance(Class, true);
        string Pick() => ((Task<string>)Class.GetMethod("PickProxy", Any).Invoke(Window, null)).GetAwaiter().GetResult();
        const string None = "none that was tried works";
        int Before = Logged(None);
        File.WriteAllText("proxies.txt", "\n127.0.0.1:9@SECRETNAME:SECRETPASS\nSECRETLINE\n");
        Check("proxies off: none, quietly", Pick() == null && Logged(None) == Before);
        AccountManager.General.Set("UseProxies", "true");
        Check("none works: opens without one, and says so", Pick() == null && Logged(None) == Before + 1 && !(bool)Class.GetField("UsesProxy", Any).GetValue(Window) && Class.GetField("ProxyLogin", Any).GetValue(Window) == null);
        File.Delete("proxies.txt");
        const string Unread = "proxies.txt can't be read, so the browser window uses this PC's own address", Empty = "proxies.txt is empty, so the browser window uses this PC's own address";
        Check("no file: the same, and says why, once", Pick() == null && Logged(None) == Before + 1 && Logged(Unread) == 1);
        File.WriteAllText("proxies.txt", " \n\n");
        Check("an empty one too", Pick() == null && Logged(None) == Before + 1 && Logged(Empty) == 1);
        File.Delete("proxies.txt");
        AccountManager.General.Set("UseProxies", "false");
        Check("no line of the file is in the log", Logged("SECRET") == 0);

        Static(Class, "Arrange", new System.Numerics.Vector2(400, 300));
        List<System.Numerics.Vector2> Places = (List<System.Numerics.Vector2>)Class.GetField("Grid", Any).GetValue(null);
        Check("places next to each other, downwards first", Places.Count > 2 && Places[0] == default && Places[1] == new System.Numerics.Vector2(0, 300) && Places.Distinct().Count() == Places.Count);
        Check("all on a screen, as far as their corner goes", Places.All(Each => Each.X < System.Windows.SystemParameters.VirtualScreenLeft + System.Windows.SystemParameters.VirtualScreenWidth && Each.Y < System.Windows.SystemParameters.VirtualScreenTop + System.Windows.SystemParameters.VirtualScreenHeight));
        System.Numerics.Vector2 At(int Index) => (System.Numerics.Vector2)Static(Class, "PlaceFor", Index, new System.Numerics.Vector2(400, 300));
        Check("and from the first again", At(Places.Count + 1) == Places[1]);
        System.Numerics.Vector2 Middle = At(-1);
        Static(Class, "Arrange", new System.Numerics.Vector2(400, 1e6f));
        Check("no room for a grid: in the middle", At(0) == Middle);
    }

    private static void Starting()
    {
        // The Windows start-up entry, without the registry
        Type Settings = App.GetType("RBX_Alt_Manager.UI.SettingsPage", true);
        const string Mine = @"C:\New\App.exe", Command = "\"" + Mine + "\" -startup";
        (bool Ours, bool Rewrite) Entry(string Text, bool Gone) => ((bool, bool))Static(Settings, "ReadStartupEntry", Text, Mine, Command, new Func<string, bool>(Exe => Exe == Mine ? throw new Exception("not asked about itself") : Exe == @"C:\Old\App.exe" ? Gone : throw new Exception(Exe)));
        Check("start-up entry: none, or this copy's", Entry(null, true) == (false, false) && Entry("", true) == (false, false) && Entry(Command, false) == (true, false) && Entry(Command.ToUpperInvariant(), false) == (true, false));
        Check("from an older version: corrected", Entry("\"" + Mine + "\"", false) == (true, true) && Entry(Mine, false) == (true, true));
        Check("another copy that is there: left alone, and off here", Entry(@"""C:\Old\App.exe"" -startup", false) == (false, false) && Entry(@"C:\Old\App.exe -startup", false) == (false, false));
        Check("one that is gone: this copy takes its place", Entry(@"""C:\Old\App.exe"" -startup", true) == (true, true));
        bool Gone(string Exe) => (bool)Static(Settings, "IsGone", Exe);
        Check("gone only when that is certain", Gone(Path.GetFullPath("no such.exe")) && !Gone(Environment.ProcessPath) && !Gone("no such.exe") && !Gone(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\x.exe"));

        Type Main_ = App.GetType("RBX_Alt_Manager.Program", true);
        bool Inside(string Folder, string Outer) => (bool)Static(Main_, "IsInside", Folder, Outer);

        Check("in the temporary folder", Inside(@"C:\Temp\app\", @"C:\Temp\") && Inside(@"c:\TEMP\a\b", @"C:\Temp") && Inside(@"C:\Temp", @"C:\Temp\"));
        Check("not in it", !Inside(@"C:\Temp2\app", @"C:\Temp\") && !Inside(@"C:\", @"C:\Temp") && !Inside(@"C:\Temp\..\app", @"C:\Temp") && !Inside(null, @"C:\Temp") && !Inside(@"C:\Temp", null) && !Inside(@"C:\Temp", "") && !Inside("", @"C:\Temp"));
    }

    private static void FavoritesFile()
    {
        const string Name = "FavoriteGames.json";
        Type Class = typeof(ServerList);
        void Set(string Field, object Value) => Class.GetField(Field, Any).SetValue(null, Value);
        void Restart() { Set("Loaded", false); Set("Unreadable", false); Class.GetProperty("Favorites").SetValue(null, new List<FavoriteGame>()); }
        string[] Kept() => Directory.GetFiles(".", Name + "*").Select(Path.GetFileName).OrderBy(Each => Each).ToArray();
        FavoriteGame Made(string Called, long Place, string Private = "") => new FavoriteGame(Place, Called, Private) { Place = PlaceInfo.Placeholder(Place, Called) };

        foreach (string Each in Kept()) File.Delete(Each);

        Restart();
        ServerList.StoreFavorites();
        Check("nothing to save: no file", ServerList.FavoritesSnapshot().Count == 0 && Kept().Length == 0);

        File.WriteAllText(Name, "[{\"Name\":\"Mine\",\"PrivateServer\":\"VIP:c\",\"PlaceID\":300,\"Details\":{\"placeId\":300,\"name\":\"Theirs\"}},null,{\"Name\":\"Bare\",\"PlaceID\":301}]");
        Restart();
        int Raised = 0;
        void Count() => Interlocked.Increment(ref Raised);
        ServerList.FavoritesChanged += Count;
        List<FavoriteGame>[] Seen = Enumerable.Range(0, 8).AsParallel().WithDegreeOfParallelism(8).Select(_ => ServerList.FavoritesSnapshot()).ToArray();
        FavoriteGame Mine = Seen[0][0];
        Check("read once, by whoever asks first", Seen.All(Each => Each.Count == 2 && Each[0] == Mine) && Mine.Title == "Mine" && Mine.PlaceId == 300 && Mine.PrivateLink == "VIP:c");

        Check("the same place and server again: refused", !ServerList.AddFavorite(Made("Again", 300, "VIP:c")) && Raised == 0);
        FavoriteGame Null = Made("Public", 300, null);
        Check("another server of it: not", ServerList.AddFavorite(Null) && !ServerList.AddFavorite(Made("Public", 300, "")) && Raised == 1);

        Check("renamed", ServerList.RenameFavorite(Mine, "  New name ") && Mine.Title == "New name" && Raised == 2 && ((string)JArray.Parse(File.ReadAllText(Name)).First(Each => (string)Each["PrivateServer"] == "VIP:c")["Name"]) == "New name");
        Check("not without a name", !ServerList.RenameFavorite(Mine, " ") && !ServerList.RenameFavorite(Mine, null) && !ServerList.RenameFavorite(null, "x") && Mine.Title == "New name" && Raised == 2);

        ServerList.UseFavorite(Mine);
        Check("put in the launch panel", AccountManager.State.PlaceId == "300" && AccountManager.State.JobId == "VIP:c");
        ServerList.UseFavorite(Null); ServerList.UseFavorite(null);
        Check("without a server the Job ID is emptied", AccountManager.State.PlaceId == "300" && AccountManager.State.JobId == "");

        Null.WhenKnown = null; // its details can still be on their way, and would save again below
        foreach (FavoriteGame Each in ServerList.FavoritesSnapshot()) ServerList.RemoveFavorite(Each);
        Check("all removed", Raised == 5 && File.ReadAllText(Name) == "[]" && Kept().Length == 1);

        // A file that can't be read is kept before it is written over
        foreach ((string Expected, string Broken) in new[] { (Name + ".bak", "[{ broken"), (Name + ".bak2", ""), (Name + ".bak3", new string('\0', 300)) })
        {
            File.WriteAllText(Name, Broken);
            Restart();
            Check("unreadable: empty, and the file is as it was", ServerList.FavoritesSnapshot().Count == 0 && File.ReadAllText(Name) == Broken);
            ServerList.Favorites.Add(Made("After", 302)); ServerList.StoreFavorites(); ServerList.StoreFavorites();
            Check($"kept as {Expected}", File.ReadAllText(Expected) == Broken && (string)JArray.Parse(File.ReadAllText(Name))[0]["Name"] == "After");
        }
        Check("once each: " + string.Join(" ", Kept()), Kept().SequenceEqual(new[] { Name, Name + ".bak", Name + ".bak2", Name + ".bak3" }));

        // In use by another program
        using (new FileStream(Name, FileMode.Open, FileAccess.Read, FileShare.Read)) { ServerList.RenameFavorite(ServerList.FavoritesSnapshot()[0], "Later"); }
        bool Told() => (bool)T("SaveProblems").GetMethod("Has", Any).Invoke(null, new object[] { "your favorite games" });
        Check("could not be saved: told, and the old file is whole", Told() && (string)JArray.Parse(File.ReadAllText(Name))[0]["Name"] == "After");
        ServerList.StoreFavorites();
        Check("saved again", !Told() && (string)JArray.Parse(File.ReadAllText(Name))[0]["Name"] == "Later");

        ServerList.FavoritesChanged -= Count;
        Restart();
        foreach (string Each in Kept()) File.Delete(Each);
    }

    private static void Regions()
    {
        Type Page = App.GetType("RBX_Alt_Manager.UI.ServersPage", true);

        string Fill(string Format, string Json) { JObject Fields = JObject.Parse(Json); Static(Page, "AddOlderNames", Fields); return (string)Static(Page, "FillIn", Format, Fields); }
        Check("a region", Fill("<city>, <countryCode>", "{\"city\":\"<countryCode>\",\"country_code\":\"DE\"}") == "<countryCode>, DE");
        Check("older names", Fill("<regionName>|<lat>|<lon>|<isp>|<org>|<timezone>", "{\"region\":\"R\",\"latitude\":1.5,\"longitude\":-2,\"connection\":{\"isp\":\"I\",\"org\":\"O\"},\"timezone\":{\"id\":\"Z\"}}") == "R|1.5|-2|I|O|Z");
        Check("missing or odd: ?", Fill("<a><b><c><d>< x", "{\"a\":null,\"b\":{},\"c\":[1]}") == "????< x");

        string Short(string Text) => (string)Static(Page, "Short", Text);
        Check("what the table shows is one short line", Short("a\r\nb") == "a b" && Short("Paris, FR") == "Paris, FR" && Short(new string('x', 5000)).Length == 201);

        (string Address, string Port, string Problem) Address(string Json) => ((string, string, string))Static(Page, "ServerAddress", JObject.Parse(Json));
        Check("a public address", Address("{\"joinScript\":{\"MachineAddress\":\"128.116.1.1\",\"ServerPort\":5}}") == ("128.116.1.1", "5", null));
        Check("behind a private one", Address("{\"joinScript\":{\"MachineAddress\":\"10.0.0.1\",\"UdmuxEndpoints\":[null,{\"Address\":\"10.1.1.1\"}],\"ServerConnections\":[{\"address\":\"128.116.2.2\",\"port\":7}]}}") == ("128.116.2.2", "7", null));
        Check("none", Address("{\"joinScript\":{\"MachineAddress\":\"10.0.0.1\"}}").Problem == "Unknown (Roblox gave no public address)");
        Check("refused", Address("{\"joinScript\":null,\"status\":6,\"message\":\"Sorry\"}").Problem == "Sorry Server Full" && Address("{\"status\":12}").Problem == "Error: No Access" && Address("{\"status\":99,\"message\":null}").Problem == "Error: 99" && Address("{}").Problem == "Error: ?");

        // The whole look-up, up to asking where an address is: nothing answers that here
        Fake Site = new Fake
        {
            Answer = (Path, Body) => Body.Contains("odd") ? (HttpStatusCode.OK, "<html>TICKET") : Body.Contains("gone") ? (HttpStatusCode.NotFound, "") : Body.Contains("CODE") ? (HttpStatusCode.OK, "{\"status\":11}")
                : Body.Contains("there") ? (HttpStatusCode.OK, "{\"joinScript\":{\"MachineAddress\":\"128.116.1.1\",\"ServerPort\":5}}") : (HttpStatusCode.OK, "{\"status\":6}")
        };
        AccountManager.GameJoinClient = Site.Client("https://gamejoin.roblox.com/");

        List<GameServer> Rows = new List<GameServer> { new GameServer { JobId = "odd" }, new GameServer { JobId = "gone" }, new GameServer { IsPrivate = true, AccessCode = "CODE" }, new GameServer { IsPrivate = true }, new GameServer { JobId = "there" }, new GameServer { JobId = "full" } };

        void Look(long Main, CancellationToken Token = default)
        {
            foreach (GameServer Row in Rows) Row.Region = "Loading";
            Type Lookup = Page.GetNestedType("RegionLookup", Any);
            object Of = Lookup.GetConstructors(Any).Single(Each => Each.GetParameters().Length == 4).Invoke(new object[] { new Account { SignInCookie = "COOKIE" }, 7L, Main, Token });
            ((Task)Static(Page, "LoadRegions", Rows, Of)).GetAwaiter().GetResult();
        }

        string Shown() => string.Join("|", Rows.Select(Each => Each.Region));

        Look(0);
        Check("no security token: all fail, " + Shown(), Shown() == "Failed|Failed|Failed|Failed|Failed|Failed" && Site.Asked.IsEmpty);

        Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", "1");
        try
        {
            Look(0);
            Check("one that fails does not stop the rest: " + Shown(), Shown() == "Failed|NotFound|Error: Server no longer available|No job id|Failed|Error: Server Full");
            Check("as asked for", Site.Asked.Count == 5 && Site.Asked.First().Address == "/v1/join-game-instance" && Site.Asked.First().Body == "{\"gameId\":\"odd\",\"placeId\":7}" && Site.Asked.ElementAt(2) is { Address: "/v1/join-private-game", Body: "{\"placeId\":7,\"accessCode\":\"CODE\",\"linkCode\":\"\"}" });

            AccountManager.General.Set("IPApiLink", "http://x/<ip>");
            Site.Asked.Clear();
            Look(9);
            Check("never looked up over http", Rows[4].Region == "Region lookup needs an https:// address with <ip> in it" && !Rows[4].RegionKnown);
            Check("another place of the game", Site.Asked.Count == 6 && Site.Asked.First() is { Address: "/v1/join-game", Body: "{\"placeId\":9}" } && Site.Asked.ElementAt(1).Body == "{\"gameId\":\"odd\",\"placeId\":7,\"isTeleport\":true}");
            AccountManager.General.Set("IPApiLink", null);

            Site.Asked.Clear();
            Look(0, new CancellationToken(true));
            Check("cancelled: nothing is asked or marked", Site.Asked.IsEmpty && Rows.All(Each => Each.Region == "Loading"));
        }
        finally { Environment.SetEnvironmentVariable("RAM_TEST_SIGNED_IN", null); }

        Check("Roblox's answers are not logged", Logged("TICKET") == 0);
    }

    private static void Prices()
    {
        Type Window = App.GetType("RBX_Alt_Manager.UI.MissingAssetsDialog", true);
        long? Price(string Json) => (long?)Static(Window, "PriceOf", Json == null ? null : JObject.Parse(Json));

        Check("prices", Price("{\"IsForSale\":true,\"PriceInRobux\":5}") == 5 && Price("{\"IsForSale\":true,\"PriceInRobux\":0}") == 0);
        Check("not for sale", new[] { null, "{}", "{\"IsForSale\":false,\"PriceInRobux\":5}", "{\"IsForSale\":true,\"PriceInRobux\":null}", "{\"IsForSale\":true,\"PriceInRobux\":-1}", "{\"IsForSale\":\"x\",\"PriceInRobux\":5}", "{\"IsForSale\":null,\"PriceInRobux\":{}}", "{\"IsForSale\":true}" }.All(Each => Price(Each) == null));

        // Roblox limits the requests: asked again
        int Asked = 0;
        Fake Shop = new Fake { Answer = (_, _) => ++Asked < 3 ? (HttpStatusCode.TooManyRequests, "{}") : (HttpStatusCode.OK, "{\"Name\":null,\"IsForSale\":true,\"PriceInRobux\":0}") };
        AccountManager.EconClient = Shop.Client("https://economy.roblox.com/");
        AccountManager.General.Set("DisableImages", "true");

        object Dialog = RuntimeHelpers.GetUninitializedObject(Window), Row = Activator.CreateInstance(Window.GetNestedType("AssetRow", Any), true);
        Window.GetField("Buyer", Any).SetValue(Dialog, new Account { SignInCookie = "COOKIE" });
        Window.GetField("Cancel", Any).SetValue(Dialog, new CancellationTokenSource());
        Row.GetType().GetField("Asset", Any).SetValue(Row, 77L);
        ((Task)Window.GetMethod("Load", Any).Invoke(Dialog, new[] { Row })).GetAwaiter().GetResult();
        object Shown(string Name) => Row.GetType().GetProperty(Name).GetValue(Row);
        Check("asked until Roblox answers", Asked == 3 && Shop.Asked.All(Each => Each.Address == "/v2/assets/77/details") && (string)Shown("Name") == "Unknown" && (string)Shown("PriceText") == "Price: Free" && (bool)Shown("CanBuy"));
        AccountManager.General.Set("DisableImages", "false");
    }
}
