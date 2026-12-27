using RBX_Alt_Manager.Classes;
using System;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The welcome beside the account list: the three steps with the finished ones ticked off, and what to do for the next.</summary>
    public partial class WelcomeCard : UserControl
    {
        /// <summary>Add another account was pressed.</summary>
        internal event Action Adding;

        public WelcomeCard()
        {
            InitializeComponent();

            DoneBadge.Show(false, true);
        }

        /// <param name="Picked">How many accounts are selected.</param>
        /// <param name="SignedOut">None of those is signed in.</param>
        /// <param name="Starting">Accounts are being launched right now.</param>
        internal void Show(WelcomeStep Step, int Picked, bool SignedOut, bool Starting)
        {
            StepsPanel.Visibility = Step == WelcomeStep.Done ? Visibility.Collapsed : Visibility.Visible;
            DonePanel.Visibility = Step == WelcomeStep.Done ? Visibility.Visible : Visibility.Collapsed;

            bool First = Step == WelcomeStep.AddAccount || Step == WelcomeStep.SignIn;

            Mark(AddBadge, AddTitle, AddHint, First, !First);
            Mark(GameBadge, GameTitle, GameHint, Step == WelcomeStep.ChooseGame, Step == WelcomeStep.Join);
            Mark(JoinBadge, JoinTitle, JoinHint, Step == WelcomeStep.Join, false);

            AddTitle.Text = Step == WelcomeStep.SignIn ? "Sign in" : "Add an account";
            AddHint.Text = Step == WelcomeStep.SignIn ? "Not signed in yet. Press Sign in to all, above the list." : "Press Add account at the top and sign in to Roblox.";
            JoinTitle.Text = Starting ? "Starting Roblox" : Picked > 1 ? "Press Launch" : "Press Join"; // what the button says then
            JoinHint.Text = Starting ? "This can take a moment, longer when Roblox has an update."
                : Picked == 0 ? "Click an account in the list to select it, then press Join."
                : SignedOut ? "What you selected is not signed in yet. Press Sign in to all, above the list."
                : Picked == 1 ? "Your account is selected. Join opens Roblox in the game."
                : "Your accounts are selected. They open one after another.";
        }

        private static void Mark(StepBadge Badge, TextBlock Title, UIElement Hint, bool Current, bool Done)
        {
            Badge.Show(Current, Done);
            Hint.Visibility = Current ? Visibility.Visible : Visibility.Collapsed;

            Title.FontWeight = Current ? FontWeights.SemiBold : FontWeights.Normal;
            Title.SetResourceReference(TextBlock.ForegroundProperty, Current ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        }

        private void Popular_Click(object sender, RoutedEventArgs e) => ((ServersPage)MainWindow.Instance.ShowPage(AppPage.Servers)).PickGame();

        private void Another_Click(object sender, RoutedEventArgs e) => Adding?.Invoke();

        private void Close_Click(object sender, RoutedEventArgs e) => Welcome.Close();
    }
}
