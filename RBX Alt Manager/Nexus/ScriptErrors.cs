using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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
            static string Cut(string Of, int Most) => Of.Length <= Most ? Of : Of.Substring(0, char.IsHighSurrogate(Of[Most - 1]) ? Most - 1 : Most);

            Text = Cut(Text?.Trim() ?? "", MaxErrorLength);

            if (Text.Length == 0) return;

            Trace = Cut(Trace?.Trim() ?? "", MaxTraceLength);

            OutputLine Show = null;

            lock (ErrorList)
            {
                if (!ErrorList.TryGetValue(Text, out ErrorEntry Entry))
                {
                    if (ErrorList.Count >= MaxErrors)
                    {
                        // An account whose errors are all different pushes out its own, not what the others have
                        ErrorEntry Oldest = ErrorList.Values.Where(Each => Each.Counts.Count == 1 && Each.Counts.ContainsKey(Account)).MinBy(Each => Each.Last) ?? ErrorList.Values.MinBy(Each => Each.Last);

                        ErrorList.Remove(Oldest.Text);
                    }

                    ErrorList[Text] = Entry = new ErrorEntry { Number = ++ErrorNumber, Text = Text, First = DateTime.Now };
                }

                Entry.Last = DateTime.Now;
                if (Trace.Length > 0) Entry.Trace = Trace;
                Entry.Counts[Account] = Entry.Counts.GetValueOrDefault(Account) + Count;
                ErrorVersion++;

                // One that goes on and on counts up where it is, or it would keep pushing the other lines away
                if (Count == 1 || Entry.Last - Entry.Shown >= TimeSpan.FromSeconds(10) || Entry.Last < Entry.Shown)
                {
                    Entry.Shown = Entry.Last;
                    Show = Entry.Line ??= new OutputLine(Now(Entry));
                }
            }

            if (Show == null) return;

            WriteOutput($"{Account.Username}: {Text}{(Count > 1 ? $"  (×{Count:N0})" : "")}");
            ShowLine(Show);
        }

        private static ScriptError Now(ErrorEntry Each) => new ScriptError(Each.Number, Each.Text, Each.Trace, Each.Counts.Values.Sum(), Each.First, Each.Last, Each.Counts.OrderByDescending(One => One.Value).Select(One => (One.Key, One.Value)).ToList());

        /// <summary>Every error, the one that came last first.</summary>
        public static List<ScriptError> Errors()
        {
            lock (ErrorList)
                return ErrorList.Values.OrderByDescending(Each => Each.Last).Select(Now).ToList();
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
