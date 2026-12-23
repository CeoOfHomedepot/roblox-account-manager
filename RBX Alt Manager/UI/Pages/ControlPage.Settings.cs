using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    // The Control tab's script settings: what scripts listed with Nexus:Settings, set for everyone, a group or one account.
    public partial class ControlPage
    {
        internal sealed record SettingScope(string Key, string Group, string Title)
        {
            public override string ToString() => Title;
        }

        private long ShownSettings = -1;
        private string ShownScopes;
        private bool FillingSettings;

        // Every second while the tab is open. Does nothing while no list, value, account or group changed.
        private void RefreshSettings(bool Always = false)
        {
            long Version = ScriptSettings.Changes;
            List<SettingScope> Scopes = SettingScopes();
            string ScopeText = string.Join("\n", Scopes);

            if (!Always && Version == ShownSettings && ScopeText == ShownScopes) return;
            if (!Always && SettingsHost.IsKeyboardFocusWithin && Version == ShownSettings) return; // typing: the accounts can wait

            ShownSettings = Version;
            ShownScopes = ScopeText;

            List<string> Scripts = ScriptSettings.Names();

            SettingsPart.Visibility = Scripts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            FillingSettings = true;

            string Script = SettingsScript.SelectedItem as string, Scope = (SettingsFor.SelectedItem as SettingScope)?.Key;

            SettingsScript.ItemTemplate ??= OptionTemplate();
            SettingsScript.ItemsSource = Scripts;
            SettingsScript.SelectedItem = Scripts.Contains(Script) ? Script : Scripts.FirstOrDefault();
            SettingsFor.ItemsSource = Scopes;
            SettingsFor.SelectedItem = Scopes.Find(Each => Each.Key == Scope) ?? Scopes[0];

            FillingSettings = false;

            ShowScriptSettings();
        }

        private static List<SettingScope> SettingScopes()
        {
            List<SettingScope> Scopes = new List<SettingScope> { new SettingScope(ScriptSettings.Everyone, null, "Every account") };
            ControlledAccount[] Accounts = NexusServer.Everyone();

            Scopes.AddRange(Accounts.Select(Each => Each.LinkedAccount?.Group).Where(Each => !string.IsNullOrEmpty(Each)).Distinct().OrderBy(Each => Each)
                .Select(Each => new SettingScope(ScriptSettings.OfGroup(Each), null, "Group " + GroupTitleConverter.Title(Each))));
            Scopes.AddRange(Accounts.Select(Each => new SettingScope(ScriptSettings.OfAccount(Each), Each.LinkedAccount?.Group, Each.ShownName)));

            return Scopes;
        }

        private void SettingsChoice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!FillingSettings) ShowScriptSettings();
        }

        private void ShowScriptSettings()
        {
            SettingsHost.Children.Clear();

            if (SettingsScript.SelectedItem is not string Script || SettingsFor.SelectedItem is not SettingScope Scope) return;

            foreach ((ScriptSetting Setting, JValue Value, string From) in ScriptSettings.Of(Script, Scope.Key, Scope.Group))
            {
                DockPanel Row = new DockPanel { Style = (Style)FindResource("SettingRow") };
                Button Reset = new Button { Content = "Reset", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = From == Scope.Key ? Visibility.Visible : Visibility.Hidden };

                Reset.Click += (s, e) => SetSetting(Script, Scope, Setting, null);
                System.Windows.Automation.AutomationProperties.SetName(Reset, $"Reset {HiddenNames.Hide(Setting.Text)}");

                FrameworkElement Editor = SettingEditor(Setting, Value, To => SetSetting(Script, Scope, Setting, To));

                Editor.VerticalAlignment = VerticalAlignment.Center;
                System.Windows.Automation.AutomationProperties.SetName(Editor, HiddenNames.Hide(Setting.Text));

                DockPanel.SetDock(Reset, Dock.Right);
                DockPanel.SetDock(Editor, Dock.Right);
                Row.Children.Add(Reset);
                Row.Children.Add(Editor);

                string Source = From == null ? "The script's default" : From == Scope.Key ? null : From == ScriptSettings.Everyone ? "Set for every account" : "Set for its group";
                StackPanel Words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4) };

                Words.Children.Add(new TextBlock { Text = HiddenNames.Hide(Setting.Text), Style = (Style)FindResource("FieldLabel"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = HiddenNames.Hide(Setting.Text) });
                if (Source != null) Words.Children.Add(new TextBlock { Text = Source, Style = (Style)FindResource("Hint") });

                Row.Children.Add(Words);
                SettingsHost.Children.Add(Row);
            }
        }

        private void SetSetting(string Script, SettingScope Scope, ScriptSetting Setting, JToken Value)
        {
            ScriptSettings.Set(Script, Scope.Key, Setting.Name, Value);

            // Later: this comes from a control that is about to be made again
            Dispatcher.BeginInvoke(new Action(() => RefreshSettings()));
        }

        private static FrameworkElement SettingEditor(ScriptSetting Setting, JValue Value, Action<JToken> Set)
        {
            if (Setting.Default.Type == JTokenType.Boolean)
            {
                CheckBox Box = new CheckBox { IsChecked = (bool)Value, MinWidth = 0 };

                Box.Checked += (s, e) => Set(true);
                Box.Unchecked += (s, e) => Set(false);

                return Box;
            }

            if (Setting.Options != null)
            {
                ComboBox List = new ComboBox { ItemsSource = Setting.Options, SelectedItem = (string)Value, ItemTemplate = OptionTemplate(), MinWidth = 130, MaxWidth = 240 };

                List.SelectionChanged += (s, e) => { if (List.SelectedItem is string Picked) Set(Picked); };

                return List;
            }

            if (Setting.Default.Type == JTokenType.String)
            {
                TextBox Box = new TextBox { Text = (string)Value, Width = 200, MaxLength = ScriptSettings.MaxText };

                void Done() { if (Box.Text != (string)Value) Set(Box.Text); }

                Box.LostKeyboardFocus += (s, e) => Done();
                Box.KeyDown += (s, e) => { if (e.Key == Key.Enter) Done(); };

                return Box;
            }

            decimal Step = (decimal)Math.Min(Setting.Step, ScriptSettings.MaxNumber), Now = (decimal)(double)Value;
            NumberBox Number = new NumberBox { Minimum = (decimal)(Setting.Min ?? -ScriptSettings.MaxNumber), Maximum = (decimal)(Setting.Max ?? ScriptSettings.MaxNumber), Decimals = Math.Min(10, Math.Max(Places(Step), Math.Max(Places(Now), Places((decimal)(double)Setting.Default)))), Increment = Step, Value = Now, MinWidth = 110 };

            Number.ValueChanged += (s, e) => Set((double)Number.Value);

            return Number;
        }

        // How many digits a number has after the point
        private static int Places(decimal Number) => (Number / 1.0000000000000000000000000000m).Scale;

        private void RemoveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsScript.SelectedItem is not string Script || MessageBox.Show($"Forget the settings of {HiddenNames.Hide(Script)} for every account? The script goes back to its defaults the next time it starts.", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            ScriptSettings.Remove(Script);
            RefreshSettings();
        }
    }
}
