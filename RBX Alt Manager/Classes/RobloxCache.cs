using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Deletes the files Roblox downloads and keeps only to load faster: game assets, sounds, images and its web cache.
    /// Roblox fetches them again when they are needed. Settings, logins, installed versions and logs are never touched.
    /// </summary>
    public static class RobloxCache
    {
        public sealed class Result
        {
            public int FilesDeleted;
            public long BytesFreed;
            /// <summary>Files still in use (usually by an open Roblox client) or otherwise not deletable.</summary>
            public int FilesSkipped;
        }

        public static string LocalRoblox => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");
        public static string TempRoblox => Path.Combine(Path.GetTempPath(), "Roblox");
        public static string LogsFolder => Path.Combine(LocalRoblox, "logs");

        /// <summary>The folders whose contents are cache, emptied but kept.</summary>
        public static IEnumerable<string> CacheFolders(string Local, string Temp) => new[]
        {
            Path.Combine(Local, "rbx-storage"),
            Path.Combine(Local, "rbx-storage-sc"),
            Path.Combine(Local, "http"), // older clients
            Temp,
        };

        /// <summary>Single cache files: the index of rbx-storage.</summary>
        public static IEnumerable<string> CacheFiles(string Local) => new[]
        {
            Path.Combine(Local, "rbx-storage.db"),
            Path.Combine(Local, "rbx-storage.db-shm"),
            Path.Combine(Local, "rbx-storage.db-wal"),
        };

        public static bool RobloxIsRunning()
        {
            Process[] Found = Process.GetProcessesByName("RobloxPlayerBeta");
            bool Any = Found.Length > 0;

            foreach (Process P in Found) P.Dispose();

            return Any;
        }

        /// <summary>The total size of the cache in bytes. Unreadable files are left out.</summary>
        public static long MeasureCache() => MeasureCache(LocalRoblox, TempRoblox);

        public static long MeasureCache(string Local, string Temp)
        {
            long Total = 0;
            EnumerationOptions All = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

            foreach (string Folder in CacheFolders(Local, Temp))
            {
                if (!Directory.Exists(Folder) || IsLinked(Folder)) continue;

                try { foreach (FileInfo Info in new DirectoryInfo(Folder).EnumerateFiles("*", All)) Total += Info.Length; }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
            }

            foreach (string File in CacheFiles(Local))
            {
                try { FileInfo Info = new FileInfo(File); if (Info.Exists) Total += Info.Length; }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
            }

            return Total;
        }

        public static Result ClearCache() => ClearCache(LocalRoblox, TempRoblox);

        public static Result ClearCache(string Local, string Temp)
        {
            Result R = new Result();

            foreach (string Folder in CacheFolders(Local, Temp)) EmptyFolder(Folder, R);
            foreach (string File in CacheFiles(Local)) DeleteFile(File, R);

            return R;
        }

        /// <summary>Deletes the log files Roblox has written. Logs of clients that are still open are skipped.</summary>
        public static Result ClearLogs() => ClearLogs(LogsFolder);

        public static Result ClearLogs(string Folder)
        {
            Result R = new Result();

            EmptyFolder(Folder, R);

            return R;
        }

        /// <summary>Deletes everything inside <paramref name="Folder"/>, keeping the folder. Files that cannot be deleted are counted and left.</summary>
        private static void EmptyFolder(string Folder, Result R)
        {
            if (!Directory.Exists(Folder)) return;

            if (IsLinked(Folder))
            {
                Program.Logger.Warn($"Not clearing {Folder}: it or its parent folder is a link to somewhere else");
                R.FilesSkipped++;
                return;
            }

            IEnumerable<string> Files;
            try { Files = Directory.EnumerateFiles(Folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList(); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { R.FilesSkipped++; return; }

            foreach (string File in Files) DeleteFile(File, R);

            // Remove the now empty subfolders, deepest first. A folder that still holds a skipped file stays.
            try
            {
                foreach (string Sub in Directory.EnumerateDirectories(Folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                                                .OrderByDescending(D => D.Length).ToList())
                {
                    try { if (!Directory.EnumerateFileSystemEntries(Sub).Any()) Directory.Delete(Sub); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
                }
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
        }

        /// <summary>
        /// Whether the folder, or the folder it is in, is a junction or symbolic link. Links inside the cache are already
        /// skipped, but one put in place of the cache folder itself would point the clearing at whatever folder it leads to.
        /// </summary>
        private static bool IsLinked(string Folder)
        {
            try
            {
                DirectoryInfo Info = new DirectoryInfo(Folder);

                return Info.Attributes.HasFlag(FileAttributes.ReparsePoint) || (Info.Parent != null && Info.Parent.Attributes.HasFlag(FileAttributes.ReparsePoint));
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return true; }
        }

        private static void DeleteFile(string Path, Result R)
        {
            try
            {
                FileInfo Info = new FileInfo(Path);
                if (!Info.Exists) return;

                long Size = Info.Length;
                if (Info.IsReadOnly) Info.IsReadOnly = false;

                Info.Delete();

                R.FilesDeleted++;
                R.BytesFreed += Size;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { R.FilesSkipped++; }
        }

        public static string FormatSize(long Bytes)
        {
            string[] Units = { "bytes", "KB", "MB", "GB" };
            double Value = Bytes;
            int Unit = 0;

            while (Value >= 1024 && Unit < Units.Length - 1) { Value /= 1024; Unit++; }

            return Unit == 0 ? $"{Bytes} bytes" : $"{Value:0.#} {Units[Unit]}";
        }
    }
}
