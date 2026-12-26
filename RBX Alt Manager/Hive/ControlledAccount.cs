using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System.ComponentModel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static RBX_Alt_Manager.Program;

namespace RBX_Alt_Manager.Hive
{
    public partial class ControlledAccount : INotifyPropertyChanged
    {
        /// <summary>Raised when something the Account Control list shows changes. May come from any thread.</summary>
        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        private string _InGameJobId, _Username;
        private bool _IsOnline, _IsChecked, _AutoRelaunch;

        /// <summary>The account on the Accounts page. The saved list only has its username, and finds it again by that.</summary>
        [JsonIgnore] public Account Listing;

        /// <summary>Its username on Roblox, which is also what its client says it is.</summary>
        [JsonIgnore] public string Username { get => _Username; set { _Username = value; Changed(nameof(Username)); Changed(nameof(ShownName)); } }

        // In the file it goes by the name its account has now: that is how it is found again
        [JsonProperty("Username")] private string SavedName { get => string.IsNullOrEmpty(Listing?.Username) ? Username : Listing.Username; set => Username = value; }

        /// <summary>What to call it on screen.</summary>
        [JsonIgnore] public string ShownName => Listing != null ? AccountManager.DisplayName(Listing) : AccountManager.State.HideUsernames ? AccountManager.MaskedName(Username, null) : Username;

        /// <summary>Whether its client is connected to Account Control, which is not the same as being in a game on Roblox. The Stats tab looks again when it is set.</summary>
        [JsonIgnore] public bool IsOnline { get => _IsOnline; set { _IsOnline = value; Changed(nameof(IsOnline)); HiveServer.StatsChanged(); } }

        /// <summary>The server it is in, as its client said when it connected; null while it is not connected.</summary>
        [JsonIgnore] public string InGameJobId { get => _InGameJobId; set { _InGameJobId = HiveServer.Drawable(value); Changed(nameof(InGameJobId)); } }
        /// <summary>
        /// Seconds this account's script asked for with SetRelaunch: how long it may go without a ping before Auto Relaunch
        /// launches it again. Null means the global "Relaunch delay" setting. Only lasts for the script session that set it:
        /// cleared when the account connects again or is relaunched, so a script that stops asking falls back to the setting.
        /// </summary>
        [JsonIgnore] public double? ScriptRelaunchDelay;

        /// <summary>How long (seconds) the account may go without a ping before Auto Relaunch launches it again.</summary>
        [JsonIgnore] public double RelaunchDelay => ScriptRelaunchDelay ?? HiveServer.RelaunchDelay;

        /// <summary>When Auto Relaunch last launched this account; presence is not trusted until the launch has had time to load.</summary>
        [JsonIgnore] public DateTime LastRelaunch = DateTime.MinValue;

        /// <summary>Which notification about Auto Relaunch was the last (true: launched again, false: it could not be), so one that keeps failing is told once. Null once it is in a game again.</summary>
        [JsonIgnore] public bool? RelaunchTold;

        internal bool PlaceMissed;  // it was said that Auto Relaunch has no place to launch it into
        internal long AskAgainAt;   // Roblox said it is in a game: when to ask again, by Environment.TickCount64
        internal string RenamedTo;  // the new name it was last saved with, while it still goes by the old one here

        public bool AutoRelaunch { get => _AutoRelaunch; set { _AutoRelaunch = value; if (value && Listing != null) Listing.ClosedBySchedule = false; Changed(nameof(AutoRelaunch)); } }

        /// <summary>Ticked in the list: commands and scripts are sent to ticked accounts.</summary>
        public bool IsChecked { get => _IsChecked; set { _IsChecked = value; Changed(nameof(IsChecked)); } }
        /// <summary>The script it runs each time it connects.</summary>
        public string AutoExecute = string.Empty;

        /// <summary>Where Auto Relaunch launches it into. Without a Job ID that is any server of the place.</summary>
        [JsonProperty("PlaceId")] public long RelaunchPlace;
        [JsonProperty("JobId")] public string RelaunchJob = string.Empty;

        /// <summary>When its script last said that it is still there.</summary>
        [JsonIgnore] public DateTime LastSign;

        /// <summary>Its script pinged on this connection, so it listens: what was sent earlier could have been lost.</summary>
        [JsonIgnore] public volatile bool ScriptListens;

        public const int AntiAfkUnknown = -1, AntiAfkOff = 0, AntiAfkOn = 1;

