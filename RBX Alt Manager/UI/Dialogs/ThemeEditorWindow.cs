using RBX_Alt_Manager.UI.Theming;
using System;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The advanced theme editor: a list of every customizable part of the interface on the left, and that part's settings on the right.
    /// It stays open beside the main window, which shows each change as it is made.
    /// </summary>
    public sealed class ThemeEditorWindow : Window
    {
        private static ThemeEditorWindow Current;

        private readonly ListBox Parts = new ListBox { BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, Padding = new Thickness(0) };
        private readonly StackPanel Pane = new StackPanel();
        private readonly TextBlock Heading = new TextBlock(), About = new TextBlock(), Editing = new TextBlock();

        /// <summary>
        /// Opens the editor, or brings it forward if it is already open. <paramref name="Part"/> is the key of the part
        /// to show (see <see cref="ThemeComponent"/>), or null for the "Whole app" page; an open editor stays on its page unless one is given.
        /// </summary>
        public static void Open(Window Owner, string Part = null)
        {
            if (Current != null)
            {
                if (Current.WindowState == WindowState.Minimized) Current.WindowState = WindowState.Normal;

                if (Part != null) Current.Select(Part);

                Current.Activate();

                return;
            }

            Current = new ThemeEditorWindow { Owner = Owner };
            Current.Select(Part);
            Current.Show();
        }

        private void Select(string Part)
        {
            foreach (ListBoxItem Item in Parts.Items)
                if ((Item.Tag as ThemeComponent)?.Key == Part)
                {
                    Parts.SelectedItem = Item;
                    return;
                }
        }

        private static Style Shared(string Key) => (Style)Application.Current.FindResource(Key);

        private ThemeEditorWindow()
        {
            Title = "Customize theme";
            Width = 840;
            Height = 660;
            MinWidth = 680;
            MinHeight = 420;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Icon = Ui.AppIcon;

            Grid Root = new Grid { Margin = new Thickness(20, 16, 8, 16) };

            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(226) });
            Root.ColumnDefinitions.Add(new ColumnDefinition());

            // Left: what can be customized.
            DockPanel Left = new DockPanel { Margin = new Thickness(0, 0, 16, 0) };

            Editing.Style = Shared("Hint");
            Editing.Margin = new Thickness(2, 0, 0, 10);
            DockPanel.SetDock(Editing, Dock.Top);
            Left.Children.Add(Editing);

            Button ResetAll = new Button { Content = "Reset the whole theme", Style = Shared("WideButton"), Margin = new Thickness(0, 10, 0, 0), ToolTip = "Remove every customization and go back to the plain Windows look" };

            ResetAll.Click += (s, e) => ResetEverything();
            DockPanel.SetDock(ResetAll, Dock.Bottom);
            Left.Children.Add(ResetAll);

            Parts.Items.Add(new ListBoxItem { Content = "Whole app", Tag = null });

            foreach (ThemeComponent Part in ThemeComponent.All)
                Parts.Items.Add(new ListBoxItem { Content = Part.Title, Tag = Part });

            Parts.ItemContainerStyle = Shared("MenuRow");
            Parts.SelectionChanged += (s, e) => ShowPart();

            Left.Children.Add(new Border { Style = Shared("Card"), Padding = new Thickness(4), Child = Parts });

            Root.Children.Add(Left);

            // Right: the chosen part's settings.
            StackPanel Right = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };

            Heading.Style = Shared("SubtitleTextBlockStyle");
            About.Style = Shared("Hint");
            About.Margin = new Thickness(0, 4, 0, 12);

            Right.Children.Add(Heading);
            Right.Children.Add(About);
            Right.Children.Add(new Border { Style = Shared("Card"), Padding = new Thickness(16, 6, 16, 6), Child = Pane });

            Button Reset = new Button { Content = "Reset this part", Margin = new Thickness(0, 12, 0, 0), ToolTip = "Remove the customizations on this page only" };

            Reset.Click += (s, e) => ResetPart();
            Right.Children.Add(Reset);

            ScrollViewer Scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Right };

            Grid.SetColumn(Scroller, 1);
            Root.Children.Add(Scroller);

            Content = Root;

            ThemeStore.Switched += ShowPart;
            ThemeStore.ListChanged += ShowName;

            Closed += (s, e) =>
            {
                ThemeStore.Switched -= ShowPart;
                ThemeStore.ListChanged -= ShowName;
                ThemeStore.Flush();

                Current = null;
            };

            Parts.SelectedIndex = 0;

            ShowName();
        }

        private void ShowName() => Editing.Text = ThemeStore.Current.BuiltIn ? $"{ThemeStore.Current.Name} is a built-in theme. Your first change makes an editable copy of it." : $"Editing \"{ThemeStore.Current.Name}\"";

        private void ShowPart()
        {
            ThemeComponent Part = (Parts.SelectedItem as ListBoxItem)?.Tag as ThemeComponent;

            Pane.Children.Clear();

            if (Part == null)
            {
                Heading.Text = "Whole app";
                About.Text = "Settings that apply everywhere. The parts in the list can each be given their own colours, pictures and fonts on top of these.";

                ThemeForms.BuildGeneral(Pane);
            }
            else
            {
                Heading.Text = Part.Title;
                About.Text = Part.About;

                ThemeForms.BuildComponent(Pane, Part);
            }

            ShowName();
        }

        /// <summary>
        /// A built-in theme is never changed (the first change makes a copy), so it is always as it came and has nothing to reset.
        /// Resetting through <see cref="ThemeStore.Editable"/> would only make a pointless "(custom)" copy of it.
        /// </summary>
        private static bool NothingToReset()
        {
            if (!ThemeStore.Current.BuiltIn) return false;

            MessageBox.Show($"{ThemeStore.Current.Name} is a built-in theme. It is always as it came, so there is nothing to reset.", "Customize theme", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return true;
        }

        // The "Whole app" settings, mode (light/dark) included, back to the plain Windows look: the default theme's.
        private static void ResetGeneral(ThemeDefinition Theme)
        {
            Theme.Base = AppTheme.SavedMode;
            Theme.Accent = Theme.FontFamily = null;
            Theme.CornerRadius = null;
            Theme.Scale = 1;
        }

        private void ResetPart()
        {
            if (NothingToReset()) return;

            ThemeDefinition Theme = ThemeStore.Editable();

            if ((Parts.SelectedItem as ListBoxItem)?.Tag is ThemeComponent Part) Theme.Components.Remove(Part.Key);
            else ResetGeneral(Theme);

            ThemeStore.Touch();

            ShowPart();
        }

        private void ResetEverything()
        {
            if (NothingToReset()) return;

            if (MessageBox.Show("Remove every customization from this theme, light/dark included?\n\nThis cannot be undone.", "Customize theme", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != RBX_Alt_Manager.DialogResult.Yes) return;

            ThemeDefinition Theme = ThemeStore.Editable();

            Theme.Components.Clear();
            ResetGeneral(Theme);

            ThemeStore.Touch();

            ShowPart();
        }
    }
}
