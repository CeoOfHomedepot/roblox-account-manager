using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    public enum PerformanceEditOutcome
    {
        Cancelled,
        Saved,

        /// <summary>Drop the accounts' own settings so they follow the default profile again.</summary>
        UseDefault
    }

    /// <summary>
    /// The Performance Mode settings editor: every limit, for the default profile or for chosen accounts.
    /// It edits a copy; the caller reads <see cref="Outcome"/> and <see cref="Settings"/> after it closes.
    /// </summary>
    public partial class PerformanceSettingsDialog : Window
    {
        // In the order of the Priority list.
        private static readonly ProcessPriorityClass[] Priorities =
        {
            ProcessPriorityClass.Idle,
            ProcessPriorityClass.BelowNormal,
            ProcessPriorityClass.Normal,
            ProcessPriorityClass.AboveNormal,
            ProcessPriorityClass.High
        };

        public PerformanceEditOutcome Outcome { get; private set; } = PerformanceEditOutcome.Cancelled;
        public PerformanceSettings Settings { get; private set; }

        private readonly int CoreCount = Math.Min(Environment.ProcessorCount, 64);
        private ulong CoreMask; // one bit per core (bit 0 = core 0)
        private DateTime CoresClosed = DateTime.MinValue;

        /// <param name="Heading">What kind of settings these are ("Default settings").</param>
        /// <param name="Editing">Names what is being edited, shown under the heading.</param>
        /// <param name="Initial">Values to start from.</param>
        /// <param name="CanUseDefault">Show the button that sends the chosen accounts back to the default settings.</param>
        public PerformanceSettingsDialog(string Heading, string Editing, PerformanceSettings Initial, bool CanUseDefault)
        {
            InitializeComponent();

            HeadingText.Text = Heading;
            EditingText.Text = Editing ?? string.Empty;
            EditingText.ToolTip = Editing;

            UseDefaultButton.Visibility = CanUseDefault ? Visibility.Visible : Visibility.Collapsed;

            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 24); // the cards scroll on a small screen

            DimWhenDisabled(CapNumber, TrimNumber, RestartNumber, FpsNumber, CoresButton, SizeRow, TextureQualityBox);

            Fill(Initial ?? new PerformanceSettings());

            Loaded += (s, e) => { (double Above, double Below) = Screen(); MaxHeight = Math.Max(360, Below - Above - 24); }; // the screen it opened on can be a smaller one

            SizeChanged += (s, e) =>
            {
                if (!IsLoaded) return;

                // Stays in the middle when the options fold out, but never with its buttons or heading past the edge of the screen
                (double Above, double Below) = Screen();
                Top = Math.Max(Above, Math.Min(Top - (e.NewSize.Height - e.PreviousSize.Height) / 2, Below - e.NewSize.Height));
            };
        }

        /// <summary>The top and bottom of what can be used of the screen this window is on, in the window's own units.</summary>
        private (double Above, double Below) Screen()
        {
            Win32.Area Free = PerformanceLimiter.WorkArea(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            double Scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY;

            return (Free.Top / Scale, Free.Bottom / Scale);
        }

        /// <summary>The cores to show as chosen: the saved ones, also while the limit is off, so turning it on again brings them back. All of them when none of this PC's were ever chosen.</summary>
        internal static ulong StartingCores(ulong Saved, ulong All) => (Saved & All) == 0 ? All : Saved & All;

        private ulong AllCores => CoreCount >= 64 ? ulong.MaxValue : (1UL << CoreCount) - 1;

        private void Fill(PerformanceSettings Source)
        {
            int PriorityIndex = Array.IndexOf(Priorities, Source.Priority);

            PriorityBox.SelectedIndex = PriorityIndex < 0 ? 2 : PriorityIndex;

            CapBox.IsChecked = Source.CpuCapEnabled;
            CapNumber.Value = Source.CpuCapPercent;
            PowerBox.SelectedIndex = Source.EfficiencyMode ? 1 : Source.FullSpeed ? 2 : 0;
            CoresBox.IsChecked = Source.LimitCores;

            CoreMask = StartingCores(Source.CoreMask, AllCores);
            ShowCores();

            TrimBox.IsChecked = Source.TrimRam;
            TrimNumber.Value = Source.TrimIntervalSeconds;
            MemoryPriorityBox.IsChecked = Source.LowMemoryPriority;
            RestartBox.IsChecked = Source.RestartOnHighRam;
            RestartNumber.Value = Source.RestartRamMB;

            DiskBox.IsChecked = Source.LowIoPriority;
            GpuBox.SelectedIndex = Math.Max(0, Math.Min(3, (int)Source.GpuPriority - 1));

            MinimizeBox.IsChecked = Source.MinimizeWindow;
            SizeBox.SelectedIndex = (int)Source.WindowSize;
            WidthNumber.Value = Source.WindowWidth;
            HeightNumber.Value = Source.WindowHeight;
            MuteBox.IsChecked = Source.Mute;

            LowGraphicsBox.IsChecked = Source.LowGraphicsOnLaunch;
            FpsBox.IsChecked = Source.FpsCapOnLaunch;
            FpsNumber.Value = Source.FpsCap;

            AntiAliasingBox.IsChecked = Source.DisableAntiAliasing;
            TexturesBox.IsChecked = Source.LowerTextureQuality;
            TextureQualityBox.SelectedIndex = Math.Max(0, Math.Min(3, Source.TextureQuality));
            GrassBox.IsChecked = Source.RemoveGrass;
            LightingBox.IsChecked = Source.PauseLightingUpdates;
            ApiBox.SelectedIndex = (int)Source.GraphicsApi;

            PauseBox.IsChecked = Source.PauseWhileFocused;
            DelayNumber.Value = Source.ApplyDelaySeconds;

            CountMore(Source);
        }

        private void MoreToggle_Click(object sender, RoutedEventArgs e) => CountMore(Read());

        /// <summary>Says how many of the folded options differ from the recommended values, so none of them does something unseen.</summary>
        private void CountMore(PerformanceSettings Now)
        {
            PerformanceSettings Usual = new PerformanceSettings();

            int Changed = new[]
            {
                Now.Priority != Usual.Priority, Now.EfficiencyMode != Usual.EfficiencyMode || Now.FullSpeed != Usual.FullSpeed, Now.LimitCores != Usual.LimitCores,
                Now.LowMemoryPriority != Usual.LowMemoryPriority, Now.RestartOnHighRam != Usual.RestartOnHighRam,
                Now.LowIoPriority != Usual.LowIoPriority, Now.GpuPriority != Usual.GpuPriority, Now.PauseWhileFocused != Usual.PauseWhileFocused, Now.ApplyDelaySeconds != Usual.ApplyDelaySeconds,
                Now.WindowSize != Usual.WindowSize,
                Now.DisableAntiAliasing != Usual.DisableAntiAliasing, Now.LowerTextureQuality != Usual.LowerTextureQuality || (Now.LowerTextureQuality && Now.TextureQuality != Usual.TextureQuality), Now.RemoveGrass != Usual.RemoveGrass,
                Now.PauseLightingUpdates != Usual.PauseLightingUpdates, Now.GraphicsApi != Usual.GraphicsApi
            }.Count(Each => Each);

            MoreToggle.Content = Changed == 0 ? "More options" : $"More options ({Changed} changed from the recommended values)";
        }

        private PerformanceSettings Read()
        {
            PerformanceSettings Edited = new PerformanceSettings
            {
                Priority = Priorities[Math.Max(0, PriorityBox.SelectedIndex)],
                CpuCapEnabled = CapBox.IsChecked == true,
                CpuCapPercent = (int)CapNumber.Value,
                EfficiencyMode = PowerBox.SelectedIndex == 1,
                FullSpeed = PowerBox.SelectedIndex == 2,
                LimitCores = CoresBox.IsChecked == true && CoreMask != 0, // no cores chosen would leave nothing to run on
                CoreMask = CoreMask,
                TrimRam = TrimBox.IsChecked == true,
                TrimIntervalSeconds = (int)TrimNumber.Value,
                LowMemoryPriority = MemoryPriorityBox.IsChecked == true,
                RestartOnHighRam = RestartBox.IsChecked == true,
                RestartRamMB = (int)RestartNumber.Value,
                LowIoPriority = DiskBox.IsChecked == true,
                GpuPriority = (GpuPriorityLevel)(Math.Max(0, GpuBox.SelectedIndex) + 1),
                MinimizeWindow = MinimizeBox.IsChecked == true,
                WindowSize = (PerformanceWindowSize)Math.Max(0, SizeBox.SelectedIndex),
                WindowWidth = (int)WidthNumber.Value,
                WindowHeight = (int)HeightNumber.Value,
                Mute = MuteBox.IsChecked == true,
                LowGraphicsOnLaunch = LowGraphicsBox.IsChecked == true,
                FpsCapOnLaunch = FpsBox.IsChecked == true,
                FpsCap = (int)FpsNumber.Value,
                DisableAntiAliasing = AntiAliasingBox.IsChecked == true,
                LowerTextureQuality = TexturesBox.IsChecked == true,
                TextureQuality = Math.Max(0, TextureQualityBox.SelectedIndex),
                RemoveGrass = GrassBox.IsChecked == true,
                PauseLightingUpdates = LightingBox.IsChecked == true,
                GraphicsApi = (RobloxGraphicsApi)Math.Max(0, ApiBox.SelectedIndex),
                PauseWhileFocused = PauseBox.IsChecked == true,
                ApplyDelaySeconds = (int)DelayNumber.Value
            };

            Edited.Sanitize();

            return Edited;
        }

        private void SizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SizeRow == null) return; // raised while the window is still being built

            SizeRow.Visibility = SizeBox.SelectedIndex == (int)PerformanceWindowSize.Custom ? Visibility.Visible : Visibility.Collapsed;
        }

        // The theme leaves the text of a disabled box at full brightness, which makes it look editable.
        private static void DimWhenDisabled(params UIElement[] Controls)
        {
            foreach (UIElement Control in Controls)
            {
                Control.IsEnabledChanged += (s, e) => ((UIElement)s).Opacity = (bool)e.NewValue ? 1 : 0.4;
                Control.Opacity = Control.IsEnabled ? 1 : 0.4;
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            Settings = Read();
            Outcome = PerformanceEditOutcome.Saved;

            DialogResult = true;
        }

        private void UseDefault_Click(object sender, RoutedEventArgs e)
        {
            Outcome = PerformanceEditOutcome.UseDefault;

            DialogResult = true;
        }

        private void Recommended_Click(object sender, RoutedEventArgs e) => Fill(new PerformanceSettings());

        #region Cores

        private void ShowCores()
        {
            ulong Chosen = CoreMask & AllCores;
            int Count = 0;

            for (int Core = 0; Core < CoreCount; Core++)
                if ((Chosen & (1UL << Core)) != 0) Count++;

            if (Count == CoreCount) { CoresSummary.Text = "All cores"; return; }
            if (Count == 0) { CoresSummary.Text = "No cores chosen"; return; }

            // Runs of neighbouring cores collapse into ranges: 0-3, 6, 8-11
            List<string> Ranges = new List<string>();

            for (int Core = 0; Core < CoreCount; Core++)
            {
                if ((Chosen & (1UL << Core)) == 0) continue;

                int First = Core;

                while (Core + 1 < CoreCount && (Chosen & (1UL << (Core + 1))) != 0) Core++;

                Ranges.Add(First == Core ? First.ToString() : $"{First}-{Core}");
            }

            CoresSummary.Text = $"{(Count == 1 ? "Core" : "Cores")} {string.Join(", ", Ranges)}  ({Count} of {CoreCount})";
        }

        private void CoresButton_Click(object sender, RoutedEventArgs e)
        {
            // A click on the bar while the list is open closes the list first; don't reopen it straight away.
            if ((DateTime.UtcNow - CoresClosed).TotalMilliseconds < 250) return;

            if (CoresGrid.Children.Count == 0)
                for (int Core = 0; Core < CoreCount; Core++)
                {
                    CheckBox Box = new CheckBox { Content = $"Core {Core}", Tag = Core, MinWidth = 0 };

                    Box.Click += Core_Click;

                    CoresGrid.Children.Add(Box);
                }

            foreach (CheckBox Box in CoresGrid.Children)
                Box.IsChecked = (CoreMask & (1UL << (int)Box.Tag)) != 0;

            AllCoresBox.IsChecked = (CoreMask & AllCores) == AllCores;

            CoresPanel.Width = Math.Max(340, CoresButton.ActualWidth);
            CoresPopup.IsOpen = true;
        }

        private void CoresPopup_Closed(object sender, EventArgs e) => CoresClosed = DateTime.UtcNow;

        private void Core_Click(object sender, RoutedEventArgs e)
        {
            CheckBox Box = (CheckBox)sender;
            ulong Bit = 1UL << (int)Box.Tag;

            if (Box.IsChecked == true) CoreMask |= Bit;
            else CoreMask &= ~Bit;

            AllCoresBox.IsChecked = (CoreMask & AllCores) == AllCores;

            ShowCores();
        }

        // "All cores" ticks or clears every core.
        private void AllCores_Click(object sender, RoutedEventArgs e)
        {
            bool Chosen = AllCoresBox.IsChecked == true;

            CoreMask = Chosen ? AllCores : 0;

            foreach (CheckBox Box in CoresGrid.Children)
                Box.IsChecked = Chosen;

            ShowCores();
        }

        #endregion
    }
}
