using Newtonsoft.Json;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using RBX_Alt_Manager.UI;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
using System.Windows.Threading;

/// <summary>Checks of the controls scripts make, on the real page. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static TextWriter Out; // a Debug build writes every message it gets to the console: not wanted here
    private static int Passed, Failed;
    private static ControlledAccount Script;
    private static ControlPage Page;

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

        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo(Args[1]);

        Out = Console.Out;
        Console.SetOut(TextWriter.Null);

        return Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMPanelTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;
        File.WriteAllText("RAMSettings.ini", "[General]\r\nShowPresence=false\r\nDisableImages=true\r\n");

        try
        {
            AccountManager.LoadSettings();
            typeof(AccountManager).GetProperty("Instance").SetValue(null, Activator.CreateInstance(typeof(AccountManager), true));

            Application Ours = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AppTheme.Apply(Ours);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

            Script = new ControlledAccount(new Account { Username = "alpha", UserID = 1 });
            Page = new ControlPage();

            Window Around = new Window { Content = Page, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1100, Height = 700, ShowInTaskbar = false, ShowActivated = false };
            Around.Show();
            Pump(300);

            Toggles();
            Lists();
            Sliders();
            Texts();
            Numbers();
            TakingAway();
            Floods();
            Settings();
        }
        finally
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Out.WriteLine($"Left behind: {Work} ({x.Message})"); }
        }

        Out.WriteLine($"{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok, object Got = null)
    {
        if (Ok) Passed++;
        else { Failed++; Out.WriteLine($"FAILED: {What}   got: {Got}"); }
    }

    private static void Pump(int Ms = 0)
    {
        Stopwatch Time = Stopwatch.StartNew();

        do
        {
            DispatcherFrame Frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Frame.Continue = false);
            Dispatcher.PushFrame(Frame);
        } while (Time.ElapsedMilliseconds < Ms);
    }

    // What the script sends, handled the way it is for a connected client, and made at once
    private static void Send(string Name, object Payload = null)
    {
        Script.HandleMessage(JsonConvert.SerializeObject(new { Name, Payload }));
        MethodInfo AfterChanges = typeof(NexusServer).GetMethod("AfterChanges", Any);
        AfterChanges.Invoke(null, new object[AfterChanges.GetParameters().Length]);
        Pump();
    }

    private static void Set(string Name, string Value) => Send("Panel.Set", new { Name, Value });
    private static NexusElement Element(string Name) => NexusServer.Elements.Single(Each => Each.Name == Name);
    private static object Value(string Name) => typeof(NexusElement).GetProperty("Value", Any).GetValue(Element(Name));

    // Whether the user's change is on its way to the scripts. Reading it starts over.
    private static bool Told(string Name)
    {
        FieldInfo Telling = typeof(NexusElement).GetField("Telling", Any);
        bool Was = (bool)Telling.GetValue(Element(Name));

        Telling.SetValue(Element(Name), false);
        return Was;
    }

    private static StackPanel Host => (StackPanel)typeof(ControlPage).GetField("ElementsHost", Any).GetValue(Page);
    private static T Last<T>() where T : FrameworkElement => Find<T>(Host).LastOrDefault();

    private static IEnumerable<T> Find<T>(DependencyObject In) where T : FrameworkElement
    {
        foreach (object Each in LogicalTreeHelper.GetChildren(In))
        {
            if (Each is T Found) yield return Found;
            if (Each is DependencyObject Inside) foreach (T Deeper in Find<T>(Inside)) yield return Deeper;
        }
    }

    private static IEnumerable<string> Seen(DependencyObject Of)
    {
        if (Of is TextBlock Text) yield return Text.Text;
        if (Of is AccessText Short) yield return "with a shortcut key: " + Short.Text;

        for (int i = 0; Of is Visual && i < VisualTreeHelper.GetChildrenCount(Of); i++)
            foreach (string Each in Seen(VisualTreeHelper.GetChild(Of, i))) yield return Each;
    }

    private static void Toggles()
    {
        Send("Panel.Create", new { Kind = "CreateToggle", Name = "Farm", Text = "Follow some_user", Value = "true" });
        CheckBox Box = Last<CheckBox>();

        Check("a toggle starts on", Box.IsChecked == true && !Told("Farm"));
        Set("Farm", "false");
        Check("the script switches it off: not the user's change", Box.IsChecked == false && !Told("Farm"));
        Box.IsChecked = true;
        Check("the user switches it on", Value("Farm") is true && Told("Farm"));

        Type Tabs = typeof(TabControl);
        TabControl All = (TabControl)typeof(ControlPage).GetField("Tabs", Any).GetValue(Page);
        foreach (TabItem Each in All.Items) if (Find<StackPanel>(Each).Contains(Host)) All.SelectedItem = Each;
        Pump(200);
        Check("its text keeps the _ of a username", Seen(Box).Contains("Follow some_user"), string.Join(" | ", Seen(Box)));
        Check("and a screen reader reads it", System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(Box).GetName() == "Follow some_user");
    }

    private static void Lists()
    {
        Send("Panel.Create", new { Kind = "CreateDropdown", Name = "Area", Text = "Area", Options = "[\"A\",\"B\",\"C\"]", Value = "B" });
        ComboBox Box = Last<ComboBox>();
        void Options(params string[] New) => Send("Panel.Set", new { Name = "Area", Options = JsonConvert.SerializeObject(New) });

        Check("a list starts at the choice", (string)Box.SelectedItem == "B" && !Told("Area"));
        Box.SelectedItem = "C";
        Check("the user chooses", (string)Value("Area") == "C" && Told("Area"));
        Options("X", "C");
        Check("other options, the same choice", (string)Box.SelectedItem == "C" && (string)Value("Area") == "C" && !Told("Area"), Box.SelectedItem);
        Options("X", "Y");
        Check("the choice is gone: the first", (string)Box.SelectedItem == "X" && (string)Value("Area") == "X" && !Told("Area"), Box.SelectedItem);
        Options();
        Check("no options: nothing shown", Box.SelectedItem == null && (string)Value("Area") == "" && !Told("Area"), Box.SelectedItem);
        Options("Q");
        Check("options again", (string)Box.SelectedItem == "Q" && (string)Value("Area") == "Q" && !Told("Area"), Box.SelectedItem);
    }

    private static void Sliders()
    {
        foreach ((double Low, double High, double Step) in new[] { (0, 1, .1), (-1, 1, .1), (16d, 100d, 1d), (-.9, .9, .3), (0, 10, 3), (.5, 2.75, .25) })
        {
            string What = FormattableString.Invariant($"slider {Low} to {High} by {Step}: ");

            Send("Panel.Create", new { Kind = "CreateSlider", Name = "Speed", Text = "Speed", Minimum = Low, Maximum = High, Step, Value = Low.ToString(CultureInfo.InvariantCulture) });
            Slider Bar = Last<Slider>();
            List<string> Values = new List<string>();
            bool Same = true;

            for (double At = Low; At <= High; At += (High - Low) / 997)
            {
                Bar.Value = At;
                Same &= Bar.Value == (double)Value("Speed");
                Values.Add(Element("Speed").Text);
            }

            Check(What + "it stands on what the script gets", Same);
            Check(What + "the user's change", Told("Speed"));
            Check(What + "no crumbs, no -0", Values.All(Each => Each.Length < 6 && Each != "-0"), string.Join(" ", Values.Distinct().Take(20)));

            for (double At = Low; At <= High; At += (High - Low) / 20) Set("Speed", At.ToString("R", CultureInfo.InvariantCulture));
            Check(What + "the script's change", !Told("Speed") && Bar.Value == (double)Value("Speed"));

            Send("Panel.Remove", new { Name = "Speed" });
        }
    }

    private static void Texts()
    {
        Send("CreateTextBox", new { Name = "Msg", Content = "Hello" });
        TextBox Box = Last<TextBox>();

        Set("Msg", "from the script");
        Check("a script fills a text box", Box.Text == "from the script" && !Told("Msg"));
        Box.Text = "typed ";
        Check("the user types", (string)Value("Msg") == "typed " && Box.Text == "typed " && Told("Msg"));
    }

    private static void Numbers()
    {
        foreach (int Places in new[] { 0, 2, 12 })
        {
            string What = $"number box with {Places} decimals: ";

            Send("CreateNumeric", new { Name = "Num", Content = "2.25", DecimalPlaces = Places, Increment = 0.5 });
            NumberBox Box = Last<NumberBox>();

            Check(What + "starts right", Box.Value == Math.Round(2.25m, Math.Min(10, Places)) && Box.Increment == .5m && !Told("Num"), Box.Value + " by " + Box.Increment);

            foreach (string To in new[] { "7", "2.5", "-3", "1e3", "9999999999999999999999999999", "5e27", "0.123456789012", "-0.2" })
            {
                Set("Num", To);
                Check(What + "the script sets " + To, !Told("Num") && Element("Num").Text == Box.Text, $"{Element("Num").Text}, box {Box.Text}");
            }

            Box.Value = 1.5m;
            Check(What + "the user's change", Told("Num") && Element("Num").Text == Box.Text);
            Check(What + "a script can read it", decimal.Parse((string)Value("Num"), CultureInfo.InvariantCulture) == Box.Value && !((string)Value("Num")).Contains(','), Value("Num"));

            Send("Panel.Remove", new { Name = "Num" });
        }
    }

    // Scripts that ask for controls without end: a click or a key press must not have to wait for them
    private static void Floods()
    {
        for (int i = 0; i < 100; i++) Send("CreateTextBox", new { Name = "Other" + i, Content = "x" });

        string Take = JsonConvert.SerializeObject(new { Name = "Panel.Remove", Payload = new { Name = "Mine" } });
        string Make = JsonConvert.SerializeObject(new { Name = "Panel.Create", Payload = new { Kind = "CreateDropdown", Name = "Mine", Text = "Mine", Options = "[\"A\"]" } });
        PropertyInfo Behind = typeof(ControlledAccount).GetProperty("PanelIsBehind", Any); // the connection waits while this is so
        bool Stop = false;
        Thread Flood = new Thread(() => { while (!Stop) if (Behind?.GetValue(Script) is true) Thread.Sleep(5); else { Script.HandleMessage(Take); Script.HandleMessage(Make); } }) { IsBackground = true };
        Stopwatch Time = Stopwatch.StartNew();
        long Longest = 0;

        Flood.Start();

        while (Time.ElapsedMilliseconds < 2000)
        {
            Stopwatch Wait = Stopwatch.StartNew();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Input);
            Longest = Math.Max(Longest, Wait.ElapsedMilliseconds);
            Thread.Sleep(5);
            if (Longest > 5000) break;
        }

        Stop = true;
        Flood.Join();
        Pump();
        Check("the window answers while a script floods it", Longest < 500, Longest + " ms");
    }

    // What scripts listed with Nexus:Settings, set in the same tab. It types, so it fails when another window takes the keyboard meanwhile
    private static void Settings()
    {
        void Listed(string Json) // as if a script had just listed it
        {
            File.WriteAllText("ScriptSettings.json", Json);
            typeof(ScriptSettings).GetField("Scripts", Any).SetValue(null, null);
            Changed();
        }

        void Changed()
        {
            FieldInfo Version = typeof(ScriptSettings).GetField("Version", Any);
            Version.SetValue(null, (long)Version.GetValue(null) + 1);
            Look();
        }

        void Look() { typeof(ControlPage).GetMethod("RefreshSettings", Any).Invoke(Page, new object[] { false }); Pump(); }

        StackPanel Rows = (StackPanel)typeof(ControlPage).GetField("SettingsHost", Any).GetValue(Page);
        T Box<T>(int Row) where T : FrameworkElement => Find<T>(Rows.Children[Row]).First();
        object Now(int Row) => ScriptSettings.Of("Farm", ScriptSettings.Everyone)[Row].Value.Value;
        void Phone(int Row, Newtonsoft.Json.Linq.JToken To) => ScriptSettings.Set("Farm", ScriptSettings.Everyone, ScriptSettings.Of("Farm", ScriptSettings.Everyone)[Row].Setting.Name, To);

        const string Farm = "\"Farm\":{\"List\":[{\"Name\":\"At\",\"Default\":0.5,\"Step\":0.5},{\"Name\":\"Says\",\"Default\":\"hi\"},{\"Name\":\"On\",\"Default\":false},{\"Name\":\"Area\",\"Default\":\"A\",\"Options\":[\"A\",\"B\"]},{\"Name\":\"Whole\",\"Default\":5}]}";

        File.WriteAllText("ScriptSettings.json", "{" + Farm.Replace("Farm", "Kept") + "}");
        typeof(ScriptSettings).GetField("Scripts", Any).SetValue(null, null);
        using (new FileStream("ScriptSettings.json", FileMode.Open, FileAccess.Read, FileShare.None)) Check("a file another program has open cannot be read", ScriptSettings.Names().Count == 0);
        typeof(ScriptSettings).GetMethod("Save", Any).Invoke(null, null);
        Check("and is put aside, not written over", Directory.GetFiles(".", "ScriptSettings.json.unread*") is { Length: 1 } Aside && File.ReadAllText(Aside[0]).Contains("Kept"));

        Listed("{" + Farm + "}");
        Check("settings are shown", Rows.Children.Count == 5 && Box<NumberBox>(0).Value == .5m && Box<TextBox>(1).Text == "hi" && ScriptSettings.Of("Farm", ScriptSettings.Everyone).All(Each => Each.From == null), Rows.Children.Count);

        TextBox Says = Box<TextBox>(1);
        Says.Focus();
        Says.Text = "half";
        Phone(4, 6);
        Look();
        Check("a value set on the phone does not end typing", Says.IsKeyboardFocused && Says.Text == "half" && (string)Now(1) == "hi", Now(1));

        CheckBox On = Box<CheckBox>(2);
        On.Focus();
        Pump(50);
        Check("leaving the box sets it, and what was gone to is still there", (string)Now(1) == "half" && On.IsKeyboardFocused && Box<CheckBox>(2) == On, Now(1));
        Check("the value from the phone is shown then", Box<NumberBox>(4).Value == 6);
        On.IsChecked = true;
        Pump();
        Check("a switch", Now(2) is true && On.IsKeyboardFocused);
        Box<ComboBox>(3).SelectedItem = "B";
        Pump();
        Check("a choice", (string)Now(3) == "B");
        Check("Reset is there for each that is set", Rows.Children.OfType<Panel>().Select(Row => Row.Children.OfType<Button>().Single().Visibility == Visibility.Visible).SequenceEqual(new[] { false, true, true, true, true }));

        Phone(4, 2.5);
        Phone(2, null);
        Look();
        Check("other values are shown as they are, not set", Box<NumberBox>(4).Value == 2.5m && On.IsChecked == false && ScriptSettings.Of("Farm", ScriptSettings.Everyone)[2].From == null, Box<NumberBox>(4).Text);
        Phone(4, null);
        Look();
        Check("and after a reset too", Box<NumberBox>(4).Text == "5" && ScriptSettings.Of("Farm", ScriptSettings.Everyone)[4].From == null, Box<NumberBox>(4).Text);

        bool Points = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == ".";

        foreach ((string Typed, double Is) in new[] { ("1.5", 1.5), ("2,5", 2.5), ("0,125", .1), ("0.125", .1), (Points ? "50,000" : "50.000", 50000), (Points ? "1,234.5" : "1.234,5", 1234.5), ("-3", -3), (",5", .5), ("-.5", -.5) })
        {
            NumberBox At = Box<NumberBox>(0);
            At.Focus();
            At.Text = Typed;
            On.Focus();
            Pump();
            Check($"{Typed} is {Is}", Convert.ToDouble(Now(0)) == Is, Now(0));
        }

        // The accounts change group: what counts for one of them is another value
        FieldInfo Accounts = typeof(NexusServer).GetFields(Any).Single(Each => Each.Name == "Accounts");
        Script.LinkedAccount.Group = "One";
        ((System.Collections.IList)Accounts.GetValue(null)).Add(Script);
        ControlledAccount Other = new ControlledAccount(new Account { Username = "beta", UserID = 2, Group = "Two" }), Third = new ControlledAccount(new Account { Username = "gamma", UserID = 3, Group = "One" });
        ((System.Collections.IList)Accounts.GetValue(null)).Add(Other);
        ((System.Collections.IList)Accounts.GetValue(null)).Add(Third);
        ScriptSettings.Set("Farm", ScriptSettings.OfGroup("Two"), "Says", "for Two");
        Look();
        ComboBox For = (ComboBox)typeof(ControlPage).GetField("SettingsFor", Any).GetValue(Page);
        For.SelectedItem = For.Items.Cast<object>().Single(Each => Each.ToString() == Script.ShownName);
        Pump();
        Check("an account shows everyone's value", Box<TextBox>(1).Text == "half", Box<TextBox>(1).Text);
        Script.LinkedAccount.Group = "Two";
        Look();
        Check("and its new group's once it is in one", Box<TextBox>(1).Text == "for Two", Box<TextBox>(1).Text);
        For.SelectedIndex = 0;
        Pump();

        (Script.LinkedAccount.Group, Other.LinkedAccount.Group, Third.LinkedAccount.Group) = ("1 Farm", "2 Farm", "3 Trade");
        Look();
        Check("groups go by their full name where the short one is another's too", For.Items.Cast<object>().Take(4).Select(Each => Each.ToString()).SequenceEqual(new[] { "Every account", "Group 1 Farm", "Group 2 Farm", "Group Trade" }), string.Join(", ", For.Items.Cast<object>()));

        ComboBox Area = Box<ComboBox>(3);
        Area.IsDropDownOpen = true;
        Listed("{" + Farm.Replace("\"B\"", "\"C\"") + "}");
        Check("a list that is open stays while a script lists other settings", Area.IsDropDownOpen && Box<ComboBox>(3) == Area);
        Area.IsDropDownOpen = false;
        Look();
        Check("and shows them when it is closed", Box<ComboBox>(3).Items.Contains("C"));

        Box<TextBox>(1).Focus();
        Box<TextBox>(1).Text = "typed last";
        System.Windows.Input.Keyboard.ClearFocus(); // as the main window does when it closes
        Check("what is typed when the window closes is saved", File.ReadAllText("ScriptSettings.json").Contains("typed last"), Now(1));
    }

    // How the page looks: the names in each row
    private static string Rows() => string.Join(" / ", Host.Children.OfType<Panel>().Select(Row => string.Join(" ", Row.Children.OfType<Button>().Select(Each => Each.Content))));

    private static void TakingAway()
    {
        foreach (string Name in NexusServer.Elements.Select(Each => Each.Name).ToArray()) Send("Panel.Remove", new { Name });
        Check("all gone", Host.Children.Count == 0 && NexusServer.Elements.Count == 0, NexusServer.Elements.Count);

        void Button(string Name) => Send("CreateButton", new { Name, Content = Name });

        Button("A"); Button("B"); Send("NewLine"); Button("C"); Send("NewLine"); Button("D");
        Button Kept = Find<Button>(Host).Last();
        Check("three rows", Rows() == "A B / C / D", Rows());

        Send("Panel.Remove", new { Name = "C" });
        Check("the middle row is gone", Rows() == "A B / D", Rows());
        Send("Panel.Remove", new { Name = "A" });
        Check("the other controls are not made anew", Rows() == "B / D" && ReferenceEquals(Find<Button>(Host).Last(), Kept), Rows());
        Button("E");
        Check("the next goes on the last row", Rows() == "B / D E", Rows());
        Send("Panel.Remove", new { Name = "D" }); Send("Panel.Remove", new { Name = "E" }); Button("F");
        Check("the new line before a row that is gone still counts", Rows() == "B / F", Rows());

        string Was = Rows();
        ((System.Collections.IList)typeof(ControlPage).GetField("ShownElements", Any).GetValue(Page)).Clear();
        Host.Children.Clear();
        typeof(ControlPage).GetField("ElementRow", Any).SetValue(Page, null);
        typeof(ControlPage).GetMethod("SyncElements", Any).Invoke(Page, null);
        Check("made anew it looks the same", Rows() == Was, Rows());

        for (int i = 0; i < 300; i++)
        {
            foreach (string Each in new[] { "B", "F" }) Script.HandleMessage(JsonConvert.SerializeObject(new { Name = "Panel.Remove", Payload = new { Name = Each } }));
            Button("B"); Send("NewLine"); Button("F");
        }
        Check("rows made again 300 times do not pile up", Rows() == "B / F" && NexusServer.Elements.Count < 6, NexusServer.Elements.Count + ": " + Rows());

        NexusServer.RemoveElementsOf(Script);
        Pump();
        Check("the script starts over: everything goes", Host.Children.Count == 0 && NexusServer.Elements.Count == 0, Rows());
    }
}
