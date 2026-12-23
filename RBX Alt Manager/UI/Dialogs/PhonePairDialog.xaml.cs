using RBX_Alt_Manager.Classes;
using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Shows the QR code a phone scans to be paired (see Classes/PhoneControl.cs). The code in it works once and for two
    /// minutes. A phone that hands it in is then shown here, with a number it shows too, and is only paired when the user
    /// allows it. Closing the window ends the code and turns a waiting phone away.
    /// </summary>
    public partial class PhonePairDialog : Window
    {
        private readonly DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private long Until; // Environment.TickCount64, as the server counts: the PC's clock being set makes no difference
        private string Added;
        private bool Asking; // a phone waits to be allowed

        private PhonePairDialog()
        {
            InitializeComponent();

            Clock.Tick += (s, e) => Tick();
            PhoneControl.Paired += OnPaired;
            PhoneControl.Asked += OnAsked;

            Closed += (s, e) =>
            {
                Clock.Stop();
                PhoneControl.Paired -= OnPaired;
                PhoneControl.Asked -= OnAsked;
                PhoneControl.EndPairing(); // a code nobody is looking at no longer works, and a phone that waits is turned away
                Code.Fill = null;
            };

            // Hidden along with the main window ("Keep running when the window is closed"), it would leave the code working unseen
            IsVisibleChanged += (s, e) => { if (!IsVisible) Ui.Post(() => { if (Application.Current?.MainWindow?.IsVisible == false) Close(); }); };

            NewCode();
        }

        private void OnPaired(string Name) => Ui.Post(() =>
        {
            Added = Name;
            Close();
        });

        private void OnAsked() => Ui.Post(() =>
        {
            if (!IsVisible || !PhoneControl.Waiting(out string Name, out string Browser, out string From, out string Shown)) return;

            Asking = true;

            Code.Fill = null;
            Frame.Visibility = Warning.Visibility = Again.Visibility = Visibility.Collapsed;
            Heading.Text = "Allow this phone?";
            About.Text = "A phone scanned the code and asks to be paired.";
            Who.Text = $"{Name}, using {Browser}\nFrom {From}";
            Number.Text = Shown;
            Request.Visibility = Permit.Visibility = Deny.Visibility = Visibility.Visible;
            Until = Environment.TickCount64 + 120000;

            Clock.Start();
            Tick();
            Activate();
        });

        private void Permit_Click(object sender, RoutedEventArgs e)
        {
            if (PhoneControl.Allow()) return; // Paired closes the window

            Asking = false;
            Back("The phone was not paired: it waited too long, or too many phones are paired already.");
        }

        private void Deny_Click(object sender, RoutedEventArgs e)
        {
            PhoneControl.Refuse();

            Asking = false;
            NewCode();
        }

        // Back to where a code can be asked for, with why
        private void Back(string Why)
        {
            Clock.Stop();
            PhoneControl.EndPairing();

            Code.Fill = null;
            Frame.Visibility = Request.Visibility = Permit.Visibility = Deny.Visibility = Visibility.Collapsed;
            Heading.Text = "Add a phone";
            About.Text = string.Empty;
            State.Text = Why;
            Again.Visibility = Visibility.Visible;
        }

        private void NewCode()
        {
            Asking = false;
            Heading.Text = "Scan this with your phone's camera";
            About.Text = PhoneControl.Anywhere
                ? "Tailscale has to be on, on this PC and on the phone, for the page to open."
                : "The phone has to be on the same Wi-Fi as this PC.";
            Request.Visibility = Permit.Visibility = Deny.Visibility = Visibility.Collapsed;
            Warning.Visibility = Visibility.Visible;

            string Address = PhoneControl.BeginPairing(out string Why);
            bool[,] Squares = Address == null ? null : QrCode.Encode(Address);

            // With Tailscale's certificate the phone has nothing to warn about
            if (Address != null && Uri.TryCreate(Address, UriKind.Absolute, out Uri Where) && Where.HostNameType == UriHostNameType.Dns) Warning.Visibility = Visibility.Collapsed;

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

            Until = Environment.TickCount64 + 120000;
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
            TimeSpan Left = TimeSpan.FromMilliseconds(Math.Max(0, Until - Environment.TickCount64));

            // Whether the code or the waiting phone still counts is the server's to say; the time here is only shown
            if (Asking)
            {
                if (PhoneControl.Waiting(out _, out _, out _, out _)) State.Text = $"The phone waits for {(int)Left.TotalMinutes}:{Left.Seconds:00} more.";
                else
                {
                    Asking = false;
                    Back("Nobody answered in time, so the phone was not paired.");
                }

                return;
            }

            if (PhoneControl.Pairing)
            {
                State.Text = $"This code works once and ends in {(int)Left.TotalMinutes}:{Left.Seconds:00}.";
                return;
            }

            if (PhoneControl.Waiting(out _, out _, out _, out _)) return; // the code was just handed in: the phone is shown in a moment

            Clock.Stop();
            PhoneControl.EndPairing();

            Code.Fill = null;
            Frame.Visibility = Visibility.Collapsed;
            State.Text = Left > TimeSpan.Zero ? "That code no longer works: phone control was turned off." : "The code has run out.";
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
