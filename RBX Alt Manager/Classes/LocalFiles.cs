using System;
using System.IO;
using System.Security.Cryptography;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Where the app keeps files it runs or trusts, and checks for files it did not make itself.
    ///
    /// The app's own folder is often Downloads, where any website can drop a file without asking. So programs and
    /// settings that can run code (BrowserConfig.json) live in %LOCALAPPDATA%\Roblox Account Manager
    /// instead, which browsers never download into.
    /// </summary>
    internal static class LocalFiles
    {
        public static string AppDataFolder
        {
            get
            {
                string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox Account Manager");

                Directory.CreateDirectory(Folder);

                return Folder;
            }
        }

        /// <summary>
        /// Whether the file carries the "came from the internet" mark (the Zone.Identifier stream) that browsers and mail
        /// programs add to what they save. Nothing the app writes itself has it.
        /// </summary>
        public static bool CameFromInternet(string Path) => File.Exists(Path + ":Zone.Identifier");

        /// <summary>The answer of something that may fail in any way, where failing means no.</summary>
        internal static bool Succeeds(Func<bool> Step)
        {
            try { return Step(); }
            catch (Exception) { return false; }
        }

        public static string Sha256Of(string Path)
        {
            using FileStream Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);

            return Convert.ToHexString(SHA256.HashData(Stream));
        }

        public static string Sha256Of(byte[] Data) => Convert.ToHexString(SHA256.HashData(Data));
    }
}
