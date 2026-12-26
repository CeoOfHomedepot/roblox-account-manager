using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Hive;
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
    /// Account Control ("Hive"): the accounts whose Roblox clients are driven through Hive.lua, and the commands, scripts,
    /// output and settings for them. The server itself is <see cref="HiveServer"/> and keeps running while this page is closed;
    /// the page only listens to it while it is on screen.
    /// </summary>
    public partial class ControlPage : UserControl
    {
        private const string DefaultScript =
            "print(\"Hello World\")\n" +
            "\n" +
            "-- This box does not run anything on its own. Execute hands the script to the accounts that are ticked in the list,\n" +
            "-- and the script tool in each account's Roblox runs it there. That works once Hive.lua has connected the account:\n" +
            "-- the Settings tab has the file and says where to put it.\n";

        // A number box a script creates has no range, but stepping must not overflow.
        private const decimal ElementLimit = HiveElement.MaxNumber;

        private readonly ObservableCollection<ControlledAccount> Rows = new ObservableCollection<ControlledAccount>();

        // The accounts the settings boxes were last filled from. Edits are applied to these, so an edit that is committed
        // while the selection is already moving on still lands on the accounts it was typed for.
        private readonly List<ControlledAccount> Editing = new List<ControlledAccount>();
        private string LoadedPlaceId = string.Empty, LoadedJobId = string.Empty, LoadedAutoExecute = string.Empty;

        private WrapPanel ElementRow;
        private readonly List<(HiveElement Element, FrameworkElement Made)> ShownElements = new List<(HiveElement, FrameworkElement)>(); // Made: null for a new line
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
            string Wanted = Environment.GetCommandLineArgs().SkipWhile(Each => !Each.Equals("-tab", StringComparison.OrdinalIgnoreCase)).ElementAtOrDefault(1)?.Replace(" ", string.Empty);

            if (Wanted == null) return;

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

            HiveServer.EnsureLoaded();

            HiveServer.AccountsChanged += QueueRefresh;
            HiveServer.RunningChanged += QueueStatus;
            HiveServer.OldScriptsChanged += QueueStatus;
            HiveServer.Output.CollectionChanged += Output_Changed;
            HiveServer.Elements.CollectionChanged += Elements_Changed;
            HiveServer.HiveChanged += QueueTeam;
            HiveServer.Activity.CollectionChanged += Activity_Changed;

            OutputList.ItemsSource = HiveServer.Output; // only bound while the page is shown, so a hidden page does no work per logged line
            ActivityList.ItemsSource = HiveServer.Activity;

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

            HiveServer.AccountsChanged -= QueueRefresh;
            HiveServer.RunningChanged -= QueueStatus;
            HiveServer.OldScriptsChanged -= QueueStatus;
            HiveServer.Output.CollectionChanged -= Output_Changed;
            HiveServer.Elements.CollectionChanged -= Elements_Changed;
            HiveServer.HiveChanged -= QueueTeam;
            HiveServer.Activity.CollectionChanged -= Activity_Changed;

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
            bool Running = HiveServer.Running;

            LockedBanner.Visibility = HiveServer.HasPassword ? Visibility.Collapsed : Visibility.Visible; // read each time: the password is set on another page

            ShowOldScripts();

            StatusDot.SetResourceReference(Shape.FillProperty, Running ? "SystemFillColorSuccessBrush" : "TextFillColorDisabledBrush");
            StartStopButton.Content = Running ? "Stop" : "Start";

            if (!Running)
            {
                StatusText.Text = "Stopped";
                return;
            }

            bool Stale = HiveServer.ListeningPort != HiveServer.Port || HiveServer.ListeningExternally != AccountManager.AccountControl.Get<bool>("AllowExternalConnections");

            StatusText.Text = $"Listening on port {HiveServer.ListeningPort} ({(HiveServer.ListeningExternally ? "any device" : "this PC only")})" +
                (Stale ? "  ·  stop and start to apply the new settings" : string.Empty);
        }

        // Says which connected accounts run an older Hive.lua: files from before they updated themselves have to be replaced, and
        // a newer one that started without Account Control only has to run again
        private void ShowOldScripts()
        {
            bool Running = HiveServer.Running, Replace = true;
            List<string> Old = Running ? HiveServer.AccountsWithOldScript(false) : new List<string>();

            if (Running && Old.Count == 0)
            {
                Old = HiveServer.AccountsWithOldScript(true);
                Replace = false;
            }

            OldScriptBanner.Visibility = Old.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (Old.Count == 0) return;

            string Who = Old.Count == 1 ? $"{HiddenNames.Hide(Old[0])} runs" : $"{Old.Count} accounts run";

            OldScriptButton.Visibility = Replace ? Visibility.Visible : Visibility.Collapsed;
            OldScriptText.Text = Replace
                ? $"{Who} an older Hive.lua. It still works, but newer functions are missing in it. Get the new file, put it in your executor's autoexec folder in place of the old one, and join again. From then on it updates itself."
                : $"{Who} an older Hive.lua, from before Account Control was started or updated. It still works, and gets the newest one by itself when it joins a game again while Account Control is started.";
            OldScriptText.ToolTip = Old.Count == 1 ? null : HiddenNames.Hide(string.Join("\n", Old.Take(30))) + (Old.Count > 30 ? "\n..." : string.Empty);
        }

        private void StartStop_Click(object sender, RoutedEventArgs e)
        {
            if (HiveServer.Running) HiveServer.Stop();
            else { AccountManager.Resume(); HiveServer.Start(); } // the user wants it running again after a panic stop

            ShowStatus();
        }

        // Only puts it in the queue of each client, and in the order of the clicks
        private static void Send(string Message) => HiveServer.Broadcast(Message);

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

            lock (HiveServer.Accounts) Current = HiveServer.Accounts.ToArray();

            HashSet<ControlledAccount> Wanted = new HashSet<ControlledAccount>(Current);

            foreach (ControlledAccount Gone in Rows.Where(Each => !Wanted.Contains(Each)).ToList()) Rows.Remove(Gone);

            int Place = 0;

            foreach (ControlledAccount Each in Current)
            {
                if (Rows.ElementAtOrDefault(Place) != Each)
                {
                    int Was = Rows.IndexOf(Each);

                    if (Was < 0) Rows.Insert(Place, Each);
                    else Rows.Move(Was, Place);
                }

                Place++;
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
            HiveServer.Set(HideListKey, Hidden ? "true" : "false");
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
            if (AccountsView.SelectedItem is ControlledAccount Picked && !string.IsNullOrEmpty(Picked.InGameJobId)) Ui.Copy(Picked.InGameJobId);
        }

        private void AddSelected_Click(object sender, RoutedEventArgs e)
        {
            List<Account> Picked = AccountManager.PickedAccounts.ToList();

            if (Picked.Count == 0)
            {
                MessageBox.Show("Select the accounts on the Accounts page first, then come back and press this again.\n\nRight-clicking them there and choosing Add to Account Control does the same.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            int Added = HiveServer.AddAndStart(Picked); // the same as Add to Account Control on the Accounts page

            ShowStatus();

            if (Added == 0)
                MessageBox.Show(Picked.Count == 1 ? $"{AccountManager.DisplayName(Picked[0])} is already under Account Control." : "Those accounts are already under Account Control.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (AccountsView.SelectedItem != null) RemoveSelected();
            else MessageBox.Show("Select an account in the list first.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void RemoveSelected()
        {
            List<ControlledAccount> Picked = SelectedRows;

            if (Picked.Count == 0) return;

            string Which = Picked.Count == 1 ? Picked[0].ShownName : $"{Picked.Count} accounts";

            if (MessageBox.Show($"Remove {Which} from Account Control?", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Editing.Clear(); // the selection changes with this, and what is typed in the boxes must not be saved for them

            HiveServer.RemoveAccounts(Picked);
        }

        #endregion

        #region Settings of the selected accounts

        // Fills everything that is about the selected accounts
        private void ShowSelection()
        {
            Editing.Clear();
            Editing.AddRange(SelectedRows);

            ControlledAccount First = Editing.FirstOrDefault();
            bool Any = First != null;

            SelectionTitle.Text = !Any ? "No account selected" : Editing.Count == 1 ? First.ShownName : $"{Editing.Count} accounts selected";
            AccountSettings.IsEnabled = AutoExecBox.IsEnabled = ClearAutoExecButton.IsEnabled = Any;

            FillingBoxes = true;

            try
            {
                PlaceIdBox.Text = PlaceText(First?.RelaunchPlace ?? 0);
                JobIdBox.Text = HiveServer.Drawable(First?.RelaunchJob) ?? string.Empty; // a script can set it to a text that WPF takes forever to draw
                AutoExecBox.Text = First?.AutoExecute ?? string.Empty;

                // As the boxes give them back, so that only what the user does makes a difference
                LoadedPlaceId = PlaceIdBox.Text;
                LoadedJobId = JobIdBox.Text.Trim();
                LoadedAutoExecute = AutoExecBox.Text;

                AutoRelaunchBox.IsChecked = Common(Each => Each.AutoRelaunch);
                CanUseOthersBox.IsChecked = Common(Each => Each.CanUseOthers);
                SharedBox.IsChecked = Common(Each => Each.Shared);
            }
            finally { FillingBoxes = false; }

            AutoExecTitle.Text = !Any ? "Select an account to edit its script."
                : Editing.Count == 1 ? $"{First.ShownName} runs this script each time it connects."
                : $"Showing {First.ShownName}'s script. Save applies it to all {Editing.Count} selected accounts.";

            ShowAutoExecState();
        }

        private static string PlaceText(long PlaceId) => PlaceId == 0 ? string.Empty : PlaceId.ToString(CultureInfo.InvariantCulture);

        // What all selected accounts have set, null when they differ, off without any
        private bool? Common(Func<ControlledAccount, bool> Setting)
        {
            bool First = Editing.Count > 0 && Setting(Editing[0]);

            return Editing.TrueForAll(Each => Setting(Each) == First) ? First : null;
        }

        private void AutoRelaunch_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(AutoRelaunchBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.AutoRelaunch = Wanted;

            HiveServer.SaveList();
        }

        // Turning either switch off takes effect within a couple of seconds: the server frees the locks it no longer allows.
        private void CanUseOthers_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(CanUseOthersBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.CanUseOthers = Wanted;

            HiveServer.SaveList();
        }

        private void Shared_Click(object sender, RoutedEventArgs e)
        {
            if (Editing.Count == 0 || !(SharedBox.IsChecked is bool Wanted)) return;

            foreach (ControlledAccount Each in Editing) Each.Shared = Wanted;

            HiveServer.SaveList();
        }

        private void ReleaseLock_Click(object sender, RoutedEventArgs e)
        {
            List<ControlledAccount> Picked = SelectedRows;

            Task.Run(() => HiveServer.ForceRelease(Picked));
        }

        private void PlaceJob_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitPlaceAndJob();

        private void PlaceJob_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            CommitPlaceAndJob();
            ((TextBox)sender).SelectAll();

            e.Handled = true;
        }

        // Only a box that was changed counts: several accounts can have different values, and only the first one's are shown
        private void CommitPlaceAndJob()
        {
            if (Editing.Count == 0) return;

            string Place = PlaceIdBox.Text.Trim(), Job = JobIdBox.Text.Trim();
            bool Changed = false;

            if (Place != LoadedPlaceId)
            {
                long Wanted = 0;

                if (Place.Length == 0 || long.TryParse(Place, NumberStyles.None, CultureInfo.InvariantCulture, out Wanted))
                {
                    foreach (ControlledAccount Each in Editing) Each.RelaunchPlace = Wanted;

                    LoadedPlaceId = PlaceText(Wanted);
                    Changed = true;
                }

                PlaceIdBox.Text = LoadedPlaceId; // the old one again when it was no whole number
            }

            if (Job != LoadedJobId)
            {
                foreach (ControlledAccount Each in Editing) Each.RelaunchJob = Job;

                LoadedJobId = Job;
                Changed = true;
            }

            if (Changed) HiveServer.SaveList();
        }

        private void AutoExecBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (IsInitialized && !FillingBoxes) ShowAutoExecState();
        }

        private void AutoExecBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitAutoExecute(false);

        private void SaveAutoExec_Click(object sender, RoutedEventArgs e) => CommitAutoExecute(true);

        private void ClearAutoExec_Click(object sender, RoutedEventArgs e)
        {
            AutoExecBox.Clear();

            CommitAutoExecute(false);
        }

        // One account's script is saved when the box is left. With several selected it would replace scripts that are not even shown:
        // that takes the Save button (Asked) and a yes.
        private void CommitAutoExecute(bool Asked)
        {
            string Script = AutoExecBox.Text;

            if (Editing.Count == 0 || Script == LoadedAutoExecute) return;

            if (Editing.Count > 1 && (!Asked || MessageBox.Show($"Apply this script to {Editing.Count} accounts? It replaces the script that each of them has now.", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)) return;

            foreach (ControlledAccount Each in Editing) Each.AutoExecute = Script;

            LoadedAutoExecute = Script;

            HiveServer.SaveList();
            ShowAutoExecState();
        }

        private void ShowAutoExecState()
        {
            bool Unsaved = Editing.Count > 0 && AutoExecBox.Text != LoadedAutoExecute;

            AutoExecState.Text = Unsaved ? "Not saved" : Editing.Count > 0 ? "Saved" : string.Empty;
            SaveAutoExecButton.IsEnabled = Unsaved;
        }

        #endregion

        #region Commands and scripts

        private void SendCommand_Click(object sender, RoutedEventArgs e) => Send(CommandBox.Text);

        private void CommandBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;

            Send(CommandBox.Text); // it stays in the box, to be sent again

            e.Handled = true;
        }

        private void Execute_Click(object sender, RoutedEventArgs e) => Send("execute " + ScriptBox.Text);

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
            HashSet<HiveElement> Now = new HashSet<HiveElement>(HiveServer.Elements);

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

            for (int i = ShownElements.Count; i < HiveServer.Elements.Count; i++)
                ShownElements.Add((HiveServer.Elements[i], AppendElement(HiveServer.Elements[i])));

            ElementsHint.Visibility = ElementsHost.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Whether two rows on the page have no new line between them any more
        private bool RowsCameTogether()
        {
            object Row = null;
            bool NewLine = false;

            foreach ((HiveElement Element, FrameworkElement Made) in ShownElements)
            {
                if (Element.Kind == ControlKind.NewLine) NewLine = true;
                else if (Made != null)
                {
                    if (Row != null && Made.Parent != Row && !NewLine) return true;

                    Row = Made.Parent;
                    NewLine = false;
                }
            }

            return false;
        }

        private FrameworkElement AppendElement(HiveElement Element)
        {
            if (Element.Kind == ControlKind.NewLine)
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
        private FrameworkElement CreateElement(HiveElement Element)
        {
            switch (Element.Kind)
            {
                case ControlKind.Button:
                    {
                        Button Made = new Button { Tag = Element, ContentTemplate = OptionTemplate(), MinWidth = Element.Width, MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        Made.SetBinding(ContentControl.ContentProperty, Shown(Element, nameof(HiveElement.Text)));
                        Made.Click += ElementButton_Click;

                        return Made;
                    }

                case ControlKind.TextBox:
                    {
                        TextBox Made = new TextBox { Width = Math.Max(40, Element.Width), MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        // At each change: this is where GetText reads it, and how the script hears of it
                        Made.SetBinding(TextBox.TextProperty, new Binding(nameof(HiveElement.Typed)) { Source = Element, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

                        return Made;
                    }

                case ControlKind.NumberBox:
                    {
                        NumberBox Made = new NumberBox { Tag = Element, Width = Math.Max(72, Element.Width), MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center, Minimum = -ElementLimit, Maximum = ElementLimit, Decimals = Element.Decimals, Increment = Element.Increment };

                        if (decimal.TryParse(Element.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal Start)) Made.Value = Start;

                        Element.Text = Made.Text; // as the box writes it, or that would count as a change by the user

                        Made.SetBinding(ScriptValueProperty, new Binding(nameof(HiveElement.Text)) { Source = Element, Mode = BindingMode.OneWay });
                        Made.ValueChanged += ElementNumber_ValueChanged; // last: what is set above is not the user's doing

                        return Made;
                    }

                case ControlKind.Label:
                    {
                        TextBlock Made = new TextBlock { MinWidth = Element.Width, MinHeight = Element.Height, VerticalAlignment = VerticalAlignment.Center };

                        Made.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(HiveElement.Text)));

                        return Made;
                    }

                case ControlKind.Toggle:
                    {
                        CheckBox Made = new CheckBox { MinWidth = Element.Width, VerticalAlignment = VerticalAlignment.Center };

                        // Text of its own: as plain content the _ in a username would be taken for a shortcut key and not shown
                        TextBlock Caption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };

                        Caption.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(HiveElement.Caption)));
                        Made.Content = Caption;
                        Made.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, Shown(Element, nameof(HiveElement.Caption))); // for screen readers
                        Made.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(HiveElement.IsOn)) { Source = Element, Mode = BindingMode.TwoWay });

                        return Made;
                    }

                case ControlKind.Dropdown:
                    {
                        ComboBox Made = new ComboBox { MinWidth = Math.Max(120, Element.Width), MaxWidth = 340, ItemTemplate = OptionTemplate() };

                        Made.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(HiveElement.Options)) { Source = Element, Mode = BindingMode.OneWay });
                        Made.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, new Binding(nameof(HiveElement.Picked)) { Source = Element, Mode = BindingMode.TwoWay });

                        return UnderCaption(Element, Made, false);
                    }

                case ControlKind.Slider:
                    {
                        Slider Made = new Slider { Minimum = Element.Minimum, Maximum = Element.Maximum, SmallChange = Element.Step, LargeChange = Math.Max(Element.Step, (Element.Maximum - Element.Minimum) / 10), Width = Math.Max(160, Element.Width) };

                        Made.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(HiveElement.Number)) { Source = Element, Mode = BindingMode.TwoWay });

                        return UnderCaption(Element, Made, true);
                    }

                case ControlKind.Progress:
                    {
                        ProgressBar Made = new ProgressBar { Maximum = Element.Maximum, Width = Math.Max(160, Element.Width), Margin = new Thickness(0, 4, 0, 4) };

                        Made.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(HiveElement.Number)) { Source = Element, Mode = BindingMode.OneWay });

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
        private static DataTemplate NameTemplate; // one for all of them: a template can be shared

        private static DataTemplate OptionTemplate() => NameTemplate ??= MakeOptionTemplate();

        private static DataTemplate MakeOptionTemplate()
        {
            FrameworkElementFactory Text = new FrameworkElementFactory(typeof(TextBlock));

            Text.SetBinding(TextBlock.TextProperty, new Binding { Converter = HideNamesConverter.Instance });

            DataTemplate Made = new DataTemplate { VisualTree = Text };

            Made.Seal();

            return Made;
        }

        private static Binding Shown(HiveElement Element, string Property) => new Binding(Property) { Source = Element, Mode = BindingMode.OneWay, Converter = HideNamesConverter.Instance };

        // A control with its text above it, and the value at the right when that is not to be seen on the control itself
        private static FrameworkElement UnderCaption(HiveElement Element, FrameworkElement Made, bool WithValue)
        {
            StackPanel Both = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel Above = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };

            if (WithValue)
            {
                TextBlock Value = new TextBlock { Margin = new Thickness(8, 0, 0, 0) };

                Value.SetBinding(TextBlock.TextProperty, new Binding(nameof(HiveElement.Text)) { Source = Element, Mode = BindingMode.OneWay });
                DockPanel.SetDock(Value, Dock.Right);
                Above.Children.Add(Value);
            }

            TextBlock Caption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };

            Caption.SetBinding(TextBlock.TextProperty, Shown(Element, nameof(HiveElement.Caption)));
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

        // To the ticked accounts, like a command
        private void ElementButton_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).Tag is HiveElement Element) Send("ButtonClicked:" + Element.Id);
        }

        private void ElementNumber_ValueChanged(object sender, EventArgs e)
        {
            NumberBox Box = (NumberBox)sender;

            if (Box.Tag is HiveElement Element) Element.Typed = Box.Text;
        }

        #endregion

        #region Settings

        private void LoadSettings()
        {
            SettingsGroup Saved = AccountManager.AccountControl;

            LoadingSettings = true;

            try
            {
                foreach (CheckBox Box in new[] { SaveOutputBox, ShowMessagesBox, StartOnLaunchBox, ExternalBox, InternetCheckBox, UsePresenceBox, AutoMinimizeBox, AutoCloseBox })
                    Box.IsChecked = Saved.Get<bool>((string)Box.Tag);

                ScriptNotifyBox.IsChecked = HiveServer.ScriptNotifications; // on until it is turned off

                // As the server uses them: within their limits
                PortBox.Value = HiveServer.Port;
                RelaunchDelayBox.Value = HiveServer.RelaunchDelay;
                LauncherDelayBox.Value = HiveServer.LauncherDelay;
                JoinTimeoutBox.Value = HiveServer.JoinTimeoutSeconds;
                LaunchRetriesBox.Value = HiveServer.LaunchRetries;
                LockGraceBox.Value = HiveServer.LockGraceSeconds;
                LaunchesPerMinuteBox.Value = HiveServer.LaunchesPerMinute;
                AutoMinimizeIntervalBox.Value = HiveServer.AutoMinimizeInterval;
                AutoCloseIntervalBox.Value = HiveServer.AutoCloseInterval;
                MaxInstancesBox.Value = HiveServer.MaxInstances;
                AutoCloseTypeBox.SelectedIndex = HiveServer.AutoCloseType;
            }
            finally { LoadingSettings = false; }
        }

        // Every check box here carries its setting's name in Tag.
        private void Setting_Click(object sender, RoutedEventArgs e)
        {
            CheckBox Box = (CheckBox)sender;

            HiveServer.Set((string)Box.Tag, Box.IsChecked == true ? "true" : "false");

            ShowStatus();
        }

        // So does every number box.
        private void Number_ValueChanged(object sender, EventArgs e)
        {
            if (LoadingSettings || !IsInitialized) return;

            NumberBox Box = (NumberBox)sender;

            HiveServer.Set((string)Box.Tag, ((int)Box.Value).ToString(CultureInfo.InvariantCulture));

            ShowStatus();
        }

        private void AutoCloseType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LoadingSettings || !IsInitialized || AutoCloseTypeBox.SelectedIndex < 0) return;

            HiveServer.Set("AutoCloseType", AutoCloseTypeBox.SelectedIndex.ToString(CultureInfo.InvariantCulture));
        }

        private void MinimizeRoblox_Click(object sender, RoutedEventArgs e) => Task.Run(HiveServer.MinimizeRoblox);

        private void CloseRoblox_Click(object sender, RoutedEventArgs e) => Task.Run(HiveServer.CloseRoblox);

        #endregion

        #region Teamwork

        /// <summary>A row of the Teamwork tab's account list.</summary>
        public sealed class TeamRow : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            private string _Role, _State, _Holder, _Held, _Left, _Pc;
            private bool _IsOnline, _Locked;

            public string Who { get; set; }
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

                if (Listening) SizeColumns(); // "In use by" may have to come or go
                if (Tabs.SelectedItem == TeamworkTab) RefreshTeam(); // opening the tab does it too
            });
        }

        private void RefreshTeam()
        {
            if (!Listening) return;

            HiveServer.HiveSnapshot(out List<HiveAccountInfo> Team, out List<HiveLineInfo> Waiting);

            // Accounts: same order as the server's list, rows kept by name
            foreach (TeamRow Gone in TeamRows.Where(Row => !Team.Exists(Each => Each.Name == Row.Who)).ToList()) TeamRows.Remove(Gone);

            for (int i = 0; i < Team.Count; i++)
            {
                HiveAccountInfo Info = Team[i];
                int At = -1;

                for (int j = 0; j < TeamRows.Count; j++)
                    if (TeamRows[j].Who == Info.Name) { At = j; break; }

                if (At < 0) TeamRows.Insert(Math.Min(i, TeamRows.Count), new TeamRow { Who = Info.Name });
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
            foreach (LineRow Gone in LineRows.Where(Row => !Waiting.Exists(Each => Each.Owner == Row.Owner && Each.Ticket == Row.Ticket)).ToList()) LineRows.Remove(Gone);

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

            (int Values, long Bytes) = HiveServer.Shared.Size;
            (int Waiting, int Taken, int Later) Jobs = HiveServer.JobTotals();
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

            Task.Run(HiveServer.ClearShared);
        }

        private void ClearJobs_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Forget every job, also those that are being done?", "Account Control", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Task.Run(() => HiveServer.ClearJobs());
        }

        private void TeamView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            List<TeamRow> Picked = TeamView.SelectedItems.Cast<TeamRow>().ToList();

            if (Picked.Count == 0) { e.Handled = true; return; } // nothing to act on

            TeamReleaseItem.IsEnabled = Picked.Exists(Each => Each.Locked);
        }

        private void TeamRelease_Click(object sender, RoutedEventArgs e)
        {
            List<ControlledAccount> Picked = TeamView.SelectedItems.Cast<TeamRow>().Select(Each => HiveServer.FindInTeam(Each.Who)).Where(Each => Each != null).ToList();

            Task.Run(() => HiveServer.ForceRelease(Picked));
        }

        private void LineView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (LineView.SelectedItems.Count == 0) e.Handled = true; // nothing to act on
        }

        private void LineRemove_Click(object sender, RoutedEventArgs e)
        {
            List<LineRow> Picked = LineView.SelectedItems.Cast<LineRow>().ToList();

            Task.Run(() => Picked.ForEach(Each => HiveServer.RemoveFromLine(Each.Owner, Each.Ticket)));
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

            if (!HiveServer.Running) { AnnounceState.Text = "Account Control is stopped, so nothing was sent."; return; }
            if (Ticked.Count == 0) { AnnounceState.Text = "No account is ticked, so nothing was sent. Tick accounts in the list on the left."; return; }

            int Sent = HiveServer.Announce(Text, Ticked);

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

        private void ShowActivityHint() => ActivityHint.Visibility = HiveServer.Activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ClearActivity_Click(object sender, RoutedEventArgs e) => HiveServer.Activity.Clear();

        private void CopyActivity_Click(object sender, RoutedEventArgs e) => Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, HiveServer.Activity)));

        private void CopyActivityLines_Click(object sender, RoutedEventArgs e)
        {
            List<string> Picked = ActivityList.SelectedItems.Cast<string>().ToList();

            if (Picked.Count == 0) return;

            Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, HiveServer.Activity.Where(Picked.Contains)))); // in the order shown, not the order clicked
        }

        #endregion

        #region Hive.lua and its guide

        // Hive.lua with this PC's port and key in it. The key lets a script in, so neither it nor the text of the file is ever logged.
        private void HiveDownload_Click(object sender, RoutedEventArgs e)
        {
            if (!HiveServer.HasPassword)
            {
                MessageBox.Show("Set a web server password first, of at least 6 characters (Settings page, Developer tab, Local web server). Every Roblox client is refused until there is one.\n\nThen click \"Get Hive.lua\" again.", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            string Target = System.IO.Path.Combine(Program.DataFolder, "Hive.lua");

            try
            {
                File.WriteAllText(Target, HiveServer.ScriptFile);

                using (Process.Start("explorer.exe", $"/select,\"{Target}\"")) { }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save Hive.lua: {x.Message}");

                MessageBox.Show($"Hive.lua could not be saved to {Target}.\n\n{x.Message}", "Account Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // The guide that ships inside this version, as a page in the browser. It is written next to the app each time, so it is never out of date.
        private void HiveDocs_Click(object sender, RoutedEventArgs e)
        {
            string Target = System.IO.Path.Combine(Program.DataFolder, "HiveDocs.html");

            try
            {
                File.WriteAllText(Target, HiveDocsPage.Build(Properties.Resources.HiveDocs), Encoding.UTF8);

                Tools.OpenUrl(Target);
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
