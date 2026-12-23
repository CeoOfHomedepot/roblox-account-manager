using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>"Not saved: your accounts", with why, until it is saved.</summary>
    public partial class SaveBar : UserControl
    {
        private bool PutAway;

        public SaveBar()
        {
            InitializeComponent();

            Loaded += (s, e) => { SaveProblems.Changed -= Refresh; SaveProblems.Changed += Refresh; Refresh(false); };
            Unloaded += (s, e) => SaveProblems.Changed -= Refresh;
        }

        private void Refresh(bool New)
        {
            List<(string What, string Reason, bool CanRetry)> Now = SaveProblems.Now();

            if (New || Now.Count == 0) PutAway = false;

            Visibility = Now.Count > 0 && !PutAway ? Visibility.Visible : Visibility.Collapsed;

            if (Now.Count == 0) return;

            What.Text = $"Not saved: {string.Join(", ", Now.Select(Each => Each.What))}";
            Why.Text = HiddenNames.Hide(string.Join("\n", Now.Select(Each => Each.Reason).Distinct())) + "\nWhat you changed is lost if the app closes before it is saved.";
            RetryButton.Visibility = Now.Exists(Each => Each.CanRetry) ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void Retry_Click(object sender, RoutedEventArgs e)
        {
            RetryButton.IsEnabled = false;

            await SaveProblems.TryAgain();

            RetryButton.IsEnabled = true;
        }

        private void Hide_Click(object sender, RoutedEventArgs e)
        {
            PutAway = true;
            Visibility = Visibility.Collapsed;
        }
    }
}
