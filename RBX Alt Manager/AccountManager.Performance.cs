using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    // Performance Mode's hooks into the main window, kept apart from the designer file.
    public partial class AccountManager
    {
        private PerformanceForm PerformanceWindow;
        private Button PerformanceButton;

        /// <summary>Adds the Performance Mode button and menu. Runs right after InitializeComponent so the usual scaling and theming cover them.</summary>
        private void InitializePerformanceMode()
        {
            PerformanceManager.Start();

            // The right-hand column is full, so the window grows by one row of buttons and the new button sits under it,
            // level with the bottom-left buttons (they are anchored to the bottom, so they move down with the window).
            // Sizes are taken from the existing controls because the designer's numbers have already been auto-scaled here.
            int RowPitch = EditTheme.Top - SetDescription.Top;

            ClientSize = new Size(ClientSize.Width, ClientSize.Height + RowPitch);
            MinimumSize = new Size(MinimumSize.Width, MinimumSize.Height + RowPitch);

            PerformanceButton = new Button
            {
                Name = "PerformanceButton",
                Text = "Performance Mode",
                Location = new Point(EditTheme.Left, Add.Top),
                Size = new Size(LaunchNexus.Right - EditTheme.Left, Add.Height),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right, // stays level with Add Account / Remove at any window scale
                TabIndex = 15,
                UseVisualStyleBackColor = true
            };
            PerformanceButton.Click += (s, e) => ShowPerformanceWindow();

            Controls.Add(PerformanceButton);

            ToolStripMenuItem Menu = new ToolStripMenuItem("Performance Mode") { Name = "performanceModeToolStripMenuItem" };

            Menu.DropDownItems.Add("Enable", null, (s, e) => SetPerformanceModeForSelection(true));
            Menu.DropDownItems.Add("Disable", null, (s, e) => SetPerformanceModeForSelection(false));
            Menu.DropDownItems.Add(new ToolStripSeparator());
            Menu.DropDownItems.Add("Advanced Settings...", null, (s, e) => PerformanceForm.EditAccounts(this, SelectedAccountsForPerformance()));
            Menu.DropDownItems.Add("Open Performance Mode", null, (s, e) => ShowPerformanceWindow());

            AccountsStrip.Items.Add(Menu);
        }

        private List<Account> SelectedAccountsForPerformance() => AccountsView.SelectedObjects.OfType<Account>().ToList();

        private void SetPerformanceModeForSelection(bool Enabled) => PerformanceForm.SetEnabled(SelectedAccountsForPerformance(), Enabled);

        private void ShowPerformanceWindow()
        {
            PerformanceWindow ??= new PerformanceForm();
            PerformanceWindow.ShowForm();
        }
    }
}
