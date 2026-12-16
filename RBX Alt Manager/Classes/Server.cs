using Newtonsoft.Json;
using System.Collections.Generic;
using System.ComponentModel;

namespace RBX_Alt_Manager
{
    public class ServerData : INotifyPropertyChanged
    {
        public string id { get; set; }
        public int maxPlayers { get; set; }
        public int playing { get; set; }
        public List<string> playerTokens { get; set; }
        public List<object> players { get; set; }
        public string fps { get; set; }
        public int ping { get; set; }
        public string name;
        public long vipServerId;
        public string accessCode;
        public string type;
        public string region;
        public string ip;
        public bool regionLoaded;

        public event PropertyChangedEventHandler PropertyChanged;

        // What the Servers page shows in its columns. None of this is part of Roblox's JSON.
        [JsonIgnore] public string Players => $"{playing}/{maxPlayers}";
        [JsonIgnore] public string Ping => ping > 0 ? ping.ToString() : string.Empty;
        [JsonIgnore] public string Region => region;
        [JsonIgnore] public string Type => type;

        /// <summary>A private server this account can open with its access code. Others are joined by job id like any server.</summary>
        [JsonIgnore] public bool JoinsByAccessCode => type == "VIP" && !string.IsNullOrEmpty(accessCode);

        /// <summary>Redraws this server's row after its region or ping was filled in. Safe to call from any thread.</summary>
        public void NotifyChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        public ServerData()
        {
        }

        public ServerData(string id, int maxPlayers, int playing, string fps, int ping)
        {
            this.id = id;
            this.maxPlayers = maxPlayers;
            this.playing = playing;
            this.fps = fps;
            this.ping = ping;
        }
    }
    public class ServersInfo
    {
        public string previousPageCursor;
        public string nextPageCursor;
        public List<ServerData> data;

        public ServersInfo()
        {
            previousPageCursor = "_";
            nextPageCursor = "_";
            data = new List<ServerData>();
        }
    }
}