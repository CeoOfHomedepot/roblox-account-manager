using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// The changes made since a file was last written as a whole, one line each, beside it. A line is with Windows before
    /// <see cref="Add"/> returns, so what a script was told is kept is still there after this app crashes or is ended, and within
    /// a second it is on the disk itself, for when the PC goes off. The whole file is written later and less often; the changes
    /// it holds are then dropped.
    ///
    /// Each time the whole file is written a new change file is begun ("name.changes-7"), so that writing never holds up a
    /// change. Lines say what something became, not by how much it changed: one that is in the whole file already may be read
    /// again. Every call but the last step to the disk is made under the owner's lock.
    /// </summary>
    internal sealed class ChangeLog
    {
        private const int ToDiskMs = 1000;

        private readonly string FilePath, What;
        private readonly SortedSet<long> Files = new SortedSet<long>();
        private readonly HashSet<long> Unread = new HashSet<long>(); // of those: another program kept them from being read at the start
        private long Held; // in all of them together

        private const long MostHeld = 64 * 1024 * 1024; // while the whole file cannot be written they are never dropped, and could fill the disk
        private bool Looked;
        private FileStream Current, OnItsWay; // OnItsWay: the one whose step to the disk is planned

        /// <summary>How much was added since the whole file was last begun.</summary>
        public long Length { get; private set; }

        private bool Told; // that a change could not be written: once until the whole file is, not for each

        public ChangeLog(string FilePath, string What)
        {
            this.FilePath = FilePath;
            this.What = What;
        }

        private string NameOf(long Number) => $"{FilePath}.changes-{Number}";

        private void Look()
        {
            if (Looked) return;

            string Start = Path.GetFileName(FilePath) + ".changes-";

            foreach (string Each in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(FilePath)), Start + "*"))
                if (long.TryParse(Path.GetFileName(Each).Substring(Start.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long Number)) Files.Add(Number);

            Looked = true;
        }

        /// <summary>Every change an earlier run left, oldest first. The last line can be cut off: the PC went off while it was written.</summary>
        public IEnumerable<string> Read()
        {
            Look();

            foreach (long Each in Files.ToList())
            {
                string[] Lines;

                try { Lines = (WholeFile.Read(NameOf(Each)) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Account Control: could not read some of the newest changes of {What}, so they are kept as \"{Path.GetFileName(NameOf(Each))}.unread\": {x.Message}");
                    Unread.Add(Each);
                    continue;
                }

                foreach (string Line in Lines) yield return Line;
            }
        }

        /// <summary>Writes one change (a line without line breaks). Returns false when that failed; the whole file has to be written then.</summary>
        public bool Add(string Line)
        {
            try
            {
                if (Held > MostHeld) throw new IOException("there is too much that could not be written yet");

                if (Current == null)
                {
                    Look();

                    long Number = Files.Count == 0 ? 1 : Files.Max + 1;

                    Current = new FileStream(NameOf(Number), FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 0); // 0: nothing waits in this app's own memory
                    Files.Add(Number);
                }

                byte[] Bytes = Encoding.UTF8.GetBytes(Line + "\n");

                Current.Write(Bytes, 0, Bytes.Length);
                Length += Bytes.Length;
                Held += Bytes.Length;
                PlanToDisk();

                return true;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                if (!Told) Program.Logger.Error($"Account Control: could not write down a change of {What}: {x.Message}");

                Told = true;
                Close(); // half a line may be there: the next one goes into a new file

                return false;
            }
        }

        private void PlanToDisk()
        {
            FileStream Now = Current;

            if (System.Threading.Interlocked.Exchange(ref OnItsWay, Now) == Now) return;

            Task.Delay(ToDiskMs).ContinueWith(_ =>
            {
                System.Threading.Interlocked.CompareExchange(ref OnItsWay, null, Now); // first: what is added from here on plans the next one

                try
                {
                    try { Now.Flush(true); }
                    catch (ObjectDisposedException) // the whole file is being written, which can take a while
                    {
                        using (FileStream Again = new FileStream(Now.Name, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) Again.Flush(true);
                    }
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { } // it was written, and this one is gone
            }, TaskScheduler.Default);
        }

        private void Close()
        {
            FileStream Old = Current;

            Current = null;

            try { Old?.Dispose(); } catch (IOException) { }
        }

        /// <summary>The whole file is about to be written from what there is now. Changes from here on go into a new file. Pass the result to <see cref="Drop"/>.</summary>
        public long Cut()
        {
            Close();
            Length = 0;
            Told = false;

            return Files.Count == 0 ? 0 : Files.Max;
        }

        /// <summary>That whole file is on the disk: the changes up to there are in it.</summary>
        public void Drop(long UpTo)
        {
            foreach (long Each in Files.Where(Number => Number <= UpTo).ToList())
                try
                {
                    if (Unread.Contains(Each)) File.Move(NameOf(Each), NameOf(Each) + ".unread", true);
                    else File.Delete(NameOf(Each));

                    Files.Remove(Each);
                    Unread.Remove(Each);
                }
                // The later ones stay too, and all are tried again next time. Reading them again at the next start does no harm as
                // long as none is missing after them: an old one alone would bring back what has changed since.
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return; }

            Held = Length;
        }
    }

    internal static class WholeFile
    {
        /// <summary>
        /// Reads a file, or gives null when there is none. A virus scanner or a backup may have it open for a moment, so it is
        /// tried for three seconds before that is an error.
        /// </summary>
        public static string Read(string FilePath)
        {
            for (int Try = 1; ; Try++)
                try
                {
                    using (FileStream Disk = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader Source = new StreamReader(Disk))
                        return Source.ReadToEnd();
                }
                catch (Exception x) when (x is FileNotFoundException || x is DirectoryNotFoundException) { return null; }
                catch (Exception x) when ((x is IOException || x is UnauthorizedAccessException) && Try < 30) { System.Threading.Thread.Sleep(100); }
        }

        /// <summary>Puts a file that could not be read out of the way instead of writing over it. Throws while that is not possible either.</summary>
        public static void SetAside(string FilePath)
        {
            if (File.Exists(FilePath)) File.Move(FilePath, $"{FilePath}.unread-{DateTime.Now:yyyyMMddHHmmss}", true);
        }

        /// <summary>Writes a file so that it is never half there: beside it first, really on the disk, and then in its place.</summary>
        public static void Write(string FilePath, Action<TextWriter> Content)
        {
            string Fresh = FilePath + ".new";

            using (FileStream Disk = new FileStream(Fresh, FileMode.Create, FileAccess.Write, FileShare.None))
            using (StreamWriter Target = new StreamWriter(Disk, new UTF8Encoding(false)))
            {
                Content(Target);
                Target.Flush();
                Disk.Flush(true); // or the PC going off could leave an empty file
            }

            File.Move(Fresh, FilePath, true);
        }
    }
}
