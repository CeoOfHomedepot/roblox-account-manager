using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The update log: every published version, newest first, with what was added or changed in it.
    /// The text of each entry is the release's notes on GitHub, which the release workflow writes from the commits in it.
    /// </summary>
    public partial class UpdateLogDialog : Window
    {
        private bool Loading;
        private UpdateLog Shown; // what the cards were made from
        private bool EarlyShown; // with the early version's own card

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
            EarlyAccess.Changed += OnUpdaterChanged;
            Closed += (s, e) => { Updater.Changed -= OnUpdaterChanged; EarlyAccess.Changed -= OnUpdaterChanged; };

            Loaded += async (s, e) =>
            {
                Updater.MarkLogSeen();

                ShowState();

                await LoadAsync();
            };
        }

        private void OnUpdaterChanged() => Ui.Post(() =>
        {
            ShowState();

            if (Shown != null && EarlyShown != (Updater.EarlyLogEntry != null)) ShowEntries(); // early access ended, or came back
        });

        // The line under the title and the buttons along the bottom follow the updater.
        private void ShowState()
        {
            Summary.Text = $"You have version {Updater.Display(Updater.CurrentVersion)}" + (Updater.IsEarlyBuild ? " (early version)." : Updater.IsReleaseBuild ? "." : " (a local build).");
            Status.Text = Updater.StatusText;

            Check.IsEnabled = !Updater.IsWorking && !Loading;

            Action.Content = Updater.NextStepLabel;

            Action.Visibility = Action.Content == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async System.Threading.Tasks.Task LoadAsync()
        {
            if (Loading) return;

            Loading = true;
            ShowState();

            try
            {
                Shown = await Updater.GetLogAsync();

                ShowEntries();
            }
            finally
            {
                Loading = false;
                ShowState();
            }
        }

        private void ShowEntries()
        {
            List<ReleaseInfo> Releases = new List<ReleaseInfo>(Shown.Releases); // a copy: the updater saves its own list
            ReleaseInfo Early = Updater.EarlyLogEntry;

            EarlyShown = Early != null;

            if (EarlyShown) // above the public version it was made after, below a newer one
            {
                int Older = Releases.FindIndex(Each => Each.Version < Early.Version);

                Releases.Insert(Older < 0 ? Releases.Count : Older, Early);
            }

            Entries.Children.Clear();

            foreach (ReleaseInfo Release in Releases)
                Entries.Children.Add(Entry(Release));

            Placeholder.Text = Shown.Problem ?? "No updates have been published yet.";
            Placeholder.Visibility = Releases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (Releases.Count > 0 && Shown.Problem != null)
                Entries.Children.Insert(0, new TextBlock { Text = Shown.Problem + (Shown.Releases.Count > 0 ? " This is the copy saved last time." : string.Empty), Style = Shared("Hint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 10) });
        }

        private async void Check_Click(object sender, RoutedEventArgs e)
        {
            await Updater.CheckAsync(false);
            await LoadAsync();
        }

        private async void Action_Click(object sender, RoutedEventArgs e)
        {
            if (Updater.State == UpdateState.Ready) Close(); // the app restarts

            await Updater.RunNextStepAsync();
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

            Heading.Children.Add(new TextBlock { Text = (Release.IsEarly ? "Early version " : "Version ") + Updater.Display(Release.Version), Style = Shared("BodyStrongTextBlockStyle") });
            Body.Children.Add(Heading);

            List<NoteGroup> Groups = ReleaseNotes.Parse(Release.Notes);
            TextBlock Under = new TextBlock { Style = Shared("Hint"), Margin = new Thickness(0, 1, 0, 0) };

            if (Release.Published.Year > 2000) Under.Inlines.Add(new Run(Release.Published.ToString("d MMMM yyyy")));

            foreach (NoteKind Kind in new[] { NoteKind.Added, NoteKind.Changed, NoteKind.Removed })
                if (ReleaseNotes.Count(Groups, Kind) is int Count && Count > 0)
                {
                    Run Total = new Run($"{Count} {Look(Kind).Word.ToLowerInvariant()}") { FontWeight = FontWeights.SemiBold };

                    Total.SetResourceReference(TextElement.ForegroundProperty, Look(Kind).Brush);

                    if (Under.Inlines.Count > 0) Under.Inlines.Add(new Run("   "));
                    Under.Inlines.Add(Total);
                }

            if (Under.Inlines.Count > 0) Body.Children.Add(Under);

            AddNotes(Body, Groups);

            return new Border { Style = Shared("Card"), Padding = new Thickness(16, 12, 16, 14), Margin = new Thickness(0, 0, 0, 10), Child = Body };
        }

        private static (string Sign, string Word, string Brush) Look(NoteKind Kind) => Kind switch
        {
            NoteKind.Added => ("+", "Added", "SystemFillColorSuccessBrush"),
            NoteKind.Removed => ("\u2212", "Removed", "SystemFillColorCriticalBrush"),
            _ => ("~", "Changed", "SystemFillColorCautionBrush")
        };

        private void AddNotes(StackPanel Body, List<NoteGroup> Groups)
        {
            foreach (NoteGroup Group in Groups)
            {
                if (Group.Title.Length > 0)
                    Body.Children.Add(new TextBlock { Text = Group.Title, Style = Shared("BodyStrongTextBlockStyle"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) });

                foreach (NoteLine Line in Group.Lines) Body.Children.Add(Row(Line));
            }

            if (Groups.Count == 0) Body.Children.Add(new TextBlock { Text = "No notes were written for this version.", Style = Shared("Hint"), Margin = new Thickness(0, 8, 0, 0) });
        }

        // A coloured label (or a dot for a line without a sign), and next to it the name with its description below.
        private DockPanel Row(NoteLine Line)
        {
            DockPanel Row = new DockPanel { Margin = new Thickness(0, Line.Kind == NoteKind.Note ? 6 : 8, 0, 0) };
            FrameworkElement Mark = Line.Kind == NoteKind.Note ? new TextBlock { Text = "\u2022", Style = Shared("BodyTextBlockStyle"), Width = 16 } : Label(Line.Kind);
            StackPanel Words = new StackPanel();

            if (Line.Name.Length > 0)
                Words.Children.Add(new TextBlock { Text = Line.Name, Style = Shared("BodyStrongTextBlockStyle"), TextWrapping = TextWrapping.Wrap });

            if (Line.Text.Length > 0)
                Words.Children.Add(new TextBlock { Text = Line.Text, Style = Shared(Line.Name.Length > 0 ? "Hint" : "BodyTextBlockStyle"), TextWrapping = TextWrapping.Wrap });

            DockPanel.SetDock(Mark, Dock.Left);
            Row.Children.Add(Mark);
            Row.Children.Add(Words);

            return Row;
        }

        private Grid Label(NoteKind Kind)
        {
            (string Sign, string Word, string Brush) = Look(Kind);

            Border Tint = new Border { CornerRadius = new CornerRadius(4), Opacity = 0.16 };
            TextBlock Words = new TextBlock { Text = $"{Sign} {Word}", Style = Shared("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 2) };

            Tint.SetResourceReference(Border.BackgroundProperty, Brush);
            Words.SetResourceReference(TextBlock.ForegroundProperty, Brush);

            return new Grid { Width = 78, Margin = new Thickness(0, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top, Children = { Tint, Words } };
        }

        #endregion
    }
}
