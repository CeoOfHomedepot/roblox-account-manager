using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>
    /// Builds the rows that edit a theme: one set for the whole app and one for each customizable part.
    /// Used by both the Appearance tab in Settings and the advanced theme editor, so the two always offer the same controls.
    /// Every change is written to the current theme and shown at once; changing a built-in theme first makes a copy of it.
    /// </summary>
    public static class ThemeForms
    {
        private const string DefaultChoice = "Default";

        private static readonly string[] Weights = { DefaultChoice, "Light", "Normal", "Medium", "SemiBold", "Bold" };

        private static string[] FontNames;

        private static string[] Fonts => FontNames ??= new[] { DefaultChoice }.Concat(System.Windows.Media.Fonts.SystemFontFamilies.Select(Family => Family.Source).Distinct().OrderBy(Name => Name, StringComparer.OrdinalIgnoreCase)).ToArray();

        private static Style Shared(string Key) => (Style)Application.Current.FindResource(Key);

        private static ThemeDefinition Theme => ThemeStore.Current;

        /// <summary>The style to write a change into. Reading it is what turns a built-in theme into an editable copy.</summary>
        private static ComponentStyle Edit(string Key) => ThemeStore.Editable().For(Key);

        #region Rows

        /// <summary>Adds a label with a control to its right and returns the row, so it can be hidden while it does not apply.</summary>
        public static FrameworkElement Line(Panel Rows, string Title, FrameworkElement Control, string About = null)
        {
            DockPanel Row = new DockPanel { MinHeight = 40, LastChildFill = true };

            Control.VerticalAlignment = VerticalAlignment.Center;
            Control.Margin = new Thickness(20, 4, 0, 4);
            DockPanel.SetDock(Control, Dock.Right);
            Row.Children.Add(Control);

            // Screen readers announce a control by its name, and these controls have no caption of their own: give them the row's.
            FrameworkElement Named = Control is Panel Group && Group.Children.Count > 0 ? Group.Children.OfType<Control>().FirstOrDefault() ?? Control : Control;

            if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(Named))) System.Windows.Automation.AutomationProperties.SetName(Named, Title);

            StackPanel Words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) };

            TextBlock Label = new TextBlock { Text = Title, Style = Shared("FieldLabel"), TextWrapping = TextWrapping.Wrap };

            Row.Tag = Label; // lets a row be relabelled when what it controls changes
            Words.Children.Add(Label);

            if (About != null) Words.Children.Add(new TextBlock { Text = About, Style = Shared("Hint"), Margin = new Thickness(0, 1, 0, 0) });

            Row.Children.Add(Words);
            Rows.Children.Add(Row);

            return Row;
        }

        private static ComboBox Choice(IEnumerable<string> Items, string Selected, Action<string> Changed, double Width = 180)
        {
            ComboBox Box = new ComboBox { Width = Width, ItemsSource = Items, SelectedItem = Selected };

            Box.SelectionChanged += (s, e) => { if (Box.SelectedItem is string Picked) Changed(Picked); };

            return Box;
        }

        private static ColorBox Colour(string Value, Action<string> Changed, string DefaultLabel = DefaultChoice, bool AllowAlpha = true)
        {
            ColorBox Box = new ColorBox { Value = Value, DefaultLabel = DefaultLabel, AllowAlpha = AllowAlpha, Width = 150 };

            Box.ValueChanged += (s, e) => Changed(Box.Value);

            return Box;
        }

        /// <summary>
        /// A slider with its value written beside it. With <paramref name="Optional"/>, a reset button puts the setting back to "Default"
        /// (reported as null) and the slider then rests on <paramref name="Rest"/>, the value the default amounts to.
        /// </summary>
        private static FrameworkElement Slide(double Minimum, double Maximum, double Step, double? Value, double Rest, Func<double, string> Describe, Action<double?> Changed, bool Optional)
        {
            StackPanel Row = new StackPanel { Orientation = Orientation.Horizontal };
            Slider Bar = new Slider { Minimum = Minimum, Maximum = Maximum, TickFrequency = Step, IsSnapToTickEnabled = true, Width = 150, VerticalAlignment = VerticalAlignment.Center, Value = Value ?? Rest };
            TextBlock Shown = new TextBlock { Width = 62, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Style = Shared("Hint"), TextWrapping = TextWrapping.NoWrap };
            bool Quiet = false;

            void Show(double? Now) => Shown.Text = Now == null ? DefaultChoice : Describe(Now.Value);

            Show(Optional ? Value : Value ?? Rest);

            Bar.ValueChanged += (s, e) =>
            {
                if (Quiet) return;

                Show(Bar.Value);
                Changed(Bar.Value);
            };

            Row.Children.Add(Bar);
            Row.Children.Add(Shown);

            if (Optional)
            {
                Button Reset = new Button { Style = Shared("IconButton"), Content = "", Width = 28, Height = 28, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Back to the default" };

                Reset.Click += (s, e) =>
                {
                    Quiet = true;
                    Bar.Value = Rest;
                    Quiet = false;

                    Show(null);
                    Changed(null);
                };

                Row.Children.Add(Reset);
            }

            return Row;
        }

        private static string Pixels(double Value) => Value.ToString("0.#", CultureInfo.CurrentCulture) + " px";

        #endregion

        #region The whole app

        /// <summary>Rows for the settings that apply everywhere: mode, accent colour, font, size and roundness.</summary>
        public static void BuildGeneral(StackPanel Rows)
        {
            Line(Rows, "Mode", Choice(AppTheme.Modes, AppTheme.Current, AppTheme.Set, 150), "Dark, light, or System to follow Windows. The theme's colours are layered on top.");

            Line(Rows, "Accent colour", Colour(Theme.Accent, Value => { ThemeStore.Editable().Accent = Value; ThemeStore.Touch(); }, "Windows accent", false),
                "Highlights such as the main buttons, ticks and the selected page.");

            Line(Rows, "Font", Choice(Fonts, Theme.FontFamily ?? DefaultChoice, Picked => { ThemeStore.Editable().FontFamily = Picked == DefaultChoice ? null : Picked; ThemeStore.Touch(); }, 220),
                "Used everywhere unless a part is given its own font.");

            Line(Rows, "Interface size", Slide(80, 150, 5, Theme.Scale * 100, 100, Value => Value.ToString("0", CultureInfo.CurrentCulture) + "%",
                Value => { ThemeStore.Editable().Scale = (Value ?? 100) / 100; ThemeStore.Touch(); }, false), "Makes everything larger or smaller.");

            Line(Rows, "Roundness", Slide(0, 16, 1, Theme.CornerRadius, 4, Pixels, Value => { ThemeStore.Editable().CornerRadius = Value; ThemeStore.Touch(); }, true),
                "How rounded buttons, boxes and cards are.");
        }

        #endregion

        #region One part

        /// <summary>Rows for everything that can be changed about one part of the interface.</summary>
        public static void BuildComponent(StackPanel Rows, ThemeComponent Part)
        {
            ComponentStyle Now = Theme.Find(Part.Key);

            if (Part.Has(ThemeParts.RichBackground)) BuildFill(Rows, Part);
            else if (Part.Has(ThemeParts.Background))
                Line(Rows, Part.BackgroundLabel, Colour(Now?.Background?.Color, Value =>
                {
                    Edit(Part.Key).Background = Value == null ? null : ThemeFill.Of(Value);

                    ThemeStore.Touch();
                }));

            if (Part.Has(ThemeParts.Foreground)) Line(Rows, Part.ForegroundLabel, Colour(Now?.Foreground, Value => { Edit(Part.Key).Foreground = Value; ThemeStore.Touch(); }));
            if (Part.Has(ThemeParts.Accent)) Line(Rows, Part.AccentLabel, Colour(Now?.Accent, Value => { Edit(Part.Key).Accent = Value; ThemeStore.Touch(); }));
            if (Part.Has(ThemeParts.Border)) Line(Rows, Part.BorderLabel, Colour(Now?.Border, Value => { Edit(Part.Key).Border = Value; ThemeStore.Touch(); }));

            if (Part.Has(ThemeParts.BorderThickness))
                Line(Rows, "Border width", Slide(0, 6, 0.5, Now?.BorderThickness, 1, Pixels, Value => { Edit(Part.Key).BorderThickness = Value; ThemeStore.Touch(); }, true));

            if (Part.Has(ThemeParts.CornerRadius))
                Line(Rows, "Corner roundness", Slide(0, 28, 1, Now?.CornerRadius, 8, Pixels, Value => { Edit(Part.Key).CornerRadius = Value; ThemeStore.Touch(); }, true));

            if (Part.Has(ThemeParts.Font))
            {
                Line(Rows, "Font", Choice(Fonts, Now?.FontFamily ?? DefaultChoice, Picked => { Edit(Part.Key).FontFamily = Picked == DefaultChoice ? null : Picked; ThemeStore.Touch(); }, 220));
                Line(Rows, "Text size", Slide(8, 48, 1, Now?.FontSize, DefaultSize(Part.Key), Pixels, Value => { Edit(Part.Key).FontSize = Value; ThemeStore.Touch(); }, true));
                Line(Rows, "Weight", Choice(Weights, Now?.FontWeight ?? DefaultChoice, Picked => { Edit(Part.Key).FontWeight = Picked == DefaultChoice ? null : Picked; ThemeStore.Touch(); }, 150));
            }
        }

        private static double DefaultSize(string Key)
        {
            switch (Key)
            {
                case ThemeComponent.Title_: return 28;
                case ThemeComponent.Section: return 14;
                case ThemeComponent.Widget: return 13;
                default: return 12;
            }
        }

        /// <summary>Rows for a background that can be a colour, a gradient or a picture. Only the rows for the chosen kind are shown.</summary>
        private static void BuildFill(StackPanel Rows, ThemeComponent Part)
        {
            ThemeFill Now = Theme.Find(Part.Key)?.Background ?? new ThemeFill();

            ThemeFill Fill() // the fill to change, created the first time it is needed
            {
                ComponentStyle Style = Edit(Part.Key);

                return Style.Background ??= new ThemeFill();
            }

            string[] Labels = { "Theme default", "Colour", "Gradient", "Picture" };
            int Index = Math.Max(0, Array.IndexOf(ThemeFill.Kinds, Now.Kind));

            FrameworkElement ColourRow = null, SecondRow = null, AngleRow = null, PictureRow = null, StrengthRow = null, BlurRow = null, FitRow = null;
            ColorBox First = null, Second = null;
            TextBlock FileName = new TextBlock { Style = Shared("Hint"), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 150, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };

            void ShowRows(string Kind)
            {
                bool Solid = Kind == ThemeFill.Solid, Blend = Kind == ThemeFill.Gradient, Picture = Kind == ThemeFill.Picture;

                ColourRow.Visibility = Solid || Blend || Picture ? Visibility.Visible : Visibility.Collapsed;
                SecondRow.Visibility = AngleRow.Visibility = Blend ? Visibility.Visible : Visibility.Collapsed;
                PictureRow.Visibility = StrengthRow.Visibility = BlurRow.Visibility = FitRow.Visibility = Picture ? Visibility.Visible : Visibility.Collapsed;

                ((TextBlock)ColourRow.Tag).Text = Blend ? "From" : Picture ? "Colour behind the picture" : "Colour";
            }

            Line(Rows, Part.BackgroundLabel, Choice(Labels, Labels[Index], Picked =>
            {
                ThemeFill Target = Fill();

                Target.Kind = ThemeFill.Kinds[Array.IndexOf(Labels, Picked)];

                // Start from something visible rather than nothing.
                if (Target.Kind != ThemeFill.Default && Target.Kind != ThemeFill.Picture && Target.Color == null) First.Value = Target.Color = ThemeEngine.IsDark ? "#1B1D2B" : "#F1F3F9";
                if (Target.Kind == ThemeFill.Gradient && Target.Color2 == null) Second.Value = Target.Color2 = ThemeEngine.IsDark ? "#3A1F5C" : "#DDE6FF";

                ShowRows(Target.Kind);

                ThemeStore.Touch();
            }, 170));

            ColourRow = Line(Rows, "Colour", First = Colour(Now.Color, Value => { Fill().Color = Value; ThemeStore.Touch(); }, "None"));
            SecondRow = Line(Rows, "To", Second = Colour(Now.Color2, Value => { Fill().Color2 = Value; ThemeStore.Touch(); }, "None"));
            AngleRow = Line(Rows, "Direction", Slide(0, 360, 15, Now.Angle, 90, Value => Value.ToString("0", CultureInfo.CurrentCulture) + "°", Value => { Fill().Angle = Value ?? 90; ThemeStore.Touch(); }, false));

            StackPanel Picker = new StackPanel { Orientation = Orientation.Horizontal };
            Button Choose = new Button { Content = "Choose picture or GIF..." };

            FileName.Text = string.IsNullOrEmpty(Now.Image) ? "No picture chosen" : ThemeStore.ResolveImage(Now.Image) == null ? "Picture is missing" : Path.GetFileName(Now.Image);

            Choose.Click += (s, e) =>
            {
                OpenFileDialog Dialog = new OpenFileDialog { Title = "Choose a background picture or GIF", Filter = "Pictures and GIFs|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|All files (*.*)|*.*" };

                if (Dialog.ShowDialog(Window.GetWindow(Choose)) != true) return;

                try
                {
                    string Stored = ThemeStore.ImportImage(Dialog.FileName);
                    ThemeFill Target = Fill();

                    Target.Image = Stored;
                    Target.Kind = ThemeFill.Picture;

                    FileName.Text = Path.GetFileName(Dialog.FileName);

                    ThemeStore.Touch();
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is NotSupportedException)
                {
                    MessageBox.Show($"Could not use that picture.\n\n{x.Message}", "Theme", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            Picker.Children.Add(FileName);
            Picker.Children.Add(Choose);

            PictureRow = Line(Rows, "Picture", Picker);
            StrengthRow = Line(Rows, "Picture strength", Slide(5, 100, 5, Now.ImageOpacity * 100, 100, Value => Value.ToString("0", CultureInfo.CurrentCulture) + "%",
                Value => { Fill().ImageOpacity = (Value ?? 100) / 100; ThemeStore.Touch(); }, false), "Lower it to let the colour behind show through and keep text readable.");
            BlurRow = Line(Rows, "Blur", Slide(0, 40, 1, Now.Blur, 0, Pixels, Value => { Fill().Blur = Value ?? 0; ThemeStore.Touch(); }, false));
            FitRow = Line(Rows, "Fit", Choice(ThemeFill.Stretches, Array.IndexOf(ThemeFill.Stretches, Now.Stretch) >= 0 ? Now.Stretch : ThemeFill.Stretches[0], Picked => { Fill().Stretch = Picked; ThemeStore.Touch(); }, 150));

            ShowRows(Now.Kind);
        }

        #endregion

        #region Previews

        /// <summary>A small picture of a theme for the theme list: its backdrop, a card, a line of text and its accent colour.</summary>
        public static FrameworkElement Preview(ThemeDefinition Shown)
        {
            bool Dark = Shown.Base == "Light" ? false : Shown.Base == "System" ? ThemeEngine.IsDark : true;

            Brush Back = ThemeEngine.PreviewFill(Shown.Find(ThemeComponent.Window)?.Background) ?? ThemeColors.Brush(Dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));
            Brush Card = ThemeEngine.PreviewFill(Shown.Find(ThemeComponent.Card)?.Background) ?? ThemeColors.Brush(Dark ? Color.FromArgb(0x14, 255, 255, 255) : Color.FromArgb(0xB3, 255, 255, 255));
            Color Ink = ThemeColors.Parse(Shown.Find(ThemeComponent.Text)?.Foreground) ?? (Dark ? Colors.White : Color.FromRgb(0x1B, 0x1B, 0x1B));
            Brush Accent = ThemeColors.TryParse(Shown.Accent, out Color Custom) ? ThemeColors.Brush(Custom) : SystemColors.AccentColorBrush;

            Grid Layers = new Grid();

            Layers.Children.Add(new Border { Background = Back, CornerRadius = new CornerRadius(5) });

            StackPanel CardBody = new StackPanel { Margin = new Thickness(7, 6, 7, 6) };

            CardBody.Children.Add(new Border { Height = 4, Width = 40, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Background = ThemeColors.Brush(Ink) });
            CardBody.Children.Add(new Border { Height = 3, Width = 58, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0), Background = ThemeColors.Brush(ThemeColors.Fade(Ink, 0.5)) });
            CardBody.Children.Add(new Border { Height = 9, Width = 30, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 7, 0, 0), Background = Accent });

            Layers.Children.Add(new Border { Background = Card, CornerRadius = new CornerRadius(4), Margin = new Thickness(22, 9, 9, 9), Child = CardBody,
                BorderThickness = new Thickness(1), BorderBrush = ThemeColors.Brush(ThemeColors.Parse(Shown.Find(ThemeComponent.Card)?.Border) ?? ThemeColors.Fade(Ink, 0.12)) });

            StackPanel Rail = new StackPanel { Margin = new Thickness(7, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

            for (int Dot = 0; Dot < 4; Dot++)
                Rail.Children.Add(new Border { Width = 8, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 0, 5), Background = Dot == 0 ? Accent : ThemeColors.Brush(ThemeColors.Fade(Ink, 0.4)) });

            Layers.Children.Add(Rail);

            return Layers;
        }

        #endregion
    }
}
