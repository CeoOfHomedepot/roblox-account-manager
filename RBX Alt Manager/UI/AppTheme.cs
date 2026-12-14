using RBX_Alt_Manager.UI.Theming;
using System;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Turns on WPF's built-in Windows 11 theme, loads the app's own styles on top of it, and applies the user's chosen theme.
    /// The themes themselves live in <see cref="ThemeStore"/>; <see cref="ThemeEngine"/> puts one on screen.
    /// </summary>
    public static class AppTheme
    {
        public static readonly string[] Modes = { "Dark", "Light", "System" };

        /// <summary>Dark, Light or System for the theme in use.</summary>
        public static string Current => Normalize(ThemeStore.Current?.Base);

        /// <summary>The mode the default theme uses: the "Theme" setting that predates custom themes.</summary>
        public static string SavedMode => AccountManager.General != null && AccountManager.General.Exists("Theme") ? Normalize(AccountManager.General.Get("Theme")) : "Dark";

        private static string Normalize(string Mode) => Array.Find(Modes, Known => string.Equals(Known, Mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Dark";

        private static ThemeMode ToThemeMode(string Mode) => Mode == "Light" ? ThemeMode.Light : Mode == "System" ? ThemeMode.System : ThemeMode.Dark;

        public static void Apply(Application App)
        {
            string Saved = AccountManager.General != null && AccountManager.General.Exists("CustomTheme") ? AccountManager.General.Get("CustomTheme") : ThemeStore.DefaultName;

            App.ThemeMode = ToThemeMode(Normalize((ThemeStore.Find(Saved) ?? ThemeStore.Find(ThemeStore.DefaultName)).Base)); // must come first: the app's styles build on the theme's

            App.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Roblox Account Manager;component/UI/Theme.xaml", UriKind.Relative) });

            ThemeStore.ApplySaved();
        }

        /// <summary>Switches the current theme between dark, light and following Windows, and remembers the choice.</summary>
        public static void Set(string Mode)
        {
            Mode = Normalize(Mode);

            ThemeDefinition Theme = ThemeStore.Current;

            if (Theme.BuiltIn && Theme.Name == ThemeStore.DefaultName)
            {
                // The default theme is the plain Windows look, so its mode is a setting rather than a reason to make a custom theme.
                Theme.Base = Mode;

                AccountManager.General.Set("Theme", Mode);
                AccountManager.SaveSettings();

                ThemeEngine.Apply(Theme);

                return;
            }

            ThemeStore.Editable().Base = Mode;
            ThemeStore.Touch();
        }
    }
}
