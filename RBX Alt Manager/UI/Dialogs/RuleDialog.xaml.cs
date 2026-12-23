using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Makes or changes one rule of the Stats tab.</summary>
    public partial class RuleDialog : Window
    {
        private readonly bool On, Ready;

        /// <summary>The rule as it was when Save was pressed.</summary>
        internal Rule Made { get; private set; }

        internal RuleDialog(Rule Now, List<ControlPage.SettingScope> Scopes)
        {
            InitializeComponent();

            List<string> Scripts = NexusServer.Library.Saved();

            Now ??= new Rule();
            On = Now.On;

            if (Now.Script != null && !Scripts.Contains(Now.Script)) Scripts.Insert(0, Now.Script); // deleted meanwhile
            if (!Scopes.Exists(Each => Each.Key == Now.For)) Scopes = Scopes.Append(new ControlPage.SettingScope(Now.For, null, "One that is not here now")).ToList();

            Stat.ItemsSource = NexusServer.StatsNow(0, null).Names.Take(200).ToList();
            Stat.Text = Now.Stat ?? (Stat.Items.Count > 0 ? (string)Stat.Items[0] : "");
            When.SelectedIndex = (int)Now.When;
            Value.Text = Now.When is RuleWhen.Above or RuleWhen.Below ? Now.Number?.ToString("0.##########", CultureInfo.CurrentCulture) ?? "" : Now.Value ?? "";
            Minutes.Value = Now.Minutes;
            For.ItemsSource = Scopes;
            For.SelectedItem = Scopes.Find(Each => Each.Key == Now.For);
            Then.SelectedIndex = (int)Now.Then;
            Script.ItemsSource = Scripts;
            Script.SelectedItem = Now.Script ?? Scripts.FirstOrDefault();

            Ready = true;
            Show(Read());

            Loaded += (s, e) => Stat.Focus();
        }

        private Rule Read()
        {
            RuleWhen Chosen = (RuleWhen)When.SelectedIndex;
            string Typed = Value.Text.Trim();

            if (Chosen is RuleWhen.Above or RuleWhen.Below)
                Typed = double.TryParse(Typed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out double Number) ? Number.ToString("R", CultureInfo.InvariantCulture) : null;

            return new Rule
            {
                On = On,
                Stat = NexusServer.CleanText(Stat.Text, 40), // as the figures' names are
                When = Chosen,
                Value = Chosen is RuleWhen.NotRisen or RuleWhen.NotChanged ? null : Typed,
                Minutes = (int)Minutes.Value,
                For = (For.SelectedItem as ControlPage.SettingScope)?.Key,
                Then = (RuleThen)Then.SelectedIndex,
                Script = Then.SelectedIndex == (int)RuleThen.Run ? Script.SelectedItem as string : null
            };
        }

        private void Changed(object sender, RoutedEventArgs e) { if (Ready) Show(Read()); }
        private void Minutes_Changed(object sender, EventArgs e) { if (Ready) Show(Read()); }

        private void Show(Rule Now)
        {
            string Problem = Now.Problem();

            ValueRow.Visibility = Now.Timed ? Visibility.Collapsed : Visibility.Visible;
            ValueLabel.Text = Now.When == RuleWhen.Is ? "This" : "This number";
            MinutesRow.Visibility = Now.Timed ? Visibility.Visible : Visibility.Collapsed;
            ScriptRow.Visibility = Now.Then == RuleThen.Run ? Visibility.Visible : Visibility.Collapsed;

            Accept.IsEnabled = Problem == null;
            Summary.Text = Problem ?? HiddenNames.Hide($"When {Now.Condition}, {Now.Action}.") + (Now.Timed && Now.Then == RuleThen.Relaunch ? " It counts from when the account connects." : "");
        }

        private void Accept_Click(object sender, RoutedEventArgs e)
        {
            Accept.Focus(); // a number that is still being typed counts once its box is left

            Rule Now = Read();

            if (Now.Problem() != null) return;

            Made = Now;
            DialogResult = true;
        }
    }
}
