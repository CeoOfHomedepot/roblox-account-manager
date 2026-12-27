using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    // The welcome for somebody new (Classes/Welcome.cs): in place of this page while there is no account, then as a card beside the list.
    // Nothing of it is made for anybody else, and it is let go once it is over.
    public partial class AccountsPage
    {
        private readonly DispatcherTimer WelcomeSettle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) }; // half a place ID is one too
        private WelcomeView WelcomePage;  // both null when there is no welcome
        private WelcomeCard WelcomeSteps;
        private GuideRing Ring;
        private UIElement RingAround;
        private bool WelcomeSelected; // no account is selected for the user any more: it was done once, or there is a choice

        private void InitializeWelcome()
        {
            if (Welcome.Step == WelcomeStep.None) return;

            PageRoot.Children.Add(WelcomePage = new WelcomeView());
            SideCards.Children.Insert(0, WelcomeSteps = new WelcomeCard { Margin = new Thickness(0, 0, 0, 12) });

            WelcomePage.Adding += AddAccount;
            WelcomePage.AskingMore += OpenAddMenu;
            WelcomeSteps.Adding += AddAccount;

            BindingOperations.SetBinding(WelcomePage.AddButton, IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = AddButton }); // off while the sign-in window is being opened

            WelcomeSettle.Tick += (s, e) => { WelcomeSettle.Stop(); ShowWelcome(); };

            ShowWelcome();
        }

        private void WelcomeLoaded()
        {
            if (WelcomePage == null) return;

            Welcome.Changed += ShowWelcome;
            AccountManager.UndoChanged += ShowWelcome;
            AccountManager.Progress.PropertyChanged += WelcomeLaunch;
        }

        private void WelcomeUnloaded()
        {
            Welcome.Changed -= ShowWelcome;
            AccountManager.UndoChanged -= ShowWelcome;
            AccountManager.Progress.PropertyChanged -= WelcomeLaunch;

            WelcomeSettle.Stop();
            PointAt(null);
        }

        // Any thread
        private void WelcomeLaunch(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LaunchProgress.Active)) Ui.Post(ShowWelcome);
        }

        private void ShowWelcome()
        {
            if (WelcomePage == null) return;

            WelcomeStep Step = Welcome.Step;

            if (Step == WelcomeStep.None)
            {
                EndWelcome();
                return;
            }

            // Whoever just removed their only account may want it back: that is offered on the page itself
            bool Whole = Step == WelcomeStep.AddAccount && AccountManager.Undoable.Count == 0;

            WelcomePage.Visibility = Whole ? Visibility.Visible : Visibility.Collapsed;
            Everyday.Visibility = Whole ? Visibility.Collapsed : Visibility.Visible;

            if (Whole) WelcomePage.Refresh();

            bool SignedOut = Selected.Count > 0 && Selected.All(Each => Each.NeedsLogin);
            bool Starting = AccountManager.Progress.Active; // Join pressed again would cancel it and start over

            if (!Whole) WelcomeSteps.Show(Step, Selected.Count, SignedOut, Starting);

            PointAt(Whole ? null : Step switch
            {
                WelcomeStep.AddAccount => AddButton,
                WelcomeStep.SignIn => SignInBanner,
                WelcomeStep.ChooseGame => PlaceBox,
                WelcomeStep.Join => Starting ? null : Selected.Count == 0 ? AccountsView : SignedOut ? SignInBanner : JoinButton,
                _ => null
            });

            if (AccountManager.AccountsSnapshot().Length > 1) WelcomeSelected = true;

            if (!WelcomeSelected && (Step == WelcomeStep.ChooseGame || Step == WelcomeStep.Join) && View.Count == 1) Dispatcher.BeginInvoke(SelectFirst);
        }

        private void EndWelcome()
        {
            WelcomeUnloaded(); // nothing left to follow

            PageRoot.Children.Remove(WelcomePage);
            SideCards.Children.Remove(WelcomeSteps);
            Everyday.Visibility = Visibility.Visible;

            WelcomePage = null;
            WelcomeSteps = null;
        }

        /// <summary>A game was clicked on the Servers page, which the welcome had opened for that.</summary>
        internal async void GamePicked(long PlaceId)
        {
            UseGame(PlaceId, null);

            // The second half of a double click would land on whatever is under the mouse here, such as an account's own Join button
            IsHitTestVisible = false;

            await Task.Delay((int)GetDoubleClickTime());

            IsHitTestVisible = true;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetDoubleClickTime();

        /// <summary>With a single account there is nothing to choose between, so it is selected already.</summary>
        private void SelectFirst()
        {
            if (WelcomeSelected || WelcomePage == null || View.Count != 1) return;

            WelcomeSelected = true;

            SelectAgain(View.Cast<Account>().ToList());
        }

        private void PointAt(UIElement Next)
        {
            if (!IsLoaded) Next = null; // there is nothing to draw on yet

            if (ReferenceEquals(Next, RingAround)) return;

            Ring?.Remove();

            RingAround = Next;
            Ring = null;

            if (Next == null) return;

            // Once what was just shown or hidden has its place
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (Ring != null || !ReferenceEquals(Next, RingAround)) return;

                Ring = GuideRing.Put(Next);
                (Next as FrameworkElement)?.BringIntoView();
            }));
        }
    }
}
