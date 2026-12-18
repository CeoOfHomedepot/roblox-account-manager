using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Backends.Relay;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Routing;

namespace RAM.NetRouting.Service
{
    public sealed class RoutingHostOptions
    {
        /// <summary>The pipe the manager listens on for status and sends "stop" over.</summary>
        public string PipeName { get; init; } = string.Empty;

        /// <summary>The relay configuration (JSON, see <see cref="RelayOptions.Load"/> and <see cref="RelayNetworkOptions.Load"/>).</summary>
        public string RelayConfiguration { get; init; } = string.Empty;

        /// <summary>The processes to route, by name.</summary>
        public string ProcessName { get; init; } = "RobloxPlayerBeta";

        /// <summary>Always use the relays and block game traffic when they are gone, instead of falling back to the normal route.</summary>
        public bool Force { get; init; }

        /// <summary>
        /// The manager's process: when it is gone, so is the reason to keep routing. It is also the only process that
        /// may use the pipe; others running as the same user are disconnected at once. 0: no such check (tests).
        /// </summary>
        public int ParentProcessId { get; init; }

        /// <summary>
        /// The game addresses to route, one network per line (see <see cref="AddressRanges.Parse"/>), instead of the
        /// list built into this version. Null: the built-in list.
        /// </summary>
        public string? DestinationsFile { get; init; }

        /// <summary>The user the manager runs as (a SID), who may connect to the pipe. The helper's own user always may.</summary>
        public string? AllowUser { get; init; }

        /// <summary>For tests: a router on a stand-in for the driver.</summary>
        internal Func<PidRouter>? RouterFactory { get; init; }
    }

    /// <summary>
    /// The half of routing that needs administrator rights, in a process of its own: it owns the driver and the
    /// router, and tells the manager (which runs without those rights, as Roblox must) what is going on.
    /// It takes one instruction over the pipe, "stop", and nothing else.
    /// </summary>
    public sealed class RoutingHost
    {
        private readonly RoutingHostOptions _options;
        private readonly ConcurrentQueue<string> _log = new ConcurrentQueue<string>();
        private readonly ConcurrentDictionary<uint, PingHistory> _pings = new ConcurrentDictionary<uint, PingHistory>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        public RoutingHost(RoutingHostOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            if (string.IsNullOrWhiteSpace(options.PipeName)) throw new ArgumentException("A pipe name is required.", nameof(options));
        }

        public void Stop() => _stop.Cancel();

        /// <summary>Routes until told to stop or until the manager is gone. Returns 0, or 1 if routing could not start.</summary>
        public async Task<int> RunAsync()
        {
            IRouteBackend? backend = null;
            PidRouter? router = null;
            RoutingStatus failure = new RoutingStatus { State = "failed" };

            try
            {
                string text = File.ReadAllText(_options.RelayConfiguration);

                if (RelayNetworkOptions.IsNetwork(text))
                {
                    RelayNetworkBackend network = new RelayNetworkBackend(RelayNetworkOptions.Load(_options.RelayConfiguration));

                    network.Log += Note;
                    backend = network;
                }
                else
                {
                    RelayBackend relays = new RelayBackend(RelayOptions.Load(_options.RelayConfiguration));

                    relays.Log += Note;
                    backend = relays;
                }

                RouterOptions routerOptions = new RouterOptions();

                if (!string.IsNullOrEmpty(_options.DestinationsFile))
                {
                    routerOptions = new RouterOptions { Destinations = AddressRanges.Parse(File.ReadAllText(_options.DestinationsFile)) };

                    Note($"Game addresses: {routerOptions.Destinations.Ranges.Count} networks from {Path.GetFileName(_options.DestinationsFile)}");
                }

                router = _options.RouterFactory?.Invoke() ?? new PidRouter(routerOptions);
                router.Log += (level, message) => Note(level == RouterLogLevel.Info ? message : $"{level}: {message}");
                router.FlowDecided += decision => Note(decision.ToString());
                router.Faulted += error => { failure.Error = error.Message; _stop.Cancel(); };

                if (!router.IsRunning) router.Start();

                router.AssignByName(_options.ProcessName, new RoutePolicy(backend) { ForceIpIsolation = _options.Force });
            }
            catch (Exception x) when (x is RouterException || x is FormatException || x is IOException || x is UnauthorizedAccessException)
            {
                failure.Error = x.Message;
            }

            try
            {
                _ = Task.Run(WatchParentAsync);

                if (failure.Error != null)
                {
                    // Nothing is routed, but the manager still has to be told why. Stay just long enough for that.
                    _stop.CancelAfter(TimeSpan.FromSeconds(30));

                    await ServeAsync(() => failure).ConfigureAwait(false);

                    return 1;
                }

                // Pinging the game servers directly is a comparison for the user, and it goes out from this PC's own
                // address. With "always use the relays" that is exactly what must not happen, so there is none.
                if (!_options.Force) _ = Task.Run(() => PingLoopAsync(router!));

                await ServeAsync(() => Describe(router!, backend!)).ConfigureAwait(false);

                // The router died under us: say so before leaving.
                return failure.Error == null ? 0 : 1;
            }
            finally
            {
                if (router != null && _options.RouterFactory == null) await router.DisposeAsync().ConfigureAwait(false);
                if (backend != null) await backend.DisposeAsync().ConfigureAwait(false);
            }
        }

