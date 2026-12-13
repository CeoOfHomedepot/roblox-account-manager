using BrightIdeasSoftware;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    /// <summary>
    /// The Performance Mode window: every account, shown as "PID (username)", with a tick box to turn its limits on or off.
    /// </summary>
    public class PerformanceForm : Form
    {
        private sealed class Row
        {
            public Account Account;
            public List<PerformanceInstanceInfo> Instances = new List<PerformanceInstanceInfo>();

            public bool Running => Instances.Count > 0;
        }

        private readonly Dictionary<long, Row> Rows = new Dictionary<long, Row>();
        private List<Row> ShownRows = new List<Row>();

        private ObjectListView InstanceList;
        private Label Hint;
        private Button EnableButton, DisableButton, AdvancedButton, DefaultButton;
        private CheckBox RunningOnlyCB, CrashHandlersCB;
        private bool RefreshQueued;

        public PerformanceForm()
        {
            AccountManager.SetDarkBar(Handle);

            SuspendLayout();

            Text = "Performance Mode";
            ClientSize = new Size(700, 372); // the size the control positions below were laid out against
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterScreen;

            BuildControls();

            // Positions in this file were laid out with the default font at 100% display scaling (7x15);
            // declaring that lets Windows Forms scale everything for other fonts and DPI settings.
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(700, 372);
            MinimumSize = new Size(560, 260);

            ResumeLayout(false);
            PerformLayout();

            this.Rescale();
            ApplyTheme();

            PerformanceManager.Updated += OnManagerUpdated;
        }

        private void BuildControls()
        {
            Hint = new Label
            {
                Text = "Tick an account to turn Performance Mode on for it. The limits apply to its Roblox window whenever it is running.",
                Location = new Point(10, 9),
                Size = new Size(680, 15),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            InstanceList = new ObjectListView
            {
                Location = new Point(10, 30),
                Size = new Size(680, 272),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = true,
                ShowGroups = false,
                CheckBoxes = true,
                UseCompatibleStateImageBehavior = false,
                ShowSortIndicators = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                EmptyListMsg = "No accounts to show"
            };

            InstanceList.BooleanCheckStateGetter = Model => PerformanceManager.Store.IsEnabled(((Row)Model).Account.UserID);
            InstanceList.BooleanCheckStatePutter = (Model, Value) =>
            {
                PerformanceManager.Store.SetEnabled(((Row)Model).Account.UserID, Value);
                PerformanceManager.SettingsChanged();

                return Value;
            };

            InstanceList.AllColumns.AddRange(new[]
            {
                new OLVColumn { Text = "PID (Username)", Width = 190, AspectGetter = Model => InstanceLabel((Row)Model) },
                new OLVColumn { Text = "Settings", Width = 62, AspectGetter = Model => PerformanceManager.Store.HasCustom(((Row)Model).Account.UserID) ? "Custom" : "Default" },
                new OLVColumn { Text = "Status", Width = 210, AspectGetter = Model => StatusText((Row)Model) },
                new OLVColumn { Text = "CPU", Width = 52, TextAlign = HorizontalAlignment.Right, AspectGetter = Model => ((Row)Model).Running ? $"{((Row)Model).Instances.Sum(Instance => Instance.CpuPercent):0.0}%" : "" },
                new OLVColumn { Text = "RAM", Width = 66, TextAlign = HorizontalAlignment.Right, AspectGetter = Model => ((Row)Model).Running ? $"{((Row)Model).Instances.Sum(Instance => Instance.RamMB)} MB" : "" },
                new OLVColumn { Text = "Committed", Width = 86, TextAlign = HorizontalAlignment.Right, AspectGetter = Model => ((Row)Model).Running ? $"{((Row)Model).Instances.Sum(Instance => Instance.CommittedMB)} MB" : "" }
            });
            InstanceList.RebuildColumns();
            InstanceList.DoubleClick += (s, e) => EditSelected();

            EnableButton = MakeButton("Enable Selected", 10, 310, 112);
            DisableButton = MakeButton("Disable Selected", 126, 310, 112);
            AdvancedButton = MakeButton("Advanced Settings...", 242, 310, 138);
            DefaultButton = MakeButton("Default Settings...", 384, 310, 128);

            RunningOnlyCB = new CheckBox { Text = "Only show running accounts", Location = new Point(10, 344), Size = new Size(185, 19), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            CrashHandlersCB = new CheckBox { Text = "Close leftover Roblox crash handler processes", Location = new Point(205, 344), Size = new Size(290, 19), Anchor = AnchorStyles.Bottom | AnchorStyles.Left, Checked = PerformanceManager.Store.CloseLeftoverCrashHandlers };

            EnableButton.Click += (s, e) => SetSelectedEnabled(true);
            DisableButton.Click += (s, e) => SetSelectedEnabled(false);
            AdvancedButton.Click += (s, e) => EditSelected();
            DefaultButton.Click += (s, e) => EditDefault(this);

            RunningOnlyCB.CheckedChanged += (s, e) => RefreshRows();
            CrashHandlersCB.CheckedChanged += (s, e) =>
            {
                PerformanceManager.Store.CloseLeftoverCrashHandlers = CrashHandlersCB.Checked;
                PerformanceManager.SettingsChanged();
            };

            Controls.AddRange(new Control[] { Hint, InstanceList, EnableButton, DisableButton, AdvancedButton, DefaultButton, RunningOnlyCB, CrashHandlersCB });
        }

        private Button MakeButton(string Title, int X, int Y, int Width) =>
            new Button { Text = Title, Location = new Point(X, Y), Size = new Size(Width, 25), Anchor = AnchorStyles.Bottom | AnchorStyles.Left, UseVisualStyleBackColor = true };

        /// <summary>"12345 (Username)" for a running account, "— (Username)" otherwise.</summary>
        public static string InstanceLabel(Account Owner, IEnumerable<int> Pids)
        {
            string Name = Owner.Username;

            if (AccountManager.General != null && AccountManager.General.Get<bool>("HideUsernames"))
                Name = !string.IsNullOrEmpty(Owner.Alias) ? Owner.Alias : (Name.Length > 2 ? Name.Substring(0, 2) : "") + "****";

            string PidText = string.Join(", ", Pids ?? Enumerable.Empty<int>());

            return $"{(PidText.Length > 0 ? PidText : "—")} ({Name})";
        }

        private static string InstanceLabel(Row Model) => InstanceLabel(Model.Account, Model.Instances.Select(Instance => Instance.Pid));

        private static string StatusText(Row Model)
        {
            if (!Model.Running) return PerformanceManager.Store.IsEnabled(Model.Account.UserID) ? "On (not running)" : "Not running";

            return string.Join(" | ", Model.Instances.Select(Instance => Instance.Status).Distinct());
        }

        public void ShowForm()
        {
            PerformanceManager.UiOpen = true;
            PerformanceManager.SettingsChanged(); // wakes the watcher so PIDs show up straight away

            RefreshRows();

            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;

            Show();
            Activate();
        }

        private void OnManagerUpdated()
        {
            if (!Visible || IsDisposed || RefreshQueued) return;

            RefreshQueued = true;

            try { BeginInvoke(new Action(() => { RefreshQueued = false; if (Visible) RefreshRows(); })); }
            catch (InvalidOperationException) { RefreshQueued = false; } // window handle is gone
        }

        private void RefreshRows()
        {
            List<Account> Accounts = AccountManager.AccountsList?.ToList() ?? new List<Account>();
            ILookup<long, PerformanceInstanceInfo> Running = PerformanceManager.Snapshot().ToLookup(Instance => Instance.UserID);
            HashSet<long> Present = new HashSet<long>();
            List<Row> Wanted = new List<Row>();

            foreach (Account Owner in Accounts)
            {
                if (!Present.Add(Owner.UserID)) continue;

                if (!Rows.TryGetValue(Owner.UserID, out Row Model))
                    Rows[Owner.UserID] = Model = new Row();

                Model.Account = Owner;
                Model.Instances = Running[Owner.UserID].OrderBy(Instance => Instance.Pid).ToList();

                if (!RunningOnlyCB.Checked || Model.Running)
                    Wanted.Add(Model);
            }

            foreach (long Removed in Rows.Keys.Where(UserID => !Present.Contains(UserID)).ToList())
                Rows.Remove(Removed);

            // Running accounts first, then the ones with Performance Mode on, each keeping the main list's order.
            Wanted = Wanted
                .Select((Model, Index) => (Model, Index))
                .OrderBy(Entry => Entry.Model.Running ? 0 : PerformanceManager.Store.IsEnabled(Entry.Model.Account.UserID) ? 1 : 2)
                .ThenBy(Entry => Entry.Index)
                .Select(Entry => Entry.Model)
                .ToList();

            if (Wanted.SequenceEqual(ShownRows))
                InstanceList.RefreshObjects(ShownRows);
            else
            {
                ShownRows = Wanted;
                InstanceList.SetObjects(ShownRows, true);
            }
        }

        private List<Account> SelectedAccounts() => InstanceList.SelectedObjects.Cast<Row>().Select(Model => Model.Account).ToList();

        private void SetSelectedEnabled(bool Enabled)
        {
            List<Account> Selected = SelectedAccounts();

            if (Selected.Count == 0) { MessageBox.Show(this, "Select one or more accounts in the list first.", "Performance Mode", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            SetEnabled(Selected, Enabled);
            RefreshRows();
        }

        private void EditSelected()
        {
            List<Account> Selected = SelectedAccounts();

            if (Selected.Count == 0) { MessageBox.Show(this, "Select one or more accounts in the list first.", "Performance Mode", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            EditAccounts(this, Selected);
            RefreshRows();
        }

        public static void SetEnabled(IEnumerable<Account> Accounts, bool Enabled)
        {
            foreach (Account Owner in Accounts)
                PerformanceManager.Store.SetEnabled(Owner.UserID, Enabled);

            PerformanceManager.SettingsChanged();
        }

        /// <summary>Opens Advanced Settings for the given accounts. Saving gives them their own settings.</summary>
        public static void EditAccounts(IWin32Window Owner, List<Account> Accounts)
        {
            if (Accounts == null || Accounts.Count == 0) return;

            ILookup<long, int> Pids = PerformanceManager.Snapshot().ToLookup(Instance => Instance.UserID, Instance => Instance.Pid);
            List<string> Names = Accounts.Select(Selected => InstanceLabel(Selected, Pids[Selected.UserID])).ToList();
            string Title = "Advanced Settings: " + string.Join(", ", Names.Take(3)) + (Names.Count > 3 ? $" and {Names.Count - 3} more" : "");

            PerformanceStore Store = PerformanceManager.Store;
            bool AnyCustom = Accounts.Any(Selected => Store.HasCustom(Selected.UserID));

            using PerformanceSettingsForm Editor = new PerformanceSettingsForm(Title, Store.GetSettings(Accounts[0].UserID).Clone(), AnyCustom);

            Editor.ShowDialog(Owner);

            if (Editor.Result == PerformanceSettingsForm.Outcome.Cancelled) return;

            foreach (Account Selected in Accounts)
                Store.SetCustom(Selected.UserID, Editor.Result == PerformanceSettingsForm.Outcome.Saved ? Editor.Settings.Clone() : null);

            PerformanceManager.SettingsChanged();
        }

        /// <summary>Opens Advanced Settings for the default profile, used by every account without its own settings.</summary>
        public static void EditDefault(IWin32Window Owner)
        {
            PerformanceStore Store = PerformanceManager.Store;

            using PerformanceSettingsForm Editor = new PerformanceSettingsForm("Default Settings (used by every account without its own)", Store.Default.Clone(), false);

            Editor.ShowDialog(Owner);

            if (Editor.Result != PerformanceSettingsForm.Outcome.Saved) return;

            lock (Store) Store.Default = Editor.Settings;

            PerformanceManager.SettingsChanged();
        }

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            InstanceList.BackColor = ThemeEditor.AccountBackground;
            InstanceList.ForeColor = ThemeEditor.AccountForeground;

            PerformanceTheme.Apply(Controls);

            InstanceList.BuildList(true);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                // Kept alive and hidden like the manager's other tool windows.
                e.Cancel = true;
                PerformanceManager.UiOpen = false;
                Hide();
            }

            base.OnFormClosing(e);
        }

        protected override void Dispose(bool Disposing)
        {
            if (Disposing) PerformanceManager.Updated -= OnManagerUpdated;

            base.Dispose(Disposing);
        }
    }
}
