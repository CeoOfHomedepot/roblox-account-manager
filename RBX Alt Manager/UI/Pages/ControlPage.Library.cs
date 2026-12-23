using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    // The Executor tab's saved scripts: any account runs one by its name with Nexus:Load.
    public partial class ControlPage
    {
        private const string ProxyHint = "Runs on the ticked accounts through your own executor. This is only a proxy.";

        private string LibraryOpen;                 // the saved script in the box, or null for one without a name
        private string LibraryText = DefaultScript; // what the box held when it was opened or saved
        private DateTime LibraryWritten;            // when its file was last written, as far as the box knows
        private bool LibraryLoading;

        private bool LibraryDirty => ScriptBox.Text != LibraryText && ScriptBox.Text.Trim().Length > 0;

        private void ShowLibrary()
        {
            List<string> Names = NexusServer.Library.Saved();

            if (LibraryOpen != null && !Names.Contains(LibraryOpen, StringComparer.OrdinalIgnoreCase)) LibraryOpen = LibraryText = null; // its file is gone; its text stays in the box, as one that is not saved

            TakeLibraryChanges();

            LibraryLoading = true;

            try
            {
                if (!(LibraryPicker.ItemsSource is List<string> Shown && Shown.SequenceEqual(Names))) LibraryPicker.ItemsSource = Names;

                LibraryPicker.SelectedItem = Names.Find(Each => string.Equals(Each, LibraryOpen, StringComparison.OrdinalIgnoreCase));
            }
            finally { LibraryLoading = false; }

            ShowLibraryState();
        }

        private void ShowLibraryState()
        {
            DeleteLibraryButton.IsEnabled = LibraryOpen != null;
            LibraryState.Text = LibraryOpen == null ? ProxyHint : ScriptBox.Text != LibraryText ? $"{LibraryOpen} has changes that are not saved." : $"Any account can run it with Nexus:Load(\"{LibraryOpen}\").";
        }

        private void PutInBox(string Name, string Code)
        {
            LibraryOpen = Name;
            ScriptBox.IsUndoEnabled = false; // forgets the script before: undoing back into it would put its text under this name
            ScriptBox.Text = Code;
            ScriptBox.IsUndoEnabled = true;
            LibraryText = ScriptBox.Text;
        }

        private void OpenLibrary(string Name)
        {
            DateTime Written = NexusServer.Library.Written(Name);

            PutInBox(Name, NexusServer.Library.Read(Name));
            LibraryWritten = Written;
        }

        private bool LibraryChangedOutside => LibraryOpen != null && NexusServer.Library.Exists(LibraryOpen) && NexusServer.Library.Written(LibraryOpen) != LibraryWritten;

        // The open script was changed outside the app: show that version, unless there are edits here that are not saved
        private void TakeLibraryChanges()
        {
            if (!LibraryChangedOutside || LibraryDirty) return;

            try { OpenLibrary(LibraryOpen); }
            catch (Exception x) { Program.Logger.Error($"Scripts: could not open {LibraryOpen} again: {x.Message}"); } // still being written, perhaps: tried again the next time
        }

        /// <summary>The app is about to close: asks when a saved script has changes that are not saved. False: stay open.</summary>
        internal bool MayClose() =>
            LibraryOpen == null || !LibraryDirty || MessageBox.Ask($"The changes to the script {LibraryOpen} in Account Control are not saved. They are lost if the app closes now.",
                MessageBox.DefaultCaption, "Close without saving?", "Close anyway", "Keep it open", MessageBoxIcon.Warning);

        private void ScriptBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (LibraryState != null && LibraryOpen != null) ShowLibraryState();
        }

        private void LibraryPicker_Opened(object sender, EventArgs e) => ShowLibrary(); // files may have come or gone

        private void LibraryPicker_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (LibraryLoading || LibraryPicker.SelectedItem is not string Name) return;

            if (MayReplaceScript())
                try { OpenLibrary(Name); }
                catch (Exception x) { MessageBox.Show($"{Name} could not be opened.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error); }

            ShowLibrary();
        }

        // Before the box gets another script: false when the user would rather stay
        private bool MayReplaceScript() =>
            !LibraryDirty || MessageBox.Show(LibraryOpen == null ? "The script in the box is not saved. Discard it?" : $"The changes to {LibraryOpen} are not saved. Discard them?", "Scripts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        private void SaveLibrary_Click(object sender, RoutedEventArgs e)
        {
            TakeLibraryChanges();

            string Name = LibraryOpen;

            if (LibraryChangedOutside && MessageBox.Show($"{Name} was changed outside the app since it was opened here. Replace that version with the one in the box?", "Scripts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            if (Name == null)
            {
                Name = AskScriptName("Name this script. Accounts run it by this name.");

                if (Name == null) return;
                if (NexusServer.Library.Exists(Name) && MessageBox.Show($"There is a script called {Name} already. Replace it?", "Scripts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }

            try { NexusServer.Library.Save(Name, ScriptBox.Text); }
            catch (Exception x)
            {
                MessageBox.Show($"{Name} could not be saved.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            LibraryOpen = Name;
            LibraryText = ScriptBox.Text;
            LibraryWritten = NexusServer.Library.Written(Name);

            ShowLibrary();
        }

        private void NewLibrary_Click(object sender, RoutedEventArgs e)
        {
            if (!MayReplaceScript()) return;

            PutInBox(null, string.Empty);
            ShowLibrary();
            ScriptBox.Focus();
        }

        // Lets go of the saved script, as New does: what is typed next must not be saved over it. Undo brings the text back, without its name.
        private void ClearScript_Click(object sender, RoutedEventArgs e)
        {
            LibraryOpen = null;
            LibraryText = string.Empty;
            ScriptBox.Clear();
            ShowLibrary();
        }

        private void DeleteLibrary_Click(object sender, RoutedEventArgs e)
        {
            string Name = LibraryOpen; // its file may be found gone while the question is open

            if (Name == null || MessageBox.Show($"Delete the script {Name}? Accounts can then no longer load it. This cannot be undone.", "Scripts", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try { NexusServer.Library.Delete(Name); }
            catch (Exception x)
            {
                MessageBox.Show($"{Name} could not be deleted.\n\n{x.Message}", "Scripts", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return;
            }

            PutInBox(null, string.Empty);
            ShowLibrary();
        }

        private void LibraryFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(NexusServer.Library.Folder);
                Utilities.OpenUrl(NexusServer.Library.Folder);
            }
            catch (Exception x) { Program.Logger.Error($"Scripts: could not open the folder: {x.Message}"); }
        }
    }
}
