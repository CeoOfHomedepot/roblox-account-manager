using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The Performance page's "Tuning and savings" tab: automatic tuning, and measuring what Performance Mode saves.</summary>
    public partial class TuningView : UserControl
    {
        private readonly DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private CancellationTokenSource Measuring;
        private DateTime Began;
        private int RefreshPending;

        public TuningView()
        {
            InitializeComponent();

            MeasureHint.Text = $"Takes about {Math.Round(SavingsTest.TotalSeconds / 60.0)} minutes. It measures your running accounts with their limits, takes the limits off for a moment, and measures again. FPS caps and lower graphics are set when Roblox starts, so what those save comes on top.";

            Clock.Tick += (s, e) => MeasureBar.Value = Math.Min(100, (DateTime.UtcNow - Began).TotalSeconds * 100 / SavingsTest.TotalSeconds);

            Loaded += (s, e) =>
            {
                PerformanceManager.Updated += QueueRefresh;
                PerformanceManager.Changed += QueueRefresh;

                ShowTuning();
                Show(PerformanceManager.Store?.LastSavings is Savings Last && Last.Pc == RoomTuning.ThisPc() ? Last : null); // not another PC's, from a backup
            };

            Unloaded += (s, e) =>
            {
                PerformanceManager.Updated -= QueueRefresh;
                PerformanceManager.Changed -= QueueRefresh;
            };
        }

        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref RefreshPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RefreshPending, 0);

                if (IsLoaded) ShowTuning();
            });
        }

        private void ShowTuning()
        {
            PerformanceStore Store = PerformanceManager.Store;
            bool On = Store?.AutoTune == true;
            (double Processor, double Card) = PerformanceManager.TuneLoad;

            TuneBox.IsChecked = On;
            TuneText.Text = !On ? "Off."
                : Store.MainUserID == null && !PerformanceManager.TuneWatching ? "On, but no account is marked as the main account. Mark one in the Accounts page's sidebar."
                : !PerformanceManager.TuneWatching ? "On. It starts once the main account and a background account have been playing for a minute."
                : PerformanceManager.TuneStep == 0 ? $"On. There is room, so nothing is held back. Processor {Processor:0}%, graphics card {Card:0}%."
                : $"On. Your PC is full, so background accounts are held back: step {PerformanceManager.TuneStep} of {AutoTune.Steps}. Processor {Processor:0}%, graphics card {Card:0}%.";
        }

        private void Tune_Click(object sender, RoutedEventArgs e)
        {
            if (PerformanceManager.Store == null) return;

            PerformanceManager.Store.AutoTune = TuneBox.IsChecked == true;
            PerformanceManager.SettingsChanged();
        }

        private void Stop_Click(object sender, RoutedEventArgs e) => Measuring?.Cancel();

        private async void Measure_Click(object sender, RoutedEventArgs e)
        {
            if (Measuring != null) return;

            using CancellationTokenSource Mine = Measuring = new CancellationTokenSource();

            Began = DateTime.UtcNow;
            MeasureBar.Value = 0;
            MeasureBar.Visibility = StopButton.Visibility = Visibility.Visible;
            ErrorText.Visibility = Visibility.Collapsed;
            MeasureButton.IsEnabled = false;
            Clock.Start();

            string Wrong = null;

            try { Show(await Task.Run(() => SavingsTest.Run(Text => Ui.Post(() => { if (Measuring == Mine) MeasureText.Text = Text; }), Mine.Token))); }
            catch (OperationCanceledException) { Wrong = "Stopped. The limits are back on."; }
            catch (InvalidOperationException x) { Wrong = x.Message; }
            catch (Exception x) { Program.Logger.Error($"Measuring Performance Mode failed: {x}"); Wrong = $"It did not work: {x.Message}"; }
            finally
            {
                Measuring = null;
                Clock.Stop();
                MeasureBar.Visibility = StopButton.Visibility = Visibility.Collapsed;
                MeasureText.Text = string.Empty;
                MeasureButton.IsEnabled = true;
            }

            ErrorText.Text = Wrong ?? string.Empty;
            ErrorText.Visibility = Wrong == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Show(Savings Found)
        {
            ResultPanel.Visibility = Found == null ? Visibility.Collapsed : Visibility.Visible;

            if (Found == null) return;

            static string Saved(double With, double Without, Func<double, string> Format, double Notable) =>
                Without - With >= Notable ? $"{Format(Without - With)} saved ({(Without - With) / Without:0%})" : With - Without >= Notable ? $"{Format(With - Without)} more with limits" : "no real difference";

            static string Percent(double Of) => $"{Of:0.0}%";
            static string Memory(double Of) => Of >= 1024 ? $"{Of / 1024:0.0} GB" : $"{Of:0} MB";

            List<object> Rows = new List<object>
            {
                new { Name = "Processor", Without = Percent(Found.ProcessorWithout) + " without", With = Percent(Found.ProcessorWith) + " with", Saved = Saved(Found.ProcessorWith, Found.ProcessorWithout, Percent, 0.3) },
                new { Name = "RAM", Without = Memory(Found.RamWithout) + " without", With = Memory(Found.RamWith) + " with", Saved = Saved(Found.RamWith, Found.RamWithout, Memory, 50) }
            };

            if (Found.CardWith is double With && Found.CardWithout is double Without)
                Rows.Add(new { Name = "Graphics card", Without = Percent(Without) + " without", With = Percent(With) + " with", Saved = Saved(With, Without, Percent, 1) });

            ResultTitle.Text = $"{Found.Accounts} account{(Found.Accounts == 1 ? "" : "s")} together, measured {Found.At.ToLocalTime():g}";
            ResultList.ItemsSource = Rows;
        }
    }
}
