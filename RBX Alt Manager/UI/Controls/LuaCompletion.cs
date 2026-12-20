using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>One suggestion of the script editor: what is written, and a line that explains it.</summary>
    internal sealed class LuaSuggestion : ICompletionData
    {
        public LuaSuggestion(string Text, string About, double Priority = 0)
        {
            this.Text = Text;
            Description = About;
            this.Priority = Priority;
        }

        public ImageSource Image => null;
        public string Text { get; }
        public object Content => Text;
        public object Description { get; }
        public double Priority { get; }

        public void Complete(TextArea Area, ISegment Typed, EventArgs e) => Area.Document.Replace(Typed, Text);
    }

    /// <summary>What the script editor can suggest, and when.</summary>
    internal static class LuaSuggestions
    {
        // The app's own functions (AppScripts). Those marked as methods can also be written on an account: Account:Launch(...)
        private static readonly (string Name, string About, bool Method)[] AppFunctions =
        {
            ("GetAccounts", "GetAccounts(Filter)  ->  list of accounts\nAll accounts, or those that fit a name or a table such as { Group = \"Farmers\", Connected = false }.", false),
            ("GetAccount", "GetAccount(Username)  ->  account or nil", false),
            ("Launch", "Launch(Account, PlaceId, JobId)  ->  true, or false and the reason\nStarts Roblox for the account and waits until it has been started.", true),
            ("Close", "Close(Accounts)  ->  how many were closed\nCloses the Roblox that was launched for these accounts.", true),
            ("WaitForConnection", "WaitForConnection(Accounts, Seconds = 120)  ->  true, or false and who is missing\nWaits until their clients are connected to Account Control.", true),
            ("WaitForReady", "WaitForReady(Accounts, Seconds = 120)  ->  true, or false and who is missing\nWaits until their own scripts called Nexus:SetReady().", true),
            ("WaitForDisconnect", "WaitForDisconnect(Accounts, Seconds = 120)  ->  true, or false and who is still there", true),
            ("IsConnected", "IsConnected(Accounts)  ->  true or false", true),
            ("IsReady", "IsReady(Accounts)  ->  true or false", true),
            ("AddToAccountControl", "AddToAccountControl(Accounts)  ->  how many were new\nPuts accounts in Account Control's list, so their clients can connect.", true),
            ("Execute", "Execute(Accounts, Code)  ->  how many clients it was sent to\nRuns code in the connected clients of these accounts.", true),
            ("Message", "Message(Accounts, Text)  ->  how many clients got it\nArrives in their scripts as Nexus.AccountMessage.", true),
            ("SetAlias", "SetAlias(Accounts, Text)  ->  how many accounts it was set on\nChanges their alias and saves it. \"\" clears it.", true),
            ("Wait", "Wait(Seconds)  ->  how long it really was", false),
            ("Stop", "Stop()\nEnds this script.", false),
        };

        private static readonly (string Name, string About)[] AccountFields =
        {
            ("Username", "The account's username"), ("DisplayName", "The name Roblox shows for it"), ("Alias", "Its alias"), ("Description", "Its description"),
            ("Group", "The group it is in"), ("UserId", "Its Roblox user id"), ("SignedIn", "true when the account is signed in here"),
            ("InAccountControl", "true when it is in Account Control's list"), ("Connected", "true while its client is connected to Account Control"),
            ("Ready", "true once its own script called Nexus:SetReady()"), ("JobId", "The server it is in, while connected"), ("LockedBy", "The account that holds it, or \"\""),
        };

        private static readonly (string Name, string About)[] FilterKeys =
        {
            ("Group", "Group = \"Farmers\""), ("Username", "Username = \"name\""), ("Alias", "Alias = \"alias\""), ("Description", "Description = \"text it contains\""),
            ("Match", "Match = \"fits username, group, alias or description\""), ("Connected", "Connected = true or false"), ("Ready", "Ready = true or false"),
            ("InAccountControl", "InAccountControl = true or false"), ("SignedIn", "SignedIn = true or false"),
            ("Exclude", "Exclude = { Group = \"Mains\", Alias = \"Done\" }\nLeaves out every account that fits any of these."),
        };

        private static readonly (string Name, string About)[] Globals =
        {
            ("print", "print(...)\nShows values in the output below."), ("pairs", "pairs(Table)\nfor Key, Value in pairs(Table) do"), ("ipairs", "ipairs(List)\nfor Index, Value in ipairs(List) do"),
            ("tostring", "tostring(Value)  ->  text"), ("tonumber", "tonumber(Text)  ->  number or nil"), ("type", "type(Value)  ->  \"string\", \"number\", \"table\", ..."),
            ("pcall", "pcall(Function, ...)  ->  true and its results, or false and the error"), ("error", "error(Message)\nEnds the script (or the pcall around it) with a message."),
            ("assert", "assert(Value, Message)"), ("select", "select(Index, ...)"), ("unpack", "unpack(List)  ->  its values"), ("next", "next(Table, Key)"),
            ("string", "Text functions: string.format, string.find, ..."), ("table", "List functions: table.insert, table.concat, ..."), ("math", "Number functions: math.random, math.floor, ..."),
            ("os", "Time functions: os.time, os.clock, os.date"), ("bit32", "Bit functions"),
            ("local", "local Name = Value"), ("function", "function Name(...) ... end"), ("return", "return Value"), ("while", "while Condition do ... end"),
            ("repeat", "repeat ... until Condition"), ("break", "Leaves the loop"),
            ("then", "if Condition then"), ("true", "true"), ("false", "false"),
        };

        private static readonly Dictionary<string, string[]> Libraries = new Dictionary<string, string[]>
        {
            ["string"] = new[] { "byte", "char", "find", "format", "gmatch", "gsub", "len", "lower", "match", "rep", "reverse", "sub", "upper" },
            ["table"] = new[] { "concat", "insert", "pack", "remove", "sort", "unpack" },
            ["math"] = new[] { "abs", "ceil", "floor", "fmod", "huge", "max", "min", "pi", "random", "randomseed", "sqrt", "sin", "cos", "tan", "exp", "log", "pow", "modf", "deg", "rad" },
            ["os"] = new[] { "clock", "date", "difftime", "time" },
            ["bit32"] = new[] { "band", "bor", "bxor", "bnot", "lshift", "rshift", "arshift", "extract", "replace", "btest", "lrotate", "rrotate" },
        };

        private static readonly HashSet<string> Keywords = new HashSet<string> { "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while" };

        private static readonly Regex Words = new Regex(@"[A-Za-z_][A-Za-z0-9_]{2,}", RegexOptions.Compiled);

        private static bool IsWordPart(char Letter) => char.IsLetterOrDigit(Letter) || Letter == '_';

        /// <summary>
        /// What fits at the caret: the suggestions, and where the word being typed starts. Null when there is nothing to
        /// suggest, as inside a comment or a piece of text.
        /// </summary>
        public static List<LuaSuggestion> At(TextDocument Document, int Caret, out int Start)
        {
            Start = Caret;

            while (Start > 0 && IsWordPart(Document.GetCharAt(Start - 1))) Start--;

            string Typed = Document.GetText(Start, Caret - Start);
            DocumentLine Line = Document.GetLineByOffset(Caret);
            string Before = Document.GetText(Line.Offset, Start - Line.Offset);

            if (Typed.Length > 0 && char.IsDigit(Typed[0])) return null; // a number
            if (Keywords.Contains(Typed)) return null;                   // a finished word of the language: Enter after it must stay a new line
            if (Caret < Document.TextLength && IsWordPart(Document.GetCharAt(Caret))) return null; // in the middle of a word: taking a suggestion would leave its tail behind
            if (LuaBlocks.InTextOrComment(Document.Text, Start)) return null;

            char Joint = Before.Length > 0 ? Before[Before.Length - 1] : ' ';
            IEnumerable<LuaSuggestion> Found;

            if (Joint == ':' && !Before.EndsWith("::"))
                Found = AppFunctions.Where(Each => Each.Method).Select(Each => new LuaSuggestion(Each.Name, "On an account:\n" + Each.About.Replace("(Account, ", "(").Replace("(Accounts, ", "(").Replace("(Accounts)", "()"), 1))
                    .Concat(Libraries["string"].Select(Each => new LuaSuggestion(Each, $"On text: string.{Each}")));
            else if (Joint == '.' && !Before.EndsWith(".."))
            {
                int End = Before.Length - 1, Begin = End;

                while (Begin > 0 && IsWordPart(Before[Begin - 1])) Begin--;

                string Owner = Before.Substring(Begin, End - Begin);

                if (Owner.Length == 0 || char.IsDigit(Owner[0])) return null; // "1." is a number being typed

                Found = Libraries.TryGetValue(Owner, out string[] Members)
                    ? Members.Select(Each => new LuaSuggestion(Each, $"{Owner}.{Each}"))
                    : AccountFields.Select(Each => new LuaSuggestion(Each.Name, Each.About));
            }
            else
            {
                if (Typed.Length < 2) return null; // one letter says too little

                List<LuaSuggestion> All = new List<LuaSuggestion>();

                if (InsideFilter(Before)) All.AddRange(FilterKeys.Select(Each => new LuaSuggestion(Each.Name, Each.About, 2)));

                All.AddRange(AppFunctions.Select(Each => new LuaSuggestion(Each.Name, Each.About, 1)));
                All.AddRange(Globals.Select(Each => new LuaSuggestion(Each.Name, Each.About)));

                // The script's own names: whatever word it already uses somewhere else
                string Text = Document.Text;
                HashSet<string> Known = new HashSet<string>(All.Select(Each => Each.Text));

                foreach (Match Each in Words.Matches(Text.Length > 200000 ? Text.Substring(0, 200000) : Text))
                    if (!(Each.Index == Start && Each.Length == Typed.Length) && !Keywords.Contains(Each.Value) && Known.Add(Each.Value))
                        All.Add(new LuaSuggestion(Each.Value, "Used in this script"));

                Found = All;
            }

            List<LuaSuggestion> Fitting = Found.Where(Each => Each.Text.StartsWith(Typed, StringComparison.OrdinalIgnoreCase))
                .GroupBy(Each => Each.Text).Select(Same => Same.First())
                .OrderByDescending(Each => Each.Priority).ThenBy(Each => Each.Text, StringComparer.OrdinalIgnoreCase).ToList();

            // Nothing to offer, or only the very word that is there already
            if (Fitting.Count == 0 || (Fitting.Count == 1 && Fitting[0].Text == Typed)) return null;

            return Fitting;
        }

        // Whether the caret sits in the table given to GetAccounts, where the filter names belong: GetAccounts({ Gr|
        // Inside GetAccounts' { ... }, or inside an Exclude = { ... } in it (also a { ... } in Exclude's list)
        private static bool InsideFilter(string Before)
        {
            List<int> Opened = new List<int>();

            for (int At = 0; At < Before.Length; At++)
                if (Before[At] == '{') Opened.Add(At);
                else if (Before[At] == '}' && Opened.Count > 0) Opened.RemoveAt(Opened.Count - 1);

            for (int Level = Opened.Count - 1; Level >= 0; Level--)
            {
                string Ahead = Before.Substring(0, Opened[Level]);

                if (Regex.IsMatch(Ahead, @"GetAccounts\s*\(?\s*$")) return true;
                if (!Regex.IsMatch(Ahead, @"(Exclude\s*=|[{,])\s*$")) return false;
            }

            return false;
        }
    }
}
