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
using System.Text;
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
        private const string DefaultScript = "print(\"Hello World!\")\n\n-- This is not a built-in executor, only a proxy.\n-- Your own executor must be connected to this\n-- with Nexus (see the Settings tab).";

        // A number box a script creates has no range, but stepping must not overflow.
        private const decimal ElementLimit = NexusElement.MaxNumber;

        private readonly ObservableCollection<ControlledAccount> Rows = new ObservableCollection<ControlledAccount>();

        // The accounts the settings boxes were last filled from. Edits are applied to these, so an edit that is committed
        // while the selection is already moving on still lands on the accounts it was typed for.
        private readonly List<ControlledAccount> Editing = new List<ControlledAccount>();
        private string LoadedPlaceId = string.Empty, LoadedJobId = string.Empty, LoadedAutoExecute = string.Empty;

        private WrapPanel ElementRow;
        private readonly List<(NexusElement Element, FrameworkElement Made)> ShownElements = new List<(NexusElement, FrameworkElement)>(); // Made: null for a new line
        private bool ElementsPlanned;

        private ScrollViewer OutputScroller, ActivityScroller;
        private bool Listening, LoadingSettings, FillingBoxes;
        private int RefreshPending, TeamPending;

        // The Teamwork tab's lists. Their rows are updated in place, so a selection or an open menu survives a refresh.
        private readonly ObservableCollection<TeamRow> TeamRows = new ObservableCollection<TeamRow>();
        private readonly ObservableCollection<LineRow> LineRows = new ObservableCollection<LineRow>();
        private readonly DispatcherTimer TeamTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        public ControlPage()
        {
            InitializeComponent();

            AccountsView.ItemsSource = Rows;
            TeamView.ItemsSource = TeamRows;
            LineView.ItemsSource = LineRows;
            StatsView.ItemsSource = StatRows;
            ScriptBox.Text = DefaultScript;

            TeamTimer.Tick += (s, e) => { if (Tabs.SelectedItem == TeamworkTab) RefreshTeam(); else if (Tabs.SelectedItem == StatsTab) RefreshStats(); else if (Tabs.SelectedItem == OutputTab) RefreshErrors(); else if (Tabs.SelectedItem == ControlTab) RefreshSettings(); }; // the times shown count up
            Tabs.SelectionChanged += (s, e) => { if (ReferenceEquals(e.OriginalSource, Tabs) && Tabs.SelectedItem == TeamworkTab) RefreshTeam(); };

            Tabs.SelectionChanged += (s, e) => { if (ReferenceEquals(e.OriginalSource, Tabs) && Tabs.SelectedItem == StatsTab) RefreshStats(true); };
            Tabs.SelectionChanged += (s, e) => { if (ReferenceEquals(e.OriginalSource, Tabs) && Tabs.SelectedItem == OutputTab) RefreshErrors(); };

            SelectStartTab();
            ShowList(!AccountManager.AccountControl.Get<bool>(HideListKey));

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

            bool Select(TabControl In)
            {
                foreach (TabItem Tab in In.Items)
                    if (string.Equals(((string)Tab.Header).Replace(" ", string.Empty), Wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        In.SelectedItem = Tab;
                        return true;
                    }

                return false;
            }

            if (!Select(Tabs) && Select(ScriptTabs)) Tabs.SelectedItem = ScriptsTab; // "-tab Executor": it is in Scripts
        }

        private bool NamesHidden = AccountManager.State.HideUsernames;

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (Listening) return;

            Listening = true;

            NexusServer.EnsureLoaded();

            NexusServer.AccountsChanged += QueueRefresh;
            NexusServer.RunningChanged += QueueStatus;
            NexusServer.OldScriptsChanged += QueueStatus;
            NexusServer.Output.CollectionChanged += Output_Changed;
            NexusServer.Elements.CollectionChanged += Elements_Changed;
            NexusServer.HiveChanged += QueueTeam;
            NexusServer.Activity.CollectionChanged += Activity_Changed;

            OutputList.ItemsSource = NexusServer.Output; // only bound while the page is shown, so a hidden page does no work per logged line
            ActivityList.ItemsSource = NexusServer.Activity;

            TeamTimer.Start();

            LoadSettings();
            SyncRows();

            if (NamesHidden != AccountManager.State.HideUsernames) // changed on the Accounts page meanwhile
            {
                NamesHidden = !NamesHidden;
                AccountsView.Items.Refresh();
                TeamView.Items.Refresh();
                LineView.Items.Refresh();
                StatsView.Items.Refresh();
                RefreshStatNames();

                foreach (FrameworkElement Each in ElementsHost.Children.OfType<Panel>().SelectMany(Row => Row.Children.OfType<FrameworkElement>())) // what scripts made
                    ShowNamesAgain(Each);

                ShowSelection();
            }

            SyncElements();
            ShowStatus();
            FilterOutput();
            ShowActivityHint();
            RefreshTeam();
            RefreshStats(true);
            RefreshErrors(true);
            RefreshSettings(true);
            ScriptsShown();

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FindOutputScroller()?.ScrollToEnd()));
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!Listening) return;

            Listening = false;

            NexusServer.AccountsChanged -= QueueRefresh;
            NexusServer.RunningChanged -= QueueStatus;
            NexusServer.OldScriptsChanged -= QueueStatus;
            NexusServer.Output.CollectionChanged -= Output_Changed;
            NexusServer.Elements.CollectionChanged -= Elements_Changed;
            NexusServer.HiveChanged -= QueueTeam;
            NexusServer.Activity.CollectionChanged -= Activity_Changed;

            TeamTimer.Stop();
            ScriptsHidden();

            ActivityList.ItemsSource = null;
            ActivityScroller = null;
            OutputList.ItemsSource = null;
            OutputScroller = null;
        }

        #region Server

        private void QueueStatus() => Ui.Post(ShowStatus);

        private void ShowStatus()
        {
            bool Running = NexusServer.Running;

            LockedBanner.Visibility = NexusServer.HasPassword ? Visibility.Collapsed : Visibility.Visible; // read each time: the password is set on another page

            ShowOldScripts();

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

        // Says which connected accounts run an older Nexus.lua: files from before they updated themselves have to be replaced, and
        // a newer one that started without Account Control only has to run again
        private void ShowOldScripts()
        {
            bool Running = NexusServer.Running, Replace = true;
            List<string> Old = Running ? NexusServer.AccountsWithOldScript(false) : new List<string>();

            if (Running && Old.Count == 0)
            {
                Old = NexusServer.AccountsWithOldScript(true);
                Replace = false;
            }

            OldScriptBanner.Visibility = Old.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (Old.Count == 0) return;

            string Who = Old.Count == 1 ? $"{HiddenNames.Hide(Old[0])} runs" : $"{Old.Count} accounts run";

            OldScriptButton.Visibility = Replace ? Visibility.Visible : Visibility.Collapsed;
            OldScriptText.Text = Replace
                ? $"{Who} an older Nexus.lua. It still works, but newer functions are missing in it. Get the new file, put it in your executor's autoexec folder in place of the old one, and join again. From then on it updates itself."
                : $"{Who} an older Nexus.lua, from before Account Control was started or updated. It still works, and gets the newest one by itself when it joins a game again while Account Control is started.";
            OldScriptText.ToolTip = Old.Count == 1 ? null : HiddenNames.Hide(string.Join("\n", Old.Take(30))) + (Old.Count > 30 ? "\n..." : string.Empty);
        }

        private void StartStop_Click(object sender, RoutedEventArgs e)
        {
            if (NexusServer.Running) NexusServer.Stop();
            else { AccountManager.Resume(); NexusServer.Start(); } // the user wants it running again after a panic stop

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
            ShownStats = -1; // the Stats tab as well, the next time it looks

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

            SizeColumns();
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            int Total = Rows.Count, Selected = AccountsView.SelectedItems.Count;

            CountText.Text = $"{Total} account{(Total == 1 ? "" : "s")}" + (Selected > 1 ? $"  ·  {Selected} selected" : "");
            EmptyState.Visibility = Total == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private List<ControlledAccount> SelectedRows => AccountsView.SelectedItems.Cast<ControlledAccount>().ToList();

        private const string HideListKey = "HideAccountList"; // remembered for the next time

        private void HideList_Click(object sender, RoutedEventArgs e) => SetListHidden(true);

        private void ShowList_Click(object sender, RoutedEventArgs e) => SetListHidden(false);

        private void SetListHidden(bool Hidden)
        {
            AccountManager.AccountControl.Set(HideListKey, Hidden ? "true" : "false"); // not NexusServer.Set: that starts the auto close countdown over
            AccountManager.SaveSettings();
            ShowList(!Hidden);

            (Hidden ? ShowListButton : HideListButton).Focus(); // the one that was clicked is gone
        }

        // Hidden, the list keeps its ticks and its selection: commands still go to the same accounts.
        private void ShowList(bool Shown)
        {
            ListCaption.Visibility = ListCard.Visibility = Shown ? Visibility.Visible : Visibility.Collapsed;
            ShowListButton.Visibility = Shown ? Visibility.Collapsed : Visibility.Visible;

            ListColumn.MinWidth = Shown ? 280 : 0;
            ListColumn.Width = Shown ? new GridLength(4, GridUnitType.Star) : new GridLength(32);
            ListGap.Width = new GridLength(Shown ? 20 : 12);

            if (!Shown) return;

            UpdateLayout();
            SizeColumns(); // what the columns show may have changed meanwhile
        }

        private void AccountsView_SizeChanged(object sender, SizeChangedEventArgs e) => SizeColumns();

        // "In use by" is only there while accounts work together, and the Job ID takes what is left. With too little room for
        // more than its first letters it goes: it can still be copied from the menu.
        private void SizeColumns()
        {
            bool Together = Rows.Any(Each => Each.CanUseOthers || Each.Shared || Each.LockedBy != null);

            ShowColumn(InUseColumn, Together, 2);

            double Free = AccountsView.ActualWidth - Columns.Columns.Where(Each => Each != JobColumn).Sum(Each => Each.Width) - SystemParameters.VerticalScrollBarWidth - 14;

            if (AccountsView.ActualWidth == 0 || double.IsNaN(Free)) return; // not on screen yet, or a column fitted to its text by a double-click

            ShowColumn(JobColumn, Free >= 80, Columns.Columns.Count);

            if (Free >= 80) JobColumn.Width = Free;
        }

        private void ShowColumn(GridViewColumn Column, bool Wanted, int At)
        {
            if (Columns.Columns.Contains(Column) == Wanted) return;

            if (Wanted) Columns.Columns.Insert(At, Column);
            else Columns.Columns.Remove(Column);
        }

        // The columns share the width there is
        private void TeamView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged) FitTeamColumns();
        }

        private void FitTeamColumns()
        {
            GridViewColumnCollection Shown = ((GridView)TeamView.View).Columns;
            double Now = Shown.Sum(Each => Each.Width), Free = TeamView.ActualWidth - 16;

            if (Free > 100 && Now > 0) foreach (GridViewColumn Each in Shown) Each.Width *= Free / Now; // nothing while one is fitted to its text (NaN)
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

            CopyJobIdItem.IsEnabled = !string.IsNullOrEmpty((AccountsView.SelectedItem as ControlledAccount)?.InGameJobId);
            ReleaseLockItem.IsEnabled = SelectedRows.Exists(Each => Each.LockedBy != null);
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

        // One on each line, as on the Accounts page
        private void CopyUsername_Click(object sender, RoutedEventArgs e) => Ui.Copy(string.Join(Environment.NewLine, Rows.Where(AccountsView.SelectedItems.Contains).Select(Each => Each.Username)));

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

            int Added = NexusServer.AddAndStart(Picked); // the same as Add to Account Control on the Accounts page

            ShowStatus();

            if (Added == 0)
                MessageBox.Show(Picked.Count == 1 ? $"{AccountManager.DisplayName(Picked[0])} is already under Account Control." : "Those accounts are already under Account Control.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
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

            string Question = Picked.Count == 1 ? $"Remove {Picked[0].ShownName} from Account Control?" : $"Remove {Picked.Count} accounts from Account Control?";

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

            SelectionTitle.Text = !Any ? "No account selected" : Editing.Count == 1 ? First.ShownName : $"{Editing.Count} accounts selected";

            AccountSettings.IsEnabled = Any;
            AutoExecBox.IsEnabled = Any;
            ClearAutoExecButton.IsEnabled = Any;

            LoadedPlaceId = Any && First.PlaceId != 0 ? First.PlaceId.ToString(CultureInfo.InvariantCulture) : string.Empty;
            LoadedJobId = NexusServer.Drawable(Any ? First.JobId : null) ?? string.Empty; // a script can set it
            LoadedAutoExecute = (Any ? First.AutoExecute : null) ?? string.Empty;

            FillingBoxes = true;

            AutoRelaunchBox.IsChecked = !Any ? false : Editing.Exists(Each => Each.AutoRelaunch != First.AutoRelaunch) ? (bool?)null : First.AutoRelaunch;
            CanUseOthersBox.IsChecked = !Any ? false : Editing.Exists(Each => Each.CanUseOthers != First.CanUseOthers) ? (bool?)null : First.CanUseOthers;
            SharedBox.IsChecked = !Any ? false : Editing.Exists(Each => Each.Shared != First.Shared) ? (bool?)null : First.Shared;
            PlaceIdBox.Text = LoadedPlaceId;
            JobIdBox.Text = LoadedJobId;
            AutoExecBox.Text = LoadedAutoExecute;

            FillingBoxes = false;

            AutoExecTitle.Text = !Any ? "Select an account to edit its script."
                : Editing.Count == 1 ? $"{First.ShownName} runs this script each time it connects."
                : $"Showing {First.ShownName}'s script. Save applies it to all {Editing.Count} selected accounts.";

            ShowAutoExecState();
        }

        private void AutoRelaunch_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(AutoRelaunchBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.AutoRelaunch = Wanted;

            NexusServer.SaveAccounts();
        }

        // Turning either switch off takes effect within a couple of seconds: the server frees the locks it no longer allows.
        private void CanUseOthers_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(CanUseOthersBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.CanUseOthers = Wanted;

            NexusServer.SaveAccounts();
        }

        private void Shared_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(SharedBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.Shared = Wanted;

            NexusServer.SaveAccounts();
        }

        private void ReleaseLock_Click(object sender, RoutedEventArgs e)
        {
            List<ControlledAccount> Picked = SelectedRows;

            Task.Run(() => NexusServer.ForceRelease(Picked));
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

        #endregion

        #region Controls made by scripts

        // Scripts add and remove controls one at a time: the page takes in many of those at once
        private void Elements_Changed(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (ElementsPlanned) return;

            ElementsPlanned = true;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                ElementsPlanned = false;

                if (Listening) SyncElements();
            }));
        }

        // Takes away what is gone and adds what is new (that is always at the end). The others stay as they are: made again,
        // the box the user is typing in would lose what is typed, and an open list would close.
        private void SyncElements()
        {
            HashSet<NexusElement> Now = new HashSet<NexusElement>(NexusServer.Elements);

            ShownElements.RemoveAll(Each =>
            {
                if (Now.Contains(Each.Element)) return false;

                if (Each.Made?.Parent is Panel Row)
                {
                    Row.Children.Remove(Each.Made);

                    if (Row.Children.Count == 0)
                    {
                        ElementsHost.Children.Remove(Row);

                        if (Row == ElementRow) ElementRow = null;
                    }
                }

                return true;
            });

            if (RowsCameTogether())
            {
                foreach (Panel Row in ElementsHost.Children.OfType<Panel>()) Row.Children.Clear();

                ElementsHost.Children.Clear();
                ElementRow = null;
                ShownElements.Clear();
            }

            for (int i = ShownElements.Count; i < NexusServer.Elements.Count; i++)
                ShownElements.Add((NexusServer.Elements[i], AppendElement(NexusServer.Elements[i])));

            ElementsHint.Visibility = ElementsHost.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Whether two rows on the page have no new line between them any more
        private bool RowsCameTogether()
        {
            object Row = null;
            bool NewLine = false;

            foreach ((NexusElement Element, FrameworkElement Made) in ShownElements)
            {
                if (Element.Kind == CommandCreateElement.NewLine) NewLine = true;
                else if (Made != null)
                {
                    if (Row != null && Made.Parent != Row && !NewLine) return true;

                    Row = Made.Parent;
                    NewLine = false;
                }
            }

            return false;
        }

        private FrameworkElement AppendElement(NexusElement Element)
        {
            if (Element.Kind == CommandCreateElement.NewLine)
            {
                ElementRow = null; // whatever comes next starts a new row

                return null;
            }

            FrameworkElement Made = CreateElement(Element);

            if (Made == null) return null;

            int[] Edges = Element.Margin;

            if (Edges != null && Edges.Length == 4) Made.Margin = new Thickness(Edges[0], Edges[1], Edges[2], Edges[3]);

            if (ElementRow == null)
            {
                ElementRow = new WrapPanel();

                ElementsHost.Children.Add(ElementRow);
            }

            ElementRow.Children.Add(Made);

            return Made;
        }

        // Sizes come from scripts written for the old window, whose controls were smaller: they are treated as minimums so text is never clipped.
        private FrameworkElement CreateElement(NexusElement Element)
        {
            switch (Element.Kind)
            {
                case CommandCreateElement.CreateButton:
                    {
                        Button Made = new Button { Tag = Element, ContentTemplate = OptionTemplate(), MinWidth = Element.Width, MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        Made.SetBinding(ContentControl.ContentProperty, Shown(Element, nameof(NexusElement.Text)));
                        Made.Click += ElementButton_Click;

                        return Made;
                    }

                case CommandCreateElement.CreateTextBox:
                    {
                        TextBox Made = new TextBox { Width = Math.Max(40, Element.Width), MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        // What is typed is written back to the element, which is where a script's GetText reads it from.
                        Made.SetBinding(TextBox.TextProperty, new Binding(nameof(NexusElement.Typed)) { Source = Element, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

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

                        Made.SetBinding(ScriptValueProperty, new Binding(nameof(NexusElement.Text)) { Source = Element, Mode = BindingMode.OneWay });
                        Made.ValueChanged += ElementNumber_ValueChanged;

                        return Made;
                    }

                case CommandCreateElement.CreateLabel:
                    {
                        TextBlock Made = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

                        Made.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(NexusElement.Text)));

                        return Made;
                    }

                case CommandCreateElement.CreateToggle:
                    {
                        CheckBox Made = new CheckBox { MinWidth = Element.Width, VerticalAlignment = VerticalAlignment.Center };

                        // Text of its own: as plain content the _ in a username would be taken for a shortcut key and not shown
                        TextBlock Caption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };

                        Caption.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(NexusElement.Caption)));
                        Made.Content = Caption;
                        Made.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, Shown(Element, nameof(NexusElement.Caption))); // for screen readers
                        Made.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(NexusElement.IsOn)) { Source = Element, Mode = BindingMode.TwoWay });

                        return Made;
                    }

                case CommandCreateElement.CreateDropdown:
                    {
                        ComboBox Made = new ComboBox { MinWidth = Math.Max(120, Element.Width), MaxWidth = 340, ItemTemplate = OptionTemplate() };

                        Made.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(NexusElement.Options)) { Source = Element, Mode = BindingMode.OneWay });
                        Made.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, new Binding(nameof(NexusElement.Picked)) { Source = Element, Mode = BindingMode.TwoWay });

                        return UnderCaption(Element, Made, false);
                    }

                case CommandCreateElement.CreateSlider:
                    {
                        Slider Made = new Slider { Minimum = Element.Minimum, Maximum = Element.Maximum, SmallChange = Element.Step, LargeChange = Math.Max(Element.Step, (Element.Maximum - Element.Minimum) / 10), Width = Math.Max(160, Element.Width) };

                        Made.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(NexusElement.Number)) { Source = Element, Mode = BindingMode.TwoWay });

                        return UnderCaption(Element, Made, true);
                    }

                case CommandCreateElement.CreateProgress:
                    {
                        ProgressBar Made = new ProgressBar { Maximum = Element.Maximum, Width = Math.Max(160, Element.Width), Margin = new Thickness(0, 4, 0, 4) };

                        Made.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(NexusElement.Number)) { Source = Element, Mode = BindingMode.OneWay });

                        return UnderCaption(Element, Made, false);
                    }

                default: return null;
            }
        }

        // Hiding usernames was switched on or off: everything a script's control says is read again
        private static void ShowNamesAgain(FrameworkElement Made)
        {
            Made.GetBindingExpression(ContentControl.ContentProperty)?.UpdateTarget();
            Made.GetBindingExpression(TextBlock.TextProperty)?.UpdateTarget();

            if (Made is ComboBox List)
            {
                DataTemplate Same = List.ItemTemplate;

                List.ItemTemplate = null;
                List.ItemTemplate = Same;
            }

            if (Made is CheckBox { Content: FrameworkElement Says }) ShowNamesAgain(Says);

            if (Made is Panel Parts)
                foreach (FrameworkElement Part in Parts.Children.OfType<FrameworkElement>()) ShowNamesAgain(Part);
        }

        // Plain text. Without it a _ in the text of a button would make the letter after it (or Enter) a key that presses it
        private static DataTemplate OptionTemplate()
        {
            FrameworkElementFactory Text = new FrameworkElementFactory(typeof(TextBlock));

            Text.SetBinding(TextBlock.TextProperty, new Binding { Converter = HideNamesConverter.Instance });

            return new DataTemplate { VisualTree = Text };
        }

        private static Binding Shown(NexusElement Element, string Property) => new Binding(Property) { Source = Element, Mode = BindingMode.OneWay, Converter = HideNamesConverter.Instance };

        // A control with its text above it, and the value at the right when that is not to be seen on the control itself
        private static FrameworkElement UnderCaption(NexusElement Element, FrameworkElement Made, bool WithValue)
        {
            StackPanel Both = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel Above = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };

            if (WithValue)
            {
                TextBlock Value = new TextBlock { Margin = new Thickness(8, 0, 0, 0) };

                Value.SetBinding(TextBlock.TextProperty, new Binding(nameof(NexusElement.Text)) { Source = Element, Mode = BindingMode.OneWay });
                DockPanel.SetDock(Value, Dock.Right);
                Above.Children.Add(Value);
            }

            TextBlock Caption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };

            Caption.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(NexusElement.Caption)));
            Above.Children.Add(Caption);
            Both.Children.Add(Above);
            Both.Children.Add(Made);

            return Both;
        }

        // A script's new number for a number box. The box has no property of its own to bind to.
        private static readonly DependencyProperty ScriptValueProperty = DependencyProperty.RegisterAttached("ScriptValue", typeof(string), typeof(ControlPage), new PropertyMetadata(null, (Of, e) =>
        {
            if (Of is NumberBox Box && (string)e.NewValue != Box.Text && decimal.TryParse((string)e.NewValue, out decimal New)) Box.Value = Math.Clamp(New, Box.Minimum, Box.Maximum);
        }));

        private void ElementButton_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).Tag is NexusElement Element) Send($"ButtonClicked:{Element.Name}");
        }

        private void ElementNumber_ValueChanged(object sender, EventArgs e)
        {
            NumberBox Box = (NumberBox)sender;

            if (Box.Tag is NexusElement Element) Element.Typed = Box.Text;
        }

        #endregion

        #region Settings

        private void LoadSettings()
        {
            IniSection Settings = AccountManager.AccountControl;

            LoadingSettings = true;

            SaveOutputBox.IsChecked = Settings.Get<bool>("SaveOutput");
            ShowMessagesBox.IsChecked = Settings.Get<bool>("ShowAccountMessages");
            ScriptNotifyBox.IsChecked = NexusServer.ScriptNotifications;
            StartOnLaunchBox.IsChecked = Settings.Get<bool>("StartOnLaunch");
            ExternalBox.IsChecked = Settings.Get<bool>("AllowExternalConnections");
            InternetCheckBox.IsChecked = Settings.Get<bool>("InternetCheck");
            UsePresenceBox.IsChecked = Settings.Get<bool>("UsePresence");
            AutoMinimizeBox.IsChecked = Settings.Get<bool>("AutoMinimizeEnabled");
            AutoCloseBox.IsChecked = Settings.Get<bool>("AutoCloseEnabled");

            JoinTimeoutBox.Value = NexusServer.JoinTimeoutSeconds;
            LaunchRetriesBox.Value = NexusServer.LaunchRetries;
            LockGraceBox.Value = NexusServer.LockGraceSeconds;
            LaunchesPerMinuteBox.Value = NexusServer.LaunchesPerMinute;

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

        #region Teamwork

        /// <summary>A row of the Teamwork tab's account list.</summary>
        public sealed class TeamRow : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            private string _Role, _State, _Holder, _Held, _Left, _Pc;
            private bool _IsOnline, _Locked;

            public string Name { get; set; }
            public string Pc { get => _Pc; set => Set(ref _Pc, value, nameof(Pc)); }
            public string Role { get => _Role; set => Set(ref _Role, value, nameof(Role)); }
            public string State { get => _State; set => Set(ref _State, value, nameof(State)); }
            public string Holder { get => _Holder; set => Set(ref _Holder, value, nameof(Holder)); }
            public string Held { get => _Held; set => Set(ref _Held, value, nameof(Held)); }
            public string Left { get => _Left; set => Set(ref _Left, value, nameof(Left)); }
            public bool IsOnline { get => _IsOnline; set { if (_IsOnline != value) { _IsOnline = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsOnline))); } } }
            public bool Locked { get => _Locked; set { if (_Locked != value) { _Locked = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Locked))); } } }

            private void Set(ref string Field, string Value, string Property)
            {
                if (Field == Value) return;

                Field = Value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(Property));
            }
        }

        /// <summary>A row of the Teamwork tab's waiting line.</summary>
        public sealed class LineRow : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            private int _Position;
            private string _Waited;

            public string Owner { get; set; }
            public string Ticket { get; set; }
            public string For { get; set; }
            public string Kind { get; set; }
            public int Position { get => _Position; set { if (_Position != value) { _Position = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Position))); } } }
            public string Waited { get => _Waited; set { if (_Waited != value) { _Waited = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Waited))); } } }
        }

        // The server reports changes from any thread, sometimes many at once; one refresh covers a burst of them.
        private void QueueTeam()
        {
            if (Interlocked.Exchange(ref TeamPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref TeamPending, 0);

                RefreshTeam();
            });
        }

        private void RefreshTeam()
        {
            if (!Listening) return;

            NexusServer.HiveSnapshot(out List<HiveAccountInfo> Team, out List<HiveLineInfo> Waiting);

            // Accounts: same order as the server's list, rows kept by name
            for (int i = TeamRows.Count - 1; i >= 0; i--)
                if (!Team.Exists(Each => Each.Name == TeamRows[i].Name))
                    TeamRows.RemoveAt(i);

            for (int i = 0; i < Team.Count; i++)
            {
                HiveAccountInfo Info = Team[i];
                int At = -1;

                for (int j = 0; j < TeamRows.Count; j++)
                    if (TeamRows[j].Name == Info.Name) { At = j; break; }

                if (At < 0) TeamRows.Insert(Math.Min(i, TeamRows.Count), new TeamRow { Name = Info.Name });
                else if (At != i && i < TeamRows.Count) TeamRows.Move(At, i);

                TeamRow Row = TeamRows[Math.Min(i, TeamRows.Count - 1)];

                Row.Pc = Info.Pc.Length > 0 ? Info.Pc : "This PC";
                Row.Role = Info.Role;
                Row.State = Info.State;
                Row.Holder = Info.Holder;
                Row.Held = Info.Held;
                Row.Left = Info.Left;
                Row.IsOnline = Info.Online;
                Row.Locked = Info.Locked;
            }

            // The line: rows kept by who is waiting and for which request
            for (int i = LineRows.Count - 1; i >= 0; i--)
                if (!Waiting.Exists(Each => Each.Owner == LineRows[i].Owner && Each.Ticket == LineRows[i].Ticket))
                    LineRows.RemoveAt(i);

            for (int i = 0; i < Waiting.Count; i++)
            {
                HiveLineInfo Info = Waiting[i];
                int At = -1;

                for (int j = 0; j < LineRows.Count; j++)
                    if (LineRows[j].Owner == Info.Owner && LineRows[j].Ticket == Info.Ticket) { At = j; break; }

                if (At < 0) LineRows.Insert(Math.Min(i, LineRows.Count), new LineRow { Owner = Info.Owner, Ticket = Info.Ticket, For = Info.For, Kind = Info.Kind });
                else if (At != i && i < LineRows.Count) LineRows.Move(At, i);

                LineRow Row = LineRows[Math.Min(i, LineRows.Count - 1)];

                Row.Position = Info.Position;
                Row.Waited = Info.Waited;
            }

            TeamRole Part = TeamLink.Role;
            string Pcs = Part == TeamRole.None ? "" : Part == TeamRole.Member
                ? (TeamLink.IsConnected ? $"This PC is part of the team of {TeamLink.MainName}. Who holds what, and who is waiting, is shown there." : TeamLink.Problem ?? $"This PC is part of the team of {TeamLink.MainName}, which is not connected.")
                : TeamLink.Problem is string Why ? $"This is the main PC of a team, but the others cannot connect. {Why}"
                : TeamLink.Pcs() is { Count: > 0 } Others ? $"This is the main PC of a team. {Others.Count(Each => Each.Connected)} of {Others.Count} other PC{(Others.Count == 1 ? " is" : "s are")} connected." : "This is the main PC of a team that no other PC has joined yet.";

            PcsText.Text = Pcs;
            PcsText.Visibility = Pcs.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            ShowTeamColumn(PcColumn, 1, Team.Exists(Each => Each.Pc.Length > 0));
            ShowTeamColumn(LeftColumn, int.MaxValue, TeamRows.Any(Each => !string.IsNullOrEmpty(Each.Left)));

            TeamHint.Visibility = TeamRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LineHint.Visibility = LineRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TeamView.Visibility = TeamRows.Count == 0 ? Visibility.Hidden : Visibility.Visible; // the hint would be drawn over the header
            LineView.Visibility = LineRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            (int Values, long Bytes) = NexusServer.Shared.Size;
            (int Waiting, int Taken, int Later) Jobs = NexusServer.JobTotals();
            bool AnyJobs = Jobs.Waiting + Jobs.Taken + Jobs.Later > 0;

            SharedText.Text = Values == 0 ? "Shared memory: empty" : $"Shared memory: {Values:N0} value{(Values == 1 ? "" : "s")}, {Math.Max(1, Bytes / 1024):N0} KB";
            JobsText.Text = !AnyJobs ? "Jobs: none" : $"Jobs: {Jobs.Waiting:N0} waiting, {Jobs.Taken:N0} being done{(Jobs.Later > 0 ? $", {Jobs.Later:N0} later" : "")}";
            ClearSharedButton.IsEnabled = Values > 0;
            ClearJobsButton.IsEnabled = AnyJobs;
        }

        // Columns that would be empty take no room
        private void ShowTeamColumn(GridViewColumn Which, int At, bool Wanted)
        {
            GridViewColumnCollection Shown = ((GridView)TeamView.View).Columns;

            if (Shown.Contains(Which) == Wanted) return;

            if (Wanted) Shown.Insert(Math.Min(At, Shown.Count), Which);
            else Shown.Remove(Which);

            FitTeamColumns();
        }

        private void Pcs_Click(object sender, RoutedEventArgs e)
        {
            new TeamDialog { Owner = Window.GetWindow(this) }.ShowDialog();
            RefreshTeam();
        }

        private void ClearShared_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Forget every value in the shared memory? Scripts that are running lose what they keep there.", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Task.Run(NexusServer.ClearShared);
        }

        private void ClearJobs_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Forget every job, also those that are being done?", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Task.Run(() => NexusServer.ClearJobs());
        }

        private void TeamView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            List<TeamRow> Picked = TeamView.SelectedItems.Cast<TeamRow>().ToList();

            if (Picked.Count == 0) { e.Handled = true; return; } // nothing to act on

            TeamReleaseItem.IsEnabled = Picked.Exists(Each => Each.Locked);
        }

        private void TeamRelease_Click(object sender, RoutedEventArgs e)
        {
            List<ControlledAccount> Picked = TeamView.SelectedItems.Cast<TeamRow>().Select(Each => NexusServer.FindInTeam(Each.Name)).Where(Each => Each != null).ToList();

            Task.Run(() => NexusServer.ForceRelease(Picked));
        }

        private void LineView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (LineView.SelectedItems.Count == 0) e.Handled = true; // nothing to act on
        }

        private void LineRemove_Click(object sender, RoutedEventArgs e)
        {
            List<LineRow> Picked = LineView.SelectedItems.Cast<LineRow>().ToList();

            Task.Run(() =>
            {
                foreach (LineRow Each in Picked) NexusServer.RemoveFromLine(Each.Owner, Each.Ticket);
            });
        }

        private void Announce_Click(object sender, RoutedEventArgs e) => Announce();

        private void AnnounceBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            Announce();

            e.Handled = true;
        }

        // Sends what was typed to the ticked accounts as a message from Account Control. It is text for their scripts, never code.
        private void Announce()
        {
            string Text = AnnounceBox.Text;

            if (string.IsNullOrWhiteSpace(Text)) return;

            List<ControlledAccount> Ticked = Rows.Where(Each => Each.IsChecked).ToList();

            AnnounceState.Visibility = Visibility.Visible; // from now on there is something to say

            if (!NexusServer.Running) { AnnounceState.Text = "Account Control is stopped, so nothing was sent."; return; }
            if (Ticked.Count == 0) { AnnounceState.Text = "No account is ticked, so nothing was sent. Tick accounts in the list on the left."; return; }

            int Sent = NexusServer.Announce(Text, Ticked);

            AnnounceState.Text = Sent == 0 ? "None of the ticked accounts is connected, so nothing was sent."
                : $"Sent to {Sent} of {Ticked.Count} ticked account{(Ticked.Count == 1 ? "" : "s")} at {DateTime.Now:HH:mm:ss}.";

            if (Sent > 0) AnnounceBox.Clear();
        }

        private ScrollViewer FindActivityScroller() => ActivityScroller ?? (ActivityScroller = Ui.Descendants<ScrollViewer>(ActivityList).FirstOrDefault());

        private void Activity_Changed(object sender, NotifyCollectionChangedEventArgs e)
        {
            ShowActivityHint();

            if (e.Action != NotifyCollectionChangedAction.Add) return;

            ScrollViewer Scroller = FindActivityScroller(); // null until the Teamwork tab has been opened

            // Follow new lines only while the view is already at the bottom, so reading older lines is not interrupted. The
            // scrolling waits until the list itself has taken the new line in: this runs while the collection is still changing.
            if (Scroller != null && Scroller.VerticalOffset >= Scroller.ScrollableHeight - 24)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Scroller.ScrollToEnd));
        }

        private void ShowActivityHint() => ActivityHint.Visibility = NexusServer.Activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ClearActivity_Click(object sender, RoutedEventArgs e) => NexusServer.Activity.Clear();

        private void CopyActivity_Click(object sender, RoutedEventArgs e) => Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, NexusServer.Activity)));

        private void CopyActivityLines_Click(object sender, RoutedEventArgs e)
        {
            List<string> Picked = ActivityList.SelectedItems.Cast<string>().ToList();

            if (Picked.Count == 0) return;

            Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, NexusServer.Activity.Where(Picked.Contains)))); // in the order shown, not the order clicked
        }

        #endregion

        #region Nexus.lua and its guide

        private void NexusDownload_Click(object sender, RoutedEventArgs e)
        {
            string Target = System.IO.Path.Combine(Program.DataFolder, "Nexus.lua");

            if (!NexusServer.HasPassword)
            {
                MessageBox.Show("Account Control is locked with the web server password. Set one (at least 6 characters) on the Settings page under Web server, then click \"Get Nexus.lua\" again.\n\nUntil then, every Roblox client is refused.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                File.WriteAllText(Target, NexusServer.ScriptFile);

                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Target}\"") { UseShellExecute = false })?.Dispose();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save Nexus.lua: {x.Message}");

                MessageBox.Show($"Nexus.lua could not be saved to {Target}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // The guide that ships inside this version, as a page in the browser. It is written next to the app each time, so it is never out of date.
        private void NexusDocs_Click(object sender, RoutedEventArgs e)
        {
            string Target = System.IO.Path.Combine(Program.DataFolder, "NexusDocs.html");

            try
            {
                File.WriteAllText(Target, NexusDocsPage.Build(Properties.Resources.NexusDocs), Encoding.UTF8);

                Utilities.OpenUrl(Target);
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save the documentation: {x.Message}");

                MessageBox.Show($"The documentation could not be saved to {Target}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        #endregion
    }
}
