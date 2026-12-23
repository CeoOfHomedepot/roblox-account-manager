using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// A text box that only holds a number within a range.
    /// Type a value and press Enter or leave the box to commit it; Up/Down and the mouse wheel step it while it has focus.
    /// </summary>
    public class NumberBox : TextBox
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(decimal), typeof(NumberBox),
            new FrameworkPropertyMetadata(0m, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged, CoerceValue));

        public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(nameof(Minimum), typeof(decimal), typeof(NumberBox), new PropertyMetadata(0m, OnRangeChanged));
        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(decimal), typeof(NumberBox), new PropertyMetadata(100m, OnRangeChanged));
        public static readonly DependencyProperty IncrementProperty = DependencyProperty.Register(nameof(Increment), typeof(decimal), typeof(NumberBox), new PropertyMetadata(1m));
        public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(nameof(Decimals), typeof(int), typeof(NumberBox), new PropertyMetadata(0, OnRangeChanged));

        /// <summary>Raised after the value changes, whether typed, stepped or set from code.</summary>
        public event EventHandler ValueChanged;

        public decimal Value { get => (decimal)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
        public decimal Minimum { get => (decimal)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
        public decimal Maximum { get => (decimal)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
        public decimal Increment { get => (decimal)GetValue(IncrementProperty); set => SetValue(IncrementProperty, value); }
        public int Decimals { get => (int)GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }

        public NumberBox()
        {
            // The Windows 11 theme styles TextBox by exact type, so a subclass has to ask for that style by name.
            SetResourceReference(StyleProperty, typeof(TextBox));

            MinWidth = 72;
            HorizontalContentAlignment = HorizontalAlignment.Right;
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };

            // The theme leaves a disabled text box at full brightness; dim it so it reads as unavailable.
            IsEnabledChanged += (s, e) => Opacity = IsEnabled ? 1 : 0.4;

            ShowValue();
        }

        private static object CoerceValue(DependencyObject Source, object Raw)
        {
            NumberBox Box = (NumberBox)Source;
            decimal Wanted = (decimal)Raw;

            if (Box.Maximum >= Box.Minimum) Wanted = Math.Max(Box.Minimum, Math.Min(Box.Maximum, Wanted));

            return Math.Round(Wanted, Math.Max(0, Math.Min(10, Box.Decimals)));
        }

        private static void OnValueChanged(DependencyObject Source, DependencyPropertyChangedEventArgs e)
        {
            NumberBox Box = (NumberBox)Source;

            Box.ShowValue();
            Box.ValueChanged?.Invoke(Box, EventArgs.Empty);
        }

        private static void OnRangeChanged(DependencyObject Source, DependencyPropertyChangedEventArgs e)
        {
            Source.CoerceValue(ValueProperty);
            ((NumberBox)Source).ShowValue();
        }

        private void ShowValue() => Text = Value.ToString("F" + Math.Max(0, Math.Min(10, Decimals)), CultureInfo.CurrentCulture);

        private void Commit()
        {
            NumberFormatInfo Format = CultureInfo.CurrentCulture.NumberFormat;
            string Written = Text;

            // 1,5 where a comma groups thousands: it is not where one would be, so it is meant as the decimal sign, and not 15
            if (Decimals > 0 && Format.NumberGroupSeparator is "," or "." && !Written.Contains(Format.NumberDecimalSeparator) && Written.Split(Format.NumberGroupSeparator) is { Length: 2 } Parts && (Parts[1].Length != 3 || Parts[0].TrimStart('-') is "" or "0"))
                Written = string.Join(Format.NumberDecimalSeparator, Parts);

            if (decimal.TryParse(Written, NumberStyles.Number, Format, out decimal Typed) || decimal.TryParse(Written, NumberStyles.Number, CultureInfo.InvariantCulture, out Typed))
                Value = Typed;

            ShowValue(); // also restores the old value when what was typed is not a number
        }

        private void Step(decimal Direction)
        {
            Commit();

            Value += Direction * Increment;

            SelectAll();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            Commit();

            base.OnLostKeyboardFocus(e);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { Commit(); SelectAll(); }
            else if (e.Key == Key.Up) { Step(1); e.Handled = true; }
            else if (e.Key == Key.Down) { Step(-1); e.Handled = true; }

            base.OnPreviewKeyDown(e);
        }

        protected override void OnPreviewTextInput(TextCompositionEventArgs e)
        {
            foreach (char Typed in e.Text)
                if (!char.IsDigit(Typed) && Typed != '-' && Typed != '.' && Typed != ',')
                {
                    e.Handled = true;
                    break;
                }

            base.OnPreviewTextInput(e);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            if (IsKeyboardFocusWithin && !IsReadOnly)
            {
                Step(e.Delta > 0 ? 1 : -1);

                e.Handled = true;
            }

            base.OnMouseWheel(e);
        }
    }
}
