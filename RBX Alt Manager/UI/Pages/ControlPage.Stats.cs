using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace RBX_Alt_Manager.UI
{
    // The Stats tab: what scripts show with Nexus:SetStat, a row for each account, and one number of it over the last hour.
    public partial class ControlPage
    {
        private const int MaxStatColumns = 20;

        private readonly ObservableCollection<StatRow> StatRows = new ObservableCollection<StatRow>();
        private List<string> StatColumns = new List<string>(), StatChoices = new List<string>();
        private long ShownStats = -1;
        private bool FillingStats;

        public sealed class StatRow
        {
            public ControlledAccount Account { get; init; }
            public string[] Cells { get; init; }
        }

        // Every second while the tab is open. Does nothing while no figure changed.
        private void RefreshStats(bool Always = false)
        {
            long Version = NexusServer.StatsVersion;

            if (!Always && Version == ShownStats) return;

            ShownStats = Version;

            StatTable Table = NexusServer.StatsNow();
            List<string> Names = Table.Names.Take(MaxStatColumns).ToList(), Numbers = Table.Names.Where(Table.Numbers.Contains).ToList();

            if (!Names.SequenceEqual(StatColumns))
            {
                StatColumns = Names;

                GridView View = (GridView)StatsView.View;

                while (View.Columns.Count > 1) View.Columns.RemoveAt(1);

                for (int i = 0; i < Names.Count; i++)
                    View.Columns.Add(new GridViewColumn { Header = new TextBlock { Text = Names[i] }, Width = 100, CellTemplate = StatCell(i) });
            }

            FillingStats = true;

            ControlledAccount Picked = (StatsView.SelectedItem as StatRow)?.Account;

            for (int i = 0; i < Table.Rows.Count; i++)
            {
                StatRow Fresh = new StatRow { Account = Table.Rows[i].Account, Cells = Table.Rows[i].Cells };

                if (i >= StatRows.Count) StatRows.Add(Fresh);
                else if (StatRows[i].Account != Fresh.Account || !StatRows[i].Cells.SequenceEqual(Fresh.Cells)) StatRows[i] = Fresh;
            }

            while (StatRows.Count > Table.Rows.Count) StatRows.RemoveAt(StatRows.Count - 1);

            if (Picked != null) StatsView.SelectedItem = StatRows.FirstOrDefault(Each => Each.Account == Picked);

            if (!Numbers.SequenceEqual(StatChoices))
            {
                string Chosen = StatChoice.SelectedItem as string;

                StatChoices = Numbers;
                StatChoice.ItemsSource = Numbers;
                StatChoice.SelectedItem = Chosen != null && Numbers.Contains(Chosen) ? Chosen : Numbers.FirstOrDefault();
            }

            FillingStats = false;

            StatsHint.Visibility = StatRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            GraphCard.Visibility = Numbers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            DrawStat();
        }

        private static DataTemplate StatCell(int Index)
        {
            FrameworkElementFactory Text = new FrameworkElementFactory(typeof(TextBlock));
            Binding Cell = new Binding($"Cells[{Index}]") { Converter = HideNamesConverter.Instance };

            Text.SetBinding(TextBlock.TextProperty, Cell);
            Text.SetBinding(ToolTipProperty, Cell);
            Text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);

            return new DataTemplate { VisualTree = Text };
        }

        // The picked account's number, or without one that of all connected accounts together
        private void DrawStat()
        {
            if (!(StatChoice.SelectedItem is string Name)) return;

            ControlledAccount Of = (StatsView.SelectedItem as StatRow)?.Account;
            float[] Points = NexusServer.StatHistory(Of, Name, out double Now);

            Graph.Show(Points, Now);

            int First = Array.FindIndex(Points, Each => !float.IsNaN(Each));
            string Change = "";

            if (First >= 0 && !double.IsNaN(Now))
            {
                double More = Now - Points[First];
                int Minutes = (Points.Length - First) * NexusServer.StatSampleSeconds / 60;

                if (Minutes > 0) Change = $"  ·  {(More < 0 ? "" : "+")}{NexusServer.StatText(More)} in {Minutes} min";
            }

            GraphTitle.Text = Of?.ShownName ?? "All connected accounts together";
            GraphNow.Text = double.IsNaN(Now) ? "Nobody has it right now" : NexusServer.StatText(Now) + Change;
        }

        private void StatChoice_Changed(object sender, SelectionChangedEventArgs e) { if (!FillingStats) DrawStat(); }

        private void StatsView_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!FillingStats) DrawStat(); }

        private void ShowAllStats_Click(object sender, RoutedEventArgs e) => StatsView.SelectedItem = null;

        private void ClearStats_Click(object sender, RoutedEventArgs e)
        {
            NexusServer.ClearStats();
            RefreshStats();
        }
    }
}
