using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The Roblox versions installed for this Windows user: which one launches use, choosing another, and deleting old ones.
    /// Roblox leaves them behind (about 500 MB each) when it updates. Nothing is downloaded here: Roblox updates itself when
    /// a game is launched. Roblox Studio, in the same folder, is never listed or touched.
    /// </summary>
    internal static class RobloxVersions
    {
        public sealed class Installed
        {
            public string Name;      // the folder, version-0123456789abcdef
            public Version Number;   // null when the program does not say
            public long Size;
            public DateTime At;
            public bool Used;        // what the roblox-player: link opens
        }

        public sealed class Found
        {
            public List<Installed> Versions = new List<Installed>(); // newest first
            public int Leftovers;    // folders of updates that were never finished, or of a deletion that was cut off
            public long LeftoverSize;
            public string OtherLauncher; // the program Roblox links open when that is not Roblox itself (Bloxstrap and the like)
        }

        private const string Player = "RobloxPlayerBeta.exe", Deleting = ".deleting-";

        private static readonly Regex VersionName = new Regex("^version-[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LeftoverName = new Regex(@"^(\.install-version-[0-9a-f]{16}-[0-9a-f-]{36}|\.deleting-(\.install-)?version-[0-9a-f-]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

        // Changed by the tests
        internal static string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");
        internal static string Classes = @"Software\Classes";

        private static string CommandKey(string Link) => $@"{Classes}\{Link}\shell\open\command";

        /// <summary>The program Roblox links open, or null.</summary>
        private static string LinkTarget()
        {
            using RegistryKey Key = Registry.CurrentUser.OpenSubKey(CommandKey("roblox-player"));

            return ClientSettingsPatcher.ExePathFromCommand(Key?.GetValue("") as string);
        }

        private static string UsedName(string Target)
        {
            if (string.IsNullOrEmpty(Target) || !IsPlayer(Target)) return null;

            string Folder = Path.GetDirectoryName(Target);

            return string.Equals(Path.GetDirectoryName(Folder), Root, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(Folder) : null;
        }

        private static bool IsPlayer(string Target) => string.Equals(Path.GetFileName(Target), Player, StringComparison.OrdinalIgnoreCase);

        /// <summary>Looks through the version folders. Reads thousands of file sizes: not on the interface thread.</summary>
        public static Found Look()
        {
            Found Result = new Found();
            string Target = LinkTarget(), Used = UsedName(Target);

            if (!string.IsNullOrEmpty(Target) && !IsPlayer(Target)) Result.OtherLauncher = Path.GetFileNameWithoutExtension(Target);

            DirectoryInfo All = new DirectoryInfo(Root);

            if (!All.Exists) return Result;

            foreach (DirectoryInfo Each in All.EnumerateDirectories())
                try
                {
                    if (Each.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // a link to somewhere else

                    if (IsLeftover(Each)) { Result.Leftovers++; Result.LeftoverSize += SizeOf(Each); }
                    else if (IsPlayerFolder(Each))
                        Result.Versions.Add(new Installed { Name = Each.Name, Number = NumberOf(Path.Combine(Each.FullName, Player)), Size = SizeOf(Each), At = Each.LastWriteTime, Used = string.Equals(Each.Name, Used, StringComparison.OrdinalIgnoreCase) });
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Warn($"Could not look at Roblox's folder {Each.Name}: {x.Message}"); }

            Result.Versions = Result.Versions.OrderByDescending(Each => Each.Number).ThenByDescending(Each => Each.At).ToList();

            return Result;
        }

        private static bool IsPlayerFolder(DirectoryInfo Folder) =>
            VersionName.IsMatch(Folder.Name) && File.Exists(Path.Combine(Folder.FullName, Player)) && !File.Exists(Path.Combine(Folder.FullName, "RobloxStudioBeta.exe"));

        private static bool IsLeftover(DirectoryInfo Folder) =>
            LeftoverName.IsMatch(Folder.Name) && (Folder.Name.StartsWith(Deleting, StringComparison.Ordinal) || DateTime.UtcNow - Folder.LastWriteTimeUtc > LeftoverAge);

        private static long SizeOf(DirectoryInfo Folder) =>
            Folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Sum(Each => Each.Length);

        private static Version NumberOf(string Program)
        {
            FileVersionInfo Info = FileVersionInfo.GetVersionInfo(Program); // its text is "0, 751, 0, 7511594"

            return Version.TryParse((Info.FileVersion ?? string.Empty).Replace(", ", "."), out Version Number) ? Number : null;
        }

        /// <summary>The version in Roblox's answer to "which one is current", or null.</summary>
        internal static Version ReadLatest(string Json)
        {
            try { return Version.TryParse((string)JObject.Parse(Json)["version"], out Version Number) ? Number : null; }
            catch (Exception x) when (x is Newtonsoft.Json.JsonException || x is ArgumentException || x is InvalidCastException) { return null; }
        }

        /// <summary>Makes Roblox links open this version. Throws InvalidOperationException with what to tell the user.</summary>
        public static void Use(string Name)
        {
            DirectoryInfo Folder = Check(Name);
            string Target = LinkTarget();

            if (!string.IsNullOrEmpty(Target) && !IsPlayer(Target)) throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(Target)} opens Roblox on this PC. Choose the version there.");

            string Command = $"\"{Path.Combine(Folder.FullName, Player)}\" %1";

            using (RegistryKey Key = Registry.CurrentUser.CreateSubKey(CommandKey("roblox-player"))) Key.SetValue("", Command);

            using (RegistryKey Key = Registry.CurrentUser.OpenSubKey(CommandKey("roblox"), true)) // the older link, where there is one
                if (Key != null && ClientSettingsPatcher.ExePathFromCommand(Key.GetValue("") as string) is string Old && IsPlayer(Old)) Key.SetValue("", Command);

            Program.Logger.Info($"Roblox launches now use {Name}");
        }

        private static DirectoryInfo Check(string Name)
        {
            DirectoryInfo Folder = VersionName.IsMatch(Name ?? string.Empty) ? new DirectoryInfo(Path.Combine(Root, Name)) : null;

            if (Folder?.Exists != true || Folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsPlayerFolder(Folder)) throw new InvalidOperationException("That version is not there any more.");
            if (IsUpdating()) throw new InvalidOperationException("Roblox is updating right now. Try again when it is done.");

            return Folder;
        }

        /// <summary>Deletes a version that launches don't use. Throws InvalidOperationException with what to tell the user. Not on the interface thread.</summary>
        public static void Delete(string Name)
        {
            DirectoryInfo Folder = Check(Name);

            if (string.Equals(UsedName(LinkTarget()), Name, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Launches use this version, so it stays.");

            Remove(Folder);
        }

        /// <summary>Deletes what unfinished updates left behind. Not on the interface thread.</summary>
        public static void DeleteLeftovers()
        {
            if (IsUpdating()) throw new InvalidOperationException("Roblox is updating right now. Try again when it is done.");

            foreach (DirectoryInfo Each in new DirectoryInfo(Root).GetDirectories())
                if (!Each.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLeftover(Each)) Remove(Each);
        }

        private static void Remove(DirectoryInfo Folder)
        {
            string Name = Folder.Name;

            // Renamed first, which Windows refuses while a file in it is open: a version is never left half deleted under its own
            // name. It does allow that while a program in it runs, so that is looked at before.
            if (!Name.StartsWith(Deleting, StringComparison.Ordinal))
                try
                {
                    foreach (FileInfo Each in Folder.GetFiles("*.exe"))
                    {
                        if (Each.IsReadOnly) Each.IsReadOnly = false;

                        using (Each.Open(FileMode.Open, FileAccess.Write, FileShare.None)) { } // refused for a running program; changes nothing
                    }

                    Folder.MoveTo(Path.Combine(Root, Deleting + Name));
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { throw new InvalidOperationException("A Roblox that is open uses this version. Close it and try again.", x); }

            for (int Try = 1; ; Try++)
                try
                {
                    Prepare(Folder);
                    Folder.Delete(true);
                    break;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) // Windows holds on to a program for a moment after it closed
                {
                    if (Try == 8) throw new InvalidOperationException("Some files are still in use. What is left is listed under \"Unfinished updates\": delete it later.", x);

                    Thread.Sleep(250);
                }

            Program.Logger.Info($"Deleted Roblox's folder {Name}");
        }

        // Windows refuses to delete a read-only file, and .NET stops at a link to another folder: only the link itself is removed
        private static void Prepare(DirectoryInfo Folder)
        {
            foreach (FileInfo Each in Folder.GetFiles())
                if (Each.IsReadOnly) Each.IsReadOnly = false;

            foreach (DirectoryInfo Each in Folder.GetDirectories())
                if (Each.Attributes.HasFlag(FileAttributes.ReparsePoint)) Each.Delete(false);
                else Prepare(Each);
        }

        private static bool IsUpdating()
        {
            bool Any = false;

            foreach (string Name in new[] { "RobloxPlayerInstaller", "RobloxStudioInstaller" })
                foreach (Process Each in Process.GetProcessesByName(Name)) { Each.Dispose(); Any = true; }

            return Any;
        }
    }
}
