using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Tells a Roblox installer that is still working from one that is done but whose window stayed open: that one held up
    /// every launch after it for minutes. The installer's own log says when it is done; without a clear answer it counts as working.
    /// </summary>
    internal static class RobloxInstaller
    {
        private const string Name = "RobloxPlayerInstaller", Done = "Installer thread completed successfully";

        /// <summary>How long after its last line a finished installer may take to start the game and close by itself.</summary>
        internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

        /// <summary>An installer makes its log in its first moments.</summary>
        private static readonly TimeSpan LogWithin = TimeSpan.FromSeconds(10);

        /// <summary>True while a Roblox installer is open that is not known to be done.</summary>
        /// <param name="Only">The process ids to look at; null for every installer.</param>
        public static bool IsWorking(int[] Only = null)
        {
            bool Working = false;

            foreach (Process Each in Process.GetProcessesByName(Name))
                using (Each) Working = Working || ((Only == null || Array.IndexOf(Only, Each.Id) >= 0) && !IsDone(Each));

            return Working;
        }

        /// <summary>
        /// Asks installers that are done to close, as the next account's Roblox may need one and a second one stops while another is
        /// open. Only asked, never forced; one that stays open anyway is not waited for longer than a moment.
        /// </summary>
        public static async Task CloseFinished()
        {
            foreach (Process Each in Process.GetProcessesByName(Name))
                using (Each)
                    try
                    {
                        if (!IsDone(Each) || !Each.CloseMainWindow()) continue;

                        Program.Logger.Info("Roblox's installer was done but still open: asked it to close");

                        for (int Try = 0; Try < 20 && !Each.HasExited; Try++) await Task.Delay(100);
                    }
                    catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // closed meanwhile, or not ours to ask
        }

        private static bool IsDone(Process Installer)
        {
            try { return IsDone(RobloxBackground.LogsFolder, Installer.StartTime.ToUniversalTime(), DateTime.UtcNow); }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return false; }
        }

        /// <summary>True when the log of the installer started then says it is done, and has said so for a moment.</summary>
        internal static bool IsDone(string Folder, DateTime StartedUtc, DateTime NowUtc)
        {
            try
            {
                // Its log is the first one made after it started: an installer that hands over to another one makes its own before that
                FileInfo Log = null;

                foreach (FileInfo Each in new DirectoryInfo(Folder).EnumerateFiles(Name + "_*.log"))
                    if (Each.CreationTimeUtc >= StartedUtc && Each.CreationTimeUtc <= StartedUtc + LogWithin && (Log == null || Each.CreationTimeUtc < Log.CreationTimeUtc)) Log = Each;

                return Log != null && EndsDone(Log.FullName) && NowUtc - File.GetLastWriteTimeUtc(Log.FullName) >= Grace;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return false; }
        }

        private static bool EndsDone(string Log)
        {
            using FileStream Open = new FileStream(Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // the installer still has it open
            byte[] End = new byte[(int)Math.Min(Open.Length, 4096)];

            Open.Seek(-End.Length, SeekOrigin.End);
            Open.ReadExactly(End);

            return Encoding.UTF8.GetString(End).Contains(Done, StringComparison.Ordinal);
        }
    }
}
