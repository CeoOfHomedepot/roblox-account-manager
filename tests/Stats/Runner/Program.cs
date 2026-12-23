using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Layout;
using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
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
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for the Stats tab. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static string Pictures;

    [STAThread]
    private static int Main(string[] Args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        if (Args.Length > 1) Directory.CreateDirectory(Pictures = Path.GetFullPath(Args[1]));

        return Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMStatsTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        Environment.SetEnvironmentVariable("RAM_TEST_FAKE_LAUNCH", "1");
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\nCacheWarning=false\r\n");

        log4net.Repository.ILoggerRepository Repository = LogManager.GetRepository(typeof(AccountManager).Assembly);
        FileAppender LogFile = new FileAppender { File = Path.Combine(Work, "log.txt"), Layout = new PatternLayout("%level %message%newline"), LockingModel = new FileAppender.MinimalLock() };
        LogFile.ActivateOptions();
        BasicConfigurator.Configure(Repository, LogFile);

        try
        {
            Scales();

            if (Failed == 0) // the page would hang on the same numbers
            {
                AccountManager.LoadSettings();
                typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

                Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly; // as the app does
                AppTheme.Apply(Ours);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                Ours.DispatcherUnhandledException += (s, e) => { Check("the page threw " + e.Exception, false); e.Handled = true; };

                Days();
                Page();

                string Errors = string.Join("\n", File.ReadAllLines("log.txt").Where(Line => Line.StartsWith("ERROR") && !Line.Contains("The stats of 2020-01-01 could not be deleted")));
                Check("nothing was logged as an error: " + Errors, Errors.Length == 0);
            }
        }
        finally
        {
            Repository.Shutdown();
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Console.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Console.WriteLine($"{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static void Pump(int Ms)
    {
        Stopwatch Time = Stopwatch.StartNew();

        do
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
            Thread.Sleep(5);
        }
        while (Time.ElapsedMilliseconds < Ms);
    }

    // The graph's scale: ends for whatever may be drawn, and holds it
    private static void Scales()
    {
        MethodInfo Scale = typeof(StatGraph).GetMethod("Scale", Any), CanDraw = typeof(StatGraph).GetMethod("CanDraw", Any);
        List<double> Odd = new List<double> { 0, 1, 0.1, 5e-324, 1e-323, 3e-322, 2.2e-308, 1e-300, 1e-45, 1e-9, 16777217, 1e15, 3.4e38, 9.9e299, 1e300, 1e307, 1.6e308, double.MaxValue, double.PositiveInfinity, double.NaN };
        Random Dice = new Random(6);

        for (int i = 0; i < 60; i++) Odd.Add(BitConverter.Int64BitsToDouble(Dice.NextInt64()));

        Odd.AddRange(Odd.ToArray().Select(Each => -Each));

        double[] All = Odd.Where(Each => CanDraw == null ? Math.Abs(Each) <= 1e300 : (bool)CanDraw.Invoke(null, new object[] { Each })).ToArray();
        string At = "", Wrong = null;

        string Since(double Seconds) => (string)typeof(StatGraph).GetMethod("Since", Any).Invoke(null, new object[] { Seconds });
        DateTime Then = DateTime.Now.AddDays(-1);
        Check("a day ago has its whole time: " + Since(24 * 3600), new[] { Then, Then.AddMinutes(1) }.Any(Each => Since(24 * 3600) == $"{Each:ddd} {Each:t}"));
        Check("a week ago does not look like today: " + Since(7 * 24 * 3600), Since(7 * 24 * 3600).Contains(DateTime.Now.AddDays(-7).ToString("M")));

        Thread Work = new Thread(() =>
        {
            foreach (double Least in All)
                foreach (double Most in All)
                {
                    if (Most < Least) continue;

                    At = $"{Least:R} to {Most:R}";

                    (double Low, double Step) = ((double, double))Scale.Invoke(null, new object[] { Least, Most });

                    if (!double.IsFinite(Low) || !double.IsFinite(Low + Step * 4) || !(Step > 0) || Low > Least + Step * 1e-6 || Low + Step * 4 < Most - Step * 1e-6) Wrong ??= $"{At} gives {Low:R} and {Step:R}";
                }
        }) { IsBackground = true };

        Work.Start();
        bool Ended = Work.Join(10000);
        Check("the scale never ends for " + At, Ended);
        Check("a wrong scale: " + Wrong, Wrong == null);
    }

    // What is kept for a week (Nexus\StatDays.cs): its files, odd ones too, what a new start makes of them, and the file for a spreadsheet
    private static void Days()
    {
        const int Size = StatDays.StepSeconds;
        Type Days = typeof(StatDays);
        string Folder = (string)Days.GetField("Folder", Any).GetValue(null);
        long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Size;
        string FileOf(long Step) => (string)Days.GetMethod("FileOf", Any).Invoke(null, new object[] { Step });
        object Call(string Name, params object[] With) => Days.GetMethods(Any).First(Each => Each.Name == Name && Each.GetParameters().Length == With.Length && Each.GetParameters()[^1].ParameterType.IsInstanceOfType(With[^1])).Invoke(null, With);
        void Clear() => Days.GetMethod("Clear", Any).Invoke(null, null);
        int Known(string Account) => ((double[][])Enumerable.Range(0, 100).Select(i => (double[])Call("Of", Account, $"n{i}", StatDays.Steps)).ToArray()).Count(Each => Each != null && Each.Any(double.IsFinite));
        System.Collections.IDictionary Kept() => (System.Collections.IDictionary)Days.GetField("All", Any).GetValue(null);

        void Start() // as a new start of the app
        {
            Kept().Clear();
            Days.GetField("Count", Any).SetValue(null, 0);
            Days.GetField("LastId", Any).SetValue(null, 0);
            Days.GetField("Loading", Any).SetValue(null, null);
            for (int i = 0; i < 500 && !StatDays.Ready(); i++) Thread.Sleep(10);
        }

        void Add(string Account, IEnumerable<string> Names, double Value)
        {
            Days.GetMethod("Add", Any).Invoke(null, new object[] { Names.Select(Name => (Account, Name, Value)).ToList() });
            for (int i = 0; i < 200 && ((System.Text.StringBuilder)Days.GetField("Unwritten", Any).GetValue(null)).Length > 0; i++) Thread.Sleep(5);
            lock (Days.GetField("FileSync", Any).GetValue(null)) { }
        }

        void Write(long Step, string Id, string Account, IEnumerable<string> Names)
        {
            string[] All = Names.ToArray();
            File.AppendAllText(FileOf(Step), string.Concat(All.Select((Name, i) => $"+{Id}{i} {{\"Of\":\"{Account}\",\"Name\":\"{Name}\"}}\n")) + Step + string.Concat(All.Select((Name, i) => $" {Id}{i}=5")) + " .\n");
        }

        IEnumerable<string> Range(int From, int Count) => Enumerable.Range(From, Count).Select(i => "n" + i);

        Directory.CreateDirectory(Folder);

        // An account whose script changed the names of its figures: the oldest make room, not the new ones for each other
        Write(Now() - 300, "a", "1/", Range(0, 30));
        Write(Now() - 3, "b", "1/", Range(30, 20));
        Start();
        Check($"{Range(30, 20).Count(Name => Call("Of", "1/", Name, 144) != null)} of 20 new names are there after a start", Range(30, 20).All(Name => Call("Of", "1/", Name, 144) != null));
        Check($"{Known("1/")} names of an account", Known("1/") == 30);
        Clear();

        // Names it had before are not thrown out to make room for the first of them
        Write(Now() - 300, "a", "1/", Range(0, 16).Skip(2));
        Write(Now() - 200, "b", "1/", Range(16, 16));
        Start();
        Add("1/", Range(0, 16), 6);
        Check("coming back to other names keeps what those were", Range(2, 14).All(Name => ((double[])Call("Of", "1/", Name, StatDays.Steps)).Count(double.IsFinite) == 2));
        Clear();

        // The same ten minutes again after a start, and ids that begin at 1 again
        Add("1/", new[] { "Gold" }, 1);
        Add("2/", new[] { "Wood" }, 2);
        Start();
        Add("3/", new[] { "Iron" }, 3);
        Add("1/", new[] { "Gold" }, 9);
        Start();
        Check("each number is its own after two starts", new[] { ("1/", "Gold", 1), ("2/", "Wood", 2), ("3/", "Iron", 3) }.All(Each => ((double[])Call("Of", Each.Item1, Each.Item2, 6)).Where(double.IsFinite).SequenceEqual(new double[] { Each.Item3 })));

        // A file of days ago that cannot be deleted
        string Old = Path.Combine(Folder, "2020-01-01.txt");
        Clear();
        File.WriteAllText(Old, "old");
        File.SetAttributes(Old, FileAttributes.ReadOnly); // it is in the log then: see Run
        Add("1/", new[] { "Gold" }, 1);
        Check("is no reason to write nothing down", File.Exists(FileOf(Now())));
        File.WriteAllText(FileOf(Now() - 144), "x");
        Clear();
        Check("nor to keep the others when all are cleared: " + string.Join(", ", Directory.GetFiles(Folder).Select(Path.GetFileName)), Directory.GetFiles(Folder).Length == 1);
        File.SetAttributes(Old, FileAttributes.Normal);
        File.Delete(Old);

        // The app stays open for longer than a week
        Add("1/", new[] { "Gold", "Wood" }, 1);
        foreach (System.Collections.IDictionary Mine in Kept().Values)
        {
            object Points = Mine["Gold"].GetType().GetField("Points", Any).GetValue(Mine["Gold"]);
            ((List<(long, double)>)Points)[0] = (Now() - StatDays.Steps - 1, 1);
        }
        Days.GetField("LastStep", Any)?.SetValue(null, 0L); // ten minutes later
        Add("1/", new[] { "Iron" }, 1);
        (HashSet<string> _, List<string> Names) = ((HashSet<string>, List<string>))Call("Kept", (object)new[] { "1/" });
        Check("a number of more than a week ago is gone: " + string.Join(", ", Names), !Names.Contains("Gold") && Names.Contains("Wood"));
        Clear();

        // How long the change to now took
        ControlledAccount One = Runner.Add("Timed", 7);
        Add("7/", new[] { "Gold" }, 100);
        Send(One, "Gold", 160);
        StatLine Line = NexusServer.StatHistory(One, "Gold", StatSpan.Day);
        double Since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() % Size;
        Check($"{Line.Change} in {Line.Seconds} seconds, {Since} after it was written down", Line.Change == 60 && Math.Abs(Line.Seconds - Since) < 5);
        lock (NexusServer.Accounts) NexusServer.Accounts.Remove(One);
        lock (AccountManager.AccountsList) AccountManager.AccountsList.Clear();
        Clear();

        // The label of a time days ago names the day and the time
        System.Globalization.CultureInfo Was = Thread.CurrentThread.CurrentCulture;
        foreach (string Culture in new[] { "en-US", "de-DE" })
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(Culture);
            string Label = (string)typeof(StatGraph).GetMethod("Since", Any).Invoke(null, new object[] { 2 * 86400.0 });
            Check($"two days ago is called '{Label}'", Label.Contains(':'));
        }

        // A spreadsheet file: read back as Excel does
        Add("1/", new[] { "Gold", "=1+1", "a;b,\"c" }, -1234.5);
        System.Globalization.CultureInfo Odd = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.GetCultureInfo("en-US").Clone();
        Odd.NumberFormat.NumberDecimalSeparator = ","; // changed in Windows' settings, while the list separator is a comma too
        foreach (System.Globalization.CultureInfo Culture in new[] { System.Globalization.CultureInfo.GetCultureInfo("en-US"), System.Globalization.CultureInfo.GetCultureInfo("de-DE"), Odd })
        {
            Thread.CurrentThread.CurrentCulture = Culture;
            string Table = (string)Call("Table", new List<(string, string)> { ("1/", "Me") }, (Func<string, string>)(Each => Each));
            string[] Lines = Table.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            List<int> Cells = Lines.Select(Each => { int Found = 1; bool In = false; string Sep = Culture.TextInfo.ListSeparator; for (int i = 0; i < Each.Length; i++) if (Each[i] == '"') In = !In; else if (!In && Each[i] == Sep[0]) Found++; return Found; }).ToList();
            Check($"{Culture.Name} with '{Culture.NumberFormat.NumberDecimalSeparator}': {string.Join(" | ", Lines)}", Cells.SequenceEqual(new[] { 5, 5 }) && Lines[1].Contains(Culture.NumberFormat.NumberDecimalSeparator == "," ? "1234,5" : "1234.5") && Lines[0].Contains("'=1+1"));
        }
        Thread.CurrentThread.CurrentCulture = Was;
        Clear();
    }

    private static ControlledAccount Add(string Name, long Id)
    {
        Account Made = new Account { Username = Name, UserID = Id };

        lock (AccountManager.AccountsList) AccountManager.AccountsList.Add(Made);

        ControlledAccount Under = new ControlledAccount(Made) { Status = AccountStatus.Online };

        lock (NexusServer.Accounts) NexusServer.Accounts.Add(Under);

        return Under;
    }

    // As it comes in from a client
    private static void Send(ControlledAccount From, string Json)
    {
        TextWriter Out = Console.Out;

        Console.SetOut(TextWriter.Null); // a Debug build writes down every message
        From.HandleMessage(JsonConvert.SerializeObject(new { Name = "Stats", Payload = new { Stats = Json } }));
        Console.SetOut(Out);
    }

    private static void Send(ControlledAccount From, string Name, object Value) => Send(From, JsonConvert.SerializeObject(new Dictionary<string, object> { [Name] = Value }));

    // Half a minute later: what was written down until now moves one place back
    private static void Sample()
    {
        FieldInfo Stats = typeof(ControlledAccount).GetField("Stats", Any);

        lock (typeof(NexusServer).GetField("StatLock", Any).GetValue(null))
            foreach (ControlledAccount Each in NexusServer.Accounts.ToArray())
                if (Stats.GetValue(Each) is System.Collections.IDictionary Mine)
                    foreach (object Stat in Mine.Values)
                    {
                        MemberInfo Kept = Stat.GetType().GetMember("History", Any)[0];

                        if ((Kept is FieldInfo Field ? Field.GetValue(Stat) : ((PropertyInfo)Kept).GetValue(Stat)) is double[] Points)
                        {
                            double Oldest = Points[0];
                            Array.Copy(Points, 1, Points, 0, Points.Length - 1);
                            Points[^1] = Oldest;
                        }
                    }

        typeof(NexusServer).GetField("StatTick", Any).SetValue(null, Environment.TickCount64 / 30000 - 1);
        typeof(NexusServer).GetMethod("SampleStats", Any).Invoke(null, new object[] { NexusServer.Accounts.ToArray() });
    }

    private static IEnumerable<DependencyObject> Under(DependencyObject Of)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(Of); i++)
        {
            DependencyObject Child = VisualTreeHelper.GetChild(Of, i);

            yield return Child;
            foreach (DependencyObject Deeper in Under(Child)) yield return Deeper;
        }
    }

    private static void Page()
    {
        AccountManager.AccountsList = new List<Account>();
        NexusServer.EnsureLoaded();

        ControlledAccount First = Add("SecretName77", 1), Second = Add("OtherPerson88", 2);

        typeof(AccountManager).Assembly.GetType("RBX_Alt_Manager.Classes.HiddenNames").GetMethod("ListChanged", Any).Invoke(null, null);

        ControlPage Shown = new ControlPage();
        TabControl Tabs = (TabControl)Shown.FindName("Tabs");
        ListView List = (ListView)Shown.FindName("StatsView");
        ComboBox Choice = (ComboBox)Shown.FindName("StatChoice");
        TextBlock Now = (TextBlock)Shown.FindName("GraphNow");
        Window Around = new Window { Content = Shown, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false, ShowActivated = false };

        Tabs.SelectedItem = Shown.FindName("StatsTab");
        Around.Show();
        Pump(500);

        MethodInfo RefreshStats = typeof(ControlPage).GetMethod("RefreshStats", Any);
        void Refresh() { RefreshStats.Invoke(Shown, new object[] { false }); Pump(50); }
        double Height() => Under(List).OfType<ListViewItem>().Max(Each => Each.ActualHeight);
        double Head() => Under(List).OfType<GridViewHeaderRowPresenter>().First().ActualHeight;

        void Save(string Name)
        {
            if (Pictures == null) return;

            RenderTargetBitmap Shot = new RenderTargetBitmap(1160, 760, 96, 96, PixelFormats.Pbgra32);
            DrawingVisual Back = new DrawingVisual();
            using (DrawingContext Draw = Back.RenderOpen()) Draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, 1160, 760));
            Shot.Render(Back);
            Shot.Render(Shown);

            PngBitmapEncoder Encoder = new PngBitmapEncoder();
            Encoder.Frames.Add(BitmapFrame.Create(Shot));
            using FileStream To = File.Create(Path.Combine(Pictures, Name + ".png"));
            Encoder.Save(To);
        }

        // A figure that stays the same did not change, also one with more digits than a float has
        Send(First, "Gold", 123456789);
        Sample(); Sample(); Sample();
        Refresh();
        Check("a large figure that stayed the same: " + Now.Text, Now.Text.Contains("+0 in"));
        Save("plain");

        double Row = Height(), Header = Head();

        // Every odd number, one after another, with the mouse on the graph
        typeof(StatGraph).GetField("Pointed", Any).SetValue(Shown.FindName("Graph"), 300.0);

        foreach (string Each in new[] { "5e-324", "-5e-324", "0", "-0.0", "1e-320", "1e37", "1e50", "-1e50", "1e299", "1e300", "1.7976931348623157e308", "-1.7976931348623157e308", "0", "-1.7976931348623157e308", "123456789012345678901234567890", "0.1" })
        {
            Send(First, $"{{\"Gold\":{Each}}}");
            Send(Second, $"{{\"Gold\":{Each}}}");
            Refresh();
            Sample();
            Refresh();
            Check($"after {Each}: {Now.Text}", !Now.Text.Contains("∞ in") && !Now.Text.Contains("NaN"));
        }

        Save("numbers");

        // Text that is taller than a line would cover the other rows
        string Tall = string.Concat(Enumerable.Repeat("a\u2028\u2029\u0085\n", 20)), Marks = "Z" + string.Concat(Enumerable.Repeat("\u0315\u0489\u0e49\u0e49\u0f7c\u0321", 16)), Right = "\u202e\u2067\u0627\u0644\u0639\u0631\u0628\u064a\u0629 abc\u202d";

        string Zalgo = "Z" + string.Concat(Enumerable.Range(0x300, 90).Select(Mark => (char)Mark));

        foreach (string Each in new[] { Tall, Marks, Zalgo, Right, "\ufdfd\ufdfd\ufdfd", "\U0001F468\u200d\U0001F469\u200d\U0001F467\u200d\U0001F466", new string('\u200b', 60), new string('W', 5000), "Gold", "_a__b_", "{Binding}", "\u0f40\u0f90\u0fb5\u0f71\u0f72" })
        {
            NexusServer.ClearStats();
            Send(First, Each, Each);
            Refresh();
            Check($"a row of {Height()} instead of {Row} high after {string.Concat(Each.Take(4).Select(Letter => $"{(int)Letter:x4} "))}", Height() <= Row * 1.6);
            double Ink = Under(List).Where(Each => Each is ListViewItem or GridViewHeaderRowPresenter).Cast<Visual>().Select(VisualTreeHelper.GetDescendantBounds).Where(Bounds => !Bounds.IsEmpty).Max(Bounds => Bounds.Height);
            Check($"text of {Ink} high in a row of {Row}", Ink <= Row * 1.6);
            Check($"a header of {Head()} instead of {Header} high", Head() <= Header * 1.6);
        }

        Save("text");

        // Hidden usernames, wherever a script puts them
        Send(First, "SecretName77 gems", 5);
        Send(First, "Partner", "with OtherPerson88");
        NexusServer.ClearStats();
        Send(First, "SecretName77 gems", 5);
        Send(First, "Partner", "with OtherPerson88");
        Send(First, "OtherPerson88", "x");
        Refresh();
        Check("names are shown while they are not hidden", Under(Shown).OfType<TextBlock>().Any(Each => Each.Text.Contains("SecretName77 gems")));

        Around.Content = null; // the setting is on another page
        Pump(50);
        AccountManager.State.HideUsernames = true;
        Around.Content = Shown;
        Pump(200);
        Choice.IsDropDownOpen = true;
        Pump(200);

        IEnumerable<DependencyObject> Seen = Under(Shown).Concat(Choice.Items.Cast<object>().Select(Each => Choice.ItemContainerGenerator.ContainerFromItem(Each)).Where(Each => Each != null).SelectMany(Under));
        string Leaks = string.Join(" | ", Seen.OfType<FrameworkElement>().SelectMany(Each => new[] { (Each as TextBlock)?.Text, Each.ToolTip as string }).Where(Each => Each != null && (Each.Contains("SecretName77") || Each.Contains("OtherPerson88"))).Distinct());

        Check("hidden usernames that are shown: " + Leaks, Leaks.Length == 0);
        Choice.IsDropDownOpen = false;
        Pump(50);
        Save("hidden");
        AccountManager.State.HideUsernames = false;

        // Many accounts, each with names of its own
        List<ControlledAccount> Crowd = Enumerable.Range(0, 300).Select(i => Add($"crowd{i}", 1000 + i)).ToList();

        for (int Each = 0; Each < Crowd.Count; Each++) Send(Crowd[Each], JsonConvert.SerializeObject(Enumerable.Range(0, 30).ToDictionary(i => $"c{Each} {i}", i => i)));

        RefreshStats.Invoke(Shown, new object[] { false });
        Pump(100);
        Send(First, "Gold", 1);

        long Before = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch Time = Stopwatch.StartNew();
        RefreshStats.Invoke(Shown, new object[] { false });
        long Took = Time.ElapsedMilliseconds, Bytes = GC.GetAllocatedBytesForCurrentThread() - Before;

        Console.WriteLine($"  300 accounts with 30 names each: {Took} ms, {Bytes / 1024} KB for one look");
        Check($"one look at many figures takes {Bytes / 1024} KB", Bytes < 8 * 1024 * 1024);

        Time.Restart();
        Choice.IsDropDownOpen = true;
        Pump(1);
        Console.WriteLine($"  opening the list of {Choice.Items.Count} numbers: {Time.ElapsedMilliseconds} ms");
        int Made = Choice.Items.Cast<object>().Count(Each => Choice.ItemContainerGenerator.ContainerFromItem(Each) != null);
        Check($"the list of numbers made {Made} rows at once", Made is > 0 and < 200); // all of them take 15 seconds
        Choice.IsDropDownOpen = false;
        Save("crowd");

        // Scripts that send as fast as they can, with other names each time, while the page looks, writes down and clears
        bool Stop = false;
        string Thrown = null;
        TextWriter Out = Console.Out;

        Console.SetOut(TextWriter.Null);

        Task[] Busy = Crowd.Take(8).Select((Each, Index) => Task.Factory.StartNew(() =>
        {
            Random Dice = new Random(Index);

            try
            {
                while (!Volatile.Read(ref Stop))
                    Each.HandleMessage(JsonConvert.SerializeObject(new { Name = "Stats", Payload = new { Stats = JsonConvert.SerializeObject(Enumerable.Range(0, 40).ToDictionary(i => $"r{Dice.Next(200)} {i}", i => Dice.Next(3) switch { 0 => (object)null, 1 => i * 5e-324, _ => "text" })) } }));
            }
            catch (Exception x) { Thrown = x.ToString(); }
        }, TaskCreationOptions.LongRunning)).ToArray();

        long Slowest = 0;
        bool Remade = false;
        GridViewColumn Kept = ((GridView)List.View).Columns[1];

        for (int i = 0; i < 60; i++)
        {
            Time.Restart();
            RefreshStats.Invoke(Shown, new object[] { false });
            Pump(1);
            Slowest = Math.Max(Slowest, Time.ElapsedMilliseconds);
            Sample();
            if (i == 30) { Remade = !ReferenceEquals(Kept, ((GridView)List.View).Columns[1]); NexusServer.ClearStats(); }
        }

        Volatile.Write(ref Stop, true);
        Task.WaitAll(Busy);
        Console.SetOut(Out);
        Console.WriteLine($"  the slowest look during a flood: {Slowest} ms");
        Check($"the slowest look during a flood took {Slowest} ms", Slowest < 5000);
        Check("the columns were made again, which takes long", !Remade);
        Check("a flood threw " + Thrown, Thrown == null);
        Check("an account shows more than 30", Crowd.All(Each => { lock (NexusServer.Accounts) return ((System.Collections.ICollection)typeof(ControlledAccount).GetField("Stats", Any).GetValue(Each))?.Count is null or <= 30; }));

        // An account that was removed leaves the tab, also when no figure changes any more
        NexusServer.ClearStats();
        Send(First, "Gold", 1);
        Send(Second, "Gold", 1);
        Refresh();
        lock (NexusServer.Accounts) NexusServer.Accounts.Remove(Second);
        typeof(ControlPage).GetMethod("QueueRefresh", Any).Invoke(Shown, null); // what the server's news of it does
        Pump(100);
        Refresh();
        Check($"{List.Items.Count} rows after an account was removed", List.Items.Count == 1);

        Around.Close();
    }
}
