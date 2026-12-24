using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System.ComponentModel;
using System;
using System.Linq;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Program;

namespace RBX_Alt_Manager.Nexus
{
    public partial class ControlledAccount : INotifyPropertyChanged
    {
        /// <summary>Raised when something the Account Control list shows changes. May come from any thread.</summary>
        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        private AccountStatus _Status;
        private string _InGameJobId;
        private bool _IsChecked, _AutoRelaunch;

        [JsonIgnore] public Account LinkedAccount;
        [JsonIgnore] public AccountStatus Status { get => _Status; set { _Status = value; Changed(nameof(Status)); Changed(nameof(IsOnline)); NexusServer.StatsChanged(); } }
        [JsonIgnore] public bool IsOnline => _Status == AccountStatus.Online;

        [JsonIgnore] public DateTime LastPing;

        public string Username { get; set; }
        /// <summary>What to call it on screen.</summary>
        [JsonIgnore] public string ShownName => LinkedAccount != null ? AccountManager.DisplayName(LinkedAccount) : AccountManager.State.HideUsernames ? AccountManager.MaskedName(Username, null) : Username;
        public string AutoExecute = "";

        public long PlaceId;
        public string JobId;
        [JsonIgnore] public string InGameJobId { get => _InGameJobId; set { _InGameJobId = NexusServer.Drawable(value); Changed(nameof(InGameJobId)); } }
        /// <summary>
        /// Seconds this account's script asked for with SetRelaunch: how long it may go without a ping before Auto Relaunch
        /// launches it again. Null means the global "Relaunch delay" setting. Only lasts for the script session that set it:
        /// cleared when the account connects again or is relaunched, so a script that stops asking falls back to the setting.
        /// </summary>
        [JsonIgnore] public double? ScriptRelaunchDelay;

        /// <summary>How long (seconds) the account may go without a ping before Auto Relaunch launches it again.</summary>
        [JsonIgnore] public double RelaunchDelay => ScriptRelaunchDelay ?? NexusServer.RelaunchDelay;

        /// <summary>When Auto Relaunch last launched this account; presence is not trusted until the launch has had time to load.</summary>
        [JsonIgnore] public DateTime LastRelaunch = DateTime.MinValue;

        /// <summary>Which notification about Auto Relaunch was the last (true: launched again, false: it could not be), so one that keeps failing is told once. Null once it is in a game again.</summary>
        [JsonIgnore] public bool? RelaunchTold;

        public bool AutoRelaunch { get => _AutoRelaunch; set { _AutoRelaunch = value; if (value && LinkedAccount != null) LinkedAccount.ClosedBySchedule = false; Changed(nameof(AutoRelaunch)); } }

        /// <summary>Ticked in the list: commands and scripts are sent to ticked accounts.</summary>
        public bool IsChecked { get => _IsChecked; set { _IsChecked = value; Changed(nameof(IsChecked)); } }
        public bool ClientCanReceive;

        public const int AntiAfkUnknown = -1, AntiAfkOff = 0, AntiAfkOn = 1;

        /// <summary>What the account's script last said about keeping the account from being kicked for being idle (anti-AFK, Settings). Unknown again when it connects again.</summary>
        [JsonIgnore] public volatile int ScriptAntiAfkState = AntiAfkUnknown;

        /// <summary>The script said it keeps the account awake.</summary>
        [JsonIgnore] public bool ScriptAntiAfk => ScriptAntiAfkState == AntiAfkOn;

        /// <summary>When anti-AFK last asked the script to switch its own on or off, and which. Only the anti-AFK thread uses these.</summary>
        [JsonIgnore] public DateTime AntiAfkAsked = DateTime.MinValue;
        [JsonIgnore] public bool? AntiAfkAskedFor;

        [JsonIgnore] public NexusConnection Context;

        /// <summary>The other PC of the team this account is on, or null: it is on this one.</summary>
        [JsonIgnore] internal TeamPc Elsewhere;

        public ControlledAccount(Account account)
        {
            LinkedAccount = account;
            Username = LinkedAccount?.Username;
            Status = AccountStatus.Offline;
            LastPing = DateTime.Now.AddSeconds(-20);
        }

