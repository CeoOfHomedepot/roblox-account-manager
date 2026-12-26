using System;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The web server's password, which also locks Account Control. RAMSettings.ini keeps it encrypted for this Windows user (DPAPI):
    /// a copy of the app in a shared folder has settings that other users of the PC can read.
    /// </summary>
    internal static class WebPassword
    {
        internal const string PlainKey = "Password", Key = "PasswordProtected";

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Flam's Account Manager web password");

        private static Tuple<string, string> Last = Tuple.Create(string.Empty, string.Empty); // as saved, and what it says: every request asks

        /// <summary>Empty when there is none, or when it was saved on another PC or by another Windows user (<see cref="IsUnreadable"/>).</summary>
        public static string Value
        {
            get
            {
                SettingsGroup Store = AccountManager.WebServer;

                if (Store == null) return string.Empty;

                // One written into the file by hand or by an older version counts, until Seal takes it over at the next start
                if (Store.Get(PlainKey) is string Plain && Plain.Length > 0) return Plain;

                return Read(Store.Get(Key)) ?? string.Empty;
            }
            set
            {
                SettingsGroup Store = AccountManager.WebServer;

                Store.Set(Key, string.IsNullOrEmpty(value) ? string.Empty : Protect(value)); // first: when this fails the old one stays
                Store.Set(PlainKey, string.Empty);
            }
        }

        public static bool IsUnreadable => string.IsNullOrEmpty(AccountManager.WebServer?.Get(PlainKey)) && Read(AccountManager.WebServer?.Get(Key)) == null;

        /// <summary>Encrypts a password that is still in the settings as it is. True when there was one, and the settings have to be saved.</summary>
        public static bool Seal()
        {
            string Plain = AccountManager.WebServer.Get(PlainKey);

            if (string.IsNullOrEmpty(Plain))
            {
                if (IsUnreadable) Program.Logger.Warn("The saved web server password can't be read on this PC or Windows account. Set it again in Settings > Developer.");

                return false;
            }

            try { Value = Plain; }
            catch (CryptographicException x)
            {
                Program.Logger.Error($"The web server password could not be encrypted, so it stays as it is: {x.Message}");
                return false;
            }

            return true;
        }

        // Hex: "=" and "#" mean something in an ini file
        private static string Protect(string Text) => Convert.ToHexString(ProtectedData.Protect(Encoding.UTF8.GetBytes(Text), Entropy, DataProtectionScope.CurrentUser));

        // Null when it can't be read
        private static string Read(string Stored)
        {
            if (string.IsNullOrEmpty(Stored)) return string.Empty;

            Tuple<string, string> Known = Last;

            if (Known.Item1 == Stored) return Known.Item2;

            string Text;

            try { Text = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromHexString(Stored), Entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception x) when (x is CryptographicException || x is FormatException) { Text = null; }

            Last = Tuple.Create(Stored, Text);

            return Text;
        }
    }
}
