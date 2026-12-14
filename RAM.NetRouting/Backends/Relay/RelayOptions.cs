using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RAM.NetRouting.Backends.Multipath;

namespace RAM.NetRouting.Backends.Relay
{
    /// <summary>
    /// One way a session's packets reach its exit: the relay to send to (an entry, or the exit itself) and how to
    /// get there (straight, from a particular network adapter, through a proxy or a tunnel).
    /// </summary>
    public sealed class RelayPath
    {
        public const int DefaultPort = 41820;

        public string RelayHost { get; }

        public int RelayPort { get; }

        /// <summary>Safe to log: never contains credentials or keys.</summary>
        public string Name { get; }

        internal IDatagramPathProvider Provider { get; }

        internal IRouteBackend? CarrierBackend { get; }

        /// <param name="relay">The relay as address[:port]; the port may be left out for the default (41820).</param>
        /// <param name="via">How to get there; null for the normal connection.</param>
        public RelayPath(string relay, MultipathRoute? via = null)
        {
            string text = (relay ?? string.Empty).Trim();
            int colon = text.LastIndexOf(':');
            int port = DefaultPort;

            if (colon >= 0 && (!int.TryParse(text.AsSpan(colon + 1), out port) || port <= 0 || port > 65535))
                throw new FormatException($"'{relay}': a relay is written address:port.");

            RelayHost = colon >= 0 ? text.Substring(0, colon) : text;
            RelayPort = port;

            if (RelayHost.Length == 0 || RelayHost.Contains(':')) throw new FormatException($"'{relay}': a relay is written address:port, with an IPv4 address or a name.");

            MultipathRoute carrier = via ?? MultipathRoute.Direct();

            Provider = carrier.Provider;
            CarrierBackend = carrier.Backend;
            Name = via == null ? $"{RelayHost}:{RelayPort}" : $"{RelayHost}:{RelayPort} via {carrier.Name}";
        }

        /// <summary>For tests: a path with behaviour of its own, such as losing packets.</summary>
        internal RelayPath(string relay, string name, IDatagramPathProvider provider) : this(relay)
        {
            Provider = provider;
            Name = name;
        }

        public override string ToString() => Name;
    }

    public sealed class RelayOptions
    {
        public RelayToken Token { get; }

        /// <summary>The number of the exit relay every session of this backend belongs to. It never changes during a session.</summary>
        public ushort Exit { get; }

        /// <summary>One to four paths. Every packet is sent once on each.</summary>
        public IReadOnlyList<RelayPath> Paths { get; }

        /// <summary>How long the exit has to answer on at least one path when a session is opened without recent proof that it works.</summary>
        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2.5);

        /// <summary>How often each path is pinged. This keeps the path known to the exit and measures it.</summary>
        public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>A path silent this long is reported as down. Packets are still sent on it, so it is back the moment it works.</summary>
        public TimeSpan PathTimeout { get; init; } = TimeSpan.FromSeconds(4);

