using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>One number over the last hour, day or week as a line. Pointing at it shows the value and how long ago that was.</summary>
    public sealed class StatGraph : FrameworkElement
    {
        private const double Left = 58, Right = 10, Top = 10, Bottom = 20;

        public static readonly DependencyProperty StrokeProperty = Register("Stroke"), GridProperty = Register("Grid"), InkProperty = Register("Ink"), SurfaceProperty = Register("Surface");

        private static DependencyProperty Register(string Name) => DependencyProperty.Register(Name, typeof(Brush), typeof(StatGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        private StatLine Line = new StatLine(0, 1);
        private double? Pointed;

        public StatGraph()
        {
            // The theme's own colors, also when it is changed while this is shown
            SetResourceReference(StrokeProperty, "AccentFillColorDefaultBrush");
            SetResourceReference(GridProperty, "DividerStrokeColorDefaultBrush");
            SetResourceReference(InkProperty, "TextFillColorSecondaryBrush");
            SetResourceReference(SurfaceProperty, "SolidBackgroundFillColorBaseBrush");

            MouseMove += (s, e) => { Pointed = e.GetPosition(this).X; InvalidateVisual(); };
            MouseLeave += (s, e) => { Pointed = null; InvalidateVisual(); };
        }

        private Brush Of(DependencyProperty Which) => (Brush)GetValue(Which);

        public void Show(StatLine Line)
        {
            this.Line = Line;

            InvalidateVisual();
        }

        // The very largest numbers there are cannot be calculated with
        private static double Drawable(double Value) => Math.Clamp(Value, -1e300, 1e300);

        protected override void OnRender(DrawingContext Drawing)
        {
            Drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // so the mouse is seen everywhere on it

            double Wide = ActualWidth - Left - Right, High = ActualHeight - Top - Bottom;

            if (Wide < 20 || High < 20) return;

            // The samples, and last of all what it is now
            List<(double Ago, double Value)> Known = new List<(double, double)>();

            for (int i = 0; i < Line.Points.Length; i++) Known.Add(((Line.Points.Length - 1 - i) * Line.StepSeconds + Line.LastSeconds, Drawable(Line.Points[i])));

            Known.Add((0, Drawable(Line.Now)));

            List<double> Values = Known.Where(Each => double.IsFinite(Each.Value)).Select(Each => Each.Value).ToList();

            if (Values.Count == 0) { Write(Drawing, "No numbers yet", Left + Wide / 2, Top + High / 2 - 8, 0.5); return; }

            (double Low, double Step) = Scale(Values.Min(), Values.Max());
            double Tall = Step * 4, Span = Line.Points.Length * (double)Line.StepSeconds;

            double X(double Ago) => Left + Wide * (1 - Ago / Span);
            double Y(double Value) => Top + High * (1 - (Value - Low) / Tall);

            Pen Thin = new Pen(Of(GridProperty), 1);

            for (int i = 0; i <= 4; i += 2)
            {
                double At = Math.Round(Y(Low + Step * i)) + 0.5;

                Drawing.DrawLine(Thin, new Point(Left, At), new Point(Left + Wide, At));
                Write(Drawing, Short(Low + Step * i, Step), Left - 8, At - 8, 1);
            }

            Write(Drawing, Since(Span), Left, Top + High + 4, 0);
            Write(Drawing, "Now", Left + Wide, Top + High + 4, 1);

            Pen Thick = new Pen(Of(StrokeProperty), 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            StreamGeometry Path = new StreamGeometry();

            using (StreamGeometryContext Draw = Path.Open())
            {
                bool Joined = false;

                foreach ((double Ago, double Value) in Known)
                {
                    if (!double.IsFinite(Value)) { Joined = false; continue; } // not connected then: a gap, not a line across it

                    Point At = new Point(X(Ago), Y(Value));

                    if (Joined) Draw.LineTo(At, true, true);
                    else { Draw.BeginFigure(At, false, false); Draw.LineTo(At, true, true); }

                    Joined = true;
                }
            }

            Path.Freeze();
            Drawing.DrawGeometry(null, Thick, Path);

            if (!(Pointed is double Mouse)) return;

            (double Ago, double Value) Near = Known.Where(Each => double.IsFinite(Each.Value)).OrderBy(Each => Math.Abs(X(Each.Ago) - Mouse)).First();
            Point Dot = new Point(X(Near.Ago), Y(Near.Value));

            Drawing.DrawLine(Thin, new Point(Dot.X, Top), new Point(Dot.X, Top + High));
            Drawing.DrawEllipse(Of(StrokeProperty), new Pen(Of(SurfaceProperty), 2), Dot, 5, 5);

            string Label = $"{NexusServer.StatText(Near.Value)}  ·  {(Near.Ago == 0 ? "now" : Since(Near.Ago))}";
            FormattedText Text = Format(Label);
            double Start = Math.Max(Left, Math.Min(Dot.X - Text.Width / 2, Left + Wide - Text.Width));
            double Above = Dot.Y - 30 < 0 ? Dot.Y + 10 : Dot.Y - 30;

            Drawing.DrawRoundedRectangle(Of(SurfaceProperty), Thin, new Rect(Start - 6, Above, Text.Width + 12, Text.Height + 6), 4, 4);
            Drawing.DrawText(Text, new Point(Start, Above + 3));
        }

        // Of more than an hour the time it was: "31.5 hours ago" would have to be worked out. A week ago was the same day of the week as today.
        private static string Since(double Seconds) => Seconds switch
        {
            < 60 => $"{Seconds:0} s ago",
            < 3600 => $"{Seconds / 60:0.#} min ago",
            3600 => "1 hour ago",
            _ => string.Format(CultureInfo.CurrentCulture, Seconds < 20 * 3600 ? "{0:t}" : Seconds < 6 * 24 * 3600 ? "{0:ddd} {0:t}" : "{0:ddd} {0:M}, {0:t}", DateTimeOffset.UtcNow.AddSeconds(-Seconds).LocalDateTime) // counted in UTC: the clock may have changed for summer in between
        };

        // Round steps, four of them over the whole height. A number that never changed gets a line in the middle.
        internal static (double Low, double Step) Scale(double Least, double Most)
        {
            double Range = Most - Least;

            if (Range <= Math.Max(Math.Abs(Most) * 1e-6, 1e-300)) { Range = Math.Max(Math.Abs(Most) * 0.1, 1); Least -= Range / 2; Most += Range / 2; }

            for (double Size = Math.Pow(10, Math.Floor(Math.Log10(Range / 4))); ; Size *= 10)
                foreach (double Step in new[] { Size, Size * 2, Size * 2.5, Size * 5 })
                {
                    double Low = Math.Floor(Least / Step) * Step;

                    if (Low + Step * 4 >= Most) return (Low, Step);
                }
        }

        /// <summary>1.2K, 3.4M: a scale has little room. With as many decimals as it takes to tell one step from the next.</summary>
        internal static string Short(double Value, double Step)
        {
            double Size = Math.Abs(Value);
            string Decimals(double Of) => "0." + new string('#', (int)Math.Clamp(1 - Math.Floor(Math.Log10(Step / Of)), 2, 8));

            foreach ((double From, string Letter) in new[] { (1e12, "T"), (1e9, "B"), (1e6, "M"), (1e3, "K") })
                if (Size >= From) return Size >= From * 1e5 ? Value.ToString("0.#E+0", CultureInfo.CurrentCulture) : (Value / From).ToString(Decimals(From), CultureInfo.CurrentCulture) + Letter;

            return Value.ToString(Decimals(1), CultureInfo.CurrentCulture);
        }

        private FormattedText Format(string Text) => new FormattedText(Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Of(InkProperty) ?? Brushes.Gray, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        // Anchor: 0 the text starts at X, 1 it ends there
        private void Write(DrawingContext Drawing, string Text, double X, double Y, double Anchor)
        {
            FormattedText Made = Format(Text);

            Drawing.DrawText(Made, new Point(X - Made.Width * Anchor, Y));
        }
    }
}
