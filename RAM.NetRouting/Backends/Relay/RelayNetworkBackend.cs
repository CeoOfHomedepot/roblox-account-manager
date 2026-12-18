using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;

namespace RAM.NetRouting.Backends.Relay
{
    /// <summary>The relays a user may use: every entry and every exit, and the token for them.</summary>
    public sealed class RelayNetworkOptions
    {
        public RelayToken Token { get; }

        /// <summary>The exits, by number and address.</summary>
        public IReadOnlyList<(ushort Id, string Address)> Exits { get; }

        /// <summary>The entries, by address.</summary>
        public IReadOnlyList<string> Entries { get; }

        /// <summary>How many paths a session uses at once: the best this many of the ones that work.</summary>
        public int PathsPerSession { get; init; } = 2;

        /// <summary>Always use this exit, whatever the measurements say. 0 lets them decide.</summary>
        public ushort PinnedExit { get; init; }

        /// <summary>How often every relay is probed, and every entry asked what it measures towards the exits.</summary>
        public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>How long a probe may go unanswered before it counts as lost.</summary>
        public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>How long a session's opening waits for the first measurements when none exist yet.</summary>
        public TimeSpan FirstMeasurementTimeout { get; init; } = TimeSpan.FromSeconds(2.5);

        /// <summary>Adjusts the options of the sessions' own backends (timeouts); for tests.</summary>
        internal Func<RelayOptions, RelayOptions>? Configure { get; init; }

        /// <summary>How a relay is reached; for tests, which put delay and loss in the way.</summary>
        internal Func<string, IDatagramPathProvider>? Carrier { get; init; }

        public RelayNetworkOptions(RelayToken token, IEnumerable<(ushort Id, string Address)> exits, IEnumerable<string>? entries = null)
        {
            Token = token ?? throw new ArgumentNullException(nameof(token));
            Exits = (exits ?? throw new ArgumentNullException(nameof(exits))).ToArray();
            Entries = (entries ?? Array.Empty<string>()).ToArray();

            if (Exits.Count == 0) throw new ArgumentException("At least one exit is needed.", nameof(exits));
            if (Exits.Any(exit => exit.Id == 0)) throw new ArgumentException("An exit's number is 1 to 65535.", nameof(exits));
            if (Exits.Select(exit => exit.Id).Distinct().Count() != Exits.Count) throw new ArgumentException("Two exits have the same number.", nameof(exits));

            // Checks the addresses now rather than at the first probe.
            foreach ((ushort _, string address) in Exits) _ = new RelayPath(address);
            foreach (string address in Entries) _ = new RelayPath(address);
        }

        /// <summary>
        /// Reads the list of relays from a JSON file. It holds the token, so it belongs in relay-secrets/:
        /// <code>
        /// {
        ///   "token_file": "user1.token",
        ///   "exits":   [ { "id": 1, "address": "203.0.113.9:41820" }, { "id": 2, "address": "198.51.100.7:41820" } ],
        ///   "entries": [ "198.51.100.4:41820", "192.0.2.33:41820" ]
        /// }
        /// </code>
        /// Optional: "paths" (how many at once, default 2) and "exit" (always use that one).
        /// </summary>
        public static RelayNetworkOptions Load(string path)
        {
            string text;

            try { text = File.ReadAllText(path); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { throw new FormatException($"The relay configuration {path} could not be read: {x.Message}"); }

            return Parse(text, Path.GetDirectoryName(Path.GetFullPath(path)));
        }

        /// <summary>Whether a configuration lists relays to choose from ("exits"), rather than fixed paths.</summary>
        public static bool IsNetwork(string json)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

                return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("exits", out _);
            }
            catch (JsonException) { return false; }
        }