        /// <summary>When every path has been silent this long the relay counts as lost and the router is told.</summary>
        public TimeSpan RelayTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>How often a path that failed outright (a proxy that hung up, an adapter that went away) is tried again.</summary>
        public TimeSpan ReopenInterval { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// For this long after the exit last answered, a new session starts sending at once instead of waiting for
        /// the exit to answer first. The first packets of a connection then leave without delay. If the exit turns
        /// out to be gone after all, the session fails a moment later and the router does what it does for a lost
        /// relay. Zero always waits.
        /// </summary>
        public TimeSpan TrustFor { get; init; } = TimeSpan.FromSeconds(30);

        public RelayOptions(RelayToken token, ushort exit, IEnumerable<RelayPath> paths)
        {
            Token = token ?? throw new ArgumentNullException(nameof(token));
            Paths = (paths ?? throw new ArgumentNullException(nameof(paths))).ToArray();

            if (exit == 0) throw new ArgumentException("An exit's number is 1 to 65535.", nameof(exit));

            if (Paths.Count < 1 || Paths.Count > RelayFrame.MaxPaths)
                throw new ArgumentException($"A relay backend takes 1 to {RelayFrame.MaxPaths} paths; {Paths.Count} were given.", nameof(paths));

            if (Paths.Any(path => path == null)) throw new ArgumentException("A path is missing.", nameof(paths));

            Exit = exit;
        }

        /// <summary>
        /// Reads a relay configuration file. It holds the token, so it belongs in a folder git ignores
        /// (relay-secrets/ in this repository):
        /// <code>
        /// {
        ///   "token": "the output of: ram-relayd token --key-file master.key --user 1",
        ///   "exit": 1,
        ///   "paths": [
        ///     "198.51.100.4:41820",
        ///     { "relay": "203.0.113.9:41820", "via": "adapter:192.168.43.12" }
        ///   ]
        /// }
        /// </code>
        /// A path is a relay to send through (an entry, or the exit itself), optionally with how to reach it:
        /// "direct", "adapter:IPv4", "socks5://..." or "wireguard:file.conf". "token_file" may name a file that
        /// holds the token instead; a relative name is looked up beside the configuration file.
        /// </summary>
        public static RelayOptions Load(string path)
        {
            string text;

            try { text = File.ReadAllText(path); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { throw new FormatException($"The relay configuration {path} could not be read: {x.Message}"); }

            return Parse(text, Path.GetDirectoryName(Path.GetFullPath(path)));
        }

        public static RelayOptions Parse(string json, string? baseDirectory = null)
        {
            JsonDocument document;

            try { document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
            catch (JsonException x) { throw new FormatException($"The relay configuration is not valid JSON: {x.Message}"); }

            using (document)
            {
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object) throw new FormatException("The relay configuration is a JSON object with \"token\", \"exit\" and \"paths\".");

                string? tokenText = Text(root, "token");

                if (tokenText == null && Text(root, "token_file") is string tokenFile)
                {
                    string full = Path.IsPathRooted(tokenFile) || baseDirectory == null ? tokenFile : Path.Combine(baseDirectory, tokenFile);

                    try { tokenText = File.ReadAllText(full); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { throw new FormatException($"The token file {full} could not be read: {x.Message}"); }
                }

                if (tokenText == null) throw new FormatException("The relay configuration has no \"token\" (or \"token_file\").");

                RelayToken token = RelayToken.Parse(tokenText);

                if (!root.TryGetProperty("exit", out JsonElement exitElement) || !exitElement.TryGetInt32(out int exit) || exit < 1 || exit > 65535)
                    throw new FormatException("The relay configuration needs \"exit\": the exit relay's number, 1 to 65535.");

                if (!root.TryGetProperty("paths", out JsonElement pathsElement) || pathsElement.ValueKind != JsonValueKind.Array || pathsElement.GetArrayLength() == 0)
                    throw new FormatException("The relay configuration needs \"paths\": a list of the relays to send through.");

                List<RelayPath> paths = new List<RelayPath>();

                foreach (JsonElement element in pathsElement.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        paths.Add(new RelayPath(element.GetString()!));
                    }
                    else if (element.ValueKind == JsonValueKind.Object && Text(element, "relay") is string relay)
                    {
                        string? via = Text(element, "via");

                        paths.Add(new RelayPath(relay, via == null ? null : MultipathRoute.Parse(via)));
                    }
                    else
                    {
                        throw new FormatException("Each entry of \"paths\" is a relay address, or an object with \"relay\" and optionally \"via\".");
                    }
                }

                return new RelayOptions(token, (ushort)exit, paths);
            }
        }

        private static string? Text(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    public sealed class RelayPathStatistics
    {
        public string Name { get; init; } = string.Empty;

        /// <summary>The exit has answered on this path recently, in at least one session.</summary>
        public bool Up { get; init; }

        /// <summary>Copies sent on this path.</summary>
        public long Sent { get; init; }

        /// <summary>Copies of the exit's packets that arrived on this path, first or not.</summary>
        public long Received { get; init; }

        /// <summary>How many of the exit's packets this path delivered before any other.</summary>
        public long First { get; init; }

        /// <summary>The last measured round trip to the exit over this path, or -1.</summary>
        public int RoundTripMs { get; init; }

        /// <summary>The share of the exit's packets that never arrived on this path, i.e. that the other paths saved.</summary>
        public double LossPercent { get; init; }
    }

    public sealed class RelayStatistics
    {
        public IReadOnlyList<RelayPathStatistics> Paths { get; init; } = Array.Empty<RelayPathStatistics>();

        /// <summary>Game packets sent towards the exit (each counted once).</summary>
        public long Sent { get; init; }

        /// <summary>Game packets received from the exit and handed to the client (each once).</summary>
        public long Received { get; init; }

        /// <summary>Later copies dropped.</summary>
        public long Duplicates { get; init; }

        public int Sessions { get; init; }

        public override string ToString()
        {
            StringBuilder text = new StringBuilder($"relay: sent {Sent}, received {Received}, duplicates dropped {Duplicates}");

            foreach (RelayPathStatistics path in Paths)
            {
                text.Append($" | {path.Name}: {(path.Up ? "up" : "down")}");

                if (path.RoundTripMs >= 0) text.Append($", {path.RoundTripMs} ms");
                if (Received > 0) text.Append($", first on {path.First}, lost {path.LossPercent:0.#}%");
            }

            return text.ToString();
        }
    }

    /// <summary>What a few probes found out about one path to its relay (one hop: this PC to that relay).</summary>
    public sealed class RelayPathMeasurement
    {
        public string Name { get; init; } = string.Empty;

        public int Sent { get; init; }

        public int Received { get; init; }

        public double AverageMs { get; init; }

        public double JitterMs { get; init; }

        /// <summary>Why nothing could be measured: the path could not be opened, or the relay refused.</summary>
        public string? Error { get; init; }

        public double LossPercent => Sent == 0 ? 100 : 100.0 * (Sent - Received) / Sent;

        public override string ToString() =>
            Error != null ? $"{Name}: {Error}"
            : Received == 0 ? $"{Name}: no answer to {Sent} probes"
            : $"{Name}: {AverageMs:0.0} ms, jitter {JitterMs:0.0} ms, {LossPercent:0.#}% lost ({Received}/{Sent})";
    }
}
