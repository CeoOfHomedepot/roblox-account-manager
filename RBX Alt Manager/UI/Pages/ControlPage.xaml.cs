using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Account Control ("Nexus"): the accounts whose Roblox clients are driven through Nexus.lua, and the commands, scripts,
    /// output and settings for them. The server itself is <see cref="NexusServer"/> and keeps running while this page is closed;
    /// the page only listens to it while it is on screen.
    /// </summary>
    public partial class ControlPage : UserControl
    {
        private const string DefaultScript = "print(\"Hello World!\")\n\n-- This is not a built-in executor, only a proxy.\n-- Your own executor must be connected to this\n-- with Nexus (see the Help tab).";

        private const string DocsUrl = "https://github.com/ic3w0lf22/Roblox-Account-Manager/blob/master/RBX%20Alt%20Manager/Nexus/NexusDocs.md";

        // A number box a script creates has no range, but stepping must not overflow.
        private const decimal ElementLimit = 1000000000000000000000000m;

        private readonly ObservableCollection<ControlledAccount> Rows = new ObservableCollection<ControlledAccount>();

        // The accounts the settings boxes were last filled from. Edits are applied to these, so an edit that is committed
        // while the selection is already moving on still lands on the accounts it was typed for.
        private readonly List<ControlledAccount> Editing = new List<ControlledAccount>();
        private string LoadedPlaceId = string.Empty, LoadedJobId = string.Empty, LoadedAutoExecute = string.Empty;

        private WrapPanel ElementRow;
        private int ShownElements;

        private ScrollViewer OutputScroller;
        private bool Listening, LoadingSettings, FillingBoxes;
        private int RefreshPending;

        public ControlPage()
        {
            InitializeComponent();

            AccountsView.ItemsSource = Rows;
            ScriptBox.Text = DefaultScript;

            SelectStartTab();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // "-tab Settings" on the command line opens this page on that tab.
        private void SelectStartTab()
        {
            string[] Arguments = Environment.GetCommandLineArgs();
            int Flag = Array.FindIndex(Arguments, Argument => string.Equals(Argument, "-tab", StringComparison.OrdinalIgnoreCase));

            if (Flag < 0 || Flag + 1 >= Arguments.Length) return;

            string Wanted = Arguments[Flag + 1].Replace(" ", string.Empty);

            foreach (TabItem Tab in Tabs.Items)
                if (string.Equals(((string)Tab.Header).Replace(" ", string.Empty), Wanted, StringComparison.OrdinalIgnoreCase))
                {
                    Tabs.SelectedItem = Tab;
                    return;
                }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (Listening) return;

            Listening = true;

            NexusServer.EnsureLoaded();

            NexusServer.AccountsChanged += QueueRefresh;
            NexusServer.RunningChanged += QueueStatus;
            NexusServer.Output.CollectionChanged += Output_Changed;
            NexusServer.Elements.CollectionChanged += Elements_Changed;

            OutputList.ItemsSource = NexusServer.Output; // only bound while the page is shown, so a hidden page does no work per logged line

            LoadSettings();
            SyncRows();
            SyncElements();
            ShowStatus();
            ShowOutputHint();

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FindOutputScroller()?.ScrollToEnd()));
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!Listening) return;

            Listening = false;

            NexusServer.AccountsChanged -= QueueRefresh;
            NexusServer.RunningChanged -= QueueStatus;
            NexusServer.Output.CollectionChanged -= Output_Changed;
            NexusServer.Elements.CollectionChanged -= Elements_Changed;

            OutputList.ItemsSource = null;
            OutputScroller = null;
        }

        #region Server

        private void QueueStatus() => Ui.Post(ShowStatus);

        private void ShowStatus()
        {
            bool Running = NexusServer.Running;

            StatusDot.SetResourceReference(Shape.FillProperty, Running ? "SystemFillColorSuccessBrush" : "TextFillColorDisabledBrush");
            StartStopButton.Content = Running ? "Stop" : "Start";

            if (!Running)
            {
                StatusText.Text = "Stopped";
                return;
            }

            bool Stale = NexusServer.ListeningPort != NexusServer.Port || NexusServer.ListeningExternally != AccountManager.AccountControl.Get<bool>("AllowExternalConnections");

            StatusText.Text = $"Listening on port {NexusServer.ListeningPort} ({(NexusServer.ListeningExternally ? "any device" : "this PC only")})" +
                (Stale ? "  ·  stop and start to apply the new settings" : string.Empty);
        }

        private void StartStop_Click(object sender, RoutedEventArgs e)
        {
            if (NexusServer.Running) NexusServer.Stop();
            else NexusServer.Start();

            ShowStatus();
        }

        // Sending waits on the network, so it stays off the interface thread.
        private static void Send(string Message) => Task.Run(() => NexusServer.EmitMessage(Message));

        #endregion

        #region Accounts

        // The server reports changes from any thread; one refresh covers a burst of them.
        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref RefreshPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref RefreshPending, 0);

                if (Listening) SyncRows();
            });
        }

        // Brings the rows in line with the server's list without rebuilding it, so the selection and scroll position survive.
        private void SyncRows()
        {
            ControlledAccount[] Current;

            lock (NexusServer.Accounts) Current = NexusServer.Accounts.ToArray();

            HashSet<ControlledAccount> Wanted = new HashSet<ControlledAccount>(Current);

            for (int i = Rows.Count - 1; i >= 0; i--)
                if (!Wanted.Contains(Rows[i]))
                    Rows.RemoveAt(i);

            for (int i = 0; i < Current.Length; i++)
            {
                if (i < Rows.Count && ReferenceEquals(Rows[i], Current[i])) continue;

                int At = Rows.IndexOf(Current[i]);

                if (At >= 0) Rows.Move(At, i);
                else Rows.Insert(i, Current[i]);
            }

            UpdateSummary();
        }

        private void UpdateSummary()
        {
            int Total = Rows.Count, Selected = AccountsView.SelectedItems.Count;

            CountText.Text = $"{Total} account{(Total == 1 ? "" : "s")}" + (Selected > 1 ? $"  ·  {Selected} selected" : "");
            EmptyState.Visibility = Total == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private List<ControlledAccount> SelectedRows => AccountsView.SelectedItems.Cast<ControlledAccount>().ToList();

        // The Job ID column takes whatever width the other columns leave.
        private void AccountsView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double Others = Columns.Columns.Where(Each => Each != JobColumn).Sum(Each => Each.ActualWidth);
            double Free = AccountsView.ActualWidth - Others - SystemParameters.VerticalScrollBarWidth - 14;

            if (Free > 0) JobColumn.Width = Math.Max(80, Free);
        }

        private void AccountsView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CommitPlaceAndJob();
            CommitAutoExecute(false);

            ShowSelection();
            UpdateSummary();
        }

        private void AccountsView_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && AccountsView.SelectedItems.Count > 0)
            {
                RemoveSelected();

                e.Handled = true;
            }
            else if (e.Key == Key.Space && AccountsView.SelectedItems.Count > 0)
            {
                List<ControlledAccount> Picked = SelectedRows;

                SetTicked(Picked, !Picked.TrueForAll(Each => Each.IsChecked));

                e.Handled = true;
            }
        }

        private void AccountsView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (AccountsView.SelectedItems.Count == 0) e.Handled = true; // nothing to act on
        }

        private void CheckAll_Click(object sender, RoutedEventArgs e) => SetTicked(Rows, CheckAllBox.IsChecked == true);

        private void TickSelected_Click(object sender, RoutedEventArgs e) => SetTicked(SelectedRows, true);

        private void UntickSelected_Click(object sender, RoutedEventArgs e) => SetTicked(SelectedRows, false);

        private static void SetTicked(IEnumerable<ControlledAccount> Accounts, bool Ticked)
        {
            foreach (ControlledAccount Each in Accounts)
                if (Each.IsChecked != Ticked)
                    Each.IsChecked = Ticked;
        }

        private void CopyJobId_Click(object sender, RoutedEventArgs e)
        {
            if (AccountsView.SelectedItem is ControlledAccount Picked) Ui.Copy(Picked.InGameJobId);
        }

        private void AddSelected_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Picked = AccountManager.SelectedAccounts.ToList();

            if (Picked.Count == 0)
            {
                MessageBox.Show("Select the accounts on the Accounts page first, then come back and press this again.\n\nRight-clicking them there and choosing Add to Account Control does the same.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            if (NexusServer.AddAccounts(Picked) == 0)
                MessageBox.Show(Picked.Count == 1 ? $"{Picked[0].Username} is already under Account Control." : "Those accounts are already under Account Control.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (AccountsView.SelectedItems.Count == 0)
                MessageBox.Show("Select an account in the list first.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                RemoveSelected();
        }

        private void RemoveSelected()
        {
            List<ControlledAccount> Picked = SelectedRows;

            string Question = Picked.Count == 1 ? $"Remove {Picked[0].Username} from Account Control?" : $"Remove {Picked.Count} accounts from Account Control?";

            if (MessageBox.Show(Question, "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Editing.Clear(); // nothing typed for them should be saved back

            NexusServer.RemoveAccounts(Picked);
        }

        #endregion

        #region Settings of the selected accounts

        private void ShowSelection()
        {
            Editing.Clear();
            Editing.AddRange(AccountsView.SelectedItems.Cast<ControlledAccount>());

            bool Any = Editing.Count > 0;
            ControlledAccount First = Any ? Editing[0] : null;

            SelectionTitle.Text = !Any ? "No account selected" : Editing.Count == 1 ? First.Username : $"{Editing.Count} accounts selected";

            AccountSettings.IsEnabled = Any;
            AutoExecBox.IsEnabled = Any;
            ClearAutoExecButton.IsEnabled = Any;

            LoadedPlaceId = Any && First.PlaceId != 0 ? First.PlaceId.ToString(CultureInfo.InvariantCulture) : string.Empty;
            LoadedJobId = (Any ? First.JobId : null) ?? string.Empty;
            LoadedAutoExecute = (Any ? First.AutoExecute : null) ?? string.Empty;

            FillingBoxes = true;

            AutoRelaunchBox.IsChecked = !Any ? false : Editing.Exists(Each => Each.AutoRelaunch != First.AutoRelaunch) ? (bool?)null : First.AutoRelaunch;
            PlaceIdBox.Text = LoadedPlaceId;
            JobIdBox.Text = LoadedJobId;
            AutoExecBox.Text = LoadedAutoExecute;

            FillingBoxes = false;

            AutoExecTitle.Text = !Any ? "Select an account to edit the script it runs each time it connects."
                : Editing.Count == 1 ? $"{First.Username} runs this script each time it connects."
                : $"Showing {First.Username}'s script. Save applies it to all {Editing.Count} selected accounts.";

            ShowAutoExecState();
        }

        private void AutoRelaunch_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(AutoRelaunchBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.AutoRelaunch = Wanted;

            NexusServer.SaveAccounts();
        }

        private void PlaceJob_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitPlaceAndJob();

        private void PlaceJob_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            CommitPlaceAndJob();

            ((TextBox)sender).SelectAll();
        }

        private void CommitPlaceAndJob()
        {
            if (Editing.Count == 0) return;

            string Place = PlaceIdBox.Text.Trim(), Job = JobIdBox.Text.Trim();
            bool Changed = false;

            if (Place != LoadedPlaceId)
            {
                long PlaceId = 0;

                if (Place.Length == 0 || long.TryParse(Place, NumberStyles.Integer, CultureInfo.InvariantCulture, out PlaceId))
                {
                    foreach (ControlledAccount Each in Editing) Each.PlaceId = PlaceId;

                    LoadedPlaceId = Place;
                    Changed = true;
                }
                else
                    PlaceIdBox.Text = LoadedPlaceId; // not a number: put the saved one back
            }

            if (Job != LoadedJobId)
            {
                foreach (ControlledAccount Each in Editing) Each.JobId = Job;

                LoadedJobId = Job;
                Changed = true;
            }

            if (Changed) NexusServer.SaveAccounts();
        }

        private void AutoExecBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!FillingBoxes && IsInitialized) ShowAutoExecState();
        }

        private void AutoExecBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitAutoExecute(false);

        private void SaveAutoExec_Click(object sender, RoutedEventArgs e) => CommitAutoExecute(true);

        private void ClearAutoExec_Click(object sender, RoutedEventArgs e)
        {
            AutoExecBox.Clear();

            CommitAutoExecute(false);
        }

        // One account saves as soon as the box is left. Overwriting the scripts of several accounts needs the Save button and a yes.
        private void CommitAutoExecute(bool Asked)
        {
            if (Editing.Count == 0 || AutoExecBox.Text == LoadedAutoExecute) return;
            if (Editing.Count > 1 && !Asked) return;

            if (Editing.Count > 1 && MessageBox.Show($"Are you sure you want to apply this script to {Editing.Count} accounts?", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            LoadedAutoExecute = AutoExecBox.Text;

            foreach (ControlledAccount Each in Editing) Each.AutoExecute = LoadedAutoExecute;

            NexusServer.SaveAccounts();

            ShowAutoExecState();
        }

        private void ShowAutoExecState()
        {
            bool Unsaved = Editing.Count > 0 && AutoExecBox.Text != LoadedAutoExecute;

            SaveAutoExecButton.IsEnabled = Unsaved;
            AutoExecState.Text = Editing.Count == 0 ? string.Empty : Unsaved ? "Not saved" : "Saved";
        }

        #endregion

        #region Commands and scripts

        private void SendCommand_Click(object sender, RoutedEventArgs e) => Send(CommandBox.Text);

        private void CommandBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;

            Send(CommandBox.Text);

            e.Handled = true;
        }

        private void Execute_Click(object sender, RoutedEventArgs e) => Send($"execute {ScriptBox.Text}");

        private void ClearScript_Click(object sender, RoutedEventArgs e) => ScriptBox.Clear();

        #endregion

        #region Controls made by scripts

        private void Elements_Changed(object sender, NotifyCollectionChangedEventArgs e) => SyncElements();

        // Scripts only ever add controls, so normally this appends the new ones. Anything else starts over.
        private void SyncElements()
        {
            ObservableCollection<NexusElement> Elements = NexusServer.Elements;

            if (Elements.Count < ShownElements)
            {
                ElementsHost.Children.Clear();
                ElementRow = null;
                ShownElements = 0;
            }

            for (; ShownElements < Elements.Count; ShownElements++)
                AppendElement(Elements[ShownElements]);

            ElementsHint.Visibility = ElementsHost.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AppendElement(NexusElement Element)
        {
            if (Element.Kind == CommandCreateElement.NewLine)
            {
                ElementRow = null; // whatever comes next starts a new row

                return;
            }

            FrameworkElement Made = CreateElement(Element);

            if (Made == null) return;

            int[] Edges = Element.Margin;

            if (Edges != null && Edges.Length == 4) Made.Margin = new Thickness(Edges[0], Edges[1], Edges[2], Edges[3]);

            if (ElementRow == null)
            {
                ElementRow = new WrapPanel();

                ElementsHost.Children.Add(ElementRow);
            }

            ElementRow.Children.Add(Made);
        }

        // Sizes come from scripts written for the old window, whose controls were smaller: they are treated as minimums so text is never clipped.
        private FrameworkElement CreateElement(NexusElement Element)
        {
            switch (Element.Kind)
            {
                case CommandCreateElement.CreateButton:
                    {
                        Button Made = new Button { Content = Element.Text, Tag = Element, MinWidth = Element.Width, MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        Made.Click += ElementButton_Click;

                        return Made;
                    }

                case CommandCreateElement.CreateTextBox:
                    {
                        TextBox Made = new TextBox { Width = Math.Max(40, Element.Width), MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        // What is typed is written back to the element, which is where a script's GetText reads it from.
                        Made.SetBinding(TextBox.TextProperty, new Binding(nameof(NexusElement.Text)) { Source = Element, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

                        return Made;
                    }

                case CommandCreateElement.CreateNumeric:
                    {
                        NumberBox Made = new NumberBox { Tag = Element, Width = Math.Max(72, Element.Width), MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        Made.Minimum = -ElementLimit;
                        Made.Maximum = ElementLimit;
                        Made.Decimals = Element.Decimals;
                        Made.Increment = Element.Increment;

                        if (decimal.TryParse(Element.Text, out decimal Start)) Made.Value = Start;

                        Element.Text = Made.Text;

                        Made.ValueChanged += ElementNumber_ValueChanged;

                        return Made;
                    }

                case CommandCreateElement.CreateLabel:
                    {
                        TextBlock Made = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

                        Made.SetBinding(TextBlock.TextProperty, new Binding(nameof(NexusElement.Text)) { Source = Element, Mode = BindingMode.OneWay });

                        return Made;
                    }

                default: return null;
            }
        }

        private void ElementButton_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).Tag is NexusElement Element) Send($"ButtonClicked:{Element.Name}");
        }

        private void ElementNumber_ValueChanged(object sender, EventArgs e)
        {
            NumberBox Box = (NumberBox)sender;

            if (Box.Tag is NexusElement Element) Element.Text = Box.Text;
        }

        #endregion

        #region Output

        private ScrollViewer FindOutputScroller() => OutputScroller ?? (OutputScroller = Ui.Descendants<ScrollViewer>(OutputList).FirstOrDefault());

        private void Output_Changed(object sender, NotifyCollectionChangedEventArgs e)
        {
            ShowOutputHint();

            if (e.Action != NotifyCollectionChangedAction.Add) return;

            ScrollViewer Scroller = FindOutputScroller(); // null until the Output tab has been opened

            // Follow new lines only while the view is already at the bottom, so reading older lines is not interrupted.
            if (Scroller != null && Scroller.VerticalOffset >= Scroller.ScrollableHeight - 24)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Scroller.ScrollToEnd));
        }

        private void ShowOutputHint() => OutputHint.Visibility = NexusServer.Output.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ClearOutput_Click(object sender, RoutedEventArgs e) => NexusServer.Output.Clear();

        private void CopyOutput_Click(object sender, RoutedEventArgs e) => Ui.Copy(string.Join(Environment.NewLine, NexusServer.Output));

        private void CopyOutputLines_Click(object sender, RoutedEventArgs e)
        {
            // SelectedItems is in click order; copy the lines in the order they were logged.
            HashSet<string> Picked = new HashSet<string>(OutputList.SelectedItems.Cast<string>());

            Ui.Copy(string.Join(Environment.NewLine, NexusServer.Output.Where(Picked.Contains)));
        }

        #endregion

        #region Settings

        private void LoadSettings()
        {
            IniSection Settings = AccountManager.AccountControl;

            LoadingSettings = true;

            SaveOutputBox.IsChecked = Settings.Get<bool>("SaveOutput");
            StartOnLaunchBox.IsChecked = Settings.Get<bool>("StartOnLaunch");
            ExternalBox.IsChecked = Settings.Get<bool>("AllowExternalConnections");
            InternetCheckBox.IsChecked = Settings.Get<bool>("InternetCheck");
            UsePresenceBox.IsChecked = Settings.Get<bool>("UsePresence");
            AutoMinimizeBox.IsChecked = Settings.Get<bool>("AutoMinimizeEnabled");
            AutoCloseBox.IsChecked = Settings.Get<bool>("AutoCloseEnabled");

            PortBox.Value = NexusServer.Port;
            RelaunchDelayBox.Value = NexusServer.RelaunchDelay;
            LauncherDelayBox.Value = NexusServer.LauncherDelay;
            AutoMinimizeIntervalBox.Value = NexusServer.AutoMinimizeInterval;
            AutoCloseIntervalBox.Value = NexusServer.AutoCloseInterval;
            MaxInstancesBox.Value = NexusServer.MaxInstances;
            AutoCloseTypeBox.SelectedIndex = NexusServer.AutoCloseType;

            LoadingSettings = false;
        }

        // Every check box here carries its setting's name in Tag.
        private void Setting_Click(object sender, RoutedEventArgs e)
        {
            CheckBox Box = (CheckBox)sender;

            NexusServer.Set((string)Box.Tag, Box.IsChecked == true ? "true" : "false");

            ShowStatus();
        }

        // So does every number box.
        private void Number_ValueChanged(object sender, EventArgs e)
        {
            if (LoadingSettings || !IsInitialized) return;

            NumberBox Box = (NumberBox)sender;

            NexusServer.Set((string)Box.Tag, ((int)Box.Value).ToString(CultureInfo.InvariantCulture));

            ShowStatus();
        }

        private void AutoCloseType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LoadingSettings || !IsInitialized || AutoCloseTypeBox.SelectedIndex < 0) return;

            NexusServer.Set("AutoCloseType", AutoCloseTypeBox.SelectedIndex.ToString(CultureInfo.InvariantCulture));
        }

        private void MinimizeRoblox_Click(object sender, RoutedEventArgs e) => Task.Run(NexusServer.MinimizeRoblox);

        private void CloseRoblox_Click(object sender, RoutedEventArgs e) => Task.Run(NexusServer.CloseRoblox);

        #endregion

        #region Help

        private void NexusDownload_Click(object sender, RoutedEventArgs e)
        {
            string Target = System.IO.Path.Combine(Environment.CurrentDirectory, "Nexus.lua");

            try
            {
                File.WriteAllText(Target, NexusScript());

                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Target}\"") { UseShellExecute = false })?.Dispose();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save Nexus.lua: {x.Message}");

                MessageBox.Show($"Nexus.lua could not be saved to {Target}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// The whole Nexus.lua with this PC's port and Account Control key written in at the top. Nothing is downloaded when
        /// it runs, so only the code shipped with this app ever runs in the Roblox clients.
        /// </summary>
        private static string NexusScript() =>
            "-- Nexus.lua for Roblox Account Manager. Saved by \"Get Nexus.lua\"; keep it private, the key below lets a script control your accounts.\n" +
            "-- To use it on another PC, change localhost to this PC's address (and turn on external connections in Account Control).\n" +
            $"local RAM_NexusHost = 'localhost:{NexusServer.Port}'\n" +
            $"local RAM_NexusKey = '{NexusServer.ConnectionKey}'\n\n" +
            Properties.Resources.Nexus;

        private void NexusDocs_Click(object sender, RoutedEventArgs e) => Utilities.OpenUrl(DocsUrl);

        #endregion
    }
}
