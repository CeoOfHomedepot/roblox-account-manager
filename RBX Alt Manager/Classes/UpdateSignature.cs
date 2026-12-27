using Sodium;
using System;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Release signatures. Every release carries "Roblox Account Manager.exe.sig": an Ed25519 signature over the release's
    /// version and the SHA-256 of its exe. The updater installs nothing whose signature does not check out against one of
    /// <see cref="TrustedKeys"/>, so a release asset swapped on GitHub, or a tag made without the signing key, is refused.
    ///
    /// Shared with tools/ReleaseSigner, which makes the keys and the signatures, so both sides sign the same text.
    /// </summary>
    public static class UpdateSignature
    {
        /// <summary>The file attached to each release next to the exe.</summary>
        public const string AssetSuffix = ".sig";

        /// <summary>
        /// Public keys whose signatures are accepted (base64). The first is the release key, kept as a GitHub Actions secret;
        /// the second is a backup whose private half never leaves the maintainer's PC, so a release signed with it can move
        /// everyone to a new release key if the first is ever lost or leaked.
        /// </summary>
        public static readonly string[] TrustedKeys =
        {
            "uSSarzv4KPczajCvrWh6tbnVd/PT/2MxQqP+uilJkT8=", // release key (GitHub Actions secret RELEASE_SIGNING_KEY)
            "Vkm8oxJSHeT9+59BXCFbvzEJFZteGDBrdOjoRfO98mM=", // backup key (offline)
        };

        /// <summary>
        /// Trusted only for an early version (see Updater and EarlyAccess): for what the early access server says about one,
        /// and for the file downloaded from that server. Never for a release from GitHub, so a build signed with this key
        /// cannot be passed off as a public release. Its private half stays on the maintainer's PC.
        /// </summary>
        public static readonly string[] EarlyKeys =
        {
            "PU3xCU0yF6C4f7ZdJwXyZO2mFiiIh+HTSoZHtp4grZY=", // early key (offline)
        };

        /// <summary>
        /// The exact text that is signed. It names the version as well as the file, so a signed older build can't be
        /// passed off as a newer release.
        /// </summary>
        public static byte[] Message(Version Version, string Sha256Hex) =>
            Encoding.UTF8.GetBytes($"Roblox Account Manager update v1\n{Normalize(Version)}\n{Sha256Hex.ToUpperInvariant()}\n");

        /// <summary>Signs with a 64-byte Ed25519 secret key. Returns the signature as base64, which is the .sig file's whole content.</summary>
        public static string Sign(Version Version, string Sha256Hex, byte[] SecretKey) =>
            Convert.ToBase64String(PublicKeyAuth.SignDetached(Message(Version, Sha256Hex), SecretKey));

        /// <summary>Whether the .sig file's content is a valid signature of this version and hash by one of the keys.</summary>
        public static bool Verify(string SignatureFile, Version Version, string Sha256Hex, params string[] ExtraKeys)
        {
            byte[] Signature;

            try { Signature = Convert.FromBase64String((SignatureFile ?? string.Empty).Trim()); }
            catch (FormatException) { return false; }

            if (Signature.Length != 64 || string.IsNullOrEmpty(Sha256Hex)) return false;

            byte[] Signed = Message(Version, Sha256Hex);

            foreach (string Key in Concat(TrustedKeys, ExtraKeys))
            {
                byte[] PublicKey;

                try { PublicKey = Convert.FromBase64String(Key ?? string.Empty); }
                catch (FormatException) { continue; }

                if (PublicKey.Length != 32) continue; // also skips the placeholders of a build made before the keys were set

                try { if (PublicKeyAuth.VerifyDetached(Signature, Signed, PublicKey)) return true; }
                catch (Exception) { }
            }

            return false;
        }

        private static string[] Concat(string[] First, string[] Second)
        {
            if (Second == null || Second.Length == 0) return First;

            string[] Both = new string[First.Length + Second.Length];

            First.CopyTo(Both, 0);
            Second.CopyTo(Both, First.Length);

            return Both;
        }

        // "4.0.12" and "4.0.12.0" are the same version and must sign the same way
        private static string Normalize(Version Raw) => $"{Raw.Major}.{Raw.Minor}.{Math.Max(Raw.Build, 0)}.{Math.Max(Raw.Revision, 0)}";
    }
}
