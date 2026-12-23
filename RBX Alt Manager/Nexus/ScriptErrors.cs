using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Nexus
{
    // The errors of all accounts' scripts, in the Output tab: the same error is one line, with how often and on which accounts.
    public partial class ControlledAccount
    {
        private bool HandleError(string Command, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command != "Error") return false;

            NexusServer.AddError(this, Value("Text"), Value("Trace"), int.TryParse(Value("Count"), NumberStyles.None, CultureInfo.InvariantCulture, out int Count) ? Math.Clamp(Count, 1, 1000000) : 1);
            Reply(true, null, null);

            return true;
        }
    }

    /// <summary>One error as it was when it was asked for.</summary>
    public sealed record ScriptError(long Number, string Text, string Trace, long Count, DateTime First, DateTime Last, IReadOnlyList<(ControlledAccount Account, long Count)> Accounts);

    public static partial class NexusServer
    {
        private const int MaxErrors = 200, MaxErrorLength = 500, MaxTraceLength = 2000;

        private sealed class ErrorEntry
        {
            public long Number;
            public string Text, Trace;
            public ControlledAccount By; // the first that had it, of those that are still there
            public DateTime First, Last, Shown;
            public OutputLine Line;
            public readonly Dictionary<ControlledAccount, long> Counts = new Dictionary<ControlledAccount, long>();
        }

        private static readonly Dictionary<string, ErrorEntry> ErrorList = new Dictionary<string, ErrorEntry>(StringComparer.Ordinal); // by text; under itself
        private static long ErrorNumber, ErrorVersion;

        /// <summary>Counts up with each error, so a list that is shown knows when to look again.</summary>
        public static long ErrorsVersion => System.Threading.Interlocked.Read(ref ErrorVersion);

        internal static void AddError(ControlledAccount Account, string Text, string Trace, int Count)
        {
            Text = CleanLines(Text, MaxErrorLength);

            if (Text.Length == 0) return;

            // Roblox names the character in many errors: without this, one mistake would be a line for each account
            if (!string.IsNullOrEmpty(Account.Username)) Text = CleanLines(Regex.Replace(Text, $@"(?<!\w){Regex.Escape(Account.Username)}(?!\w)", "[account]"), MaxErrorLength);

            Trace = CleanLines(Trace, MaxTraceLength);

            OutputLine Show = null;

            lock (ErrorList)
            {
                if (!ErrorList.TryGetValue(Text, out ErrorEntry Entry))
                {
                    if (ErrorList.Count >= MaxErrors)
                    {
                        // Whoever brought the most makes room: accounts whose errors are all different push out their own, not what the others have
                        ErrorEntry Oldest = ErrorList.Values.GroupBy(Each => Each.By).Select(Its => (Count: Its.Count(), First: Its.MinBy(Each => Each.Last))).OrderByDescending(Its => Its.Count).ThenBy(Its => Its.First.Last).First().First;

                        ErrorList.Remove(Oldest.Text);
                    }

                    ErrorList[Text] = Entry = new ErrorEntry { Number = ++ErrorNumber, Text = Text, By = Account, First = DateTime.Now };
                }

                Entry.Last = DateTime.Now;
                if (Trace.Length > 0) Entry.Trace = Trace;
                Entry.Counts[Account] = Entry.Counts.GetValueOrDefault(Account) + Count;
                ErrorVersion++;

                // One that goes on and on counts up where it is, or it would keep pushing the other lines away
                if (Count == 1 || Entry.Last - Entry.Shown >= TimeSpan.FromSeconds(10) || Entry.Last < Entry.Shown)
                {
                    Entry.Shown = Entry.Last;
                    Show = Entry.Line ??= new OutputLine(Now(Entry), Account);
                }
            }

            if (Show == null) return;

            WriteOutput($"{Account.Username}: {Text}{(Count > 1 ? $"  (×{Count:N0})" : "")}");
            ShowLine(Show);
        }

        private const int MaxJoined = 48; // a longer stretch without two ordinary characters next to each other is no real writing

        private static readonly System.Buffers.SearchValues<char> Plain = System.Buffers.SearchValues.Create("\n" + string.Concat(Enumerable.Range(' ', '~' - ' ' + 1).Select(Each => (char)Each)));

        /// <summary>
        /// A script's text on several lines, made safe to show: every kind of line break is one, no other control characters, and
        /// none that turn the direction of the text or can't be seen. Accents and other marks stay only where real writing has
        /// them: the window can't draw a letter with hundreds of them, nor many on letters of another script, and then the whole
        /// app ends.
        /// </summary>
        internal static string CleanLines(string Text, int Longest)
        {
            Text = (Text ?? "").Trim();

            // Nearly every line is plain letters and nothing to clean: a script that logs without end would keep the PC busy with it
            ReadOnlySpan<char> Start = Text.AsSpan(0, Math.Min(Text.Length, Longest));

            if (!Start.ContainsAnyExcept(Plain)) return Start.Trim().ToString();

            StringBuilder Clean = new StringBuilder();

            foreach (Rune Each in Text.Replace("\r\n", "\n").EnumerateRunes())
            {
                if (Clean.Length >= Longest) break;

                UnicodeCategory Kind = Rune.GetUnicodeCategory(Each);

                if (Kind is UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned) continue;

                Clean.Append(Each.Value is '\n' or '\r' or '\v' or '\f' or 0x85 or 0x2028 or 0x2029 ? "\n" : Kind == UnicodeCategory.Control ? " " : Each.ToString());
            }

            string Whole = Clean.ToString().Normalize(); // an accent and its letter are one character where there is one
            int Joined = 0, Before = 0;
            bool AfterJoining = false;

            Clean.Clear();

            foreach (Rune Each in Whole.EnumerateRunes())
            {
                UnicodeCategory Kind = Rune.GetUnicodeCategory(Each);
                bool Mark = Kind is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark;
                bool Joining = Mark || Kind is UnicodeCategory.ModifierSymbol or UnicodeCategory.ModifierLetter || Each.Value is (>= 0x1160 and <= 0x11FF) or (>= 0xD7B0 and <= 0xD7FF); // the last are the inner parts of a Korean letter

                Joined = Joining || AfterJoining ? Joined + 1 : 0;
                AfterJoining = Joining;

                if ((Mark && Each.Value >> 8 != Before >> 8) || (Joining && Joined > MaxJoined)) continue;
                if (Clean.Length + Each.Utf16SequenceLength > Longest) break;

                Clean.Append(Each.ToString());
                Before = Each.Value;
            }

            return Clean.ToString().Trim();
        }

        /// <summary>
        /// The text without what ends the app when it is drawn: hundreds of accents, or of marks that can't be seen, on one letter. All
        /// other text stays exactly as it is, also emoji: scripts compare what they get back. HiddenNames.Hide does this to
        /// nearly all that is shown; only what is shown without it needs it by itself. Any thread.
        /// </summary>
        internal static string Drawable(string Text)
        {
            if (Text == null || Text.Length <= MaxJoined) return Text;

            StringBuilder Fewer = null; // only once there is something to leave out
            int Marks = 0, At = 0;

            foreach (Rune Each in Text.EnumerateRunes())
            {
                bool Mark = Each.Value >= 0x300 && Rune.GetUnicodeCategory(Each) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format;

                Marks = Mark ? Marks + 1 : 0;

                if (Marks > MaxJoined) Fewer ??= new StringBuilder(Text, 0, At, Text.Length);
                else Fewer?.Append(Text, At, Each.Utf16SequenceLength);

                At += Each.Utf16SequenceLength;
            }

            return Fewer?.ToString() ?? Text;
        }

        private static ScriptError Now(ErrorEntry Each) => new ScriptError(Each.Number, Each.Text, Each.Trace, Each.Counts.Values.Sum(), Each.First, Each.Last, Each.Counts.OrderByDescending(One => One.Value).Select(One => (One.Key, One.Value)).ToList());

        /// <summary>Every error, the one that came last first.</summary>
        public static List<ScriptError> Errors()
        {
            lock (ErrorList)
                return ErrorList.Values.OrderByDescending(Each => Each.Last).Select(Now).ToList();
        }

        /// <summary>This account was removed from Account Control: what only it had goes, and it no longer counts for the others.</summary>
        private static void ForgetErrorsOf(ControlledAccount Account)
        {
            lock (ErrorList)
            {
                foreach (ErrorEntry Each in ErrorList.Values.ToList())
                {
                    if (!Each.Counts.Remove(Account)) continue;

                    if (Each.Counts.Count == 0) ErrorList.Remove(Each.Text);
                    else if (Each.By == Account) Each.By = Each.Counts.Keys.First();
                }

                ErrorVersion++;
            }
        }

        public static void ClearErrors()
        {
            lock (ErrorList)
            {
                ErrorList.Clear();
                ErrorVersion++;
            }
        }
    }
}
