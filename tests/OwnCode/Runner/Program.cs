using log4net;
using log4net.Appender;
using log4net.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Checks for the parts listed in run-tests.ps1.</summary>
internal static partial class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;
    private static MemoryAppender Log;

    private static int Main(string[] Args)
    {
        if (Args[0] == "hold") return Hold(Args[1]);

        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false }; // nothing listens there: no check can reach the internet by accident

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Args.Length > 1 ? Args[1] : null);
    }

    /// <summary>Stands in for Roblox: keeps a file open until its input is closed.</summary>
    private static int Hold(string Path)
    {
        using FileStream Stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        Console.WriteLine("open");
        Console.In.ReadToEnd();

        return 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(string Which) // "Launching" for only that part, "-Launching" for every other one
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMOwnCodeTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("de-DE"); // a comma as decimal point: must change nothing

        App = typeof(AccountManager).Assembly;
        Log = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(App), Log);

        try
        {
            if (Which == "Launching") AccountManager.LoadSettings(); // otherwise an earlier part has

            foreach (Action Part in new Action[] { Values, FileText, Saving, Threads, Pictures, Servers, Games, Gathering, Places, WhoIsWhere, Helpers, Prompts, Logs, Following, SavedForm, FirstSettings, RecentOnes, SigningIn, AccountSettings, LaunchLinks, Launching, WebListener, WebAnswers, LuaModule, WaitingLaunches, ProjectFiles, Browser, Starting, Uninstalling, FavoritesFile, Regions, Prices, SettingsBoxes }.Where(Part => Which == null || (Which.StartsWith('-') ? Part.Method.Name != Which.Substring(1) : Part.Method.Name == Which)))
                try { Stopwatch Took = Stopwatch.StartNew(); Part(); if (Took.ElapsedMilliseconds > 10000) Console.WriteLine($"{Part.Method.Name} took {Took.ElapsedMilliseconds / 1000} s"); }
                catch (Exception x) { Check($"{Part.Method.Name} ended early: {x}", false); }

            Check("no cookie in the log", !Log.GetEvents().Any(Each => (Each.RenderedMessage + Each.GetExceptionString()).Contains("COOKIE")));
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

    private static Type T(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static bool Until(Func<bool> Done, int Ms = 5000) => SpinWait.SpinUntil(Done, Ms);
    private static string Throws(Action Do) { try { Do(); return null; } catch (Exception x) { return x.GetType().Name; } }
    private static SettingsStore Read(string Text) => SettingsStore.Read(new StringReader(Text));

    #region Settings

    private enum Colour { Red, Green }

    private static void Values()
    {
        SettingsGroup S = new SettingsGroup("S");

        Check("missing", S.Get("a") == null && !S.Has("a") && S.Get<int>("a") == 0 && !S.Get<bool>("a") && S.Get<string>("a") == null && S.Get<int>("a", 5) == 5 && S.Get(null) == null && !S.Has(null));
        S.Remove("a"); S.Remove(null);

        S.Set("a", "1"); S.Set("b", "true", "why"); S.Set("c", "x");
        S.Set("a", "2"); S.Set("b", "True");
        Check("a changed one keeps its place and comment", string.Join(",", S.All.Select(Each => $"{Each.Name}={Each.Value}#{Each.Note}")) == "a=2#,b=True#why,c=x#");
        S.Set("b", "true", "new");
        Check("a new comment replaces it", S.All[1].Note == "new");
        Check("names are case-sensitive", !S.Has("A") && S.Has("a"));

        foreach (string Empty in new[] { null, "", "  " }) { S.Set("a", "1"); S.Set("a", Empty); Check("empty removes", !S.Has("a") && S.All.Length == 2); }
        S.Set("a", "1");
        Check("added again it goes last", S.All[2].Name == "a");

        foreach (string Yes in new[] { "true", "True", "TRUE" }) { S.Set("v", Yes); Check(Yes, S.Get<bool>("v") && S.Get<bool>("v", false)); }

        S.Set("v", "1.5");
        Check("a point is a decimal point everywhere", S.Get<double>("v") == 1.5 && S.Get<decimal>("v") == 1.5m && S.Get<float>("v") == 1.5f);
        S.Set("v", "-12");
        Check("whole numbers", S.Get<int>("v") == -12 && S.Get<long>("v") == -12 && S.Get<short>("v") == -12 && S.Get<string>("v") == "-12");
        S.Set("v", "Green");
        Check("enum", S.Get<Colour>("v") == Colour.Green);

        foreach (string Bad in new[] { "x", "99999999999999999999999999999", "1;5", "NaN", "0x", "-", "=" })
        {
            S.Set("v", Bad);
            Check("damaged: " + Bad, S.Get<int>("v") == 0 && S.Get<int>("v", 7) == 7 && S.Get<long>("v", 8) == 8 && !S.Get<bool>("v") && S.Get<bool>("v", true) && double.IsFinite(S.Get<double>("v")) && S.Get<Colour>("v", Colour.Green) == Colour.Green
                && S.Get<byte>("v", 3) == 3 && S.Get<Guid>("v") == Guid.Empty && S.Get<DateTime>("v") == default && S.Get<object>("v") == null && S.Get<char[]>("v") == null);
        }
    }

    private static void FileText()
    {
        SettingsStore F = Read("lost=1\r\n\r\n; no=1\r\n# no=2\r\n  [ One ]  \r\n a = 1 \r\nb=x=y=z\nempty=\n=v\nnothing\n[Two]\nk=v\n[One]\nc=3\n[RBX Alt Manager]\nn=1\n");

        Check("sections", string.Join(",", F.All.Select(Each => Each.Heading)) == "One,Two,Roblox Account Manager");
        Check("reading", F.FileText() == "[One]\r\na=1\r\nb=x=y=z\r\nc=3\r\n\r\n[Two]\r\nk=v\r\n\r\n[Roblox Account Manager]\r\nn=1\r\n\r\n");
        Check("the mark at the start", Read("\uFEFF[A]\nb=1").Group("A").Get("b") == "1");
        Check("no sections", Read("").All.Length == 0 && new SettingsStore().FileText() == "");

        F = new SettingsStore();
        Check("the same section", F.Group("A") == F.Group("A") && F.Group("a") != F.Group("A"));
        F.Group("A").Set("x", "1", "about x");
        Check("a note above its setting", F.FileText() == "[A]\r\n# about x\r\nx=1\r\n\r\n");
        F.RemoveGroup("A"); F.RemoveGroup("nope");
        Check("a removed section", F.FileText() == "");

        F = new SettingsStore();
        F.Group("A\r\n[B]").Set("n", "1\r\nevil=1\n[C]\revil=2", "c\nevil=3\r\n[D]");
        foreach (string Name in new[] { "a\nevil", "evil=5", "#n", ";n", "[n", "\uFEFF[n", "", " " }) F.Group("A\r\n[B]").Set(Name, "v]");
        SettingsStore Again = Read(F.FileText());
        Check("line breaks add nothing", Again.All.Length == 1 && Again.All[0].All.Length == 1 && Again.All[0].All[0].Name == "n");
    }

    private static void Saving()
    {
        Check("a missing file", Throws(() => SettingsStore.Open("none.ini")) == "FileNotFoundException");

        SettingsStore F = new SettingsStore();
        F.Group("A").Set("é", "ü");
        F.SaveAs("one.ini");
        Check("UTF-8 without a mark", File.ReadAllBytes("one.ini").SequenceEqual(new UTF8Encoding(false).GetBytes("[A]\r\né=ü\r\n\r\n")));
        Check("read back", SettingsStore.Open("one.ini").Group("A").Get("é") == "ü" && SettingsStore.Open(Path.GetFullPath("one.ini")).Group("A").Get("é") == "ü");
        Directory.CreateDirectory("else");
        F.SaveAs(Path.GetFullPath("else/two.ini"));
        Check("an absolute path", File.Exists("else/two.ini"));

        F.Group("A").Set("é", "new");
        using (new FileStream("one.ini", FileMode.Open, FileAccess.Read, FileShare.Read))
            Check("a file in use throws", Throws(() => F.SaveAs("one.ini")) is "IOException" or "UnauthorizedAccessException");
        Check("a failed save leaves the old file and nothing else", SettingsStore.Open("one.ini").Group("A").Get("é") == "ü" && Directory.GetFiles(".").Length == 1);

        AccountManager.LoadSettings();
        AccountManager.SaveSettings();
        Check("the app's own settings", File.Exists("RAMSettings.ini") && AccountManager.General.Has("AccountJoinDelay") && SettingsStore.Open("RAMSettings.ini").FileText() == Read(AccountManager.AppSettings.FileText()).FileText());
    }

    private static void Threads()
    {
        SettingsStore F = new SettingsStore();
        SettingsGroup S = F.Group("S");
        S.Set("fixed", "5");
        ConcurrentQueue<Exception> Problems = new ConcurrentQueue<Exception>();
        bool Wrong = false;

        Parallel.For(0, 8, Thread =>
        {
            try
            {
                for (int i = 0; i < 300; i++)
                {
                    S.Set($"k{Thread}-{i % 20}", i.ToString());
                    if (i % 3 == 0) S.Remove($"k{Thread}-{(i + 7) % 20}");
                    if (S.Get<int>("fixed") != 5) Wrong = true;
                    F.Group("T" + i % 5).Set("a", "1");
                    if (i % 20 == 0) F.SaveAs("many.ini");
                }
            }
            catch (Exception x) { Problems.Enqueue(x); }
        });

        Check("many threads: " + (Problems.TryPeek(out Exception First) ? First.ToString() : ""), Problems.IsEmpty && !Wrong);
        F.SaveAs("many.ini");
        Check("the file is whole", SettingsStore.Open("many.ini").FileText() == F.FileText() && !File.Exists("many.ini.tmp"));

        long Before = GC.GetAllocatedBytesForCurrentThread();
        int Sum = 0;
        for (int i = 0; i < 100000; i++) { Sum += S.Get<int>("fixed"); if (S.Get<bool>("fixed")) Sum++; }
        long Used = GC.GetAllocatedBytesForCurrentThread() - Before;
        Check($"reading is cheap: {Used} bytes", Sum == 500000 && Used < 10_000_000);
    }

    #endregion

    #region Roblox's data

    /// <summary>Answers in Roblox's place, and remembers what was asked.</summary>
    private sealed class Fake : HttpMessageHandler
    {
        public Func<string, string, (HttpStatusCode, string)> Answer;
        public readonly ConcurrentQueue<(string Address, string Body, string Cookies)> Asked = new ConcurrentQueue<(string, string, string)>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            string Body = Request.Content == null ? null : await Request.Content.ReadAsStringAsync(Token);

            Asked.Enqueue((Request.RequestUri.PathAndQuery, Body, Request.Headers.TryGetValues("Cookie", out var Sent) ? string.Join(";", Sent) : null));

            (HttpStatusCode Status, string Text) = Answer(Request.RequestUri.PathAndQuery, Body);

            return new HttpResponseMessage(Status) { Content = new StringContent(Text, Encoding.UTF8, "application/json"), RequestMessage = Request };
        }

        public RestClient Client(string Address) => new RestClient(new RestClientOptions(Address) { ConfigureMessageHandler = _ => this });
    }

    private static void Pictures()
    {
        Fake Site = new Fake { Answer = (_, _) => (HttpStatusCode.OK, "{}") };
        Site.Client("https://thumbnails.roblox.com/").Execute(new RestRequest("v1/batch", Method.Post).AddJsonBody(new[] { PlayerPicture.Question("TOK") }));
        Site.Asked.TryDequeue(out var Sent);
        JObject Body = (JObject)JArray.Parse(Sent.Body)[0];
        Check("a token request: " + Sent.Body, Sent.Body == "[{\"requestId\":\"0:TOK:AvatarHeadshot:48x48:png:regular\",\"type\":\"AvatarHeadShot\",\"targetId\":0,\"token\":\"TOK\",\"format\":\"png\",\"size\":\"48x48\"}]" && Body.Count == 6 && (string)Body["requestId"] == "0:TOK:AvatarHeadshot:48x48:png:regular" && (string)Body["type"] == "AvatarHeadShot" && (long)Body["targetId"] == 0 && (string)Body["token"] == "TOK" && (string)Body["format"] == "png" && (string)Body["size"] == "48x48");

        PlayerPicture A = JsonConvert.DeserializeObject<PlayerPictures>("{\"data\":[{\"requestId\":\"r\",\"errorCode\":4,\"errorMessage\":\"m\",\"targetId\":7,\"state\":\"Completed\",\"imageUrl\":\"u\",\"version\":\"1\"}]}").Pictures[0];
        Check("a token answer", A.AskedAs == "r" && A.Link == "u");
        PlayerPicture B = JsonConvert.DeserializeObject<PlayerPictures>("{\"data\":[{\"targetId\":7,\"state\":\"Completed\",\"imageUrl\":\"u\"}]}").Pictures[0];
        Check("a picture answer", B.Link == "u" && B.AskedAs == null);
        LaunchPreset Saved = new LaunchPreset { Name = "N", Game = 5, PlaceName = "P", JobId = "J", Accounts = { new PresetAccount { Id = 7, Username = "U" } } };
        string Written = JsonConvert.SerializeObject(Saved);
        Check("a launch preset's file keeps its names: " + Written, Written == "{\"Name\":\"N\",\"PlaceId\":5,\"PlaceName\":\"P\",\"JobId\":\"J\",\"Accounts\":[{\"UserId\":7,\"Username\":\"U\"}]}" && JsonConvert.DeserializeObject<LaunchPreset>(Written) is { Game: 5 } Again && Again.Accounts[0].Id == 7);
    }

    private static void Servers()
    {
        ServerPage Page = JsonConvert.DeserializeObject<ServerPage>("{\"previousPageCursor\":null,\"nextPageCursor\":\"n\",\"data\":[{\"id\":\"i\",\"maxPlayers\":10,\"playing\":3,\"playerTokens\":[\"a\",\"b\"],\"players\":[{\"id\":1}],\"fps\":59.98,\"ping\":45,\"name\":\"N\",\"vipServerId\":5,\"accessCode\":\"c\"},{\"id\":\"j\",\"ping\":null,\"fps\":null}]}");
        GameServer S = Page.Servers[0];

        Check("a page", Page.Next == "n" && Page.Servers.Count == 2);
        Check("a server", S.JobId == "i" && S.Slots == 10 && S.PlayerCount == 3 && S.PlayerTokens.Count == 2 && S.PingMs == 45 && S.AccessCode == "c");
        Check("the columns", S.Players == "3/10" && S.Ping == "45" && Page.Servers[1].Ping == "" && Page.Servers[1].Players == "0/0");
        Check("access code", !S.JoinsByAccessCode); S.IsPrivate = true; S.Region = "EU"; Check("access code for a private one", S.JoinsByAccessCode && S.Kind == "VIP" && S.Region == "EU"); S.AccessCode = ""; Check("no code", !S.JoinsByAccessCode);
        JObject Json = JObject.FromObject(S);
        Check("columns are not saved", new[] { "Players", "Ping", "Region", "Kind", "JoinsByAccessCode" }.All(Each => Json.Property(Each) == null));
        string Told = "none"; S.PropertyChanged += (s, e) => Told = e.PropertyName; S.NotifyChanged();
        Check("every column", string.IsNullOrEmpty(Told));
        ServerPage Fresh = JsonConvert.DeserializeObject<ServerPage>("{}");
        Check("nothing sent", PublicServers.IsLastPage(Fresh.Next) && Fresh.Servers != null);

        // Three pages, the last of which points to the end, or back to the second
        foreach (string After in new[] { "null", "\"b\"" })
        {
            Fake Site = new Fake { Answer = (Path, _) => (HttpStatusCode.OK, $"{{\"nextPageCursor\":{(Path.Contains("cursor=c") ? After : Path.Contains("cursor=b") ? "\"c\"" : "\"b\"")},\"data\":[]}}") };
            int Pages = 0;
            string Error = PublicServers.ForEachPage(new ServerQuery { PlaceId = 1, MaxPages = 50, Client = Site.Client("https://games.roblox.com/") }, _ => { Pages++; return true; }).GetAwaiter().GetResult();
            Check($"every page once, then {After}: {Pages}", Error == null && Pages == 3 && Site.Asked.Count == 3);
        }
    }

    private static void Games()
    {
        PlaceInfo D = new PlaceInfo { Name = "[UPD 5] Pet  Sim! 99% \U0001F43E v1.0_x [X]" };
        Check("filtered name: " + D.PlainName, D.PlainName == "Pet  Sim 99%  v1.0_x" && D.Name.StartsWith("[UPD"));
        D.Name = null;
        Check("a null name", D.Name == "" && D.PlainName == "");
        Check("a bracket left open", new PlaceInfo { Name = "[abc" }.PlainName == "abc");
        D = PlaceInfo.Placeholder();
        Check("unknown", D.PlaceId == 0 && D.Name == "Unknown" && new RecentGame { Place = D }.HasUnknownName && new RecentGame().HasUnknownName && !new RecentGame { Place = PlaceInfo.Placeholder(1, "A") }.HasUnknownName);

        string Saved = "[{\"Details\":{\"filteredName\":\"Old\",\"placeId\":12,\"description\":null,\"url\":\"u\",\"builderId\":3,\"price\":null,\"universeId\":9,\"name\":\"Old [A]\",\"extra\":1},\"More\":true}]";
        RecentGame G = JsonConvert.DeserializeObject<List<RecentGame>>(Saved)[0];
        Check("a saved game", G.Place.PlaceId == 12 && G.Place.Name == "Old [A]" && G.Place.PlainName == "Old" && G.Place.CreatorId == 3 && G.Place.Universe == 9);
        G.WhenKnown = () => { };
        JObject Again = JObject.FromObject(G);
        Check("saved again: " + Again, Again.Count == 1 && (string)Again["Details"]["name"] == "Old [A]" && (long)Again["Details"]["placeId"] == 12 && Again["Details"]["hasVerifiedBadge"] != null);

        // Other versions of the app read these files: the names, their order and what is left out stay as they are, to the byte
        string Whole = "{\"name\":\"A \u00e9 [B]\",\"imageToken\":\"T\",\"price\":4,\"universeRootPlaceId\":5,\"universeId\":6,\"reasonProhibited\":\"R\",\"isPlayable\":true,\"hasVerifiedBadge\":true,\"builderId\":7,\"builder\":\"C\",\"url\":\"U\",\"sourceDescription\":\"SD\",\"sourceName\":\"SN\",\"description\":\"D\",\"placeId\":0}";
        string Written = JsonConvert.SerializeObject(JsonConvert.DeserializeObject<List<RecentGame>>("[{\"Details\":" + Whole + "},{\"Details\":{\"name\":\"N\",\"placeId\":3}},{\"Details\":null}]"));
        Check("RecentGames.json to the byte: " + Written, Written == "[{\"Details\":{\"placeId\":0,\"description\":\"D\",\"sourceName\":\"SN\",\"sourceDescription\":\"SD\",\"url\":\"U\",\"builder\":\"C\",\"builderId\":7,\"hasVerifiedBadge\":true,\"isPlayable\":true,\"reasonProhibited\":\"R\",\"universeId\":6,\"universeRootPlaceId\":5,\"price\":4,\"imageToken\":\"T\",\"filteredName\":\"A \",\"name\":\"A \u00e9 [B]\"}},{\"Details\":{\"placeId\":3,\"builderId\":0,\"hasVerifiedBadge\":false,\"isPlayable\":false,\"universeId\":0,\"universeRootPlaceId\":0,\"price\":0,\"filteredName\":\"N\",\"name\":\"N\"}},{\"Details\":null}]");
        Written = JsonConvert.SerializeObject(JsonConvert.DeserializeObject<List<FavoriteGame>>("[{\"Details\":" + Whole + ",\"PlaceID\":0,\"PrivateServer\":\"P\",\"Name\":\"M\"}]"));
        Check("FavoriteGames.json to the byte: " + Written, Written == "[{\"Name\":\"M\",\"PrivateServer\":\"P\",\"PlaceID\":0,\"Details\":{\"placeId\":0,\"description\":\"D\",\"sourceName\":\"SN\",\"sourceDescription\":\"SD\",\"url\":\"U\",\"builder\":\"C\",\"builderId\":7,\"hasVerifiedBadge\":true,\"isPlayable\":true,\"reasonProhibited\":\"R\",\"universeId\":6,\"universeRootPlaceId\":5,\"price\":4,\"imageToken\":\"T\",\"filteredName\":\"A \",\"name\":\"A \u00e9 [B]\"}}]");

        // Roblox can't be reached here, so what the file said must stay, and a new one ends up unknown
        FavoriteGame F = JsonConvert.DeserializeObject<List<FavoriteGame>>("[{\"Name\":\"Mine\",\"PrivateServer\":\"VIP:x\",\"PlaceID\":77,\"Details\":{\"placeId\":77,\"name\":\"Kept\"}}]")[0];
        Check("a saved favourite", F.Title == "Mine" && F.PrivateLink == "VIP:x" && F.PlaceId == 77 && F.Place.Name == "Kept");
        JObject FavJson = JObject.FromObject(F);
        Check("a favourite saved again", string.Join(",", FavJson.Properties().Select(Each => Each.Name).OrderBy(Each => Each, StringComparer.Ordinal)) == "Details,Name,PlaceID,PrivateServer");
        FavoriteGame Plain = new FavoriteGame(0);
        Check("a favourite's first values", Plain.Title == "???" && Plain.PrivateLink == "");

        // The first lookup may wait 5 s for an account
        int Called = 0;
        RecentGame New = new RecentGame(78, "Given") { WhenKnown = () => Interlocked.Increment(ref Called) };
        Check("a failed lookup ends", New.UntilKnown(10).Wait(60000));
        Check("a failed lookup is unknown", New.Place.PlaceId == 78 && New.Place.Name == "Given");
        Check("the callback runs once", Until(() => Called == 1) && !Until(() => Called > 1, 200));
        RecentGame Bad = new RecentGame(0);
        Check("no place", Bad.UntilKnown().Wait(5000) && Bad.Place.Name == "Unknown" && !Bad.RefreshDetails().Result);
        Thread.Sleep(300);
        Check("a failed lookup keeps saved details", F.Place.Name == "Kept");
        RecentGame Filled = new RecentGame(); Task Waiting = Filled.UntilKnown(10);
        Check("nothing yet", !Waiting.Wait(100)); Filled.Place = PlaceInfo.Placeholder(5, "X"); Check("filled in directly", Waiting.Wait(2000));
    }

    #endregion

    #region Grouped lookups

    private static Task<string> Ask(object Gatherer, long Id) => (Task<string>)Gatherer.GetType().GetMethod("Ask").Invoke(Gatherer, new object[] { Id });

    private static void Gathering()
    {
        ConcurrentQueue<long[]> Sent = new ConcurrentQueue<long[]>();
        TaskCompletionSource Slow = new TaskCompletionSource();
        Func<long[], Task<Dictionary<long, string>>> Send = async Ids =>
        {
            Sent.Enqueue(Ids);
            if (Ids.Contains(1000)) await Slow.Task;
            if (Ids.Contains(2000)) throw new HttpRequestException("no");
            return Ids.Where(Each => Each != 5).ToDictionary(Each => Each, Each => "a" + Each);
        };
        object G = Activator.CreateInstance(T("GroupedLookups").GetNestedType("Gatherer`2", Any).MakeGenericType(typeof(long), typeof(string)), 10, Send);

        Task<string>[] Asked = Enumerable.Range(1, 25).Select(Each => Ask(G, Each)).ToArray();
        Task<string> Twice = Ask(G, 25);
        Check("answers come", Task.WaitAll(Asked, 5000) && Twice.Wait(1000) && Asked.Select((Each, At) => At == 4 ? Each.Result == null : Each.Result == "a" + (At + 1)).All(Each => Each));
        Check("groups of at most 10, each once: " + string.Join(",", Sent.Select(Each => Each.Length)), Sent.Count == 3 && Sent.All(Each => Each.Length <= 10) && Sent.SelectMany(Each => Each).Distinct().Count() == 25 && Sent.Sum(Each => Each.Length) == 25);

        Task<string> Held = Ask(G, 1000);
        Until(() => Sent.Count == 4);
        Task<string> Next = Ask(G, 1);
        Check("a new one does not wait for a group on its way", Next.Wait(2000) && !Held.IsCompleted);
        Slow.SetResult();
        Check("and that one ends too", Held.Wait(2000));

        Task<string> Fails = Ask(G, 2000), With = Ask(G, 3);
        Check("a failure reaches the whole group", Throws(() => Fails.GetAwaiter().GetResult()) == "HttpRequestException" && Throws(() => With.GetAwaiter().GetResult()) == "HttpRequestException");
        Check("and not the next", Ask(G, 3).Wait(2000));

        Task<string>[] Crowd = new Task<string>[2000];
        Parallel.For(0, Crowd.Length, i => Crowd[i] = Ask(G, 10 + i % 300));
        Check("many threads all get an answer", Task.WaitAll(Crowd, 10000));
        int Right = Crowd.Where((Each, i) => Each.Result == "a" + (10 + i % 300)).Count();
        Check($"many threads: {Right}", Right == 2000);

        // Pictures
        Task<string> Image(long Id, string Type = "Asset") => (Task<string>)T("GroupedLookups").GetMethod("PictureLink", Any).Invoke(null, new object[] { Id, Type });
        Fake Site = new Fake
        {
            Answer = (_, Body) => (HttpStatusCode.OK, new JObject
            {
                ["data"] = new JArray(JArray.Parse(Body).Where(Each => (long)Each["targetId"] != 3).Select(Each => new JObject
                {
                    ["requestId"] = (long)Each["targetId"] == 2 ? null : Each["requestId"], ["targetId"] = Each["targetId"], ["errorCode"] = (long)Each["targetId"] == 4 ? 4 : 0, ["imageUrl"] = (long)Each["targetId"] == 5 ? null : $"{Each["type"]}{Each["targetId"]}"
                }))
            }.ToString())
        };
        T("GroupedLookups").GetField("PicturesClient", Any).SetValue(null, Site.Client("https://thumbnails.roblox.com/"));

        Task<string>[] Images = { Image(1), Image(1, "Pass"), Image(2), Image(3), Image(4), Image(5) };
        Check("pictures", Task.WaitAll(Images, 5000) && string.Join(",", Images.Select(Each => Each.Result)) == "Asset1,Pass1,Asset2,UNK,UNK,UNK");
        Site.Asked.TryDequeue(out var Request);
        JObject Entry = (JObject)JArray.Parse(Request.Body)[0];
        Check("the request: " + Entry, Site.Asked.IsEmpty && Request.Address == "/v1/batch" && (string)Entry["requestId"] == "1:undefined:Asset:150x150::regular" && (string)Entry["type"] == "Asset" && (long)Entry["targetId"] == 1 && (string)Entry["size"] == "150x150" && Entry.ContainsKey("format"));
        Task<string>[] Lots = Enumerable.Range(10, 250).Select(Each => Image(Each)).ToArray();
        Task.WaitAll(Lots);
        Check("at most 100 pictures at once", Site.Asked.Count == 3 && Site.Asked.All(Each => JArray.Parse(Each.Body).Count <= 100));

        foreach ((HttpStatusCode, string) Reply in new[] { (HttpStatusCode.TooManyRequests, "{}"), (HttpStatusCode.OK, "<html>"), (HttpStatusCode.OK, "{}"), (HttpStatusCode.OK, "") })
        {
            Site.Answer = (_, _) => Reply;
            Check("a failed request throws: " + Reply, Throws(() => Image(1).GetAwaiter().GetResult()) == "HttpRequestException");
        }

        AccountManager.General.Set("DisableImages", "true");
        Check("images turned off", Image(1).IsCompleted && Image(1).Result == "");
        AccountManager.General.Remove("DisableImages");
    }

    private static Task<PlaceInfo> Place(long Id) => (Task<PlaceInfo>)T("GroupedLookups").GetMethod("PlaceDetails", Any).Invoke(null, new object[] { Id });

    private static void Places()
    {
        bool Refuse = false, Broken = false;
        Fake Games = new Fake(), Apis = new Fake { Answer = (Path, _) => (HttpStatusCode.OK, "{\"universeId\":" + (Path.Contains("/404/") ? "null" : "9" + Path.Split('/')[4]) + "}") };
        Games.Answer = (Path, _) =>
        {
            if (Broken) return (HttpStatusCode.OK, "<html>");
            if (Path.StartsWith("/v1/games?universeIds="))
                return (HttpStatusCode.OK, "{\"data\":[{\"id\":1,\"rootPlaceId\":555,\"name\":\"Public " + Path.Split('=')[1] + "\",\"description\":\"d\",\"creator\":{\"id\":8,\"name\":\"Maker\"}}]}");
            if (Refuse) return (HttpStatusCode.Unauthorized, "{}");
            return (HttpStatusCode.OK, new JArray(Path.Split('?')[1].Split('&').Select(Each => long.Parse(Each.Split('=')[1])).Where(Each => Each != 300 && Each != 404).Select(Each => new JObject { ["placeId"] = Each, ["name"] = "Signed " + Each, ["price"] = null, ["isPlayable"] = true })).ToString());
        };
        T("GroupedLookups").GetField("GamesClient", Any).SetValue(null, Games.Client("https://games.roblox.com/"));
        AccountManager.ApisClient = Apis.Client("https://apis.roblox.com/");

        Check("no place", Place(0).Result == null && Place(-5).Result == null && Games.Asked.IsEmpty);

        PlaceInfo P = Place(200).Result;
        Check("without an account", P.Name == "Public 9200" && P.PlaceId == 200 && P.About == "d" && P.Creator == "Maker" && P.CreatorId == 8 && P.StartPlace == 555 && P.Universe == 9200 && P.CanBePlayed && P.Link == "https://www.roblox.com/games/200" && Games.Asked.All(Each => Each.Cookies == null));

        AccountManager.AnySignedIn = new Account { SignInCookie = "COOKIE" };
        Games.Asked.Clear();
        Task<PlaceInfo>[] All = new long[] { 201, 202, 201, 300, 404 }.Select(Place).ToArray();
        Check("several", Task.WaitAll(All, 10000) && All[0].Result.Name == "Signed 201" && All[1].Result.Name == "Signed 202" && All[2].Result.Name == "Signed 201" && All[3].Result.Name == "Public 9300" && All[4].Result == null);
        (string Address, string Body, string Cookies) First = Games.Asked.First();
        Check("one signed-in request: " + First.Address, Games.Asked.Count(Each => Each.Address.StartsWith("/v1/games/multiget")) == 1 && First.Address.Count(Each => Each == '&') == 3 && First.Address.Contains("placeIds=201") && First.Address.Contains("placeIds=404") && First.Cookies == ".ROBLOSECURITY=COOKIE");

        Games.Asked.Clear();
        All[0].Result.Name = "Changed";
        Check("remembered, and nobody else's changes show", Place(201).Result.Name == "Signed 201" && Games.Asked.IsEmpty);

        Task.WaitAll(Enumerable.Range(1000, 120).Select(Each => Place(Each)).ToArray());
        Check("at most 50 places at once", Games.Asked.Count == 3 && Games.Asked.All(Each => Each.Address.Count(Is => Is == '=') <= 50));
        Task.WaitAll(Enumerable.Range(2000, 400).Select(Each => Place(Each)).ToArray());
        Check("what is remembered is limited", ((IDictionary)T("GroupedLookups").GetField("Remembered", Any).GetValue(null)).Count <= 200 && ((IDictionary)T("GroupedLookups").GetField("OnTheirWay", Any).GetValue(null)).Count == 0);

        Refuse = true;
        Check("refused", Place(203).Result.Name == "Public 9203");
        Broken = true;
        Check("nonsense", Place(204).Result == null);
        AccountManager.AnySignedIn = new Account { SignInCookie = "COOKIE;\r\n" }; // .NET quotes a cookie it can't send in its error
        Broken = Refuse = false;
        Check("a damaged cookie", Place(205).Result.Name == "Public 9205");
        AccountManager.AnySignedIn = new Account { SignInCookie = "COOKIE" };

        RecentGame G = new RecentGame { Place = PlaceInfo.Placeholder(206) };
        Check("a name found later", G.RefreshDetails().Result && G.Place.Name == "Signed 206" && !G.RefreshDetails().Result);
        int Called = 0;
        FavoriteGame F = new FavoriteGame(207, "Fav", "") { Place = PlaceInfo.Placeholder(207, "Fav"), WhenKnown = () => Called++ };
        Check("a favourite is looked up and saved once", Until(() => F.Place.Name == "Signed 207" && Called == 1) && F.Title == "Fav");

        // A place that is known already is found at once, maybe before the favourite is ready: its details must win, in the file too
        bool Kept = true;
        for (int i = 0; i < 40; i++)
        {
            FavoriteGame Quick = ServerList.AddFavoriteAsync(207, "VIP:" + i, "Quick").Result;
            Kept &= Until(() => Quick.Place.Name == "Signed 207");
        }
        Check("a known place added as a favourite keeps its details", Kept && Until(() =>
        {
            try { return JArray.Parse(File.ReadAllText("FavoriteGames.json")) is { Count: 40 } All && All.All(Each => (string)Each["Details"]["name"] == "Signed 207" && (string)Each["Name"] == "Quick (VIP)"); }
            catch (Exception x) when (x is IOException || x is JsonException) { return false; } // being saved right now
        }));
        AccountManager.AnySignedIn = null;

        string Said = null;
        try { new Account { SignInCookie = "COOKIE;x" }.MakeRequest("v1"); } catch (Exception x) { Said = x.ToString(); }
        Check("a damaged cookie is not in the error: " + Said, Said != null && !Said.Contains("COOKIE;x"));

        // The missing assets window writes such an error to the log. Its account can be removed while it loads; it then asks as the last used one
        Type Window = App.GetType("RBX_Alt_Manager.MissingAssetsDialog") ?? App.GetTypes().Single(Each => Each.Name == "MissingAssetsDialog");
        object Dialog = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Window), Row = Activator.CreateInstance(Window.GetNestedType("AssetRow", Any), true);
        Window.GetField("Buyer", Any).SetValue(Dialog, new Account());
        Window.GetField("Cancel", Any).SetValue(Dialog, new CancellationTokenSource());
        AccountManager.AnySignedIn = new Account { SignInCookie = "COOKIE;x" };
        try { Said = null; ((Task)Window.GetMethod("Load", Any).Invoke(Dialog, new[] { Row })).GetAwaiter().GetResult(); } catch (Exception x) { Said = x.ToString(); }
        AccountManager.AnySignedIn = null;
        Check("nor in the missing assets window's: " + Said, Said != null && Said.Contains("damaged") && !Said.Contains("COOKIE;x"));

        // Without its picture an item keeps its name and can still be bought
        T("GroupedLookups").GetField("PicturesClient", Any).SetValue(null, new Fake { Answer = (_, _) => (HttpStatusCode.TooManyRequests, "{}") }.Client("https://thumbnails.roblox.com/"));
        Row.GetType().GetField("Details", Any).SetValue(Row, JObject.Parse("{\"Name\":\"Hat\",\"IsForSale\":true,\"PriceInRobux\":5}"));
        try { Said = null; ((Task)Window.GetMethod("Load", Any).Invoke(Dialog, new[] { Row })).GetAwaiter().GetResult(); } catch (Exception x) { Said = x.ToString(); }
        Check("an item whose picture fails is still loaded: " + Said, Said == null && (string)Row.GetType().GetProperty("Name").GetValue(Row) == "Hat" && (bool)Row.GetType().GetProperty("CanBuy").GetValue(Row));
    }

    private static void WhoIsWhere()
    {
        Fake Site = new Fake { Answer = (_, _) => (HttpStatusCode.OK, "{\"userPresences\":[{\"userPresenceType\":1,\"userId\":5},{\"userPresenceType\":2,\"lastLocation\":\"L\",\"placeId\":7,\"rootPlaceId\":8,\"gameId\":\"g\",\"universeId\":9,\"userId\":5,\"lastOnline\":\"2026-01-02T03:04:05.6Z\",\"new\":1},{\"userPresenceType\":0,\"placeId\":null,\"gameId\":null,\"userId\":6,\"lastOnline\":null},null]}") };
        Whereabouts.Client = Site.Client("https://presence.roblox.com/");

        if (!Tools.IsOnline()) { Console.WriteLine("Skipped: presence is only asked for when Windows says it is online"); return; }

        Dictionary<long, UserWhereabouts> Found = Whereabouts.Find(null, 5, 6).Result;
        Check("presence", Found.Count == 2 && Found[5] is { Doing: UserActivity.InGame, PlaceId: 7, StartPlace: 8, JobId: "g" } && Found[6].Doing == UserActivity.Offline && Found[6].PlaceId == null);

        foreach ((HttpStatusCode, string) Reply in new[] { (HttpStatusCode.OK, "{}"), (HttpStatusCode.OK, "<html>"), (HttpStatusCode.OK, "{\"userPresences\":null}"), (HttpStatusCode.OK, "{\"userPresences\":[{\"userId\":\"x\"}]}"), (HttpStatusCode.BadRequest, "{\"userPresences\":[]}") })
        {
            Site.Answer = (_, _) => Reply;
            int Before = Log.GetEvents().Length;
            Check("no presence in " + Reply, Whereabouts.Find(null, 5).Result == null && Log.GetEvents().Length == Before + 1);
        }
    }

    #endregion

    #region Helpers

    private class Small { public string Name; public int Number; }

    private static void Helpers()
    {
        Check("MD5", Tools.MD5("abc") == "900150983CD24FB0D6963F7D28E17F72" && Tools.MD5("") == "D41D8CD98F00B204E9800998ECF8427E" && Tools.MD5("é") == Tools.MD5("?") && Tools.MD5(null) == Tools.MD5(""));

        foreach (DateTimeKind Kind in Enum.GetValues<DateTimeKind>())
            Check("tick " + Kind, new DateTime(1970, 1, 2, 0, 0, 1, 250, Kind).AddTicks(9).ToRobloxTick() == 86401.25);

        Check("JSON", "{\"Name\":\"a\",\"Number\":2}".TryParseJson(out Small S) && S.Name == "a" && S.Number == 2 && " [1] ".TryParseJson(out JToken L) && L is JArray && "{} // c".TryParseJson(out JObject _));
        Check("the word null", "null".TryParseJson(out Small N) && N == null);
        foreach (string Bad in new[] { null, "", " ", "{", "x", "[1]", "{\"Name\":\"a\",\"Other\":1}", "{\"Number\":\"q\"}", "{\"Number\":99999999999}", "{\"Name\":\"a\"} {}", "{\"Name\":\"a\"}x", "{\"Name\":{}}" })
            Check("not a Small: " + Bad, !Bad.TryParseJson(out Small R) && R == null);
        Check("too deep", !(new string('[', 100000) + new string(']', 100000)).TryParseJson(out JToken _));
        Parallel.For(0, 2000, i => { if (!$"{{\"Name\":\"{i}\"}}".TryParseJson(out Small Each) || Each.Name != i.ToString()) Check("JSON from many threads", false); });

        using Process Me = Process.GetCurrentProcess();
        Check("the command line by WMI", (string)typeof(ProcessReader).GetMethod("GetCommandLineWmi", Any).Invoke(null, new object[] { Me }) == Me.GetCommandLine());

        using Process Gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true });
        Gone.WaitForExit();
        Check("a closed process has none", typeof(ProcessReader).GetMethod("GetCommandLineWmi", Any).Invoke(null, new object[] { Gone }) == null);
        Check("a message to no window", !Tools.Post((IntPtr)(-2), 0, 0, 0));
    }

    private static void Prompts()
    {
        string Key = Tools.MD5("C.I.T");
        AccountManager.Prompts.Set(Key, "true");
        Check("a remembered yes", Questions.Ask("C", "I", "T"));
        AccountManager.Prompts.Set(Key, "false");
        Check("a remembered no", !Questions.Ask("C", "I", "T"));
        AccountManager.Prompts.Set(Key, "true");
        Check("not used when it can't be remembered", !Questions.Ask("C", "I", "T", false)); // there is no interface in this test, which counts as no
        Check("reset", Questions.ForgetAnswers() == 1 && AccountManager.Prompts.All.Length == 0 && !Questions.Ask("C", "I", "T") && AccountManager.Prompts.All.Length == 0);
    }

    #endregion

    #region Roblox's logs

    private static readonly string LogsFolder = "logs";

    private static Process Holder(string File)
    {
        Process Made = Process.Start(new ProcessStartInfo(Environment.ProcessPath) { ArgumentList = { "hold", File }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true });

        Made.StandardOutput.ReadLine(); // it has the file open now

        return Made;
    }

    private static void LetGo(params Process[] All)
    {
        foreach (Process Each in All)
        {
            try { Each.StandardInput.Close(); } catch { }
            if (!Each.WaitForExit(5000)) Each.Kill();
            Each.Dispose();
        }
    }

    private static string Named(DateTime Utc, string Rest) => Path.GetFullPath(Path.Combine(LogsFolder, $"0.751.0.7511605_{Utc:yyyyMMdd'T'HHmmss'Z'}_Player_{Rest}_last.log"));
    private static string FindOpen(Process Of, double Seconds = 0, Dictionary<string, int> Remember = null) => (string)T("RobloxLogs").GetMethod("FindOpen", Any).Invoke(null, new object[] { Of.Id, Of.StartTime.AddSeconds(Seconds), Remember });

    private delegate DateTime? TimeOf(ReadOnlySpan<char> Name);

    private static void Logs()
    {
        T("RobloxBackground").GetField("LogsFolder", Any).SetValue(null, Path.GetFullPath(LogsFolder));

        using Process Me = Process.GetCurrentProcess();
        Check("no folder yet", FindOpen(Me) == null);
        Directory.CreateDirectory(LogsFolder);

        TimeOf MadeAt = T("RobloxLogs").GetMethod("MadeAt", Any).CreateDelegate<TimeOf>();
        Check("the time in a name", MadeAt("0.751.0.7511605_20261225T192916Z_Player_4AF34_last.log") == new DateTime(2026, 12, 25, 19, 29, 16, DateTimeKind.Utc));
        foreach (string Other in new[] { "0.751.0.7511605_20261225T192917Z_Player_A2654_CrashHandler_last.log", "x_Player_1_last.log", "_Player_1_last.log", "_Player__last.log", "0.7_20261325T192916Z_Player_4_last.log", "0.7_20261225T192916Z_Studio_4_last.log", "" })
            Check("not a client's log: " + Other, MadeAt(Other) == null);

        DateTime Now = DateTime.UtcNow;
        for (int i = 0; i < 3000; i++) File.Create(Named(Now.AddMinutes(-10 - i), i.ToString("X5"))).Dispose();
        File.Create(Named(Now.AddSeconds(4), "FFFFF")).Dispose(); // newer than all, and nobody's

        MethodInfo Candidates = T("RobloxLogs").GetMethod("Candidates", Any);
        object[] Of = { Now };
        Check("only the new one is looked into", ((List<string>)Candidates.Invoke(null, Of)).SequenceEqual(new[] { Named(Now.AddSeconds(4), "FFFFF") }));
        long Before = GC.GetAllocatedBytesForCurrentThread();
        Candidates.Invoke(null, Of);
        long Used = GC.GetAllocatedBytesForCurrentThread() - Before;
        Check($"the old ones cost no memory: {Used} bytes", Used < 20_000);

        string Of1 = Named(Now, "AAAAA"), Of2 = Named(Now.AddSeconds(1), "BBBBB"), OfCrash = Named(Now.AddSeconds(2), "CCCCC_CrashHandler"), OfOld = Named(Now.AddMinutes(-5), "DDDDD"), OfOther = Path.GetFullPath(Path.Combine(LogsFolder, "other.log"));
        Process First = Holder(Of1), Second = Holder(Of2), Crash = Holder(OfCrash), Old = Holder(OfOld), Other1 = Holder(OfOther);

        try
        {
            Stopwatch Took = Stopwatch.StartNew();
            Check("its own log", FindOpen(First) == Of1);
            Console.WriteLine($"Finding a log among 3000 took {Took.ElapsedMilliseconds} ms");
            Check("the other's own", FindOpen(Second) == Of2);
            Check("the crash handler's is skipped", FindOpen(Crash) == null);
            Check("one from long before is not its own", FindOpen(Old) == null);
            Check("another program's file", FindOpen(Other1) == null);
            Check("an old id given to a new process", FindOpen(First, 2) == null);
            Check("a process with nothing open", FindOpen(Me) == null);
            Dictionary<string, int> NotIts = new Dictionary<string, int>();
            for (int i = 0; i < 5; i++) FindOpen(Other1, 0, NotIts);
            Took.Restart();
            Check("logs that are not its own are asked about three times", FindOpen(Other1, 0, NotIts) == null && NotIts.Count >= 2 && NotIts.Values.All(Each => Each == 3) && Took.ElapsedMilliseconds < 150);

            // One answer from Windows serves everyone who looks at the same moment, but not for long
            IDictionary Answers = (IDictionary)T("RobloxLogs").GetField("Answers", Any).GetValue(null);
            long AskedAt() => (long)((System.Runtime.CompilerServices.ITuple)Answers[Of1])[0];
            Answers.Clear();
            FindOpen(First); FindOpen(Second);
            long At = AskedAt();
            Took.Restart();
            for (int i = 0; i < 5; i++) FindOpen(Second);
            Check("an answer is shared", FindOpen(First) == Of1 && (AskedAt() == At || Took.ElapsedMilliseconds > 700));
            Process Late = null;
            try
            {
                string OfLate = Named(DateTime.UtcNow, "ABABA");
                File.Create(OfLate).Dispose();
                FindOpen(Other1); // answered while nobody has it open
                bool Asked = Answers.Contains(OfLate);
                Late = Holder(OfLate);
                Thread.Sleep(1100);
                Check("an old answer is not", Asked && FindOpen(Late) == OfLate);
            }
            finally { if (Late != null) LetGo(Late); }

            for (int i = 0; i < 80; i++) if (FindNew(First) != Of1) { Check("sessions are given back", false); break; } // Windows has 64

            // As if it was asked more than half a minute ago, about a log nobody looks at any more
            object Known = Answers[Of1];
            Answers["old"] = Activator.CreateInstance(Known.GetType(), Environment.TickCount64 - 31000, ((System.Runtime.CompilerServices.ITuple)Known)[1]);
            Answers.Remove(Of1);
            Check("what Windows answered is not kept for ever", FindOpen(First) == Of1 && Answers.Contains(Of1) && !Answers.Contains("old"));

            string FindNew(Process Of) { Answers.Clear(); return FindOpen(Of); } // asks Windows again
        }
        finally { LetGo(First, Second, Crash, Old, Other1); }

        string Shared = Named(DateTime.UtcNow, "EEEEE");
        Process[] Many = Enumerable.Range(0, 12).Select(_ => Holder(Shared)).ToArray();
        try { Check("a file open in many programs", Many.All(Each => FindOpen(Each) == Shared)); }
        finally { LetGo(Many); }
    }

    private static void Following()
    {
        AccountManager.Watcher.Set("ExitIfNoConnection", "false");

        Type Class = T("WatchedClient");
        object Get(object From, string Name) => Class.GetField(Name, Any).GetValue(From);
        int Said(string Text) => Log.GetEvents().Count(Each => Each.RenderedMessage.Contains(Text));

        string Path = Named(DateTime.UtcNow, "ABCDE");
        Process Stand = Holder(Path);
        int Pid = Stand.Id;
        object Client = Activator.CreateInstance(Class, Process.GetProcessById(Pid));

        Check("the log is found and opened", Until(() => Get(Client, "Log") != null) && ((FileStream)Get(Client, "Log")).Name == Path && Until(() => Said($"Found the log of {Pid}") == 1));
        FileStream Stream = (FileStream)Get(Client, "Log");
        File.Delete(Path);
        Check("Roblox may delete it", !File.Exists(Path));
        LetGo(Stand);
        Check("closed with its client", Until(() => !Stream.CanRead));

        // No log of its own: looked for again, until it closes
        Stand = Holder(System.IO.Path.GetFullPath("else/x"));
        Pid = Stand.Id;
        Client = Activator.CreateInstance(Class, Process.GetProcessById(Pid));
        Check("looked for again", Until(() => (int)Get(Client, "Looks") >= 2, 8000) && Get(Client, "Log") == null);
        LetGo(Stand);
        Check("given up when it closes", Until(() => Said($"Gave up looking for the log of {Pid}") == 1) && Get(Client, "Log") == null);

        // Found just as the client was let go of: the stream is not kept
        Client = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Class);
        Class.GetField("Reading", Any).SetValue(Client, new object());
        Class.GetField("LogClosed", Any).SetValue(Client, true);
        File.WriteAllText("late.log", "x");
        Class.GetMethod("OpenLog", Any).Invoke(Client, new object[] { "late.log" });
        Check("nothing stays open", Get(Client, "Log") == null && Throws(() => new FileStream("late.log", FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()) == null);
    }

    #endregion

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int RegLoadAppKey(string File, out IntPtr Key, int Access, int Options, int Reserved);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern int RegOverridePredefKey(IntPtr Key, IntPtr With);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr Key);

    /// <summary>Does something with a throw-away registry in the place of this user's own. False, with nothing done, when that can't be had.</summary>
    private static bool WithOwnRegistry(Action Do)
    {
        IntPtr User = unchecked((IntPtr)(int)0x80000001);

        if (RegLoadAppKey(Path.GetFullPath($"user-{Guid.NewGuid():N}.hive"), out IntPtr Hive, 0xF003F, 1, 0) != 0) return false;

        try
        {
            if (RegOverridePredefKey(User, Hive) != 0) return false;

            using (Microsoft.Win32.RegistryKey Windows = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software"))
                if (Windows != null) return false; // still this user's own

            Do();

            return true;
        }
        finally { RegOverridePredefKey(User, IntPtr.Zero); RegCloseKey(Hive); }
    }

    /// <summary>Uninstalling: the start-up entry goes when it is this exe's.</summary>
    private static void Uninstalling()
    {
        const string Run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", Mine = @"C:\New\App.exe";
        List<string> Wrong = new List<string>();

        bool Done = WithOwnRegistry(() =>
        {
            Static(T("SelfInstall"), "RemoveStartupEntry", Mine); // no such key at all

            foreach ((string Entry, bool Goes) in new[] { ("\"" + Mine + "\" -startup", true), (Mine.ToUpperInvariant() + " -startup", true), (@"""C:\Old\App.exe"" -startup", false), ("something else", false) })
            {
                using Microsoft.Win32.RegistryKey Key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Run);

                Key.SetValue("Roblox Account Manager", Entry); Key.SetValue("Other", Mine);
                Static(T("SelfInstall"), "RemoveStartupEntry", Mine);

                if ((Key.GetValue("Roblox Account Manager") == null) != Goes || Key.GetValue("Other") == null) Wrong.Add(Entry);
            }
        });

        Check("uninstalling removes only its own start-up entry: " + string.Join(", ", Wrong), Done && Wrong.Count == 0 && !Log.GetEvents().Any(Each => Each.RenderedMessage.StartsWith("Could not remove the start-up")));
    }

    /// <summary>In Settings: which text boxes take effect when, and what is kept.</summary>
    private static void SettingsBoxes()
    {
        Exception Problem = null;

        Thread Drawing = new Thread(() =>
        {
            try
            {
                Type Page = App.GetType("RBX_Alt_Manager.UI.SettingsPage", true);
                System.Windows.Application Ours = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                App.GetType("RBX_Alt_Manager.UI.AppTheme", true).GetMethod("Apply", Any).Invoke(null, new object[] { Ours });

                object Settings = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Page); // without its pages: nothing here reads the registry

                System.Windows.Controls.TextBox Box(string Build, string Text)
                {
                    System.Windows.Controls.StackPanel Body = new System.Windows.Controls.StackPanel();
                    Page.GetMethod(Build, Any).Invoke(Settings, new object[] { Body });
                    return Inside(Body).OfType<System.Windows.Controls.TextBox>().Single(Each => Each.Text == Text);
                }

                string Secret() => (string)App.GetType("RBX_Alt_Manager.Classes.WebPassword", true).GetProperty("Value", Any).GetValue(null);

                void Leave(System.Windows.Controls.TextBox From) => From.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, 0, From, null) { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });

                AccountManager.Watcher.Set("ExpectedWindowTitle", "A title");
                string Title() => (string)App.GetType("RBX_Alt_Manager.Classes.ClientWatcher", true).GetField("RightTitle", Any).GetValue(null);
                string Was = Title();
                System.Windows.Controls.TextBox Expected = Box("BuildWatcher", "A title");
                Expected.Text = "A tit";
                bool Waits = Title() == Was && AccountManager.Watcher.Get("ExpectedWindowTitle") == "A title";
                Leave(Expected);
                Check("the window title counts once its box is left", Waits && Title() == "A tit" && AccountManager.Watcher.Get("ExpectedWindowTitle") == "A tit");

                AccountManager.WebServer.Set("Password", "before"); // as an older version saved it
                System.Windows.Controls.TextBox Password = Box("BuildDeveloper", "before");
                Password.Text = " my pass ";
                Check("a password is kept without spaces at its ends", Secret() == "my pass" && Password.Text == " my pass ");
                Password.Text = "my-pass! ";
                Check("nor characters it can't have", Secret() == "mypass" && Password.Text == "mypass ");
                Check("and only encrypted", string.IsNullOrEmpty(AccountManager.WebServer.Get("Password")) && AccountManager.WebServer.Get("PasswordProtected") is { Length: > 100 } Sealed && !Sealed.Contains("mypass") && !Sealed.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes("mypass"))));
                Password.Text = "";
                Check("an emptied one is gone", Secret() == "" && string.IsNullOrEmpty(AccountManager.WebServer.Get("PasswordProtected")));
                AccountManager.WebServer.Set("PasswordProtected", "00FF");
                Check("one from another PC opens nothing", Secret() == "");
            }
            catch (Exception x) { Problem = x; }
        });

        Drawing.SetApartmentState(ApartmentState.STA);
        Drawing.Start();
        Drawing.Join();

        if (Problem != null) throw Problem;
    }

    private static IEnumerable<object> Inside(System.Windows.DependencyObject Of) =>
        System.Windows.LogicalTreeHelper.GetChildren(Of).Cast<object>().SelectMany(Each => Each is System.Windows.DependencyObject Part ? Inside(Part).Prepend(Each) : new[] { Each });

    private static void ProjectFiles()
    {
        // A DLL put next to the app must never be loaded in the place of Windows' own
        Check("Windows' DLLs come from System32 only", App.GetCustomAttribute<System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute>()?.Paths == System.Runtime.InteropServices.DllImportSearchPath.System32);
        string[] Imported = App.GetTypes().SelectMany(Each => Each.GetMethods(Any | BindingFlags.DeclaredOnly)).Select(Each => Each.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>()?.Value).Where(Each => Each != null).Distinct().ToArray();
        Check("and are all there: " + string.Join(", ", Imported), Imported.Length > 5 && Imported.All(Each => File.Exists(Path.Combine(Environment.SystemDirectory, Each))));

        AccountManager.Watcher.Set("ScanInterval", "2147483647"); AccountManager.Watcher.Set("ReadInterval", "-5");
        Check("damaged watcher times", (int)T("WatcherControl").GetProperty("ScanIntervalSeconds").GetValue(null) == 600 && (int)T("WatcherControl").GetProperty("ReadIntervalMs").GetValue(null) == 50);

        int MemoryLow(string Saved) { AccountManager.Watcher.Set("MemoryLowValue", Saved); return (int)T("WatcherControl").GetProperty("MemoryLowMB").GetValue(null); }
        Check("damaged low memory limit", MemoryLow("2147483647") == 1000 && MemoryLow("-5") == 20 && MemoryLow("x") == 200 && MemoryLow("") == 200 && MemoryLow("300") == 300);

        string[] Inside = App.GetManifestResourceNames();
        Check("handle.exe is gone", !Inside.Contains("handle.exe"));

        // The app's own logging set-up, written to this test's folder
        using Stream Config = App.GetManifestResourceStream("log4.config");
        System.Xml.XmlDocument Xml = new System.Xml.XmlDocument();
        Xml.Load(Config);
        ((System.Xml.XmlElement)Xml.SelectSingleNode("//param[@name='File']")).SetAttribute("value", Path.GetFullPath("log.txt"));
        var Repository = LogManager.CreateRepository("test");
        XmlConfigurator.Configure(Repository, Xml.DocumentElement);
        RollingFileAppender Writer = Repository.GetAppenders().OfType<RollingFileAppender>().Single();
        Check("the log's limits", Writer.MaxFileSize == 5 * 1024 * 1024 && Writer.MaxSizeRollBackups == 1 && Writer.StaticLogFileName && Writer.AppendToFile);
        ILog Logger = LogManager.GetLogger("test", "Account Manager");
        Logger.Info("hello é"); Logger.Debug("x");
        Repository.Shutdown();
        string[] Lines = File.ReadAllLines("log.txt");
        Check("a log line: " + Lines[0], Lines.Length == 2 && System.Text.RegularExpressions.Regex.IsMatch(Lines[0], @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d,\d{3} \[.+\] INFO  Account Manager - hello é$"));

        FileVersionInfo Info = FileVersionInfo.GetVersionInfo(App.Location);
        Check("credits", Info.LegalCopyright == "Copyright © CeoOfHomedepot 2026" && Info.ProductName == "Flam's Account Manager" && Info.FileDescription == "Flam's Account Manager" && Info.Comments == "Launch and manage several Roblox accounts");
    }
}
