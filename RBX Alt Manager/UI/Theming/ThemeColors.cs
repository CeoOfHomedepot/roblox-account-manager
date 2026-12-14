using System;
using System.Globalization;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>Colour arithmetic for themes: reading and writing "#RRGGBB", lightening, fading, and the like.</summary>
    public static class ThemeColors
    {
        /// <summary>Reads "#RGB", "#RRGGBB" or "#AARRGGBB" (the # is optional). Returns false for anything else, including null.</summary>
        public static bool TryParse(string Text, out Color Parsed)
        {
            Parsed = default;

            if (string.IsNullOrWhiteSpace(Text)) return false;

            string Hex = Text.Trim().TrimStart('#');

            if (Hex.Length == 3) Hex = string.Concat(Hex[0], Hex[0], Hex[1], Hex[1], Hex[2], Hex[2]);
            if (Hex.Length == 6) Hex = "FF" + Hex;

            if (Hex.Length != 8 || !uint.TryParse(Hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint Value)) return false;

            Parsed = Color.FromArgb((byte)(Value >> 24), (byte)(Value >> 16), (byte)(Value >> 8), (byte)Value);

            return true;
        }

        public static Color? Parse(string Text) => TryParse(Text, out Color Parsed) ? Parsed : (Color?)null;

        /// <summary>"#RRGGBB", or "#AARRGGBB" when the colour is see-through.</summary>
        public static string ToHex(Color Value) => Value.A == 255 ? $"#{Value.R:X2}{Value.G:X2}{Value.B:X2}" : $"#{Value.A:X2}{Value.R:X2}{Value.G:X2}{Value.B:X2}";

        public static SolidColorBrush Brush(Color Value)
        {
            SolidColorBrush Made = new SolidColorBrush(Value);

            Made.Freeze();

            return Made;
        }

        public static Color WithAlpha(Color Value, double Alpha) => Color.FromArgb((byte)Math.Round(Math.Max(0, Math.Min(1, Alpha)) * 255), Value.R, Value.G, Value.B);

        /// <summary>Multiplies the colour's own transparency, so a see-through colour stays proportionally see-through.</summary>
        public static Color Fade(Color Value, double Factor) => Color.FromArgb((byte)Math.Round(Math.Max(0, Math.Min(1, Value.A / 255d * Factor)) * 255), Value.R, Value.G, Value.B);

        /// <summary>How bright the colour looks, from 0 (black) to 1 (white).</summary>
        public static double Luminance(Color Value) => (0.2126 * Value.R + 0.7152 * Value.G + 0.0722 * Value.B) / 255d;

        /// <summary>Black or white, whichever is easier to read on top of the colour.</summary>
        public static Color ReadableOn(Color Background) => Luminance(Background) > 0.6 ? Colors.Black : Colors.White;

        /// <summary>Moves the colour's lightness by an amount between -1 and 1, keeping its hue and transparency.</summary>
        public static Color Shift(Color Value, double Amount)
        {
            ToHsl(Value, out double Hue, out double Saturation, out double Lightness);

            Color Moved = FromHsl(Hue, Saturation, Math.Max(0, Math.Min(1, Lightness + Amount)));

            return Color.FromArgb(Value.A, Moved.R, Moved.G, Moved.B);
        }

        /// <summary>A step towards white on a dark colour and towards black on a light one: the usual way to show "hovered".</summary>
        public static Color Emphasize(Color Value, double Amount) => Shift(Value, Luminance(Value) > 0.5 ? -Amount : Amount);

        public static void ToHsl(Color Value, out double Hue, out double Saturation, out double Lightness)
        {
            double R = Value.R / 255d, G = Value.G / 255d, B = Value.B / 255d;
            double Max = Math.Max(R, Math.Max(G, B)), Min = Math.Min(R, Math.Min(G, B)), Delta = Max - Min;

            Lightness = (Max + Min) / 2;
            Hue = 0;
            Saturation = 0;

            if (Delta <= 0) return;

            Saturation = Delta / (1 - Math.Abs(2 * Lightness - 1));

            if (Max == R) Hue = 60 * (((G - B) / Delta) % 6);
            else if (Max == G) Hue = 60 * ((B - R) / Delta + 2);
            else Hue = 60 * ((R - G) / Delta + 4);

            if (Hue < 0) Hue += 360;
        }

        public static Color FromHsl(double Hue, double Saturation, double Lightness)
        {
            double Chroma = (1 - Math.Abs(2 * Lightness - 1)) * Saturation;
            double Section = (Hue % 360) / 60;
            double Second = Chroma * (1 - Math.Abs(Section % 2 - 1));
            double Base = Lightness - Chroma / 2;

            (double R, double G, double B) = Section < 1 ? (Chroma, Second, 0d) : Section < 2 ? (Second, Chroma, 0d) : Section < 3 ? (0d, Chroma, Second) :
                Section < 4 ? (0d, Second, Chroma) : Section < 5 ? (Second, 0d, Chroma) : (Chroma, 0d, Second);

            return Color.FromRgb(ToByte(R + Base), ToByte(G + Base), ToByte(B + Base));
        }

        /// <summary>Hue 0-360, saturation and brightness 0-1: the model the colour picker's square and rainbow strip work in.</summary>
        public static void ToHsv(Color Value, out double Hue, out double Saturation, out double Brightness)
        {
            double R = Value.R / 255d, G = Value.G / 255d, B = Value.B / 255d;
            double Max = Math.Max(R, Math.Max(G, B)), Min = Math.Min(R, Math.Min(G, B)), Delta = Max - Min;

            Brightness = Max;
            Saturation = Max <= 0 ? 0 : Delta / Max;
            Hue = 0;

            if (Delta <= 0) return;

            if (Max == R) Hue = 60 * (((G - B) / Delta) % 6);
            else if (Max == G) Hue = 60 * ((B - R) / Delta + 2);
            else Hue = 60 * ((R - G) / Delta + 4);

            if (Hue < 0) Hue += 360;
        }

        public static Color FromHsv(double Hue, double Saturation, double Brightness, byte Alpha = 255)
        {
            double Chroma = Brightness * Saturation;
            double Section = (Hue % 360) / 60;
            double Second = Chroma * (1 - Math.Abs(Section % 2 - 1));
            double Base = Brightness - Chroma;

            (double R, double G, double B) = Section < 1 ? (Chroma, Second, 0d) : Section < 2 ? (Second, Chroma, 0d) : Section < 3 ? (0d, Chroma, Second) :
                Section < 4 ? (0d, Second, Chroma) : Section < 5 ? (Second, 0d, Chroma) : (Chroma, 0d, Second);

            return Color.FromArgb(Alpha, ToByte(R + Base), ToByte(G + Base), ToByte(B + Base));
        }

        private static byte ToByte(double Unit) => (byte)Math.Round(Math.Max(0, Math.Min(1, Unit)) * 255);
    }
}
