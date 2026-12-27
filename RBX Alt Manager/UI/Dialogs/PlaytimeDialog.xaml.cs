using RBX_Alt_Manager.Classes;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>How long accounts played: today, in the last 7 days and in total (Classes.Playtime).</summary>
    public partial class PlaytimeDialog : Window
    {
        private sealed record Row(string Name, string Today, string Week, string Total);

        /// <summary>Chosen: these accounts were selected, so they are all listed. Otherwise only the ones that have played are, or a message says there are none.</summary>
        public static void Open(IEnumerable<Account> Accounts, bool Chosen, Window Owner)
        {
            if (!Playtime.Readable) // asked once: every account below would try to read the file again
            {
                MessageBox.Show(Playtime.Problem, "Playtime", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var Found = Accounts.Select(Each => (Account: Each, Time: Playtime.Of(Each.RobloxId))).Where(Each => Chosen || Each.Time.Total > 0)
                .OrderByDescending(Each => Each.Time.Week).ThenByDescending(Each => Each.Time.Total).ToList();

            string Off = Playtime.On ? null : "Playtime is not being counted: \"Count playtime\" is off in Settings, General.";

            if (Found.Count == 0)
            {
                MessageBox.Show(Playtime.Problem ?? Off ?? "No playtime yet. It is counted while a game is open that was launched from this app.", "Playtime", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            PlaytimeDialog Dialog = new PlaytimeDialog { Owner = Owner };

            Dialog.Note.Text = Playtime.Problem ?? Off ?? "How long each account had a game open that was launched from this app.";

            void Add(string Name, long Today, long Week, long Total) => Dialog.Rows.Items.Add(new Row(Name, Playtime.Format(Today), Playtime.Format(Week), Playtime.Format(Total)));

            if (Found.Count > 1) Add($"All {Found.Count} together", Found.Sum(Each => Each.Time.Today), Found.Sum(Each => Each.Time.Week), Found.Sum(Each => Each.Time.Total));

            foreach (var (Account, Time) in Found) Add(AccountManager.DisplayName(Account), Time.Today, Time.Week, Time.Total);

            Dialog.ShowDialog();
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (!MessageBox.Ask("The playtime of every account starts again from zero, and older copies of it in the app's folder are deleted. Backups keep theirs. This cannot be undone.", "Playtime", "Reset all playtime?", "Reset", "Cancel", MessageBoxIcon.Warning)) return;

            if (!Playtime.Reset())
                MessageBox.Show(Playtime.Problem ?? "Not everything could be reset: Playtime.json or an older copy of it could not be changed. Another program may be using it.", "Playtime", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            Close();
        }

        private PlaytimeDialog()
        {
            InitializeComponent();

            Icon = Ui.AppIcon;
        }
    }
}
