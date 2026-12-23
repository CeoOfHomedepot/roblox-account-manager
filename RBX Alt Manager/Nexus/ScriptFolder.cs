using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>Scripts kept as .lua files in a folder next to the app, one file each, by name.</summary>
    public sealed class ScriptFolder
    {
        public const string Extension = ".lua";
        private const int MaxScriptBytes = 1024 * 1024;

        private readonly string Name;
        private readonly object Files = new object(); // one at a time: Windows does not replace or delete a file that is being read, and accounts can load one without end

        public ScriptFolder(string Name) => this.Name = Name;

        public string Folder => Path.Combine(Program.DataFolder, Name);

        /// <summary>Whether a script may be called this: it becomes a file name.</summary>
        public static bool IsName(string Name) =>
            !string.IsNullOrWhiteSpace(Name) && Name.Length <= 60 && Name == Name.Trim() && Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !Name.StartsWith(".") && !Name.EndsWith(".") && !ReservedNames.Contains(Name.Split('.')[0].TrimEnd().ToUpperInvariant());

        private static readonly HashSet<string> ReservedNames = new HashSet<string>
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "CONIN$", "CONOUT$", // Windows takes these for devices as well
        };

        private string PathOf(string Name)
        {
            if (!IsName(Name)) throw new ArgumentException("That is not a usable script name.");

            return Path.Combine(Folder, Name + Extension);
        }

        public List<string> Saved()
        {
            try
            {
                if (!Directory.Exists(Folder)) return new List<string>();

                return Directory.GetFiles(Folder, "*" + Extension).Select(Path.GetFileNameWithoutExtension).Where(IsName)
                    .OrderBy(Name => Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Scripts: could not list {Folder}: {x.Message}");

                return new List<string>();
            }
        }

        public string Read(string Name)
        {
            string Target = PathOf(Name);

            lock (Files)
            {
                if (new FileInfo(Target).Length > MaxScriptBytes) throw new IOException("That script is larger than 1 MB.");

                return File.ReadAllText(Target);
            }
        }

        public void Save(string Name, string Code)
        {
            string Target = PathOf(Name);

            if (Encoding.UTF8.GetByteCount(Code ?? string.Empty) > MaxScriptBytes) throw new IOException("That script is larger than 1 MB.");

            string Part = Target + ".part"; // swapped in when complete: a full disk or a crash never leaves half a script to run

            lock (Files)
            {
                Directory.CreateDirectory(Folder);

                try
                {
                    File.WriteAllText(Part, Code ?? string.Empty, new UTF8Encoding(false));

                    for (int Try = 1; ; Try++)
                        try { File.Move(Part, Target, true); break; }
                        catch (Exception x) when (Try < 8 && (x is IOException || x is UnauthorizedAccessException)) { Thread.Sleep(30); } // an antivirus or a backup reads the old one for a moment
                }
                catch { try { File.Delete(Part); } catch { } throw; }
            }
        }

        public void Delete(string Name)
        {
            string Target = PathOf(Name);

            lock (Files)
                if (File.Exists(Target)) File.Delete(Target);
        }

        /// <summary>Gives a saved script another name. Fails when that name is taken by a different script.</summary>
        public void Rename(string Name, string To)
        {
            string Source = PathOf(Name), Target = PathOf(To);

            if (!string.Equals(Name, To, StringComparison.OrdinalIgnoreCase) && File.Exists(Target)) throw new IOException($"There is already a script called {To}.");

            lock (Files) File.Move(Source, Target);
        }

        public bool Exists(string Name) => IsName(Name) && File.Exists(PathOf(Name));

        /// <summary>When the saved script was last written, to notice that it was changed outside the app.</summary>
        public DateTime Written(string Name)
        {
            try { return Exists(Name) ? File.GetLastWriteTimeUtc(PathOf(Name)) : DateTime.MinValue; }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return DateTime.MinValue; }
        }
    }
}
