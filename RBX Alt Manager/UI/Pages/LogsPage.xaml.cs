using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>A line on the Logs page, ready to draw.</summary>
    public sealed class LogRow
    {
        private static readonly Brush Text = Frozen(0xCC, 0xCC, 0xCC), Dim = Frozen(0x76, 0x76, 0x76), Info = Frozen(0x3A, 0x96, 0xDD),
            Warn = Frozen(0xF9, 0xF1, 0xA5), Error = Frozen(0xE7, 0x48, 0x56);

        public LogLine Line { get; }
        public string Time { get; }
        public string Level { get; }
        public string Message { get; }
        public Brush LevelBrush { get; }
        public Brush MessageBrush { get; }

        public LogRow(LogLine Line, string Message)
        {
            this.Line = Line;
            this.Message = Message;

            Time = Line.Time.ToString("HH:mm:ss.fff");
            Level = Line.Level.PadRight(5);

            switch (Line.Level)
            {
                case "ERROR": case "FATAL": case "CRITICAL": case "EMERGENCY": case "ALERT": case "SEVERE":
                    LevelBrush = MessageBrush = Error; break;
                case "WARN":
                    LevelBrush = MessageBrush = Warn; break;
                case "DEBUG": case "TRACE": case "VERBOSE": case "FINE": case "FINER": case "FINEST":
                    LevelBrush = MessageBrush = Dim; break;
                default:
                    LevelBrush = Info; MessageBrush = Text; break;
            }
        }

        public override string ToString() => $"{Time} {Level} {Message}";

        private static Brush Frozen(byte R, byte G, byte B)
        {
            SolidColorBrush Made = new SolidColorBrush(Color.FromRgb(R, G, B));
            Made.Freeze();
            return Made;
        }
    }

    /// <summary>The app's log as it is written, in a console like a PowerShell window.</summary>
    public partial class LogsPage : UserControl
    {
        private readonly ObservableCollection<LogRow> Rows = new ObservableCollection<LogRow>();
        private readonly List<LogLine> Kept = new List<LogLine>();
        private readonly DispatcherTimer Pump;
        private readonly DispatcherTimer ForgetRows; // after a while away, the shown rows (each with its own copies of the text) go; they are built again from Kept on return
        private long Seen;
        private int Pending;

        public LogsPage()
        {
            InitializeComponent();

            Output.ItemsSource = Rows;

            Pump = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
            Pump.Tick += (s, e) => { if (Interlocked.Exchange(ref Pending, 0) == 1) Fetch(); };

            ForgetRows = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(3) };
            ForgetRows.Tick += (s, e) => { ForgetRows.Stop(); Rows.Clear(); };

            Loaded += (s, e) =>
            {
                LiveLog.Added += OnAdded;
                ForgetRows.Stop();
                if (Rows.Count == 0 && Kept.Count > 0) Rebuild(); // the rows were let go while the page was away
                Fetch();
                UpdateCount();
                Pump.Start();
                if (FollowButton.IsChecked == true) ScrollToEnd();
            };

            Unloaded += (s, e) =>
            {
                LiveLog.Added -= OnAdded;
                Pump.Stop();
                ForgetRows.Start(); // a quick look at another page keeps the scroll position and selection
            };
        }

        private void OnAdded() => Interlocked.Exchange(ref Pending, 1);

        /// <summary>Takes the lines written since the last look and shows the ones the filters let through.</summary>
        private void Fetch()
        {
            List<LogLine> Fresh = LiveLog.Since(Seen);

            if (Fresh.Count == 0) return;

            Seen = Fresh[Fresh.Count - 1].Number;
            Kept.AddRange(Fresh);

            if (Kept.Count > LiveLog.Capacity) Kept.RemoveRange(0, Kept.Count - LiveLog.Capacity);

            Func<string, string> Mask = Masker();

            foreach (LogLine Line in Fresh)
                if (Passes(Line)) Rows.Add(new LogRow(Line, Mask(Line.Message)));

            while (Rows.Count > LiveLog.Capacity) Rows.RemoveAt(0);

            UpdateCount();

            if (FollowButton.IsChecked == true) ScrollToEnd();
        }

        private void Rebuild()
        {
            Func<string, string> Mask = Masker();

            Rows.Clear();

            foreach (LogLine Line in Kept)
                if (Passes(Line)) Rows.Add(new LogRow(Line, Mask(Line.Message)));

            UpdateCount();

            if (FollowButton.IsChecked == true) ScrollToEnd();
        }

        private bool Passes(LogLine Line)
        {
            int Wanted = LevelBox?.SelectedIndex ?? 0;

            if (Wanted == 1 && Line.Level != "WARN" && !IsError(Line.Level)) return false;
            if (Wanted == 2 && !IsError(Line.Level)) return false;

            string Filter = FilterBox?.Text;

            return string.IsNullOrWhiteSpace(Filter) || Line.Message.IndexOf(Filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsError(string Level) => Level == "ERROR" || Level == "FATAL" || Level == "CRITICAL" || Level == "EMERGENCY" || Level == "ALERT" || Level == "SEVERE";

        /// <summary>With usernames hidden, the console shows each account the way the rest of the app does.</summary>
        private static Func<string, string> Masker()
        {
            if (AccountManager.General == null || !AccountManager.General.Get<bool>("HideUsernames")) return Message => Message;

            List<(string Name, string Shown)> Names;

            try
            {
                Names = AccountManager.AccountsList?
                    .Where(Each => !string.IsNullOrEmpty(Each.Username) && Each.Username.Length > 2)
                    .Select(Each => (Each.Username, AccountManager.DisplayName(Each)))
                    .OrderByDescending(Each => Each.Username.Length) // a name inside a longer one must not be masked first
                    .ToList() ?? new List<(string, string)>();
            }
            catch (InvalidOperationException) { Names = new List<(string, string)>(); } // the list changed while we read it

            return Message =>
            {
                foreach ((string Name, string Shown) in Names)
                    if (Message.IndexOf(Name, StringComparison.OrdinalIgnoreCase) >= 0)
                        Message = Message.Replace(Name, Shown, StringComparison.OrdinalIgnoreCase);

                return Message;
            };
        }

        private void UpdateCount()
        {
            EmptyText.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = Kept.Count == 0 ? "PS RAM> waiting for log lines…" : "PS RAM> no lines match the filter";

            string Lines = Kept.Count == 1 ? "line" : "lines";

            CountText.Text = Rows.Count == Kept.Count
                ? $"{Rows.Count:N0} {Lines} this session"
                : $"{Rows.Count:N0} of {Kept.Count:N0} {Lines} this session";
        }

        private void ScrollToEnd()
        {
            if (Rows.Count == 0) return;

            Output.ScrollIntoView(Rows[Rows.Count - 1]);
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (FilterHint != null) FilterHint.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (IsLoaded) Rebuild();
        }

        private void Follow_Changed(object sender, RoutedEventArgs e)
        {
            if (FollowButton.IsChecked == true) ScrollToEnd();
        }

        // Scrolling up to read stops following; scrolling back to the bottom picks it up again.
        private void Output_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0) FollowButton.IsChecked = false;
            else
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    ScrollViewer Viewer = FindScrollViewer(Output);

                    if (Viewer != null && Viewer.VerticalOffset >= Viewer.ScrollableHeight - 1) FollowButton.IsChecked = true;
                }), DispatcherPriority.Background);
        }

        private static ScrollViewer FindScrollViewer(DependencyObject Root)
        {
            if (Root is ScrollViewer Found) return Found;

            for (int Index = 0; Index < VisualTreeHelper.GetChildrenCount(Root); Index++)
            {
                ScrollViewer Inner = FindScrollViewer(VisualTreeHelper.GetChild(Root, Index));

                if (Inner != null) return Inner;
            }

            return null;
        }

        private void Output_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { CopyLines(); e.Handled = true; }
            else if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { Output.SelectAll(); e.Handled = true; }
        }

        private void Copy_Click(object sender, RoutedEventArgs e) => CopyLines();

        private void CopyLines()
        {
            IEnumerable<LogRow> Chosen = Output.SelectedItems.Count > 0
                ? Output.SelectedItems.Cast<LogRow>().OrderBy(Row => Row.Line.Number)
                : Rows;

            StringBuilder Text = new StringBuilder();

            foreach (LogRow Row in Chosen) Text.AppendLine(Row.ToString());

            if (Text.Length == 0) return;

            try { System.Windows.Clipboard.SetText(Text.ToString()); }
            catch (Exception x) { Program.Logger.Warn($"Could not copy the log: {x.Message}"); } // the clipboard is busy in another app
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            Kept.Clear();
            Rows.Clear();
            UpdateCount();
        }

        private void OpenFile_Click(object sender, RoutedEventArgs e)
        {
            string LogFile = Path.Combine(Environment.CurrentDirectory, "log.txt");

            try
            {
                if (File.Exists(LogFile)) Process.Start(new ProcessStartInfo(LogFile) { UseShellExecute = true });
                else Process.Start(new ProcessStartInfo(Environment.CurrentDirectory) { UseShellExecute = true });
            }
            catch (Exception x) { Program.Logger.Warn($"Could not open log.txt: {x.Message}"); }
        }
    }
}
