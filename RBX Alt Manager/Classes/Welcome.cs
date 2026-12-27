using RBX_Alt_Manager.UI;
using System;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What somebody new does next. The first two are of somebody who has no account that can be launched yet.</summary>
    internal enum WelcomeStep { None, AddAccount, SignIn, ChooseGame, Join, Done }

    /// <summary>
    /// The welcome for somebody who has just got the app: add an account, choose a game, join. A step is ticked off by really
    /// doing it, however it is done, so there is nothing to click through. It is over for good once Roblox has been launched, or
    /// when it is skipped. The Accounts page shows it: <see cref="WelcomeView"/> while there is no account, then <see cref="WelcomeCard"/>.
    /// </summary>
    internal static class Welcome
    {
        public const string SettingKey = "ShowWelcome";

        /// <summary>Raised on the interface thread when the step may be another one, for what no other event tells.</summary>
        public static event Action Changed;

        /// <summary>The folder of the original Roblox Account Manager, once it was found on this PC and may be offered.</summary>
        public static string Original { get; private set; }

        private static bool FirstStart, Launched;

        private static bool Wanted => AccountManager.General.Get<bool>(SettingKey);

        /// <summary>Only for a new install: somebody who already uses the app knows it.</summary>
        public static bool FirstSetting(bool UsedBefore)
        {
            FirstStart = !UsedBefore;

            return FirstStart;
        }

        /// <summary>The accounts have been read. With some at the very first start they were brought along (a backup, a copied folder): not somebody new.</summary>
        public static void AccountsLoaded()
        {
            if (FirstStart && Wanted && AccountManager.ListedAccounts.Count > 0) AccountManager.General.Set(SettingKey, "false"); // saved with the rest at the start
        }

        public static WelcomeStep Step
        {
            get
            {
                if (Launched) return WelcomeStep.Done;
                if (!Wanted) return WelcomeStep.None;

                Account[] Accounts = AccountManager.AccountsSnapshot();

                return Accounts.Length == 0 ? WelcomeStep.AddAccount
                    : Accounts.All(Each => Each.NeedsLogin) ? WelcomeStep.SignIn
                    : !AccountManager.State.TryGetPlace(out long Place) || Place <= 0 ? WelcomeStep.ChooseGame
                    : WelcomeStep.Join;
            }
        }

        /// <summary>Roblox was started with an account, from wherever in the app. Any thread.</summary>
        public static void RobloxStarted()
        {
            if (Launched || !Wanted) return;

            Ui.Post(() =>
            {
                if (Launched || !Wanted) return;

                Launched = true; // "You're all set" stays until it is closed, but does not come back at the next start

                End();
            });
        }

        /// <summary>Skipped, or its last words were read.</summary>
        public static void Close()
        {
            Launched = false;

            End();
        }

        private static void End()
        {
            Original = null;

            if (Wanted)
            {
                AccountManager.General.Set(SettingKey, "false");
                LegacyImport.SetAnswered(true); // saves both
            }

            Changed?.Invoke();
        }

        /// <summary>
        /// The original was found on this PC. True when the welcome is on screen and offers to transfer its accounts, so that no
        /// question has to come up in front of it.
        /// </summary>
        public static bool Offer(string Folder)
        {
            if (Step != WelcomeStep.AddAccount || !WelcomeView.OnScreen) return false;

            Original = Folder;

            LegacyImport.SetAnswered(false); // closed without an answer, it is offered again at the next start

            Changed?.Invoke();

            return true;
        }
    }
}
