using System;
using System.Windows;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Turns on WPF's built-in Windows 11 theme and loads the app's own styles on top of it.</summary>
    public static class AppTheme
    {
        public static readonly string[] Modes = { "Dark", "Light", "System" };

        public static string Current => AccountManager.General != null && AccountManager.General.Exists("Theme") ? Normalize(AccountManager.General.Get("Theme")) : "Dark";

        private static string Normalize(string Mode) => Array.Find(Modes, Known => string.Equals(Known, Mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Dark";

        private static ThemeMode ToThemeMode(string Mode) => Mode == "Light" ? ThemeMode.Light : Mode == "System" ? ThemeMode.System : ThemeMode.Dark;

        public static void Apply(Application App)
        {
            App.ThemeMode = ToThemeMode(Current); // must come first: the app's styles build on the theme's

            App.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Roblox Account Manager;component/UI/Theme.xaml", UriKind.Relative) });
        }

        /// <summary>Switches between dark, light and following Windows, and remembers the choice.</summary>
        public static void Set(string Mode)
        {
            Mode = Normalize(Mode);

            AccountManager.General.Set("Theme", Mode);
            AccountManager.SaveSettings();

            if (Application.Current != null) Application.Current.ThemeMode = ToThemeMode(Mode);
        }
    }
}
