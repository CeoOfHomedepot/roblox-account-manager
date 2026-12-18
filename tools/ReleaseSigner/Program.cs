using RBX_Alt_Manager.Classes;
using Sodium;
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

// Release keys and signatures for the app's updater. Private keys are only ever written to files, never printed.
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
                case "verify" when Args.Length >= 3: return Verify(Args[1], Version.Parse(Args[2]), Args.Length > 3 ? Args[3] : null);
            }

            Console.Error.WriteLine("Usage: keygen <folder> | sign <exe> <version> | verify <exe> <version> [<public key>]");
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

    static int Sign(string Exe, Version Version)
    {
        string Key = Environment.GetEnvironmentVariable("RELEASE_SIGNING_KEY");

        if (string.IsNullOrWhiteSpace(Key)) throw new InvalidOperationException("RELEASE_SIGNING_KEY is not set; refusing to publish an unsigned release");

        byte[] Secret = Convert.FromBase64String(Key.Trim());

        if (Secret.Length != 64) throw new InvalidOperationException("RELEASE_SIGNING_KEY is not a 64-byte Ed25519 secret key");

        string Hash = Sha256(Exe);
        string Signature = UpdateSignature.Sign(Version, Hash, Secret);

        // Never ship a signature the app would refuse
        byte[] Public = PublicKeyAuth.ExtractEd25519PublicKeyFromEd25519SecretKey(Secret);
        if (!UpdateSignature.Verify(Signature, Version, Hash, Convert.ToBase64String(Public))) throw new InvalidOperationException("the new signature does not verify");

        if (Array.IndexOf(UpdateSignature.TrustedKeys, Convert.ToBase64String(Public)) < 0)
            throw new InvalidOperationException("RELEASE_SIGNING_KEY is not one of the keys in UpdateSignature.TrustedKeys, so the app would refuse this release");

        File.WriteAllText(Exe + UpdateSignature.AssetSuffix, Signature);
        Array.Clear(Secret);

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
