using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Layout;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using RBX_Alt_Manager.UI.Theming;
using RBX_Alt_Manager.UI.Widgets;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks for animated GIFs in themes and widgets. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;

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

        return Run(Args.Skip(1).ToArray());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] Args)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMGifTest-" + Guid.NewGuid().ToString("N"));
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
            if (Args.Length > 1 && Args[0] == "compare") Compare(Args[1]);
            else
            {
                AccountManager.LoadSettings();
                typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

                Check("the setting starts as \"while in use\"", AccountManager.General.Get(GifPlayer.SettingKey) == GifPlayer.InUse);

                Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly; // as the app does
                AppTheme.Apply(Ours);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

                if (Args.Length > 0 && Args[0] == "measure") Measure(Ours);
                else
                {
                    Reading();
                    Damage();
                    Playing();
                    Window Shell = Themes(Ours);
                    Widgets(Shell);
                    Settings(Args.Length > 1 && Args[0] == "picture" ? Args[1] : null);
                    string Errors = string.Join("\n", File.ReadAllLines("log.txt").Where(Line => Line.StartsWith("ERROR")));
                    Check("nothing was logged as an error: " + Errors, Errors.Length == 0);
                }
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

    #region Making GIFs

    private sealed class Part
    {
        public int Left, Top, Wide, High, Delay = 5, Disposal, Transparent = -1;
        public bool Interlaced;
        public Color[] Own;
        public byte[] Dots;
    }

    private static readonly Color[] Shared = Enumerable.Range(0, 256).Select(Index => Color.FromRgb((byte)(Index * 7), (byte)(255 - Index), (byte)(Index * 31))).ToArray();

    private static byte[] Make(int Wide, int High, params Part[] Parts)
    {
        MemoryStream Out = new MemoryStream();
        void Short(int Value) { Out.WriteByte((byte)Value); Out.WriteByte((byte)(Value >> 8)); }
        void Table(Color[] All) { foreach (Color Each in All) { Out.WriteByte(Each.R); Out.WriteByte(Each.G); Out.WriteByte(Each.B); } }

        Out.Write(System.Text.Encoding.ASCII.GetBytes("GIF89a"));
        Short(Wide); Short(High); Out.WriteByte(0xF7); Out.WriteByte(0); Out.WriteByte(0);
        Table(Shared);
        Out.Write(new byte[] { 0x21, 0xFF, 11 }); Out.Write(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0")); Out.Write(new byte[] { 3, 1, 0, 0, 0 });

        foreach (Part Each in Parts)
        {
            Out.Write(new byte[] { 0x21, 0xF9, 4, (byte)(Each.Disposal << 2 | (Each.Transparent >= 0 ? 1 : 0)) }); Short(Each.Delay); Out.WriteByte((byte)Math.Max(0, Each.Transparent)); Out.WriteByte(0);
            Out.WriteByte(0x2C); Short(Each.Left); Short(Each.Top); Short(Each.Wide); Short(Each.High);
            Out.WriteByte((byte)((Each.Own != null ? 0x87 : 0) | (Each.Interlaced ? 0x40 : 0)));
            if (Each.Own != null) Table(Each.Own);

            IEnumerable<int> Rows = Enumerable.Range(0, Each.High);
            if (Each.Interlaced) Rows = Rows.Where(Y => Y % 8 == 0).Concat(Rows.Where(Y => Y % 8 == 4)).Concat(Rows.Where(Y => Y % 4 == 2)).Concat(Rows.Where(Y => Y % 2 == 1)).ToList();

            Pack(Out, Rows.SelectMany(Y => Each.Dots.Skip(Y * Each.Wide).Take(Each.Wide)).ToArray());
        }

        Out.WriteByte(0x3B);
        return Out.ToArray();
    }

    private static void Pack(Stream Out, byte[] Dots)
    {
        List<byte> Bytes = new List<byte>();
        int Held = 0, HeldBits = 0, Bits = 9;
        void Code(int Value) { Held |= Value << HeldBits; HeldBits += Bits; while (HeldBits >= 8) { Bytes.Add((byte)Held); Held >>= 8; HeldBits -= 8; } }

        Dictionary<(int, byte), int> Known = new Dictionary<(int, byte), int>();
        int Free = 258, Now = Dots[0];
        Code(256);

        for (int At = 1; At < Dots.Length; At++)
        {
            if (Known.TryGetValue((Now, Dots[At]), out int Longer)) { Now = Longer; continue; }

            Code(Now);

            if (Free < 4096)
            {
                if (Free == 1 << Bits && Bits < 12) Bits++;
                Known[(Now, Dots[At])] = Free++;
            }
            else { Code(256); Known.Clear(); Free = 258; Bits = 9; }

            Now = Dots[At];
        }

        Code(Now);
        if (Free == 1 << Bits && Bits < 12) Bits++;
        Code(257);
        if (HeldBits > 0) Bytes.Add((byte)Held);

        Out.WriteByte(8);
        for (int At = 0; At < Bytes.Count; At += 255) { byte[] Some = Bytes.Skip(At).Take(255).ToArray(); Out.WriteByte((byte)Some.Length); Out.Write(Some); }
        Out.WriteByte(0);
    }

    private static Part Noise(Random Any, int Left, int Top, int Wide, int High, int Colours = 256)
    {
        byte[] Dots = new byte[Wide * High];
        for (int At = 0; At < Dots.Length; At++) Dots[At] = At > 0 && Any.Next(3) > 0 ? Dots[At - 1] : (byte)Any.Next(Colours);
        return new Part { Left = Left, Top = Top, Wide = Wide, High = High, Dots = Dots };
    }

    private static Part Plain(int Wide, int High, byte Colour, int Delay = 5) => new Part { Wide = Wide, High = High, Delay = Delay, Dots = Enumerable.Repeat(Colour, Wide * High).ToArray() };

    private static int Argb(Color Of) => Of.A << 24 | Of.R << 16 | Of.G << 8 | Of.B;

    // The pictures a GIF should show, worked out the plain way.
    private static List<int[]> Expected(int Wide, int High, Part[] Parts)
    {
        List<int[]> All = new List<int[]>();
        int[] Now = new int[Wide * High];

        foreach (Part Each in Parts)
        {
            int[] Before = (int[])Now.Clone();

            for (int Y = 0; Y < Each.High; Y++)
                for (int X = 0; X < Each.Wide; X++)
                    if (Each.Left + X < Wide && Each.Top + Y < High && Each.Dots[Y * Each.Wide + X] != Each.Transparent)
                        Now[(Each.Top + Y) * Wide + Each.Left + X] = Argb((Each.Own ?? Shared)[Each.Dots[Y * Each.Wide + X]]);

            All.Add((int[])Now.Clone());

            if (Each.Disposal == 3) Now = Before;
            else if (Each.Disposal == 2)
                for (int Y = Each.Top; Y < Math.Min(High, Each.Top + Each.High); Y++)
                    for (int X = Each.Left; X < Math.Min(Wide, Each.Left + Each.Wide); X++) Now[Y * Wide + X] = 0;
        }

        return All;
    }

    #endregion

    private static void Reading()
    {
        Random Any = new Random(5);

        // One big noisy frame against Windows' own reader.
        byte[] Big = Make(613, 407, Noise(Any, 0, 0, 613, 407));
        BitmapSource Theirs = new FormatConvertedBitmap(new GifBitmapDecoder(new MemoryStream(Big), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Bgra32, null, 0);
        int[] Wanted = new int[613 * 407];
        Theirs.CopyPixels(Wanted, 613 * 4, 0);
        GifReader One = new GifReader(new MemoryStream(Big));
        One.Next();
        Check("a frame is the same as Windows reads it", One.Pixels.SequenceEqual(Wanted));
        Check("a single frame has nothing after it", !One.HasMore());

        for (int Round = 0; Round < 60; Round++)
        {
            int Wide = Any.Next(1, 70), High = Any.Next(1, 70);
            Part[] Parts = Enumerable.Range(0, Any.Next(2, 7)).Select(Index =>
            {
                Part Made = Noise(Any, Any.Next(Wide), Any.Next(High), Any.Next(1, 80), Any.Next(1, 80), Any.Next(2, 257));
                Made.Disposal = Any.Next(4);
                Made.Transparent = Any.Next(2) == 0 ? Any.Next(4) : -1;
                Made.Interlaced = Any.Next(2) == 0;
                if (Any.Next(3) == 0) Made.Own = Shared.Reverse().ToArray();
                return Made;
            }).ToArray();

            List<int[]> Right = Expected(Wide, High, Parts);
            GifReader Mine = new GifReader(new MemoryStream(Make(Wide, High, Parts)));
            bool Same = true, More = true;

            for (int Loop = 0; Loop < 2; Loop++)
                for (int Index = 0; Index < Parts.Length; Index++)
                {
                    Mine.Next();
                    Same &= Mine.Pixels.SequenceEqual(Right[Index]);
                    More &= Mine.HasMore() == Index < Parts.Length - 1;
                }

            Check($"animation {Round} shows the right frames, twice around", Same);
            Check($"animation {Round} knows when more follows", More);
        }

        // Too large for the limit: every so many pixels.
        Part[] Large = { Noise(Any, 0, 0, 200, 101), Noise(Any, 33, 17, 90, 60) };
        Large[1].Transparent = 3;
        List<int[]> Full = Expected(200, 101, Large);
        GifReader Smaller = new GifReader(new MemoryStream(Make(200, 101, Large)), MostPixels: 67 * 34);
        bool Thinned = Smaller.Width == 67 && Smaller.Height == 34;
        foreach (int[] Whole in Full)
        {
            Smaller.Next();
            for (int Y = 0; Y < 34; Y++) for (int X = 0; X < 67; X++) Thinned &= Smaller.Pixels[Y * 67 + X] == Whole[Y * 3 * 200 + X * 3];
        }
        Check("a large GIF is thinned out evenly", Thinned);

        // Strength and the colour behind.
        Part See = Plain(4, 1, 1);
        See.Dots[3] = 9; See.Transparent = 9;
        GifReader Faded = new GifReader(new MemoryStream(Make(4, 1, See)), Color.FromRgb(200, 100, 0), 0.25);
        Faded.Next();
        Color Dot = Shared[1];
        int Mixed = 255 << 24 | (int)Math.Round(Dot.R * .25 + 150) << 16 | (int)Math.Round(Dot.G * .25 + 75) << 8 | (int)Math.Round(Dot.B * .25);
        Check("strength mixes with the colour behind", Faded.Pixels[0] == Mixed && Faded.Pixels[3] == Argb(Color.FromRgb(200, 100, 0)));
        GifReader Ghost = new GifReader(new MemoryStream(Make(4, 1, See)), null, 0.5);
        Ghost.Next();
        Check("strength with no colour behind is see-through", (Ghost.Pixels[0] >> 24 & 255) == 128 && Ghost.Pixels[3] == 0);

        GifReader Times = new GifReader(new MemoryStream(Make(2, 2, Plain(2, 2, 1, 0), Plain(2, 2, 2, 1), Plain(2, 2, 3, 2), Plain(2, 2, 4, 150))));
        Check("frame times", Times.Next() == 100 && Times.Next() == 100 && Times.Next() == 20 && Times.Next() == 1500);
    }

    private static void Damage()
    {
        Random Any = new Random(9);
        byte[] Good = Make(60, 50, Noise(Any, 0, 0, 60, 50), Noise(Any, 5, 5, 40, 40), Noise(Any, 0, 0, 60, 50));
        int Odd = 0, Readable = 0;
        Stopwatch Time = Stopwatch.StartNew();

        for (int Round = 0; Round < 3000; Round++)
        {
            byte[] Bad = (byte[])Good.Clone();
            for (int Hit = Any.Next(1, 8); Hit > 0; Hit--) Bad[Any.Next(Round % 3 == 0 ? 860 : Bad.Length)] = (byte)Any.Next(256);
            if (Round % 2 == 0) Array.Resize(ref Bad, Any.Next(Bad.Length));

            try
            {
                GifReader Mine = new GifReader(new MemoryStream(Bad), null, 1, 100000);
                for (int Frame = 0; Frame < 5; Frame++) { Mine.Next(); Mine.HasMore(); }
                Readable++;
            }
            catch (InvalidDataException) { }
            catch (EndOfStreamException) { }
            catch (Exception x) { if (Odd++ < 3) Console.WriteLine(x); }
        }

        Check($"damaged files are turned down or played as far as they go ({Odd} other errors)", Odd == 0 && Readable > 500);
        Check($"damaged files do not take long ({Time.ElapsedMilliseconds} ms)", Time.ElapsedMilliseconds < 30000);

        foreach (byte[] Cut in new[] { new byte[0], Good.Take(6).ToArray(), Good.Take(9).ToArray(), Good.Take(100).ToArray(), Good.Take(781).ToArray() })
        {
            File.WriteAllBytes("cut.gif", Cut);
            GifPlayer Got = null;
            Exception Thrown = null;
            try { Got = GifPlayer.Open("cut.gif"); } catch (Exception x) { Thrown = x; }
            Check($"a file cut off at {Cut.Length} bytes is not played ({Thrown?.GetType().Name})", Got == null && (Thrown == null || Thrown is IOException));
        }
    }

    private static void Mode(string Wanted)
    {
        AccountManager.General.Set(GifPlayer.SettingKey, Wanted);
        GifPlayer.LoadSetting();
    }

    private static int First(BitmapSource Of)
    {
        int[] One = new int[1];
        Of.CopyPixels(new Int32Rect(0, 0, 1, 1), One, 4, 0);
        return One[0];
    }

    private static int Changes(int Ms, Func<int> Look)
    {
        int Count = 0, Last = Look();
        Pump(Ms, () => { int Now = Look(); if (Now != Last) { Count++; Last = Now; } return false; });
        return Count;
    }

    private static Part[] Flash(int Wide, int High, int Delay = 5) => Enumerable.Range(1, 4).Select(Index => Plain(Wide, High, (byte)(Index * 40), Delay)).ToArray();

    private static void Playing()
    {
        File.WriteAllBytes("move.gif", Make(40, 30, Flash(40, 30)));
        File.WriteAllBytes("still.gif", Make(40, 30, Plain(40, 30, 3)));
        File.WriteAllBytes("really.png", File.ReadAllBytes("move.gif"));
        PngBitmapEncoder Png = new PngBitmapEncoder();
        Png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[64], 16)));
        using (FileStream Out = File.Create("fake.gif")) Png.Save(Out);

        Check("a GIF with one frame is left to the still picture code", GifPlayer.Open("still.gif") == null);
        Check("a PNG called .gif is left to the still picture code", GifPlayer.Open("fake.gif") == null);
        File.Delete("still.gif");

        using (GifPlayer Named = GifPlayer.Open("really.png")) Check("a GIF called .png is played", Named != null);

        // The app applies the saved theme before its message loop runs, when nothing brings awaited work back to the interface thread.
        Window Early = new Window { Left = -6000, Top = 0, Width = 200, Height = 200, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false };
        SynchronizationContext Usual = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        Mode(GifPlayer.InUse);
        GifPlayer Saved = GifPlayer.Open("move.gif");
        Early.Show();
        Pump(100);
        Mode(GifPlayer.Always);
        Check("one opened before the app is running plays too", Changes(600, () => First(Saved.Picture)) > 2);
        Saved.Dispose();
        SynchronizationContext.SetSynchronizationContext(Usual);

        File.WriteAllBytes("slow.gif", Make(40, 30, Flash(40, 30, 3000)));
        GifPlayer Slow = GifPlayer.Open("slow.gif");
        Pump(300);
        Slow.Dispose();
        Pump(200);
        Check("closing one does not wait for its frame to be over", Gone("slow.gif"));
        Early.Close();

        Mode(GifPlayer.InUse);
        GifPlayer Mine = GifPlayer.Open("move.gif");
        Check("it shows its first frame at once", First(Mine.Picture) == Argb(Shared[40]) && Mine.Picture.PixelWidth == 40);
        Check("it stands still while the app is not in use", Changes(400, () => First(Mine.Picture)) == 0);

        Window Seen = new Window { Left = -6000, Top = 0, Width = 200, Height = 200, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false };
        Mode(GifPlayer.Always);
        Check("\"always\" stands still without a window", Changes(300, () => First(Mine.Picture)) == 0);
        Seen.Show();
        Pump(1200);
        int Moves = Changes(1000, () => First(Mine.Picture));
        Check($"it plays at about its own speed ({Moves} changes in a second, 20 expected)", Moves >= 13 && Moves <= 21);
        Mode(GifPlayer.Never);
        Pump(150);
        Check("\"never\" stops it", Changes(400, () => First(Mine.Picture)) == 0);
        Mode(GifPlayer.Always);
        Check("and \"always\" starts it again", Changes(400, () => First(Mine.Picture)) > 2);

        FieldInfo Active = typeof(GifPlayer).GetField("AppActive", Any);
        Mode(GifPlayer.InUse);
        Active.SetValue(null, true);
        ((Action)typeof(GifPlayer).GetField("Woken", Any).GetValue(null))();
        Check("it plays while the app is in use", Changes(400, () => First(Mine.Picture)) > 2);
        Active.SetValue(null, false);
        Mode(GifPlayer.Always);

        Mine.Dispose();
        Pump(300);
        Check("it stops when no longer wanted", Changes(300, () => First(Mine.Picture)) == 0);
        Check("and lets go of the file", Gone("move.gif"));

        File.WriteAllBytes("soft.gif", Make(900, 500, Flash(900, 500)));
        using (GifPlayer Soft = GifPlayer.Open("soft.gif", Colors.Black, 1, 12))
        {
            Check("a blurred one is smaller but takes up the same room", Soft.Picture.PixelWidth <= 320 && Math.Abs(Soft.Picture.Width - 900) < 1 && Math.Abs(Soft.Picture.Height - 500) < 6);
            Check("blur keeps an even colour, edges included", First(Soft.Picture) == Argb(Shared[40]));
            Check("a blurred one plays", Changes(600, () => First(Soft.Picture)) > 2);
        }

        // The quick blur against the same thing worked out plainly.
        File.WriteAllBytes("dots.gif", Make(90, 47, Noise(new Random(4), 0, 0, 90, 47), Noise(new Random(5), 0, 0, 90, 47)));
        Mode(GifPlayer.Never);
        using (GifPlayer Dots = GifPlayer.Open("dots.gif", null, 0.7, 40 * 1280 / 90d / 4))
        {
            GifReader Sharp = new GifReader(File.OpenRead("dots.gif"), null, 0.7);
            Sharp.Next();
            int[] Now = (int[])Sharp.Pixels.Clone(), Got = new int[90 * 47];
            Dots.Picture.CopyPixels(Got, 360, 0);
            for (int Pass = 0; Pass < 6; Pass++) Now = Plainly(Now, 90, 47, 3, Pass % 2 == 0);
            Check("a blur is worked out right", Now.SequenceEqual(Got));
            Sharp.Dispose();
        }
        Mode(GifPlayer.Always);

        Seen.Close();
        Pump(200);
    }

    private static int[] Plainly(int[] From, int Wide, int High, int Reach, bool Across)
    {
        int[] To = new int[From.Length];

        for (int Y = 0; Y < High; Y++)
            for (int X = 0; X < Wide; X++)
                for (int Shift = 0; Shift < 32; Shift += 8)
                {
                    int Sum = 0;
                    for (int Off = -Reach; Off <= Reach; Off++) Sum += From[(Across ? Y : Math.Clamp(Y + Off, 0, High - 1)) * Wide + (Across ? Math.Clamp(X + Off, 0, Wide - 1) : X)] >> Shift & 255;
                    To[Y * Wide + X] |= (Sum + Reach) / (Reach * 2 + 1) << Shift;
                }

        return To;
    }

    private static bool Gone(string Name)
    {
        try { using (new FileStream(Name, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } File.Delete(Name); return true; }
        catch (IOException) { return false; }
    }

    private static MainWindow Open(Application Ours)
    {
        MainWindow Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 760, ShowInTaskbar = false, ShowActivated = false };
        typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true);
        Ours.MainWindow = Shell;
        Shell.Show();
        Pump(500);
        return Shell;
    }

    private static int Corner(Window Of)
    {
        FrameworkElement Root = (FrameworkElement)Of.Content;
        RenderTargetBitmap Shot = new RenderTargetBitmap(3, 3, 96, 96, PixelFormats.Pbgra32);
        Shot.Render(Root);
        return First(Shot);
    }

    private static Window Themes(Application Ours)
    {
        Mode(GifPlayer.Always);
        AccountManager.ListedAccounts = new List<Account>();

        MainWindow Shell = Open(Ours);

        File.WriteAllBytes("back.gif", Make(300, 200, Flash(300, 200)));
        string Stored = ThemeStore.ImportImage(Path.GetFullPath("back.gif"));
        string Full = ThemeStore.ResolveImage(Stored);

        foreach (string Fit in ThemeFill.Stretches)
        {
            ThemeDefinition Theme = new ThemeDefinition { Name = "Moving " + Fit };
            Theme.For(ThemeComponent.Window).Background = new ThemeFill { Kind = ThemeFill.Picture, Image = Stored, Stretch = Fit, ImageOpacity = 1 };
            Theme.For(ThemeComponent.Card).Background = new ThemeFill { Kind = ThemeFill.Picture, Image = Stored, Stretch = Fit, ImageOpacity = 1 };
            ThemeEngine.Apply(Theme);

            ImageBrush Brush = Ours.TryFindResource("Ram.Window.Background") as ImageBrush;
            Check($"{Fit}: the window's background is the GIF", Brush?.ImageSource is WriteableBitmap && !Brush.IsFrozen);
            Check($"{Fit}: the bitmap is changing", Changes(400, () => First((BitmapSource)Brush.ImageSource)) > 2);
            if (Fit != "Centre" && Fit != "Fit") Check($"{Fit}: the window on screen is changing", Changes(500, () => Corner(Shell)) > 2);
            Check($"{Fit}: the same GIF is only played once", ((IDictionary)typeof(ThemeEngine).GetField("Playing", Any).GetValue(null)).Count == 1);
        }

        ThemeDefinition Shown = ThemeStore.Current;
        Check("a theme preview is a still picture", ThemeEngine.PreviewFill(Shown.Find(ThemeComponent.Window).Background) is ImageBrush Small && Small.IsFrozen);

        List<WeakReference> Used = Dropped();
        for (int Try = 0; Try < 5; Try++) { Pump(100); GC.Collect(); GC.WaitForPendingFinalizers(); }
        Check($"what used the background is not kept in memory ({Used.Count(Each => Each.IsAlive)} of {Used.Count} left)", Used.Count(Each => Each.IsAlive) < 5);

        ThemeEngine.Apply(ThemeStore.Find(ThemeStore.DefaultName));
        Pump(300);
        Check("another theme stops the GIF and lets go of the file", ((IDictionary)typeof(ThemeEngine).GetField("Playing", Any).GetValue(null)).Count == 0 && Gone(Full));

        ThemeDefinition Lost = new ThemeDefinition { Name = "Lost" };
        Lost.For(ThemeComponent.Window).Background = new ThemeFill { Kind = ThemeFill.Picture, Image = Stored, Color = "#102030" };
        ThemeEngine.Apply(Lost);
        Check("a GIF that is gone leaves the colour behind it", (Ours.TryFindResource("Ram.Window.Background") as SolidColorBrush)?.Color == Color.FromRgb(16, 32, 48));
        ThemeEngine.Apply(ThemeStore.Find(ThemeStore.DefaultName));

        return Shell;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> Dropped()
    {
        List<WeakReference> Used = new List<WeakReference>();
        StackPanel Pile = new StackPanel();
        Window Holder = new Window { Left = -6000, Top = 0, Width = 200, Height = 200, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false, Content = Pile };

        for (int Index = 0; Index < 200; Index++)
        {
            Border Each = new Border { Height = 3 };
            Each.SetResourceReference(Border.BackgroundProperty, "Ram.Card.Background");
            Pile.Children.Add(Each);
            Used.Add(new WeakReference(Each));
        }

        Holder.Show();
        Pump(200);
        Pile.Children.Clear();
        Pump(100);
        Holder.Close();

        return Used;
    }

    private static void Widgets(Window Shell)
    {
        File.WriteAllBytes("tile.gif", Make(100, 80, Flash(100, 80)));
        string Stored = ThemeStore.ImportImage(Path.GetFullPath("tile.gif")), Full = ThemeStore.ResolveImage(Stored);

        WidgetConfig Config = new WidgetConfig { Type = "Picture" };
        Config.Set("Image", Stored);

        WidgetTile Tile = new WidgetTile(Config, false);
        Window Holder = new Window { Left = -6000, Top = 0, Width = 300, Height = 300, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false, Content = Tile };
        Image Showing() => (Image)((Border)typeof(WidgetTile).GetField("Body", Any).GetValue(Tile)).Child;

        Holder.Show();
        Check("the widget plays", Pump(1500, () => Showing()?.Source is WriteableBitmap) && Changes(1500, () => First((BitmapSource)Showing().Source)) > 2);

        Image Old = Showing();
        Tile.Rebuild();
        Pump(300);
        Check("changing its settings starts it afresh", !ReferenceEquals(Old, Showing()) && !(Old.Source is WriteableBitmap) && Showing().Source is WriteableBitmap);

        Holder.Content = null;
        Pump(300);
        Check("off the screen it stops, showing its first frame", Showing().Source is BitmapImage && First((BitmapSource)Showing().Source) != 0);
        Holder.Content = Tile;
        Check("back on the screen it plays again", Pump(1000, () => Showing().Source is WriteableBitmap) && Changes(600, () => First((BitmapSource)Showing().Source)) > 2);
        Holder.Close();
        Holder.Content = null;
        Pump(300);
        Check("and it lets go of the file", Gone(Full));
    }

    // Only the Appearance tab: the page itself starts looking things up on this PC as soon as it is made.
    private static void Settings(string Picture)
    {
        SettingsPage Page = (SettingsPage)RuntimeHelpers.GetUninitializedObject(typeof(SettingsPage));
        typeof(UserControl).GetConstructor(Type.EmptyTypes).Invoke(Page, null);

        StackPanel Body = new StackPanel { Width = 700, Margin = new Thickness(16) };
        typeof(SettingsPage).GetMethod("BuildAppearance", Any).Invoke(Page, new object[] { Body });

        File.WriteAllBytes("shown.gif", Make(320, 200, Noise(new Random(2), 0, 0, 320, 200, 9), Noise(new Random(3), 0, 0, 320, 200, 9)));
        ThemeDefinition Theme = new ThemeDefinition { Name = "Shown" };
        Theme.For(ThemeComponent.Window).Background = new ThemeFill { Kind = ThemeFill.Picture, Image = ThemeStore.ImportImage(Path.GetFullPath("shown.gif")), Color = "#101020", ImageOpacity = 0.35, Blur = 6 };
        ThemeEngine.Apply(Theme);

        Border Back = new Border { Child = Body };
        Back.SetResourceReference(Border.BackgroundProperty, "Ram.Window.Background");
        Window Holder = new Window { Left = -6000, Top = 0, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false, ShowActivated = false, Content = Back };
        Holder.Show();
        Pump(400);

        ComboBox Gifs = Below(Body).OfType<ComboBox>().Single(Each => System.Windows.Automation.AutomationProperties.GetName(Each) == "Play GIFs");
        Check("the setting is shown as it is", Gifs.SelectedIndex == 1);
        Gifs.SelectedIndex = 2;
        Check("choosing another one is saved and followed", AccountManager.General.Get(GifPlayer.SettingKey) == GifPlayer.Never && (string)typeof(GifPlayer).GetField("Mode", Any).GetValue(null) == GifPlayer.Never
            && File.ReadAllText("RAMSettings.ini").Contains("PlayGifs=Never"));

        if (Picture != null)
        {
            RenderTargetBitmap Shot = new RenderTargetBitmap((int)Back.ActualWidth, (int)Back.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            Shot.Render(Back);
            PngBitmapEncoder Png = new PngBitmapEncoder();
            Png.Frames.Add(BitmapFrame.Create(Shot));
            using FileStream Out = File.Create(Picture);
            Png.Save(Out);
        }

        Holder.Close();
        ThemeEngine.Apply(ThemeStore.Find(ThemeStore.DefaultName));
        Pump(200);
    }

    private static IEnumerable<DependencyObject> Below(DependencyObject Of)
    {
        for (int Index = 0; Index < VisualTreeHelper.GetChildrenCount(Of); Index++)
        {
            DependencyObject Child = VisualTreeHelper.GetChild(Of, Index);
            yield return Child;
            foreach (DependencyObject Each in Below(Child)) yield return Each;
        }
    }

    private static void Measure(Application Ours)
    {
        Mode(GifPlayer.Never);
        AccountManager.ListedAccounts = new List<Account>();

        MainWindow Shell = Open(Ours);
        Random Any = new Random(1);
        Process Me = Process.GetCurrentProcess();

        void Run(string What)
        {
            Pump(1200);
            GC.Collect();
            Me.Refresh();
            TimeSpan Before = Me.TotalProcessorTime;
            Stopwatch Time = Stopwatch.StartNew();
            DispatcherTimer End = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            DispatcherFrame Frame = new DispatcherFrame();
            End.Tick += (s, e) => { End.Stop(); Frame.Continue = false; };
            End.Start();
            Dispatcher.PushFrame(Frame);
            Me.Refresh();
            Console.WriteLine($"{What,-44} {(Me.TotalProcessorTime - Before).TotalMilliseconds / Time.ElapsedMilliseconds * 100,6:F1}% of one core, {Me.PrivateMemorySize64 / 1048576d,6:F1} MB private");
        }

        Run("no GIF");

        foreach ((int Wide, int High, double Blur) in new[] { (480, 270, 0d), (1280, 720, 0d), (1280, 720, 5d), (1280, 720, 20d) })
        {
            File.WriteAllBytes("m.gif", Make(Wide, High, Enumerable.Range(0, 6).Select(Index => { Part Made = Noise(Any, 0, 0, Wide, High, 64); Made.Delay = 7; return Made; }).ToArray()));

            ThemeDefinition Theme = new ThemeDefinition { Name = "Measured" };
            Theme.For(ThemeComponent.Window).Background = new ThemeFill { Kind = ThemeFill.Picture, Image = ThemeStore.ImportImage(Path.GetFullPath("m.gif")), Blur = Blur, ImageOpacity = 1 };
            Mode(GifPlayer.Always);
            ThemeEngine.Apply(Theme);
            Run($"{Wide}x{High}, 14 frames a second, blur {Blur}");
            Mode(GifPlayer.InUse);
            if (Wide == 1280 && Blur == 0) Run("   the same, app not in use");
        }
    }

    private static void Compare(string Folder)
    {
        foreach (string Gif in Directory.GetFiles(Folder, "*.gif"))
        {
            byte[] Right = File.ReadAllBytes(Path.ChangeExtension(Gif, ".raw"));
            GifReader Mine = new GifReader(File.OpenRead(Gif));
            int Size = Mine.Width * Mine.Height, Frames = Right.Length / 4 / Size, Wrong = 0;

            for (int Frame = 0; Frame < Frames; Frame++)
            {
                Mine.Next();

                for (int At = 0; At < Size; At++)
                {
                    int From = (Frame * Size + At) * 4, Theirs = Right[From + 3] == 0 ? 0 : Right[From + 3] << 24 | Right[From] << 16 | Right[From + 1] << 8 | Right[From + 2];
                    if (Mine.Pixels[At] != Theirs) Wrong++;
                }
            }

            Check($"{Path.GetFileName(Gif)}: {Wrong} pixels differ in {Frames} frames", Wrong == 0 && Frames > 0 && !Mine.HasMore());
        }
    }
}
