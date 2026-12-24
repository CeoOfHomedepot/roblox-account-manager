using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What a line of the release notes tells. <see cref="Note"/> is a line without a sign, as all of them were up to 4.3.</summary>
    public enum NoteKind { Note, Added, Changed, Removed }

    /// <summary>One line of the release notes: "+ **Name** - text".</summary>
    public sealed class NoteLine
    {
        public NoteKind Kind;
        public string Name = string.Empty; // empty for a line without a bold name
        public string Text = string.Empty;
    }

    /// <summary>The lines under one header. The title is empty for lines above the first header.</summary>
    public sealed class NoteGroup
    {
        public string Title = string.Empty;
        public List<NoteLine> Lines = new List<NoteLine>();
    }

    /// <summary>
    /// Reads the Markdown of a release's notes, which tools/release_notes.py writes: a header for each feature, and under it
    /// "- **+** **Name** - text" for what was added, with ~ for changed and - for removed. (On GitHub a bare + or - would only be a dot.)
    /// </summary>
    public static class ReleaseNotes
    {
        private static readonly Regex Link = new Regex(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
        private static readonly Regex Emphasis = new Regex(@"(\*\*|__|`)", RegexOptions.Compiled);
        private static readonly Regex Signed = new Regex(@"^(?:[-*]\s+\*\*([+~-])\*\*|([+~]))\s+(.+)$", RegexOptions.Compiled);
        private static readonly Regex Named = new Regex(@"^\*\*(.+?)\*\*(?:\s*[-–—:]\s+(.*))?$", RegexOptions.Compiled);

        public static List<NoteGroup> Parse(string Notes)
        {
            List<NoteGroup> Groups = new List<NoteGroup>();

            foreach (string Raw in (Notes ?? string.Empty).Split('\n'))
            {
                string Line = Raw.Trim();

                if (Line.Length == 0) continue;

                if (Line[0] == '#')
                {
                    Groups.Add(new NoteGroup { Title = Plain(Line.TrimStart('#')) });
                    continue;
                }

                if (Groups.Count == 0) Groups.Add(new NoteGroup());

                Groups[^1].Lines.Add(ParseLine(Line));
            }

            Groups.RemoveAll(Group => Group.Lines.Count == 0);

            return Groups;
        }

        public static int Count(IEnumerable<NoteGroup> Groups, NoteKind Kind) => Groups.Sum(Group => Group.Lines.Count(Line => Line.Kind == Kind));

        private static NoteLine ParseLine(string Line)
        {
            Match Sign = Signed.Match(Line);

            if (!Sign.Success)
            {
                bool Bullet = Line.Length > 2 && (Line[0] == '-' || Line[0] == '*') && Line[1] == ' ';

                return new NoteLine { Text = Plain(Bullet ? Line.Substring(2) : Line) };
            }

            NoteLine Result = new NoteLine
            {
                Kind = (Sign.Groups[1].Value + Sign.Groups[2].Value) switch { "+" => NoteKind.Added, "-" => NoteKind.Removed, _ => NoteKind.Changed }
            };

            Match Name = Named.Match(Sign.Groups[3].Value);

            if (Name.Success)
            {
                Result.Name = Plain(Name.Groups[1].Value);
                Result.Text = Plain(Name.Groups[2].Value);

                // Shown on a line of its own, below the name
                if (Result.Text.Length > 0) Result.Text = char.ToUpper(Result.Text[0]) + Result.Text.Substring(1);
            }
            else Result.Text = Plain(Sign.Groups[3].Value);

            return Result;
        }

        private static string Plain(string Markdown) => Emphasis.Replace(Link.Replace(Markdown, "$1"), string.Empty).Trim();
    }
}
