using RBX_Alt_Manager.Classes;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The welcome while there is no account yet: the three steps, and a button for the first. The Accounts page shows it in its own place.</summary>
    public partial class WelcomeView : UserControl
    {
        /// <summary>Whether it is what the user has in front of them.</summary>
        internal static bool OnScreen { get; private set; }

        /// <summary>Add account was pressed.</summary>
        internal event Action Adding;

        /// <summary>The other ways to add accounts are asked for: their menu opens under this button.</summary>
        internal event Action<Button> AskingMore;

        public WelcomeView()
        {
            InitializeComponent();

            Logo.Source = LargeIcon();
            AddBadge.Show(true, false);

            IsVisibleChanged += (s, e) => OnScreen = IsVisible;
        }

        /// <summary>The largest size in the icon file: the one windows use is blurred at this size.</summary>
        private static ImageSource LargeIcon()
        {
            try
            {
                BitmapDecoder Sizes = BitmapDecoder.Create(new Uri("pack://application:,,,/Roblox Account Manager;component/Resources/app_icon.ico", UriKind.Absolute), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

                return Sizes.Frames.MaxBy(Each => Each.PixelWidth);
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not load the icon for the welcome: {x.Message}");

                return Ui.AppIcon;
            }
        }

        internal void Refresh()
        {
            bool Found = Welcome.Original != null;

            TransferOffer.Visibility = Found ? Visibility.Visible : Visibility.Collapsed;
            AddButton.SetResourceReference(StyleProperty, Found ? "ThemedButton" : "AccentButton"); // one main button: whoever has a list already wants that
        }

        private void Add_Click(object sender, RoutedEventArgs e) => Adding?.Invoke();

        private void More_Click(object sender, RoutedEventArgs e) => AskingMore?.Invoke(MoreButton);

        private void Skip_Click(object sender, RoutedEventArgs e) => Welcome.Close();

        private async void Transfer_Click(object sender, RoutedEventArgs e)
        {
            TransferButton.IsEnabled = false;

            try { await LegacyImport.Run(Chosen: Welcome.Original); } // it says so itself when something goes wrong
            finally { TransferButton.IsEnabled = true; }
        }
    }
}