        /// <summary>What the account's script last said about keeping the account from being kicked for being idle (anti-AFK, Settings). Unknown again when it connects again.</summary>
        [JsonIgnore] public volatile int ScriptAntiAfkState = AntiAfkUnknown;

        /// <summary>The script said it keeps the account awake.</summary>
        [JsonIgnore] public bool ScriptAntiAfk => ScriptAntiAfkState == AntiAfkOn;

        /// <summary>When anti-AFK last asked the script to switch its own on or off, and which. Only the anti-AFK thread uses these.</summary>
        [JsonIgnore] public DateTime AntiAfkAsked = DateTime.MinValue;
        [JsonIgnore] public bool? AntiAfkAskedFor;

        [JsonIgnore] public HiveConnection Context;

        /// <summary>The other PC of the team this account is on, or null: it is on this one.</summary>
        [JsonIgnore] internal TeamPc Elsewhere;

        // The only one: Newtonsoft uses it too, with null, and fills in the rest from the file.
        public ControlledAccount(Account Of)
        {
            (Listing, Username) = (Of, Of?.Username);
            LastSign = DateTime.Now.AddSeconds(-20); // Auto Relaunch waits out most of its delay after the app starts
        }

        // The connection that still has to get the AutoExecute script, and until when (Environment.TickCount64). It belongs to that
        // one connection: with two in quick succession only the newer one's script runs it. Under ConnectLock.
        private const int AutoExecuteWithinMs = 60000;
        private HiveConnection AutoExecuteOn;
        private long AutoExecuteUntil;

        // Guards IsOnline, Context and this account's entry in ContextList, so a connection that is going away can never
        // take a newer one down with it, and two connections arriving together end with exactly one of them in place.
        // Nothing else is locked while it is held, except to put OnConnect and OnDisconnect in the queue of the scripts in the
        // Scripts tab: they hear them in the order they happened, however quickly one follows the other.
        private readonly object ConnectLock = new object();
        private volatile bool ConnectHeard; // those scripts were told about this connection

        // Told at the first thing the client sends, not when the connection opens: only then does Hive.lua listen, and what
        // a script's OnConnect sends straight away arrives.
        private void TellConnected(HiveConnection From)
        {
            lock (ConnectLock)
            {
                if (Elsewhere != null || ConnectHeard || !IsOnline || !ReferenceEquals(Context, From)) return;

                ConnectHeard = true;
                AppScripts.Happened("OnConnect", this);
            }
        }

        private void TellDisconnected() // under ConnectLock
        {
            if (ConnectHeard) AppScripts.Happened("OnDisconnect", this);

            ConnectHeard = false;
        }

        /// <summary>A client of this account came in. Null when it is taken, otherwise why not (empty when nobody has to know).</summary>
        public string Arrive(HiveConnection New, string Server = null)
        {
            HiveConnection Replaced;

            lock (ConnectLock)
            {
                HiveConnection Present = Context;

                if (Present != null && New.Number < Present.Number) return string.Empty; // two came in side by side: the newer one stays

                Replaced = IsOnline ? Present : null;

                // Another script could say that it is this account. The account's own Roblox keeps its place for as long as it answers.
                if (Replaced != null && Replaced.IsCertain && !Replaced.IsClosed && !New.IsCertain && (DateTime.Now - LastSign).TotalSeconds < HiveServer.SilentSeconds)
                    return $"Refused a second connection for {Username}: its own Roblox is connected, and this one did not come from it. If it is another Roblox of {Username}'s, close the first one.";

                if (Replaced != null)
                {
                    HiveServer.ContextList.TryRemove(Replaced, out _);
                    TellDisconnected();
                }

                if (Server != null) InGameJobId = Server;

                ForgetScript();

                // What the last script asked for ended with it
                ScriptRelaunchDelay = null;
                AntiAfkAskedFor = null;
                AntiAfkAsked = DateTime.MinValue;
                RelaunchTold = null;
                LastSign = DateTime.Now;

                if (Listing != null) Listing.ClosedBySchedule = false;

                AutoExecuteOn = New;
                AutoExecuteUntil = Environment.TickCount64 + AutoExecuteWithinMs;

                Context = New;
                HiveServer.ContextList[New] = this;
                IsOnline = true;
            }

            if (Replaced != null)
            {
                Logger.Warn($"Account Control: {Username} connected again while it was still connected; the older connection is closed");

                HiveServer.Left(this);
                Replaced.Close();
                HiveServer.TurnsChanged(Replaced);
            }

            Logger.Info($"Account Control: {Username} connected");

            HiveServer.RemoveElementsOf(this); // its script makes them again: copies would fill the panel
            HiveServer.Joined(this);

            return null;
        }

