using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    // The Scripts tab: scripts that run inside the app (see AppScripts), with their editor and what they print.
    public partial class ControlPage
    {
        private const string ExampleScriptName = "Example";

        private const string ExampleScript =
            "-- This runs inside the account manager, not in Roblox.\n" +
            "-- Press Run to try it: it only prints, nothing is launched.\n" +
            "\n" +
            "local Accounts = GetAccounts()\n" +
            "\n" +
            "print(\"You have \" .. #Accounts .. \" accounts\")\n" +
            "\n" +
            "for Index, Account in ipairs(Accounts) do\n" +
            "    print(Index, Account.Username, Account.Group, Account.Connected and \"connected\" or \"not connected\")\n" +
            "end\n" +
            "\n" +
            "-- Launch a group one by one and wait for each client to connect:\n" +
            "--\n" +
            "-- for _, Account in ipairs(GetAccounts({ Group = \"Farmers\" })) do\n" +
            "--     local Launched, Why = Launch(Account, 4483381587)\n" +
            "--\n" +
            "--     if not Launched then\n" +
            "--         print(Account.Username .. \" did not launch: \" .. Why)\n" +
            "--     elseif WaitForConnection(Account, 120) then\n" +
            "--         print(Account.Username .. \" is in\")\n" +
            "--     else\n" +
            "--         print(Account.Username .. \" never connected\")\n" +
            "--     end\n" +
            "-- end\n";

        private readonly ObservableCollection<ScriptRow> ScriptRows = new ObservableCollection<ScriptRow>();
        private readonly DispatcherTimer ScriptSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        private string OpenScript;       // the script in the editor, or null when none could be opened
        private string FailedScript;     // the one that could not be opened, so the explorer keeps pointing at it
        private DateTime OpenWritten;    // when its file was last written, as far as the editor knows
        private bool ScriptDirty, LoadingScript, ScriptTimerHooked;
        private Window ScriptWindow;
        private ScrollViewer ScriptOutputScroller;

        private void ScriptsShown()
        {
            if (!ScriptTimerHooked)
            {
                ScriptTimerHooked = true;
                ScriptSaveTimer.Tick += (s, e) => { ScriptSaveTimer.Stop(); SaveOpenScript(false); };
                ScriptPicker.ItemsSource = ScriptRows;
            }

            AppScripts.Output.CollectionChanged += ScriptOutput_Changed;
            AppScripts.RunsChanged += QueueScriptState;

            // Closing the app does not "leave" the page, so the last edits are saved from here; and coming back to the
            // window picks up what was changed in the Scripts folder meanwhile
            ScriptWindow = Window.GetWindow(this);

            if (ScriptWindow != null)
            {
                ScriptWindow.Closing += ScriptWindow_Closing;
                ScriptWindow.Activated += ScriptWindow_Activated;
            }

            ScriptOutputList.ItemsSource = AppScripts.Output;

            ListScripts(OpenScript ?? FailedScript);
            TakeDiskChanges();
            ShowScriptState();
            ShowLibrary();
        }

        private void ScriptsHidden()
        {
            AppScripts.Output.CollectionChanged -= ScriptOutput_Changed;
            AppScripts.RunsChanged -= QueueScriptState;

            if (ScriptWindow != null)
            {
                ScriptWindow.Closing -= ScriptWindow_Closing;
                ScriptWindow.Activated -= ScriptWindow_Activated;
                ScriptWindow = null;
            }

            ScriptSaveTimer.Stop();
            SaveOpenScript(false);

            ScriptOutputList.ItemsSource = null;
            ScriptOutputScroller = null;
        }

        private void ScriptWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e) => SaveOpenScript(false);

        private void ScriptWindow_Activated(object sender, EventArgs e)
        {
            if (!Listening) return;

            ListScripts(OpenScript ?? FailedScript);
            TakeDiskChanges();
            ShowLibrary();
        }

        // The open script was changed outside the app (the Scripts folder is there to be used): show that version, unless
        // there are edits here that were not saved yet.
        private void TakeDiskChanges()
        {
            if (OpenScript == null || ScriptDirty || !AppScripts.Exists(OpenScript)) return;

            if (AppScripts.Written(OpenScript) != OpenWritten) Open(OpenScript);
        }

        private ScriptRow RowOf(string Name) => ScriptRows.FirstOrDefault(Each => string.Equals(Each.Name, Name, StringComparison.OrdinalIgnoreCase));

        // Brings the explorer in line with the Scripts folder and opens Wanted, or else the first script. With none saved
        // yet, an example is offered.
        private void ListScripts(string Wanted)
        {
            List<string> Names = AppScripts.Saved();

            foreach (string Running in AppScripts.Running())
                if (!Names.Contains(Running, StringComparer.OrdinalIgnoreCase) && AppScripts.IsName(Running)) Names.Add(Running);

            if (Wanted != null && !Names.Contains(Wanted, StringComparer.OrdinalIgnoreCase)) Names.Add(Wanted); // open but never saved
            if (Names.Count == 0) Names.Add(ExampleScriptName);

            Names.Sort(StringComparer.OrdinalIgnoreCase);

            string Pick = Names.FirstOrDefault(Each => string.Equals(Each, Wanted, StringComparison.OrdinalIgnoreCase)) ?? Names[0];

            LoadingScript = true;

            try
            {
                if (!Names.SequenceEqual(ScriptRows.Select(Each => Each.Name)))
                {
                    ScriptRows.Clear();

                    foreach (string Name in Names) ScriptRows.Add(new ScriptRow(Name) { IsRunning = AppScripts.IsRunning(Name) });
                }

                ScriptPicker.SelectedItem = RowOf(Pick);
            }
            finally { LoadingScript = false; }

            if (!string.Equals(Pick, OpenScript, StringComparison.OrdinalIgnoreCase)) Open(Pick);
        }

        private void Open(string Name)
        {
            string Code = null, Failure = null;
            DateTime Written = AppScripts.Written(Name);

            try { Code = AppScripts.Exists(Name) ? AppScripts.Read(Name) : Name == ExampleScriptName ? ExampleScript : string.Empty; }
            catch (Exception x)
            {
                Program.Logger.Error($"Scripts: could not open {Name}: {x.Message}");
                Failure = x.Message;
            }

            LoadingScript = true;

            try
            {
                // A script that could not be read is not open: otherwise the next save would replace it with nothing
                OpenScript = Failure == null ? Name : null;
                FailedScript = Failure == null ? null : Name;
                OpenWritten = Written;
                AppScriptBox.Open(Code ?? string.Empty);
                AppScriptBox.IsReadOnly = Failure != null;
                ScriptDirty = false;
            }
            finally { LoadingScript = false; }

            ScriptSaveTimer.Stop();
            ShowScriptState();

            if (Failure != null) ScriptState.Text = $"{Name} could not be opened: {Failure}";
        }

        // Scripts save themselves: a moment after the last change, when another is opened, when one is run, and when the
        // page or the app is left. False when the edits could not be written; they then stay in the editor.
        private bool SaveOpenScript(bool Tell = true)
        {
            if (OpenScript == null || !ScriptDirty) return true;

            try
            {
                AppScripts.Save(OpenScript, AppScriptBox.Text);

                ScriptDirty = false;
                OpenWritten = AppScripts.Written(OpenScript);

                return true;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Scripts: could not save {OpenScript}: {x.Message}");

                if (Tell) MessageBox.Show($"{OpenScript} could not be saved.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else if (Listening) ScriptState.Text = $"{OpenScript} could not be saved: {x.Message}";

                return false;
            }
        }

        private void AppScriptBox_TextChanged(object sender, EventArgs e)
        {
            if (LoadingScript || OpenScript == null) return;

            ScriptDirty = true;

            ScriptSaveTimer.Stop();
            ScriptSaveTimer.Start();
        }

        private void ScriptPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LoadingScript) return;

            if (!(ScriptPicker.SelectedItem is ScriptRow Row))
            {
                Reselect(); // a click on nothing must not leave the editor without its script marked
                return;
            }

            if (string.Equals(Row.Name, OpenScript, StringComparison.OrdinalIgnoreCase)) return;

            // Edits that cannot be saved stay where they are, in the editor, rather than be replaced by the other script
            if (!SaveOpenScript())
            {
                Reselect();
                return;
            }

            Open(Row.Name);
        }

        private void Reselect()
        {
            LoadingScript = true;

            try { ScriptPicker.SelectedItem = OpenScript == null ? null : RowOf(OpenScript); }
            finally { LoadingScript = false; }
        }

        // Asks for a script name until it is one that can be used, or the user gives up (null)
        private string AskScriptName(string Prompt, string Initial = "")
        {
            string Name = InputDialog.Ask(Prompt, "Scripts", Initial)?.Trim();

            if (string.IsNullOrEmpty(Name)) return null;

            if (Name.EndsWith(AppScripts.Extension, StringComparison.OrdinalIgnoreCase)) Name = Name.Substring(0, Name.Length - AppScripts.Extension.Length).Trim();

            if (AppScripts.IsName(Name)) return Name;

            MessageBox.Show("A script's name becomes a file name, so it cannot be empty, longer than 60 characters, or contain any of \\ / : * ? \" < > |", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return null;
        }

        private void NewScript_Click(object sender, RoutedEventArgs e)
        {
            string Name = AskScriptName("Name the new script.");

            if (Name == null || !SaveOpenScript()) return;

            if (!AppScripts.Exists(Name))
                try { AppScripts.Save(Name, "-- " + Name + "\n\n"); }
                catch (Exception x)
                {
                    MessageBox.Show($"{Name} could not be created.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                    return;
                }

            OpenScript = null; // so the list opens it, even when it has the name of the one that was open
            ListScripts(Name);

            AppScriptBox.Focus();
            AppScriptBox.CaretOffset = AppScriptBox.Text.Length;
        }

        private void RenameScript_Click(object sender, RoutedEventArgs e)
        {
            string Old = OpenScript;

            if (Old == null) return;

            if (AppScripts.IsRunning(Old))
            {
                MessageBox.Show($"{Old} is running. Stop it first.", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            string Name = AskScriptName($"Rename {Old} to", Old);

            if (Name == null || Name == Old) return;

            ScriptDirty = true; // also writes a script that was never saved, so there is a file to rename

            if (!SaveOpenScript()) return;

            try { AppScripts.Rename(Old, Name); }
            catch (Exception x)
            {
                MessageBox.Show($"{Old} could not be renamed.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            OpenScript = null;
            ListScripts(Name);
        }

        private void DuplicateScript_Click(object sender, RoutedEventArgs e)
        {
            if (OpenScript == null || !SaveOpenScript()) return;

            string Stem = OpenScript.Length > 50 ? OpenScript.Substring(0, 50).Trim() : OpenScript, Name = Stem + " copy";

            for (int Number = 2; AppScripts.Exists(Name) || RowOf(Name) != null; Number++) Name = $"{Stem} copy {Number}";

            try { AppScripts.Save(Name, AppScriptBox.Text); }
            catch (Exception x)
            {
                MessageBox.Show($"{OpenScript} could not be copied.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            OpenScript = null;
            ListScripts(Name);
        }

        private void DeleteScript_Click(object sender, RoutedEventArgs e)
        {
            if (OpenScript == null) return;

            if (AppScripts.IsRunning(OpenScript))
            {
                MessageBox.Show($"{OpenScript} is running. Stop it first.", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            if (MessageBox.Show($"Delete the script {OpenScript}? This cannot be undone.", "Scripts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try { AppScripts.Delete(OpenScript); }
            catch (Exception x)
            {
                MessageBox.Show($"{OpenScript} could not be deleted.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            ScriptSaveTimer.Stop();

            OpenScript = null;
            ScriptDirty = false;

            ListScripts(null);
        }

        private void RunScript_Click(object sender, RoutedEventArgs e)
        {
            if (OpenScript == null) return;

            TakeDiskChanges();
            SaveOpenScript(false); // a script that cannot be saved still runs, from what is in the editor

            if (OpenScript == null) return; // the changed file could not be read

            if (!AppScripts.Start(OpenScript, AppScriptBox.Text)) ShowScriptState();
        }

        private void StopScript_Click(object sender, RoutedEventArgs e)
        {
            if (OpenScript != null) AppScripts.Stop(OpenScript);
        }

        // Right-clicking a script opens it first, so the menu always acts on the script that is shown
        private void ScriptPicker_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if ((e.OriginalSource as DependencyObject) is DependencyObject Source && ItemsControl.ContainerFromElement(ScriptPicker, Source) is ListBoxItem Item && Item.DataContext is ScriptRow Row)
                ScriptPicker.SelectedItem = Row;

            bool Running = OpenScript != null && AppScripts.IsRunning(OpenScript);

            RunScriptItem.IsEnabled = OpenScript != null && !Running;
            StopScriptItem.IsEnabled = Running;
        }

        private void ScriptFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppScripts.Folder);
                Utilities.OpenUrl(AppScripts.Folder);
            }
            catch (Exception x) { Program.Logger.Error($"Scripts: could not open the folder: {x.Message}"); }
        }

        private void QueueScriptState() => Ui.Post(() => { if (Listening) ShowScriptState(); });

        private void ShowScriptState()
        {
            bool Running = OpenScript != null && AppScripts.IsRunning(OpenScript);
            List<string> Others = AppScripts.Running().Where(Each => !string.Equals(Each, OpenScript, StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (ScriptRow Each in ScriptRows) Each.IsRunning = AppScripts.IsRunning(Each.Name);

            RunScriptButton.IsEnabled = OpenScript != null && !Running;
            StopScriptButton.IsEnabled = Running;

            ScriptState.Text =
                (Running ? $"{OpenScript} is running." : "") +
                (Others.Count > 0 ? $"{(Running ? " " : "")}Also running: {string.Join(", ", Others)}." : "");

            ShowScriptOutputHint();
        }

        private ScrollViewer FindScriptOutputScroller() => ScriptOutputScroller ?? (ScriptOutputScroller = Ui.Descendants<ScrollViewer>(ScriptOutputList).FirstOrDefault());

        private void ScriptOutput_Changed(object sender, NotifyCollectionChangedEventArgs e)
        {
            ShowScriptOutputHint();

            if (e.Action != NotifyCollectionChangedAction.Add) return;

            if (ScriptScrollQueued) return; // lines arrive in batches: one look per batch

            ScrollViewer Scroller = FindScriptOutputScroller(); // null until the Scripts tab has been opened

            // As on the Teamwork tab: follow new lines only while already at the bottom, and only once the list has taken them in
            if (Scroller == null || Scroller.VerticalOffset < Scroller.ScrollableHeight - 24) return;

            ScriptScrollQueued = true;

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                ScriptScrollQueued = false;
                Scroller.ScrollToEnd();
            }));
        }

        private bool ScriptScrollQueued;

        private void ShowScriptOutputHint() => ScriptOutputHint.Visibility = AppScripts.Output.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ClearScriptOutput_Click(object sender, RoutedEventArgs e) => AppScripts.ClearOutput();

        private void CopyScriptOutput_Click(object sender, RoutedEventArgs e) => Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, AppScripts.Output)));

        private void CopyScriptOutputLines_Click(object sender, RoutedEventArgs e)
        {
            List<string> Picked = ScriptOutputList.SelectedItems.Cast<string>().ToList();

            if (Picked.Count == 0) return;

            Ui.Copy(HiddenNames.Hide(string.Join(Environment.NewLine, AppScripts.Output.Where(Picked.Contains))));
        }
    }

    /// <summary>One script in the Scripts tab's explorer.</summary>
    public sealed class ScriptRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private bool _IsRunning;

        public ScriptRow(string Name) => this.Name = Name;

        public string Name { get; }

        public bool IsRunning
        {
            get => _IsRunning;
            set
            {
                if (_IsRunning == value) return;

                _IsRunning = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
            }
        }
    }
}
