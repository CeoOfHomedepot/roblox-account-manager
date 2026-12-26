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

        /// <summary>
        /// Forgets every "Don't show this again" answer (Settings), so each of those questions is asked again next time.
        /// Returns how many answers were forgotten.
        /// </summary>
        public static int ForgetAnswers()
        {
            SavedSetting[] Answers = AccountManager.Prompts.All;

            if (Answers.Length == 0) return 0;

            foreach (SavedSetting Each in Answers) AccountManager.Prompts.Remove(Each.Name);

            AccountManager.SaveSettings();

            return Answers.Length;
        }
    }
}
