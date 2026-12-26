using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager
{
    /// <summary>One setting as it is saved: its name, its text, and the line of explanation above it, if any.</summary>
    public readonly record struct SavedSetting(string Name, string Value, string Note);

    /// <summary>
    /// The settings under one [heading]. Safe to use from any thread: reading takes no lock, because timers and background
    /// threads read settings all the time, and only the rare changes wait for each other.
    /// </summary>
    public sealed class SettingsGroup(string Heading)
    {
        // Never changed after it is made, so a reader can't see half a change. Order keeps the file in the order things were added.
        private sealed record Entry(string Value, string Note, long Order);

        private readonly ConcurrentDictionary<string, Entry> Entries = new ConcurrentDictionary<string, Entry>(1, 7, StringComparer.Ordinal);
        private readonly Lock Changing = new Lock();
        private long LastOrder;

        public string Heading { get; } = Heading;

        /// <summary>The settings as they are now, in the order they were added.</summary>
        public SavedSetting[] All =>
            Entries.ToArray().OrderBy(Each => Each.Value.Order).Select(Each => new SavedSetting(Each.Key, Each.Value.Value, Each.Value.Note)).ToArray();

        /// <summary>The text of a setting, or null when it is not there.</summary>
        public string Get(string Key) => Key != null && Entries.TryGetValue(Key, out Entry Found) ? Found.Value : null;

        /// <summary>A setting as a number, true/false and so on. Missing or damaged gives that type's empty value (0, false, null).</summary>
        public T Get<T>(string Key) => TryConvert(Get(Key), out T Result) ? Result : default;

        /// <summary>A setting as a number, true/false and so on, or the other value when it is missing or damaged.</summary>
        public T Get<T>(string Key, T Otherwise) where T : struct => TryConvert(Get(Key), out T Result) ? Result : Otherwise;

        public bool Has(string Key) => Get(Key) != null;

        /// <summary>
        /// Adds or changes a setting; an empty value removes it. A changed one keeps its place, and its note unless a new one is given.
        /// Names the file could not give back (they would read as a note, a heading or another setting) are not kept.
        /// </summary>
        public void Set(string Key, string Text, string Note = null)
        {
            if (string.IsNullOrWhiteSpace(Text)) Remove(Key);
            else if (CanBeSaved(Key))
                lock (Changing)
                {
                    Entries.TryGetValue(Key, out Entry Old);
                    Entries[Key] = new Entry(Text, Note ?? Old?.Note, Old?.Order ?? ++LastOrder);
                }
        }

        public void Remove(string Key)
        {
            if (Key == null) return;

            lock (Changing) Entries.TryRemove(Key, out _); // with the lock: a change being made to it right now would otherwise bring it back
        }

        private static bool CanBeSaved(string Key) =>
            !string.IsNullOrWhiteSpace(Key) && Key[0] is not (';' or '#' or '[' or '\uFEFF') && !char.IsWhiteSpace(Key[0]) && !char.IsWhiteSpace(Key[^1]) && Key.AsSpan().IndexOfAny('=', '\r', '\n') < 0;

        /// <summary>Adds what the file holds for this group. Nothing when it is empty.</summary>
        internal void WriteTo(StringBuilder File)
        {
            SavedSetting[] Now = All;

            if (Now.Length > 0) File.Append('[').Append(OneLine(Heading)).Append("]\r\n");

            foreach ((string Key, string Value, string Note) in Now)
            {
                if (!string.IsNullOrWhiteSpace(Note)) File.Append("# ").Append(OneLine(Note)).Append("\r\n");

                File.Append(Key).Append('=').Append(OneLine(Value)).Append("\r\n");
            }

            if (Now.Length > 0) File.Append("\r\n");
        }

        /// <summary>A line break in a value would start a new line in the file, which would be read as another setting.</summary>
        private static string OneLine(string Text) => Text == null || Text.AsSpan().IndexOfAny('\r', '\n') < 0 ? Text : Text.Replace('\r', ' ').Replace('\n', ' ');

        // The usual types are read directly, without boxing or exceptions: this runs on every timer tick, damaged file or not.
        private static bool TryConvert<T>(string Text, out T Result)
        {
            Result = default;

            if (Text is null) return false;

            if (typeof(T) == typeof(string)) { Result = (T)(object)Text; return true; }

            if (typeof(T) == typeof(bool)) return bool.TryParse(Text, out bool Yes) && Take(Yes, out Result);
            if (typeof(T) == typeof(int)) return int.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int Small) && Take(Small, out Result);
            if (typeof(T) == typeof(long)) return long.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long Large) && Take(Large, out Result);
            if (typeof(T) == typeof(decimal)) return decimal.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal Exact) && Take(Exact, out Result);
            if (typeof(T) == typeof(double)) return double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double Broken) && double.IsFinite(Broken) && Take(Broken, out Result);

            try { return TypeDescriptor.GetConverter(typeof(T)).ConvertFromInvariantString(Text) is T Read && Take(Read, out Result); }
            catch (Exception) { return false; } // the converters throw all kinds of errors on text they can't read, some wrapped in a bare Exception
        }

        // T is what was read, which the compiler can't see. Through object, which costs nothing once compiled for the type.
        private static bool Take<TRead, T>(TRead Value, out T Result)
        {
            Result = (T)(object)Value;

            return true;
        }
    }

    /// <summary>
    /// The settings file (RAMSettings.ini): [groups] of name=value lines. Lines starting with ; or # are notes.
    /// Safe to use and save from any thread.
    /// </summary>
    public sealed class SettingsStore
    {
        // One save at a time in the whole app: two would write the same temporary file, and the older text could win.
        private static readonly Lock OneSave = new Lock();

        private readonly List<SettingsGroup> Groups = new List<SettingsGroup>(); // about ten, so looking through them is as quick as a dictionary; locked while used

        /// <summary>The groups there are now, in the order of the file.</summary>
        public SettingsGroup[] All { get { lock (Groups) return Groups.ToArray(); } }

        /// <summary>Reads a file, by default from the app's data folder. Throws the usual file errors when it can't be read.</summary>
        public static SettingsStore Open(string FileName)
        {
            using StreamReader Reader = new StreamReader(Path.Combine(Program.DataFolder ?? string.Empty, FileName));

            return Read(Reader);
        }

        public static SettingsStore Read(TextReader From)
        {
            SettingsStore Store = new SettingsStore();
            SettingsGroup Current = null;

            while (From.ReadLine() is string Line)
            {
                Line = Line.Trim().TrimStart('\uFEFF'); // the mark some editors put at the start of a file

                if (Line.Length == 0 || Line[0] is ';' or '#') continue;

                if (Line[0] == '[' && Line[^1] == ']')
                {
                    string Heading = Line[1..^1].Trim();

                    Current = Store.Group(Heading == "RBX Alt Manager" ? "Roblox Account Manager" : Heading); // what the app was called in its first versions
                }
                else if (Line.IndexOf('=') is > 0 and int Split) Current?.Set(Line[..Split].TrimEnd(), Line[(Split + 1)..].TrimStart()); // an empty name or value is not kept
            }

            return Store;
        }

        /// <summary>The group with this heading, added when there is none yet.</summary>
        public SettingsGroup Group(string Heading)
        {
            Heading ??= string.Empty;

            lock (Groups)
            {
                SettingsGroup Found = Groups.Find(Each => Each.Heading == Heading);

                if (Found == null) Groups.Add(Found = new SettingsGroup(Heading));

                return Found;
            }
        }

        public void RemoveGroup(string Heading)
        {
            lock (Groups) Groups.RemoveAll(Each => Each.Heading == Heading);
        }

        /// <summary>What the file holds.</summary>
        public string FileText()
        {
            StringBuilder Text = new StringBuilder(4096);

            foreach (SettingsGroup Each in All) Each.WriteTo(Text);

            return Text.ToString();
        }

        /// <summary>
        /// Saves to a file, by default in the app's data folder. The text goes to a temporary file that then takes the old one's
        /// place, so a full disk or a crash halfway never leaves a cut-off settings file.
        /// </summary>
        public void SaveAs(string FileName)
        {
            if (string.IsNullOrEmpty(Program.DataFolder))
            {
                Program.Logger.Error($"Can't save {FileName}: the app's folder is not known");
                return;
            }

            string Target = Path.Combine(Program.DataFolder, FileName), Part = Target + ".tmp";

            lock (OneSave)
            {
                byte[] Text = Encoding.UTF8.GetBytes(FileText()); // read inside the lock, so the last save to finish has the newest settings

                try
                {
                    using (FileStream Stream = new FileStream(Part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough)) Stream.Write(Text);

                    File.Move(Part, Target, true);
                }
                catch
                {
                    try { File.Delete(Part); } catch { }
                    throw;
                }
            }
        }
    }
}
