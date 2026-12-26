using RBX_Alt_Manager.Classes;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Password, email, PIN, privacy and friend tools for one account.</summary>
    public partial class AccountUtilitiesDialog : Window
    {
        private const string Caption = "Account Utilities";

        private readonly Account Target;

        private AccountUtilitiesDialog(Account Target)
        {
            this.Target = Target;

            InitializeComponent();

            Heading.Text = AccountManager.DisplayName(Target); // the alias or a masked name while usernames are hidden

            Loaded += async (s, e) => await ShowJoinPrivacy();
        }

        /// <summary>Opens the tools for the account that is selected in the list.</summary>
        public static void ShowFor(Window Owner)
        {
            Account Selected = AccountManager.PickedAccount;

            if (Selected == null)
            {
                Say("Select a single account first.");
                return;
            }

            new AccountUtilitiesDialog(Selected) { Owner = Owner }.ShowDialog();
        }

        private static void Say(string Text, MessageBoxIcon Icon = MessageBoxIcon.Information) => MessageBox.Show(Text, Caption, MessageBoxButtons.OK, Icon);

        // Roblox can take a few seconds to answer; the request runs off the interface thread so the window stays responsive.
        private async Task<bool> Run(Func<bool> Work)
        {
            Root.IsEnabled = false;

            try { return await Task.Run(Work); }
            catch (Exception x)
            {
                Say(x.Message, MessageBoxIcon.Error);

                return false;
            }
            finally { Root.IsEnabled = true; }
        }

        private bool ShowingCurrent; // the app is showing the account's setting, nobody picked it

        // The menu starts on what the account has now; when Roblox can't say, nothing is selected.
        private async Task ShowJoinPrivacy()
        {
            WhoFollow.IsEnabled = false;

            try { SelectJoinPrivacy((await Task.Run(() => Target.NeedsLogin ? null : JoinPrivacy.Read(Target)))?.Join ?? -1); }
            catch (Exception x) { Program.Logger.Warn($"Could not read who can join {Target.Username}: {x.Message}"); }
            finally { WhoFollow.IsEnabled = true; }
        }

        private void SelectJoinPrivacy(int Choice)
        {
            ShowingCurrent = true;

            try { WhoFollow.SelectedIndex = Choice; }
            finally { ShowingCurrent = false; }
        }

        private async void WhoFollow_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int Choice = WhoFollow.SelectedIndex, Now = -1;

            if (Choice < 0 || !IsLoaded || ShowingCurrent) return;

            await Run(() => { Now = Target.SetFollowPrivacy(Choice); return true; });

            SelectJoinPrivacy(Now); // what the account really has, so a refused choice does not stay selected
        }

        private async void SignOut_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to sign out of all other sessions?", Caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == RBX_Alt_Manager.DialogResult.Yes)
                await Run(() => Target.EndOtherSessions()); // says itself how it went
        }

        private async void Unlock_Click(object sender, RoutedEventArgs e)
        {
            string Entered = Pin.Text;

            await Run(() => Target.OpenSettings(Entered));
        }

        private void Pin_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            foreach (char Typed in e.Text)
                if (!char.IsDigit(Typed)) e.Handled = true;
        }

        private void Pin_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Unlock_Click(sender, e);
        }

        private async void ChangePassword_Click(object sender, RoutedEventArgs e)
        {
            string Current = CurrentPassword.Password, New = NewPassword.Password;

            await Run(() => Target.ReplacePassword(Current, New));
        }

        private async void ChangeEmail_Click(object sender, RoutedEventArgs e)
        {
            string Current = CurrentPassword.Password, NewEmail = Email.Text.Trim();

            await Run(() => Target.ReplaceEmail(Current, NewEmail));
        }

        private async void Block_Click(object sender, RoutedEventArgs e)
        {
            if (!(OtherUser.Text.Trim() is { Length: > 0 } Name)) return;

            string Done = null, Reason = null;

            await Run(() =>
            {
                try { Done = Target.SwitchBlock(Name) ? "Blocked" : "Unblocked"; }
                catch (Exception x) { Reason = x.Message; } // shown below, instead of in a box of its own

                return Done != null;
            });

            if (Done != null) Say($"{Done} {Name}");
            else Say($"Failed to block {Name}\n\n{Reason}", MessageBoxIcon.Error);
        }

        private async void AddFriend_Click(object sender, RoutedEventArgs e)
        {
            if (!(OtherUser.Text.Trim() is { Length: > 0 } Name)) return;

            if (await Run(() => Target.Befriend(Name))) Say($"Friend request sent to {Name}");
            else Say($"Could not send a friend request to {Name}", MessageBoxIcon.Error);
        }

        private async void SetDisplayName_Click(object sender, RoutedEventArgs e)
        {
            if (!(DisplayName.Text.Trim() is { Length: > 0 } New)) return;

            if (await Run(() => { Target.ChangeDisplayName(New); return true; }))
                Say($"Successfully set {AccountManager.DisplayName(Target)}'s Display Name to {New}");
        }
    }
}
