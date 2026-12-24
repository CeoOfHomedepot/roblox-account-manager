using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

/// <summary>Checks of the update log window. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private const string Fresh = "### PC Check\n- **+** **One-click fixes** - finds Windows settings that slow Roblox down, and fixes or undoes each one\n- **+** **Account estimate** - shows how many accounts your PC can run, and warns before a launch that is too much\n\n"
        + "### Account Control\n- **+** **Hide the account list** - gives the rest of the page more room\n- **~** **Fewer tabs** - six instead of nine, with everything that runs a script under Scripts\n- **-** **Old script box** - use the Scripts tab instead\n\n### Other\n- A title without a sign\n";

    private const string Old = "- Account health: accounts with a problem move to the top\n- **Bold** and a [link](https://example.com)\n";

    private static TextWriter Out;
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

        Out = Console.Out;
        Console.SetOut(TextWriter.Null);

        return Run(Args[1], Args.Length > 2 ? Args[2] : "");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string Mode, string Pictures)
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMUpdateLogTest-" + Guid.NewGuid().ToString("N"));
        if (Pictures.Length > 0) Pictures = Path.GetFullPath(Pictures);
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        File.WriteAllText("RAMSettings.ini", $"[General]\r\nShowPresence=false\r\nDisableImages=true\r\nTheme={Mode}\r\n");

        try
        {
            Reading();

            AccountManager.LoadSettings();

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

            Check("the theme is the one asked for", AppTheme.Current == Mode);
            Showing(Mode, Pictures);
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Out.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Out.WriteLine($"{Mode}: {Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Right)
    {
        if (Right) Passed++;
        else { Failed++; Out.WriteLine("FAILED: " + What); }
    }

    private static void Reading()
    {
        List<NoteGroup> Groups = ReleaseNotes.Parse(Fresh.Replace("\n", "\r\n"));

        Check("three headers", Groups.Select(Group => Group.Title).SequenceEqual(new[] { "PC Check", "Account Control", "Other" }));
        Check("three added, one changed, one removed", ReleaseNotes.Count(Groups, NoteKind.Added) == 3 && ReleaseNotes.Count(Groups, NoteKind.Changed) == 1 && ReleaseNotes.Count(Groups, NoteKind.Removed) == 1);
        Check("a line in parts", Groups[1].Lines[2] is { Kind: NoteKind.Removed, Name: "Old script box", Text: "Use the Scripts tab instead" });

        Groups = ReleaseNotes.Parse(Old);

        Check("old notes have no signs", Groups.Count == 1 && Groups[0].Title == "" && Groups[0].Lines.All(Line => Line.Kind == NoteKind.Note));
        Check("no Markdown is left", Groups[0].Lines[1].Text == "Bold and a link");

        NoteLine Bare = ReleaseNotes.Parse("+ **Name**")[0].Lines[0];
        Check("a bare sign, no text", Bare is { Kind: NoteKind.Added, Name: "Name", Text: "" });
        Check("a sign, no name", ReleaseNotes.Parse("~ some text")[0].Lines[0] is { Kind: NoteKind.Changed, Name: "", Text: "some text" });

        foreach (string Odd in new[] { null, "", " \r\n ", "#", "### Only a header" }) Check($"nothing to show in '{Odd}'", ReleaseNotes.Parse(Odd).Count == 0);
        foreach (string Odd in new[] { "-", "+", "****", "- **+**", "+ ****", "- " }) Check($"no crash on '{Odd}'", ReleaseNotes.Parse(Odd).Count <= 1);
    }

    private static void Showing(string Mode, string Pictures)
    {
        // As if read from GitHub before; asking again fails, since nothing here can reach the network
        typeof(Updater).GetField("LogReleases", Any).SetValue(null, new List<ReleaseInfo>
        {
            new ReleaseInfo { Version = new Version(99, 0, 1), Published = new DateTime(2026, 12, 24), Notes = Fresh },
            new ReleaseInfo { Version = new Version(0, 0, 2), Published = new DateTime(2026, 12, 23), Notes = Old },
            new ReleaseInfo { Version = new Version(0, 0, 1), Notes = "" },
        });

        Window Log = (Window)Activator.CreateInstance(typeof(UpdateLogDialog), true);
        Log.WindowStartupLocation = WindowStartupLocation.Manual;
        Log.Left = -6000;
        Log.Top = 0;
        Log.ShowActivated = false;
        Log.Show();

        StackPanel Entries = (StackPanel)Log.FindName("Entries");
        for (int Try = 0; Try < 200 && Entries.Children.Count == 0; Try++) Pump(50);
        Pump(200);

        List<TextBlock> Texts = Inside<TextBlock>(Entries).ToList();
        string Said(TextBlock Block) => new TextRange(Block.ContentStart, Block.ContentEnd).Text;
        TextBlock One(string Words) => Texts.FirstOrDefault(Block => Said(Block) == Words);

        Check("each version is shown", Entries.Children.OfType<Border>().Count() == 3);
        Check("the totals", Texts.Any(Block => Said(Block).EndsWith("3 added   1 changed   1 removed")));
        Check("old notes have no totals", Texts.Any(Block => Said(Block).StartsWith("23 ") && !Said(Block).Contains("   ")));
        Check("a version without notes says so", One("No notes were written for this version.") != null);
        Check("a line without a sign has a dot", Texts.Count(Block => Said(Block) == "\u2022") == 3);

        Color[] Colours = new[] { "+ Added", "~ Changed", "\u2212 Removed" }.Select(Words => ((SolidColorBrush)One(Words)?.Foreground)?.Color ?? default).ToArray();
        Check("three colours", Colours.Distinct().Count() == 3 && !Colours.Contains(default));
        Check("nothing is cut off", Texts.All(Block => Block.ActualWidth <= Entries.ActualWidth));

        if (Pictures.Length > 0)
        {
            FrameworkElement Root = (FrameworkElement)Log.Content;
            RenderTargetBitmap Picture = new RenderTargetBitmap((int)Log.ActualWidth * 2, (int)Log.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            DrawingVisual Back = new DrawingVisual();
            using (DrawingContext Draw = Back.RenderOpen()) Draw.DrawRectangle(new SolidColorBrush(Mode == "Dark" ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243)), null, new Rect(0, 0, Log.ActualWidth, Log.ActualHeight));
            Picture.Render(Back);
            Picture.Render(Root);

            PngBitmapEncoder Png = new PngBitmapEncoder();
            Png.Frames.Add(BitmapFrame.Create(Picture));
            Directory.CreateDirectory(Pictures);
            using FileStream To = File.Create(Path.Combine(Pictures, $"update-log-{Mode.ToLowerInvariant()}.png"));
            Png.Save(To);
        }

        Log.Close();
    }

    private static IEnumerable<T> Inside<T>(DependencyObject Of) where T : DependencyObject
    {
        for (int Index = 0; Index < VisualTreeHelper.GetChildrenCount(Of); Index++)
        {
            DependencyObject Child = VisualTreeHelper.GetChild(Of, Index);
            if (Child is T Found) yield return Found;
            foreach (T Deeper in Inside<T>(Child)) yield return Deeper;
        }
    }

    private static void Pump(int Milliseconds)
    {
        DispatcherFrame Frame = new DispatcherFrame();
        DispatcherTimer Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Milliseconds) };
        Timer.Tick += (s, e) => { Timer.Stop(); Frame.Continue = false; };
        Timer.Start();
        Dispatcher.PushFrame(Frame);
    }
}
