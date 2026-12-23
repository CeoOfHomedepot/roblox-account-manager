using RBX_Alt_Manager.UI;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace RBX_Alt_Manager
{
    public enum MessageBoxButtons { OK, OKCancel, YesNo }

    public enum MessageBoxIcon { None, Information, Warning, Error, Question, Exclamation = Warning }

    public enum DialogResult { None, OK, Cancel, Yes, No }

    /// <summary>
    /// The app's message box. It can be called from any thread: the dialog is always shown on the interface thread,
    /// on top of whichever of the app's windows is in use.
    /// </summary>
    public static class MessageBox
    {
        public const string DefaultCaption = "Flam's Account Manager";

        public static DialogResult Show(string Text, string Caption = DefaultCaption, MessageBoxButtons Buttons = MessageBoxButtons.OK, MessageBoxIcon Icon = MessageBoxIcon.None) =>
            Show(Text, Caption, null, Buttons, Icon, false, out _);

        /// <summary>A two-way choice whose buttons say what they do ("Import my accounts" / "Start fresh"). Closing the dialog counts as the second answer. PreferNo: so does Enter, for what can't be undone.</summary>
        public static bool Ask(string Text, string Caption, string Heading, string YesLabel, string NoLabel, MessageBoxIcon Icon = MessageBoxIcon.Question, bool PreferNo = false) =>
            Show(Text, Caption, Heading, MessageBoxButtons.YesNo, Icon, false, out _, YesLabel, NoLabel, PreferNo) == DialogResult.Yes;

        /// <summary>The full form: an optional bold heading above the text and an optional "remember my choice" tick box.</summary>
        public static DialogResult Show(string Text, string Caption, string Heading, MessageBoxButtons Buttons, MessageBoxIcon Icon, bool OfferRemember, out bool Remembered, string YesLabel = null, string NoLabel = null, bool PreferNo = false)
        {
            DialogResult Result = DialogResult.None;
            bool Remember = false;

            Ui.Invoke(() =>
            {
                if (Application.Current == null) return; // shutting down, nothing to show the message on

                MessageDialog Dialog = new MessageDialog(Text, Caption, Heading, Buttons, Icon, OfferRemember, YesLabel, NoLabel, PreferNo) { Owner = Ui.ActiveWindow };

                if (Dialog.Owner == null)
                {
                    Dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    Dialog.ShowInTaskbar = true; // it may open behind other programs, and there is no window of ours to find it by
                }

                Dialog.ShowDialog();

                Result = Dialog.Result;
                Remember = Dialog.Remember.IsChecked == true;
            });

            Remembered = Remember;

            return Result;
        }
    }
}

namespace RBX_Alt_Manager.UI
{
    public partial class MessageDialog : Window
    {
        public RBX_Alt_Manager.DialogResult Result { get; private set; }

        private readonly string PlainText;

        public MessageDialog(string Text, string Caption, string HeadingText, MessageBoxButtons Buttons, MessageBoxIcon Icon, bool OfferRemember, string YesLabel = null, string NoLabel = null, bool PreferNo = false)
        {
            InitializeComponent();

            Text = Classes.HiddenNames.Hide(Text); // what Roblox answered can name an account too
            HeadingText = Classes.HiddenNames.Hide(HeadingText);

            Title = string.IsNullOrEmpty(Caption) ? MessageBox.DefaultCaption : Caption;
            PlainText = string.IsNullOrEmpty(HeadingText) ? Text : $"{HeadingText}\n\n{Text}";

            Body.Text = Text ?? string.Empty;
            Heading.Text = HeadingText ?? string.Empty;
            Heading.Visibility = string.IsNullOrEmpty(HeadingText) ? Visibility.Collapsed : Visibility.Visible;
            Remember.Visibility = OfferRemember ? Visibility.Visible : Visibility.Collapsed;

            switch (Icon)
            {
                case MessageBoxIcon.Information: SetIcon(Glyphs.Info, "SystemFillColorAttentionBrush"); break;
                case MessageBoxIcon.Warning: SetIcon(Glyphs.Warning, "SystemFillColorCautionBrush"); break;
                case MessageBoxIcon.Error: SetIcon(Glyphs.Error, "SystemFillColorCriticalBrush"); break;
                case MessageBoxIcon.Question: SetIcon(Glyphs.Question, "SystemFillColorAttentionBrush"); break;
                default: IconGlyph.Visibility = Visibility.Collapsed; break;
            }

            // Closing the window with the title bar X or Escape counts as the "no" answer.
            switch (Buttons)
            {
                case MessageBoxButtons.YesNo:
                    Result = RBX_Alt_Manager.DialogResult.No;
                    AddButton(YesLabel ?? "Yes", RBX_Alt_Manager.DialogResult.Yes, !PreferNo, false);
                    AddButton(NoLabel ?? "No", RBX_Alt_Manager.DialogResult.No, PreferNo, true);
                    break;

                case MessageBoxButtons.OKCancel:
                    Result = RBX_Alt_Manager.DialogResult.Cancel;
                    AddButton("OK", RBX_Alt_Manager.DialogResult.OK, true, false);
                    AddButton("Cancel", RBX_Alt_Manager.DialogResult.Cancel, false, true);
                    break;

                default:
                    Result = RBX_Alt_Manager.DialogResult.OK;
                    AddButton("OK", RBX_Alt_Manager.DialogResult.OK, true, true);
                    break;
            }
        }

        private void SetIcon(string Glyph, string BrushKey)
        {
            IconGlyph.Text = Glyph;
            IconGlyph.SetResourceReference(TextBlock.ForegroundProperty, BrushKey);
        }

        private void AddButton(string Label, RBX_Alt_Manager.DialogResult Answer, bool IsDefault, bool IsCancel)
        {
            Button Created = new Button { Content = Label, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0), IsDefault = IsDefault, IsCancel = IsCancel };

            if (IsDefault) Created.SetResourceReference(StyleProperty, "AccentButton");

            Created.Click += (s, e) => { Result = Answer; Close(); };

            ButtonRow.Children.Add(Created);

            if (IsDefault) Loaded += (s, e) => Created.Focus();
        }

        // Enter still held from what opened this must not answer it as well. Asked of Windows (bit 30: it was down already), as
        // IsRepeat is also true for a new press when the last one was let go in a window that isn't WPF's, such as a file dialog.
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Enter && ((long)ComponentDispatcher.CurrentKeyboardMessage.lParam & 1 << 30) != 0) e.Handled = true;

            base.OnPreviewKeyDown(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Ui.Copy(PlainText); // error messages are worth being able to paste somewhere

                e.Handled = true;
            }

            base.OnKeyDown(e);
        }
    }
}
