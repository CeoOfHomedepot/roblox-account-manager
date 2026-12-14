using RBX_Alt_Manager.UI.Widgets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// A board of widgets: small live panels such as a clock, account totals and running Roblox clients.
    /// The Customize button turns on the controls for adding, moving, resizing and removing them; widgets can also be sent to the sidebar.
    /// </summary>
    public partial class DashboardPage : UserControl
    {
        private readonly WidgetZone Zone;
        private readonly ContextMenu AddMenu = new ContextMenu();

        public DashboardPage()
        {
            InitializeComponent();

            Zone = new WidgetZone(Board, false);
            Zone.Rebuilt += ShowEmptyState;

            foreach (WidgetKind Kind in WidgetCatalog.Kinds)
            {
                MenuItem Item = new MenuItem { Header = Kind.Title, ToolTip = Kind.About };

                Item.Click += (s, e) => WidgetStore.Add(Kind.Type);
                AddMenu.Items.Add(Item);
            }

            MenuItem ToSidebar = new MenuItem { Header = "Add to the sidebar" };

            foreach (WidgetKind Kind in WidgetCatalog.Kinds)
            {
                MenuItem Item = new MenuItem { Header = Kind.Title, ToolTip = Kind.About };

                Item.Click += (s, e) => WidgetStore.Add(Kind.Type, true);
                ToSidebar.Items.Add(Item);
            }

            AddMenu.Items.Add(new Separator());
            AddMenu.Items.Add(ToSidebar);

            WidgetZone.EditingChanged += ShowEditing; // this page lives as long as the app

            Unloaded += (s, e) => WidgetZone.SetEditing(false); // leaving the page ends customizing

            ShowEmptyState();
        }

        private void ShowEmptyState() => EmptyState.Visibility = Zone.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ShowEditing()
        {
            bool On = WidgetZone.Editing;

            CustomizeButton.IsChecked = On;
            CustomizeLabel.Text = On ? "Done" : "Customize";
            AddButton.Visibility = ResetButton.Visibility = EditHint.Visibility = On ? Visibility.Visible : Visibility.Collapsed;
        }

        // Checked and Unchecked rather than Click, so the button also works when a screen reader or script toggles it.
        private void Customize_Changed(object sender, RoutedEventArgs e) => WidgetZone.SetEditing(CustomizeButton.IsChecked == true);

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            AddMenu.PlacementTarget = AddButton;
            AddMenu.Placement = PlacementMode.Bottom;
            AddMenu.IsOpen = true;
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Put back the widgets a new install starts with?\n\nYour current widgets, including any notes in them, will be removed.", "Dashboard", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                WidgetStore.Reset();
        }
    }
}
