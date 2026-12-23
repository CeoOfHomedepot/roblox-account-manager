using RBX_Alt_Manager.Classes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI.Theming
{
    /// <summary>
    /// The themes on offer: the built-in ones and the user's own, which are JSON files in the Themes folder next to the app.
    /// Pictures used by themes are copied into Themes\Images so a theme keeps working when the original file moves.
    /// </summary>
    public static class ThemeStore
    {
        public const string DefaultName = "Default";

        private const string PackageFormat = "RAMTheme";

        public static string Folder => Path.Combine(Program.DataFolder, "Themes");
        public static string ImagesFolder => Path.Combine(Folder, "Images");

        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings { Formatting = Formatting.Indented, NullValueHandling = NullValueHandling.Ignore };

        private static List<ThemeDefinition> BuiltInThemes, CustomThemes;
        private static DispatcherTimer ApplyTimer, SaveTimer;

        /// <summary>Raised when a theme is added, removed, renamed or selected.</summary>
        public static event Action ListChanged;

        /// <summary>
        /// Raised when the user moves to a different theme. Not raised when editing a built-in theme quietly swaps it for an editable copy:
        /// the copy looks the same, and rebuilding the editor at that moment would interrupt the change being made.
        /// </summary>
        public static event Action Switched;

        /// <summary>The theme in use.</summary>
        public static ThemeDefinition Current => ThemeEngine.Active ?? Find(DefaultName);

        public static IReadOnlyList<ThemeDefinition> BuiltIn => BuiltInThemes ??= Presets();

        public static IReadOnlyList<ThemeDefinition> Custom => CustomThemes ??= LoadCustom();

        public static IEnumerable<ThemeDefinition> All => BuiltIn.Concat(Custom);

        public static ThemeDefinition Find(string Name) => All.FirstOrDefault(Theme => string.Equals(Theme.Name, Name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Applies the theme named in the settings. Called once at start-up.</summary>
        public static void ApplySaved()
        {
            string Saved = AccountManager.General != null && AccountManager.General.Exists("CustomTheme") ? AccountManager.General.Get("CustomTheme") : DefaultName;

            ThemeEngine.Apply(Find(Saved) ?? Find(DefaultName));
        }

        /// <summary>Switches to a theme and remembers the choice.</summary>
        public static void Select(ThemeDefinition Theme)
        {
            if (Theme == null) return;

            Use(Theme);

            Switched?.Invoke();
        }

        private static void Use(ThemeDefinition Theme)
        {
            Flush();

            AccountManager.General.Set("CustomTheme", Theme.Name);
            AccountManager.SaveSettings();

            ThemeEngine.Apply(Theme);

            ListChanged?.Invoke();
        }

        /// <summary>
        /// The current theme, ready to be changed. Built-in themes are never changed themselves:
        /// the first edit makes a copy named after the original, switches to it, and returns that.
        /// </summary>
        public static ThemeDefinition Editable()
        {
            ThemeDefinition Theme = Current;

            if (!Theme.BuiltIn) return Theme;

            ThemeDefinition Copy = Theme.Clone();

            Copy.Name = UniqueName(Theme.Name == DefaultName ? "My theme" : Theme.Name + " (custom)");

            Add(Copy);
            Use(Copy);

            return Copy;
        }

        /// <summary>Call after changing the current theme: shows the change straight away and saves it a moment later.</summary>
        public static void Touch()
        {
            if (ApplyTimer == null)
            {
                // Dragging a slider or the colour picker raises a stream of changes; applying a theme restyles every window, so do it at most ~25 times a second.
                ApplyTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
                ApplyTimer.Tick += (s, e) =>
                {
                    ApplyTimer.Stop();

                    if (ThemeEngine.Active != null) ThemeEngine.Apply(ThemeEngine.Active);
                };

                SaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
                SaveTimer.Tick += (s, e) => Flush();
            }

            if (!ApplyTimer.IsEnabled) ApplyTimer.Start();

            SaveTimer.Stop();
            SaveTimer.Start();
        }

        /// <summary>Writes the current theme to disk now if it has unsaved changes. Called when the app closes.</summary>
        public static void Flush()
        {
            if (SaveTimer == null || !SaveTimer.IsEnabled) return;

            SaveTimer.Stop();

            if (ThemeEngine.Active != null && !ThemeEngine.Active.BuiltIn) Save(ThemeEngine.Active);
        }

        #region Managing themes

        public static string UniqueName(string Wanted)
        {
            Wanted = string.IsNullOrWhiteSpace(Wanted) ? "My theme" : Wanted.Trim();

            if (Find(Wanted) == null) return Wanted;

            for (int Number = 2; ; Number++)
                if (Find($"{Wanted} {Number}") == null)
                    return $"{Wanted} {Number}";
        }

        private static string FileFor(string Name)
        {
            string Safe = string.Concat(Name.Select(Letter => Array.IndexOf(Path.GetInvalidFileNameChars(), Letter) >= 0 ? '_' : Letter)).Trim().TrimEnd('.');

            return Path.Combine(Folder, (Safe.Length == 0 ? "Theme" : Safe) + ".json");
        }

        private static string Named(ThemeDefinition Theme) => $"the theme \"{Theme.Name}\"";

        public static void Save(ThemeDefinition Theme)
        {
            if (Theme == null || Theme.BuiltIn) return;

            try
            {
                Directory.CreateDirectory(Folder);

                File.WriteAllText(FileFor(Theme.Name), JsonConvert.SerializeObject(Theme, Json));
                SaveProblems.Saved(Named(Theme));
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not save the theme '{Theme.Name}': {x.Message}");
                SaveProblems.Failed(Named(Theme), x.Message, () => Ui.Invoke(() => Save(Theme)));
            }
        }

        private static void Add(ThemeDefinition Theme)
        {
            _ = Custom;

            CustomThemes.Add(Theme);

            Save(Theme);
        }

        /// <summary>Makes a new theme that starts as a copy of another and switches to it.</summary>
        public static ThemeDefinition Duplicate(ThemeDefinition Source, string Name)
        {
            ThemeDefinition Copy = Source.Clone();

            Copy.Name = UniqueName(Name);

            Add(Copy);
            Select(Copy);

            return Copy;
        }

        public static bool Rename(ThemeDefinition Theme, string Name)
        {
            Name = Name?.Trim();

            if (Theme == null || Theme.BuiltIn || string.IsNullOrEmpty(Name) || (Find(Name) is ThemeDefinition Taken && !ReferenceEquals(Taken, Theme))) return false;

            Flush();

            try { File.Delete(FileFor(Theme.Name)); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }

            SaveProblems.Saved(Named(Theme)); // under its old name it is gone
            Theme.Name = Name;

            Save(Theme);

            if (ReferenceEquals(Theme, ThemeEngine.Active))
            {
                AccountManager.General.Set("CustomTheme", Name);
                AccountManager.SaveSettings();
            }

            ListChanged?.Invoke();

            return true;
        }

        /// <summary>Deletes one of the user's themes. If it was in use, the default theme takes over.</summary>
        public static void Delete(ThemeDefinition Theme)
        {
            if (Theme == null || Theme.BuiltIn) return;

            if (SaveTimer != null) SaveTimer.Stop();

            try { File.Delete(FileFor(Theme.Name)); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not delete the theme file: {x.Message}"); }

            CustomThemes?.Remove(Theme);
            SaveProblems.Saved(Named(Theme)); // or trying again would bring it back

            if (ReferenceEquals(Theme, ThemeEngine.Active)) Select(Find(DefaultName));
            else ListChanged?.Invoke();
        }

        private static List<ThemeDefinition> LoadCustom()
        {
            List<ThemeDefinition> Found = new List<ThemeDefinition>();

            if (!Directory.Exists(Folder)) return Found;

            foreach (string Path_ in Directory.GetFiles(Folder, "*.json").OrderBy(Name => Name, StringComparer.OrdinalIgnoreCase))
                try
                {
                    ThemeDefinition Theme = JsonConvert.DeserializeObject<ThemeDefinition>(File.ReadAllText(Path_));

                    if (Theme == null) continue;
                    if (string.IsNullOrWhiteSpace(Theme.Name)) Theme.Name = Path.GetFileNameWithoutExtension(Path_);

                    Theme.Components = Theme.Components == null ? new Dictionary<string, ComponentStyle>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, ComponentStyle>(Theme.Components, StringComparer.OrdinalIgnoreCase);

                    // A file named like a built-in theme, or a second file with the same theme name, would be unreachable: keep it under another name.
                    if (BuiltIn.Any(Preset => string.Equals(Preset.Name, Theme.Name, StringComparison.OrdinalIgnoreCase)) || Found.Any(Other => string.Equals(Other.Name, Theme.Name, StringComparison.OrdinalIgnoreCase)))
                        Theme.Name = Path.GetFileNameWithoutExtension(Path_) + " (file)";

                    Found.Add(Theme);
                }
                catch (Exception x) when (x is JsonException || x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not read the theme file '{Path_}': {x.Message}"); }

            return Found;
        }

        #endregion

        #region Pictures

        /// <summary>The full path of a theme picture, or null if it is not set or no longer exists.</summary>
        public static string ResolveImage(string Image)
        {
            if (string.IsNullOrWhiteSpace(Image)) return null;
            if (Image[0] == '\\' || Image[0] == '/') return null; // a network path from someone else's file would sign Windows in to their server

            try
            {
                string Full = Path.IsPathRooted(Image) ? Image : Path.Combine(ImagesFolder, Image);

                return File.Exists(Full) ? Full : null;
            }
            catch (ArgumentException) { return null; }
        }

        /// <summary>Copies a picture into the Themes\Images folder and returns the name to store in the theme. The same picture is only ever stored once.</summary>
        public static string ImportImage(string Source)
        {
            byte[] Bytes = File.ReadAllBytes(Source);

            return StoreImage(Path.GetFileName(Source), Bytes);
        }

        private static string StoreImage(string OriginalName, byte[] Bytes)
        {
            string Hash;

            using (SHA256 Hasher = SHA256.Create()) Hash = BitConverter.ToString(Hasher.ComputeHash(Bytes), 0, 4).Replace("-", string.Empty).ToLowerInvariant();

            string Stem = string.Concat(Path.GetFileNameWithoutExtension(OriginalName).Select(Letter => char.IsLetterOrDigit(Letter) || Letter == '-' || Letter == '_' ? Letter : '_'));

            if (Stem.Length > 40) Stem = Stem.Substring(0, 40);

            string Name = $"{Stem}-{Hash}{Path.GetExtension(OriginalName).ToLowerInvariant()}";
            string Target = Path.Combine(ImagesFolder, Name);

            Directory.CreateDirectory(ImagesFolder);

            if (!File.Exists(Target)) File.WriteAllBytes(Target, Bytes);

            return Name;
        }

        private static IEnumerable<ThemeFill> Fills(ThemeDefinition Theme) =>
            Theme.Components.Values.Where(Style => Style?.Background != null && !string.IsNullOrEmpty(Style.Background.Image)).Select(Style => Style.Background);

        #endregion

        #region Sharing

        /// <summary>Writes a theme and the pictures it uses into a single file that can be given to someone else.</summary>
        public static void Export(ThemeDefinition Theme, string Target)
        {
            JObject Images = new JObject();

            foreach (ThemeFill Fill in Fills(Theme))
                if (Fill.Kind == ThemeFill.Picture && ResolveImage(Fill.Image) is string Source && Images[Path.GetFileName(Source)] == null)
                    Images[Path.GetFileName(Source)] = Convert.ToBase64String(File.ReadAllBytes(Source));

            ThemeDefinition Portable = Theme.Clone();

            foreach (ThemeFill Fill in Fills(Portable))
                Fill.Image = Path.GetFileName(Fill.Image); // a full path means nothing on another PC

            JObject Package = new JObject
            {
                ["Format"] = PackageFormat,
                ["Version"] = 1,
                ["Theme"] = JObject.FromObject(Portable, JsonSerializer.Create(Json)),
                ["Images"] = Images
            };

            File.WriteAllText(Target, Package.ToString(Formatting.Indented));
        }

        /// <summary>Adds a theme from a file made by <see cref="Export"/> (or a bare theme file) and switches to it.</summary>
        public static ThemeDefinition Import(string Source)
        {
            JObject Root = JObject.Parse(File.ReadAllText(Source));
            bool Packaged = (string)Root["Format"] == PackageFormat && Root["Theme"] is JObject;

            ThemeDefinition Theme = (Packaged ? Root["Theme"] : Root).ToObject<ThemeDefinition>() ?? throw new InvalidDataException("The file does not contain a theme.");

            Theme.Components = Theme.Components == null ? new Dictionary<string, ComponentStyle>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, ComponentStyle>(Theme.Components, StringComparer.OrdinalIgnoreCase);

            if (Packaged && Root["Images"] is JObject Images)
            {
                string[] Allowed = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

                foreach (ThemeFill Fill in Fills(Theme))
                {
                    string Name = Path.GetFileName(Fill.Image); // never trust a path from someone else's file

                    if (Images[Name] is JValue Encoded && Array.IndexOf(Allowed, Path.GetExtension(Name).ToLowerInvariant()) >= 0)
                        Fill.Image = StoreImage(Name, Convert.FromBase64String((string)Encoded));
                    else
                        Fill.Image = Name;
                }
            }

            Theme.Name = UniqueName(string.IsNullOrWhiteSpace(Theme.Name) ? Path.GetFileNameWithoutExtension(Source) : Theme.Name);
            Theme.BuiltIn = false;

            Add(Theme);
            Select(Theme);

            return Theme;
        }

        #endregion

        #region Built-in themes

        private static ThemeDefinition Preset(string Name, string Base, string Accent, Action<ThemeDefinition> Fill = null)
        {
            ThemeDefinition Theme = new ThemeDefinition { Name = Name, Base = Base, Accent = Accent, BuiltIn = true };

            Fill?.Invoke(Theme);

            return Theme;
        }

        private static List<ThemeDefinition> Presets() => new List<ThemeDefinition>
        {
            // The plain Windows look. Its dark/light choice is the long-standing "Theme" setting.
            Preset(DefaultName, AppTheme.SavedMode, null),

            Preset("Midnight", "Dark", "#8B9CFF", Theme =>
            {
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#0D1023", "#1D1546", 135);
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#33080A18");
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#338B9CFF");
                Theme.For(ThemeComponent.Card).Border = "#2E8B9CFF";
            }),

            Preset("Crimson", "Dark", "#FF5C6C", Theme =>
            {
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#16080B", "#33101A", 135);
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#40090305");
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#33FF5C6C");
                Theme.For(ThemeComponent.Card).Border = "#2EFF5C6C";
            }),

            Preset("Ocean", "Dark", "#2DD4BF", Theme =>
            {
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#04141C", "#0B3A49", 120);
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#3303080C");
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#332DD4BF");
            }),

            Preset("Sunset", "Dark", "#FFB057", Theme =>
            {
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#2B1055", "#8A3A4A", 120);
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#59120818");
                Theme.For(ThemeComponent.Card).Background = ThemeFill.Of("#1FFFFFFF");
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#33FFB057");
            }),

            Preset("Neon", "Dark", "#FF2BD6", Theme =>
            {
                Theme.CornerRadius = 2;
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#0D0221");
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#FF120428");
                Theme.For(ThemeComponent.Page).Border = "#80FF2BD6";
                Theme.For(ThemeComponent.Card).Background = ThemeFill.Of("#14FF2BD6");
                Theme.For(ThemeComponent.Card).Border = "#73FF2BD6";
                Theme.For(ThemeComponent.Title_).Foreground = "#00F0FF";
                Theme.For(ThemeComponent.Section).Foreground = "#FF7AE5";
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#33FF2BD6");
                Theme.For(ThemeComponent.Nav).Accent = "#00F0FF";
            }),

            Preset("Terminal", "Dark", "#3DDC84", Theme =>
            {
                Theme.FontFamily = "Cascadia Mono";
                Theme.CornerRadius = 0;
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#060A07");
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#FF0A100C");
                Theme.For(ThemeComponent.Page).Border = "#553DDC84";
                Theme.For(ThemeComponent.Card).Background = ThemeFill.Of("#0D3DDC84");
                Theme.For(ThemeComponent.Card).Border = "#473DDC84";
                Theme.For(ThemeComponent.Text).Foreground = "#C4F7CF";
                Theme.For(ThemeComponent.Hint).Foreground = "#7DB98C";
                Theme.For(ThemeComponent.Title_).Foreground = "#3DDC84";
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#263DDC84");
            }),

            Preset("Sakura", "Light", "#D6457F", Theme =>
            {
                Theme.CornerRadius = 8;
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#FFF5F8", "#FFDDE9", 135);
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#99FFFFFF");
                Theme.For(ThemeComponent.Page).Border = "#33D6457F";
                Theme.For(ThemeComponent.Card).Background = ThemeFill.Of("#D9FFFFFF");
                Theme.For(ThemeComponent.Card).Border = "#33D6457F";
                Theme.For(ThemeComponent.Title_).Foreground = "#A62B5E";
                Theme.For(ThemeComponent.Nav).Background = ThemeFill.Of("#26D6457F");
            }),

            Preset("Paper", "Light", "#3A6EA5", Theme =>
            {
                Theme.For(ThemeComponent.Window).Background = ThemeFill.Of("#F1EBDF");
                Theme.For(ThemeComponent.Page).Background = ThemeFill.Of("#FFFAF6EE");
                Theme.For(ThemeComponent.Page).Border = "#26000000";
                Theme.For(ThemeComponent.Card).Background = ThemeFill.Of("#FFFFFDF8");
                Theme.For(ThemeComponent.Card).Border = "#1F000000";
                Theme.For(ThemeComponent.Title_).FontFamily = "Georgia";
                Theme.For(ThemeComponent.Section).FontFamily = "Georgia";
                Theme.For(ThemeComponent.Text).Foreground = "#2B2620";
            })
        };

        #endregion
    }
}
