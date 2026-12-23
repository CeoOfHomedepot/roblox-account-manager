using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    // The Errors view of the Output tab: what went wrong in the scripts of all accounts, each error once.
    public partial class ControlPage
    {
        private readonly ObservableCollection<ErrorRow> ErrorRows = new ObservableCollection<ErrorRow>();
        private long ShownErrors = -1;

        // Changed in place, so the one that is read stays selected while it keeps happening
        public sealed class ErrorRow : INotifyPropertyChanged
        {
            private ScriptError _Error;

            public event PropertyChangedEventHandler PropertyChanged;

            public ScriptError Error { get => _Error; set { _Error = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); } }

            public string FirstLine => Error.Text.Split('\n')[0].TrimEnd();
            public string Times => Error.Count.ToString("N0");
            public string Where => Error.Accounts.Count == 1 ? Error.Accounts[0].Account.ShownName : $"{Error.Accounts.Count} accounts";
            public string Last => Error.Last.ToString(Error.Last.Date == DateTime.Today ? "HH:mm:ss" : "d MMM HH:mm");
        }

        // Every second while the page is open. Does nothing while there is no new error.
        private void RefreshErrors(bool Always = false)
        {
            long Version = NexusServer.ErrorsVersion;

            if (!Always && Version == ShownErrors) return;

            ShownErrors = Version;

            List<ScriptError> Errors = NexusServer.Errors();

            ErrorsView.ItemsSource ??= ErrorRows;
            ErrorsTab.Header = Errors.Count == 0 ? "Errors" : $"Errors ({Errors.Count})";
            ErrorsHint.Visibility = Errors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ErrorsView.Visibility = Errors.Count == 0 ? Visibility.Hidden : Visibility.Visible;

            for (int i = 0; i < Errors.Count; i++)
            {
                int At = i;

                while (At < ErrorRows.Count && ErrorRows[At].Error.Number != Errors[i].Number) At++;

                if (At == ErrorRows.Count) ErrorRows.Insert(i, new ErrorRow { Error = Errors[i] });
                else
                {
                    if (At != i) ErrorRows.Move(At, i);

                    ErrorRows[i].Error = Errors[i];
                }
            }

            while (ErrorRows.Count > Errors.Count) ErrorRows.RemoveAt(ErrorRows.Count - 1);

            ShowError();
        }

        private void ErrorsView_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowError();

        private void ShowError()
        {
            ErrorRow Row = ErrorsView.SelectedItem as ErrorRow;
            string Text = Row == null ? "" : HiddenNames.Hide(Describe(Row.Error));

            ErrorDetails.Visibility = Row == null ? Visibility.Collapsed : Visibility.Visible;

            if (ErrorText.Text != Text) ErrorText.Text = Text; // or what is marked in it would be lost each second
        }

        private static string Describe(ScriptError Error)
        {
            string Text = Error.Text;

            if (!string.IsNullOrEmpty(Error.Trace)) Text += Environment.NewLine + Environment.NewLine + Error.Trace;

            return Text + Environment.NewLine + Environment.NewLine + string.Join(", ", Error.Accounts.Select(Each => $"{Each.Account.Username} {Each.Count:N0}×")) + Environment.NewLine + $"First at {Error.First:d MMM HH:mm:ss}, last at {Error.Last:d MMM HH:mm:ss}";
        }

        private void ClearErrors_Click(object sender, RoutedEventArgs e)
        {
            NexusServer.ClearErrors();
            RefreshErrors();
        }

        private void CopyErrors_Click(object sender, RoutedEventArgs e)
        {
            List<ScriptError> Which = ErrorsView.SelectedItem is ErrorRow Row ? new List<ScriptError> { Row.Error } : NexusServer.Errors();

            if (Which.Count > 0) Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine + Environment.NewLine + "----" + Environment.NewLine + Environment.NewLine, Which.Select(Describe))));
        }
    }
}
