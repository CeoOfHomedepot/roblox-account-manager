using System;
using System.ComponentModel;

namespace RBX_Alt_Manager.Nexus
{
    public enum OutputKind { Information, Warning, Error }

    /// <summary>A line of the Output tab. An error of a script is one line however often it happens: it counts up, and comes to the end again.</summary>
    public sealed class OutputLine : INotifyPropertyChanged
    {
        private readonly string Said;
        private ScriptError _Error;

        public event PropertyChangedEventHandler PropertyChanged;

        public OutputLine(string Text, OutputKind Kind = OutputKind.Information, ControlledAccount By = null)
        {
            Said = Text;
            this.By = By;
            this.Kind = Kind;
        }

        public OutputLine(ScriptError Error, ControlledAccount By)
        {
            this.By = By;
            Kind = OutputKind.Error;
            _Error = Error;
        }

        public OutputKind Kind { get; }

        /// <summary>Whose script it came from (an error: the first it happened on), or null when the app says it.</summary>
        internal ControlledAccount By { get; }

        /// <summary>What is known about it when it is a script's error. Changed on the interface thread only.</summary>
        public ScriptError Error
        {
            get => _Error;
            set
            {
                if (_Error == value) return;

                _Error = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
            }
        }

        public string Text => _Error == null ? (By == null ? Said : $"{By.ShownName}: {Said}")
            : (_Error.Accounts.Count == 1 ? _Error.Accounts[0].Account.ShownName : $"{_Error.Accounts.Count} accounts") + ": " + _Error.Text + (_Error.Count > 1 ? $"  (×{_Error.Count:N0})" : "");

        public override string ToString() => Classes.HiddenNames.Hide(Text); // what a screen reader says
    }
}
