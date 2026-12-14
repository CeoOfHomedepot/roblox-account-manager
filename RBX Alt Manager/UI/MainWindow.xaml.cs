using RBX_Alt_Manager.UI.Theming;
using RBX_Alt_Manager.UI.Widgets;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    public enum AppPage { Dashboard, Accounts, Servers, Performance, Control, Settings }

    /// <summary>
    /// The app's one window: a sidebar and the page it selects.
    /// A page is only built the first time it is opened, so start-up pays for the Accounts page alone.
    /// </summary>
    public partial class MainWindow : Window
    {
        public static MainWindow Instance { get; private set; }

        private readonly Dictionary<AppPage, UserControl> Pages = new Dictionary<AppPage, UserControl>();
        private readonly Dictionary<AppPage, RadioButton> NavItems;

        public MainWindow()
        {
            Instance = this;

            InitializeComponent();

            ThemeEngine.Attach(this); // every window is themed as it loads; doing the main one here as well means it never shows unthemed

            Icon = Ui.AppIcon;
            Logo.Source = Ui.AppIcon;

            new WidgetZone(SidebarWidgets, true); // keeps the sidebar's widgets in step with the user's layout from here on

            NavItems = new Dictionary<AppPage, RadioButton>
            {
                { AppPage.Dashboard, NavDashboard },
                { AppPage.Accounts, NavAccounts },
                { AppPage.Servers, NavServers },
                { AppPage.Performance, NavPerformance },
                { AppPage.Control, NavControl },
                { AppPage.Settings, NavSettings }
            };

            RestoreSize();

            Navigate(StartPage());

            ContentRendered += OnFirstRender;
        }

        private void OnFirstRender(object sender, EventArgs e)
        {
            ContentRendered -= OnFirstRender;

            AccountManager.Instance.OnWindowShown();
        }

        // "-page Servers" on the command line opens straight to that page (handy for shortcuts).
        // Otherwise the app opens on the account list, or on the Dashboard if that is chosen in Settings.
        private static AppPage StartPage()
        {
            string[] Arguments = Environment.GetCommandLineArgs();
            int Flag = Array.FindIndex(Arguments, Argument => string.Equals(Argument, "-page", StringComparison.OrdinalIgnoreCase));

            if (Flag >= 0 && Flag + 1 < Arguments.Length && Enum.TryParse(Arguments[Flag + 1], true, out AppPage Wanted)) return Wanted;

            return AccountManager.General.Get<bool>("StartOnDashboard") ? AppPage.Dashboard : AppPage.Accounts;
        }

        /// <summary>Opens a page, as if its sidebar entry had been clicked.</summary>
        public void Navigate(AppPage Page) => NavItems[Page].IsChecked = true;

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            foreach (KeyValuePair<AppPage, RadioButton> Item in NavItems)
                if (ReferenceEquals(Item.Value, sender))
                {
                    Show(Item.Key);
                    return;
                }
        }

        private void Show(AppPage Page)
        {
            if (!Pages.TryGetValue(Page, out UserControl Content))
                Pages[Page] = Content = Create(Page);

            PageHost.Content = Content;
        }

        private static UserControl Create(AppPage Page)
        {
            switch (Page)
            {
                case AppPage.Dashboard: return new DashboardPage();
                case AppPage.Servers: return new ServersPage();
                case AppPage.Performance: return new PerformancePage();
                case AppPage.Control: return new ControlPage();
                case AppPage.Settings: return new SettingsPage();
                default: return new AccountsPage();
            }
        }

        private void RestoreSize()
        {
            IniSection General = AccountManager.General;

            if (!General.Exists("WindowWidth") || !General.Exists("WindowHeight")) return;

            if (double.TryParse(General.Get("WindowWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out double SavedWidth) &&
                double.TryParse(General.Get("WindowHeight"), NumberStyles.Float, CultureInfo.InvariantCulture, out double SavedHeight))
            {
                Width = Math.Max(MinWidth, Math.Min(SavedWidth, SystemParameters.WorkArea.Width));
                Height = Math.Max(MinHeight, Math.Min(SavedHeight, SystemParameters.WorkArea.Height));
            }

            if (General.Get<bool>("WindowMaximized")) WindowState = WindowState.Maximized;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);

            if (e.Cancel) return;

            IniSection General = AccountManager.General;

            General.Set("WindowMaximized", WindowState == WindowState.Maximized ? "true" : "false");
            General.Set("WindowWidth", RestoreBounds.Width.ToString("F0", CultureInfo.InvariantCulture));
            General.Set("WindowHeight", RestoreBounds.Height.ToString("F0", CultureInfo.InvariantCulture));

            ThemeStore.Flush();
            WidgetStore.Flush();

            AccountManager.Instance.Shutdown();
            AccountManager.SaveSettings();
        }
    }
}
