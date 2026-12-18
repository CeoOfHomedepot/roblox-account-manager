using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Probing;

namespace RAM.NetRouting.Routing
{
    /// <summary>
    /// Routes the Roblox gameplay traffic (UDP to ports 49152-65535) of chosen processes through a relay of their
    /// own, and leaves everything else on the machine alone.
    ///
    /// How a packet is tied to a process: the network layer, where packets can be captured and re-injected, does not
    /// know which process a packet belongs to. The socket and flow layers do, and report it before the first packet
    /// of a socket reaches the network layer. So three WinDivert handles work together:
    ///
    ///   SOCKET  bind/connect/close events  -> local UDP port belongs to process N   (known before anything is sent)
    ///   FLOW    flow established/deleted   -> the same, confirmed per connection
    ///   NETWORK outbound UDP, game ports   -> the packets themselves, looked up by local port
    ///
    /// What happens to a captured packet (see PidRouter.Forwarding.cs):
    ///
    ///   not from a routed process     re-injected untouched
    ///   route still being decided     held (a few packets, a fraction of a second), then sent the way chosen
    ///   direct                        re-injected untouched
    ///   relay                         handed to the process's backend (SOCKS5 or WireGuard)
    ///   relay down, isolation on      dropped: an isolated process never falls back to the ISP route
    ///
    /// Replies come back through the backend and are injected as inbound packets from the game server, with their
    /// checksums recomputed, so the client never notices that its traffic took another road.
    ///
    /// The process using this class must be elevated: WinDivert does not work otherwise.
    /// </summary>
    public sealed partial class PidRouter : IAsyncDisposable
    {
        private readonly RouterOptions _options;
        private readonly IDivertFactory _factory;
        private readonly object _lifecycle = new object();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        // Local UDP port -> owning process ID, per address family. The lookup on every packet is one array read.
        private readonly PortOwners _owners = new PortOwners();

        // Local UDP port -> state of that socket, for routed processes only.
        private readonly LocalSocket?[] _sockets = new LocalSocket?[65536];

        private readonly ConcurrentDictionary<uint, ProcessRoute> _routes = new ConcurrentDictionary<uint, ProcessRoute>();
        private readonly ConcurrentDictionary<(string Backend, uint Address), CachedDecision> _decisions = new ConcurrentDictionary<(string, uint), CachedDecision>();

        private readonly long _ownerLookupTicks;
        private readonly int _ownerGraceMs;

        private IPacketDivert? _network;
        private IEventDivert? _socketEvents;
        private IEventDivert? _flowEvents;
        private Thread? _captureThread, _socketThread, _flowThread;
        private Timer? _sweeper;
        private int _state;          // 0 = new, 1 = running, 2 = stopped
        private int _eventLoopsAlive;
        private int _isolatedRoutes;  // how many assigned processes have isolation forced
        private int _ipIdentification;

        public RouterStatistics Statistics { get; } = new RouterStatistics();

        /// <summary>A connection's route was settled. Raised on a background thread.</summary>
        public event Action<FlowDecision>? FlowDecided;

        /// <summary>Things worth a line in a log: relays failing and recovering, late reports, shutdown. Never raised per packet.</summary>
        public event Action<RouterLogLevel, string>? Log;

        /// <summary>
        /// The router stopped because of an error it could not recover from. From that moment all traffic takes the
        /// normal route again, including that of isolated processes: a caller that promised isolation should
        /// close those clients or tell the user. Raised once, on a background thread.
        /// </summary>
        public event Action<RouterException>? Faulted;

        // Processes routed by name: the rules, and which process IDs were looked at lately (so that the name of a
        // process is asked for once, not for every socket it opens).
        private readonly ConcurrentDictionary<string, RoutePolicy> _nameRules = new ConcurrentDictionary<string, RoutePolicy>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<uint, long> _lookedAt = new ConcurrentDictionary<uint, long>();
        private int _nameRuleCount;