        private void ForgetScript() // what is only so while one is connected
        {
            ScriptAntiAfkState = AntiAfkUnknown;
            ScriptListens = false;
        }

        /// <summary>The account's client went away. With From only when that is still the account's connection.</summary>
        public void Leave(HiveConnection From = null)
        {
            lock (ConnectLock)
            {
                if (!IsOnline || (From != null && !ReferenceEquals(From, Context))) return; // replaced, or said already

                IsOnline = false;
                ForgetScript();
                InGameJobId = null;
                AutoExecuteOn = null;

                if (Context != null) HiveServer.ContextList.TryRemove(Context, out _);

                TellDisconnected();
            }

            Logger.Info($"Account Control: {Username} disconnected");

            HiveServer.ScriptWent();
            HiveServer.Left(this);
        }

        /// <summary>Drops the account's connection, if it has one (it was removed from Account Control).</summary>
        public void Kick()
        {
            HiveConnection Gone;

            lock (ConnectLock) Gone = Context;

            Leave();
            Gone?.Close();
        }

        /// <summary>
        /// One message of the account's client. Each connection's own task calls this, for one message after the other, so it must
        /// not wait for the interface. What cannot be read, or is not known, is ignored: older and newer scripts connect too.
        /// </summary>
        public void Receive(string Message, HiveConnection From = null)
        {
            if (Message is null or "") return;

            if (!ConnectHeard && From != null) TellConnected(From);

            if (!Message.TryParseJson(out Command Sent) || Sent?.Asked == null) return;

            Sent.Values ??= new Dictionary<string, string>();

            string Value(string Key) => Sent.Values.TryGetValue(Key, out string Found) ? Found : null;

            if (Sent.Asked == "ping") { Pinged(From); return; }

            if (Elsewhere != null) { HandleHive(Sent, Value, From); return; } // on another PC: it only has the team here

            if (From != null && TeamLink.IsMember && Sent.Asked.StartsWith("Hive.", StringComparison.Ordinal)) { TeamLink.Forward(this, Sent, Message, From); return; }

            if (HandleHive(Sent, Value, From) || HandleOwn(Sent.Asked, Value, From)) return;

            string Content = Value("Content");

            switch (Sent.Asked)
            {
                case "Screenshot":
                    TakeScreenshot(Value, From ?? Context, Answering(Value, From));
                    break;

                case "AntiAfk":
                    int State = Content == "on" ? AntiAfkOn : AntiAfkOff;

                    if (ScriptAntiAfkState == State) break; // said again: once is enough for the log

                    ScriptAntiAfkState = State;
                    Logger.Info($"Account Control: {Username}'s script turned its anti-AFK {(ScriptAntiAfk ? "on" : "off")}");
                    break;

                case "Log":
                    HiveServer.AddOutput(Value("Kind") == nameof(OutputKind.Warning) ? OutputKind.Warning : OutputKind.Information, Content, this);
                    break;

                case "GetText":
                    HiveConnection Asker = From ?? Context; // a newer one did not ask

                    HiveServer.GetTextFromElement(this, Value("Name"), Text => Asker?.Send("ElementText:" + Text));
                    break;

                case "SetRelaunch":
                    if (!double.TryParse(Value("Seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Seconds) || !double.IsFinite(Seconds) || Seconds < 1 || ScriptRelaunchDelay == Seconds) break; // a script may say the same every second

                    ScriptRelaunchDelay = Seconds;
                    Logger.Info($"Account Control: {Username}'s script set its relaunch delay to {Seconds.ToString(CultureInfo.InvariantCulture)} s");
                    break;

                // These three are only written to the disk when the list is saved the next time: a script may call them every second
                case "SetAutoRelaunch":
                    if (bool.TryParse(Content, out bool Relaunches)) AutoRelaunch = Relaunches;
                    break;

                case "SetPlaceId":
                    if (long.TryParse(Content, NumberStyles.Integer, CultureInfo.InvariantCulture, out long Place)) RelaunchPlace = Place;
                    break;

                case "SetJobId":
                    if (!string.IsNullOrEmpty(Content) && Content.Length <= MaxJobId && !Content.Any(char.IsControl)) RelaunchJob = Content; // it goes into the log and the launch link
                    break;

                case "Echo" when !string.IsNullOrEmpty(Content):
                    Echo(Content);
                    break;

                case "NewLine":
                    HiveServer.AddElement(new HiveElement { Kind = ControlKind.NewLine, Owner = this }); // never with a name: that would take it from a control
                    break;

                default: // the newer controls come as Panel.Create
                    if (ControlKinds.ByScriptName.TryGetValue(Sent.Asked, out ControlKind Kind) && Kind < ControlKind.Toggle) MakeElement(Kind, Value);
                    break;
            }
        }

        private const int MaxJobId = 1000; // a private server's link fits too

        private void Pinged(HiveConnection From)
        {
            ScriptListens = true;
            LastSign = DateTime.Now;

            if (TeamLink.IsMember) TeamLink.Ping(this, From);

            HiveConnection Now = From ?? Context;

            if (Now == null) return;

            lock (ConnectLock)
            {
                if (!ReferenceEquals(AutoExecuteOn, Now)) return;

                AutoExecuteOn = null;

                if (Environment.TickCount64 > AutoExecuteUntil) return;
            }

            string Script = AutoExecute; // as it is now, not as it was when it connected

            if (!string.IsNullOrWhiteSpace(Script)) Now.Send("execute " + Script);
        }

        // One client may send the others a message, but not have them run code or believe that Account Control said it
        private void Echo(string Message)
        {
            if (IsExecute(Message)) HiveServer.LogRefusal($"{Username} tried to make every account run a script through Echo; that is not allowed.");
            else if (IsReserved(Message)) HiveServer.LogRefusal($"{Username} tried to pass a message off as coming from Account Control through Echo; that is not allowed.");
            else HiveServer.Broadcast(Message, true);
        }

        private void MakeElement(ControlKind Kind, Func<string, string> Value)
        {
            string Name = Value("Name"), Content = Value("Content");

            if (Content == null || HiveElement.NameProblem(Name) != null) return;

            HiveElement Made = new HiveElement { Kind = Kind, Owner = this, Id = Name };

            if (WholeNumbers(Value("Margin"), 4, -HiveElement.MaxSize) is int[] Edges) Made.Margin = Edges;

            if (WholeNumbers(Value("Size"), 2, 0) is int[] Size)
            {
                Made.Width = Size[0];
                Made.Height = Size[1];
            }

            if (Kind == ControlKind.NumberBox)
            {
                // As scripts write numbers, whatever language this PC has. Lua writes a large one as 1e+20
                static bool Read(string Text, out decimal Number) => decimal.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out Number);

                decimal Step = 1;
                int Places = 0;

                if (!Read(Content, out _)) return;
                if (Value("Increment") is string By && !Read(By, out Step)) return;
                if (Value("DecimalPlaces") is string After && !int.TryParse(After, NumberStyles.Integer, CultureInfo.InvariantCulture, out Places)) return;

                Made.Decimals = Math.Clamp(Places, 0, 10);
                Made.Increment = Math.Clamp(Step, -HiveElement.MaxNumber, HiveElement.MaxNumber);
                Made.SetValue(Content); // in this PC's language, as the page's number box writes it
            }
            else Made.Text = HiveElement.Shorten(Content);

            HiveServer.AddElement(Made);
        }

        // "1,2,3,4" as that many numbers, each brought within its limits. Null when it is anything else
        private static int[] WholeNumbers(string Text, int Count, int Least)
        {
            string[] Parts = Text?.Split(',');

            if (Parts?.Length != Count) return null;

            int[] Read = new int[Count];

            for (int i = 0; i < Count; i++)
            {
                if (!int.TryParse(Parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int Number)) return null;

                Read[i] = Math.Clamp(Number, Least, HiveElement.MaxSize);
            }

            return Read;
        }

        /// <summary>Whether Hive.lua would run this message as a script: its first word (before a space) is "execute", in any case.</summary>
        private static bool IsExecute(string Message)
        {
            int Space = Message.IndexOf(' ');

            return string.Equals(Space >= 0 ? Message.Substring(0, Space) : Message, "execute", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Sends a text to the account's client, if it is connected. Returns at once: it is only put in the connection's queue.</summary>
        public void Tell(string Message)
        {
            if (IsOnline) Context?.Send(Message);
        }

        /// <summary>The same for a text that is UTF-8 already and goes to others as well.</summary>
        internal void Tell(byte[] Data)
        {
            if (IsOnline) Context?.Send(Data);
        }
    }
}