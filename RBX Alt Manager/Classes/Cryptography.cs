using Sodium;
using System;
using System.Security.Cryptography;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Reads account files that an older version locked with a password.
    ///
    /// Password locking itself has been removed: accounts are now always protected with Windows DPAPI.
    /// This class only exists so a locked AccountData.json can be opened one last time and converted.
    ///
    /// File layout: header | 16-byte salt | 24-byte nonce | ciphertext, where the key is
    /// Argon2i(SHA-512(password), salt) and the payload is sealed with XSalsa20-Poly1305 (libsodium secretbox).
    /// </summary>
    internal static class Cryptography
    {
        /// <summary>How a locked file begins: its format, so these 64 characters can never change.</summary>
        public static readonly byte[] RAMHeader = "Roblox Account Manager created by ic3w0lf22 @ github.com ......."u8.ToArray();

        private const int SaltLength = 16, NonceLength = 24, KeyLength = 32;

        public static bool IsPasswordLocked(byte[] Data) => Data != null && Data.Length >= RAMHeader.Length && Data.AsSpan(0, RAMHeader.Length).SequenceEqual(RAMHeader);

        /// <summary>Decrypts a password-locked save file. Throws if the password is wrong or the file was altered.</summary>
        /// <param name="Password">Its SHA-512.</param>
        public static byte[] Unlock(byte[] Locked, byte[] Password)
        {
            int SaltAt = RAMHeader.Length, NonceAt = SaltAt + SaltLength, SealedAt = NonceAt + NonceLength;

            if (!IsPasswordLocked(Locked) || Locked.Length < SealedAt) throw new ArgumentException("Missing RAMHeader");

            byte[] Key = PasswordHash.ArgonHashBinary(Password, Locked[SaltAt..NonceAt], PasswordHash.StrengthArgon.Moderate, KeyLength);

            try { return SecretBox.Open(Locked[SealedAt..], Locked[NonceAt..SealedAt], Key); }
            finally { CryptographicOperations.ZeroMemory(Key); }
        }
    }
}
