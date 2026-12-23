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
        private List<SettingScope> ShownScopes = new List<SettingScope>();
        private bool FillingSettings; // values are being shown, not set
        private readonly List<ShownSetting> SettingRows = new List<ShownSetting>();
        private (string Script, string Scope) SettingRowsOf;

        // Show: puts a value in the row. Busy: a list is open there, or something is typed that is not set yet
        private sealed record ShownSetting(ScriptSetting Setting, Action<JValue, string> Show, Func<bool> Busy);

        // Every second while the tab is open. Does nothing while no list, value, account or group changed.
        private void RefreshSettings(bool Always = false)
        {
            long Version = ScriptSettings.Changes;
            List<SettingScope> Scopes = SettingScopes();

            if (!Always && Version == ShownSettings && Scopes.SequenceEqual(ShownScopes)) return;
            if (!Always && (SettingsScript.IsDropDownOpen || SettingsFor.IsDropDownOpen || SettingRows.Exists(Each => Each.Busy()))) return; // looked at again when that is done: it would be cut off, and what is typed so far set

            ShownSettings = Version;
            ShownScopes = Scopes;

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

            ShowScriptSettings(Always);
        }

        private static List<SettingScope> SettingScopes()
        {
            List<SettingScope> Scopes = ScriptSettings.SharedScopes().Select(Each => new SettingScope(Each.Key, null, Each.Title)).ToList();

            Scopes.AddRange(NexusServer.Everyone().Select(Each => new SettingScope(ScriptSettings.OfAccount(Each), Each.LinkedAccount?.Group, Each.ShownName)));

            return Scopes;
        }

        private void SettingsChoice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!FillingSettings) ShowScriptSettings(true);
        }

        private void ShowScriptSettings(bool Anew)
        {
            string Script = SettingsScript.SelectedItem as string;
            SettingScope Scope = SettingsFor.SelectedItem as SettingScope;
            List<(ScriptSetting Setting, JValue Value, string From)> Now = Script == null || Scope == null ? new List<(ScriptSetting, JValue, string)>() : ScriptSettings.Of(Script, Scope.Key, Scope.Group);

            // The same rows stay: made again, the box or button that is just being used would be gone
            if (Anew || SettingRowsOf != (Script, Scope?.Key) || !Now.Select(Each => Each.Setting).SequenceEqual(SettingRows.Select(Each => Each.Setting)))
            {
                SettingRowsOf = (Script, Scope?.Key);
                SettingsHost.Children.Clear();
                SettingRows.Clear();

                foreach ((ScriptSetting Setting, _, _) in Now) AddSettingRow(Script, Scope, Setting);
            }

            FillingSettings = true;

            for (int i = 0; i < Now.Count; i++) SettingRows[i].Show(Now[i].Value, Now[i].From);

            FillingSettings = false;
        }

        private void AddSettingRow(string Script, SettingScope Scope, ScriptSetting Setting)
        {
            DockPanel Row = new DockPanel { Style = (Style)FindResource("SettingRow") };
            Button Reset = new Button { Content = "Reset", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

            Reset.Click += (s, e) => SetSetting(Script, Scope, Setting, null);
            System.Windows.Automation.AutomationProperties.SetName(Reset, $"Reset {HiddenNames.Hide(Setting.Text)}");

            (FrameworkElement Editor, Action<JValue> ShowValue, Func<bool> Busy) = SettingEditor(Setting, To => { if (!FillingSettings) SetSetting(Script, Scope, Setting, To); });

            Editor.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(Editor, HiddenNames.Hide(Setting.Text));

            DockPanel.SetDock(Reset, Dock.Right);
            DockPanel.SetDock(Editor, Dock.Right);
            Row.Children.Add(Reset);
            Row.Children.Add(Editor);

            TextBlock Source = new TextBlock { Style = (Style)FindResource("Hint") };
            StackPanel Words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4) };

            Words.Children.Add(new TextBlock { Text = HiddenNames.Hide(Setting.Text), Style = (Style)FindResource("FieldLabel"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = HiddenNames.Hide(Setting.Text) });
            Words.Children.Add(Source);

            Row.Children.Add(Words);
            SettingsHost.Children.Add(Row);

            SettingRows.Add(new ShownSetting(Setting, (Value, From) =>
            {
                ShowValue(Value);
                Reset.Visibility = From == Scope.Key ? Visibility.Visible : Visibility.Hidden;
                Source.Text = From == null ? "The script's default" : From == ScriptSettings.Everyone ? "Set for every account" : "Set for its group";
                Source.Visibility = From == Scope.Key ? Visibility.Collapsed : Visibility.Visible;
            }, Busy));
        }

        private void SetSetting(string Script, SettingScope Scope, ScriptSetting Setting, JToken Value)
        {
            ScriptSettings.Set(Script, Scope.Key, Setting.Name, Value);

            // Later: this comes from a control that is in the middle of its change
            Dispatcher.BeginInvoke(new Action(() => RefreshSettings()));
        }

        private static (FrameworkElement Editor, Action<JValue> Show, Func<bool> Busy) SettingEditor(ScriptSetting Setting, Action<JToken> Set)
        {
            if (Setting.Default.Type == JTokenType.Boolean)
            {
                CheckBox Box = new CheckBox { MinWidth = 0 };

                Box.Checked += (s, e) => Set(true);
                Box.Unchecked += (s, e) => Set(false);

                return (Box, Value => Box.IsChecked = (bool)Value, () => false);
            }

            if (Setting.Options != null)
            {
                ComboBox List = new ComboBox { ItemsSource = Setting.Options, ItemTemplate = OptionTemplate(), MinWidth = 130, MaxWidth = 240 };

                List.SelectionChanged += (s, e) => { if (List.SelectedItem is string Picked) Set(Picked); };

                return (List, Value => List.SelectedItem = (string)Value, () => List.IsDropDownOpen);
            }

            string Was = null; // the text of the box when nothing is typed

            if (Setting.Default.Type == JTokenType.String)
            {
                TextBox Box = new TextBox { Width = 200, MaxLength = ScriptSettings.MaxText };

                void Done() { if (Box.Text != Was) Set(Was = Box.Text); }

                Box.LostKeyboardFocus += (s, e) => Done();
                Box.KeyDown += (s, e) => { if (e.Key == Key.Enter) Done(); };

                return (Box, Value => { if (Box.Text != (string)Value) Box.Text = (string)Value; Was = Box.Text; }, () => Box.IsKeyboardFocused && Box.Text != Was);
            }

            decimal Step = (decimal)Math.Min(Setting.Step, ScriptSettings.MaxNumber);
            int Least = Math.Max(Places(Step), Places((decimal)(double)Setting.Default));
            NumberBox Number = new NumberBox { Minimum = (decimal)(Setting.Min ?? -ScriptSettings.MaxNumber), Maximum = (decimal)(Setting.Max ?? ScriptSettings.MaxNumber), Increment = Step, MinWidth = 110 };

            Number.ValueChanged += (s, e) => { Was = Number.Text; Set((double)Number.Value); };

            return (Number, Value =>
            {
                decimal Now = (decimal)(double)Value;

                Number.Decimals = Math.Min(10, Math.Max(Least, Places(Now)));
                Number.Value = Now;
                Was = Number.Text;
            }, () => Number.IsKeyboardFocused && Number.Text != Was);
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
