using RBX_Alt_Manager.Classes;
using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Shows the QR code a phone scans to be paired (see Classes/PhoneControl.cs). The code in it works once and for two
    /// minutes; closing the window ends it at once.
    /// </summary>
    public partial class PhonePairDialog : Window
    {
        private readonly DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private DateTime Until;
        private string Added;

        private PhonePairDialog()
        {
            InitializeComponent();

            About.Text = PhoneControl.Anywhere
                ? "Tailscale has to be on, on this PC and on the phone, for the page to open."
                : "The phone has to be on the same Wi-Fi as this PC.";

            Clock.Tick += (s, e) => Tick();
            PhoneControl.Paired += OnPaired;

            Closed += (s, e) =>
            {
                Clock.Stop();
                PhoneControl.Paired -= OnPaired;
                PhoneControl.EndPairing(); // a code nobody is looking at no longer works
                Code.Fill = null;
            };

            NewCode();
        }

        private void OnPaired(string Name) => Ui.Post(() =>
        {
            Added = Name;
            Close();
        });

        private void NewCode()
        {
            string Address = PhoneControl.BeginPairing(out string Why);
            bool[,] Squares = Address == null ? null : QrCode.Encode(Address);

            Address = null;

            if (Squares == null)
            {
                Clock.Stop();
                Code.Fill = null;
                Frame.Visibility = Visibility.Collapsed;
                State.Text = Why ?? "The code could not be made.";
                Again.Visibility = Visibility.Visible;
                return;
            }

            // An empty edge four squares wide is part of a QR code. Every square gets a whole number of pixels, so the edges stay sharp.
            int Size = Squares.GetLength(0), Scale = Math.Max(3, 270 / (Size + 8));

            Frame.Padding = new Thickness(4 * Scale);
            Frame.Visibility = Visibility.Visible;
            Code.Width = Code.Height = Size * Scale;
            Code.Fill = Draw(Squares, Size);
            RenderOptions.SetEdgeMode(Code, EdgeMode.Aliased);

            Until = DateTime.UtcNow.AddMinutes(2);
            Again.Visibility = Visibility.Collapsed;

            Clock.Start();
            Tick();
        }

        private static Brush Draw(bool[,] Squares, int Size)
        {
            StreamGeometry Shape = new StreamGeometry { FillRule = FillRule.Nonzero };

            using (StreamGeometryContext Pen = Shape.Open())
                for (int Y = 0; Y < Size; Y++)
                    for (int X = 0; X < Size; X++)
                    {
                        if (!Squares[Y, X]) continue;

                        int From = X;

                        while (X + 1 < Size && Squares[Y, X + 1]) X++; // a run of dark squares is one rectangle

                        Pen.BeginFigure(new Point(From, Y), true, true);
                        Pen.LineTo(new Point(X + 1, Y), false, false);
                        Pen.LineTo(new Point(X + 1, Y + 1), false, false);
                        Pen.LineTo(new Point(From, Y + 1), false, false);
                    }

            Shape.Freeze();

            // The whole code, corner to corner, whichever squares are dark
            DrawingBrush Picture = new DrawingBrush(new GeometryDrawing(Brushes.Black, null, Shape)) { Viewbox = new Rect(0, 0, Size, Size), ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };

            Picture.Freeze();

            return Picture;
        }

        private void Tick()
        {
            TimeSpan Left = Until - DateTime.UtcNow;

            if (Left > TimeSpan.Zero && PhoneControl.Pairing)
            {
                State.Text = $"This code works once and ends in {(int)Left.TotalMinutes}:{Left.Seconds:00}.";
                return;
            }

            Clock.Stop();
            PhoneControl.EndPairing();

            Code.Fill = null;
            Frame.Visibility = Visibility.Collapsed;
            State.Text = Left > TimeSpan.Zero ? "That code no longer works: it was tried with a wrong code too often, or phone control was turned off." : "The code has run out.";
            Again.Visibility = Visibility.Visible;
        }

        private void Again_Click(object sender, RoutedEventArgs e) => NewCode();

        /// <summary>Shows a code until a phone is paired or the window is closed. Returns the new phone's name, or null.</summary>
        public static string Ask(Window Owner)
        {
            PhonePairDialog Dialog = new PhonePairDialog { Owner = Owner };

            Dialog.ShowDialog();

            return Dialog.Added;
        }
    }
}
