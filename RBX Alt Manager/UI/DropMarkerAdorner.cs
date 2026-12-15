using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Shows where a drag in the account list would land: a line between two accounts or groups,
    /// or an outline round a group's header when the accounts would go into that group.
    /// </summary>
    internal sealed class DropMarkerAdorner : Adorner
    {
        private bool IsLine, Shown;
        private Point From, To;
        private Rect Box, Visible;

        public DropMarkerAdorner(UIElement Adorned) : base(Adorned)
        {
            IsHitTestVisible = false; // the drag must keep seeing the rows underneath
        }

        public void ShowLine(Point From, Point To, Rect Visible)
        {
            if (Shown && IsLine && this.From == From && this.To == To && this.Visible == Visible) return;

            IsLine = true;
            Shown = true;
            this.From = From;
            this.To = To;
            this.Visible = Visible;

            InvalidateVisual();
        }

        public void ShowBox(Rect Box, Rect Visible)
        {
            if (Shown && !IsLine && this.Box == Box && this.Visible == Visible) return;

            IsLine = false;
            Shown = true;
            this.Box = Box;
            this.Visible = Visible;

            InvalidateVisual();
        }

        public void Hide()
        {
            if (!Shown) return;

            Shown = false;

            InvalidateVisual();
        }

        private Brush Accent() => (AdornedElement as FrameworkElement)?.TryFindResource("AccentFillColorDefaultBrush") as Brush ?? SystemColors.HighlightBrush;

        protected override void OnRender(DrawingContext Context)
        {
            if (!Shown) return;

            Brush Fill = Accent();

            Context.PushClip(new RectangleGeometry(Visible));

            if (IsLine)
            {
                Pen Line = new Pen(Fill, 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

                Context.DrawLine(Line, From, To);

                // A ring at each end makes the line easy to pick out from the rows' own borders.
                Pen Ring = new Pen(Fill, 2);

                Context.DrawEllipse(null, Ring, From, 4, 4);
                Context.DrawEllipse(null, Ring, To, 4, 4);
            }
            else
            {
                Brush Tint = Fill.CloneCurrentValue();
                Tint.Opacity = 0.18;

                Context.DrawRoundedRectangle(Tint, new Pen(Fill, 2), Box, 4, 4);
            }

            Context.Pop();
        }
    }
}
