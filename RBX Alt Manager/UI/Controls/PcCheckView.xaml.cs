using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The Performance page's "PC check" tab: how many accounts fit, and what holds this PC back with a fix and an undo for each.</summary>
    public partial class PcCheckView : UserControl
    {
        private readonly Dictionary<string, string> Results = new Dictionary<string, string>(); // what the last press did, kept while the list is made again
        private readonly HashSet<string> Opened = new HashSet<string>();                         // guides that are unfolded

        public PcCheckView()
        {
            InitializeComponent();

            Loaded += async (s, e) => { if (!Occupied) { Results.Clear(); await Refresh(true); } };
        }

        private async void Again_Click(object sender, RoutedEventArgs e) { Results.Clear(); await Refresh(true); }

        /// <summary>Goes through everything again, away from the interface's thread.</summary>
        private async Task Refresh(bool Room)
        {
            if (Occupied) return;

            Occupied = true;

            try
            {
                WarnBox.IsChecked = PerformanceManager.Store?.WarnBeforeTooMany == true;

                Task<RoomEstimate> Estimating = Room ? Task.Run(() => PcRoom.Estimate()) : null;

                Show(await Task.Run(PcCheck.Look));

                if (Estimating != null) Show(await Estimating);
            }
            catch (Exception x)
            {
                Program.Logger.Error($"The PC check failed: {x}");
                RoomTitle.Text = "This could not be worked out";
                RoomText.Text = x.Message;
            }
            finally { Occupied = false; }
        }

        /// <summary>Something is going on: the buttons wait.</summary>
        private bool Occupied
        {
            get;
            set
            {
                field = value;
                AgainButton.IsEnabled = ItemList.IsEnabled = !value;
                AgainButton.Content = value ? "Checking…" : "Check again";
            }
        }

        private void Show(List<PcItem> Items)
        {
            int Problems = Items.Count(Each => Each.State == PcState.Problem), Fixed = Items.Count(Each => Each.CanUndo);

            SummaryText.Text = (Problems == 0 ? "Nothing on this list is holding your PC back." : Problems == 1 ? "One thing could be better." : $"{Problems} things could be better, the biggest gain first.")
                + (Fixed == 0 ? "" : Fixed == 1 ? " One fix is on and can be undone." : $" {Fixed} fixes are on and can be undone.");

            ItemList.ItemsSource = Items.Select(Each => new PcRow(Each) { Result = Results.GetValueOrDefault(Each.Id), StepsShown = Opened.Contains(Each.Id) }).ToList();
        }

        private void Show(RoomEstimate Room)
        {
            static string Number(int Of) => Of >= 99 ? "99+" : Of.ToString();

            RoomTitle.Text = Room.More == 0 ? (Room.Running == 0 ? "Your PC is full right now" : $"{Room.Running} running, and that is about the most")
                : Room.Running == 0 ? $"About {Number(Room.More)}" : $"About {Number(Room.More)} more, {Number(Room.More + Room.Running)} in total";

            string Text = $"Without slowing your PC down. What runs out first is {Room.Limit}.";

            if (Room.Most > Room.More) Text += $" From about {Number(Room.Most + 1)}{(Room.Running > 0 ? " more" : "")} on, Windows runs out of memory and Roblox can crash.";
            if (Room.Left > 0 && Room.Left <= Room.More) Text += Room.Running == 0 ? " All your accounts fit." : Room.Left == 1 ? " Your one other account fits." : $" All {Room.Left} of your other accounts fit.";

            Text += Room.Measured ? " Counted with each account's own performance settings and with what your running accounts really use."
                : Room.Learned ? " Counted with each account's own performance settings and with what your accounts used last time."
                : " Counted with each account's own performance settings and typical numbers. For a better answer, let a few accounts play for two minutes and check again.";

            RoomText.Text = Text;

            KindList.ItemsSource = Room.Kinds.Select(Each => new
            {
                Name = Each.Preset,
                Accounts = $"{Each.Accounts} account{(Each.Accounts == 1 ? "" : "s")}{(Each.Running > 0 ? $", {Each.Running} running" : "")}",
                Room = Each.Preset == PerformancePresets.Name(PerformancePreset.Main) ? (Each.More > 0 || Each.Running > 0 ? "fits" : "does not fit right now") : $"room for about {Number(Each.More)} more with these settings"
            }).ToList();
        }

        private static PcRow RowOf(object Sender) => (Sender as FrameworkElement)?.DataContext as PcRow;

        private async void Fix_Click(object sender, RoutedEventArgs e)
        {
            if (Occupied || !(RowOf(sender) is PcRow Row)) return;

            Occupied = true;

            try
            {
                string Wrong = await Task.Run(() => PcCheck.Apply(Row.Id));

                if (Wrong == null && Row.Id == PcCheck.Refresh)
                    Wrong = AskWhetherItLooksRight() ? await Task.Run(PcCheck.KeepScreens) : await Task.Run(PcCheck.DeclineScreens) ?? "It went back to what it was.";

                Results[Row.Id] = Wrong ?? "Done.";
            }
            finally { Occupied = false; }

            await Refresh(Row.Id == PcCheck.PageFile);
        }

        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (Occupied || !(RowOf(sender) is PcRow Row)) return;

            Occupied = true;

            try { Results[Row.Id] = await Task.Run(() => PcCheck.Undo(Row.Id)) ?? "Undone: it is as it was before."; }
            finally { Occupied = false; }

            await Refresh(Row.Id == PcCheck.PageFile);
        }

        private void Guide_Click(object sender, RoutedEventArgs e)
        {
            if (!(RowOf(sender) is PcRow Row)) return;

            Row.StepsShown = !Row.StepsShown;

            if (Row.StepsShown) Opened.Add(Row.Id); else Opened.Remove(Row.Id);
        }

        private void Link_Click(object sender, RoutedEventArgs e)
        {
            if (!(RowOf(sender) is PcRow Row) || Row.Link == null) return;

            try { using Process Started = Process.Start(new ProcessStartInfo(Row.Link) { UseShellExecute = true }); }
            catch (Exception x) { MessageBox.Show($"Could not open {Row.Link}\n\n{x.Message}"); }
        }

        private void Warn_Click(object sender, RoutedEventArgs e)
        {
            if (PerformanceManager.Store == null) return;

            PerformanceManager.Store.WarnBeforeTooMany = WarnBox.IsChecked == true;
            PerformanceManager.SettingsChanged();
        }

        internal static int KeepSeconds = 15;

        /// <summary>As Windows does after a change of the screen: no answer means it can't be seen, so it goes back.</summary>
        private bool AskWhetherItLooksRight()
        {
            int Left = KeepSeconds;
            Window Host = Window.GetWindow(this);
            TextBlock Count = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 18) };
            Button Keep = new Button { Content = "Keep it", Style = (Style)FindResource("AccentButton"), MinWidth = 110 }, Back = new Button { Content = "Go back", MinWidth = 110, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }, All = new StackPanel { Margin = new Thickness(24) };

            Buttons.Children.Add(Keep);
            Buttons.Children.Add(Back);
            All.Children.Add(new TextBlock { Text = "Does the screen look right?", Style = (Style)FindResource("SectionTitle") });
            All.Children.Add(Count);
            All.Children.Add(Buttons);

            Window Asking = new Window { Title = "Screen refresh rate", Content = All, Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Owner = Host, WindowStartupLocation = Host == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner };
            DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            bool Kept = false;

            void Say() => Count.Text = $"Your screen now runs at its best rate. Without an answer it goes back in {Left} second{(Left == 1 ? "" : "s")}.";

            Say();
            Keep.Click += (s, e) => { Kept = true; Asking.Close(); };
            Clock.Tick += (s, e) => { if (--Left <= 0) Asking.Close(); else Say(); };
            Clock.Start();

            try { Asking.ShowDialog(); } finally { Clock.Stop(); }

            return Kept;
        }
    }

    /// <summary>One item as the list shows it.</summary>
    public sealed class PcRow : INotifyPropertyChanged
    {
        private static readonly Brush Low = Ui.Frozen(96, 105, 120), Medium = Ui.Frozen(178, 104, 0), High = Ui.Frozen(16, 124, 65);

        private readonly PcItem Item;
        private bool Shown;

        public PcRow(PcItem Item)
        {
            this.Item = Item;

            Steps = Item.Guide?.Select((Step, At) => $"{At + 1}.  {Step}").ToList();
        }

        public string Id => Item.Id;
        public string Title => Item.Title;
        public string What => Item.What;
        public string Helps => Item.Helps;
        public string Found => Item.Found;
        public string Note => Item.State == PcState.Problem ? Item.Note : null;
        public string Restart => Item.RestartWindows ? "Restart Windows to finish this change." : null;
        public string Result { get; set; }
        public bool CanFix => Item.CanFix;
        public bool CanUndo => Item.CanUndo;
        public string Link => Item.Link;
        public string LinkText => Item.LinkText;
        public List<string> Steps { get; }

        public string GainText => $"{Item.Gain} gain{(Item.State == PcState.Good ? ", already good" : Item.State == PcState.Fixed ? ", fixed" : "")}";
        public Brush GainBrush => Item.State is PcState.Good or PcState.Unknown ? Low : Item.Gain == PcGain.High ? High : Item.Gain == PcGain.Medium ? Medium : Low;

        public string Glyph => Item.State switch { PcState.Problem => Glyphs.Warning, PcState.Unknown => Glyphs.Question, _ => "\uE73E" };
        public Brush GlyphBrush => Application.Current?.TryFindResource(Item.State switch { PcState.Problem => "SystemFillColorCautionBrush", PcState.Unknown => "TextFillColorTertiaryBrush", _ => "SystemFillColorSuccessBrush" }) as Brush;

        public string GuideText => Shown ? "Hide the steps" : "Show me how";

        public bool StepsShown
        {
            get => Shown && Steps != null;
            set
            {
                Shown = value;

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StepsShown)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GuideText)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }
}