        private void Note(string message)
        {
            _log.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");

            while (_log.Count > 500) _log.TryDequeue(out _);
        }

        // ---- the pipe --------------------------------------------------------------------------------------------

        /// <summary>One client at a time; when it goes away the next may connect. Status goes out every second.</summary>
        private async Task ServeAsync(Func<RoutingStatus> describe)
        {
            while (!_stop.IsCancellationRequested)
            {
                NamedPipeServerStream pipe;

                try { pipe = CreatePipe(); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    try { await Task.Delay(500, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }

                    continue;
                }

                using (pipe)
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);

                        // The pipe is open to the manager's user, so any program of that user could connect. Only the
                        // manager that started this helper is listened to.
                        if (_options.ParentProcessId > 0 && ClientProcessId(pipe) != _options.ParentProcessId)
                        {
                            Note("Refused a connection to the routing helper from a program other than the manager.");

                            pipe.Disconnect();

                            continue;
                        }

                        _ = Task.Run(() => ReadCommandsAsync(pipe));

                        using StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

                        while (!_stop.IsCancellationRequested && pipe.IsConnected)
                        {
                            RoutingStatus status = describe();

                            while (status.Log.Count < 200 && _log.TryDequeue(out string? line)) status.Log.Add(line);

                            await writer.WriteLineAsync(status.ToJson().AsMemory(), _stop.Token).ConfigureAwait(false);
                            await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                        }

                        // A last word, so the manager shows "stopped" rather than a helper that vanished.
                        if (pipe.IsConnected) await writer.WriteLineAsync(new RoutingStatus { State = "stopped" }.ToJson()).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            if (pipe.IsConnected)
                            {
                                byte[] last = Encoding.UTF8.GetBytes(new RoutingStatus { State = "stopped" }.ToJson() + "\n");

                                pipe.Write(last, 0, last.Length);
                            }
                        }
                        catch (IOException) { }
                        catch (ObjectDisposedException) { }

                        return;
                    }
                    catch (IOException) { } // the manager went away; wait for it to come back
                }
            }
        }

        private NamedPipeServerStream CreatePipe()
        {
            // Only the helper's own user and the manager's user may open it: what goes over it is harmless, but
            // "stop" is still an instruction, and status is nobody else's business.
            PipeSecurity security = new PipeSecurity();

            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));

            if (!string.IsNullOrEmpty(_options.AllowUser))
            {
                try { security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(_options.AllowUser), PipeAccessRights.ReadWrite, AccessControlType.Allow)); }
                catch (ArgumentException) { }
            }

            return NamedPipeServerStreamAcl.Create(_options.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

        private static long ClientProcessId(NamedPipeServerStream pipe) => GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) ? id : -1;

        private async Task ReadCommandsAsync(NamedPipeServerStream pipe)
        {
            try
            {
                using StreamReader reader = new StreamReader(pipe, Encoding.UTF8, false, 256, leaveOpen: true);

                while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is string line)
                {
                    if (line.Trim() == "stop") _stop.Cancel();
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task WatchParentAsync()
        {
            if (_options.ParentProcessId <= 0) return;

            try
            {
                using Process parent = Process.GetProcessById(_options.ParentProcessId);

                await parent.WaitForExitAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (ArgumentException) { }            // gone already
            catch (OperationCanceledException) { return; }
            catch (InvalidOperationException) { }

            _stop.Cancel();
        }

        // ---- what is going on ------------------------------------------------------------------------------------

        private RoutingStatus Describe(PidRouter router, IRouteBackend backend)
        {
            RouterStatistics counters = router.Statistics;

            RoutingStatus status = new RoutingStatus
            {
                State = "running",
                Backend = backend.Name,
                Captured = counters.Captured,
                Relayed = counters.Relayed,
                Injected = counters.Injected,
                PassedThrough = counters.PassedThrough,
                Blocked = counters.Blocked,
                Dropped = counters.Dropped,
            };

            IEnumerable<RelayStatistics> used = backend switch
            {
                RelayNetworkBackend network => network.GetStatistics().Select(entry => entry.Statistics),
                RelayBackend relays => new[] { relays.GetStatistics() },
                _ => Array.Empty<RelayStatistics>(),
            };

            double? relayPing = null, relayLoss = null;

            foreach (RelayStatistics statistics in used)
            {
                foreach (RelayPathStatistics path in statistics.Paths)
                {
                    status.Paths.Add(new PathStatus { Name = path.Name, Up = path.Up, RoundTripMs = path.RoundTripMs, LossPercent = Math.Round(path.LossPercent, 1), Sent = path.Sent, Received = path.Received });

                    if (path.Up && path.RoundTripMs >= 0 && (relayPing == null || path.RoundTripMs < relayPing)) relayPing = path.RoundTripMs;
                }

                // A packet is lost to the client only if every path lost it; with the paths' losses independent
                // that is their product.
                if (statistics.Received > 0 && statistics.Paths.Count > 0)
                    relayLoss = Math.Round(100 * statistics.Paths.Select(path => path.LossPercent / 100).Aggregate(1.0, (all, one) => all * one), 2);
            }

            if (backend is RelayNetworkBackend measured)
            {
                status.Hops.AddRange(measured.GetMeasurements().Select(hop => hop.ToString()));
                status.BestNow = measured.Choose()?.ToString();
            }

            foreach (IGrouping<uint, RouterConnection> process in router.GetConnections().GroupBy(connection => connection.ProcessId))
            {
                InstanceStatus instance = new InstanceStatus { Pid = (int)process.Key };

                foreach (RouterConnection connection in process)
                {
                    ConnectionStatus described = new ConnectionStatus
                    {
                        LocalPort = connection.LocalPort,
                        Server = $"{Ipv4Udp.ToIPAddress(connection.RemoteAddress)}:{connection.RemotePort}",
                        Route = connection.Route.ToString(),
                    };

                    if (_pings.TryGetValue(connection.RemoteAddress, out PingHistory? history)) history.Fill(described);

                    if (connection.Route == FlowRoute.Relay)
                    {
                        described.RelayPingMs = relayPing;
                        described.RelayLossPercent = relayLoss;

                        // The last leg, from the exit to this server, as the exit itself measures it.
                        if (backend is RelayNetworkBackend exits && exits.GetServerLeg(connection.RemoteAddress) is RelayHopMeasurement leg && leg.LossPercent < 100)
                        {
                            described.ExitToServerMs = Math.Round(leg.RoundTripMs, 1);

                            if (relayPing != null) described.RelayedPingMs = Math.Round(relayPing.Value + leg.RoundTripMs, 1);
                        }
                    }

                    instance.Connections.Add(described);
                }

                status.Instances.Add(instance);
            }

            // A routed process with no connection yet is still worth showing.
            foreach (int pid in router.AssignedProcesses)
                if (!status.Instances.Any(instance => instance.Pid == pid)) status.Instances.Add(new InstanceStatus { Pid = pid });

            return status;
        }

        // ---- the direct route, for comparison --------------------------------------------------------------------

        private sealed class PingHistory
        {
            private readonly Queue<double> _results = new Queue<double>(); // negative = no answer

            public long LastWanted = Environment.TickCount64;

            public void Add(double roundTrip)
            {
                lock (_results)
                {
                    _results.Enqueue(roundTrip);

                    while (_results.Count > 20) _results.Dequeue();
                }
            }

            public void Fill(ConnectionStatus connection)
            {
                double[] results;

                lock (_results) results = _results.ToArray();

                if (results.Length == 0) return;

                double[] answered = results.Where(result => result >= 0).ToArray();

                connection.DirectLossPercent = Math.Round(100.0 * (results.Length - answered.Length) / results.Length, 1);

                if (answered.Length == 0) return;

                connection.DirectPingMs = Math.Round(answered.Average(), 1);
                connection.DirectJitterMs = answered.Length < 2 ? 0 : Math.Round(answered.Zip(answered.Skip(1), (a, b) => Math.Abs(a - b)).Average(), 1);
            }
        }

        /// <summary>
        /// Pings each game server a routed client is talking to, straight from this PC, every two seconds. ICMP is not
        /// captured by the router, so this always measures the normal route. Some servers do not answer pings; then
        /// there is simply no figure.
        /// </summary>
        private async Task PingLoopAsync(PidRouter router)
        {
            using Ping ping = new Ping();

            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    long now = Environment.TickCount64;

                    foreach (uint server in router.GetConnections().Where(connection => connection.Route != FlowRoute.Pending).Select(connection => connection.RemoteAddress).Distinct().Take(32))
                    {
                        PingHistory history = _pings.GetOrAdd(server, _ => new PingHistory());

                        history.LastWanted = now;

                        try
                        {
                            PingReply reply = await ping.SendPingAsync(Ipv4Udp.ToIPAddress(server), 1000).ConfigureAwait(false);

                            history.Add(reply.Status == IPStatus.Success ? reply.RoundtripTime : -1);
                        }
                        catch (PingException) { history.Add(-1); }
                        catch (InvalidOperationException) { }
                    }

                    foreach (KeyValuePair<uint, PingHistory> entry in _pings)
                        if (now - entry.Value.LastWanted > 60000) _pings.TryRemove(entry.Key, out _);

                    await Task.Delay(2000, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>The manager's end of the pipe: receives status, can ask the helper to stop.</summary>
    public sealed class RoutingClient : IDisposable
    {
        private readonly string _pipeName;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private NamedPipeClientStream? _pipe;

        /// <summary>Raised on a background thread for every status the helper sends.</summary>
        public event Action<RoutingStatus>? StatusReceived;

        /// <summary>The helper is gone: it stopped, was closed, or never came up. The text says which, for the user.</summary>
        public event Action<string>? Disconnected;

        public RoutingClient(string pipeName) => _pipeName = pipeName;

        /// <summary>Connects (waiting up to <paramref name="timeout"/> for the helper to come up) and listens until the helper is gone.</summary>
        public async Task RunAsync(TimeSpan timeout)
        {
            string reason = "The routing helper stopped.";

            try
            {
                NamedPipeClientStream pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

                _pipe = pipe;

                await pipe.ConnectAsync((int)timeout.TotalMilliseconds, _stop.Token).ConfigureAwait(false);

                using StreamReader reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);

                while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is string line)
                {
                    RoutingStatus? status = RoutingStatus.FromJson(line);

                    if (status != null) StatusReceived?.Invoke(status);
                }
            }
            catch (TimeoutException) { reason = "The routing helper did not start. It needs administrator rights: the Windows prompt has to be answered with Yes."; }
            catch (OperationCanceledException) { reason = "Routing was stopped."; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { reason = "The routing helper is running as a different user and cannot be reached."; }
            catch (ObjectDisposedException) { }

            Disconnected?.Invoke(reason);
        }

        /// <summary>Asks the helper to stop routing and exit. Normal routing is back the moment it does.</summary>
        public void RequestStop()
        {
            try
            {
                NamedPipeClientStream? pipe = _pipe;

                if (pipe == null || !pipe.IsConnected) return;

                byte[] command = Encoding.UTF8.GetBytes("stop\n");

                pipe.Write(command, 0, command.Length);
                pipe.Flush();
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _pipe?.Dispose();
        }
    }
}
