using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System.ComponentModel;
using System;
using System.Linq;
using System.Threading.Tasks;
using WebSocketSharp.Net.WebSockets;
using static RBX_Alt_Manager.Program;

namespace RBX_Alt_Manager.Nexus
{
    public class ControlledAccount : INotifyPropertyChanged
    {
        /// <summary>Raised when something the Account Control list shows changes. May come from any thread.</summary>
        public event PropertyChangedEventHandler PropertyChanged;

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

        private AccountStatus _Status;
        private string _InGameJobId;
        private bool _IsChecked, _AutoRelaunch;

        [JsonIgnore] public Account LinkedAccount;
        [JsonIgnore] public AccountStatus Status { get => _Status; set { _Status = value; Changed(nameof(Status)); Changed(nameof(IsOnline)); } }
        [JsonIgnore] public bool IsOnline => _Status == AccountStatus.Online;

        [JsonIgnore] public DateTime LastPing;

        public string Username { get; set; }
        public string AutoExecute = "";

        public long PlaceId;
        public string JobId;
        [JsonIgnore] public string InGameJobId { get => _InGameJobId; set { _InGameJobId = value; Changed(nameof(InGameJobId)); } }
        public double RelaunchDelay = 30;

        public bool AutoRelaunch { get => _AutoRelaunch; set { _AutoRelaunch = value; Changed(nameof(AutoRelaunch)); } }

        /// <summary>Ticked in the list: commands and scripts are sent to ticked accounts.</summary>
        public bool IsChecked { get => _IsChecked; set { _IsChecked = value; Changed(nameof(IsChecked)); } }
        public bool ClientCanReceive;

        [JsonIgnore] public WebSocketContext Context;

        public ControlledAccount(Account account)
        {
            LinkedAccount = account;
            Username = LinkedAccount?.Username;
            Status = AccountStatus.Offline;
            LastPing = DateTime.Now.AddSeconds(-20);
        }

        public void Connect(WebSocketContext Context)
        {
            if (Status == AccountStatus.Online)
            {
                Logger.Warn($"{Username} was already connected, disconnecting...");
                Disconnect();
            }

            Status = AccountStatus.Online;
            LastPing = DateTime.Now;

            this.Context = Context;

            NexusServer.ContextList[Context] = this;

            Logger.Info($"{Username} has connected");

            if (!string.IsNullOrEmpty(AutoExecute))
                Task.Run(async () =>
                {
                    // Wait (up to a minute) for the client's first ping, which is when it is ready to run scripts.
                    for (int Waited = 0; !ClientCanReceive && Status == AccountStatus.Online && Waited < 750; Waited++)
                        await Task.Delay(80);

                    if (ClientCanReceive) SendMessage("execute " + AutoExecute);
                });
        }

        public void Disconnect()
        {
            Logger.Info($"{Username} has disconnected");

            Status = AccountStatus.Offline;
            ClientCanReceive = false;

            if (Context != null) NexusServer.ContextList.TryRemove(Context, out _);
        }

        public void HandleMessage(string Message)
        {
            if (string.IsNullOrEmpty(Message)) return;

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
                }
                else if (command.Name == "Log")
                    NexusServer.LogMessage(Value("Content"));
                else if (command.Name == "GetText")
                    SendMessage($"ElementText:{NexusServer.GetTextFromElement(Value("Name"))}");
                else if (command.Name == "SetRelaunch" && double.TryParse(Value("Seconds"), out double Delay))
                {
                    Logger.Info($"Relaunch Delay for {Username} has been set to {Delay} through Nexus");
                    RelaunchDelay = Delay;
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
                    else
                        NexusServer.EmitMessage(Value("Content"), true);
                }
                else if (Enum.TryParse(command.Name, out CommandCreateElement elementType))
                {
                    if (elementType != CommandCreateElement.NewLine && !(command.Payload.ContainsKey("Name") && command.Payload.ContainsKey("Content")))
                        return;

                    NexusElement Element = new NexusElement { Kind = elementType };

                    if (command.Payload != null)
                    {
                        if (command.Payload.TryGetValue("Name", out string ElementName)) Element.Name = ElementName;
                        if (command.Payload.TryGetValue("Content", out string Content)) Element.Text = Content;

                        try
                        {
                            if (command.Payload.TryGetValue("Margin", out string Margins) && Margins.Split(',').Select(int.Parse).ToArray() is int[] ParsedMargin && ParsedMargin.Length == 4)
                                Element.Margin = ParsedMargin;

                            if (command.Payload.TryGetValue("Size", out string Size) && Size.Split(',').Select(int.Parse).ToArray() is int[] ParsedSize && ParsedSize.Length == 2)
                            {
                                Element.Width = ParsedSize[0];
                                Element.Height = ParsedSize[1];
                            }
                        }
                        catch (FormatException) { } // a script sent sizes that are not numbers; keep the defaults
                    }

                    if (elementType == CommandCreateElement.CreateNumeric)
                    {
                        if (!(decimal.TryParse(Element.Text, out _) && command.Payload.TryGetValue("DecimalPlaces", out string Places) && int.TryParse(Places, out int Decimals) && command.Payload.TryGetValue("Increment", out string Step) && decimal.TryParse(Step, out decimal Increment)))
                            return;

                        Element.Decimals = Decimals;
                        Element.Increment = Increment;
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

            Context?.WebSocket.Send(Message);
        }
    }
}