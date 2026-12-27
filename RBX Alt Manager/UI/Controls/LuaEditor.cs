using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Indentation;
using ICSharpCode.AvalonEdit.Rendering;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The editor of the Scripts tab: Lua with coloured words, a new line that starts at the right depth, and an "end"
    /// that writes itself when a block is opened.
    /// </summary>
    public sealed class LuaEditor : TextEditor
    {
        private const int IndentSize = 4;

        private bool? ColouredDark;

        public LuaEditor()
        {
            Document.UndoStack.SizeLimit = 500; // the default keeps every change for as long as the script is open
            FontFamily = new FontFamily("Cascadia Mono, Consolas");
            FontSize = 13;
            Background = Brushes.Transparent;
            ShowLineNumbers = true;
            WordWrap = false;
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
            Padding = new Thickness(4, 6, 4, 6);

            Options.ConvertTabsToSpaces = true;
            Options.IndentationSize = IndentSize;
            Options.EnableHyperlinks = false;
            Options.EnableEmailHyperlinks = false;
            Options.HighlightCurrentLine = false;

            SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
            SetResourceReference(LineNumbersForegroundProperty, "TextFillColorTertiaryBrush");

            TextArea.IndentationStrategy = new LuaIndentation();
            TextArea.TextEntered += Entered;
            TextArea.SelectionCornerRadius = 2;
            TextArea.TextView.Margin = new Thickness(10, 0, 0, 0); // room between the line numbers and the code

            Loaded += (s, e) => { Colour(); FollowWindow(true); };
            Unloaded += (s, e) => { Suggesting?.Close(); HideHint(); FollowWindow(false); };

            TextArea.Caret.PositionChanged += (s, e) => QueueHint();
            TextArea.TextView.ScrollOffsetChanged += (s, e) => QueueHint();
            IsKeyboardFocusWithinChanged += (s, e) => QueueHint();

            Colour();
        }

        // The colours follow the app's light or dark base. They are looked at again whenever the editor comes on screen.
        private void Colour()
        {
            bool Dark = ThemeEngine.IsDark;

            if (ColouredDark == Dark) return;

            ColouredDark = Dark;

            try
            {
                SyntaxHighlighting = LuaColours.For(Dark);

                TextArea.SelectionBrush = new SolidColorBrush(Dark ? Color.FromArgb(110, 70, 130, 200) : Color.FromArgb(90, 70, 130, 220));
                TextArea.SelectionBorder = null;
                TextArea.SelectionForeground = null; // keep the colours of selected text
                TextArea.Caret.CaretBrush = Dark ? Brushes.White : Brushes.Black;
            }
            catch (Exception x) { Program.Logger.Error($"Scripts: the editor's colours could not be set up: {x.Message}"); }
        }

        /// <summary>Replaces everything, as opening another script does: there is nothing to undo back to.</summary>
        public void Open(string Code)
        {
            Suggesting?.Close();
            HideHint();
            HiddenFor = -1;

            Text = Code ?? string.Empty;

            Document.UndoStack.ClearAll();
            ScrollToHome();
        }

        private void Entered(object sender, TextCompositionEventArgs e)
        {
            try
            {
                if (SteppedBack != null && e.Text.Length == 1 && (char.IsLetterOrDigit(e.Text[0]) || e.Text[0] == '_')) StepBackIn();

                if (e.Text.Length != 1 || !char.IsLetter(e.Text[0])) SteppedBack = null;

                if (e.Text == "\n" || e.Text == "\r" || e.Text == "\r\n") AfterNewLine();
                else if (e.Text.Length == 1 && char.IsLetter(e.Text[0])) AfterLetter();
                else if (e.Text == "}" || e.Text == ")") AfterBracket(e.Text);
            }
            catch (Exception x) { Program.Logger.Error($"Scripts: the editor could not tidy a line: {x.Message}"); } // typing must never fail over this

            try { Suggest(e.Text); }
            catch (Exception x)
            {
                Program.Logger.Error($"Scripts: the editor could not suggest: {x.Message}");
                Suggesting?.Close();
            }
        }

        #region Suggestions

        private CompletionWindow Suggesting;
        private bool PickedByHand;

        // Tab always takes the marked suggestion. Enter only does once a suggestion was picked with the arrow keys:
        // otherwise Enter at the end of a line would keep writing suggestions into the script instead of a new line.
        // Deleting closes the list, as what fits has to be worked out again.
        //
        // Looked at here, on the editor, because keys pass it on their way down to the text area, where the list takes them.
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);

            // Escape with no list open puts away the box about the call, until the caret is in another call
            if (e.Key == Key.Escape && Suggesting == null && Hint.IsOpen)
            {
                HiddenFor = HintFor;
                HideHint();
            }

            if (Suggesting == null) return;

            if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.PageUp || e.Key == Key.PageDown) PickedByHand = true;
            else if ((e.Key == Key.Enter && !PickedByHand) || e.Key == Key.Back || e.Key == Key.Delete) Suggesting.Close();
        }

        // Ctrl with a key is the editor's own while a script is being written, also when it does nothing with it: the app's
        // shortcuts (see MainWindow.OnKeyDown) would leave the page. Not Ctrl+Tab: only that takes the keyboard out of the editor.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key != Key.Tab) e.Handled = true;
        }

        // After each typed character: open the list of what fits, or close it when nothing does any more. Tab or Enter
        // takes the marked suggestion, Escape closes the list, and typing on simply narrows it down.
        private void Suggest(string Typed)
        {
            if (IsReadOnly || Typed.Length != 1 || !(char.IsLetterOrDigit(Typed[0]) || Typed[0] == '_' || Typed[0] == '.' || Typed[0] == ':'))
            {
                Suggesting?.Close();
                return;
            }

            List<LuaSuggestion> Fitting = LuaSuggestions.At(Document, CaretOffset, out int Start);

            if (Fitting == null)
            {
                Suggesting?.Close();
                return;
            }

            // The list is built anew for every character: what fits depends on more than the letters typed so far
            Suggesting?.Close();

            CompletionWindow List = new CompletionWindow(TextArea) { StartOffset = Start, EndOffset = CaretOffset, CloseWhenCaretAtBeginning = true, SizeToContent = SizeToContent.Height, MaxHeight = 240, Width = 250, ResizeMode = ResizeMode.NoResize };
            bool Dark = ThemeEngine.IsDark;
            Brush Back = new SolidColorBrush(Dark ? Color.FromRgb(43, 43, 43) : Colors.White), Front = Dark ? Brushes.White : Brushes.Black;

            Suggesting = List;
            PickedByHand = false;

            List.Closed += (s, e) => { if (Suggesting == List) Suggesting = null; };

            List.Background = Back;
            List.Foreground = Front;
            List.BorderBrush = new SolidColorBrush(Dark ? Color.FromRgb(70, 70, 70) : Color.FromRgb(200, 200, 200));
            List.CompletionList.Background = Back;
            List.CompletionList.Foreground = Front;
            List.CompletionList.ListBox.Background = Back;
            List.CompletionList.ListBox.Foreground = Front;
            List.CompletionList.ListBox.BorderThickness = new Thickness(0);
            List.CompletionList.ListBox.FontFamily = FontFamily;
            List.CompletionList.ListBox.FontSize = 12.5;

            foreach (LuaSuggestion Each in Fitting.Take(200)) List.CompletionList.CompletionData.Add(Each);

            List.Show();

            List.CompletionList.SelectItem(Document.GetText(Start, CaretOffset - Start));

            if (List.CompletionList.SelectedItem == null) List.CompletionList.SelectedItem = Fitting[0];
        }

        #endregion

        #region The call being written

        // While the caret is inside a call, a box above the line shows what the function takes, with the value being
        // written in bold, and what it does. It never takes the keyboard or the mouse.
        private Popup HintPopup;
        private TextBlock HintText;
        private int HintFor = -1;   // where the name of the call the box is about starts
        private int HiddenFor = -1; // the call Escape put the box away for
        private bool HintQueued;

        private Popup Hint
        {
            get
            {
                if (HintPopup != null) return HintPopup;

                HintText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 520, FontSize = 12.5 };
                HintPopup = new Popup
                {
                    AllowsTransparency = true,
                    StaysOpen = true,
                    Focusable = false,
                    IsHitTestVisible = false,
                    Placement = PlacementMode.Top,
                    PlacementTarget = TextArea.TextView,
                    Child = new Border { Child = HintText, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 5, 8, 5) },
                };

                return HintPopup;
            }
        }

        // A popup stays where it is on the screen when its window moves: it is put back over the line when that happens
        private Window Owner;

        private void FollowWindow(bool Follow)
        {
            if (Owner != null)
            {
                Owner.LocationChanged -= WindowMoved;
                Owner.SizeChanged -= WindowMoved;
                Owner = null;
            }

            if (!Follow) return;

            Owner = Window.GetWindow(this);

            if (Owner == null) return;

            Owner.LocationChanged += WindowMoved;
            Owner.SizeChanged += WindowMoved;
        }

        private void WindowMoved(object sender, EventArgs e)
        {
            if (HintPopup == null || !HintPopup.IsOpen) return;

            double Offset = HintPopup.HorizontalOffset; // a change of offset makes the popup work out its place again

            HintPopup.HorizontalOffset = Offset + 1;
            HintPopup.HorizontalOffset = Offset;
            QueueHint();
        }

        private void HideHint()
        {
            if (HintPopup != null) HintPopup.IsOpen = false;
        }

        // Caret moves come in bursts while typing: the box is worked out once they settle
        private void QueueHint()
        {
            if (HintQueued) return;

            HintQueued = true;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                HintQueued = false;

                try { ShowHint(); }
                catch (Exception x)
                {
                    Program.Logger.Error($"Scripts: the editor could not show a function's description: {x.Message}");
                    HideHint();
                }
            }));
        }

        private void ShowHint()
        {
            if (!IsKeyboardFocusWithin || IsReadOnly || !IsLoaded)
            {
                HideHint();
                return;
            }

            LuaSignature Call = LuaSignatures.At(Document.Text, CaretOffset, out int Argument, out int NameStart);

            if (NameStart != HiddenFor) HiddenFor = -1;

            if (Call == null || NameStart == HiddenFor)
            {
                HideHint();
                return;
            }

            // Over the start of the call's name when it is on the caret's line, otherwise over the caret
            TextView View = TextArea.TextView;
            TextLocation Caret = Document.GetLocation(CaretOffset), Name = Document.GetLocation(NameStart);
            TextViewPosition Spot = new TextViewPosition(Name.Line == Caret.Line ? Name : Caret);

            if (!View.VisualLinesValid || View.GetVisualLine(Caret.Line) == null)
            {
                HideHint(); // scrolled out of sight
                return;
            }

            Point Top = View.GetVisualPosition(Spot, VisualYPosition.LineTop) - View.ScrollOffset;

            Popup Box = Hint;

            Fill(Call, Call.ParameterFor(Argument));

            HintFor = NameStart;
            Box.PlacementRectangle = new Rect(Math.Max(0, Top.X - 9), Top.Y - 3, 1, 1);
            Box.IsOpen = true;
        }

        private void Fill(LuaSignature Call, int Current)
        {
            bool Dark = ThemeEngine.IsDark;
            Brush Front = Dark ? Brushes.White : Brushes.Black;
            Brush Dim = new SolidColorBrush(Dark ? Color.FromRgb(170, 170, 170) : Color.FromRgb(95, 95, 95));
            Brush Marked = new SolidColorBrush(Dark ? Color.FromRgb(110, 180, 255) : Color.FromRgb(0, 90, 190));
            Border Frame = (Border)Hint.Child;

            Frame.Background = new SolidColorBrush(Dark ? Color.FromRgb(43, 43, 43) : Colors.White);
            Frame.BorderBrush = new SolidColorBrush(Dark ? Color.FromRgb(70, 70, 70) : Color.FromRgb(200, 200, 200));

            HintText.FontFamily = FontFamily;
            HintText.Foreground = Front;
            HintText.Inlines.Clear();
            HintText.Inlines.Add(new Run(Call.Name + "("));

            for (int Index = 0; Index < Call.Parameters.Length; Index++)
            {
                if (Index > 0) HintText.Inlines.Add(new Run(", "));

                Run Part = new Run(Call.Parameters[Index]);

                if (Index == Current)
                {
                    Part.FontWeight = FontWeights.Bold;
                    Part.Foreground = Marked;
                }

                HintText.Inlines.Add(Part);
            }

            HintText.Inlines.Add(new Run(")"));

            if (Call.Returns != null) HintText.Inlines.Add(new Run("  ->  " + Call.Returns) { Foreground = Dim });

            if (Call.About != null)
            {
                HintText.Inlines.Add(new LineBreak());
                HintText.Inlines.Add(new Run(Call.About) { Foreground = Dim, FontFamily = new FontFamily("Segoe UI"), FontSize = 12 });
            }
        }

        #endregion

        // Enter after a line that opened a block ("if x then", "for ... do", "function f()"): the block gets its "end",
        // unless the script already has one for it.
        private void AfterNewLine()
        {
            DocumentLine Line = Document.GetLineByOffset(CaretOffset), Before = Line.PreviousLine;

            if (Before == null || CaretOffset < Line.Offset) return;

            // "end" typed by hand, right above the one that wrote itself: now that the word is finished (it was not the
            // start of a name such as endTime), the spare one below goes
            if (Document.GetText(Before).Trim() == "end" && Line.NextLine != null && Document.GetText(Line.NextLine).Trim() == "end" && Document.GetText(Line).Trim().Length == 0)
            {
                LuaBlocks.Scan(Document.Text, Document.TextLength, out int Extra);

                if (Extra > 0) Document.Remove(Line.EndOffset, Line.NextLine.EndOffset - Line.EndOffset);

                return;
            }
            if (Document.GetText(CaretOffset, Line.EndOffset - CaretOffset).Trim().Length > 0) return; // Enter in the middle of a line

            string All = Document.Text;
            List<LuaBlocks.Opener> Open = LuaBlocks.Scan(All, Before.EndOffset);

            if (Open.Count == 0) return;

            LuaBlocks.Opener Last = Open[Open.Count - 1];

            if (Last.Offset < Before.Offset || Last.Word == "repeat") return; // opened further up, or closed by "until ..." which only its writer can finish
            if (LuaBlocks.Scan(All, All.Length).Count == 0) return;           // every block has its end already

            int Caret = CaretOffset;

            Document.Insert(Line.EndOffset, TextUtilities.GetNewLineFromDocument(Document, Line.LineNumber) + LuaBlocks.IndentOf(Document, Before) + "end");

            CaretOffset = Caret;
        }

        // "end", "else", "elseif" and "until" step back out to the depth of the block they belong to, as they are typed
        private void AfterLetter()
        {
            DocumentLine Line = Document.GetLineByOffset(CaretOffset);
            string Written = Document.GetText(Line);
            string Word = Written.Trim();

            if (CaretOffset != Line.Offset + Written.TrimEnd().Length) return;
            if (Word != "end" && Word != "else" && Word != "elseif" && Word != "until") return;

            List<LuaBlocks.Opener> Open = LuaBlocks.Scan(Document.Text, Line.Offset);

            if (Open.Count == 0) return;

            string Wanted = LuaBlocks.IndentOf(Document, Document.GetLineByOffset(Open[Open.Count - 1].Offset));
            int Have = Written.Length - Written.TrimStart().Length;

            if (Have <= Wanted.Length) return; // never pushes a line deeper

            SteppedBack = Tuple.Create(Line.LineNumber, Written.Substring(0, Have), Word);

            Document.Replace(Line.Offset, Have, Wanted);
        }

        // The line that was just stepped back out, how deep it was before, and the word that did it
        private Tuple<int, string, string> SteppedBack;

        // The word went on ("endTime", "elsewhere"): it was a name after all, so the line goes back to where it was
        private void StepBackIn()
        {
            Tuple<int, string, string> Was = SteppedBack;

            SteppedBack = null;

            DocumentLine Line = Document.GetLineByOffset(CaretOffset);
            string Written = Document.GetText(Line), Word = Written.Trim();

            if (Line.LineNumber != Was.Item1 || Word.Length != Was.Item3.Length + 1 || !Word.StartsWith(Was.Item3)) return;
            if (Word == "elseif") return; // "else" grew into another word that steps back

            Document.Replace(Line.Offset, Written.Length - Written.TrimStart().Length, Was.Item2);
        }

        // A bracket that closes a table or a call spread over several lines steps back out one level
        private void AfterBracket(string Bracket)
        {
            DocumentLine Line = Document.GetLineByOffset(CaretOffset);
            string Written = Document.GetText(Line);

            if (Written.Trim() != Bracket) return;

            int Have = Written.Length - Written.TrimStart().Length;

            if (Have > 0 && Written.Substring(0, Have).Trim(' ').Length == 0) Document.Remove(Line.Offset, Math.Min(IndentSize, Have));
        }
    }

    /// <summary>A new line starts as deep as the one above, and one step deeper when that line opened a block.</summary>
    internal sealed class LuaIndentation : IIndentationStrategy
    {
        public void IndentLine(TextDocument Document, DocumentLine Line)
        {
            DocumentLine Before = Line.PreviousLine;

            if (Before == null) return;

            string Above = Document.GetText(Before), Trimmed = Above.Trim();
            string Indent = LuaBlocks.IndentOf(Document, Before);

            List<LuaBlocks.Opener> Open = LuaBlocks.Scan(Document.Text, Before.EndOffset);

            bool Deeper =
                (Open.Count > 0 && Open[Open.Count - 1].Offset >= Before.Offset) ||
                LuaBlocks.FirstWord(Trimmed) == "else" || LuaBlocks.FirstWord(Trimmed) == "elseif" ||
                Trimmed.EndsWith("{") || Trimmed.EndsWith("(");

            if (Deeper) Indent += new string(' ', 4);

            ISegment Had = TextUtilities.GetWhitespaceAfter(Document, Line.Offset);

            Document.Replace(Had.Offset, Had.Length, Indent, OffsetChangeMappingType.RemoveAndInsert);
        }

        public void IndentLines(TextDocument Document, int BeginLine, int EndLine) { }
    }

    /// <summary>Reads Lua just far enough to know which blocks are open at some point of a script.</summary>
    internal static class LuaBlocks
    {
        public struct Opener
        {
            public string Word;
            public int Offset;
        }

        public static string IndentOf(TextDocument Document, DocumentLine Line)
        {
            ISegment Space = TextUtilities.GetWhitespaceAfter(Document, Line.Offset);

            return Document.GetText(Space.Offset, Math.Min(Space.Length, Line.EndOffset - Space.Offset));
        }

        public static string FirstWord(string Text)
        {
            int Length = 0;

            while (Length < Text.Length && (char.IsLetterOrDigit(Text[Length]) || Text[Length] == '_')) Length++;

            return Text.Substring(0, Length);
        }

        /// <summary>Whether this place in a script lies inside a comment or a piece of text, where words are just words.</summary>
        public static bool InTextOrComment(string Text, int Offset)
        {
            int Index = 0, Length = Text.Length;

            Offset = Math.Min(Offset, Length);

            while (Index < Offset)
            {
                char Here = Text[Index];
                int Start = Index;

                if (Here == '-' && Index + 1 < Length && Text[Index + 1] == '-')
                {
                    int Level = LongBracket(Text, Index + 2, Length);

                    if (Level >= 0) Index = AfterLong(Text, Index + 4 + Level, Length, Level);
                    else
                    {
                        while (Index < Length && Text[Index] != '\n') Index++;

                        if (Offset <= Index) return true; // a line comment reaches up to and including its line's end
                    }
                }
                else if (Here == '"' || Here == '\'')
                {
                    Index++;

                    while (Index < Length && Text[Index] != Here && Text[Index] != '\n')
                        Index += Text[Index] == '\\' ? 2 : 1;

                    bool Closed = Index < Length && Text[Index] == Here;

                    Index = Math.Min(Length, Index + 1);

                    if (!Closed && Offset <= Index) return Offset > Start; // never closed: the rest of the line is text
                }
                else if (Here == '[' && LongBracket(Text, Index, Length) >= 0)
                {
                    int Level = LongBracket(Text, Index, Length);

                    Index = AfterLong(Text, Index + 2 + Level, Length, Level);
                }
                else
                {
                    Index++;
                    continue;
                }

                if (Offset > Start && Offset < Index) return true;                              // strictly inside it
                if (Offset == Index && Index == Length && !EndsClosed(Text, Start)) return true;   // at the very end of one that was never closed
            }

            return false;
        }

        // Whether the comment or text that starts at Start and runs to the end of the script was closed there
        private static bool EndsClosed(string Text, int Start)
        {
            char First = Text[Start];

            if (First == '"' || First == '\'') return Text.Length - Start >= 2 && Text[Text.Length - 1] == First;

            return Text.EndsWith("]");
        }

        // "[[", "[=[" ... at Index: how many "=" it has, or -1 when it is no long bracket
        private static int LongBracket(string Text, int Index, int Length)
        {
            if (Index >= Length || Text[Index] != '[') return -1;

            int Level = 0;

            while (Index + 1 + Level < Length && Text[Index + 1 + Level] == '=') Level++;

            return Index + 1 + Level < Length && Text[Index + 1 + Level] == '[' ? Level : -1;
        }

        /// <summary>
        /// The blocks that are open after the first <paramref name="Length"/> characters, outermost first: "function", "if",
        /// "do" (which is also what "for" and "while" open) and "repeat". Words inside comments and text do not count.
        /// </summary>
        public static List<Opener> Scan(string Text, int Length) => Scan(Text, Length, out _);

        /// <summary>As above. <paramref name="Extra"/> counts each "end" and "until" that had no block to close.</summary>
        public static List<Opener> Scan(string Text, int Length, out int Extra)
        {
            Extra = 0;

            List<Opener> Open = new List<Opener>();
            int Index = 0;

            Length = Math.Min(Length, Text.Length);

            while (Index < Length)
            {
                char Here = Text[Index];

                if (Here == '-' && Index + 1 < Length && Text[Index + 1] == '-')
                {
                    int Level = LongBracket(Text, Index + 2, Length);

                    if (Level >= 0) Index = AfterLong(Text, Index + 4 + Level, Length, Level);
                    else
                        while (Index < Length && Text[Index] != '\n') Index++;
                }
                else if (Here == '"' || Here == '\'')
                {
                    Index++;

                    while (Index < Length && Text[Index] != Here && Text[Index] != '\n')
                        Index += Text[Index] == '\\' ? 2 : 1;

                    Index++;
                }
                else if (Here == '[' && LongBracket(Text, Index, Length) >= 0)
                {
                    int Level = LongBracket(Text, Index, Length);

                    Index = AfterLong(Text, Index + 2 + Level, Length, Level);
                }
                else if (char.IsLetter(Here) || Here == '_')
                {
                    int Start = Index;

                    while (Index < Length && (char.IsLetterOrDigit(Text[Index]) || Text[Index] == '_')) Index++;

                    string Word = Text.Substring(Start, Index - Start);

                    if (Word == "function" || Word == "if" || Word == "do" || Word == "repeat") Open.Add(new Opener { Word = Word, Offset = Start });
                    else if (Word == "end" || Word == "until")
                    {
                        if (Open.Count > 0) Open.RemoveAt(Open.Count - 1);
                        else Extra++;
                    }
                }
                else if (char.IsDigit(Here))
                    while (Index < Length && (char.IsLetterOrDigit(Text[Index]) || Text[Index] == '.')) Index++; // 0x1F, 1e5: their letters are not words
                else Index++;
            }

            return Open;
        }

        // The index just past the "]]" (or "]=]" ...) that closes a long bracket of this level
        private static int AfterLong(string Text, int Index, int Length, int Level)
        {
            string Close = "]" + new string('=', Level) + "]";
            int Found = Index <= Length ? Text.IndexOf(Close, Math.Min(Index, Text.Length), StringComparison.Ordinal) : -1;

            return Found < 0 || Found >= Length ? Length : Found + Close.Length;
        }
    }

    internal static class LuaColours
    {
        private static readonly string[] Keywords = { "and", "break", "do", "else", "elseif", "end", "for", "function", "goto", "if", "in", "local", "not", "or", "repeat", "return", "then", "until", "while" };
        private static readonly string[] Constants = { "true", "false", "nil" };

        // What the app adds (AppScripts) and what Lua brings along
        private static readonly string[] AppFunctions = { "GetAccounts", "GetAccount", "Launch", "Close", "WaitForConnection", "WaitForReady", "WaitForDisconnect", "IsConnected", "IsReady", "AddToAccountControl", "Execute", "Message", "SetAlias", "OnMessage", "OnConnect", "OnDisconnect", "OnReady", "Every", "Time", "Wait", "wait", "Stop" };
        private static readonly string[] Builtins = { "print", "pairs", "ipairs", "next", "type", "tostring", "tonumber", "pcall", "error", "assert", "select", "unpack", "string", "table", "math", "os", "bit32" };

        private static IHighlightingDefinition Dark, Light;

        public static IHighlightingDefinition For(bool IsDark) =>
            IsDark ? Dark ?? (Dark = Build("#6A9955", "#CE9178", "#B5CEA8", "#C586C0", "#569CD6", "#DCDCAA", "#4EC9B0"))
                   : Light ?? (Light = Build("#008000", "#A31515", "#098658", "#AF00DB", "#0000FF", "#795E26", "#267F99"));

        private static IHighlightingDefinition Build(string Comment, string Text, string Number, string Keyword, string Constant, string App, string Builtin)
        {
            string Words(string Colour, string[] List) => $"<Keywords color=\"{Colour}\">{string.Concat(List.Select(Word => $"<Word>{Word}</Word>"))}</Keywords>";

            string Definition =
                "<SyntaxDefinition name=\"Lua\" xmlns=\"http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008\">" +
                $"<Color name=\"Comment\" foreground=\"{Comment}\" /><Color name=\"Text\" foreground=\"{Text}\" /><Color name=\"Number\" foreground=\"{Number}\" />" +
                $"<Color name=\"Keyword\" foreground=\"{Keyword}\" /><Color name=\"Constant\" foreground=\"{Constant}\" />" +
                $"<Color name=\"App\" foreground=\"{App}\" /><Color name=\"Builtin\" foreground=\"{Builtin}\" />" +
                "<RuleSet>" +
                @"<Span color=""Comment"" multiline=""true""><Begin>--\[\[</Begin><End>\]\]</End></Span>" +
                @"<Span color=""Comment""><Begin>--</Begin></Span>" +
                @"<Span color=""Text"" multiline=""true""><Begin>\[\[</Begin><End>\]\]</End></Span>" +
                @"<Span color=""Text""><Begin>""</Begin><End>""</End><RuleSet><Span begin=""\\"" end="".""/></RuleSet></Span>" +
                @"<Span color=""Text""><Begin>'</Begin><End>'</End><RuleSet><Span begin=""\\"" end="".""/></RuleSet></Span>" +
                Words("Keyword", Keywords) + Words("Constant", Constants) + Words("App", AppFunctions) + Words("Builtin", Builtins) +
                @"<Rule color=""Number"">\b0[xX][0-9a-fA-F]+|\b\d+(\.\d+)?([eE][+-]?\d+)?</Rule>" +
                "</RuleSet></SyntaxDefinition>";

            using (XmlReader Reader = XmlReader.Create(new StringReader(Definition)))
                return HighlightingLoader.Load(Reader, HighlightingManager.Instance);
        }
    }
}
