using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>
    /// Turns a <see cref="ThemeDefinition"/> into live resources.
    ///
    /// The app's look comes from three resource dictionaries, searched last to first:
    ///   1. WPF's built-in Windows 11 (Fluent) theme, in dark or light.
    ///   2. Theme.xaml, the app's own styles. They read every colour, font and radius through "Ram.*" keys.
    ///   3. The dictionary built here. It always defines every "Ram.*" key (a theme's value, or else the Fluent look it replaces)
    ///      and, where a theme asks for it, redefines Fluent's own keys so the built-in controls change too.
    ///
    /// Applying a theme builds a new third dictionary and swaps it in, so everything on screen updates at once.
    /// </summary>
    public static class ThemeEngine
    {
        private static ResourceDictionary Fluent, Overrides, Next;
        private static ResourceDictionary KeysOwner;
        private static string[] BrushKeys;
        private static bool Hooked;
        private static DispatcherTimer Reapply;

        private static double Scale = 1;
        private static bool DialogFilled;
        private static Color? MainCaption, DialogCaption;

        /// <summary>The theme on screen.</summary>
        public static ThemeDefinition Active { get; private set; }

        /// <summary>Whether the look underneath the theme is the dark one (also true for System while Windows is dark).</summary>
        public static bool IsDark { get; private set; } = true;

        /// <summary>Raised on the interface thread after a theme has been applied.</summary>
        public static event Action Applied;

        public static void Apply(ThemeDefinition Theme)
        {
            Application App = Application.Current;

            if (App == null || Theme == null) return;

            Active = Theme;

            ThemeMode Wanted = Theme.Base == "Light" ? ThemeMode.Light : Theme.Base == "System" ? ThemeMode.System : ThemeMode.Dark;

            if (App.ThemeMode != Wanted) App.ThemeMode = Wanted;

            Fluent = App.Resources.MergedDictionaries.FirstOrDefault(Merged => Merged.Source != null && Merged.Source.OriginalString.IndexOf("PresentationFramework.Fluent", StringComparison.OrdinalIgnoreCase) >= 0);
            Next = new ResourceDictionary();

            Color Primary = (Fluent?["TextFillColorPrimaryBrush"] as SolidColorBrush)?.Color ?? Colors.White;

            IsDark = ThemeColors.Luminance(Primary) > 0.5;

            try { Build(Theme); }
            catch (Exception x) { Program.Logger.Error($"Could not apply the theme '{Theme.Name}': {x}"); }

            // Swap: add the new values before removing the old ones so no key is ever missing in between.
            App.Resources.MergedDictionaries.Add(Next);

            if (Overrides != null) App.Resources.MergedDictionaries.Remove(Overrides);

            Overrides = Next;
            Next = null;

            ForgetUnusedPictures();

            foreach (Window Open in App.Windows.OfType<Window>()) Attach(Open);

            Hook();

            Applied?.Invoke();
        }

        #region Windows

        /// <summary>
        /// Gives a window the theme's font, zoom, background and title bar colour.
        /// Every window gets this when it loads; the main window also calls it from its constructor so it never shows unthemed.
        /// </summary>
        public static void Attach(Window Target)
        {
            if (Target == null) return;

            Target.SetResourceReference(Control.FontFamilyProperty, "Ram.Font");
            Target.SetResourceReference(Control.FontSizeProperty, "Ram.Text.FontSize");

            bool Main = Target is MainWindow;
            bool Browser = Target.Content is HwndHost; // a browser window is filled by a web view, which draws itself: leave its window alone

            if (!Main && !Browser)
            {
                // Only set while a theme asks for it: the Windows theme chooses the right default itself (it differs on Windows 10).
                if (DialogFilled) Target.SetResourceReference(Control.BackgroundProperty, "Ram.Dialog.Background");
                else Target.ClearValue(Control.BackgroundProperty);
            }

            if (!Browser && Target.Content is FrameworkElement Root)
            {
                if (Math.Abs(Scale - 1) < 0.001) Root.ClearValue(FrameworkElement.LayoutTransformProperty);
                else
                {
                    ScaleTransform Zoom = new ScaleTransform(Scale, Scale);

                    Zoom.Freeze();

                    Root.LayoutTransform = Zoom;
                }
            }

            SetCaption(Target, Main ? MainCaption : Browser ? null : DialogCaption ?? MainCaption);
        }

        private static void Hook()
        {
            if (Hooked) return;

            Hooked = true;

            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((Sender, Args) =>
            {
                if (Sender is Window Loaded && Overrides != null) Attach(Loaded);
            }));

            // Values that stand in for the Windows look (and the accent colour) are copied when a theme is applied,
            // so they have to be copied again when Windows switches between dark and light or changes its accent colour.
            Reapply = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
            Reapply.Tick += (s, e) =>
            {
                Reapply.Stop();

                if (Active != null) Apply(Active);
            };

            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category != Microsoft.Win32.UserPreferenceCategory.General && e.Category != Microsoft.Win32.UserPreferenceCategory.Color &&
                    e.Category != Microsoft.Win32.UserPreferenceCategory.VisualStyle) return;

                Ui.Post(() => { Reapply.Stop(); Reapply.Start(); });
            };
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr Window, int Attribute, ref int Value, int Size);

        private const int CaptionColorAttribute = 35, CaptionTextAttribute = 36;
        private const int DefaultColor = unchecked((int)0xFFFFFFFF);

        // Windows 11 can paint the title bar in a colour of our choosing; older versions ignore the request.
        private static void SetCaption(Window Target, Color? Wanted)
        {
            IntPtr Handle = new WindowInteropHelper(Target).Handle;

            if (Handle == IntPtr.Zero) return;

            int Back = Wanted == null ? DefaultColor : Wanted.Value.R | (Wanted.Value.G << 8) | (Wanted.Value.B << 16);
            int Text = DefaultColor;

            if (Wanted != null)
            {
                Color Readable = ThemeColors.ReadableOn(Wanted.Value);

                Text = Readable.R | (Readable.G << 8) | (Readable.B << 16);
            }

            try
            {
                DwmSetWindowAttribute(Handle, CaptionColorAttribute, ref Back, sizeof(int));
                DwmSetWindowAttribute(Handle, CaptionTextAttribute, ref Text, sizeof(int));
            }
            catch (Exception x) when (x is DllNotFoundException || x is EntryPointNotFoundException) { }
        }

        #endregion

        #region Building the resources

        private static void Build(ThemeDefinition Theme)
        {
            if (ThemeColors.TryParse(Theme.Accent, out Color Accent)) ApplyAccent(Accent);

            ComponentStyle Text = Theme.Find(ThemeComponent.Text), Hint = Theme.Find(ThemeComponent.Hint);

            // Body and secondary text first: most other parts fall back to these colours.
            if (ThemeColors.TryParse(Text?.Foreground, out Color TextColor))
            {
                Recolor("TextFillColorPrimaryBrush", TextColor);
                Recolor("TextFillColorDisabledBrush", ThemeColors.Fade(TextColor, 0.36));
            }

            if (ThemeColors.TryParse(Hint?.Foreground, out Color HintColor))
            {
                Recolor("TextFillColorTertiaryBrush", ThemeColors.Fade(HintColor, 0.72)); // before secondary: in some palettes the two share a colour
                Recolor("TextFillColorSecondaryBrush", HintColor);
            }

            // Fonts. Body text's font is the font of everything that does not choose its own.
            FontFamily BaseFont = Family(Text?.FontFamily) ?? Family(Theme.FontFamily) ?? SystemFonts.MessageFontFamily;
            double BodySize = Text?.FontSize ?? SystemFonts.MessageFontSize;

            Put("Ram.Font", BaseFont);
            Put("Ram.Text.FontSize", BodySize);
            Put("Ram.Text.FontWeight", Weight(Text?.FontWeight) ?? FontWeights.Normal);
            Put("Ram.Label.FontSize", Text?.FontSize != null ? Text.FontSize.Value + 2 : 14d);

            Scale = Math.Max(0.7, Math.Min(1.6, Theme.Scale <= 0 ? 1 : Theme.Scale));

            // Roundness.
            double Radius = Theme.CornerRadius ?? 4;

            if (Theme.CornerRadius != null)
            {
                Put("ControlCornerRadius", new CornerRadius(Radius));
                Put("OverlayCornerRadius", new CornerRadius(Math.Min(Radius * 2, 14)));
                Put("PopupCornerRadius", new CornerRadius(Math.Min(Radius * 2, 14)));
                Put("ComboBoxDropDownButtonBackgroundCornerRadius", new CornerRadius(Radius));
            }

            Put("Ram.Control.CornerRadius", new CornerRadius(Radius));

            // Window and dialogs.
            ComponentStyle Window = Theme.Find(ThemeComponent.Window), Dialog = Theme.Find(ThemeComponent.Dialog);
            Brush DialogFill = FillBrush(Dialog?.Background);

            Put("Ram.Window.Background", FillBrush(Window?.Background) ?? Brushes.Transparent);
            Put("Ram.Dialog.Background", DialogFill ?? Brushes.Transparent);

            DialogFilled = DialogFill != null;
            MainCaption = CaptionColor(Window?.Background);
            DialogCaption = CaptionColor(Dialog?.Background);

            // Sidebar.
            ComponentStyle Sidebar = Theme.Find(ThemeComponent.Sidebar), Nav = Theme.Find(ThemeComponent.Nav);
            Brush SidebarText = Solid(Sidebar?.Foreground) ?? Look("TextFillColorPrimaryBrush");

            Put("Ram.Sidebar.Background", FillBrush(Sidebar?.Background) ?? Brushes.Transparent);
            Put("Ram.Sidebar.Foreground", SidebarText);
            Put("Ram.Sidebar.Border", Solid(Sidebar?.Border) ?? Brushes.Transparent);
            Put("Ram.Sidebar.FontFamily", Family(Sidebar?.FontFamily) ?? BaseFont);
            Put("Ram.Sidebar.FontSize", Sidebar?.FontSize ?? BodySize);
            Put("Ram.Sidebar.FontWeight", Weight(Sidebar?.FontWeight) ?? FontWeights.Normal);

            Color? NavFill = ThemeColors.Parse(Nav?.Background?.Color);

            Put("Ram.Nav.Hover", NavFill != null ? ThemeColors.Brush(ThemeColors.Fade(NavFill.Value, 0.6)) : Look("SubtleFillColorSecondaryBrush"));
            Put("Ram.Nav.Selected", NavFill != null ? ThemeColors.Brush(NavFill.Value) : Look("SubtleFillColorSecondaryBrush"));
            Put("Ram.Nav.Pressed", NavFill != null ? ThemeColors.Brush(ThemeColors.Fade(NavFill.Value, 0.8)) : Look("SubtleFillColorTertiaryBrush"));
            Put("Ram.Nav.Indicator", Solid(Nav?.Accent) ?? Look("AccentFillColorDefaultBrush"));
            Put("Ram.Nav.SelectedForeground", Solid(Nav?.Foreground) ?? SidebarText);
            Put("Ram.Nav.CornerRadius", new CornerRadius(Nav?.CornerRadius ?? (Theme.CornerRadius != null ? Radius + 1 : 5)));

            // Page area: only its top-left corner and top and left edges are inside the window.
            ComponentStyle Page = Theme.Find(ThemeComponent.Page);
            double PageEdge = Page?.BorderThickness ?? 1;

            Put("Ram.Page.Background", FillBrush(Page?.Background) ?? Look("LayerFillColorDefaultBrush"));
            Put("Ram.Page.Border", Solid(Page?.Border) ?? Look("CardStrokeColorDefaultBrush"));
            Put("Ram.Page.BorderThickness", new Thickness(PageEdge, PageEdge, 0, 0));
            Put("Ram.Page.CornerRadius", new CornerRadius(Page?.CornerRadius ?? (Theme.CornerRadius != null ? Radius * 2 : 8), 0, 0, 0));

            // Cards.
            ComponentStyle Card = Theme.Find(ThemeComponent.Card);
            Brush CardFill = FillBrush(Card?.Background), CardEdge = Solid(Card?.Border);

            if (CardFill != null) Put("CardBackgroundFillColorDefaultBrush", CardFill);
            if (CardEdge != null) Put("CardStrokeColorDefaultBrush", CardEdge);

            Put("Ram.Card.Background", CardFill ?? Look("CardBackgroundFillColorDefaultBrush"));
            Put("Ram.Card.Border", CardEdge ?? Look("CardStrokeColorDefaultBrush"));
            Put("Ram.Card.BorderThickness", new Thickness(Card?.BorderThickness ?? 1));
            Put("Ram.Card.CornerRadius", new CornerRadius(Card?.CornerRadius ?? (Theme.CornerRadius != null ? Radius * 2 : 8)));

            // Buttons.
            ComponentStyle Button = Theme.Find(ThemeComponent.Button);

            if (ThemeColors.TryParse(Button?.Background?.Color, out Color ButtonFill))
                foreach (string Kind in new[] { "Button", "RepeatButton", "ToggleButton" })
                {
                    Put(Kind + "Background", ThemeColors.Brush(ButtonFill));
                    Put(Kind + "BackgroundPointerOver", ThemeColors.Brush(ThemeColors.Emphasize(ButtonFill, 0.06)));
                    Put(Kind + "BackgroundPressed", ThemeColors.Brush(ThemeColors.Emphasize(ButtonFill, -0.04)));
                }

            if (ThemeColors.TryParse(Button?.Foreground, out Color ButtonText))
                foreach (string Kind in new[] { "Button", "RepeatButton", "ToggleButton" })
                {
                    Put(Kind + "Foreground", ThemeColors.Brush(ButtonText));
                    Put(Kind + "ForegroundPointerOver", ThemeColors.Brush(ButtonText));
                    Put(Kind + "ForegroundPressed", ThemeColors.Brush(ThemeColors.Fade(ButtonText, 0.7)));
                }

            if (Solid(Button?.Border) is Brush ButtonEdge)
                foreach (string Key in new[] { "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "RepeatButtonBorderBrush", "RepeatButtonBorderBrushPointerOver",
                    "RepeatButtonBorderBrushPressed", "ToggleButtonBorderBrush", "ToggleButtonBorderBrushPointerOver", "ToggleButtonBorderBrushPressed" })
                    Put(Key, ButtonEdge);

            Put("Ram.Button.FontFamily", Family(Button?.FontFamily) ?? BaseFont);
            Put("Ram.Button.FontSize", Button?.FontSize ?? BodySize);
            Put("Ram.Button.FontWeight", Weight(Button?.FontWeight) ?? FontWeights.Normal);

            ComponentStyle AccentButton = Theme.Find(ThemeComponent.AccentButton);

            if (ThemeColors.TryParse(AccentButton?.Background?.Color, out Color AccentFill))
            {
                Put("AccentButtonBackground", ThemeColors.Brush(AccentFill));
                Put("AccentButtonBackgroundPointerOver", ThemeColors.Brush(ThemeColors.Fade(AccentFill, 0.9)));
                Put("AccentButtonBackgroundPressed", ThemeColors.Brush(ThemeColors.Fade(AccentFill, 0.8)));
            }

            if (ThemeColors.TryParse(AccentButton?.Foreground, out Color AccentText))
            {
                Put("AccentButtonForeground", ThemeColors.Brush(AccentText));
                Put("AccentButtonForegroundPointerOver", ThemeColors.Brush(AccentText));
                Put("AccentButtonForegroundPressed", ThemeColors.Brush(ThemeColors.Fade(AccentText, 0.7)));
            }

            // Text and drop-down boxes.
            ComponentStyle Input = Theme.Find(ThemeComponent.Input);

            if (ThemeColors.TryParse(Input?.Background?.Color, out Color InputFill))
            {
                Brush Rest = ThemeColors.Brush(InputFill), Over = ThemeColors.Brush(ThemeColors.Emphasize(InputFill, 0.05)), Active = ThemeColors.Brush(ThemeColors.Emphasize(InputFill, -0.03));

                Put("TextControlBackground", Rest);
                Put("TextControlBackgroundPointerOver", Over);
                Put("TextControlBackgroundFocused", Active);
                Put("ComboBoxBackground", Rest);
                Put("ComboBoxBackgroundPointerOver", Over);
                Put("ComboBoxBackgroundPressed", Active);
            }

            if (ThemeColors.TryParse(Input?.Foreground, out Color InputText))
            {
                Brush Ink = ThemeColors.Brush(InputText);

                foreach (string Key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused", "ComboBoxForeground", "ComboBoxForegroundPointerOver",
                    "ComboBoxForegroundPressed", "ComboBoxForegroundFocused", "ComboBoxForegroundFocusedPressed" })
                    Put(Key, Ink);

                Put("TextControlPlaceholderForeground", ThemeColors.Brush(ThemeColors.Fade(InputText, 0.6)));
            }

            if (Solid(Input?.Border) is Brush InputEdge)
                foreach (string Key in new[] { "TextControlElevationBorderBrush", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "ComboBoxBorderBrush", "ComboBoxBorderBrushPointerOver", "ComboBoxBorderBrushPressed" })
                    Put(Key, InputEdge);

            Put("Ram.Input.FontFamily", Family(Input?.FontFamily) ?? BaseFont);
            Put("Ram.Input.FontSize", Input?.FontSize ?? BodySize);
            Put("Ram.Input.FontWeight", Weight(Input?.FontWeight) ?? FontWeights.Normal);

            // Lists.
            ComponentStyle List = Theme.Find(ThemeComponent.List);
            Color? RowFill = ThemeColors.Parse(List?.Background?.Color);
            Brush RowText = Solid(List?.Foreground), RowMark = Solid(List?.Accent);

            if (RowFill != null)
            {
                Put("ListViewItemBackgroundPointerOver", ThemeColors.Brush(ThemeColors.Fade(RowFill.Value, 0.6)));
                Put("ListBoxItemUnselectedBackgroundPointerOverThemeBrush", ThemeColors.Brush(ThemeColors.Fade(RowFill.Value, 0.6)));
                Put("ListBoxItemSelectedBackgroundThemeBrush", ThemeColors.Brush(RowFill.Value));
                Put("ListBoxItemSelectedBackgroundPointerOverThemeBrush", ThemeColors.Brush(ThemeColors.Emphasize(RowFill.Value, 0.05)));
            }

            if (RowText != null)
                foreach (string Key in new[] { "ListViewItemForeground", "ListBoxItemForeground", "GridViewColumnHeaderForeground" })
                    Put(Key, RowText);

            if (RowMark != null) Put("ListViewItemPillFillBrush", RowMark);

            Put("Ram.List.Hover", RowFill != null ? ThemeColors.Brush(ThemeColors.Fade(RowFill.Value, 0.6)) : Look("SubtleFillColorSecondaryBrush"));
            Put("Ram.List.Selected", RowFill != null ? ThemeColors.Brush(RowFill.Value) : Look("SubtleFillColorSecondaryBrush"));
            Put("Ram.List.SelectedHover", RowFill != null ? ThemeColors.Brush(ThemeColors.Emphasize(RowFill.Value, 0.05)) : Look("SubtleFillColorTertiaryBrush"));
            Put("Ram.List.Foreground", RowText ?? Look("TextFillColorPrimaryBrush"));
            Put("Ram.List.Indicator", RowMark ?? Look("AccentFillColorDefaultBrush"));
            Put("Ram.List.FontFamily", Family(List?.FontFamily) ?? BaseFont);
            Put("Ram.List.FontSize", List?.FontSize ?? BodySize);
            Put("Ram.List.FontWeight", Weight(List?.FontWeight) ?? FontWeights.Normal);

            // Headings and text.
            ComponentStyle Title = Theme.Find(ThemeComponent.Title_), Section = Theme.Find(ThemeComponent.Section);

            Put("Ram.Title.Foreground", Solid(Title?.Foreground) ?? Look("TextFillColorPrimaryBrush"));
            Put("Ram.Title.FontFamily", Family(Title?.FontFamily) ?? BaseFont);
            Put("Ram.Title.FontSize", Title?.FontSize ?? 28d);
            Put("Ram.Title.FontWeight", Weight(Title?.FontWeight) ?? FontWeights.SemiBold);

            Put("Ram.Section.Foreground", Solid(Section?.Foreground) ?? Look("TextFillColorPrimaryBrush"));
            Put("Ram.Section.FontFamily", Family(Section?.FontFamily) ?? BaseFont);
            Put("Ram.Section.FontSize", Section?.FontSize ?? 14d);
            Put("Ram.Section.FontWeight", Weight(Section?.FontWeight) ?? FontWeights.SemiBold);

            Put("Ram.Text.Foreground", Look("TextFillColorPrimaryBrush"));

            Put("Ram.Hint.Foreground", Look("TextFillColorSecondaryBrush"));
            Put("Ram.Hint.FontFamily", Family(Hint?.FontFamily) ?? BaseFont);
            Put("Ram.Hint.FontSize", Hint?.FontSize ?? 12d);
            Put("Ram.Hint.FontWeight", Weight(Hint?.FontWeight) ?? FontWeights.Normal);

            // Menus, drop-downs and tooltips.
            ComponentStyle Menu = Theme.Find(ThemeComponent.Menu);

            if (Solid(Menu?.Background?.Color) is Brush MenuFill)
                foreach (string Key in new[] { "ContextMenuBackground", "FlyoutBackground", "ComboBoxDropDownBackground", "ToolTipBackgroundBrush", "ToolTipBackground", "MenuPopupBrush" })
                    Put(Key, MenuFill);

            if (Solid(Menu?.Foreground) is Brush MenuText)
                foreach (string Key in new[] { "ContextMenuForeground", "ComboBoxDropDownForeground", "ComboBoxItemForeground", "ComboBoxItemForegroundSelected", "ToolTipForegroundBrush", "ToolTipForeground" })
                    Put(Key, MenuText);

            if (Solid(Menu?.Border) is Brush MenuEdge)
                foreach (string Key in new[] { "ContextMenuBorderBrush", "FlyoutBorderBrush", "ComboBoxDropDownBorderBrush", "ToolTipBorderBrush" })
                    Put(Key, MenuEdge);

            // Tabs, scroll bars, dividers.
            ComponentStyle Tabs = Theme.Find(ThemeComponent.Tabs);

            if (Solid(Tabs?.Background?.Color) is Brush TabFill) Put("TabViewItemHeaderBackgroundSelected", TabFill);
            if (Solid(Tabs?.Foreground) is Brush TabText) Put("TabViewItemForegroundSelected", TabText);
            if (Solid(Tabs?.Border) is Brush TabEdge) Put("TabViewSelectedItemBorderBrush", TabEdge);

            if (Solid(Theme.Find(ThemeComponent.ScrollBar)?.Foreground) is Brush Thumb) Put("ScrollBarThumbFill", Thumb);

            Brush Line = Solid(Theme.Find(ThemeComponent.Divider)?.Foreground);

            if (Line != null) Put("DividerStrokeColorDefaultBrush", Line);

            Put("Ram.Divider", Line ?? Look("DividerStrokeColorDefaultBrush"));

            // Widgets look like cards unless told otherwise.
            ComponentStyle Widget = Theme.Find(ThemeComponent.Widget);

            Put("Ram.Widget.Background", FillBrush(Widget?.Background) ?? Next["Ram.Card.Background"]);
            Put("Ram.Widget.Foreground", Solid(Widget?.Foreground) ?? Look("TextFillColorPrimaryBrush"));
            Put("Ram.Widget.Secondary", ThemeColors.TryParse(Widget?.Foreground, out Color WidgetText) ? ThemeColors.Brush(ThemeColors.Fade(WidgetText, 0.7)) : Look("TextFillColorSecondaryBrush"));
            Put("Ram.Widget.Border", Solid(Widget?.Border) ?? Next["Ram.Card.Border"]);
            Put("Ram.Widget.BorderThickness", Widget?.BorderThickness != null ? new Thickness(Widget.BorderThickness.Value) : Next["Ram.Card.BorderThickness"]);
            Put("Ram.Widget.CornerRadius", Widget?.CornerRadius != null ? new CornerRadius(Widget.CornerRadius.Value) : Next["Ram.Card.CornerRadius"]);
            Put("Ram.Widget.Accent", Solid(Widget?.Accent) ?? Look("AccentTextFillColorPrimaryBrush"));
            Put("Ram.Widget.Track", Look("ControlStrongFillColorDisabledBrush") ?? Look("SubtleFillColorTertiaryBrush"));
            Put("Ram.Widget.FontFamily", Family(Widget?.FontFamily) ?? BaseFont);
            Put("Ram.Widget.FontSize", Widget?.FontSize ?? 13d);
            Put("Ram.Widget.FontWeight", Weight(Widget?.FontWeight) ?? FontWeights.Normal);
        }

        private static void Put(string Key, object Value)
        {
            if (Value != null) Next[Key] = Value;
        }

        /// <summary>The brush currently standing behind a Fluent key: this theme's replacement if it made one, otherwise Fluent's own.</summary>
        private static Brush Look(string Key) => (Next.Contains(Key) ? Next[Key] : Fluent?[Key]) as Brush;

        private static Brush Solid(string Hex) => ThemeColors.TryParse(Hex, out Color Parsed) ? ThemeColors.Brush(Parsed) : null;

        private static FontFamily Family(string Name)
        {
            if (string.IsNullOrWhiteSpace(Name)) return null;

            try { return new FontFamily(Name.Trim() + ", Segoe UI"); } // falls back per character if the font is missing or lacks a glyph
            catch (ArgumentException) { return null; }
        }

        private static FontWeight? Weight(string Name)
        {
            if (string.IsNullOrWhiteSpace(Name)) return null;

            try { return (FontWeight)new FontWeightConverter().ConvertFromInvariantString(Name.Trim()); }
            catch (Exception x) when (x is FormatException || x is NotSupportedException) { return null; }
        }

        #endregion

        #region Recolouring Fluent's own brushes

        /// <summary>The names of every brush in the Fluent theme. Found once per theme dictionary; styles and templates are never touched, so they stay unloaded.</summary>
        private static string[] FluentBrushKeys()
        {
            if (Fluent == null) return Array.Empty<string>();
            if (BrushKeys != null && ReferenceEquals(KeysOwner, Fluent)) return BrushKeys;

            string[] NotBrushes = { "Style", "Template", "Glyph", "Thickness", "Padding", "Margin", "Size", "Height", "Width", "Radius", "Duration", "Converter", "Opacity", "ContextMenu", "FontFamily" };
            List<string> Found = new List<string>();

            foreach (object Key in Fluent.Keys)
                if (Key is string Name && !NotBrushes.Any(Word => Name.IndexOf(Word, StringComparison.Ordinal) >= 0) && Fluent[Name] is Brush)
                    Found.Add(Name);

            KeysOwner = Fluent;

            return BrushKeys = Found.ToArray();
        }

        /// <summary>
        /// Replaces the Windows accent colour. Fluent's brushes copy the accent colour (in seven shades) when the theme loads,
        /// so every brush that holds one of those shades is given the matching shade of the new colour.
        /// </summary>
        private static void ApplyAccent(Color Accent)
        {
            Color[] Shades = { SystemColors.AccentColorDark3, SystemColors.AccentColorDark2, SystemColors.AccentColorDark1, SystemColors.AccentColor,
                SystemColors.AccentColorLight1, SystemColors.AccentColorLight2, SystemColors.AccentColorLight3 };
            double[] Steps = { -0.30, -0.20, -0.10, 0, 0.08, 0.16, 0.26 };
            int Main = IsDark ? 5 : 2; // the shade Fluent fills buttons and ticks with: that one becomes exactly the chosen colour

            Color[] Custom = Steps.Select(Step => ThemeColors.Shift(Accent, Step - Steps[Main])).ToArray();

            Color? Swap(Color Old)
            {
                for (int i = 0; i < Shades.Length; i++)
                {
                    int Shade = (Main + i) % Shades.Length; // the main shade wins if Windows gives two shades the same colour

                    if (Shades[Shade].R == Old.R && Shades[Shade].G == Old.G && Shades[Shade].B == Old.B) return Color.FromArgb(Old.A, Custom[Shade].R, Custom[Shade].G, Custom[Shade].B);
                }

                return null;
            }

            foreach (string Key in FluentBrushKeys())
            {
                object Value = Fluent[Key];

                if (Value is SolidColorBrush Plain)
                {
                    if (Swap(Plain.Color) is Color Replaced)
                    {
                        SolidColorBrush Made = new SolidColorBrush(Replaced) { Opacity = Plain.Opacity };

                        Made.Freeze();

                        Next[Key] = Made;
                    }
                }
                else if (Value is GradientBrush Blend && Blend.GradientStops.Any(Stop => Swap(Stop.Color) != null))
                {
                    GradientBrush Made = Blend.Clone();

                    foreach (GradientStop Stop in Made.GradientStops)
                        if (Swap(Stop.Color) is Color Replaced)
                            Stop.Color = Replaced;

                    Made.Freeze();

                    Next[Key] = Made;
                }
            }

            // Text and ticks drawn on top of the accent colour must stay readable on the new one.
            Color OnAccent = ThemeColors.ReadableOn(Accent);

            foreach (string Key in new[] { "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush", "TextOnAccentFillColorSelectedTextBrush", "AccentButtonForeground",
                "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed", "CheckBoxCheckGlyphForeground", "CheckBoxCheckGlyphForegroundPressed", "ToggleButtonForegroundChecked",
                "ToggleButtonForegroundCheckedPressed", "RadioButtonCheckGlyphFill", "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed" })
                if (Fluent?[Key] is SolidColorBrush Old)
                {
                    SolidColorBrush Made = new SolidColorBrush(Color.FromArgb(Old.Color.A, OnAccent.R, OnAccent.G, OnAccent.B)) { Opacity = Old.Opacity };

                    Made.Freeze();

                    Next[Key] = Made;
                }
        }

        /// <summary>
        /// Gives a new colour to one of Fluent's text colours and to every text brush that shares it.
        /// Fluent has a separate brush for the text of each kind of control, all copies of a few base colours.
        /// </summary>
        private static void Recolor(string BaseKey, Color To)
        {
            if (!(Fluent?[BaseKey] is SolidColorBrush Base)) return;

            Color From = Base.Color;
            SolidColorBrush Made = ThemeColors.Brush(To);

            foreach (string Key in FluentBrushKeys())
            {
                bool IsText = Key.IndexOf("Foreground", StringComparison.Ordinal) >= 0 || Key.StartsWith("TextFillColor", StringComparison.Ordinal);

                if (!IsText || Key.StartsWith("Accent", StringComparison.Ordinal) || Key.StartsWith("TextOnAccent", StringComparison.Ordinal) || Next.Contains(Key)) continue;

                if (Fluent[Key] is SolidColorBrush Brush && Brush.Color == From && Brush.Opacity >= 0.999) Next[Key] = Made;
            }

            Next[BaseKey] = Made;
        }

        #endregion

        #region Fills and pictures

        private static readonly Dictionary<string, ImageSource> Pictures = new Dictionary<string, ImageSource>();
        private static readonly Dictionary<string, GifPlayer> Playing = new Dictionary<string, GifPlayer>(); // those of Pictures that are GIFs
        private static readonly HashSet<string> PicturesUsed = new HashSet<string>();

        private const int PreviewWidth = 240; // theme list tiles are about 112 wide; twice that stays sharp on high-DPI screens

        /// <summary>
        /// The brush a fill would paint with, for showing a theme without applying it. Null for "theme default".
        /// Pictures are loaded small and not kept, so a list of picture themes does not hold a screen-sized bitmap for each.
        /// </summary>
        public static Brush PreviewFill(ThemeFill Fill) => FillBrush(Fill, PreviewWidth);

        private static Brush FillBrush(ThemeFill Fill, int Preview = 0)
        {
            if (Fill == null || Fill.IsDefault) return null;

            Color? First = ThemeColors.Parse(Fill.Color), Second = ThemeColors.Parse(Fill.Color2);

            switch (Fill.Kind)
            {
                case ThemeFill.Solid:
                    return First != null ? ThemeColors.Brush(First.Value) : null;

                case ThemeFill.Gradient:
                    if (First == null && Second == null) return null;

                    double Radians = Fill.Angle * Math.PI / 180, X = Math.Cos(Radians) / 2, Y = Math.Sin(Radians) / 2;
                    LinearGradientBrush Blend = new LinearGradientBrush(First ?? Second.Value, Second ?? First.Value, new Point(0.5 - X, 0.5 - Y), new Point(0.5 + X, 0.5 + Y));

                    Blend.Freeze();

                    return Blend;

                case ThemeFill.Picture:
                    string File = ThemeStore.ResolveImage(Fill.Image);

                    if (File != null)
                        try
                        {
                            ImageSource Source = Compose(File, First, Math.Max(0, Math.Min(1, Fill.ImageOpacity)), Math.Max(0, Fill.Blur), Preview);
                            ImageBrush Painted = new ImageBrush { AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center };

                            // The app's resources freeze every brush put in them that can be frozen, and a frozen GIF would stand still. One with a binding cannot be.
                            if (Source is WriteableBitmap) BindingOperations.SetBinding(Painted, ImageBrush.ImageSourceProperty, new Binding { Source = Source });
                            else Painted.ImageSource = Source;

                            switch (Fill.Stretch)
                            {
                                case "Fit": Painted.Stretch = Stretch.Uniform; break;
                                case "Stretch": Painted.Stretch = Stretch.Fill; break;
                                case "Centre": Painted.Stretch = Stretch.None; break;
                                case "Tile":
                                    Painted.Stretch = Stretch.None;
                                    Painted.TileMode = TileMode.Tile;
                                    Painted.ViewportUnits = BrushMappingMode.Absolute;
                                    Painted.Viewport = new Rect(0, 0, Source.Width, Source.Height);
                                    break;
                                default: Painted.Stretch = Stretch.UniformToFill; break;
                            }

                            if (Painted.CanFreeze) Painted.Freeze();

                            return Painted;
                        }
                        catch (Exception x) { Program.Logger.Error($"Could not use the theme picture '{File}': {x.Message}"); }

                    return First != null ? ThemeColors.Brush(First.Value) : null;
            }

            return null;
        }

        private static Color? CaptionColor(ThemeFill Fill)
        {
            if (Fill == null || Fill.IsDefault) return null;

            Color? First = ThemeColors.Parse(Fill.Color) ?? (Fill.Kind == ThemeFill.Gradient ? ThemeColors.Parse(Fill.Color2) : null);

            return First != null && First.Value.A == 255 ? First : null;
        }

        /// <summary>
        /// Loads a picture and bakes the colour behind it, its fade and its blur into one bitmap, so any surface can use it as a plain brush.
        /// Large pictures are loaded at screen size rather than full size to keep memory down. Results are kept until a theme stops using them;
        /// a preview (<paramref name="Preview"/> = the width to load at) is loaded small and never kept.
        /// An animated GIF comes back as a bitmap that keeps changing (see <see cref="GifPlayer"/>), except in a preview, which shows its first frame.
        /// </summary>
        private static ImageSource Compose(string File, Color? Under, double Opacity, double Blur, int Preview = 0)
        {
            string Key = $"{File}|{System.IO.File.GetLastWriteTimeUtc(File).Ticks}|{Under}|{Opacity:F3}|{Blur:F1}";

            if (Preview == 0)
            {
                PicturesUsed.Add(Key);

                if (Pictures.TryGetValue(Key, out ImageSource Cached)) return Cached;

                if (GifPlayer.Open(File, Under, Opacity, Blur) is GifPlayer Moving)
                {
                    Playing[Key] = Moving;

                    return Pictures[Key] = Moving.Picture;
                }
            }

            int MaxWidth = Preview > 0 ? Preview : Blur >= 10 ? 960 : 1920; // a blurred picture has no detail worth the memory
            BitmapImage Loaded = Decode(File, MaxWidth, Preview == 0);

            ImageSource Result = Loaded;

            if (Under != null || Opacity < 0.999 || Blur > 0)
            {
                int Width = Loaded.PixelWidth, Height = Loaded.PixelHeight;
                double Radius = Blur * Width / 1280d; // the same setting looks the same whatever the picture's size
                Rect Whole = new Rect(0, 0, Width, Height);

                DrawingVisual Picture = new DrawingVisual { Opacity = Opacity };

                using (DrawingContext Draw = Picture.RenderOpen())
                    Draw.DrawImage(Loaded, Rect.Inflate(Whole, Radius, Radius)); // drawn oversize so the blur's soft edge falls outside the frame

                if (Radius > 0) Picture.Effect = new BlurEffect { Radius = Radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };

                DrawingVisual Stack = new DrawingVisual { Clip = new RectangleGeometry(Whole) };

                using (DrawingContext Draw = Stack.RenderOpen())
                    Draw.DrawRectangle(Under != null ? ThemeColors.Brush(Under.Value) : Brushes.Transparent, null, Whole);

                Stack.Children.Add(Picture);

                RenderTargetBitmap Baked = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);

                Baked.Render(Stack);
                Baked.Freeze();

                Result = Baked;
            }

            if (Preview == 0) Pictures[Key] = Result;

            return Result;
        }

        private const long MostPixels = 1920L * 2160; // a very tall picture is not loaded at its full height (one up to 1440x2560 still is, to fill a wide window sharply)
        private static (string Key, WeakReference<BitmapImage> Picture) LastDecoded;

        /// <summary>
        /// Loads a picture at most <paramref name="MaxWidth"/> wide (never wider than it is) and about one screen in area. The last one loaded can be remembered
        /// weakly, so dragging the fade or blur slider bakes again without reading and decoding the file each time.
        /// </summary>
        internal static BitmapImage Decode(string File, int MaxWidth, bool Remember = false)
        {
            string Key = $"{File}|{System.IO.File.GetLastWriteTimeUtc(File).Ticks}|{MaxWidth}";

            if (LastDecoded.Key == Key && LastDecoded.Picture.TryGetTarget(out BitmapImage Known)) return Known;

            int FullWidth, FullHeight;

            using (FileStream Peek = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                BitmapFrame First = BitmapDecoder.Create(Peek, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];

                FullWidth = First.PixelWidth;
                FullHeight = First.PixelHeight;
            }

            double Scale = Math.Min(1, (double)MaxWidth / Math.Max(1, FullWidth));

            if ((double)FullWidth * FullHeight * Scale * Scale > MostPixels) Scale = Math.Sqrt(MostPixels / ((double)FullWidth * FullHeight));

            BitmapImage Loaded = new BitmapImage();

            Loaded.BeginInit();
            Loaded.CacheOption = BitmapCacheOption.OnLoad; // read it all now so the file is not kept open
            Loaded.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            Loaded.UriSource = new Uri(File, UriKind.Absolute);
            if (Scale < 1) Loaded.DecodePixelWidth = Math.Max(1, (int)Math.Round(FullWidth * Scale)); // the height follows, keeping the shape
            Loaded.EndInit();
            Loaded.Freeze();

            if (Remember) LastDecoded = (Key, new WeakReference<BitmapImage>(Loaded));

            return Loaded;
        }

        private static void ForgetUnusedPictures()
        {
            foreach (string Key in Pictures.Keys.Where(Key => !PicturesUsed.Contains(Key)).ToList())
            {
                Pictures.Remove(Key);

                if (Playing.Remove(Key, out GifPlayer Moving)) Moving.Dispose();
            }

            PicturesUsed.Clear();
        }

        #endregion
    }
}
