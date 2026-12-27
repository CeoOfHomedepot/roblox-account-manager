using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RBX_Alt_Manager.UI
{
    /// <summary>A line around the one thing to use next, for the welcome. It blinks a few times as it appears and then stays still, so it costs nothing.</summary>
    internal sealed class GuideRing : Adorner
    {
        private GuideRing(UIElement Around) : base(Around)
        {
            IsHitTestVisible = false; // the click is for what is inside

            Around.IsVisibleChanged += Follow; // Windows' own layer keeps drawing it where the box was
            Follow(null, default);

            if (SystemParameters.ClientAreaAnimation) // off for whoever told Windows to show no animations
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.2, TimeSpan.FromMilliseconds(450)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), FillBehavior = FillBehavior.Stop });
        }

        /// <summary>Puts a ring around it. Null when it is not on screen, as nothing can be drawn over it then.</summary>
        public static GuideRing Put(UIElement Around)
        {
            if (AdornerLayer.GetAdornerLayer(Around) is not AdornerLayer Layer) return null;

            GuideRing Ring = new GuideRing(Around);

            Layer.Add(Ring);

            return Ring;
        }

        private void Follow(object sender, DependencyPropertyChangedEventArgs e) => Visibility = AdornedElement.IsVisible ? Visibility.Visible : Visibility.Hidden;

        public void Remove()
        {
            AdornedElement.IsVisibleChanged -= Follow;

            (Parent as AdornerLayer)?.Remove(this); // the layer it is on: what is no longer on screen can't be asked for its layer
        }

        protected override void OnRender(DrawingContext Context)
        {
            Brush Accent = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? SystemColors.HighlightBrush;
            Rect Box = new Rect(AdornedElement.RenderSize);

            Box.Inflate(3, 3);

            Context.DrawRoundedRectangle(null, new Pen(Accent, 2), Box, 7, 7);
        }
    }
}
