using RBX_Alt_Manager.Classes;
using Sodium;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

// Release keys and signatures for the app's updater. Private keys are only ever written to files, never printed.
// A release is signed with the key in the RELEASE_SIGNING_KEY environment variable (the release workflow's secret). An early
// version is signed with the early key, which is read from a file on the maintainer's PC and never from the environment.
static class ReleaseSigner
{
    static int Main(string[] Args)
    {
        try
        {
            switch (Args.Length > 0 ? Args[0] : "")
            {
                case "keygen" when Args.Length == 2: return KeyGen(Args[1]);
                case "sign" when Args.Length == 3: return Sign(Args[1], Version.Parse(Args[2]));
                case "sign-early" when Args.Length == 4: return SignEarly(Args[1], Version.Parse(Args[2]), Args[3]);
                case "verify" when Args.Length >= 3: return Verify(Args[1], Version.Parse(Args[2]), Args.Length > 3 ? Args[3] : null);
            }

            Console.Error.WriteLine("Usage: keygen <folder> | sign <exe> <version> | sign-early <exe> <version> <key file> | verify <exe> <version> [<public key>]");
            return 2;
        }
        catch (Exception x)
        {
            Console.Error.WriteLine($"error: {x.Message}");
            return 1;
        }
    }

    // Two key pairs: "release" goes into the GitHub secret, "backup" stays on this PC. The public halves go into UpdateSignature.TrustedKeys.
    static int KeyGen(string Folder)
    {
        Directory.CreateDirectory(Folder);

        foreach (string Name in new[] { "release", "backup" })
        {
            string Private = Path.Combine(Folder, $"{Name}.private.key"), Public = Path.Combine(Folder, $"{Name}.public.key");

            if (File.Exists(Private)) throw new IOException($"{Private} already exists; not replacing a key");

            KeyPair Pair = PublicKeyAuth.GenerateKeyPair();

            File.WriteAllText(Private, Convert.ToBase64String(Pair.PrivateKey));
            OwnerOnly(Private);
            File.WriteAllText(Public, Convert.ToBase64String(Pair.PublicKey));

            Console.WriteLine($"{Name} public key: {Convert.ToBase64String(Pair.PublicKey)}");
        }

        Console.WriteLine($"Private keys written to {Path.GetFullPath(Folder)} (readable by this Windows user only).");
        return 0;
    }

    // For releases: the key is RELEASE_SIGNING_KEY, and must be one of TrustedKeys.
    static int Sign(string Exe, Version Version)
    {
        string Key = Environment.GetEnvironmentVariable("RELEASE_SIGNING_KEY");

        if (string.IsNullOrWhiteSpace(Key)) throw new InvalidOperationException("RELEASE_SIGNING_KEY is not set; refusing to publish an unsigned build");

        byte[] Secret = Convert.FromBase64String(Key.Trim());

        try { return Sign(Exe, Version, Secret, UpdateSignature.TrustedKeys, "RELEASE_SIGNING_KEY", "TrustedKeys"); }
        finally { Array.Clear(Secret); }
    }

    // For early versions: the key is the content of a file (as keygen writes one), and must be one of EarlyKeys.
    // What was read is wiped from memory again, whether the signing worked or not.
    static int SignEarly(string Exe, Version Version, string KeyFile)
    {
        if (Version.Revision < 1) throw new InvalidOperationException("an early version has four numbers and the fourth is at least 1; the app would refuse this one");

        byte[] Text = File.ReadAllBytes(KeyFile), Secret = new byte[64];

        try
        {
            // Decoded without ever making a string of the key, which could not be wiped
            ReadOnlySpan<byte> Trimmed = Text.AsSpan().Trim(" \t\r\n"u8);

            if (Base64.DecodeFromUtf8(Trimmed, Secret, out int Used, out int Written) != OperationStatus.Done || Used != Trimmed.Length || Written != 64)
                throw new InvalidOperationException("the key file does not hold a 64-byte Ed25519 secret key as base64");

            return Sign(Exe, Version, Secret, UpdateSignature.EarlyKeys, "the key in the file", "EarlyKeys");
        }
        finally
        {
            Array.Clear(Text);
            Array.Clear(Secret);
        }
    }

    static int Sign(string Exe, Version Version, byte[] Secret, string[] Expected, string Source, string List)
    {
        if (Secret.Length != 64) throw new InvalidOperationException($"{Source} is not a 64-byte Ed25519 secret key");

        // Checked before anything is signed: a key the app does not expect for this kind of build signs nothing
        string Public = Convert.ToBase64String(PublicKeyAuth.ExtractEd25519PublicKeyFromEd25519SecretKey(Secret));

        if (Array.IndexOf(Expected, Public) < 0)
            throw new InvalidOperationException($"{Source} is not one of the keys in UpdateSignature.{List}, so the app would refuse this build");

        string Hash = Sha256(Exe);
        string Signature = UpdateSignature.Sign(Version, Hash, Secret);

        // Never ship a signature the app would refuse
        if (!UpdateSignature.Verify(Signature, Version, Hash, Expected)) throw new InvalidOperationException("the new signature does not verify");

        File.WriteAllText(Exe + UpdateSignature.AssetSuffix, Signature);

        Console.WriteLine($"Signed {Path.GetFileName(Exe)} version {Version} (sha256 {Hash})");
        return 0;
    }

    static int Verify(string Exe, Version Version, string PublicKey)
    {
        string Signature = File.ReadAllText(Exe + UpdateSignature.AssetSuffix);
        bool Valid = PublicKey == null ? UpdateSignature.Verify(Signature, Version, Sha256(Exe)) : UpdateSignature.Verify(Signature, Version, Sha256(Exe), PublicKey);

        Console.WriteLine(Valid ? "valid" : "INVALID");
        return Valid ? 0 : 1;
    }

    static string Sha256(string File)
    {
        using FileStream Stream = System.IO.File.OpenRead(File);

        return Convert.ToHexString(SHA256.HashData(Stream));
    }

    static void OwnerOnly(string File)
    {
        if (!OperatingSystem.IsWindows()) return;

        FileSecurity Security = new FileSecurity();
        Security.SetAccessRuleProtection(true, false);
        Security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));

        new FileInfo(File).SetAccessControl(Security);
    }
}
