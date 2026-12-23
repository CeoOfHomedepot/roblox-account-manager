using Microsoft.Win32;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RBX_Alt_Manager.UI.Widgets
{
    /// <summary>The time and date.</summary>
    public sealed class ClockWidget : Widget
    {
        private TextBlock Time, Date;

        public override FrameworkElement Build()
        {
            StackPanel Body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            Time = Figure();
            Time.FontSize = Compact ? 26 : Config.Columns > 1 ? 44 : 34;
            Date = Note();

            Body.Children.Add(Time);
            Body.Children.Add(Date);

            Show();

            return Body;
        }

        private void Show()
        {
            if (Time == null) return;

            DateTime Now = DateTime.Now;
            bool Seconds = Config.Flag("Seconds");

            Time.Text = Config.Flag("24Hour") ? Now.ToString(Seconds ? "HH:mm:ss" : "HH:mm", CultureInfo.CurrentCulture) : Now.ToString(Seconds ? "T" : "t", CultureInfo.CurrentCulture);
            Date.Text = Now.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);
        }

        public override void Start() => Show();

        public override void Tick(long Count) => Show();

        public override void BuildSettings(StackPanel Rows)
        {
            Toggle(Rows, "24-hour clock", Config.Flag("24Hour"), On => { Config.Set("24Hour", On); Changed(); });
            Toggle(Rows, "Show seconds", Config.Flag("Seconds"), On => { Config.Set("Seconds", On); Changed(); });
        }
    }

    /// <summary>How many accounts there are, and what they are doing.</summary>
    public sealed class AccountsWidget : Widget
    {
        private TextBlock Total, Summary, Groups, InGame, Online, Aging;
        private int Pending;

        public override FrameworkElement Build()
        {
            StackPanel Body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            Total = Figure();
            Body.Children.Add(Total);

            Groups = InGame = Online = Aging = null;

            if (Compact || Config.Rows == 1)
            {
                Summary = Note();
                Summary.TextWrapping = TextWrapping.Wrap;
                Body.Children.Add(Summary);
            }
            else
            {
                Summary = null;

                Groups = Fact(Body, "Groups");
                InGame = Fact(Body, "In a game");
                Online = Fact(Body, "Online");
                Aging = Fact(Body, "Unused for 20+ days");
            }

            Show();

            return Body;
        }

        private void Show()
        {
            if (Total == null) return;

            Account[] All;

            try { All = AccountManager.AccountsList.Where(Each => !HiddenAccounts.IsHidden(Each)).ToArray(); } // hidden accounts are not counted: the figures would give them away
            catch (Exception x) when (x is InvalidOperationException || x is ArgumentException) { return; } // the list changed while it was being copied: the next pass will get it

            int Playing = All.Count(Each => Each?.Presence?.userPresenceType == UserPresenceType.InGame);
            int Present = All.Count(Each => Each?.Presence?.userPresenceType == UserPresenceType.Online || Each?.Presence?.userPresenceType == UserPresenceType.InStudio);
            int Stale = All.Count(Each => Each != null && (DateTime.Now - Each.LastUse).TotalDays >= 20);
            int GroupCount = All.Where(Each => Each != null).Select(Each => Each.Group ?? "Default").Distinct().Count();

            Total.Text = All.Length.ToString("N0", CultureInfo.CurrentCulture);

            if (Summary != null) Summary.Text = All.Length == 0 ? "No accounts yet" : $"{Playing} in a game · {Present} online";

            if (Groups != null)
            {
                Groups.Text = GroupCount.ToString(CultureInfo.CurrentCulture);
                InGame.Text = Playing.ToString(CultureInfo.CurrentCulture);
                Online.Text = Present.ToString(CultureInfo.CurrentCulture);
                Aging.Text = Stale.ToString(CultureInfo.CurrentCulture);
            }
        }

        // Accounts can change from any thread and in bursts (an import adds dozens at once): one redraw per burst, on the interface thread.
        private void Queue()
        {
            if (Interlocked.Exchange(ref Pending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref Pending, 0);

                Show();
            });
        }

        public override void Start()
        {
            AccountManager.AccountsChanged += Queue;

            Show();
        }

        public override void Stop() => AccountManager.AccountsChanged -= Queue;

        public override void Tick(long Count)
        {
            if (Count % 5 == 0) Show(); // presence arrives without an "accounts changed" signal
        }
    }

    /// <summary>How many Roblox clients are running and how much memory they hold.</summary>
    public sealed class ClientsWidget : Widget
    {
        private TextBlock Running, Memory;
        private int Busy;

        public override FrameworkElement Build()
        {
            StackPanel Body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            Running = Figure("0");
            Memory = Note("No clients open");

            Body.Children.Add(Running);
            Body.Children.Add(Memory);

            if (Tile?.IsLoaded == true) Scan(); // rebuilt after a resize: show the figures again straight away

            return Body;
        }

        // Command lines by process id. Roblox's helper process can only be read through WMI, which is slow, so each is read once.
        // One that can't be read is asked again for its first seconds, in case it was still starting.
        private readonly RobloxClients.CommandLineCache CommandLines = new RobloxClients.CommandLineCache(TimeSpan.FromSeconds(10));

        // Listing processes takes a few milliseconds, so it is done off the interface thread.
        private void Scan()
        {
            if (Interlocked.Exchange(ref Busy, 1) == 1) return;

            Task.Run(() =>
            {
                int Count = 0;
                long Bytes = 0;

                try
                {
                    HashSet<int> Seen = new HashSet<int>();

                    foreach (Process Client in RobloxClients.OpenShared())
                        try
                        {
                            Seen.Add(Client.Id);

                            string CommandLine = CommandLines.Get(Client);

                            // The same rule as Performance Mode and the Watcher: Roblox's helper process and its idle
                            // background process are not clients; a background process a launch was handed to is.
                            if (!RobloxBackground.IsGameClient(Client.Id, CommandLine)) continue;

                            Bytes += Utilities.ReadMemory(Client.Id, out long WorkingSet, out _) ? WorkingSet : Client.WorkingSet64;
                            Count++;
                        }
                        catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // it closed while we were looking

                    CommandLines.KeepOnly(Seen);
                }
                catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { }
                finally { Interlocked.Exchange(ref Busy, 0); }

                Ui.Post(() =>
                {
                    if (Running == null) return;

                    Running.Text = Count.ToString(CultureInfo.CurrentCulture);
                    Memory.Text = Count == 0 ? "No clients open" : $"{Bytes / 1073741824d:0.0} GB of memory in use";
                });
            });
        }

        public override void Start() => Scan();

        public override void Tick(long Count)
        {
            if (Count % 3 == 0) Scan();
        }
    }

    /// <summary>This PC's processor and memory use.</summary>
    public sealed class SystemWidget : Widget
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus Status);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long Idle, out long Kernel, out long User);

        private TextBlock CpuText, MemoryText;
        private ColumnDefinition CpuUsed, CpuFree, MemoryUsed, MemoryFree;
        private long LastIdle, LastTotal;

        public override FrameworkElement Build()
        {
            StackPanel Body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            CpuText = Meter(Body, "Processor", out CpuUsed, out CpuFree);
            MemoryText = Meter(Body, "Memory", out MemoryUsed, out MemoryFree);

            return Body;
        }

        private TextBlock Meter(Panel Rows, string Label, out ColumnDefinition Used, out ColumnDefinition Free)
        {
            TextBlock Value = Fact(Rows, Label);

            Grid Bar = new Grid { Height = 6, Margin = new Thickness(0, 4, 0, Compact ? 6 : 10) };

            Bar.ColumnDefinitions.Add(Used = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
            Bar.ColumnDefinitions.Add(Free = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border Track = new Border { CornerRadius = new CornerRadius(3) }, Fill = new Border { CornerRadius = new CornerRadius(3) };

            Track.SetResourceReference(Border.BackgroundProperty, "Ram.Widget.Track");
            Fill.SetResourceReference(Border.BackgroundProperty, "Ram.Widget.Accent");
            Grid.SetColumnSpan(Track, 2);

            Bar.Children.Add(Track);
            Bar.Children.Add(Fill);
            Rows.Children.Add(Bar);

            return Value;
        }

        private static void Set(ColumnDefinition Used, ColumnDefinition Free, double Percent)
        {
            Percent = Math.Max(0, Math.Min(100, Percent));

            Used.Width = new GridLength(Percent, GridUnitType.Star);
            Free.Width = new GridLength(100 - Percent, GridUnitType.Star);
        }

        private void Sample()
        {
            if (CpuText == null) return;

            // Processor use is the share of time since the last look that was not idle. (Kernel time includes idle time.)
            if (GetSystemTimes(out long Idle, out long Kernel, out long User))
            {
                long Total = Kernel + User;

                if (LastTotal != 0 && Total > LastTotal)
                {
                    double Percent = 100d * (1 - (Idle - LastIdle) / (double)(Total - LastTotal));

                    CpuText.Text = $"{Math.Max(0, Percent):0}%";

                    Set(CpuUsed, CpuFree, Percent);
                }

                LastIdle = Idle;
                LastTotal = Total;
            }

            MemoryStatus Status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };

            if (GlobalMemoryStatusEx(ref Status) && Status.TotalPhysical > 0)
            {
                double UsedGb = (Status.TotalPhysical - Status.AvailablePhysical) / 1073741824d, TotalGb = Status.TotalPhysical / 1073741824d;

                MemoryText.Text = Compact ? $"{Status.MemoryLoad}%" : $"{UsedGb:0.0} of {TotalGb:0} GB";

                Set(MemoryUsed, MemoryFree, Status.MemoryLoad);
            }
        }

        public override void Start()
        {
            LastTotal = 0;

            Sample();
        }

        public override void Tick(long Count)
        {
            if (Count % 2 == 0) Sample();
        }
    }

    /// <summary>The launch panel in miniature: the place that is set, how many accounts are selected, and a button to join.</summary>
    public sealed class LaunchWidget : Widget
    {
        private TextBlock Selected;
        private Button Join;

        public override FrameworkElement Build()
        {
            TextBlock Place = new TextBlock { FontSize = Compact ? 14 : 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };

            // The place's name once it has been looked up, its ID until then.
            Place.SetBinding(TextBlock.TextProperty, new PriorityBinding
            {
                Bindings =
                {
                    new Binding(nameof(LaunchState.PlaceName)) { Source = AccountManager.State, Converter = EmptyToUnset.Instance },
                    new Binding(nameof(LaunchState.PlaceId)) { Source = AccountManager.State, Converter = EmptyToUnset.Instance }
                },
                FallbackValue = "No place set"
            });

            Selected = Note();
            Selected.TextWrapping = TextWrapping.Wrap;

            Join = new Button { Content = "Join", Style = Shared("AccentButton"), ToolTip = "Join the place with every selected account" };
            Join.Click += (s, e) =>
            {
                if (AccountManager.SelectedAccounts.Count == 0) return; // with no game chosen, JoinServer says how to choose one

                AccountManager.Instance.JoinServer();
            };

            Show();

            if (Compact || Config.Columns == 1)
            {
                StackPanel Stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

                Join.HorizontalAlignment = HorizontalAlignment.Stretch;
                Join.Margin = new Thickness(0, 8, 0, 0);

                Stack.Children.Add(Place);
                Stack.Children.Add(Selected);
                Stack.Children.Add(Join);

                return Stack;
            }

            DockPanel Row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            StackPanel Words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            Join.Margin = new Thickness(16, 0, 0, 0);
            Join.MinWidth = 110;
            DockPanel.SetDock(Join, Dock.Right);

            Words.Children.Add(Place);
            Words.Children.Add(Selected);
            Row.Children.Add(Join);
            Row.Children.Add(Words);

            return Row;
        }

        private void Show()
        {
            if (Selected == null) return;

            int Count = AccountManager.SelectedAccounts.Count;

            Selected.Text = Count == 0 ? "Select accounts on the Accounts page first" : Count == 1 ? $"{AccountManager.DisplayName(AccountManager.SelectedAccounts[0])} selected" : $"{Count} accounts selected";
            Join.IsEnabled = Count > 0;
        }

        public override void Start() => Show();

        public override void Tick(long Count) => Show();

        private sealed class EmptyToUnset : IValueConverter
        {
            public static readonly EmptyToUnset Instance = new EmptyToUnset();

            public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => string.IsNullOrWhiteSpace(Value as string) ? DependencyProperty.UnsetValue : Value;
            public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
        }
    }

    /// <summary>The games joined most recently. Clicking one makes it the place to join and opens the Accounts page.</summary>
    public sealed class RecentGamesWidget : Widget
    {
        private StackPanel List;
        private int Pending;

        public override FrameworkElement Build()
        {
            List = new StackPanel { Margin = new Thickness(-8, 0, -8, 0) };

            Show();

            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = List };
        }

        private void Show()
        {
            if (List == null) return;

            List.Children.Clear();

            foreach (Game Each in AccountManager.RecentGamesNewestFirst())
            {
                long PlaceId = Each.Details.placeId;
                string Name = Each.HasUnknownName || string.IsNullOrWhiteSpace(Each.Details.name) ? $"Place {PlaceId.ToString(CultureInfo.InvariantCulture)}" : Each.Details.name;

                Button Row = new Button { Style = Shared("WidgetRow"), Content = new TextBlock { Text = Name, TextTrimming = TextTrimming.CharacterEllipsis }, ToolTip = $"Set {Name} as the place to join" };

                Row.Click += (s, e) =>
                {
                    AccountManager.State.PlaceId = PlaceId.ToString(CultureInfo.InvariantCulture);

                    MainWindow.Instance?.Navigate(AppPage.Accounts);
                };

                List.Children.Add(Row);
            }

            if (List.Children.Count == 0)
            {
                TextBlock Empty = Note("Games you join will be listed here.");

                Empty.Margin = new Thickness(8, 0, 8, 0);
                Empty.TextWrapping = TextWrapping.Wrap;

                List.Children.Add(Empty);
            }
        }

        private void Queue()
        {
            if (Interlocked.Exchange(ref Pending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref Pending, 0);

                Show();
            });
        }

        public override void Start()
        {
            AccountManager.RecentGamesChanged += Queue;

            Show();
        }

        public override void Stop() => AccountManager.RecentGamesChanged -= Queue;
    }

    /// <summary>Free text that is saved as it is typed.</summary>
    public sealed class NotesWidget : Widget
    {
        public override FrameworkElement Build()
        {
            TextBox Box = new TextBox
            {
                Text = Config.Get("Text", string.Empty),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalContentAlignment = VerticalAlignment.Top,
                MinHeight = Compact ? 72 : 0,
                MaxHeight = Compact ? 160 : double.PositiveInfinity,
                MaxLength = 20000
            };

            System.Windows.Automation.AutomationProperties.SetName(Box, "Notes");

            Box.TextChanged += (s, e) => Config.Set("Text", Box.Text);

            return Box;
        }
    }

    /// <summary>A picture chosen by the user, filling the tile.</summary>
    public sealed class PictureWidget : Widget
    {
        public override bool FullBleed => true;

        public override FrameworkElement Build()
        {
            string File = ThemeStore.ResolveImage(Config.Get("Image"));

            if (File != null)
                try
                {
                    // Plenty for a tile (half that in the narrow sidebar), and a fraction of a photo's full size in memory. A smaller picture is not enlarged.
                    BitmapImage Loaded = ThemeEngine.Decode(File, Compact ? 360 : 720);

                    Image Shown = new Image { Source = Loaded, Stretch = Config.Get("Fit") == "Fit" ? Stretch.Uniform : Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

                    PlayWhileShown(Shown, File, Compact ? 500_000 : 1_000_000);

                    return Shown;
                }
                catch (Exception x) when (x is IOException || x is NotSupportedException || x is UnauthorizedAccessException || x is ArgumentException || x is FormatException) // FormatException: not a picture it can read
                {
                    Program.Logger.Error($"Could not show the widget picture '{File}': {x.Message}");
                }

            StackPanel Empty = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            Button Choose = new Button { Content = "Choose a picture or GIF...", HorizontalAlignment = HorizontalAlignment.Center };

            Choose.Click += (s, e) => Pick(Choose);

            Empty.Children.Add(new TextBlock { Text = "", Style = Shared("Glyph"), FontSize = 28, Margin = new Thickness(0, 0, 0, 10), Opacity = 0.6 });
            Empty.Children.Add(Choose);

            return Empty;
        }

        /// <summary>If the file is an animated GIF, plays it for as long as the picture is on screen. The picture's own source (its first frame) is what is left behind.</summary>
        private static void PlayWhileShown(Image Shown, string File, long MostPixels)
        {
            ImageSource Still = Shown.Source;
            GifPlayer Moving = null;

            Shown.Loaded += (s, e) =>
            {
                if (Moving != null) return; // Loaded can be raised more than once in a row

                try { Moving = GifPlayer.Open(File, MostPixels: MostPixels); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not play the widget picture '{File}': {x.Message}"); }

                if (Moving != null) Shown.Source = Moving.Picture;
            };

            Shown.Unloaded += (s, e) =>
            {
                Moving?.Dispose();
                Moving = null;
                Shown.Source = Still;
            };
        }

        private void Pick(FrameworkElement From)
        {
            OpenFileDialog Dialog = new OpenFileDialog { Title = "Choose a picture or GIF", Filter = "Pictures and GIFs|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|All files (*.*)|*.*" };

            if (Dialog.ShowDialog(Window.GetWindow(From)) != true) return;

            try
            {
                Config.Set("Image", ThemeStore.ImportImage(Dialog.FileName));

                Changed();
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is NotSupportedException)
            {
                MessageBox.Show($"Could not use that picture.\n\n{x.Message}", "Picture widget", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public override void BuildSettings(StackPanel Rows)
        {
            Button Choose = new Button { Content = "Choose a picture or GIF..." };

            Choose.Click += (s, e) => Pick(Choose);

            ThemeForms.Line(Rows, "Picture", Choose);

            Toggle(Rows, "Show the whole picture", Config.Get("Fit") == "Fit", On => { Config.Set("Fit", On ? "Fit" : null); Changed(); });
        }
    }
}