        public PidRouter(RouterOptions? options = null, IDivertFactory? factory = null)
        {
            _options = options ?? new RouterOptions();
            _factory = factory ?? new WinDivertFactory();
            _ownerLookupTicks = (long)(_options.OwnerLookupTimeout.TotalSeconds * Stopwatch.Frequency);
            _ownerGraceMs = (int)Math.Clamp(_options.OwnerGracePeriod.TotalMilliseconds, 0, 60000);

            if (_options.GamePortStart > _options.GamePortEnd) throw new ArgumentException("The game port range is empty.", nameof(options));
        }

        public bool IsRunning => Volatile.Read(ref _state) == 1;

        /// <summary>The processes that currently have a route assigned.</summary>
        public IReadOnlyCollection<int> AssignedProcesses
        {
            get
            {
                List<int> result = new List<int>();

                foreach (uint pid in _routes.Keys) result.Add((int)pid);

                return result;
            }
        }

        /// <summary>
        /// The connections of routed processes that carried a packet in the last <paramref name="activeWithinMs"/>
        /// milliseconds: which process, which game server, which way. For showing to the user; not used on the hot path.
        /// </summary>
        public IReadOnlyList<RouterConnection> GetConnections(int activeWithinMs = 15000)
        {
            List<RouterConnection> result = new List<RouterConnection>();
            long now = Environment.TickCount64;

            for (int port = 0; port < _sockets.Length; port++)
            {
                LocalSocket? socket = Volatile.Read(ref _sockets[port]);

                if (socket == null || socket.IsClosed || now - socket.LastActivity > activeWithinMs) continue;

                foreach (RemoteFlow flow in socket.Flows)
                    result.Add(new RouterConnection(socket.ProcessId, socket.LocalPort, flow.RemoteAddress, flow.RemotePort, flow.Route));
            }

            return result;
        }

