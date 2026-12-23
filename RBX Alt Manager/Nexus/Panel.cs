using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace RBX_Alt_Manager.Nexus
{
    // The newer script-made controls (switches, lists, sliders, progress bars), and changing one that is there already.
    // The older ones (buttons, text and number boxes, labels) are made in HandleMessage and can be changed here too.
    public partial class ControlledAccount
    {
        internal int PanelWork; // what this account's script asked of the panel and is not done yet

        /// <summary>Its script asks for changes to the panel faster than they can be made: the next message is read when they are.</summary>
        internal bool PanelIsBehind => Volatile.Read(ref PanelWork) > 300;

        private bool HandlePanel(string Name, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (!Name.StartsWith("Panel.", StringComparison.Ordinal)) return false;

            string Control = Value("Name");
            string Wrong = NexusElement.NameProblem(Control);

            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            double Number(string Key, double Usual) => double.TryParse(Value(Key), NumberStyles.Float, CultureInfo.InvariantCulture, out double Read) && Math.Abs(Read) <= 1e12 ? Read : Usual;

            switch (Name)
            {
                case "Panel.Create":
                {
                    if (!Enum.TryParse(Value("Kind"), out CommandCreateElement Kind) || Kind < CommandCreateElement.CreateToggle || Kind > CommandCreateElement.CreateProgress) { Reply(false, "There is no such control.", null); return true; }

                    NexusElement Made = new NexusElement { Kind = Kind, Owner = this, Name = Control, Caption = NexusServer.CleanText(Value("Text"), NexusElement.MaxCaption), Width = Math.Clamp(Number("Width", 0), 0, NexusElement.MaxSize), Height = 0, Margin = new[] { 3, 3, 15, 5 } };

                    if (Kind == CommandCreateElement.CreateDropdown)
                    {
                        Made.Options = ReadOptions(Value("Options"), out Wrong);

                        if (Wrong != null) { Reply(false, Wrong, null); return true; }
                    }
                    else if (Kind == CommandCreateElement.CreateSlider)
                    {
                        Made.Minimum = Number("Minimum", 0);
                        Made.Maximum = Number("Maximum", 100);
                        Made.Step = Number("Step", 1);

                        if (Made.Maximum <= Made.Minimum || Made.Step <= 0) { Reply(false, "A slider's highest value must be above its lowest, and its step above 0.", null); return true; }
                    }

                    Made.SetValue(Value("Value"));

                    NexusServer.AddElement(Made);
                    Reply(true, null, null);
                    return true;
                }

                case "Panel.Set":
                    if (Value("Options") is string Options)
                    {
                        List<string> New = ReadOptions(Options, out Wrong);

                        if (Wrong != null) { Reply(false, Wrong, null); return true; }

                        NexusServer.ChangeElement(this, Control, Each => { Each.Options = New; Each.SetValue(Each.Text); }, "Options");
                    }

                    if (Value("Text") is string Says && NexusServer.CleanText(Says, NexusElement.MaxCaption) is string Text) NexusServer.ChangeElement(this, Control, Each => Each.SetCaption(Text), "Text");
                    if (Value("Value") is string Sent && NexusServer.CleanText(Sent, NexusElement.MaxValue) is string To) NexusServer.ChangeElement(this, Control, Each => Each.SetValue(To), "Value");

                    Reply(true, null, null);
                    return true;

                case "Panel.Remove":
                    NexusServer.ChangeElement(this, Control, null, "Remove");
                    Reply(true, null, null);
                    return true;

                case "Panel.Get":
                    // Not waited for: this connection's next messages would stand still while the window is busy
                    NexusServer.AfterChanges(() =>
                    {
                        NexusElement Found = NexusServer.Elements.FirstOrDefault(Each => Each.Name == Control);

                        Reply(Found != null, Found == null ? $"There is no control called {Control}." : null, Found == null ? null : new Dictionary<string, object> { ["Value"] = Found.Value });
                    }, this);
                    return true;

                default: return false;
            }
        }

        private static List<string> ReadOptions(string Json, out string Wrong)
        {
            Wrong = NexusJson.Problem(Json);

            if (Wrong != null) return null;

            List<string> Read = null;

            try { Read = JsonConvert.DeserializeObject<List<string>>(Json); } catch (JsonException) { }

            if (Read == null || Read.Count > NexusElement.MaxOptions || Read.Contains(null)) { Wrong = $"Options must be a list of at most {NexusElement.MaxOptions} texts."; return null; }

            return Read.Select(Each => NexusServer.CleanText(Each, NexusElement.MaxOption)).Distinct().ToList();
        }
    }

    public static partial class NexusServer
    {
        // Changes scripts asked for, until the interface thread takes them all at once. The newest for each part of each
        // control: a script that sets a label a thousand times a second costs the window ten changes.
        private static readonly object ChangeLock = new object();
        private static Dictionary<(ControlledAccount By, string Name, string Part), (long Order, Action<NexusElement> Make)> Changes = new Dictionary<(ControlledAccount, string, string), (long, Action<NexusElement>)>();
        private static long ChangeOrder;
        private static bool ChangesPlanned;

        private const int MaxChanges = 2000, ChangeDelayMs = 100;

        /// <summary>Changes a control the account's own script made; without a change it is taken away. Safe from any thread.</summary>
        internal static void ChangeElement(ControlledAccount By, string Name, Action<NexusElement> Change, string Part)
        {
            lock (ChangeLock)
            {
                Changes[(By, Name, Part)] = (++ChangeOrder, Change);

                if (Changes.Count >= MaxChanges) { AfterChanges(null, By); return; } // made now: one account's many must not cost another its own

                if (ChangesPlanned) return;

                ChangesPlanned = true;
            }

            Task.Delay(ChangeDelayMs).ContinueWith(_ => AfterChanges(null), TaskScheduler.Default);
        }

        /// <summary>
        /// Has the interface thread make the changes asked for so far, and then do the work. Everything that adds, removes or
        /// reads a script's control goes through here, so a script's calls take effect in the order it made them.
        /// </summary>
        /// <param name="By">The account whose script asked for it: no more is read from a script that asks faster than the window can follow.</param>
        internal static void AfterChanges(Action Work, ControlledAccount By = null)
        {
            lock (ChangeLock) // taken and queued as one step: otherwise a change could be overtaken by what came after it
            {
                Dictionary<(ControlledAccount By, string Name, string Part), (long Order, Action<NexusElement> Make)> Now = Changes;

                Changes = new Dictionary<(ControlledAccount, string, string), (long, Action<NexusElement>)>();
                ChangesPlanned = false;

                if (Now.Count == 0 && Work == null) return;

                int Size = Now.Count + 1;

                if (By != null) Interlocked.Add(ref By.PanelWork, Size);

                PanelWork.Enqueue(() =>
                {
                    try
                    {
                        if (Now.Count > 0) ApplyChanges(Now);

                        Work?.Invoke();
                    }
                    catch (Exception x) { Program.Logger.Error($"Account Control: a script's control could not be made or changed: {x}"); }
                    finally { if (By != null) Interlocked.Add(ref By.PanelWork, -Size); }
                });

                if (PanelWorkPlanned) return;

                PanelWorkPlanned = true;
            }

            PlanPanelWork();
        }

        // What waits for the interface thread. It does a little at a time, after the user's clicks and typing and what is to be
        // drawn, so the window stays usable whatever scripts do.
        private static readonly Queue<Action> PanelWork = new Queue<Action>();
        private static bool PanelWorkPlanned;

        private static void PlanPanelWork() => UI.Ui.Dispatcher?.BeginInvoke(DispatcherPriority.Background, new Action(DoPanelWork));

        private static void DoPanelWork()
        {
            Stopwatch Busy = Stopwatch.StartNew();

            while (Busy.ElapsedMilliseconds < 8)
            {
                Action Next;

                lock (ChangeLock)
                    if (!PanelWork.TryDequeue(out Next)) { PanelWorkPlanned = false; return; }

                Next();
            }

            PlanPanelWork();
        }

        private static void ApplyChanges(Dictionary<(ControlledAccount By, string Name, string Part), (long Order, Action<NexusElement> Make)> Now)
        {
            Dictionary<string, NexusElement> Known = new Dictionary<string, NexusElement>(StringComparer.Ordinal);

            foreach (NexusElement Each in Elements)
                if (Each.Name != null) Known.TryAdd(Each.Name, Each);

            // In the order they were asked for, but a list's options first: the value asked for may be one of them
            foreach (KeyValuePair<(ControlledAccount By, string Name, string Part), (long Order, Action<NexusElement> Make)> Each in Now.OrderBy(One => One.Key.Part == "Options" ? 0 : One.Value.Order))
            {
                if (!Known.TryGetValue(Each.Key.Name, out NexusElement Found) || Found.Owner != Each.Key.By) continue; // another account's, or not there

                if (Each.Value.Make != null) Each.Value.Make(Found);
                else
                {
                    RemoveElementAt(Elements.IndexOf(Found));
                    Known.Remove(Found.Name);
                    ElementsFullLogged = false;
                }
            }
        }

        /// <summary>
        /// The user changed a control: the ticked accounts hear it, as with a button, and always the one whose script made it.
        /// A moment later, so dragging a slider or typing is told once, with where it ended.
        /// </summary>
        internal static void ElementChanged(NexusElement Changed)
        {
            if (Changed.Telling) return;

            Changed.Telling = true;

            Task.Delay(Changed.Kind is CommandCreateElement.CreateTextBox or CommandCreateElement.CreateNumeric ? 500 : 150).ContinueWith(_ =>
            {
                Changed.Telling = false;

                string Message = Changed.Name.Contains(' ')
                    ? "hive:changed " + JsonConvert.SerializeObject(new Dictionary<string, string> { ["Name"] = Changed.Name, ["Value"] = Changed.PlainText })
                    : $"ElementChanged:{Changed.Name} {Changed.PlainText}";

                foreach (ControlledAccount Each in Everyone())
                    if (Each.IsOnline && (Each.IsChecked || Each == Changed.Owner)) Each.SendMessage(Message);
            }, TaskScheduler.Default);
        }
    }

    public sealed partial class NexusElement
    {
        internal const int MaxCaption = 200, MaxOptions = 100, MaxOption = 100, MaxValue = 2000, MaxContent = 10000, MaxLines = 200, MaxSize = 2000;
        internal const decimal MaxNumber = 1000000000000000000000000m; // number boxes: a decimal overflows not far above this

        // Older scripts may use spaces and other signs. A name with a space is told in a way of its own (see ElementChanged)
        internal static string NameProblem(string Name) =>
            string.IsNullOrWhiteSpace(Name) ? "The control's name is needed."
            : Name.Length > NexusServer.MaxNameLength ? $"The control's name is too long (at most {NexusServer.MaxNameLength} characters)."
            : Name.Any(Each => char.IsControl(Each)) ? "The control's name may not hold line breaks or other control characters." : null;

        /// <summary>The text of one of the older controls, which may have several lines: as much of it as the window can show without standing still.</summary>
        internal static string Shorten(string Text)
        {
            if (Text == null) return null;

            int End = 0;

            for (int Lines = 0; End < Text.Length && End < MaxContent; End++)
                if (Text[End] is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029' && ++Lines == MaxLines) break;

            return NexusServer.Drawable(Text.Substring(0, End));
        }

        private string _Caption;
        private List<string> _Options;

        internal volatile bool Telling;

        /// <summary>What it says beside or above the value. A button or label has only its Text.</summary>
        public string Caption { get => _Caption; set { if (_Caption == value) return; _Caption = value; Raise(nameof(Caption)); } }

        /// <summary>What there is to choose from (lists only).</summary>
        public List<string> Options { get => _Options; set { _Options = value; Raise(nameof(Options)); Raise(nameof(Picked)); } }

        public double Minimum { get; set; }
        public double Maximum { get; set; } = 1;
        public double Step { get; set; } = 1;

        // What the controls on the page are bound to. Only the user's own changes come in through these setters; a script's
        // come through SetValue. That is how the script is told about the first and not about its own.
        public bool IsOn { get => Text == "true"; set => ByUser(value ? "true" : "false"); }
        public string Picked { get => Options?.Contains(Text) == true ? Text : null; set { if (value != null) ByUser(value); } } // null: the list was only filled anew
        public string Typed { get => Text; set => ByUser(value); }
        public double Number { get => double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double Read) ? Read : Minimum; set => ByUser(Tidy(value)); }

        /// <summary>The value as a script gets it: true or false for a switch, a number for what holds one, otherwise text.</summary>
        internal object Value => Kind switch
        {
            CommandCreateElement.CreateToggle => IsOn,
            CommandCreateElement.CreateSlider or CommandCreateElement.CreateProgress => Number,
            _ => PlainText,
        };

        // A number box writes its number as this PC's language does (2,5); a script could not read that
        internal string PlainText => Kind == CommandCreateElement.CreateNumeric && decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal Read) ? Read.ToString(CultureInfo.InvariantCulture) : Text;

        private void ByUser(string To)
        {
            if (Text == To) return;

            Text = To;

            NexusServer.ElementChanged(this);
        }

        /// <summary>A script's new text for it.</summary>
        internal void SetCaption(string To)
        {
            if (Kind is CommandCreateElement.CreateButton or CommandCreateElement.CreateLabel) Text = To;
            else if (Kind is CommandCreateElement.CreateTextBox or CommandCreateElement.CreateNumeric) SetValue(To); // what it holds is all it says
            else Caption = To;
        }

        /// <summary>A script's new value for it. One that does not fit becomes the nearest that does.</summary>
        internal void SetValue(string To)
        {
            switch (Kind)
            {
                case CommandCreateElement.CreateToggle: Text = To == "true" ? "true" : "false"; break;
                case CommandCreateElement.CreateDropdown:
                    To = NexusServer.CleanText(To, MaxOption); // as the options themselves were
                    Text = Options?.Contains(To) == true ? To : Options?.FirstOrDefault() ?? "";
                    break;
                case CommandCreateElement.CreateSlider:
                case CommandCreateElement.CreateProgress:
                    Text = Tidy(double.TryParse(To, NumberStyles.Float, CultureInfo.InvariantCulture, out double Read) && double.IsFinite(Read) ? Read : Minimum);
                    break;
                case CommandCreateElement.CreateNumeric:
                    if (decimal.TryParse(To, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal Exact))
                    {
                        int Places = Math.Clamp(Decimals, 0, 10);

                        Text = Math.Round(Math.Clamp(Exact, -MaxNumber, MaxNumber), Places).ToString("F" + Places, CultureInfo.CurrentCulture); // exactly as the box writes it, or the box's own text would count as the user's
                    }

                    break;
                default: Text = NexusServer.CleanText(To, MaxValue); break;
            }
        }

        private string Tidy(double Given)
        {
            double Near = Math.Clamp(Given, Minimum, Maximum);

            // On a step, without the crumbs of adding up 0.1s
            if (Kind == CommandCreateElement.CreateSlider) Near = Math.Min(Maximum, Math.Round(Minimum + Math.Round((Near - Minimum) / Step) * Step, 6));

            // + 0.0 makes -0 a plain 0
            return (Near + 0.0).ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
