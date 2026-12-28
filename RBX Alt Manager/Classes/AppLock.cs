using RBX_Alt_Manager.UI;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The optional app password. With one, the account file and its backup only open with it, on top of Windows' own encryption, which
    /// any program of the same Windows user can undo. It protects the files, not an app that is open and unlocked.
    ///
    /// Layout: "FAMLOCK1" | 16-byte salt | 16-byte check | 12-byte nonce | 16-byte tag | the data, sealed with AES-256-GCM. Everything before
    /// the tag is authenticated too. The key and the check both come from Argon2id(password, salt). The check tells a wrong password
    /// from a damaged file: nobody may be asked for ever for a password that is right.
    /// </summary>
    internal static class AppLock
    {
        public const int MinPassword = 8;

        private const int SaltLength = 16, CheckLength = 16, NonceLength = 12, TagLength = 16;

        private static readonly byte[] Header = Encoding.ASCII.GetBytes("FAMLOCK1"); // part of the format, as are the costs in Backups.KeyFor
        private static readonly int CheckAt = Header.Length + SaltLength, NonceAt = CheckAt + CheckLength, TagAt = NonceAt + NonceLength, DataAt = TagAt + TagLength;

        /// <summary>What a password turned into. The password itself is never kept.</summary>
        internal sealed record Secret(byte[] Salt, byte[] Check, byte[] Key);

        /// <summary>The one in use while the app runs, or null without an app password. Changed only by <see cref="Ask"/> and AccountManager.ChangeLock.</summary>
        internal static volatile Secret Current;

        public static bool On => Current != null;

        /// <summary>Shows a question and returns the password that was typed, or null. Replaced by the tests.</summary>
        internal static Func<string, string> Prompt = Question => InputDialog.Ask(Question, MessageBox.DefaultCaption, Kind: InputKind.Password, AcceptLabel: "Unlock");

        // Tried first by whoever has the file: these are long enough, and no protection at all
        private static readonly string[] Common = { "password", "passw0rd", "qwerty", "qwertyuiop", "asdfghjkl", "iloveyou", "12345678", "123456789", "1234567890", "87654321", "11223344", "1q2w3e4r", "roblox", "letmein", "welcome", "football", "baseball", "sunshine", "princess", "superman", "minecraft", "abc12345", "admin" };

        /// <summary>Whether it is one of the first that anybody would try: a common word with nothing but digits and signs around it, or hardly any different characters.</summary>
        public static bool IsTooEasy(string Password)
        {
            string Lower = Password.Trim().ToLowerInvariant();

            return Lower.Distinct().Count() < 4 || Common.Contains(Lower) || Common.Contains(Lower.Trim("0123456789!?.@#$*-_ ".ToCharArray()));
        }

        /// <summary>Replaced by the tests, to fail.</summary>
        internal static Func<string, byte[], byte[]> KeyMaker = Backups.KeyFor;

        /// <summary>A new password's secret, with a salt of its own. Slow on purpose.</summary>
        public static Secret Make(string Password) => From(Password, RandomNumberGenerator.GetBytes(SaltLength));

        private static Secret From(string Password, byte[] Salt)
        {
            byte[] Root = KeyMaker(Password, Salt);

            try { return new Secret(Salt, HKDF.DeriveKey(HashAlgorithmName.SHA256, Root, CheckLength, info: "check"u8.ToArray()), HKDF.DeriveKey(HashAlgorithmName.SHA256, Root, 32, info: "data"u8.ToArray())); }
            finally { CryptographicOperations.ZeroMemory(Root); }
        }

        /// <summary>Whether this is the password in use. Slow on purpose.</summary>
        public static bool IsRight(string Password) => Current is Secret Now && CryptographicOperations.FixedTimeEquals(From(Password, Now.Salt).Check, Now.Check);

        public static bool IsLocked(byte[] Data) => Data != null && Data.Length >= DataAt && Data.AsSpan(0, Header.Length).SequenceEqual(Header);

        /// <summary>Whether this secret belongs to the password the data was locked with.</summary>
        private static bool Fits(byte[] Data, Secret With) => With != null && Data.AsSpan(Header.Length, SaltLength).SequenceEqual(With.Salt) && CryptographicOperations.FixedTimeEquals(Data.AsSpan(CheckAt, CheckLength), With.Check);

        /// <summary>Whether locked data opens without asking for a password.</summary>
        public static bool IsOpen(byte[] Data) => Fits(Data, Current);

        /// <summary>Locks the data when there is an app password, and returns it as it is when there is none.</summary>
        public static byte[] Wrap(byte[] Data)
        {
            if (Current is not Secret With) return Data;

            byte[] All = new byte[DataAt + Data.Length];

            Header.CopyTo(All, 0);
            With.Salt.CopyTo(All, Header.Length);
            With.Check.CopyTo(All, CheckAt);
            RandomNumberGenerator.Fill(All.AsSpan(NonceAt, NonceLength));

            using AesGcm Seal = new AesGcm(With.Key, TagLength);

            Seal.Encrypt(All.AsSpan(NonceAt, NonceLength), Data, All.AsSpan(DataAt), All.AsSpan(TagAt, TagLength), All.AsSpan(0, TagAt));

            return All;
        }

        /// <summary>The data without its lock. Throws a CryptographicException when the password in use is not the one, or the data was changed.</summary>
        public static byte[] Unwrap(byte[] Data) => IsLocked(Data) ? Open(Data, Current) : Data;

        private static byte[] Open(byte[] Data, Secret With)
        {
            if (!Fits(Data, With)) throw new CryptographicException("The password that was typed does not open it. It is damaged, or locked with another app password.");

            byte[] Plain = new byte[Data.Length - DataAt];

            using AesGcm Seal = new AesGcm(With.Key, TagLength);

            try { Seal.Decrypt(Data.AsSpan(NonceAt, NonceLength), Data.AsSpan(DataAt), Data.AsSpan(TagAt, TagLength), Plain, Data.AsSpan(0, TagAt)); }
            catch (CryptographicException) { throw new CryptographicException("The password is right, but the file is damaged."); }

            return Plain;
        }

        /// <summary>Asks for the password of this locked data until it is right, unless the one in use fits. It is the one in use from then on. False: cancelled. Interface thread.</summary>
        /// <param name="Backup">Of the same accounts. A password that opens only this is right as well: then the start of Data is damaged, or it was locked with another one.</param>
        public static bool Ask(byte[] Data, byte[] Backup = null)
        {
            if (IsOpen(Data)) return true;

            if (AskFor(Data, "Enter your app password to open your accounts.", IsLocked(Backup) ? Backup : null) is not Secret Right) return false;

            Current = Right;

            return true;
        }

        /// <summary>Opens a locked file of another copy of the app, whose password does not become this one's. Null: cancelled.</summary>
        public static byte[] AskAndOpen(byte[] Data, string Question)
        {
            Secret Right = IsOpen(Data) ? Current : AskFor(Data, Question);

            return Right == null ? null : Open(Data, Right);
        }

        private static Secret AskFor(byte[] Data, string Question, byte[] Backup = null)
        {
            Secret OnlyBackup = null;
            string Text = Question;

            while (true)
            {
                if (Prompt(Text) is not string Password) return null;

                try
                {
                    Secret Try = From(Password, SaltOf(Data));

                    if (Fits(Data, Try)) return Try;

                    if (Backup != null && Fits(Backup, Try = From(Password, SaltOf(Backup))))
                    {
                        if (OnlyBackup != null) return Try; // said once already

                        // The password from before a change that was cut short, or the first bytes of the file are damaged: it can't be told which
                        OnlyBackup = Try;
                        Text = "That password opens only the backup of your accounts, which may be older.\n\nIf you changed your app password lately, enter the new one. To open the backup instead, enter this one again.";
                        continue;
                    }
                }
                catch (Exception x) // no memory left, for example. Nothing would catch it before there is a window, and the app would just be gone
                {
                    Program.Logger.Warn($"The app password could not be checked: {x.GetType().Name}: {x.Message}");
                    Text = $"The password could not be checked, right or wrong: {x.Message}\n\nClose some other programs and try again.";
                    continue;
                }

                Text = $"That password is not right. Try again. Check Caps Lock and the keyboard language.\n\n{Question}\n\nIt can't be reset. If you have forgotten it, close the app, move AccountData.json and AccountData.json.backup to another folder, and then restore a backup or sign in to your accounts again.";
            }

            static byte[] SaltOf(byte[] Locked) => Locked.AsSpan(Header.Length, SaltLength).ToArray();
        }
    }
}