        /// <summary>
        /// Loads the driver and starts capturing. Until a process is assigned a route nothing is changed: every
        /// captured packet goes straight back out.
        /// </summary>
        /// <exception cref="RouterException">The driver could not be loaded or opened; <see cref="RouterException.Error"/> says why (not elevated, blocked by security software, ...).</exception>
        public void Start()
        {
            lock (_lifecycle)
            {
                if (_state != 0) throw new InvalidOperationException(_state == 1 ? "The router is already running." : "A stopped router cannot be started again; create a new one.");

                try
                {
                    // The observers first, so that no socket can be opened unseen between them and the capture.
                    _socketEvents = _factory.OpenSocket(_options.EventFilter);
                    _flowEvents = _factory.OpenFlow(_options.EventFilter);

                    _eventLoopsAlive = 2;
                    _socketThread = StartThread("RAM.NetRouting socket events", () => EventLoop(_socketEvents, "socket"));
                    _flowThread = StartThread("RAM.NetRouting flow events", () => EventLoop(_flowEvents, "flow"));

                    if (_options.SeedExistingSockets) SeedExistingSockets();

                    _network = _factory.OpenNetwork(_options.NetworkFilter);
                    _state = 1;
                    _captureThread = StartThread("RAM.NetRouting capture", CaptureLoop);

                    _sweeper = new Timer(_ => SweepIdleSockets(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                }
                catch
                {
                    _state = 2;

                    ReleaseHandles(waitForThreads: true);

                    throw;
                }
            }

            RaiseLog(RouterLogLevel.Info, $"Per-process routing started. Capturing: {_options.NetworkFilter}");
        }

        /// <summary>
        /// Sets how a process's game traffic is routed, from its next connection on. Assign before the client joins a
        /// game: a connection that is already running is tied to the address it started from and will not survive
        /// being moved to another route.
        ///
        /// The route is removed by itself when the process exits.
        /// </summary>
        /// <exception cref="RouterException"><see cref="RouterError.ProcessNotFound"/> or <see cref="RouterError.NotRunning"/>.</exception>
        public void Assign(int processId, RoutePolicy policy)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (!IsRunning) throw new RouterException(RouterError.NotRunning, "The router is not running.");

            Process process;

            try { process = Process.GetProcessById(processId); }
            catch (ArgumentException x)
            {
                throw new RouterException(RouterError.ProcessNotFound, $"There is no process with ID {processId}.", x);
            }

            uint pid = (uint)processId;
            ProcessRoute route = new ProcessRoute(pid, policy, process);
            ProcessRoute? previous = null;

            _routes.AddOrUpdate(pid, route, (_, old) => { previous = old; return route; });

            if (policy.Isolated) Interlocked.Increment(ref _isolatedRoutes);

            // Connections made under the old policy end here; the next packet starts over under the new one.
            if (previous != null) Retire(previous);

            try
            {
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => OnProcessExited(route);

                if (process.HasExited) OnProcessExited(route);
            }
            catch (Exception x) when (x is Win32Exception || x is InvalidOperationException || x is NotSupportedException)
            {
                // Cannot watch it (a protected process). The route still works; the idle sweep cleans up after it.
                RaiseLog(RouterLogLevel.Warning, $"Process {processId} cannot be watched for exit ({x.Message}); its route stays until it is removed.");
            }

            RaiseLog(RouterLogLevel.Info, $"Process {processId}: {(policy.IsDirect ? "direct" : policy.Backend.Name)}{(policy.Isolated ? ", isolation forced" : string.Empty)}");
        }

        /// <summary>
        /// Routes every process with this name (e.g. "RobloxPlayerBeta"): the ones running now, and each one started
        /// later from the moment it opens its first socket, which is before it can send anything.
        /// </summary>
        public void AssignByName(string processName, RoutePolicy policy)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (!IsRunning) throw new RouterException(RouterError.NotRunning, "The router is not running.");

            string name = NormalizeProcessName(processName);

            if (name.Length == 0) throw new ArgumentException("A process name is required.", nameof(processName));

            _nameRules[name] = policy;

            Volatile.Write(ref _nameRuleCount, _nameRules.Count);

            // Processes that were looked at under the old rules get another look.
            _lookedAt.Clear();

            RaiseLog(RouterLogLevel.Info, $"Processes named {name}, now and from now on: {(policy.IsDirect ? "direct" : policy.Backend.Name)}{(policy.Isolated ? ", isolation forced" : string.Empty)}");

            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try { Assign(process.Id, policy); }
                    catch (RouterException x) when (x.Error == RouterError.ProcessNotFound) { } // gone again already
                }
            }
        }

        /// <summary>
        /// Stops routing new processes with this name. Ones that are already routed keep their route until they
        /// exit or are unassigned: moving a running game to another route would end it.
        /// </summary>
        public bool UnassignByName(string processName)
        {
            bool removed = _nameRules.TryRemove(NormalizeProcessName(processName), out _);

            Volatile.Write(ref _nameRuleCount, _nameRules.Count);

            return removed;
        }

        private static string NormalizeProcessName(string? name)
        {
            string trimmed = (name ?? string.Empty).Trim();

            return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed.Substring(0, trimmed.Length - 4) : trimmed;
        }

        /// <summary>
        /// A process was seen opening or using a socket. If it has no route and its name has a rule, it gets one now.
        /// Called from the event threads, never from the capture loop.
        /// </summary>
        private void RouteByName(uint pid)
        {
            // 0 and 4 are the idle and System processes, which own the sockets of drivers.
            if (Volatile.Read(ref _nameRuleCount) == 0 || pid <= 4 || _routes.ContainsKey(pid)) return;

            long now = Environment.TickCount64;

            // A process ID is looked up at most every two seconds: often enough to notice an ID being reused by a
            // new process, rare enough not to matter for a program that opens sockets all the time.
            if (_lookedAt.TryGetValue(pid, out long lookedAt) && now - lookedAt < 2000) return;

            if (_lookedAt.Count > 4096) _lookedAt.Clear();

            _lookedAt[pid] = now;

            string name;

            try
            {
                using Process process = Process.GetProcessById((int)pid);

                name = process.ProcessName;
            }
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is Win32Exception)
            {
                return; // gone already, or not ours to look at
            }

            if (!_nameRules.TryGetValue(name, out RoutePolicy? policy)) return;

            try { Assign((int)pid, policy); }
            catch (RouterException) { }
        }

        /// <summary>Puts a process back on the normal route and closes its relays. False if it had no route.</summary>
        public bool Unassign(int processId)
        {
            uint pid = (uint)processId;

            if (!_routes.TryRemove(pid, out ProcessRoute? route)) return false;

            Retire(route);

            RaiseLog(RouterLogLevel.Info, $"Process {processId}: route removed");

            return true;
        }

        private void OnProcessExited(ProcessRoute route)
        {
            // Only if this is still the route we were watching: the ID may have been assigned again since.
            if (!_routes.TryRemove(new KeyValuePair<uint, ProcessRoute>(route.ProcessId, route))) return;

            Retire(route);

            // Its ports are free again, and the ID will be reused by some other process eventually.
            _owners.Forget(route.ProcessId);
            _lookedAt.TryRemove(route.ProcessId, out _);

            RaiseLog(RouterLogLevel.Info, $"Process {route.ProcessId} exited; its route was removed");
        }

        /// <summary>A route that has been taken out of <see cref="_routes"/>: closes what was opened under it.</summary>
        private void Retire(ProcessRoute route)
        {
            if (route.Policy.Isolated) Interlocked.Decrement(ref _isolatedRoutes);

            route.Dispose();

            // Only sockets opened under this very route. If the process was given a new policy, sockets the capture
            // loop has already opened under the new one must stay.
            for (int port = 0; port < _sockets.Length; port++)
            {
                LocalSocket? socket = Volatile.Read(ref _sockets[port]);

                if (socket != null && ReferenceEquals(socket.Owner, route) && Interlocked.CompareExchange(ref _sockets[port], null, socket) == socket)
                    socket.Close();
            }
        }

        private void SeedExistingSockets()
        {
            int seeded = 0;

            // Never over a live report (Seed only fills empty slots): the event threads are already running and know better.
            int total = IpHelper.VisitUdpOwners(ipv6: false, (port, pid) => { _owners.Seed(false, port, pid); seeded++; });

            IpHelper.VisitUdpOwners(ipv6: true, (port, pid) => { _owners.Seed(true, port, pid); seeded++; });

            if (total < 0)
                RaiseLog(RouterLogLevel.Warning, "Windows did not provide the list of open UDP sockets. Clients that were already in a game are not routed until they reconnect.");
            else
                RaiseLog(RouterLogLevel.Info, $"Learned the owners of {seeded} UDP sockets that were already open.");
        }

        /// <summary>Closes the relays of routed sockets that went quiet without the driver reporting them closed.</summary>
        private void SweepIdleSockets()
        {
            if (!IsRunning) return;

            long cutoff = Environment.TickCount64 - (long)_options.IdleSocketTimeout.TotalMilliseconds;

            for (int port = 0; port < _sockets.Length; port++)
            {
                LocalSocket? socket = Volatile.Read(ref _sockets[port]);

                if (socket != null && socket.LastActivity < cutoff && Interlocked.CompareExchange(ref _sockets[port], null, socket) == socket)
                    socket.Close();
            }

            long now = Environment.TickCount64;

            foreach (KeyValuePair<(string, uint), CachedDecision> entry in _decisions)
                if (entry.Value.Expires < now) _decisions.TryRemove(entry);
        }

        /// <summary>An error the router cannot continue after. Stops it and tells the owner.</summary>
        private void Fault(RouterException error)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 1) != 1) return;

            RaiseLog(RouterLogLevel.Error, $"Per-process routing stopped: {error.Message}");

            // Not from this thread's own loop: it is one of the threads the cleanup waits for.
            _ = Task.Run(() =>
            {
                Shutdown();

                try { Faulted?.Invoke(error); }
                catch (Exception) { /* a handler's problem must not become ours */ }
            });
        }

        /// <summary>Stops capturing and closes every relay. All traffic is back on the normal route when this returns.</summary>
        public ValueTask DisposeAsync()
        {
            int previous = Interlocked.Exchange(ref _state, 2);

            if (previous == 1) RaiseLog(RouterLogLevel.Info, $"Per-process routing stopped. {Statistics}");

            Shutdown();

            return default;
        }

        private void Shutdown()
        {
            lock (_lifecycle)
            {
                try { _stop.Cancel(); } catch (ObjectDisposedException) { }

                _sweeper?.Dispose();
                _sweeper = null;

                // 1. Stop capturing, and let the loop finish what the driver had already queued while the routes and
                //    relays are still in place: those packets were taken off the wire and would otherwise be lost, or
                //    worse, an isolated process's would be sent out directly.
                _network?.Shutdown();

                Join(_captureThread);

                // 2. The relays, which inject through the network handle and so had to go before it.
                for (int port = 0; port < _sockets.Length; port++)
                    Interlocked.Exchange(ref _sockets[port], null)?.Close();

                foreach (KeyValuePair<uint, ProcessRoute> entry in _routes)
                    if (_routes.TryRemove(entry)) entry.Value.Dispose();

                Volatile.Write(ref _isolatedRoutes, 0);

                // 3. The handles themselves.
                ReleaseHandles(waitForThreads: true);
            }
        }

        private void ReleaseHandles(bool waitForThreads)
        {
            // Shutting a handle down is what wakes the thread blocked on it.
            _network?.Shutdown();
            _socketEvents?.Shutdown();
            _flowEvents?.Shutdown();

            if (waitForThreads)
            {
                Join(_captureThread);
                Join(_socketThread);
                Join(_flowThread);
            }

            _network?.Dispose();
            _socketEvents?.Dispose();
            _flowEvents?.Dispose();

            _network = null;
            _socketEvents = null;
            _flowEvents = null;
            _captureThread = _socketThread = _flowThread = null;
        }

        private static void Join(Thread? thread)
        {
            if (thread != null && thread != Thread.CurrentThread && thread.IsAlive) thread.Join(TimeSpan.FromSeconds(3));
        }

        private static Thread StartThread(string name, ThreadStart body)
        {
            // Above normal: a few game clients at full tilt should not be able to starve the thing that carries their packets.
            Thread thread = new Thread(body) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };

            thread.Start();

            return thread;
        }

        private void RaiseLog(RouterLogLevel level, string message)
        {
            try { Log?.Invoke(level, message); }
            catch (Exception) { /* a logging handler must not be able to stop the router */ }
        }

        private void RaiseFlowDecided(FlowDecision decision)
        {
            try { FlowDecided?.Invoke(decision); }
            catch (Exception) { }
        }

        /// <summary>The policy of one process, and the handle that tells us when the process is gone.</summary>
        private sealed class ProcessRoute : IDisposable
        {
            private readonly Process _process;

            public uint ProcessId { get; }
            public RoutePolicy Policy { get; }

            public ProcessRoute(uint processId, RoutePolicy policy, Process process)
            {
                ProcessId = processId;
                Policy = policy;
                _process = process;
            }

            public void Dispose() => _process.Dispose();
        }

        private readonly struct CachedDecision
        {
            public readonly RouteDecision Decision;
            public readonly long Expires;

            public CachedDecision(RouteDecision decision, long expires)
            {
                Decision = decision;
                Expires = expires;
            }
        }
    }
}
