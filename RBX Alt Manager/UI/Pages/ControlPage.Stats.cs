using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace RBX_Alt_Manager.UI
{
    // The Stats tab: what scripts show with Nexus:SetStat, a row for each account, and one number of it over the last hour.
    public partial class ControlPage
    {
        private const double StatWidth = 96;
        private const int MaxStatColumns = 30; // as many as one account can show

        private readonly ObservableCollection<StatRow> StatRows = new ObservableCollection<StatRow>();
        private List<string> StatNames = new List<string>(), StatColumns = new List<string>(), StatChoices = new List<string>();
        private readonly Dictionary<string, double> StatWidths = new Dictionary<string, double>(); // of the columns the user made wider or narrower
        private string WantedStat; // what the user picked for the graph, also while no account has it
        private long ShownStats = -1;
        private bool FillingStats;

        // Changed in place while its figures do, so it stays selected and keeps the keyboard
        public sealed class StatRow : INotifyPropertyChanged
        {
            private string[] _Cells;

            public event PropertyChangedEventHandler PropertyChanged;

            public ControlledAccount Account { get; init; }
            public string[] Cells { get => _Cells; set { _Cells = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cells))); } }
        }

        // Every second while the tab is open. Does nothing while no figure changed.
        private void RefreshStats(bool Always = false)
        {
            long Version = NexusServer.StatsVersion;

            if (!Always && Version == ShownStats) return;

            ShownStats = Version;

            StatTable Table = NexusServer.StatsNow(MaxStatColumns, StatNames);

            StatNames = Table.Names;

            List<string> Names = StatNames.Take(MaxStatColumns).ToList(), Numbers = StatNames.Where(Table.Numbers.Contains).ToList();

            if (!Names.SequenceEqual(StatColumns))
            {
                GridViewColumnCollection Columns = ((GridView)StatsView.View).Columns; // the first is the account

                for (int i = 0; i < StatColumns.Count; i++)
                    if (Columns[i + 1].Width != StatWidth) StatWidths[StatColumns[i]] = Columns[i + 1].Width;
                    else StatWidths.Remove(StatColumns[i]);

                while (Columns.Count > Names.Count + 1) Columns.RemoveAt(Columns.Count - 1);

                for (int i = 0; i < Names.Count; i++)
                {
                    if (i < StatColumns.Count && Names[i] == StatColumns[i]) continue;

                    if (i + 1 == Columns.Count) Columns.Add(new GridViewColumn { CellTemplate = StatCell(i) });

                    Columns[i + 1].Header = StatHeader(Names[i]);
                    Columns[i + 1].Width = StatWidths.TryGetValue(Names[i], out double Width) ? Width : StatWidth;
                }

                StatColumns = Names;
            }

            FillingStats = true;

            ControlledAccount Picked = (StatsView.SelectedItem as StatRow)?.Account;

            for (int i = 0; i < Table.Rows.Count; i++)
            {
                StatRow Fresh = new StatRow { Account = Table.Rows[i].Account, Cells = Table.Rows[i].Cells };

                if (i >= StatRows.Count) StatRows.Add(Fresh);
                else if (StatRows[i].Account != Fresh.Account) StatRows[i] = Fresh;
                else if (!StatRows[i].Cells.SequenceEqual(Fresh.Cells)) StatRows[i].Cells = Fresh.Cells;
            }

            while (StatRows.Count > Table.Rows.Count) StatRows.RemoveAt(StatRows.Count - 1);

            if (Picked != null) StatsView.SelectedItem = StatRows.FirstOrDefault(Each => Each.Account == Picked);

            if (!Numbers.SequenceEqual(StatChoices))
            {
                string Chosen = WantedStat != null && Numbers.Contains(WantedStat) ? WantedStat : StatChoice.SelectedItem as string;

                StatChoices = Numbers;
                StatChoice.ItemsSource = Numbers;
                StatChoice.SelectedItem = Chosen != null && Numbers.Contains(Chosen) ? Chosen : Numbers.FirstOrDefault();
            }

            FillingStats = false;

            StatsHint.Visibility = StatRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            GraphCard.Visibility = Numbers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            DrawStat();
        }

        // Usernames were hidden or shown again: they can be in the name of a figure too
        private void RefreshStatNames()
        {
            for (int i = 0; i < StatColumns.Count; i++) ((GridView)StatsView.View).Columns[i + 1].Header = StatHeader(StatColumns[i]);

            FillingStats = true;
            object Chosen = StatChoice.SelectedItem;

            StatChoice.SelectedItem = null; // or it would keep showing the name as it was
            StatChoice.Items.Refresh();
            StatChoice.SelectedItem = Chosen;
            FillingStats = false;
        }

        private static TextBlock StatHeader(string Name) => new TextBlock { Text = HiddenNames.Hide(Name), ClipToBounds = true };

        private static DataTemplate StatCell(int Index)
        {
            FrameworkElementFactory Text = new FrameworkElementFactory(typeof(TextBlock));
            Binding Cell = new Binding($"Cells[{Index}]") { Converter = HideNamesConverter.Instance };

            Text.SetBinding(TextBlock.TextProperty, Cell);
            Text.SetBinding(ToolTipProperty, Cell);
            Text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            Text.SetValue(ClipToBoundsProperty, true); // letters with piles of marks on them would be drawn over the other rows

            return new DataTemplate { VisualTree = Text };
        }

        // The picked account's number, or without one that of all connected accounts together
        private void DrawStat()
        {
            if (!(StatChoice.SelectedItem is string Name)) return;

            ControlledAccount Of = (StatsView.SelectedItem as StatRow)?.Account;
            double[] Points = NexusServer.StatHistory(Of, Name, out double Now);

            Graph.Show(Points, Now);

            int First = Array.FindIndex(Points, Each => !double.IsNaN(Each));
            string Change = "";

            if (First >= 0 && !double.IsNaN(Now))
            {
                double More = Now - Points[First];
                int Minutes = (Points.Length - First) * NexusServer.StatSampleSeconds / 60;

                if (Minutes > 0 && double.IsFinite(More)) Change = $"  ·  {(More < 0 ? "" : "+")}{NexusServer.StatText(More)} in {Minutes} min";
            }

            GraphTitle.Text = Of?.ShownName ?? "All connected accounts together";
            GraphNow.Text = double.IsNaN(Now) ? (Of != null ? "It does not have this right now" : "Nobody has it right now") : NexusServer.StatText(Now) + Change;
        }

        private void StatChoice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (FillingStats) return;

            WantedStat = StatChoice.SelectedItem as string;

            DrawStat();
        }

        private void StatsView_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!FillingStats) DrawStat(); }

        private void ShowAllStats_Click(object sender, RoutedEventArgs e) => StatsView.SelectedItem = null;

        private void Rules_Click(object sender, RoutedEventArgs e) => new RulesDialog(SettingScopes()) { Owner = Window.GetWindow(this) }.ShowDialog();

        private void ClearStats_Click(object sender, RoutedEventArgs e)
        {
            NexusServer.ClearStats();
            RefreshStats();
        }
    }
}
