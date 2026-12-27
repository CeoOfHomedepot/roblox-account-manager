using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The number of a step in the welcome: filled when it is the next one to do, a tick once it is done.</summary>
    public partial class StepBadge : UserControl
    {
        public StepBadge()
        {
            InitializeComponent();

            Show(false, false);
        }

        public string Number { get => Digit.Text; set => Digit.Text = value; }

        internal void Show(bool Current, bool Done)
        {
            Back.SetResourceReference(Shape.FillProperty, Current ? "AccentFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush");
            Digit.SetResourceReference(TextBlock.ForegroundProperty, Current ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
            Tick.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorSuccessBrush");

            Digit.Visibility = Done ? Visibility.Collapsed : Visibility.Visible;
            Tick.Visibility = Done ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
