using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The rules of the Stats tab: each can be switched, changed and deleted. What is done here is saved at once.</summary>
    public partial class RulesDialog : Window
    {
        private readonly List<ControlPage.SettingScope> Scopes;

        internal RulesDialog(List<ControlPage.SettingScope> Scopes)
        {
            InitializeComponent();

            this.Scopes = Scopes;
            Fill();
        }

        private void Fill()
        {
            List<Rule> All = Rules.Now();

            Rows.Children.Clear();
            Empty.Visibility = All.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Add.IsEnabled = All.Count < Rules.Most;

            foreach (Rule Each in All)
            {
                DockPanel Row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
                string Whom = Scopes.Find(One => One.Key == Each.For)?.Title ?? "An account or group that is not here now";
                StackPanel Words = new StackPanel();

                Words.Children.Add(new TextBlock { Text = HiddenNames.Hide($"When {Each.Condition}, {Each.Action}"), TextWrapping = TextWrapping.Wrap });
                Words.Children.Add(new TextBlock { Text = Whom, Style = (Style)FindResource("Hint") });

                CheckBox On = new CheckBox { Content = Words, IsChecked = Each.On, MinWidth = 0, VerticalContentAlignment = VerticalAlignment.Center };
                Button Change = RowButton("\uE70F", "Change"), Delete = RowButton("\uE74D", "Delete");

                System.Windows.Automation.AutomationProperties.SetName(On, HiddenNames.Hide($"When {Each.Condition}, {Each.Action}"));
                On.Checked += (s, e) => Rules.Switch(Each, true);
                On.Unchecked += (s, e) => Rules.Switch(Each, false);
                Change.Click += (s, e) => Edit(Each);
                Delete.Click += (s, e) => { Rules.Replace(Each, null); Fill(); };

                DockPanel.SetDock(Delete, Dock.Right);
                DockPanel.SetDock(Change, Dock.Right);
                Row.Children.Add(Delete);
                Row.Children.Add(Change);
                Row.Children.Add(On);
                Rows.Children.Add(Row);
            }
        }

        private Button RowButton(string Glyph, string Name)
        {
            Button Made = new Button { Content = Glyph, ToolTip = Name, Style = (Style)FindResource("IconButton"), VerticalAlignment = VerticalAlignment.Center };

            System.Windows.Automation.AutomationProperties.SetName(Made, Name);

            return Made;
        }

        private void Add_Click(object sender, RoutedEventArgs e) => Edit(null);

        private void Edit(Rule Which)
        {
            RuleDialog Dialog = new RuleDialog(Which, Scopes) { Owner = this };

            if (Dialog.ShowDialog() != true) return;

            Rules.Replace(Which, Dialog.Made);
            Fill();
        }
    }
}
