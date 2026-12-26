using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Shows and edits an account's custom fields.</summary>
    public partial class AccountFieldsDialog : Window
    {
        private sealed class FieldRow
        {
            /// <summary>What is in its two boxes.</summary>
            public string TypedName { get; set; }
            public string TypedValue { get; set; }

            /// <summary>What is stored on the account for this row; null for a row that has not been saved yet.</summary>
            public string SavedName, SavedValue;

            public bool IsNew;
        }

        private readonly Account Viewing;
        private readonly ObservableCollection<FieldRow> Rows = new ObservableCollection<FieldRow>();

        private AccountFieldsDialog(Account Viewing)
        {
            this.Viewing = Viewing;

            InitializeComponent();

            Heading.Text = "Fields of " + AccountManager.DisplayName(Viewing); // masked while usernames are hidden

            foreach (KeyValuePair<string, string> Field in Viewing.SavedValues)
                Rows.Add(new FieldRow { TypedName = Field.Key, TypedValue = Field.Value, SavedName = Field.Key, SavedValue = Field.Value });

            FieldList.ItemsSource = Rows;

            ShowEmptyHint();
        }

        public static void ShowFor(Account Viewing, Window Owner)
        {
            if (Viewing != null) new AccountFieldsDialog(Viewing) { Owner = Owner }.ShowDialog();
        }

        private void ShowEmptyHint() => EmptyHint.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void Save(FieldRow Row)
        {
            string Name = Row?.TypedName?.Trim();

            if (string.IsNullOrEmpty(Name)) return;

            string Value = Row.TypedValue ?? string.Empty;

            if (Row.SavedName == Name && Row.SavedValue == Value) return;

            if (Row.SavedName != null && Row.SavedName != Name) Viewing.RemoveField(Row.SavedName); // renamed

            Viewing.SetField(Name, Value);

            Row.SavedName = Name;
            Row.SavedValue = Value;

            Status.Text = "Saved " + Name;
        }

        private void Box_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Save((sender as FrameworkElement)?.DataContext as FieldRow);

        private void Box_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            Save((sender as FrameworkElement)?.DataContext as FieldRow);

            (sender as TextBox)?.SelectAll();
        }

        // A row made by "Add field" starts with the cursor in its name box.
        private void NameBox_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox Box && Box.DataContext is FieldRow Row && Row.IsNew)
            {
                Row.IsNew = false;

                Box.Focus();
            }
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            Rows.Add(new FieldRow { TypedName = string.Empty, TypedValue = string.Empty, IsNew = true });

            ShowEmptyHint();
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is FieldRow Row)) return;

            if (Row.SavedName != null)
            {
                Viewing.RemoveField(Row.SavedName);

                Status.Text = "Deleted " + Row.SavedName;
            }

            Rows.Remove(Row);

            ShowEmptyHint();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);

            foreach (FieldRow Row in Rows) Save(Row); // whatever was typed last may still have the cursor in it
        }
    }
}
