using RBX_Alt_Manager.UI.Theming;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// A button that shows a colour and opens a picker for it: a saturation/brightness square, a hue strip, an optional
    /// transparency strip, a box for typing "#RRGGBB", and a row of ready-made colours.
    /// The value is text ("#RRGGBB" or "#AARRGGBB"); null means "not set", shown as the default label.
    /// </summary>
    public sealed class ColorBox : Button
    {
        private const double SquareWidth = 232, SquareHeight = 132, StripHeight = 14;

        private static readonly string[] Ready =
        {
            "#FFFFFF", "#C8C8C8", "#808080", "#202020", "#000000", "#FF5C6C", "#FF8A3D", "#FFC83D", "#7BD34E", "#2DD4BF",
            "#3DA5FF", "#5B6CFF", "#8B5CF6", "#D946EF", "#FF4FA3", "#8B5A2B", "#1B2A49", "#0D1023", "#2B1055", "#F1EBDF"
        };

        private readonly Border Swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        private readonly TextBlock Label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        private Popup Picker;
        private Rectangle HueBack, AlphaBack;
        private FrameworkElement SquareThumb, HueThumb, AlphaThumb;
        private TextBox HexBox;
        private double Hue, Saturation, Brightness = 1;
        private byte Alpha = 255;
        private bool Showing;
        private string Current;

        /// <summary>Raised whenever the colour changes, including while the picker is being dragged.</summary>
        public event EventHandler ValueChanged;

        /// <summary>Whether see-through colours can be chosen.</summary>
        public bool AllowAlpha { get; set; } = true;

        /// <summary>What the button says while no colour is set.</summary>
        public string DefaultLabel { get; set; } = "Default";

        public string Value
        {
            get => Current;
            set
            {
                Current = ThemeColors.TryParse(value, out Color Parsed) ? ThemeColors.ToHex(Parsed) : null;

                ShowValue();
            }
        }

        public ColorBox()
        {
            // The Windows 11 theme styles Button by exact type, so a subclass has to ask for that style by name.
            SetResourceReference(StyleProperty, typeof(Button));

            MinWidth = 132;
            HorizontalContentAlignment = HorizontalAlignment.Left;

            Swatch.SetResourceReference(Border.BorderBrushProperty, "ControlStrongStrokeColorDefaultBrush");

            StackPanel Face = new StackPanel { Orientation = Orientation.Horizontal };

            Face.Children.Add(Swatch);
            Face.Children.Add(Label);

            Content = Face;

            Loaded += (s, e) => ShowValue(); // DefaultLabel is usually set after the constructor has run
        }

        private void ShowValue()
        {
            bool Set = ThemeColors.TryParse(Current, out Color Parsed);

            Swatch.Background = Set ? ThemeColors.Brush(Parsed) : Brushes.Transparent;
            Swatch.Visibility = Set ? Visibility.Visible : Visibility.Collapsed; // an empty square reads as an unticked box
            Label.Text = Set ? Current : DefaultLabel;
            Label.Margin = new Thickness(Set ? 8 : 0, 0, 0, 0);
            Label.Opacity = Set ? 1 : 0.7;
        }

        protected override void OnClick()
        {
            base.OnClick();

            if (Picker == null) BuildPicker();

            if (ThemeColors.TryParse(Current, out Color Parsed))
            {
                ThemeColors.ToHsv(Parsed, out Hue, out Saturation, out Brightness);

                Alpha = Parsed.A;
            }

            ShowPicker();

            Picker.IsOpen = true;
        }

        private void Commit(bool FromHexBox = false)
        {
            Color Chosen = ThemeColors.FromHsv(Hue, Saturation, Brightness, AllowAlpha ? Alpha : (byte)255);

            Current = ThemeColors.ToHex(Chosen);

            ShowValue();
            ShowPicker(FromHexBox);

            ValueChanged?.Invoke(this, EventArgs.Empty);
        }

        private void Clear()
        {
            Current = null;

            ShowValue();

            Picker.IsOpen = false;

            ValueChanged?.Invoke(this, EventArgs.Empty);
        }

        #region Picker

        private void BuildPicker()
        {
            StackPanel Body = new StackPanel { Width = SquareWidth };

            // Saturation runs left to right and brightness bottom to top, over the chosen hue.
            Grid Square = new Grid { Width = SquareWidth, Height = SquareHeight, Cursor = Cursors.Cross, ClipToBounds = true };

            HueBack = new Rectangle { RadiusX = 4, RadiusY = 4 };

            Square.Children.Add(HueBack);
            Square.Children.Add(new Rectangle { RadiusX = 4, RadiusY = 4, Fill = Frozen(new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0)) });
            Square.Children.Add(new Rectangle { RadiusX = 4, RadiusY = 4, Fill = Frozen(new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90)) });

            SquareThumb = new Ellipse { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.8 } };

            Square.Children.Add(SquareThumb);

            Drag(Square, Position =>
            {
                Saturation = Clamp(Position.X / SquareWidth);
                Brightness = 1 - Clamp(Position.Y / SquareHeight);

                Commit();
            });

            Body.Children.Add(Square);

            // Hue.
            LinearGradientBrush Rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };

            for (int Step = 0; Step <= 6; Step++) Rainbow.GradientStops.Add(new GradientStop(ThemeColors.FromHsv(Step * 60 % 360, 1, 1), Step / 6d));

            Body.Children.Add(Strip(new Rectangle { RadiusX = 4, RadiusY = 4, Fill = Frozen(Rainbow) }, out HueThumb, Position =>
            {
                Hue = Clamp(Position.X / SquareWidth) * 359.9;

                Commit();
            }));

            // Transparency.
            AlphaBack = new Rectangle { RadiusX = 4, RadiusY = 4 };

            FrameworkElement AlphaStrip = Strip(AlphaBack, out AlphaThumb, Position =>
            {
                Alpha = (byte)Math.Round(Clamp(Position.X / SquareWidth) * 255);

                Commit();
            });

            AlphaStrip.ToolTip = "Transparency: left is see-through, right is solid";
            AlphaStrip.Visibility = AllowAlpha ? Visibility.Visible : Visibility.Collapsed;

            Body.Children.Add(AlphaStrip);

            // Typing a colour, and clearing it.
            DockPanel Entry = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            Button Reset = new Button { Content = DefaultLabel, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Remove this colour and go back to the theme's own" };

            Reset.Click += (s, e) => Clear();
            DockPanel.SetDock(Reset, Dock.Right);
            Entry.Children.Add(Reset);

            HexBox = new TextBox { MaxLength = 9, ToolTip = "#RRGGBB, or #AARRGGBB for a see-through colour" };
            HexBox.TextChanged += (s, e) =>
            {
                if (Showing || !ThemeColors.TryParse(HexBox.Text, out Color Typed)) return;

                ThemeColors.ToHsv(Typed, out Hue, out Saturation, out Brightness);

                Alpha = Typed.A;

                Commit(true);
            };
            Entry.Children.Add(HexBox);

            Body.Children.Add(Entry);

            // Ready-made colours.
            WrapPanel Palette = new WrapPanel { Margin = new Thickness(-2, 8, -2, -2) };

            foreach (string Hex in Ready)
            {
                Color Shade = ThemeColors.Parse(Hex).Value;
                Border Chip = new Border { Width = 19.6, Height = 19.6, Margin = new Thickness(2), CornerRadius = new CornerRadius(4), Background = ThemeColors.Brush(Shade), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = Hex };

                Chip.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
                Chip.MouseLeftButtonDown += (s, e) =>
                {
                    ThemeColors.ToHsv(Shade, out Hue, out Saturation, out Brightness);

                    Alpha = 255;

                    Commit();
                };

                Palette.Children.Add(Chip);
            }

            Body.Children.Add(Palette);

            Border Frame = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(8), Child = Body,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35 } };

            Frame.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
            Frame.SetResourceReference(Border.BorderBrushProperty, "SurfaceStrokeColorFlyoutBrush");

            Picker = new Popup { PlacementTarget = this, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, Child = Frame, PopupAnimation = PopupAnimation.Fade };
        }

        private FrameworkElement Strip(Rectangle Back, out FrameworkElement Thumb, Action<Point> Moved)
        {
            Grid Bar = new Grid { Width = SquareWidth, Height = StripHeight, Margin = new Thickness(0, 10, 0, 0), Cursor = Cursors.Hand };

            Thumb = new Border { Width = 6, Height = StripHeight + 4, Margin = new Thickness(0, -2, 0, -2), CornerRadius = new CornerRadius(3), Background = Brushes.White, BorderBrush = Brushes.Black, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };

            Bar.Children.Add(Back);
            Bar.Children.Add(Thumb);

            Drag(Bar, Moved);

            return Bar;
        }

        // The popup already holds the mouse for everything inside it, so following the pointer needs no capture of its own.
        private static void Drag(FrameworkElement Surface, Action<Point> Moved)
        {
            Surface.FillForHitTesting();

            Surface.MouseLeftButtonDown += (s, e) => { Moved(e.GetPosition(Surface)); e.Handled = true; };
            Surface.MouseMove += (s, e) => { if (e.LeftButton == MouseButtonState.Pressed) Moved(e.GetPosition(Surface)); };
        }

        private void ShowPicker(bool KeepHexBox = false)
        {
            if (Picker == null) return;

            Showing = true;

            Color Pure = ThemeColors.FromHsv(Hue, 1, 1), Chosen = ThemeColors.FromHsv(Hue, Saturation, Brightness, Alpha);

            HueBack.Fill = ThemeColors.Brush(Pure);
            AlphaBack.Fill = Frozen(new LinearGradientBrush(Color.FromArgb(0, Chosen.R, Chosen.G, Chosen.B), Color.FromArgb(255, Chosen.R, Chosen.G, Chosen.B), 0));

            SquareThumb.Margin = new Thickness(Saturation * SquareWidth - 6, (1 - Brightness) * SquareHeight - 6, 0, 0);
            HueThumb.Margin = new Thickness(Hue / 360 * SquareWidth - 3, -2, 0, -2);
            AlphaThumb.Margin = new Thickness(Alpha / 255d * SquareWidth - 3, -2, 0, -2);

            if (!KeepHexBox) HexBox.Text = ThemeColors.ToHex(AllowAlpha ? Chosen : Color.FromRgb(Chosen.R, Chosen.G, Chosen.B));

            Showing = false;
        }

        private static double Clamp(double Unit) => Math.Max(0, Math.Min(1, Unit));

        private static Brush Frozen(Brush Made)
        {
            Made.Freeze();

            return Made;
        }

        #endregion
    }

    internal static class SurfaceExtensions
    {
        /// <summary>Gives a panel a see-through background so the whole of it, not just its children, receives mouse events.</summary>
        public static void FillForHitTesting(this FrameworkElement Surface)
        {
            if (Surface is Panel Panel && Panel.Background == null) Panel.Background = Brushes.Transparent;
            else if (Surface is Border Border && Border.Background == null) Border.Background = Brushes.Transparent;
        }
    }
}
