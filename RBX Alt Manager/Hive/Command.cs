using Newtonsoft.Json;
using System.Collections.Generic;

namespace RBX_Alt_Manager.Hive
{
    /// <summary>One message of a client, as Hive.lua sends it: {"Name": ..., "Payload": {...}}. All values are read as text.</summary>
    public sealed class Command
    {
        [JsonProperty("Name")] public string Asked;
        [JsonProperty("Payload")] public Dictionary<string, string> Values;
    }

    /// <summary>The controls a script can make. The newer ones, from Toggle on, come last and together: Panel.cs tells them by that.</summary>
    public enum ControlKind { Button, TextBox, NumberBox, Label, NewLine, Toggle, Dropdown, Slider, Progress }

    internal static class ControlKinds
    {
        /// <summary>What a script calls each kind that has a name of its own.</summary>
        internal static readonly Dictionary<string, ControlKind> ByScriptName = new Dictionary<string, ControlKind>
        {
            ["CreateLabel"] = ControlKind.Label,
            ["CreateButton"] = ControlKind.Button,
            ["CreateTextBox"] = ControlKind.TextBox,
            ["CreateNumeric"] = ControlKind.NumberBox,
            ["CreateToggle"] = ControlKind.Toggle,
            ["CreateDropdown"] = ControlKind.Dropdown,
            ["CreateSlider"] = ControlKind.Slider,
            ["CreateProgress"] = ControlKind.Progress
        };
    }
}
