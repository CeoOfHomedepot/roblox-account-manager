using RBX_Alt_Manager.Classes;
using System;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The update log: every published version, newest first, with what was added or changed in it.
    /// The text of each entry is the release's notes on GitHub, which the release workflow writes from the commits in it.
    /// </summary>
    public partial class UpdateLogDialog : Window
    {
        private static readonly Regex Link = new Regex(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
        private static readonly Regex Emphasis = new Regex(@"(\*\*|__|`)", RegexOptions.Compiled);

        private bool Loading;

        /// <summary>Opens the update log on top of the window in use.</summary>
        public static void Open()
        {
            Window Owner = Ui.ActiveWindow;

            UpdateLogDialog Dialog = new UpdateLogDialog { Owner = Owner };

            if (Owner == null) Dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Dialog.ShowDialog();
        }

        private UpdateLogDialog()
        {
            InitializeComponent();

            Icon = Ui.AppIcon;

            Updater.Changed += OnUpdaterChanged;
            Closed += (s, e) => Updater.Changed -= OnUpdaterChanged;

            Loaded += async (s, e) =>
            {
                Updater.MarkLogSeen();

                ShowState();

                await LoadAsync();
            };
        }

        private void OnUpdaterChanged() => Ui.Post(ShowState);

        // The line under the title and the buttons along the bottom follow the updater.
        private void ShowState()
        {
            Summary.Text = $"You have version {Updater.Display(Updater.CurrentVersion)}" + (Updater.IsTestBuild ? $" (a test build of {Updater.BuildBranch})." : Updater.IsReleaseBuild ? "." : " (a local build).");
            Status.Text = Updater.StatusText;

            bool Working = Updater.State == UpdateState.Checking || Updater.State == UpdateState.Downloading;

            Check.IsEnabled = !Working && !Loading;

            if (Updater.State == UpdateState.Ready) Action.Content = "Restart now";
            else if (Updater.State == UpdateState.Available && Updater.CanInstall) Action.Content = "Install update";
            else Action.Content = null;

            Action.Visibility = Action.Content == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async System.Threading.Tasks.Task LoadAsync()
        {
            if (Loading) return;

            Loading = true;
            ShowState();

            try
            {
                UpdateLog Log = await Updater.GetLogAsync();

                Entries.Children.Clear();

                foreach (ReleaseInfo Release in Log.Releases)
                    Entries.Children.Add(Entry(Release));

                if (Log.Releases.Count == 0)
                {
                    Placeholder.Text = Log.Problem ?? "No updates have been published yet.";
                    Placeholder.Visibility = Visibility.Visible;
                }
                else
                {
                    Placeholder.Visibility = Visibility.Collapsed;

                    if (Log.Problem != null) // showing the saved copy
                        Entries.Children.Insert(0, new TextBlock { Text = Log.Problem + " This is the copy saved last time.", Style = Shared("Hint"), Margin = new Thickness(2, 0, 0, 10) });
                }
            }
            finally
            {
                Loading = false;
                ShowState();
            }
        }

        private async void Check_Click(object sender, RoutedEventArgs e)
        {
            await Updater.CheckAsync(false);
            await LoadAsync();
        }

        private async void Action_Click(object sender, RoutedEventArgs e)
        {
            if (Updater.State == UpdateState.Ready)
            {
                Close();

                Updater.RestartToInstall();
            }
            else
                await Updater.CheckAsync(true);
        }

        #region Building an entry

        private Style Shared(string Key) => (Style)FindResource(Key);

        private Border Entry(ReleaseInfo Release)
        {
            StackPanel Body = new StackPanel();
            DockPanel Heading = new DockPanel();

            string Label = Release.Version == Updater.CurrentVersion ? "Installed" : Release.Version > Updater.CurrentVersion ? "New" : null;

            if (Label != null)
            {
                bool New = Label == "New";

                TextBlock Words = new TextBlock { Text = Label, Style = Shared("CaptionTextBlockStyle") };
                Border Badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1, 7, 2), VerticalAlignment = VerticalAlignment.Center, Child = Words };

                Words.SetResourceReference(TextBlock.ForegroundProperty, New ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
                Badge.SetResourceReference(Border.BackgroundProperty, New ? "AccentFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush");

                DockPanel.SetDock(Badge, Dock.Right);
                Heading.Children.Add(Badge);
            }

            Heading.Children.Add(new TextBlock { Text = "Version " + Updater.Display(Release.Version), Style = Shared("BodyStrongTextBlockStyle") });
            Body.Children.Add(Heading);

            if (Release.Published.Year > 2000)
                Body.Children.Add(new TextBlock { Text = Release.Published.ToString("d MMMM yyyy"), Style = Shared("Hint"), Margin = new Thickness(0, 1, 0, 0) });

            AddNotes(Body, Release.Notes);

            return new Border { Style = Shared("Card"), Padding = new Thickness(16, 12, 16, 14), Margin = new Thickness(0, 0, 0, 10), Child = Body };
        }

        // Release notes are Markdown. Only what the notes actually use is laid out: headings, bullet points and plain lines.
        private void AddNotes(StackPanel Body, string Notes)
        {
            bool Any = false;

            foreach (string Raw in (Notes ?? string.Empty).Split('\n'))
            {
                string Line = Raw.Trim();

                if (Line.Length == 0) continue;

                Any = true;

                if (Line.StartsWith("#"))
                {
                    Body.Children.Add(new TextBlock { Text = Plain(Line.TrimStart('#')), Style = Shared("BodyStrongTextBlockStyle"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
                    continue;
                }

                bool Bullet = Line.Length > 2 && (Line[0] == '-' || Line[0] == '*' || Line[0] == '+') && Line[1] == ' ';

                TextBlock Words = new TextBlock { Text = Plain(Bullet ? Line.Substring(2) : Line), Style = Shared("BodyTextBlockStyle"), TextWrapping = TextWrapping.Wrap };

                if (!Bullet)
                {
                    Words.Margin = new Thickness(0, 8, 0, 0);
                    Body.Children.Add(Words);
                    continue;
                }

                DockPanel Row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                TextBlock Dot = new TextBlock { Text = "•", Style = Shared("BodyTextBlockStyle"), Width = 16 };

                DockPanel.SetDock(Dot, Dock.Left);
                Row.Children.Add(Dot);
                Row.Children.Add(Words);
                Body.Children.Add(Row);
            }

            if (!Any) Body.Children.Add(new TextBlock { Text = "No notes were written for this version.", Style = Shared("Hint"), Margin = new Thickness(0, 8, 0, 0) });
        }

        private static string Plain(string Markdown) => Emphasis.Replace(Link.Replace(Markdown, "$1"), string.Empty).Trim();

        #endregion
    }
}
