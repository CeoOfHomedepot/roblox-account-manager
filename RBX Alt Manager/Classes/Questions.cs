namespace RBX_Alt_Manager
{
    /// <summary>Yes/no questions, and the answers that are not to be asked for again.</summary>
    public static class Questions
    {
        /// <summary>
        /// Asks a yes/no question. When it may be remembered it offers "don't show again", and once that was ticked the same question
        /// is answered from the settings without asking.
        /// </summary>
        /// <param name="RememberNo">False: only a "yes" is remembered.</param>
        public static bool Ask(string Title, string Question, string About, bool MayRemember = true, bool RememberNo = true)
        {
            string FiledAs = MayRemember ? Tools.MD5($"{Title}.{Question}.{About}") : null;

            if (MayRemember && bool.TryParse(AccountManager.Prompts.Get(FiledAs), out bool Before)) return Before;

            bool Yes = MessageBox.Show(About, Title, Question, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MayRemember, out bool DontAskAgain) == DialogResult.Yes;

            if (MayRemember && DontAskAgain && (Yes || RememberNo))
            {
                AccountManager.Prompts.Set(FiledAs, Yes ? "true" : "false");
                AccountManager.SaveSettings();
            }

            return Yes;
        }

        private const string HideBlockedKey = "HideRbxAlert"; // had a row of its own in Settings once, so it is not with the answers

        /// <summary>Says at start-up that Multi Roblox could not be turned on, unless that is not to be shown again.</summary>
        public static void TellMultiRobloxBlocked()
        {
            if (AccountManager.General.Get<bool>(HideBlockedKey)) return;

            MessageBox.Show(AccountManager.MultiRobloxBlocked, MessageBox.DefaultCaption, null, MessageBoxButtons.OK, MessageBoxIcon.Warning, true, out bool DontShowAgain);

            if (!DontShowAgain) return;

            AccountManager.General.Set(HideBlockedKey, "true");
            AccountManager.SaveSettings();
        }

        /// <summary>Whether <see cref="ForgetAnswers"/> would find something to forget.</summary>
        public static bool AnyAnswers => AccountManager.Prompts.All.Length > 0 || AccountManager.General.Get<bool>(HideBlockedKey);

        /// <summary>
        /// Forgets every "Don't show this again" answer (Settings), so each of those questions is asked again next time.
        /// Returns how many answers were forgotten.
        /// </summary>
        public static int ForgetAnswers()
        {
            SavedSetting[] Answers = AccountManager.Prompts.All;
            bool Blocked = AccountManager.General.Get<bool>(HideBlockedKey);

            if (Answers.Length == 0 && !Blocked) return 0;

            foreach (SavedSetting Each in Answers) AccountManager.Prompts.Remove(Each.Name);

            if (Blocked) AccountManager.General.Set(HideBlockedKey, "false");

            AccountManager.SaveSettings();

            return Answers.Length + (Blocked ? 1 : 0);
        }
    }
}
