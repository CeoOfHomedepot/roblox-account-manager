using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    public enum InputKind
    {
        /// <summary>One line of text. Enter accepts.</summary>
        Line,

        /// <summary>A large box for several lines (cookies, scripts, JSON). Enter adds a line.</summary>
        Block,

        /// <summary>One line whose characters are hidden.</summary>
        Password
    }

    /// <summary>Asks for a piece of text.</summary>
    public partial class InputDialog : Window
    {
        private readonly InputKind Kind;

        private InputDialog(string PromptText, string Caption, string Initial, InputKind Kind, string AcceptLabel)
        {
            InitializeComponent();

            this.Kind = Kind;

            Title = Caption;
            Prompt.Text = PromptText ?? string.Empty;
            Prompt.Visibility = string.IsNullOrEmpty(PromptText) ? Visibility.Collapsed : Visibility.Visible;

            if (!string.IsNullOrEmpty(AcceptLabel)) Accept.Content = AcceptLabel;

            Line.Visibility = Kind == InputKind.Line ? Visibility.Visible : Visibility.Collapsed;
            Block.Visibility = Kind == InputKind.Block ? Visibility.Visible : Visibility.Collapsed;
            Secret.Visibility = Kind == InputKind.Password ? Visibility.Visible : Visibility.Collapsed;

            Accept.IsDefault = Kind != InputKind.Block;

            Control Input = Kind == InputKind.Line ? Line : Kind == InputKind.Block ? Block : (Control)Secret;

            if (Kind == InputKind.Line) Line.Text = Initial ?? string.Empty;
            if (Kind == InputKind.Block) Block.Text = Initial ?? string.Empty;

            if (Kind == InputKind.Password)
            {
                // Nobody sees what is typed, and a new password typed twice with it on is accepted
                void ShowCapsLock() => CapsLock.Visibility = Keyboard.IsKeyToggled(Key.CapsLock) ? Visibility.Visible : Visibility.Collapsed;

                Activated += (s, e) => ShowCapsLock();
                PreviewKeyDown += (s, e) => ShowCapsLock();
                PreviewKeyUp += (s, e) => ShowCapsLock();
            }

            Loaded += (s, e) =>
            {
                Input.Focus();

                if (Kind == InputKind.Line) Line.SelectAll();
            };
        }

        private string Entered => Kind == InputKind.Line ? Line.Text : Kind == InputKind.Block ? Block.Text : Secret.Password;

        private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        /// <summary>Shows the dialog and returns what was typed, or null if it was cancelled.</summary>
        public static string Ask(string Prompt, string Caption = MessageBox.DefaultCaption, string Initial = "", InputKind Kind = InputKind.Line, string AcceptLabel = null)
        {
            string Answer = null;

            Ui.Invoke(() =>
            {
                InputDialog Dialog = new InputDialog(Prompt, Caption, Initial, Kind, AcceptLabel) { Owner = Ui.ActiveWindow };

                if (Dialog.Owner == null)
                {
                    Dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    Dialog.ShowInTaskbar = true; // as in MessageBox.Show
                }

                if (Dialog.ShowDialog() == true) Answer = Dialog.Entered;
            });

            return Answer;
        }
    }
}