        // Guards Status, Context and this account's entry in ContextList, so a connection that is going away can never
        // take a newer one down with it, and two connections arriving together end with exactly one of them in place.
        // Nothing else is locked while it is held, except to put OnConnect and OnDisconnect in the queue of the scripts in the
        // Scripts tab: they hear them in the order they happened, however quickly one follows the other.
        private readonly object ConnectLock = new object();
        private volatile bool ConnectHeard; // those scripts were told about this connection

        // Told at the first thing the client sends, not when the connection opens: only then does Nexus.lua listen, and what
        // a script's OnConnect sends straight away arrives.
        private void TellConnected(NexusConnection From)
        {
            lock (ConnectLock)
            {
                if (Elsewhere != null || ConnectHeard || Status != AccountStatus.Online || !ReferenceEquals(Context, From)) return;

                ConnectHeard = true;
                AppScripts.Happened("OnConnect", this);
            }
        }

        private void TellDisconnected() // under ConnectLock
        {
            if (ConnectHeard) AppScripts.Happened("OnDisconnect", this);

            ConnectHeard = false;
        }

        /// <summary>The account's client connected. Returns null, or why this connection may not be the account's (empty: nothing worth telling).</summary>
        public string Connect(NexusConnection Context, string JobId = null)
        {
            NexusConnection Old = null;
            bool Replaced;

            lock (ConnectLock)
            {
                Replaced = Status == AccountStatus.Online;

                // A client that connects again very quickly can have both let in at once: the newer one stays, whichever comes through first
                if (this.Context != null && Context.Number < this.Context.Number) return "";

                if (Replaced && this.Context?.IsCertain == true && !this.Context.IsClosed && !Context.IsCertain && (DateTime.Now - LastPing).TotalSeconds < NexusServer.SilentSeconds)
                    return $"Refused a second connection for {Username}: its own Roblox is connected, and this one did not come from it. If it is another Roblox of {Username}'s, close the first one.";

                if (JobId != null) InGameJobId = JobId;

                if (Replaced)
                {
                    Old = this.Context;

                    if (Old != null) NexusServer.ContextList.TryRemove(Old, out _);

                    TellDisconnected();
                }

                Status = AccountStatus.Online;
                LastPing = DateTime.Now;
                if (LinkedAccount != null) LinkedAccount.ClosedBySchedule = false; // in a game again, however it got there
                ClientCanReceive = false;
                ScriptAntiAfkState = AntiAfkUnknown; // a new script: it is told again
                AntiAfkAsked = DateTime.MinValue;
                AntiAfkAskedFor = null;
                ScriptRelaunchDelay = null; // a new script session: it asks again if it wants its own
                RelaunchTold = null;

                this.Context = Context;

                NexusServer.ContextList[Context] = this;
            }

            if (Replaced)
            {
                Logger.Warn($"{Username} was already connected; the newer connection takes its place");

                NexusServer.Left(this); // the script behind the older connection is gone: its owner hears it, its waiting requests leave the line
                Old?.Close(); // otherwise the replaced client would stay connected with nothing listening to it

                if (Old != null) NexusServer.TurnsChanged(Old); // one that takes nothing in ends only seconds later: the others do not wait for that
            }

            Logger.Info($"{Username} has connected");

            // Its script starts over and makes its controls again: the ones from its last session go, or each reconnect
            // would add another copy (and blank rows) until the panel is full
            NexusServer.RemoveElementsOf(this);

            NexusServer.Joined(this); // also tells whoever holds this account that it is in the game

            if (!string.IsNullOrEmpty(AutoExecute))
                Task.Run(async () =>
                {
                    // Wait (up to a minute) for the client's first ping, which is when it is ready to run scripts.
                    for (int Waited = 0; !ClientCanReceive && Status == AccountStatus.Online && Waited < 750; Waited++)
                        await Task.Delay(80);

                    if (ClientCanReceive) SendMessage("execute " + AutoExecute);
                });

            return null;
        }

