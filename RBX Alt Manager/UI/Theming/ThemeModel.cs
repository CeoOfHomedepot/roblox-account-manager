using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>How a surface is painted: left to the theme, one colour, a two-colour gradient, or a picture (optionally over a colour).</summary>
    public sealed class ThemeFill
    {
        public const string Default = "Default", Solid = "Color", Gradient = "Gradient", Picture = "Image";

        public static readonly string[] Kinds = { Default, Solid, Gradient, Picture };
        public static readonly string[] Stretches = { "Fill window", "Fit", "Stretch", "Tile", "Centre" };

        public string Kind = Default;

        /// <summary>The colour, the gradient's first colour, or the colour behind a picture. "#AARRGGBB" or "#RRGGBB".</summary>
        public string Color;

        /// <summary>The gradient's second colour.</summary>
        public string Color2;

        /// <summary>Gradient direction in degrees: 0 runs left to right, 90 top to bottom.</summary>
        public double Angle = 90;

        /// <summary>File name inside the Themes\Images folder, or a full path.</summary>
        public string Image;

        /// <summary>0 (invisible) to 1 (solid). A faded picture lets the colour behind it show through, which keeps text readable.</summary>
        public double ImageOpacity = 1;

        public double Blur;

        public string Stretch = "Fill window";

        [JsonIgnore] public bool IsDefault => string.IsNullOrEmpty(Kind) || Kind == Default;

        public ThemeFill Clone() => (ThemeFill)MemberwiseClone();

        public static ThemeFill Of(string Color) => new ThemeFill { Kind = Solid, Color = Color };
        public static ThemeFill Of(string From, string To, double Angle = 90) => new ThemeFill { Kind = Gradient, Color = From, Color2 = To, Angle = Angle };
    }

    /// <summary>Everything that can be changed about one part of the interface. Anything left null keeps the theme's own look.</summary>
    public sealed class ComponentStyle
    {
        public ThemeFill Background;
        public string Foreground;
        public string Border;
        public string Accent;
        public double? BorderThickness;
        public double? CornerRadius;
        public string FontFamily;
        public double? FontSize;
        public string FontWeight;

        [JsonIgnore]
        public bool IsEmpty => (Background == null || Background.IsDefault) && Foreground == null && Border == null && Accent == null && BorderThickness == null &&
            CornerRadius == null && FontFamily == null && FontSize == null && FontWeight == null;

        public ComponentStyle Clone()
        {
            ComponentStyle Copy = (ComponentStyle)MemberwiseClone();

            Copy.Background = Background?.Clone();

            return Copy;
        }
    }

    /// <summary>A complete look for the app. Saved as one JSON file per theme in the Themes folder.</summary>
    public sealed class ThemeDefinition
    {
        public string Name = "Custom";

        /// <summary>Dark, Light or System: the built-in Windows look this theme is layered on.</summary>
        public string Base = "Dark";

        /// <summary>Highlight colour for buttons, ticks and selections. Null follows the Windows accent colour.</summary>
        public string Accent;

        /// <summary>Font for the whole interface. Null keeps the Windows default.</summary>
        public string FontFamily;

        /// <summary>Zoom for the whole interface: 1 is normal size.</summary>
        public double Scale = 1;

        /// <summary>Roundness of buttons, boxes and cards in pixels. Null keeps the default.</summary>
        public double? CornerRadius;

        public Dictionary<string, ComponentStyle> Components = new Dictionary<string, ComponentStyle>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Built-in themes cannot be edited in place: changing one makes a copy.</summary>
        [JsonIgnore] public bool BuiltIn;

        /// <summary>The style for a component, or null when the theme leaves it alone.</summary>
        public ComponentStyle Find(string Key) => Components != null && Components.TryGetValue(Key, out ComponentStyle Found) ? Found : null;

        /// <summary>The style for a component, created empty if the theme does not have one yet.</summary>
        public ComponentStyle For(string Key)
        {
            Components ??= new Dictionary<string, ComponentStyle>(StringComparer.OrdinalIgnoreCase);

            if (!Components.TryGetValue(Key, out ComponentStyle Found)) Components[Key] = Found = new ComponentStyle();

            return Found;
        }

        public ThemeDefinition Clone()
        {
            ThemeDefinition Copy = (ThemeDefinition)MemberwiseClone();

            Copy.Components = new Dictionary<string, ComponentStyle>(StringComparer.OrdinalIgnoreCase);

            if (Components != null)
                foreach (KeyValuePair<string, ComponentStyle> Pair in Components)
                    if (Pair.Value != null)
                        Copy.Components[Pair.Key] = Pair.Value.Clone();

            Copy.BuiltIn = false;

            return Copy;
        }
    }

    /// <summary>Which settings make sense for a component, so the editor only offers those.</summary>
    [Flags]
    public enum ThemeParts
    {
        None = 0,
        Background = 1,
        /// <summary>The background may also be a gradient or a picture, not just a colour.</summary>
        RichBackground = 2 | Background,
        Foreground = 4,
        Border = 8,
        BorderThickness = 16,
        CornerRadius = 32,
        Font = 64,
        Accent = 128
    }

    /// <summary>One customizable part of the interface, as listed in the theme editor.</summary>
    public sealed class ThemeComponent
    {
        public string Key, Title, About;
        public ThemeParts Parts;
        public string BackgroundLabel = "Background", ForegroundLabel = "Text colour", BorderLabel = "Border colour", AccentLabel = "Highlight colour";

        public bool Has(ThemeParts Part) => (Parts & Part) == Part;

        public const string Window = "Window", Sidebar = "Sidebar", Nav = "Nav", Page = "Page", Card = "Card", Button = "Button", AccentButton = "AccentButton", Input = "Input",
            List = "List", Title_ = "Title", Section = "Section", Text = "Text", Hint = "Hint", Menu = "Menu", Tabs = "Tabs", ScrollBar = "ScrollBar", Divider = "Divider",
            Widget = "Widget", Dialog = "Dialog";

        public static readonly ThemeComponent[] All =
        {
            new ThemeComponent { Key = Window, Title = "Window", About = "The backdrop behind everything. A picture here shows through the sidebar and, if the page area is see-through, the pages.",
                Parts = ThemeParts.RichBackground },
            new ThemeComponent { Key = Sidebar, Title = "Sidebar", About = "The navigation strip on the left.",
                Parts = ThemeParts.RichBackground | ThemeParts.Foreground | ThemeParts.Border | ThemeParts.Font, BorderLabel = "Edge line colour" },
            new ThemeComponent { Key = Nav, Title = "Sidebar buttons", About = "The page buttons in the sidebar.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Accent | ThemeParts.CornerRadius, BackgroundLabel = "Selected and hover fill", ForegroundLabel = "Selected text colour", AccentLabel = "Marker colour" },
            new ThemeComponent { Key = Page, Title = "Page area", About = "The panel that holds the open page.",
                Parts = ThemeParts.RichBackground | ThemeParts.Border | ThemeParts.BorderThickness | ThemeParts.CornerRadius },
            new ThemeComponent { Key = Card, Title = "Cards", About = "The rounded panels that group lists and settings.",
                Parts = ThemeParts.RichBackground | ThemeParts.Border | ThemeParts.BorderThickness | ThemeParts.CornerRadius },
            new ThemeComponent { Key = Button, Title = "Buttons", About = "Ordinary buttons.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Border | ThemeParts.Font },
            new ThemeComponent { Key = AccentButton, Title = "Highlighted buttons", About = "The main action on a page, such as Add account and Join server. These follow the accent colour unless changed here.",
                Parts = ThemeParts.Background | ThemeParts.Foreground },
            new ThemeComponent { Key = Input, Title = "Text and drop-down boxes", About = "Boxes you type in and drop-down lists.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Border | ThemeParts.Font },
            new ThemeComponent { Key = List, Title = "Lists", About = "The account list and the other lists and tables.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Accent | ThemeParts.Font, BackgroundLabel = "Selected and hover row", AccentLabel = "Selection marker" },
            new ThemeComponent { Key = Title_, Title = "Page titles", About = "The large heading at the top of each page.",
                Parts = ThemeParts.Foreground | ThemeParts.Font },
            new ThemeComponent { Key = Section, Title = "Section headings", About = "The bold headings above cards and inside them.",
                Parts = ThemeParts.Foreground | ThemeParts.Font },
            new ThemeComponent { Key = Text, Title = "Body text", About = "Ordinary text and labels everywhere, including inside buttons and lists that have no colour of their own.",
                Parts = ThemeParts.Foreground | ThemeParts.Font },
            new ThemeComponent { Key = Hint, Title = "Secondary text", About = "Descriptions, captions and other quieter text.",
                Parts = ThemeParts.Foreground | ThemeParts.Font },
            new ThemeComponent { Key = Menu, Title = "Menus and pop-ups", About = "Right-click menus, drop-down lists and tooltips.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Border },
            new ThemeComponent { Key = Tabs, Title = "Tabs", About = "The tab strips in Settings, Servers and Account Control.",
                Parts = ThemeParts.Background | ThemeParts.Foreground | ThemeParts.Border, BackgroundLabel = "Selected tab", ForegroundLabel = "Selected tab text" },
            new ThemeComponent { Key = ScrollBar, Title = "Scroll bars", About = "The draggable bar in scrolling lists.",
                Parts = ThemeParts.Foreground, ForegroundLabel = "Bar colour" },
            new ThemeComponent { Key = Divider, Title = "Divider lines", About = "The thin lines between rows and sections.",
                Parts = ThemeParts.Foreground, ForegroundLabel = "Line colour" },
            new ThemeComponent { Key = Widget, Title = "Widgets", About = "The tiles on the Dashboard and in the sidebar.",
                Parts = ThemeParts.RichBackground | ThemeParts.Foreground | ThemeParts.Border | ThemeParts.BorderThickness | ThemeParts.CornerRadius | ThemeParts.Font | ThemeParts.Accent,
                AccentLabel = "Figures and bars" },
            new ThemeComponent { Key = Dialog, Title = "Dialogs", About = "Message boxes and the other windows the app opens.",
                Parts = ThemeParts.RichBackground }
        };
    }
}
