using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RAM.NetRouting.Service
{
    /// <summary>
    /// What the routing helper tells the manager, once a second: one line of JSON over a named pipe. It holds no
    /// account names, no cookies and no tokens: process IDs, addresses of game servers and relays, and numbers.
    /// </summary>
    public sealed class RoutingStatus
    {
        /// <summary>"starting", "running", "failed" or "stopped".</summary>
        public string State { get; set; } = "starting";

        /// <summary>Why it failed, written for the user.</summary>
        public string? Error { get; set; }

        /// <summary>The relays in use, by name (never the token).</summary>
        public string Backend { get; set; } = string.Empty;

        public long Captured { get; set; }
        public long Relayed { get; set; }
        public long Injected { get; set; }
        public long PassedThrough { get; set; }
        public long Blocked { get; set; }
        public long Dropped { get; set; }

        /// <summary>The Roblox processes being routed and what each is connected to.</summary>
        public List<InstanceStatus> Instances { get; set; } = new List<InstanceStatus>();

        /// <summary>Each path sessions are using: how far the exit is over it and how much it loses.</summary>
        public List<PathStatus> Paths { get; set; } = new List<PathStatus>();

        /// <summary>Every hop being measured, as text ("this PC to entry ...: 12.0 ms, ...").</summary>
        public List<string> Hops { get; set; } = new List<string>();

        /// <summary>What a connection started now would use.</summary>
        public string? BestNow { get; set; }

        /// <summary>What the router and the relays logged since the last status.</summary>
        public List<string> Log { get; set; } = new List<string>();

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        public static RoutingStatus? FromJson(string line)
        {
            try { return JsonSerializer.Deserialize<RoutingStatus>(line, Json); }
            catch (JsonException) { return null; }
        }
    }

    public sealed class InstanceStatus
    {
        public int Pid { get; set; }

        public List<ConnectionStatus> Connections { get; set; } = new List<ConnectionStatus>();
    }

    public sealed class ConnectionStatus
    {
        public int LocalPort { get; set; }

        /// <summary>The game server, as address:port.</summary>
        public string Server { get; set; } = string.Empty;

        /// <summary>"Relay", "Direct", "Blocked" or "Pending".</summary>
        public string Route { get; set; } = string.Empty;

        /// <summary>
        /// Straight from this PC to the game server and back, by ICMP ping, in milliseconds; null while unknown or
        /// when the server does not answer pings.
        /// </summary>
        public double? DirectPingMs { get; set; }
        public double? DirectJitterMs { get; set; }
        public double? DirectLossPercent { get; set; }

        /// <summary>
        /// From this PC to the exit relay and back over the best path in use, in milliseconds. The leg from the exit
        /// to the game server is not in it: nothing measures that yet.
        /// </summary>
        public double? RelayPingMs { get; set; }

        /// <summary>From the exit relay to the game server and back, as the exit measures it by ping; null while unknown.</summary>
        public double? ExitToServerMs { get; set; }

        /// <summary>The whole relayed path, there and back: <see cref="RelayPingMs"/> plus <see cref="ExitToServerMs"/>. Null until both are known.</summary>
        public double? RelayedPingMs { get; set; }

        /// <summary>The share of the exit's packets lost on every path at once, i.e. what multipath did not save.</summary>
        public double? RelayLossPercent { get; set; }
    }

    public sealed class PathStatus
    {
        public string Name { get; set; } = string.Empty;
        public bool Up { get; set; }
        public int RoundTripMs { get; set; }
        public double LossPercent { get; set; }
        public long Sent { get; set; }
        public long Received { get; set; }
    }

    /// <summary>
    /// Keeps a record of finished game connections, so that what relaying saved can be worked out afterwards. One
    /// line of JSON per connection, in a file on this PC and nowhere else. Anonymous: no account, no user name, no
    /// process ID and no address of the player, only the game server's address and the measurements.
    /// </summary>
    public sealed class RoutingSessionLog
    {
        private sealed class Open
        {
            public DateTime Started = DateTime.UtcNow;
            public DateTime LastSeen = DateTime.UtcNow;
            public string Route = string.Empty;
            public readonly List<double> Direct = new List<double>(), DirectJitter = new List<double>(), DirectLoss = new List<double>(), Relay = new List<double>(), RelayLoss = new List<double>(), Relayed = new List<double>();
        }

        private readonly string _path;
        private readonly Dictionary<string, Open> _open = new Dictionary<string, Open>();

        /// <summary>Connections shorter than this are not games: lookups, measurements, a join that failed.</summary>
        public TimeSpan Shortest { get; set; } = TimeSpan.FromSeconds(20);

        public RoutingSessionLog(string path) => _path = path;

        /// <summary>Takes one status. Connections that were there before and are gone now are written out.</summary>
        public void Observe(RoutingStatus status)
        {
            HashSet<string> present = new HashSet<string>();

            foreach (InstanceStatus instance in status.Instances)
            {
                foreach (ConnectionStatus connection in instance.Connections)
                {
                    if (connection.Route != "Relay" && connection.Route != "Direct") continue;

                    // The process ID tells two clients on the same server apart here; it is not written down.
                    string key = $"{instance.Pid}:{connection.LocalPort}>{connection.Server}";

                    present.Add(key);

                    if (!_open.TryGetValue(key, out Open? open)) _open[key] = open = new Open();

                    open.LastSeen = DateTime.UtcNow;
                    open.Route = connection.Route;

                    if (connection.DirectPingMs is double direct) open.Direct.Add(direct);
                    if (connection.DirectJitterMs is double jitter) open.DirectJitter.Add(jitter);
                    if (connection.DirectLossPercent is double loss) open.DirectLoss.Add(loss);
                    if (connection.RelayPingMs is double relay) open.Relay.Add(relay);
                    if (connection.RelayLossPercent is double relayLoss) open.RelayLoss.Add(relayLoss);
                    if (connection.RelayedPingMs is double relayed) open.Relayed.Add(relayed);
                }
            }

            foreach (string key in _open.Keys.Where(key => !present.Contains(key)).ToArray()) Close(key);
        }

        /// <summary>Writes out everything still open: routing stopped, or the manager is closing.</summary>
        public void Flush()
        {
            foreach (string key in _open.Keys.ToArray()) Close(key);
        }

        private void Close(string key)
        {
            Open open = _open[key];

            _open.Remove(key);

            double seconds = (open.LastSeen - open.Started).TotalSeconds;

            if (seconds < Shortest.TotalSeconds) return;

            string server = key.Substring(key.IndexOf('>') + 1);

            Dictionary<string, object?> record = new Dictionary<string, object?>
            {
                ["started_utc"] = open.Started.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["seconds"] = Math.Round(seconds),
                ["route"] = open.Route,
                ["server"] = server,
                ["direct_ping_ms"] = Average(open.Direct),
                ["direct_jitter_ms"] = Average(open.DirectJitter),
                ["direct_loss_percent"] = Average(open.DirectLoss),
                ["relay_ping_to_exit_ms"] = Average(open.Relay),
                ["relay_loss_percent"] = Average(open.RelayLoss),

                // The whole relayed path (to the exit, and from the exit to the server), and what it saved over the
                // direct route: positive means the relays were faster. Null when either side could not be measured.
                ["relayed_ping_ms"] = Average(open.Relayed),
                ["saved_ms"] = Average(open.Direct) is double direct && Average(open.Relayed) is double viaRelays ? Math.Round(direct - viaRelays, 1) : null,
            };

            try { File.AppendAllText(_path, JsonSerializer.Serialize(record) + Environment.NewLine); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static double? Average(List<double> values) => values.Count == 0 ? null : Math.Round(values.Average(), 1);
    }
}