        /// <summary>
        /// The account's client went away. <paramref name="From"/> is the connection that ended: when a newer connection has
        /// taken its place in the meantime, nothing happens. Without it (Account Control stopping) whatever is connected is dropped.
        /// </summary>
        public void Disconnect(NexusConnection From = null)
        {
            lock (ConnectLock)
            {
                if (From != null && !ReferenceEquals(Context, From)) return;
                if (Status == AccountStatus.Offline) return; // already handled; no second goodbye to its owner

                Status = AccountStatus.Offline;
                InGameJobId = null; // it is in no server any more
                ClientCanReceive = false;
                ScriptAntiAfkState = AntiAfkUnknown;

                if (Context != null) NexusServer.ContextList.TryRemove(Context, out _);

                TellDisconnected();
            }

            Logger.Info($"{Username} has disconnected");

            NexusServer.ScriptWent();

            NexusServer.Left(this); // tells whoever holds it, and takes its waiting requests out of the line: its script is gone
        }

        /// <summary>Drops the account's connection, if it has one (it was removed from Account Control).</summary>
        public void Kick()
        {
            NexusConnection Gone;

            lock (ConnectLock) Gone = Context;

            Disconnect();
            Gone?.Close();
        }

        /// <param name="From">The connection the message came in on. Answers go back on it and nowhere else.</param>
        public void HandleMessage(string Message, NexusConnection From = null)
        {
            if (string.IsNullOrEmpty(Message)) return;

            if (!ConnectHeard && From != null) TellConnected(From);

            if (Message.TryParseJson(out Command command) && command?.Name != null)
            {
                command.Payload ??= new System.Collections.Generic.Dictionary<string, string>();

                string Value(string Key) => command.Payload.TryGetValue(Key, out string Found) ? Found : null;

#if DEBUG
                if (command.Name != "ping")
                    Console.WriteLine($"{command.Name}: {Message}");
#endif

                if (command.Name == "ping")
                {
                    LastPing = DateTime.Now;
                    ClientCanReceive = true;

                    if (TeamLink.IsMember) TeamLink.Ping(this, From);
                }
                else if (Elsewhere != null) HandleHive(command, Value, From); // the team is all that an account of another PC has here
                else if (TeamLink.IsMember && From != null && command.Name.StartsWith("Hive.", StringComparison.Ordinal)) TeamLink.Forward(this, command, Message, From);
                else if (HandleHive(command, Value, From) || HandleOwn(command.Name, Value, From)) { }
                else if (command.Name == "Screenshot") TakeScreenshot(Value, From ?? Context, Answering(Value, From));
                else if (command.Name == "AntiAfk")
                {
                    ScriptAntiAfkState = Value("Content") == "on" ? AntiAfkOn : AntiAfkOff;
                    Logger.Info($"{Username}'s script turned its anti-AFK {(ScriptAntiAfk ? "on" : "off")}");
                }
                else if (command.Name == "Log")
                    NexusServer.LogMessage(Value("Kind") == "Warning" ? OutputKind.Warning : OutputKind.Information, Value("Content"), this);
                else if (command.Name == "GetText")
                {
                    NexusConnection Asker = From ?? Context;

                    NexusServer.GetTextFromElement(this, Value("Name"), Text => Asker?.Send($"ElementText:{Text}"));
                }
                else if (command.Name == "SetRelaunch" && double.TryParse(Value("Seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double Delay) && Delay >= 1 && !double.IsInfinity(Delay))
                {
                    Logger.Info($"Relaunch Delay for {Username} has been set to {Delay} through Nexus");
                    ScriptRelaunchDelay = Delay;
                }
                else if (command.Name == "SetAutoRelaunch" && bool.TryParse(Value("Content"), out bool bRelaunch))
                    AutoRelaunch = bRelaunch;
                else if (command.Name == "SetPlaceId" && long.TryParse(Value("Content"), out long lPlaceId))
                    PlaceId = lPlaceId;
                else if (command.Name == "SetJobId" && !string.IsNullOrEmpty(Value("Content")))
                    JobId = Value("Content");
                else if (command.Name == "Echo" && !string.IsNullOrEmpty(Value("Content")))
                {
                    // One client may message the others, but not make them run code: only Account Control itself sends "execute"
                    if (IsExecute(Value("Content")))
                        NexusServer.LogRefusal($"{Username} tried to make every account run a script through Echo; that is not allowed.");
                    else if (IsReserved(Value("Content")))
                        NexusServer.LogRefusal($"{Username} tried to pass a message off as coming from Account Control through Echo; that is not allowed.");
                    else
                        NexusServer.EmitMessage(Value("Content"), true);
                }
                else if (Enum.TryParse(command.Name, out CommandCreateElement elementType) && elementType >= 0 && elementType <= CommandCreateElement.NewLine)
                {
                    if (elementType != CommandCreateElement.NewLine && !(command.Payload.ContainsKey("Name") && command.Payload.ContainsKey("Content")))
                        return;

                    NexusElement Element = new NexusElement { Kind = elementType, Owner = this };

                    if (command.Payload != null)
                    {
                        if (elementType != CommandCreateElement.NewLine && command.Payload.TryGetValue("Name", out string ElementName)) Element.Name = ElementName;
                        if (command.Payload.TryGetValue("Content", out string Content)) Element.Text = NexusElement.Shorten(Content);

                        if (!string.IsNullOrEmpty(Element.Name) && NexusElement.NameProblem(Element.Name) != null) return;

                        try
                        {
                            if (command.Payload.TryGetValue("Margin", out string Margins) && Margins.Split(',').Select(int.Parse).ToArray() is int[] ParsedMargin && ParsedMargin.Length == 4)
                                Element.Margin = ParsedMargin.Select(Each => Math.Clamp(Each, -NexusElement.MaxSize, NexusElement.MaxSize)).ToArray(); // below 0 it can lie over other scripts' controls, but the page shows none outside their own place

                            if (command.Payload.TryGetValue("Size", out string Size) && Size.Split(',').Select(int.Parse).ToArray() is int[] ParsedSize && ParsedSize.Length == 2)
                            {
                                Element.Width = Math.Clamp(ParsedSize[0], 0, NexusElement.MaxSize); // the page cannot show one below 0, nor anything after it
                                Element.Height = Math.Clamp(ParsedSize[1], 0, NexusElement.MaxSize);
                            }
                        }
                        catch (Exception x) when (x is FormatException || x is OverflowException) { } // a script sent sizes that are not numbers; keep the defaults
                    }

                    if (elementType == CommandCreateElement.CreateNumeric)
                    {
                        // Scripts write numbers with a point, whatever this PC's language uses
                        System.Globalization.CultureInfo Plain = System.Globalization.CultureInfo.InvariantCulture;

                        if (!(decimal.TryParse(Element.Text, System.Globalization.NumberStyles.Number, Plain, out decimal Start) && command.Payload.TryGetValue("DecimalPlaces", out string Places) && int.TryParse(Places, out int Decimals) && command.Payload.TryGetValue("Increment", out string Step) && decimal.TryParse(Step, System.Globalization.NumberStyles.Number, Plain, out decimal Increment)))
                            return;

                        Element.Text = Start.ToString(System.Globalization.CultureInfo.CurrentCulture);

                        Element.Decimals = Math.Clamp(Decimals, 0, 10);
                        Element.Increment = Math.Clamp(Increment, -NexusElement.MaxNumber, NexusElement.MaxNumber); // a step must not overflow
                    }

                    NexusServer.AddElement(Element);
                }
            }
        }

        /// <summary>Whether Nexus.lua would run this message as a script: its first word (before a space) is "execute", in any case.</summary>
        private static bool IsExecute(string Message)
        {
            int Space = Message.IndexOf(' ');

            return string.Equals(Space >= 0 ? Message.Substring(0, Space) : Message, "execute", StringComparison.OrdinalIgnoreCase);
        }

        public void SendMessage(string Message)
        {
            if (Status == AccountStatus.Offline) return;

            Context?.Send(Message);
        }
    }
}