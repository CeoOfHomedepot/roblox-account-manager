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
        public static readonly byte[] RAMHeader = new byte[] { 82, 111, 98, 108, 111, 120, 32, 65, 99, 99, 111, 117, 110, 116, 32, 77, 97, 110, 97, 103, 101, 114, 32, 99, 114, 101, 97, 116, 101, 100, 32, 98, 121, 32, 105, 99, 51, 119, 48, 108, 102, 50, 50, 32, 64, 32, 103, 105, 116, 104, 117, 98, 46, 99, 111, 109, 32, 46, 46, 46, 46, 46, 46, 46 };

        private const int SaltLength = 16, NonceLength = 24, KeyLength = 32;

        public static bool IsPasswordLocked(byte[] Data) => Data != null && Data.Length >= RAMHeader.Length && Data.AsSpan(0, RAMHeader.Length).SequenceEqual(RAMHeader);

        /// <summary>Decrypts a password-locked save file. Throws if the password is wrong or the file was altered.</summary>
        public static byte[] Decrypt(byte[] Encrypted, byte[] Password)
        {
            int HeaderLength = RAMHeader.Length;

            if (!IsPasswordLocked(Encrypted) || Encrypted.Length < HeaderLength + SaltLength + NonceLength)
                throw new ArgumentException("Missing RAMHeader");

            byte[] Salt = Encrypted.AsSpan(HeaderLength, SaltLength).ToArray();
            byte[] Nonce = Encrypted.AsSpan(HeaderLength + SaltLength, NonceLength).ToArray();
            byte[] CipherText = Encrypted.AsSpan(HeaderLength + SaltLength + NonceLength).ToArray();
            byte[] Key = PasswordHash.ArgonHashBinary(Password, Salt, PasswordHash.StrengthArgon.Moderate, KeyLength);

            try { return SecretBox.Open(CipherText, Nonce, Key); }
            finally { CryptographicOperations.ZeroMemory(Key); }
        }
    }
}
