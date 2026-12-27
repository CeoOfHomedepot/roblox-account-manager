using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.UI
{
    /// <summary>What a function takes and gives back, and what it does: shown while a call to it is being written.</summary>
    internal sealed class LuaSignature(string Name, string[] Parameters, string Returns, string About)
    {
        public string Name { get; } = Name;                   // as written: GetAccounts, string.format, Account:Launch
        public string[] Parameters { get; } = Parameters;     // "Seconds = 120" shows a default, "..." any number of values
        public string Returns { get; } = Returns;             // null when it gives nothing back
        public string About { get; } = About;

        /// <summary>One line: Name(A, B)  ->  what it gives back.</summary>
        public string Line => $"{Name}({string.Join(", ", Parameters)})" + (Returns == null ? "" : $"  ->  {Returns}");

        /// <summary>The line, and what it does below it (what the suggestion list shows).</summary>
        public string Describe() => About == null ? Line : Line + "\n" + About;

        /// <summary>Which parameter the Nth value of a call (0 first) goes to, or -1 past the last one.</summary>
        public int ParameterFor(int Argument)
        {
            if (Parameters.Length == 0) return -1;
            if (Argument < Parameters.Length) return Argument;

            return Parameters[Parameters.Length - 1] == "..." ? Parameters.Length - 1 : -1;
        }
    }

    /// <summary>The functions the script editor knows the shape of, and where in a call the caret is.</summary>
    internal static class LuaSignatures
    {
        private static LuaSignature S(string Name, string Parameters, string Returns, string About) =>
            new LuaSignature(Name, Parameters.Length == 0 ? Array.Empty<string>() : Parameters.Split(new[] { ", " }, StringSplitOptions.None), Returns, About);

        // The app's own functions (AppScripts). Those whose first value is Account(s) also work written on an account.
        public static readonly LuaSignature[] App =
        {
            S("GetAccounts", "Filter", "list of accounts", "All accounts, or those that fit a name or a table such as { Group = \"Farmers\", Exclude = { Alias = \"Done\" } }."),
            S("GetAccount", "Username", "account or nil", "One account by its username."),
            S("Launch", "Account, PlaceId, JobId", "true, or false and the reason", "Starts Roblox for the account in that game (and server, with a JobId) and waits until it has been started."),
            S("Close", "Accounts", "how many were closed", "Closes the Roblox that was launched for these accounts."),
            S("WaitForConnection", "Accounts, Seconds = 120", "true, or false and who is missing", "Waits until their clients are connected to Account Control."),
            S("WaitForReady", "Accounts, Seconds = 120", "true, or false and who is missing", "Waits until their own scripts called Hive:SetReady()."),
            S("WaitForDisconnect", "Accounts, Seconds = 120", "true, or false and who is still there", "Waits until their clients have left Account Control."),
            S("IsConnected", "Accounts", "true or false", "Whether every one of them is connected to Account Control right now."),
            S("IsReady", "Accounts", "true or false", "Whether every one of them has called Hive:SetReady()."),
            S("AddToAccountControl", "Accounts", "how many were new", "Puts accounts in Account Control's list, so their clients can connect."),
            S("Execute", "Accounts, Code", "how many clients it was sent to", "Runs code in the connected clients of these accounts."),
            S("Message", "Accounts, Text", "how many clients got it", "Arrives in their scripts as Hive.AccountMessage."),
            S("SetAlias", "Accounts, Text", "how many accounts it was set on", "Changes their alias and saves it. \"\" clears it."),
            S("OnMessage", "Function", "a function that ends it", "Calls function(Account, Message) when an account's script uses Hive:TellManager."),
            S("OnConnect", "Function", "a function that ends it", "Calls function(Account) when an account's client connects to Account Control."),
            S("OnDisconnect", "Function", "a function that ends it", "Calls function(Account) when an account's client is gone."),
            S("OnReady", "Function", "a function that ends it", "Calls function(Account) when an account's script calls Hive:SetReady()."),
            S("Every", "Seconds, Function", "a function that ends it", "Calls the function again and again, with that long in between."),
            S("Time", "When", "a time: Year, Month, Day, Hour, Minute, Second, MonthName, DayName, Unix", "Now. Or a date, Time({ Year = 2027, Month = 1, Day = 1 }), or the time that many seconds after 1970."),
            S("Wait", "Seconds", "how long it really was", "Pauses the script. Without a number it is a very short pause."),
            S("wait", "Seconds", "how long it really was", "Pauses the script. Without a number it is a very short pause."),
            S("Stop", "", null, "Ends this script."),
        };

        private static readonly LuaSignature[] Lua =
        {
            S("print", "...", null, "Shows the values in the output below, separated by tabs."),
            S("pairs", "Table", "a loop over it", "for Key, Value in pairs(Table) do"),
            S("ipairs", "List", "a loop over it", "for Index, Value in ipairs(List) do  (in order, from 1)"),
            S("tostring", "Value", "text", null),
            S("tonumber", "Value, Base", "number or nil", "Base is 10 when left out: tonumber(\"ff\", 16) is 255."),
            S("type", "Value", "\"nil\", \"number\", \"string\", \"boolean\", \"table\" or \"function\"", null),
            S("pcall", "Function, ...", "true and its results, or false and the error", "Calls the function with the values, catching any error it raises."),
            S("error", "Message, Level", null, "Ends the script (or the pcall around it) with a message."),
            S("assert", "Value, Message", "Value", "Raises the message as an error when Value is false or nil."),
            S("select", "Index, ...", "the values from Index on", "select(\"#\", ...) gives how many values there are."),
            S("unpack", "List, First, Last", "its values", "From First (1) to Last (its length)."),
            S("next", "Table, Key", "the next key and value, or nil", "next(Table) == nil when the table is empty."),

            S("string.byte", "Text, First, Last", "character codes", null),
            S("string.char", "...", "text", "The text made of these character codes."),
            S("string.find", "Text, Pattern, Start, Plain", "where it starts and ends, or nil", "Plain = true looks for the text as it is, not as a pattern."),
            S("string.format", "Format, ...", "text", "Fills %s (text), %d (whole number), %.2f (2 decimals) ... with the values in turn."),
            S("string.gmatch", "Text, Pattern", "a loop over the matches", "for Word in string.gmatch(Text, \"%a+\") do"),
            S("string.gsub", "Text, Pattern, Replacement, Max", "the new text, and how many were replaced", "Replacement is text (%1 for a capture), a table, or a function."),
            S("string.len", "Text", "its length", "The same as #Text."),
            S("string.lower", "Text", "text", "In small letters."),
            S("string.match", "Text, Pattern, Start", "what matched (or its captures), or nil", null),
            S("string.rep", "Text, Times, Between", "text", "The text that many times, with Between between them."),
            S("string.reverse", "Text", "text", "Backwards."),
            S("string.sub", "Text, First, Last", "text", "The part from First to Last. Negative counts from the end: sub(Text, -3) is the last 3."),
            S("string.upper", "Text", "text", "In capital letters."),

            S("table.concat", "List, Between, First, Last", "text", "The values of the list joined, with Between between them."),
            S("table.insert", "List, Value", null, "Adds Value at the end. table.insert(List, Position, Value) puts it at that position."),
            S("table.pack", "...", "a list", "The values as a list, with their count in n."),
            S("table.remove", "List, Position", "the value taken out", "Takes out the last value, or the one at Position."),
            S("table.sort", "List, Comparer", null, "Sorts the list in place. Comparer(A, B) says whether A goes before B."),
            S("table.unpack", "List, First, Last", "its values", "From First (1) to Last (its length)."),

            S("math.abs", "X", "number", "Without its minus sign."),
            S("math.ceil", "X", "whole number", "Rounded up."),
            S("math.floor", "X", "whole number", "Rounded down."),
            S("math.fmod", "X, Y", "number", "What is left over after dividing X by Y."),
            S("math.max", "X, ...", "number", "The biggest of them."),
            S("math.min", "X, ...", "number", "The smallest of them."),
            S("math.random", "Min, Max", "number", "With nothing, between 0 and 1. With Max, a whole number from 1 to Max. With both, from Min to Max."),
            S("math.randomseed", "Seed", null, "Starts the random numbers from this seed."),
            S("math.sqrt", "X", "number", "Its square root."),
            S("math.sin", "Radians", "number", null),
            S("math.cos", "Radians", "number", null),
            S("math.tan", "Radians", "number", null),
            S("math.exp", "X", "number", "e to the power X."),
            S("math.log", "X, Base", "number", "Base e when left out."),
            S("math.pow", "X, Y", "number", "X to the power Y (the same as X ^ Y)."),
            S("math.modf", "X", "the whole part and the fraction", null),
            S("math.deg", "Radians", "degrees", null),
            S("math.rad", "Degrees", "radians", null),

            S("os.clock", "", "seconds", "How long the app has been using the processor, with fractions: good for timing."),
            S("os.date", "Format, Time", "text or table", "os.date(\"%H:%M:%S\") is the time now in UTC; Time() has that of your PC. \"*t\" gives a table with year, month, day, hour ..."),
            S("os.difftime", "Later, Earlier", "seconds", null),
            S("os.time", "Table", "seconds since 1970", "Now, or the moment the table (year, month, day ...) describes, in UTC."),

            S("bit32.band", "...", "number", "Bitwise and."),
            S("bit32.bor", "...", "number", "Bitwise or."),
            S("bit32.bxor", "...", "number", "Bitwise exclusive or."),
            S("bit32.bnot", "X", "number", "Every bit flipped."),
            S("bit32.btest", "...", "true or false", "Whether their bitwise and is not 0."),
            S("bit32.lshift", "X, Count", "number", null),
            S("bit32.rshift", "X, Count", "number", null),
            S("bit32.arshift", "X, Count", "number", "Shift right, keeping the sign bit."),
            S("bit32.lrotate", "X, Count", "number", null),
            S("bit32.rrotate", "X, Count", "number", null),
            S("bit32.extract", "X, Field, Width", "number", null),
            S("bit32.replace", "X, Value, Field, Width", "number", null),
        };

        private static readonly Dictionary<string, LuaSignature> Known = App.Concat(Lua).ToDictionary(Each => Each.Name);

        // Account:Launch(...) leaves out the account itself; ("text"):upper() leaves out the text
        private static readonly Dictionary<string, LuaSignature> AccountMethods = App
            .Where(Each => Each.Parameters.Length > 0 && (Each.Parameters[0] == "Account" || Each.Parameters[0] == "Accounts"))
            .ToDictionary(Each => Each.Name, Each => new LuaSignature("Account:" + Each.Name, Each.Parameters.Skip(1).ToArray(), Each.Returns, Each.About));

        private static readonly Dictionary<string, LuaSignature> TextMethods = Lua
            .Where(Each => Each.Name.StartsWith("string.") && Each.Parameters.Length > 0 && Each.Parameters[0] == "Text")
            .ToDictionary(Each => Each.Name.Substring(7), Each => new LuaSignature("Text:" + Each.Name.Substring(7), Each.Parameters.Skip(1).ToArray(), Each.Returns, Each.About));

        /// <summary>What a time has: Time():Add(...)</summary>
        public static readonly LuaSignature AddToTime = S("Time:Add", "Steps", "another time", "Time():Add({ Days = 3 }) is in three days, { Days = -3 } was three days ago. Also Years, Months, Weeks, Hours, Minutes and Seconds.");

        /// <summary>A function the editor knows by its full name (GetAccounts, string.format), or null.</summary>
        public static LuaSignature Named(string Name) => Known.TryGetValue(Name, out LuaSignature Found) ? Found : null;

        // A call of Time or Add, with what is in its brackets
        private const string InBrackets = @"[ \t]*\((?>[^()]|\([^()]*\))*\)";

        /// <summary>
        /// Whether what stands before a dot or a colon is a time: Time(...), a name the script gives one (Name = Time(...)
        /// or Name = Other:Add(...)), or :Add(...) of those.
        /// </summary>
        public static bool IsTime(string Text, string Before)
        {
            if (Text.Length > LongestScanned) return false;

            Match Whole = Regex.Match(Before, @"(?<![\w.:])(?:Time" + InBrackets + @"|(?<Name>[A-Za-z_]\w*))(?::Add" + InBrackets + @")*$");

            return Whole.Success && (!Whole.Groups["Name"].Success ||
                Regex.IsMatch(Text, @"(?<![\w.:])" + Whole.Groups["Name"].Value + @"[ \t]*=[ \t]*(?:Time[ \t]*\(|\w+:Add[ \t]*\(\{)"));
        }

        /// <summary>As written after a colon: an account's function first, then a text one.</summary>
        public static LuaSignature Method(string Name) =>
            AccountMethods.TryGetValue(Name, out LuaSignature Found) ? Found : TextMethods.TryGetValue(Name, out Found) ? Found : null;

        private const int LongestScanned = 300000;

        /// <summary>
        /// The call the caret is in: the function's shape, which of its values is being written (0 first), and where
        /// the call's name starts. Null outside a call, in a comment, or in a call to a function nobody described.
        /// </summary>
        public static LuaSignature At(string Text, int Caret, out int Argument, out int NameStart)
        {
            Argument = 0;
            NameStart = -1;

            if (Text.Length > LongestScanned || Caret < 0 || Caret > Text.Length) return null;

            // The brackets that are open at the caret, outermost first, and how many commas each has seen at its own level
            List<(char Bracket, int Offset, int Commas)> Open = new List<(char, int, int)>();
            int Index = 0;

            while (Index < Caret)
            {
                char Here = Text[Index];

                if (Here == '-' && Index + 1 < Text.Length && Text[Index + 1] == '-')
                {
                    int End = SkipComment(Text, Index);
                    int Level = LongLevel(Text, Index + 2);
                    string Close = "]" + new string('=', Math.Max(0, Level)) + "]";
                    bool Closed = Level >= 0 && End - (Index + 4 + Level) >= Close.Length && string.CompareOrdinal(Text, End - Close.Length, Close, 0, Close.Length) == 0;

                    // in a comment: a line comment reaches to its line's end, a closed block one ends at its last
                    // bracket, and one never closed runs to the end of the script
                    if (Level >= 0 && Closed ? End > Caret : End >= Caret) return null;

                    Index = End;
                }
                else if (Here == '"' || Here == '\'')
                {
                    Index++;

                    while (Index < Text.Length && Text[Index] != Here && Text[Index] != '\n')
                        Index += Text[Index] == '\\' ? 2 : 1;

                    if (Index >= Caret) break; // writing text in a call: the call is still the one to show

                    Index++;
                }
                else if (Here == '[' && LongLevel(Text, Index) >= 0)
                {
                    int Level = LongLevel(Text, Index);

                    Index = AfterLong(Text, Index + 2 + Level, Level);

                    if (Index > Caret) break;
                }
                else
                {
                    if (Here == '(' || Here == '{' || Here == '[') Open.Add((Here, Index, 0));
                    else if ((Here == ')' || Here == '}' || Here == ']') && Open.Count > 0) Open.RemoveAt(Open.Count - 1);
                    else if (Here == ',' && Open.Count > 0) Open[Open.Count - 1] = (Open[^1].Bracket, Open[^1].Offset, Open[^1].Commas + 1);

                    Index++;
                }
            }

            // The innermost call: a table being written as a value (GetAccounts({ Group = ...) still shows its function
            for (int Level = Open.Count - 1; Level >= 0; Level--)
            {
                if (Open[Level].Bracket != '(') continue;

                LuaSignature Found = Called(Text, Open[Level].Offset, out NameStart);

                if (Found == null) return null; // brackets around a sum, or a function nobody described: nothing to show

                Argument = Open[Level].Commas;

                return Found;
            }

            return null;
        }

        private static bool IsWordPart(char Letter) => char.IsLetterOrDigit(Letter) || Letter == '_';

        // The function whose call opens with the bracket at Bracket: GetAccounts(, string.format(, Account:Launch(
        private static LuaSignature Called(string Text, int Bracket, out int NameStart)
        {
            int End = Bracket;

            while (End > 0 && (Text[End - 1] == ' ' || Text[End - 1] == '\t')) End--;

            int Start = End;

            while (Start > 0 && (IsWordPart(Text[Start - 1]) || Text[Start - 1] == '.' || Text[Start - 1] == ':')) Start--;

            string Name = Text.Substring(Start, End - Start);

            // "Hi "..tostring( joins text to a call: the name is what comes after the ".."
            int Joined = Name.LastIndexOf("..", StringComparison.Ordinal);

            if (Joined >= 0)
            {
                Start += Joined + 2;
                Name = Name.Substring(Joined + 2);
            }

            NameStart = Start;

            if (Name.EndsWith(":Add"))
            {
                int Line = Text.LastIndexOf('\n', Math.Max(0, End - 1)) + 1;

                return IsTime(Text, Text.Substring(Line, End - 4 - Line)) ? AddToTime : null;
            }

            if (Name.Length > 1 && Name[0] == ':') return Method(Name.Substring(1)); // ("text"):sub(
            if (Name.Length == 0 || !(char.IsLetter(Name[0]) || Name[0] == '_')) return null;

            // "function Name(" is the function being made, not a call
            int Before = Start;

            while (Before > 0 && char.IsWhiteSpace(Text[Before - 1])) Before--;

            if (Before >= 8 && Text.Substring(Before - 8, 8) == "function" && (Before == 8 || !IsWordPart(Text[Before - 9]))) return null;

            int Colon = Name.LastIndexOf(':');

            if (Colon >= 0) return Method(Name.Substring(Colon + 1));

            return Named(Name) ?? Own(Text, Name);
        }

        // A function the script makes itself: function Name(A, B) or local function Name(A, B)
        private static LuaSignature Own(string Text, string Name)
        {
            Match Made = Regex.Match(Text, @"(?<![\w.:])function\s+" + Regex.Escape(Name) + @"\s*\(([^)]*)\)");

            if (!Made.Success) Made = Regex.Match(Text, @"(?<![\w.:])" + Regex.Escape(Name) + @"\s*=\s*function\s*\(([^)]*)\)");
            if (!Made.Success) return null;

            string[] Parameters = Made.Groups[1].Value.Split(',').Select(Each => Each.Trim()).Where(Each => Each.Length > 0).ToArray();

            return new LuaSignature(Name, Parameters, null, "Made in this script.");
        }

        private static int SkipComment(string Text, int Index)
        {
            int Level = LongLevel(Text, Index + 2);

            if (Level >= 0) return AfterLong(Text, Index + 4 + Level, Level);

            while (Index < Text.Length && Text[Index] != '\n') Index++;

            return Index;
        }

        private static int LongLevel(string Text, int Index)
        {
            if (Index >= Text.Length || Text[Index] != '[') return -1;

            int Level = 0;

            while (Index + 1 + Level < Text.Length && Text[Index + 1 + Level] == '=') Level++;

            return Index + 1 + Level < Text.Length && Text[Index + 1 + Level] == '[' ? Level : -1;
        }

        private static int AfterLong(string Text, int Index, int Level)
        {
            string Close = "]" + new string('=', Level) + "]";
            int Found = Index <= Text.Length ? Text.IndexOf(Close, Math.Min(Index, Text.Length), StringComparison.Ordinal) : -1;

            return Found < 0 ? Text.Length : Found + Close.Length;
        }
    }
}
