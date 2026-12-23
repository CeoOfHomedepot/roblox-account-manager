using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    // The Output tab: what scripts log, and their errors, filtered by the kinds that are ticked. None ticked shows everything.
    public partial class ControlPage
    {
        private HashSet<OutputKind> ShownKinds = new HashSet<OutputKind>();
        private long ShownErrors = -1;
        private DateTime FilterClosed;

        private bool Shows(OutputLine Line) => ShownKinds.Count == 0 || ShownKinds.Contains(Line.Kind);

        private ScrollViewer FindOutputScroller() => OutputScroller ?? (OutputScroller = Ui.Descendants<ScrollViewer>(OutputList).FirstOrDefault());

        private void Output_Changed(object sender, NotifyCollectionChangedEventArgs e)
        {
            ShowOutputHint();

            if (e.Action != NotifyCollectionChangedAction.Add && e.Action != NotifyCollectionChangedAction.Move) return;

            ScrollViewer Scroller = FindOutputScroller(); // null until the Output tab has been opened

            // Follow new lines only while the view is already at the bottom, so reading older lines is not interrupted.
            if (Scroller != null && Scroller.VerticalOffset >= Scroller.ScrollableHeight - 24)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Scroller.ScrollToEnd));
        }

        private void ShowOutputHint()
        {
            OutputHint.Visibility = NexusServer.Output.Any(Shows) ? Visibility.Collapsed : Visibility.Visible;
            OutputHint.Text = ShownKinds.Count == 0 ? "Nothing logged yet. Lines your scripts log through Nexus appear here, and their errors." : "Nothing of what is ticked in the filter.";
        }

        #region The filter

        private void OutputFilter_Click(object sender, RoutedEventArgs e)
        {
            // A click on the button while the list is open closes the list first; don't open it again straight away
            if ((DateTime.UtcNow - FilterClosed).TotalMilliseconds >= 250) OutputFilterPopup.IsOpen = true;
        }

        private void OutputFilterPopup_Closed(object sender, EventArgs e) => FilterClosed = DateTime.UtcNow;

        private void OutputKind_Changed(object sender, RoutedEventArgs e)
        {
            (CheckBox Box, OutputKind Kind)[] Boxes = { (ShowInformationBox, OutputKind.Information), (ShowWarningsBox, OutputKind.Warning), (ShowErrorsBox, OutputKind.Error) };

            ShownKinds = Boxes.Where(Each => Each.Box.IsChecked == true).Select(Each => Each.Kind).ToHashSet();
            OutputFilterText.Text = ShownKinds.Count == 0 ? "Filter" : string.Join(", ", Boxes.Where(Each => Each.Box.IsChecked == true).Select(Each => (string)Each.Box.Content));

            FilterOutput();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FindOutputScroller()?.ScrollToEnd()));
        }

        private void FilterOutput()
        {
            CollectionViewSource.GetDefaultView(NexusServer.Output).Filter = ShownKinds.Count == 0 ? null : Each => Shows((OutputLine)Each);
            ShowOutputHint();
        }

        #endregion

        #region Errors

        // Every second while the tab is open. Does nothing while there is no new error.
        private void RefreshErrors(bool Always = false)
        {
            long Version = NexusServer.ErrorsVersion;

            if (!Always && Version == ShownErrors) return;

            ShownErrors = Version;

            Dictionary<long, ScriptError> Errors = NexusServer.Errors().ToDictionary(Each => Each.Number);

            foreach (OutputLine Each in NexusServer.Output)
                if (Each.Error != null && Errors.TryGetValue(Each.Error.Number, out ScriptError Now)) Each.Error = Now;

            ShowError();
        }

        private void OutputList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            OutputLine Moving = NexusServer.MovingLine;

            if (Moving == null || !e.RemovedItems.Contains(Moving)) { ShowError(); return; }

            // It happened again and went to the end: it stays selected, and what is read about it stays open
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (OutputList.Items.Contains(Moving) && !OutputList.SelectedItems.Contains(Moving)) OutputList.SelectedItems.Add(Moving);

                ShowError();
            }));
        }

        // Under the list, while one error is selected: where it happened, how often, and what called it
        private void ShowError()
        {
            ScriptError Error = OutputList.SelectedItems.Count == 1 ? ((OutputLine)OutputList.SelectedItem).Error : null;

            ErrorDetails.Visibility = Error == null ? Visibility.Collapsed : Visibility.Visible;

            if (Error == null) return;

            // Apart from what the script sent, which could look like this
            ErrorWhere.Text = HiddenNames.Hide(string.Join(", ", Error.Accounts.Select(Each => $"{Each.Account.Username} ×{Each.Count:N0}")) + Environment.NewLine + $"First at {Error.First:d MMM HH:mm:ss}, last at {Error.Last:d MMM HH:mm:ss}");

            string Trace = HiddenNames.Hide(Error.Trace ?? "");

            ErrorText.Visibility = Trace.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (ErrorText.Text != Trace) ErrorText.Text = Trace; // or what is marked in it would be lost each second
        }

        #endregion

        private void ClearOutput_Click(object sender, RoutedEventArgs e) => NexusServer.ClearOutput();

        private void CopyOutput_Click(object sender, RoutedEventArgs e) => CopyLines(NexusServer.Output.Where(Shows));

        private void CopyOutputLines_Click(object sender, RoutedEventArgs e)
        {
            // SelectedItems is in click order; copy the lines in the order they were logged.
            HashSet<OutputLine> Picked = OutputList.SelectedItems.Cast<OutputLine>().ToHashSet();

            CopyLines(NexusServer.Output.Where(Picked.Contains));
        }

        private static void CopyLines(IEnumerable<OutputLine> Lines) =>
            Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, Lines.Select(Each => string.IsNullOrEmpty(Each.Error?.Trace) ? Each.Text : Each.Text + Environment.NewLine + Each.Error.Trace))));
    }
}