        public static RelayNetworkOptions Parse(string json, string? baseDirectory = null)
        {
            JsonDocument document;

            try { document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
            catch (JsonException x) { throw new FormatException($"The relay configuration is not valid JSON: {x.Message}"); }

            using (document)
            {
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object) throw new FormatException("The relay configuration is a JSON object with \"token\", \"exits\" and \"entries\".");

                string? tokenText = Text(root, "token");

                if (tokenText == null && Text(root, "token_file") is string tokenFile)
                {
                    string full = Path.IsPathRooted(tokenFile) || baseDirectory == null ? tokenFile : Path.Combine(baseDirectory, tokenFile);

                    try { tokenText = File.ReadAllText(full); }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { throw new FormatException($"The token file {full} could not be read: {x.Message}"); }
                }

                if (tokenText == null) throw new FormatException("The relay configuration has no \"token\" (or \"token_file\").");

                RelayToken token = RelayToken.Parse(tokenText);

                if (!root.TryGetProperty("exits", out JsonElement exitsElement) || exitsElement.ValueKind != JsonValueKind.Array || exitsElement.GetArrayLength() == 0)
                    throw new FormatException("The relay configuration needs \"exits\": a list of { \"id\": number, \"address\": \"host:port\" }.");

                List<(ushort, string)> exits = new List<(ushort, string)>();

                foreach (JsonElement element in exitsElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("id", out JsonElement id) || !id.TryGetInt32(out int number) || number < 1 || number > 65535 || Text(element, "address") is not string address)
                        throw new FormatException("Each exit is written { \"id\": 1 to 65535, \"address\": \"host:port\" }.");

                    exits.Add(((ushort)number, address));
                }

                List<string> entries = new List<string>();

                if (root.TryGetProperty("entries", out JsonElement entriesElement))
                {
                    if (entriesElement.ValueKind != JsonValueKind.Array) throw new FormatException("\"entries\" is a list of relay addresses.");

                    foreach (JsonElement element in entriesElement.EnumerateArray())
                        entries.Add(element.ValueKind == JsonValueKind.String ? element.GetString()! : throw new FormatException("Each entry is a relay address, written \"host:port\"."));
                }

                int paths = 2, pinned = 0;

                if (root.TryGetProperty("paths", out JsonElement pathsElement) && (!pathsElement.TryGetInt32(out paths) || paths < 1 || paths > RelayFrame.MaxPaths))
                    throw new FormatException($"\"paths\" is how many paths a session uses at once: 1 to {RelayFrame.MaxPaths}.");

                if (root.TryGetProperty("exit", out JsonElement exitElement) && (!exitElement.TryGetInt32(out pinned) || !exits.Any(exit => exit.Item1 == pinned)))
                    throw new FormatException("\"exit\" names the exit to always use, by its number; it must be one of \"exits\".");

                try { return new RelayNetworkOptions(token, exits, entries) { PathsPerSession = paths, PinnedExit = (ushort)pinned }; }
                catch (ArgumentException x) { throw new FormatException(x.Message); }
            }
        }

        private static string? Text(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    /// <summary>What the last probes say about one hop.</summary>
    public sealed class RelayHopMeasurement
    {
        /// <summary>"this PC to exit 1 (203.0.113.9:41820)", or "entry 198.51.100.4:41820 to exit 1".</summary>
        public string Hop { get; init; } = string.Empty;

        /// <summary>Probes the figures rest on; 0 means nothing is known.</summary>
        public int Samples { get; init; }

        public double RoundTripMs { get; init; }

        public double JitterMs { get; init; }

        public double LossPercent { get; init; }

        /// <summary>Measured, and losing less than half of what is sent.</summary>
        public bool Usable => Samples > 0 && LossPercent < 50;

        /// <summary>
        /// One number to compare hops by, in milliseconds: the round trip, plus twice the jitter, plus ten for every
        /// percent lost. A steady 40 ms beats a 30 ms that wobbles by 10 or drops one packet in a hundred.
        /// </summary>
        public double Cost => RoundTripMs + 2 * JitterMs + 10 * LossPercent;

        public override string ToString() =>
            Samples == 0 ? $"{Hop}: not measured" : $"{Hop}: {RoundTripMs:0.0} ms, jitter {JitterMs:0.0} ms, {LossPercent:0.#}% lost";
    }

    /// <summary>One way to an exit, and what it is expected to cost.</summary>
    public sealed class RelayRoute
    {
        /// <summary>"exit 1 directly" or "exit 1 through entry 198.51.100.4:41820".</summary>
        public string Description { get; init; } = string.Empty;

        public ushort Exit { get; init; }

        /// <summary>The relay the client sends to: an entry, or the exit itself.</summary>
        public string FirstHop { get; init; } = string.Empty;

        /// <summary>The cost of the hops added up (see <see cref="RelayHopMeasurement.Cost"/>); lower is better.</summary>
        public double Cost { get; init; }

        public override string ToString() => $"{Description} (cost {Cost:0.0})";
    }

    /// <summary>The exit and paths the next session would get.</summary>
    public sealed class RelaySelection
    {
        public ushort Exit { get; init; }

        /// <summary>Best first.</summary>
        public IReadOnlyList<RelayRoute> Paths { get; init; } = Array.Empty<RelayRoute>();

        public override string ToString() => string.Join(" + ", Paths.Select(path => path.ToString()));
    }

    /// <summary>
    /// Routes through whichever of the user's relays are best right now.
    ///
    /// Every relay is probed all the time, and every entry is asked what it measures towards each exit. From that,
    /// each way to each exit has a cost: straight to the exit, or through an entry (this PC to the entry, plus the
    /// entry to the exit). When a session opens it gets the exit with the cheapest way to it and the cheapest paths
    /// to that exit, and keeps them for as long as it lives: the game server knows a client by its exit, and a
    /// session that changed exit would be a session that ended. The next session chooses afresh.
    /// </summary>
    public sealed class RelayNetworkBackend : IRouteBackend
    {
        private const int Window = 32;
        private const int InfoRecord = 14;
        private const int MaxExits = 32;
        private const int MeasureRecord = 12;
        private const int MaxWatched = 16;

        private readonly RelayNetworkOptions _options;
        private readonly Hop[] _hops;
        private readonly ConcurrentDictionary<string, RelayBackend> _backends = new ConcurrentDictionary<string, RelayBackend>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly long _started = Environment.TickCount64;
        private readonly ConcurrentDictionary<uint, long> _watched = new ConcurrentDictionary<uint, long>();
        private string? _lastChoice;
        private int _disposed;

        public RelayNetworkBackend(RelayNetworkOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            List<Hop> hops = new List<Hop>();

            foreach ((ushort id, string address) in options.Exits) hops.Add(new Hop(this, hops.Count, address, id));
            foreach (string address in options.Entries) hops.Add(new Hop(this, hops.Count, address, 0));

            _hops = hops.ToArray();

            Name = $"relay network ({options.Exits.Count} exit{(options.Exits.Count == 1 ? "" : "s")}, {options.Entries.Count} entr{(options.Entries.Count == 1 ? "y" : "ies")})";

            _ = Task.Run(ProbeLoopAsync);
        }

        public string Name { get; }

        public RouteBackendKind Kind => RouteBackendKind.Relay;

        /// <summary>Which exit and paths sessions are given, when that changes, and what the sessions' paths report.</summary>
        public event Action<string>? Log;

        /// <summary>Every hop that is being measured: this PC to each relay, and each entry to each exit.</summary>
        public IReadOnlyList<RelayHopMeasurement> GetMeasurements()
        {
            List<RelayHopMeasurement> result = new List<RelayHopMeasurement>();

            foreach (Hop hop in _hops) result.Add(hop.Measure($"this PC to {hop.Label}"));

            foreach (Hop hop in _hops.Where(hop => hop.ExitId == 0))
                foreach ((ushort _, RelayHopMeasurement onward) in hop.Onward()) result.Add(onward);

            return result;
        }

        /// <summary>
        /// How far a game server is from the exit that sessions are using (or would use): the last leg of the relayed
        /// path, measured by the exit itself with ping. Asking is what makes the exits measure that server, so the
        /// first answers are null; it stays measured for as long as someone keeps asking. Null too when the exit
        /// cannot ping (it says so when it starts) or the server does not answer pings.
        /// </summary>
        public RelayHopMeasurement? GetServerLeg(uint serverAddress)
        {
            if (_watched.Count < MaxWatched || _watched.ContainsKey(serverAddress)) _watched[serverAddress] = Environment.TickCount64;

            // The exits games are on now; failing that, the one a new game would get.
            List<ushort> exits = _backends.Values.Where(backend => backend.GetStatistics().Sessions > 0).Select(backend => backend.Exit).Distinct().ToList();

            if (exits.Count == 0 && Choose() is RelaySelection selection) exits.Add(selection.Exit);

            foreach (ushort exit in exits)
            {
                RelayHopMeasurement? leg = _hops.FirstOrDefault(hop => hop.ExitId == exit)?.ServerLeg(serverAddress);

                if (leg != null && leg.Samples > 0) return leg;
            }

            return null;
        }

        /// <summary>Every way to every exit that works right now, cheapest first.</summary>
        public IReadOnlyList<RelayRoute> GetRoutes()
        {
            List<RelayRoute> routes = new List<RelayRoute>();

            foreach (Hop exit in _hops.Where(hop => hop.ExitId != 0))
            {
                RelayHopMeasurement direct = exit.Measure(string.Empty);

                if (direct.Usable)
                    routes.Add(new RelayRoute { Exit = exit.ExitId, FirstHop = exit.Address, Cost = direct.Cost, Description = $"exit {exit.ExitId} directly" });

                foreach (Hop entry in _hops.Where(hop => hop.ExitId == 0))
                {
                    RelayHopMeasurement first = entry.Measure(string.Empty);

                    if (!first.Usable) continue;

                    foreach ((ushort id, RelayHopMeasurement onward) in entry.Onward())
                        if (id == exit.ExitId && onward.Usable)
                            routes.Add(new RelayRoute { Exit = id, FirstHop = entry.Address, Cost = first.Cost + onward.Cost, Description = $"exit {id} through {entry.Label}" });
                }
            }

            return routes.OrderBy(route => route.Cost).ToArray();
        }

        /// <summary>What a session opened now would get, or null while no way to any exit works.</summary>
        public RelaySelection? Choose()
        {
            IReadOnlyList<RelayRoute> routes = GetRoutes();

            if (_options.PinnedExit != 0) routes = routes.Where(route => route.Exit == _options.PinnedExit).ToArray();
            if (routes.Count == 0) return null;

            // The exit is the one with the single cheapest way to it; the paths are the cheapest ways to that exit.
            ushort exit = routes[0].Exit;

            return new RelaySelection { Exit = exit, Paths = routes.Where(route => route.Exit == exit).Take(Math.Clamp(_options.PathsPerSession, 1, RelayFrame.MaxPaths)).ToArray() };
        }

        public async ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken) =>
            await (await SelectAsync(cancellationToken).ConfigureAwait(false)).OpenRelayAsync(sink, cancellationToken).ConfigureAwait(false);

        public async ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken) =>
            await (await SelectAsync(cancellationToken).ConfigureAwait(false)).OpenProbeChannelAsync(address, port, cancellationToken).ConfigureAwait(false);

        /// <summary>The backend for the exit and paths that are best now. One per distinct choice, kept for its sessions' lifetime.</summary>
        private async Task<RelayBackend> SelectAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            RelaySelection? selection = Choose();

            // Right after starting there is nothing to choose from yet, or only what answered first. Wait until every
            // relay has had its chance to answer, but no longer than a slow one deserves.
            long deadline = _started + (long)_options.FirstMeasurementTimeout.TotalMilliseconds;

            while ((selection == null || !_hops.All(hop => hop.Settled)) && Environment.TickCount64 < deadline)
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);

                selection = Choose();
            }

            if (selection == null)
                throw new RouterException(RouterError.RelayUnreachable,
                    "None of the relays can be used right now. " + string.Join("; ", GetMeasurements().Select(hop => hop.ToString())) +
                    ". Check that the relays are running and their UDP port is open, and the token: a relay stays silent to a token it does not know.");

            string key = selection.Exit + "|" + string.Join("|", selection.Paths.Select(path => path.FirstHop));

            RelayBackend backend = _backends.GetOrAdd(key, _ =>
            {
                RelayOptions options = new RelayOptions(_options.Token, selection.Exit, selection.Paths.Select(PathTo));

                RelayBackend created = new RelayBackend(_options.Configure?.Invoke(options) ?? options);

                created.Log += Report;

                return created;
            });

            // The relays on these paths answered probes a moment ago: the session need not wait for the exit again.
            backend.NoteAnswer();

            string described = selection.ToString();

            if (Interlocked.Exchange(ref _lastChoice, described) != described) Report($"new sessions use {described}");

            return backend;
        }

        private RelayPath PathTo(RelayRoute route) =>
            _options.Carrier == null ? new RelayPath(route.FirstHop) : new RelayPath(route.FirstHop, route.FirstHop, _options.Carrier(route.FirstHop));

        /// <summary>Sessions and traffic over every exit and set of paths that has been used.</summary>
        public IReadOnlyList<(string Route, RelayStatistics Statistics)> GetStatistics() =>
            _backends.Values.Select(backend => (backend.Name, backend.GetStatistics())).ToArray();

        private async Task ProbeLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    foreach (Hop hop in _hops) await hop.ProbeAsync(_stop.Token).ConfigureAwait(false);

                    await Task.Delay(_options.ProbeInterval, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Report(string message)
        {
            try { Log?.Invoke(message); }
            catch { /* a faulty listener must not break routing */ }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _stop.Cancel();

            foreach (Hop hop in _hops) hop.Close();
            foreach (RelayBackend backend in _backends.Values) await backend.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>One relay as seen from this PC: the probes sent to it and what came back.</summary>
        private sealed class Hop : IDatagramPathSink
        {
            private struct Probe
            {
                public uint Sequence;
                public long Sent;        // tick count, 0 = never
                public double RoundTrip; // ms, negative = unanswered
            }

            private readonly RelayNetworkBackend _owner;
            private readonly int _index;
            private readonly RelayPath _target;
            private readonly IDatagramPathProvider _provider;
            private readonly ulong _session = (ulong)Random.Shared.NextInt64() | 1;
            private readonly Probe[] _probes = new Probe[Window];
            private readonly byte[] _buffer = new byte[64 + RelayFrame.Overhead + 1 + MaxExits * InfoRecord];
            private readonly object _gate = new object();
            private Dictionary<ushort, RelayHopMeasurement> _onward = new Dictionary<ushort, RelayHopMeasurement>();
            private readonly Dictionary<uint, RelayHopMeasurement> _serverLegs = new Dictionary<uint, RelayHopMeasurement>();
            private IDatagramPath? _path;
            private IPEndPoint? _endpoint;
            private uint _sequence;
            private int _rounds;

            public readonly string Address;
            public readonly ushort ExitId;

            public string Label => ExitId != 0 ? $"exit {ExitId} ({Address})" : $"entry {Address}";

            /// <summary>Answered (and, for an entry, said what it measures), or been given long enough to: it can be chosen by.</summary>
            public bool Settled
            {
                get
                {
                    lock (_gate)
                        return (_probes.Any(probe => probe.Sent != 0 && probe.RoundTrip >= 0) && (ExitId != 0 || _onward.Count > 0)) || _rounds >= 3;
                }
            }

            public Hop(RelayNetworkBackend owner, int index, string address, ushort exitId)
            {
                _owner = owner;
                _index = index;
                _target = new RelayPath(address);
                _provider = owner._options.Carrier?.Invoke(_target.Name) ?? _target.Provider;
                Address = _target.Name;
                ExitId = exitId;

                for (int i = 0; i < _probes.Length; i++) _probes[i].RoundTrip = -1;
            }

            public async Task ProbeAsync(CancellationToken cancellationToken)
            {
                try
                {
                    if (_path == null)
                    {
                        if (_endpoint == null)
                        {
                            IPAddress? address = IPAddress.TryParse(_target.RelayHost, out IPAddress? literal)
                                ? literal
                                : (await Dns.GetHostAddressesAsync(_target.RelayHost, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false)).FirstOrDefault();

                            if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
                            {
                                lock (_gate) _rounds++;

                                return;
                            }

                            _endpoint = new IPEndPoint(address, _target.RelayPort);
                        }

                        _path = await _provider.OpenPathAsync(_endpoint, _index, this, cancellationToken).ConfigureAwait(false);
                    }

                    lock (_gate)
                    {
                        uint sequence = ++_sequence;

                        _probes[sequence % Window] = new Probe { Sequence = sequence, Sent = Environment.TickCount64 | 1, RoundTrip = -1 };
                        _rounds++;

                        BinaryPrimitives.WriteInt64BigEndian(_buffer.AsSpan(64 + RelayFrame.HeaderLength), Stopwatch.GetTimestamp());

                        Send(RelayFrameType.Probe, sequence, 8);

                        // An entry is also asked what it measures towards the exits. The question is as long as the
                        // longest answer: a relay never answers with more than it was sent.
                        if (ExitId == 0)
                        {
                            _buffer.AsSpan(64 + RelayFrame.HeaderLength, 1 + MaxExits * InfoRecord).Clear();

                            Send(RelayFrameType.Info, sequence, 1 + MaxExits * InfoRecord);
                        }
                        else
                        {
                            // An exit is asked how far each game server in use is from it.
                            long now = Environment.TickCount64;

                            foreach (KeyValuePair<uint, long> watched in _owner._watched)
                            {
                                if (now - watched.Value > 30000)
                                {
                                    _owner._watched.TryRemove(watched.Key, out _);
                                    _serverLegs.Remove(watched.Key);

                                    continue;
                                }

                                _buffer.AsSpan(64 + RelayFrame.HeaderLength, MeasureRecord).Clear();

                                Send(RelayFrameType.Measure, sequence, MeasureRecord, watched.Key);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception x) when (x is RouterException || x is SocketException || x is IOException || x is ObjectDisposedException)
                {
                    lock (_gate) _rounds++;

                    Close();
                }
            }

            private void Send(RelayFrameType type, uint sequence, int payloadLength, uint address = 0)
            {
                RelayHeader header = new RelayHeader { Type = type, User = _owner._options.Token.User, Session = _session, Sequence = sequence, Time = RelayFrame.UnixTime(), Address = address, PayloadLength = payloadLength };

                _path?.Send(_buffer, 64, RelayFrame.Write(_buffer.AsSpan(64), in header, _owner._options.Token));
            }

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                if (!RelayFrame.TryRead(buffer.AsSpan(offset, length), _owner._options.Token, out RelayHeader header) || header.Session != _session) return;

                ReadOnlySpan<byte> payload = buffer.AsSpan(offset + RelayFrame.HeaderLength, header.PayloadLength);

                if (header.Type == RelayFrameType.ProbeReply && payload.Length == 8)
                {
                    double elapsed = Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(payload)).TotalMilliseconds;

                    lock (_gate)
                    {
                        ref Probe probe = ref _probes[header.Sequence % Window];

                        if (probe.Sequence == header.Sequence && probe.RoundTrip < 0) probe.RoundTrip = elapsed;
                    }
                }
                else if (header.Type == RelayFrameType.InfoReply && payload.Length >= 1)
                {
                    Dictionary<ushort, RelayHopMeasurement> onward = new Dictionary<ushort, RelayHopMeasurement>();

                    for (int i = 0, at = 1; i < payload[0] && at + InfoRecord <= payload.Length; i++, at += InfoRecord)
                    {
                        ushort exit = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(at));

                        onward[exit] = new RelayHopMeasurement
                        {
                            Hop = $"entry {Address} to exit {exit}",
                            Samples = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(at + 2)),
                            LossPercent = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(at + 4)) / 10.0,
                            RoundTripMs = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(at + 6)) / 1000.0,
                            JitterMs = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(at + 10)) / 1000.0,
                        };
                    }

                    lock (_gate) _onward = onward;
                }
                else if (header.Type == RelayFrameType.MeasureReply && payload.Length >= MeasureRecord)
                {
                    RelayHopMeasurement leg = new RelayHopMeasurement
                    {
                        Hop = $"exit {ExitId} to game server {Packets.Ipv4Udp.ToIPAddress(header.Address)}",
                        Samples = BinaryPrimitives.ReadUInt16BigEndian(payload),
                        LossPercent = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2)) / 10.0,
                        RoundTripMs = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4)) / 1000.0,
                        JitterMs = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8)) / 1000.0,
                    };

                    lock (_gate) _serverLegs[header.Address] = leg;
                }
            }

            public void OnPathFaulted(int path, RouterException error) => Close();

            /// <summary>What this exit last said about the way from it to a game server; null if it has said nothing.</summary>
            public RelayHopMeasurement? ServerLeg(uint serverAddress)
            {
                lock (_gate) return _serverLegs.TryGetValue(serverAddress, out RelayHopMeasurement? leg) ? leg : null;
            }

            /// <summary>What an entry says about each exit, as of its last answer.</summary>
            public (ushort Exit, RelayHopMeasurement Measurement)[] Onward()
            {
                Dictionary<ushort, RelayHopMeasurement> onward;

                lock (_gate) onward = _onward;

                return onward.Select(pair => (pair.Key, pair.Value)).ToArray();
            }

            /// <summary>Loss counts probes that have had their chance to be answered; one sent a moment ago is not lost yet.</summary>
            public RelayHopMeasurement Measure(string hop)
            {
                long now = Environment.TickCount64;
                long timeout = (long)_owner._options.ProbeTimeout.TotalMilliseconds;
                int decided = 0, lost = 0, answered = 0, steps = 0;
                double total = 0, jitter = 0, previous = -1;

                lock (_gate)
                {
                    // Oldest first, so that jitter compares each probe with the one before it.
                    for (int i = 1; i <= Window; i++)
                    {
                        Probe probe = _probes[(_sequence + (uint)i) % Window];

                        if (probe.Sent == 0) continue;

                        if (probe.RoundTrip >= 0)
                        {
                            decided++;
                            answered++;
                            total += probe.RoundTrip;

                            if (previous >= 0) { jitter += Math.Abs(probe.RoundTrip - previous); steps++; }

                            previous = probe.RoundTrip;
                        }
                        else if (now - probe.Sent >= timeout)
                        {
                            decided++;
                            lost++;
                        }
                    }
                }

                return new RelayHopMeasurement
                {
                    Hop = hop,
                    Samples = decided,
                    RoundTripMs = answered == 0 ? 0 : total / answered,
                    JitterMs = steps == 0 ? 0 : jitter / steps,
                    LossPercent = decided == 0 ? 0 : 100.0 * lost / decided,
                };
            }

            public void Close()
            {
                IDatagramPath? path = Interlocked.Exchange(ref _path, null);

                path?.Dispose();
            }
        }
    }
}
