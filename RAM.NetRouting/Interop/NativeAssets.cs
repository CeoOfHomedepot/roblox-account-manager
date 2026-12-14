using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace RAM.NetRouting.Interop
{
    /// <summary>
    /// Puts the native files this library carries as embedded resources on disk, checks them, and loads them.
    ///
    /// WinDivert.dll installs WinDivert64.sys from its own folder, so both must be real files. The router runs elevated,
    /// which makes that folder a target: whoever can swap a DLL an elevated process loads gets its rights. So when
    /// elevated the folder is one only administrators can change, and each file is compared against a known SHA-256
    /// before use. A DLL is also kept open (readers only) from that check until it is loaded, so it cannot be replaced
    /// in between. The driver file is not held that way: Windows checks its signature itself when it loads it, and
    /// a handle of ours must never be the reason the kernel cannot open it.
    /// </summary>
    public static class NativeAssets
    {
        // The official WinDivert 2.2.2 x64 files. The project file pins the same values at build time.
        internal const string WinDivertDllSha256 = "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2";
        internal const string WinDivertSysSha256 = "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2";

        internal const string WinDivertDll = "WinDivert.dll";
        internal const string WinDivertSys = "WinDivert64.sys";
        internal const string WgTunDll = "ram_wgtun.dll";

        private static readonly object Gate = new object();
        private static readonly Assembly Self = typeof(NativeAssets).Assembly;

        private static nint _winDivert;
        private static nint _wgTun;
        private static string? _directoryOverride;

        static NativeAssets()
        {
            NativeLibrary.SetDllImportResolver(Self, Resolve);
        }

        /// <summary>Whether this build contains the WireGuard library (it is only built when Rust is installed).</summary>
        public static bool IsWireGuardBuilt => Self.GetManifestResourceInfo(WgTunDll) != null;

        /// <summary>
        /// Where the native files go instead of the default. Set it before anything is loaded. Meant for tests and for
        /// callers that already own a protected folder; the default is right for everything else.
        /// </summary>
        public static string? DirectoryOverride
        {
            get { lock (Gate) return _directoryOverride; }
            set
            {
                lock (Gate)
                {
                    if (_winDivert != 0 || _wgTun != 0) throw new InvalidOperationException("The native libraries are already loaded.");

                    _directoryOverride = value;
                }
            }
        }

        public static bool IsProcessElevated()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();

                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>Extracts, verifies and loads WinDivert.dll (and makes WinDivert64.sys available beside it).</summary>
        /// <exception cref="RouterException"><see cref="RouterError.DriverFilesUnavailable"/></exception>
        public static void EnsureWinDivert()
        {
            if (_winDivert != 0) return;

            lock (Gate)
            {
                if (_winDivert != 0) return;

                try
                {
                    string directory = PrepareDirectory();

                    Materialise(directory, WinDivertSys, WinDivertSysSha256).Dispose();

                    using FileStream dll = Materialise(directory, WinDivertDll, WinDivertDllSha256);

                    _winDivert = NativeLibrary.Load(dll.Name);
                }
                catch (Exception x) when (x is not RouterException)
                {
                    throw new RouterException(RouterError.DriverFilesUnavailable, $"The WinDivert driver files could not be prepared: {x.Message}", x);
                }
            }
        }

        /// <summary>Extracts, verifies and loads the WireGuard library.</summary>
        /// <exception cref="RouterException"><see cref="RouterError.WireGuardUnavailable"/></exception>
        public static void EnsureWireGuard()
        {
            if (_wgTun != 0) return;

            lock (Gate)
            {
                if (_wgTun != 0) return;

                if (!IsWireGuardBuilt)
                    throw new RouterException(RouterError.WireGuardUnavailable, "This build does not include the WireGuard library (native/ram-wgtun). It is compiled only when the Rust toolchain is installed on the machine that builds the app.");

                try
                {
                    string directory = PrepareDirectory();

                    using FileStream dll = Materialise(directory, WgTunDll, expectedSha256: null);

                    _wgTun = NativeLibrary.Load(dll.Name);
                }
                catch (Exception x) when (x is not RouterException)
                {
                    throw new RouterException(RouterError.WireGuardUnavailable, $"The WireGuard library could not be loaded: {x.Message}", x);
                }
            }
        }

        private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
        {
            switch (name)
            {
                case WinDivertNative.Library: EnsureWinDivert(); return _winDivert;
                case "ram_wgtun": EnsureWireGuard(); return _wgTun;
                default: return 0;
            }
        }

        /// <summary>The folder the native files live in, created and (when elevated) locked down.</summary>
        private static string PrepareDirectory()
        {
            if (_directoryOverride != null)
            {
                Directory.CreateDirectory(_directoryOverride);

                return _directoryOverride;
            }

            // The folder name follows the driver build, so a future WinDivert never collides with a loaded older one.
            string leaf = "native-" + WinDivertSysSha256.Substring(0, 12).ToLowerInvariant();

            if (!IsProcessElevated())
            {
                // Nothing to protect: whoever can write here can already run code as this user.
                string perUser = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RAM.NetRouting", leaf);

                Directory.CreateDirectory(perUser);

                return perUser;
            }

            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RAM.NetRouting");
            string directory = Path.Combine(root, leaf);

            // Any user may create folders under ProgramData, so one that already exists proves nothing about who
            // controls it. Take both levels over every time: administrators own and write, everyone else reads.
            SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            LockDown(root, administrators);
            LockDown(directory, administrators);

            return directory;
        }

        /// <summary>
        /// Creates <paramref name="path"/>, or takes an existing folder over, so that only <paramref name="owner"/> and
        /// the system can change what is in it; other users can read. The owner is a parameter so that the tests can
        /// run this without being elevated; the router always passes the Administrators group.
        /// </summary>
        internal static void LockDown(string path, SecurityIdentifier owner)
        {
            SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            DirectorySecurity security = new DirectorySecurity();

            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));

            DirectoryInfo info = new DirectoryInfo(path);

            if (info.Exists)
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"'{path}' is a link, not a folder. Remove it and try again.");

                info.SetAccessControl(security);
            }
            else
                info.Create(security);
        }

        /// <summary>
        /// Makes sure <paramref name="name"/> in <paramref name="directory"/> is exactly the embedded file, and returns it
        /// opened so that nobody can write to it for as long as the stream lives.
        /// </summary>
        private static FileStream Materialise(string directory, string name, string? expectedSha256)
        {
            byte[] embedded = ReadResource(name);
            string embeddedHash = Convert.ToHexString(SHA256.HashData(embedded));

            if (expectedSha256 != null && !string.Equals(embeddedHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The copy of {name} inside this build is not the pinned one (SHA-256 {embeddedHash}).");

            string path = Path.Combine(directory, name);

            for (int attempt = 0; ; attempt++)
            {
                FileStream? existing = TryOpenForRead(path);

                if (existing != null)
                {
                    if (string.Equals(Convert.ToHexString(SHA256.HashData(existing)), embeddedHash, StringComparison.OrdinalIgnoreCase))
                        return existing;

                    existing.Dispose();
                }

                if (attempt >= 2)
                    throw new IOException($"{path} does not match the copy inside this build and could not be replaced. Another program may be holding it open.");

                // Written under another name first so a half-written file is never the one that gets loaded.
                string staging = path + "." + Environment.ProcessId.ToString() + ".tmp";

                File.WriteAllBytes(staging, embedded);

                try { File.Move(staging, path, overwrite: true); }
                catch (IOException)
                {
                    // Lost a race with another process extracting the same file, or the old one is in use. The next
                    // pass tells which: either what is there now matches, or we fail above.
                    try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static FileStream? TryOpenForRead(string path)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static byte[] ReadResource(string name)
        {
            using Stream stream = Self.GetManifestResourceStream(name)
                ?? throw new FileNotFoundException($"{name} is missing from this build of RAM.NetRouting.");

            byte[] bytes = new byte[stream.Length];

            stream.ReadExactly(bytes);

            return bytes;
        }
    }
}
