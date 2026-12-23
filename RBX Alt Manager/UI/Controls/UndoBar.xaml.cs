using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>"Removed 3 accounts" with an Undo button, while AccountManager can still put them back.</summary>
    public partial class UndoBar : UserControl
    {
        /// <summary>Whether these accounts may be spoken of where this bar is.</summary>
        internal Func<IReadOnlyCollection<Account>, bool> Fits = Gone => true;

        /// <summary>This bar's button put these accounts back.</summary>
        internal event Action<List<Account>> Undone;

        public UndoBar()
        {
            InitializeComponent();

            Loaded += (s, e) =>
            {
                AccountManager.UndoChanged += Refresh;
                AccountManager.State.PropertyChanged += StateChanged;
                Refresh();
            };

            Unloaded += (s, e) =>
            {
                AccountManager.UndoChanged -= Refresh;
                AccountManager.State.PropertyChanged -= StateChanged;
            };
        }

        private void StateChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LaunchState.HideUsernames)) Refresh();
        }

        internal void Refresh()
        {
            IReadOnlyCollection<Account> Gone = AccountManager.Undoable;
            bool Show = Gone.Count > 0 && Fits(Gone);

            What.Text = !Show ? string.Empty : Gone.Count == 1 ? $"Removed {AccountManager.DisplayName(Gone.First())}" : $"Removed {Gone.Count} accounts";
            Visibility = Show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Undo_Click(object sender, RoutedEventArgs e) => Undone?.Invoke(AccountManager.UndoRemove());
    }
}
