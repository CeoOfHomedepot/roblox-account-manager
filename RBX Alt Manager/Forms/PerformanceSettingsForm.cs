using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    /// <summary>
    /// The "Advanced Settings" editor: every Performance Mode limit, for the default profile or for chosen accounts.
    /// </summary>
    public class PerformanceSettingsForm : Form
    {
        public enum Outcome
        {
            Cancelled,
            Saved,
            UseDefault
        }

        public Outcome Result { get; private set; } = Outcome.Cancelled;
        public PerformanceSettings Settings { get; private set; }

        private static readonly (string Text, ProcessPriorityClass Value)[] Priorities =
        {
            ("Idle (lowest)", ProcessPriorityClass.Idle),
            ("Below normal", ProcessPriorityClass.BelowNormal),
            ("Normal", ProcessPriorityClass.Normal),
            ("Above normal", ProcessPriorityClass.AboveNormal),
            ("High", ProcessPriorityClass.High)
        };

        private readonly ToolTip Tips = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400 };

        private ComboBox PriorityCombo, WindowCombo;
        private CheckBox CapCB, EcoCB, CoresCB, TrimCB, MemPriorityCB, RestartCB, HardCB, IoCB, GpuCB, MuteCB, LowGraphicsCB, FpsCB, PauseCB;
        private NumericUpDown CapNum, TrimNum, RestartNum, HardNum, WidthNum, HeightNum, FpsNum, DelayNum;
        private CoresDropDown CoresPicker;
        private Button SaveButton, CancelEditButton, RecommendedButton, UseDefaultButton;

        /// <param name="Title">Shown in the title bar, names what is being edited.</param>
        /// <param name="Initial">Values to start from.</param>
        /// <param name="CanUseDefault">Show the button that sends the chosen accounts back to the default settings.</param>
        public PerformanceSettingsForm(string Title, PerformanceSettings Initial, bool CanUseDefault)
        {
            AccountManager.SetDarkBar(Handle);

            SuspendLayout();

            Text = Title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            BuildControls(CanUseDefault);
            LoadSettings(Initial);

            // Positions in this file were laid out with the default font at 100% display scaling (7x15);
            // declaring that lets Windows Forms scale everything for other fonts and DPI settings.
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(680, 392);

            ResumeLayout(false);
            PerformLayout();

            this.Rescale();
            ApplyTheme();
        }

        private void BuildControls(bool CanUseDefault)
        {
            // CPU
            GroupBox Cpu = Group("CPU", 10, 10, 325, 174);

            Cpu.Controls.Add(Caption("Priority:", 10, 25, 95));
            PriorityCombo = Combo(Cpu, 110, 21, 200);
            foreach (var Priority in Priorities) PriorityCombo.Items.Add(Priority.Text);
            Tips.SetToolTip(PriorityCombo, "How Windows ranks this instance when programs compete for the CPU.\nIdle only runs when nothing else needs the CPU.");

            CapCB = Check(Cpu, "Limit CPU use to", 10, 51, 122, "A hard ceiling on how much CPU this instance may use.\nThe percentage is of the whole CPU (all cores together), not of one core.\nThis also lowers its frame rate. Too low a value can make it lag out of the game.");
            CapNum = Number(Cpu, 134, 49, 50, 1, 100);
            Cpu.Controls.Add(Caption("% of the whole CPU", 188, 52, 130));

            EcoCB = Check(Cpu, "Efficiency mode (Windows power saving)", 10, 77, 305, "Tells Windows this instance is background work: lower clock speeds and efficiency cores where the CPU has them.");

            CoresCB = Check(Cpu, "Only run on these cores:", 10, 105, 305, "Keeps this instance on the chosen cores, leaving the others free for your main account and other programs.");

            CoresPicker = new CoresDropDown(Math.Min(Environment.ProcessorCount, 64)) { Location = new Point(26, 130), Size = new Size(290, 23) };
            Cpu.Controls.Add(CoresPicker);
            Tips.SetToolTip(CoresPicker, "Click to tick the cores this instance may use.");

            // Memory
            GroupBox Memory = Group("Memory", 345, 10, 325, 128);

            TrimCB = Check(Memory, "Free unused RAM every", 10, 22, 166, "Regularly moves memory the instance is not using out of RAM.\nIt is read back when needed, so very short intervals cause stutter.");
            TrimNum = Number(Memory, 178, 20, 55, 5, 3600);
            Memory.Controls.Add(Caption("seconds", 237, 23, 80));

            MemPriorityCB = Check(Memory, "Low memory priority (its RAM is reclaimed first)", 10, 48, 305, "When Windows runs short of RAM it takes memory from this instance before your other programs.");

            RestartCB = Check(Memory, "Restart and rejoin above", 10, 74, 166, "Roblox's memory use grows over hours. When this instance's committed memory passes the value it is closed\nand the account rejoins the same place. Only works for instances launched since the manager was opened.");
            RestartNum = Number(Memory, 178, 72, 65, 300, 65536, 100);
            Memory.Controls.Add(Caption("MB", 247, 75, 40));

            HardCB = Check(Memory, "Hard limit (crashes if exceeded)", 10, 100, 206, "A ceiling Windows enforces on the instance's committed memory.\nRoblox crashes when it reaches it, so only use this as a last-resort safety net.");
            HardNum = Number(Memory, 218, 98, 62, 512, 65536, 100);
            Memory.Controls.Add(Caption("MB", 284, 101, 34));

            // Disk and GPU
            GroupBox Devices = Group("Disk and graphics card", 10, 190, 325, 74);

            IoCB = Check(Devices, "Low disk priority", 10, 22, 305, "Lets other programs read and write the disk first.");
            GpuCB = Check(Devices, "Low graphics card (GPU) priority", 10, 46, 305, "Lets other programs use the graphics card first.");

            // Window and sound
            GroupBox Window = Group("Window and sound", 345, 144, 325, 100);

            Window.Controls.Add(Caption("Window:", 10, 25, 52));
            WindowCombo = Combo(Window, 65, 21, 115);
            WindowCombo.Items.AddRange(new object[] { "Leave as it is", "Minimize", "Resize to" });
            Tips.SetToolTip(WindowCombo, "A minimized Roblox window draws almost nothing, which frees the graphics card.\nA small window draws fewer pixels. Roblox may refuse sizes below its own minimum.");
            WidthNum = Number(Window, 186, 22, 55, 160, 7680, 10);
            Window.Controls.Add(Caption("x", 244, 25, 12));
            HeightNum = Number(Window, 258, 22, 55, 120, 4320, 10);

            MuteCB = Check(Window, "Mute this instance", 10, 50, 305, "Mutes it in the Windows volume mixer. Takes effect once Roblox has played its first sound.");
            Window.Controls.Add(Caption("The window is changed once, when limits first apply.", 10, 76, 305));

            // Launch
            GroupBox Launch = Group("Set when Roblox launches", 345, 250, 325, 94);

            LowGraphicsCB = Check(Launch, "Lowest graphics quality", 10, 22, 305, "Roblox reads its graphics settings once, while starting.\nThe manager writes the lowest quality just before launching this account,\nand puts your own setting back before launching an account without this option.");
            FpsCB = Check(Launch, "Limit frame rate to", 10, 46, 136, "Sets Roblox's own frame rate cap just before launching this account.");
            FpsNum = Number(Launch, 148, 44, 55, 1, 1000);
            Launch.Controls.Add(Caption("FPS", 207, 47, 60));
            Launch.Controls.Add(Caption("Takes effect the next time the account launches.", 10, 70, 305));

            // Behaviour
            GroupBox Behaviour = Group("Behaviour", 10, 270, 325, 74);

            PauseCB = Check(Behaviour, "Pause limits while the window is in use", 10, 22, 305, "Lifts the limits while this instance's window is the one you are using, and puts them back when you switch away.");
            Behaviour.Controls.Add(Caption("Wait", 10, 49, 32));
            DelayNum = Number(Behaviour, 45, 46, 50, 0, 600);
            Behaviour.Controls.Add(Caption("seconds after launch before limiting", 99, 49, 215));
            Tips.SetToolTip(DelayNum, "Gives a new instance time to load and join the game at full speed.");

            // Buttons
            SaveButton = MakeButton("Save", 10, 356, 100);
            CancelEditButton = MakeButton("Cancel", 116, 356, 100);
            RecommendedButton = MakeButton("Recommended values", 345, 356, 150);
            UseDefaultButton = MakeButton("Use default settings", 501, 356, 169);

            // Tab through the left column, then the right, then the buttons.
            int Order = 0;

            foreach (Control Stop in new Control[] { Cpu, Devices, Behaviour, Memory, Window, Launch, SaveButton, CancelEditButton, RecommendedButton, UseDefaultButton })
                Stop.TabIndex = Order++;

            UseDefaultButton.Visible = CanUseDefault;

            Tips.SetToolTip(RecommendedButton, "Fills in the values Performance Mode starts with. Nothing is saved until you press Save.");
            Tips.SetToolTip(UseDefaultButton, "Drops these accounts' own settings so they follow the default settings again.");

            SaveButton.Click += (s, e) => { Settings = ReadSettings(); Result = Outcome.Saved; Close(); };
            CancelEditButton.Click += (s, e) => Close();
            RecommendedButton.Click += (s, e) => LoadSettings(new PerformanceSettings());
            UseDefaultButton.Click += (s, e) => { Result = Outcome.UseDefault; Close(); };

            AcceptButton = SaveButton;
            CancelButton = CancelEditButton;

            foreach (CheckBox Toggle in new[] { CapCB, CoresCB, TrimCB, RestartCB, HardCB, FpsCB })
                Toggle.CheckedChanged += (s, e) => UpdateEnabledStates();

            WindowCombo.SelectedIndexChanged += (s, e) => UpdateEnabledStates();
        }

        private void LoadSettings(PerformanceSettings Source)
        {
            int PriorityIndex = Array.FindIndex(Priorities, Priority => Priority.Value == Source.Priority);

            PriorityCombo.SelectedIndex = PriorityIndex < 0 ? 2 : PriorityIndex;

            CapCB.Checked = Source.CpuCapEnabled;
            Set(CapNum, Source.CpuCapPercent);
            EcoCB.Checked = Source.EfficiencyMode;
            CoresCB.Checked = Source.LimitCores;

            CoresPicker.Mask = Source.LimitCores ? Source.CoreMask : ulong.MaxValue;

            TrimCB.Checked = Source.TrimRam;
            Set(TrimNum, Source.TrimIntervalSeconds);
            MemPriorityCB.Checked = Source.LowMemoryPriority;
            RestartCB.Checked = Source.RestartOnHighRam;
            Set(RestartNum, Source.RestartRamMB);
            HardCB.Checked = Source.HardRamLimit;
            Set(HardNum, Source.HardRamLimitMB);

            IoCB.Checked = Source.LowIoPriority;
            GpuCB.Checked = Source.LowGpuPriority;

            WindowCombo.SelectedIndex = (int)Source.WindowMode;
            Set(WidthNum, Source.WindowWidth);
            Set(HeightNum, Source.WindowHeight);
            MuteCB.Checked = Source.Mute;

            LowGraphicsCB.Checked = Source.LowGraphicsOnLaunch;
            FpsCB.Checked = Source.FpsCapOnLaunch;
            Set(FpsNum, Source.FpsCap);

            PauseCB.Checked = Source.PauseWhileFocused;
            Set(DelayNum, Source.ApplyDelaySeconds);

            UpdateEnabledStates();
        }

        private PerformanceSettings ReadSettings()
        {
            ulong Mask = CoresPicker.Mask;

            PerformanceSettings Edited = new PerformanceSettings
            {
                Priority = Priorities[Math.Max(0, PriorityCombo.SelectedIndex)].Value,
                CpuCapEnabled = CapCB.Checked,
                CpuCapPercent = (int)CapNum.Value,
                EfficiencyMode = EcoCB.Checked,
                LimitCores = CoresCB.Checked && Mask != 0, // no cores chosen would leave nothing to run on
                CoreMask = Mask,
                TrimRam = TrimCB.Checked,
                TrimIntervalSeconds = (int)TrimNum.Value,
                LowMemoryPriority = MemPriorityCB.Checked,
                RestartOnHighRam = RestartCB.Checked,
                RestartRamMB = (int)RestartNum.Value,
                HardRamLimit = HardCB.Checked,
                HardRamLimitMB = (int)HardNum.Value,
                LowIoPriority = IoCB.Checked,
                LowGpuPriority = GpuCB.Checked,
                WindowMode = (PerformanceWindowMode)Math.Max(0, WindowCombo.SelectedIndex),
                WindowWidth = (int)WidthNum.Value,
                WindowHeight = (int)HeightNum.Value,
                Mute = MuteCB.Checked,
                LowGraphicsOnLaunch = LowGraphicsCB.Checked,
                FpsCapOnLaunch = FpsCB.Checked,
                FpsCap = (int)FpsNum.Value,
                PauseWhileFocused = PauseCB.Checked,
                ApplyDelaySeconds = (int)DelayNum.Value
            };

            Edited.Sanitize();

            return Edited;
        }

        private void UpdateEnabledStates()
        {
            CapNum.Enabled = CapCB.Checked;
            CoresPicker.Enabled = CoresCB.Checked;
            TrimNum.Enabled = TrimCB.Checked;
            RestartNum.Enabled = RestartCB.Checked;
            HardNum.Enabled = HardCB.Checked;
            FpsNum.Enabled = FpsCB.Checked;
            WidthNum.Enabled = HeightNum.Enabled = WindowCombo.SelectedIndex == (int)PerformanceWindowMode.Resize;
        }

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            PerformanceTheme.Apply(Controls);
        }

        #region Control helpers

        private GroupBox Group(string Title, int X, int Y, int Width, int Height)
        {
            GroupBox Box = new GroupBox { Text = Title, Location = new Point(X, Y), Size = new Size(Width, Height) };

            Controls.Add(Box);

            return Box;
        }

        private static Label Caption(string Value, int X, int Y, int Width) => new Label { Text = Value, Location = new Point(X, Y), Size = new Size(Width, 15) };

        private CheckBox Check(Control Parent, string Title, int X, int Y, int Width, string Tip)
        {
            CheckBox Box = new CheckBox { Text = Title, Location = new Point(X, Y), Size = new Size(Width, 19) };

            Parent.Controls.Add(Box);
            Tips.SetToolTip(Box, Tip);

            return Box;
        }

        private static NumericUpDown Number(Control Parent, int X, int Y, int Width, int Minimum, int Maximum, int Step = 1)
        {
            NumericUpDown Box = new NumericUpDown { Location = new Point(X, Y), Size = new Size(Width, 20), Minimum = Minimum, Maximum = Maximum, Increment = Step };

            Parent.Controls.Add(Box);

            return Box;
        }

        private static ComboBox Combo(Control Parent, int X, int Y, int Width)
        {
            ComboBox Box = new ComboBox { Location = new Point(X, Y), Size = new Size(Width, 21), DropDownStyle = ComboBoxStyle.DropDownList };

            Parent.Controls.Add(Box);

            return Box;
        }

        private Button MakeButton(string Title, int X, int Y, int Width)
        {
            Button Created = new Button { Text = Title, Location = new Point(X, Y), Size = new Size(Width, 26), UseVisualStyleBackColor = true };

            Controls.Add(Created);

            return Created;
        }

        private static void Set(NumericUpDown Box, int Value) => Box.Value = Math.Max(Box.Minimum, Math.Min(Box.Maximum, Value));

        #endregion

        protected override void Dispose(bool Disposing)
        {
            if (Disposing) Tips.Dispose();

            base.Dispose(Disposing);
        }
    }

    /// <summary>
    /// A dropdown bar for choosing CPU cores: shows a summary such as "Cores 0-3 (4 of 16)" and opens a tick list when clicked.
    /// </summary>
    internal sealed class CoresDropDown : Button
    {
        private const int MaxVisibleRows = 12;

        private readonly bool[] Selected;
        private DateTime LastClosed = DateTime.MinValue;
        private bool Syncing;

        public CoresDropDown(int CoreCount)
        {
            Selected = new bool[CoreCount];

            TextAlign = ContentAlignment.MiddleLeft;
            AutoEllipsis = true;
            UseVisualStyleBackColor = true;

            Mask = ulong.MaxValue;
        }

        /// <summary>One bit per core (bit 0 = core 0).</summary>
        public ulong Mask
        {
            get
            {
                ulong Value = 0;

                for (int Core = 0; Core < Selected.Length; Core++)
                    if (Selected[Core]) Value |= 1UL << Core;

                return Value;
            }
            set
            {
                for (int Core = 0; Core < Selected.Length; Core++)
                    Selected[Core] = (value & (1UL << Core)) != 0;

                UpdateSummary();
            }
        }

        private void UpdateSummary()
        {
            int Count = Selected.Count(Chosen => Chosen);

            if (Count == Selected.Length) { Text = "All cores"; return; }
            if (Count == 0) { Text = "No cores chosen"; return; }

            // Runs of neighbouring cores collapse into ranges: 0-3, 6, 8-11
            List<string> Ranges = new List<string>();

            for (int Core = 0; Core < Selected.Length; Core++)
            {
                if (!Selected[Core]) continue;

                int First = Core;

                while (Core + 1 < Selected.Length && Selected[Core + 1]) Core++;

                Ranges.Add(First == Core ? First.ToString() : $"{First}-{Core}");
            }

            Text = $"{(Count == 1 ? "Core" : "Cores")} {string.Join(", ", Ranges)}  ({Count} of {Selected.Length})";
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);

            // A click on the bar while the list is open closes the list first; don't reopen it straight away.
            if ((DateTime.UtcNow - LastClosed).TotalMilliseconds < 250) return;

            ShowList();
        }

        private void ShowList()
        {
            CheckedListBox List = new CheckedListBox
            {
                CheckOnClick = true,
                BorderStyle = BorderStyle.None,
                IntegralHeight = false,
                Font = Font,
                BackColor = BackColor,
                ForeColor = ForeColor
            };

            List.Items.Add("All cores", Selected.All(Chosen => Chosen));

            for (int Core = 0; Core < Selected.Length; Core++)
                List.Items.Add($"Core {Core}", Selected[Core]);

            List.Size = new Size(Width - 2, Math.Min(List.Items.Count, MaxVisibleRows) * List.ItemHeight + 4);

            List.ItemCheck += (s, e) =>
            {
                if (Syncing) return;

                Syncing = true;

                bool Chosen = e.NewValue == CheckState.Checked;

                if (e.Index == 0) // "All cores" ticks or clears every core
                {
                    for (int Core = 0; Core < Selected.Length; Core++)
                    {
                        Selected[Core] = Chosen;
                        List.SetItemChecked(Core + 1, Chosen);
                    }
                }
                else
                {
                    Selected[e.Index - 1] = Chosen;
                    List.SetItemChecked(0, Selected.All(Each => Each));
                }

                Syncing = false;

                UpdateSummary();
            };

            ToolStripControlHost Host = new ToolStripControlHost(List) { AutoSize = false, Size = List.Size, Margin = System.Windows.Forms.Padding.Empty, Padding = System.Windows.Forms.Padding.Empty };
            ToolStripDropDown Popup = new ToolStripDropDown { Padding = new Padding(1), Margin = System.Windows.Forms.Padding.Empty, BackColor = BackColor, DropShadowEnabled = true };

            Popup.Items.Add(Host);
            Popup.Closed += (s, e) =>
            {
                LastClosed = DateTime.UtcNow;

                if (IsHandleCreated) BeginInvoke(new Action(Popup.Dispose));
            };

            Popup.Show(this, new Point(0, Height));
            List.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            // The little arrow that marks this as a dropdown.
            float Half = Math.Max(3f, Height / 7f);
            float CenterX = Width - Height / 2f - 1;
            float CenterY = Height / 2f;

            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            using Pen Stroke = new Pen(Enabled ? ForeColor : SystemColors.GrayText, Math.Max(1.4f, Height / 16f));

            e.Graphics.DrawLines(Stroke, new[] { new PointF(CenterX - Half, CenterY - Half / 2), new PointF(CenterX, CenterY + Half / 2), new PointF(CenterX + Half, CenterY - Half / 2) });
        }
    }

    /// <summary>Applies the manager's theme to the Performance Mode windows, including the control types the shared helper skips.</summary>
    internal static class PerformanceTheme
    {
        public static void Apply(Control.ControlCollection Controls)
        {
            foreach (Control Child in Controls)
            {
                switch (Child)
                {
                    case CoresDropDown Picker: // styled like the other dropdowns, not like a push button
                        Picker.FlatStyle = FlatStyle.Flat;
                        Picker.FlatAppearance.BorderColor = ThemeEditor.TextBoxesBorder;
                        Picker.BackColor = ThemeEditor.TextBoxesBackground;
                        Picker.ForeColor = ThemeEditor.TextBoxesForeground;
                        break;

                    case Button Pressable:
                        Pressable.FlatStyle = ThemeEditor.ButtonStyle;
                        Pressable.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
                        Pressable.BackColor = ThemeEditor.ButtonsBackground;
                        Pressable.ForeColor = ThemeEditor.ButtonsForeground;
                        break;

                    case CheckBox _:
                        Child.ForeColor = ThemeEditor.FormsForeground;
                        break;

                    case NumericUpDown _:
                    case ComboBox _:
                    case TextBox _:
                        Child.BackColor = ThemeEditor.TextBoxesBackground;
                        Child.ForeColor = ThemeEditor.TextBoxesForeground;
                        break;

                    case Label _:
                        Child.BackColor = ThemeEditor.LabelTransparent ? Color.Transparent : ThemeEditor.LabelBackground;
                        Child.ForeColor = ThemeEditor.LabelForeground;
                        break;

                    case GroupBox _:
                        Child.ForeColor = ThemeEditor.FormsForeground;
                        Apply(Child.Controls);
                        break;

                    case Panel _:
                        Apply(Child.Controls);
                        break;
                }
            }
        }
    }
}
