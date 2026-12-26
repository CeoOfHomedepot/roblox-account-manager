using Newtonsoft.Json;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace RBX_Alt_Manager
{
    /// <summary>A server of a game: what Roblox's server list says about it, and what the Servers page finds out afterwards.</summary>
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)] // one null number would otherwise lose the whole page of servers
    public class GameServer : INotifyPropertyChanged
    {
        [JsonProperty("id")] public string JobId { get; set; }
        [JsonProperty("playing")] public int PlayerCount { get; set; }
        [JsonProperty("maxPlayers")] public int Slots { get; set; }
        [JsonProperty("ping")] public int PingMs { get; set; }

        /// <summary>One for each player, to ask for their picture with. Most of what a server takes in memory, so only a player search keeps them.</summary>
        [JsonProperty("playerTokens")] public List<string> PlayerTokens { get; set; }

        /// <summary>What a private server is joined with.</summary>
        [JsonProperty("accessCode")] public string AccessCode { get; set; }

        // Filled in by the app
        [JsonIgnore] public bool IsPrivate { get; set; }
        [JsonIgnore] public string Region { get; set; }
        [JsonIgnore] public string Address { get; set; }
        [JsonIgnore] public bool RegionKnown { get; set; }

        // How the Servers table shows it
        [JsonIgnore] public string Players => $"{PlayerCount}/{Slots}";
        [JsonIgnore] public string Ping => PingMs > 0 ? PingMs.ToString(CultureInfo.InvariantCulture) : string.Empty; // private servers have none
        [JsonIgnore] public string Kind => IsPrivate ? "VIP" : "Public";

        /// <summary>A private server is joined with its access code, any other with its id.</summary>
        [JsonIgnore] public bool JoinsByAccessCode => IsPrivate && !string.IsNullOrEmpty(AccessCode);

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Has the table read every column again. Any thread may call it: WPF passes it on to the interface thread.</summary>
        public void NotifyChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    /// <summary>One page of Roblox's server list.</summary>
    public class ServerPage
    {
        [JsonProperty("data")] public List<GameServer> Servers { get; set; } = new List<GameServer>();

        /// <summary>What to ask for the next page with. Null after the last one.</summary>
        [JsonProperty("nextPageCursor")] public string Next { get; set; }
    }
}
