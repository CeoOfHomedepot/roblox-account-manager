using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace RAM.NetRouting.Multipath
{
    public sealed class MultipathRelayOptions
    {
        /// <summary>Where clients reach the relay. IPv4 only.</summary>
        public IPEndPoint Listen { get; init; } = new IPEndPoint(IPAddress.Any, MultipathRelayServer.DefaultPort);

        public required MultipathKey Key { get; init; }

        /// <summary>One session is one UDP socket of one game client, and costs the relay one UDP port.</summary>
        public int MaxSessions { get; init; } = 256;

        /// <summary>A session whose client has been silent this long on every route is closed.</summary>
        public TimeSpan SessionIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>A route the client has been silent on this long gets no more copies until it is heard from again.</summary>
        public TimeSpan PathTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How far a client's clock may be from the relay's when it opens a session. This is what stops a recording
        /// of old traffic from being played back at the relay later.
        /// </summary>
        public TimeSpan MaxClockDifference { get; init; } = TimeSpan.FromMinutes(10);

        /// <summary>The destination ports the relay forwards to. The default is the range Roblox game servers use.</summary>
        public ushort FirstPort { get; init; } = 49152;

        public ushort LastPort { get; init; } = 65535;

        /// <summary>
        /// Off by default: the relay then forwards only to public internet addresses, so that the key cannot be used
        /// to reach the relay machine itself or the private network it sits in.
        /// </summary>
        public bool AllowPrivateDestinations { get; init; }
    }

    public sealed class MultipathRelayStatistics
    {
        internal long _forwarded, _duplicates, _returned, _unauthenticated, _refused, _unsolicited, _sessionsOpened;

        /// <summary>Game packets sent on to their server (each one once, however many copies arrived).</summary>
        public long Forwarded => Interlocked.Read(ref _forwarded);

        /// <summary>Copies dropped because the packet had already been forwarded.</summary>
        public long Duplicates => Interlocked.Read(ref _duplicates);

        /// <summary>Game packets from servers, sent back to their client on every live route.</summary>
        public long Returned => Interlocked.Read(ref _returned);

        /// <summary>Datagrams ignored because they were not made with the key.</summary>
        public long Unauthenticated => Interlocked.Read(ref _unauthenticated);

        /// <summary>Authentic requests the relay turned down: clock, capacity or destination.</summary>
        public long Refused => Interlocked.Read(ref _refused);

        /// <summary>Datagrams from addresses no client of that session had sent to.</summary>
        public long Unsolicited => Interlocked.Read(ref _unsolicited);

        public long SessionsOpened => Interlocked.Read(ref _sessionsOpened);

        public override string ToString() =>
            $"forwarded {Forwarded}, duplicates dropped {Duplicates}, returned {Returned}, refused {Refused}, not authentic {Unauthenticated}, unsolicited {Unsolicited}";
    }

    /// <summary>
    /// The exit relay of multipath routing.
    ///
    /// A client sends every game packet to this relay several times, once over each of its routes. The relay sends
    /// the first copy to arrive on to the game server and drops the rest, so the server sees one ordinary client at
    /// the relay's address. What the server sends back is copied to every route the client is reachable on, and the
    /// client drops the duplicates the same way. A packet is then only lost if it is lost on every route at once.
    ///
    /// Each session (one UDP socket of one game client) gets a UDP socket of its own here, so the server sees a
    /// stable source port per client socket, as it would from a home router.
    /// </summary>
    public sealed class MultipathRelayServer : IDisposable
    {
        public const int DefaultPort = 41820;

        private const long ClosingLingerMs = 3000;

        private readonly MultipathRelayOptions _options;
        private readonly MultipathKey _key;
        private readonly Socket _listener;
        private readonly ConcurrentDictionary<ulong, Session> _sessions = new ConcurrentDictionary<ulong, Session>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly long _pathTimeoutMs;

        private Thread? _thread;
        private Timer? _sweeper;
        private int _started;
        private int _disposed;

        public MultipathRelayStatistics Statistics { get; } = new MultipathRelayStatistics();

        /// <summary>Sessions opening and closing, and routes changing address. Never contains the key.</summary>
        public event Action<string>? Log;

        public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndPoint!;

        /// <summary>Sessions being served, not counting ones that were just closed.</summary>
        public int SessionCount
        {
            get
            {
                int count = 0;

                foreach (KeyValuePair<ulong, Session> entry in _sessions)
                    if (!entry.Value.IsClosing) count++;

                return count;
            }
        }

        /// <exception cref="SocketException">The address could not be bound, typically because the port is in use.</exception>
        public MultipathRelayServer(MultipathRelayOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _key = options.Key ?? throw new ArgumentException("A key is required.", nameof(options));

            if (options.Listen.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("The relay listens on an IPv4 address.", nameof(options));
            if (options.MaxSessions < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxSessions must be at least 1.");
            if (options.FirstPort > options.LastPort) throw new ArgumentException("FirstPort is above LastPort.", nameof(options));

            _pathTimeoutMs = (long)options.PathTimeout.TotalMilliseconds;
            _listener = CreateSocket(options.Listen);
        }

        public void Start()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            _thread = new Thread(ListenLoop) { IsBackground = true, Name = "multipath relay" };
            _thread.Start();

            long period = Math.Clamp((long)_options.SessionIdleTimeout.TotalMilliseconds / 4, 50, 5000);

            _sweeper = new Timer(_ => Sweep(), null, period, period);
        }

        private static Socket CreateSocket(IPEndPoint local)
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Windows reports an ICMP "port unreachable" as a failed receive on the socket that sent the
                    // packet. One unreachable client or server must not disturb everyone else on the socket.
                    const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

                    socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }

                socket.Bind(local);

                // Best effort: the system may cap these lower.
                try { socket.ReceiveBufferSize = 4 << 20; socket.SendBufferSize = 4 << 20; }
                catch (SocketException) { }

                return socket;
            }
            catch
            {
                socket.Dispose();

                throw;
            }
        }

        // ---- from clients ----------------------------------------------------------------------------------------

        private void ListenLoop()
        {
            byte[] buffer = new byte[MultipathFrame.MaxPayload + MultipathFrame.Overhead];
            SocketAddress from = new SocketAddress(AddressFamily.InterNetwork);
            int failures = 0;

            while (!_stop.IsCancellationRequested)
            {
                int received;

                try
                {
                    received = _listener.ReceiveFrom(buffer, SocketFlags.None, from);
                    failures = 0;
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException x)
                {
                    if (_stop.IsCancellationRequested) return;

                    // An oversized datagram or a stray ICMP error: nothing to do with the relay's health.
                    if (x.SocketErrorCode == SocketError.MessageSize || x.SocketErrorCode == SocketError.ConnectionReset) continue;

                    if (++failures == 1) Report($"Receiving failed: {x.Message}");

                    if (failures > 100)
                    {
                        Report("Receiving keeps failing; the relay has stopped listening.");

                        return;
                    }

                    Thread.Sleep(20);

                    continue;
                }

                try { Handle(buffer.AsSpan(0, received), from); }
                catch (SocketException) { } // a send that failed: the packet is lost, as packets are
                catch (ObjectDisposedException) { } // a session closed under us
            }
        }

        private void Handle(Span<byte> frame, SocketAddress from)
        {
            if (!MultipathFrame.TryRead(frame, _key, out FrameHeader header))
            {
                Interlocked.Increment(ref Statistics._unauthenticated);

                return;
            }

            if (header.Path >= MultipathFrame.MaxPaths) return;
            if (header.Type != FrameType.ClientData && header.Type != FrameType.Ping && header.Type != FrameType.Close) return;

            if (!_sessions.TryGetValue(header.Session, out Session? session))
            {
                if (header.Type == FrameType.Close) return;

                session = OpenSession(in header, from);

                if (session == null) return;
            }

            // A closed session lingers for a moment, deaf: a copy of its last packets may still be on its way over
            // the slower route, and without the session it would look like the start of a new one.
            if (session.IsClosing) return;

            if (header.Type == FrameType.Close)
            {
                session.BeginClosing(Environment.TickCount64);

                return;
            }

            // Only a packet newer than anything seen on its route may say where that route's replies go. A copy of
            // old traffic sent from somewhere else therefore cannot pull a route over to that address.
            bool newer = session.Touch(header.Path, header.Type == FrameType.Ping, header.Sequence, from, Environment.TickCount64, out bool moved);

            if (moved) Report($"Session {Short(session.Id)}: route {header.Path + 1} is at {Describe(from)}");

            if (header.Type == FrameType.Ping)
            {
                if (newer) Reply(FrameType.Pong, in header, frame.Slice(MultipathFrame.HeaderLength, Math.Min(header.PayloadLength, 16)), from, session.Opened);

                return;
            }

            if (!IsAllowed(header.Address, header.Port))
            {
                Interlocked.Increment(ref Statistics._refused);

                if (newer) Reply(FrameType.Reject, in header, stackalloc byte[] { (byte)RejectReason.DestinationNotAllowed }, from, MultipathFrame.UnixTime());

                return;
            }

            if (header.PayloadLength > MultipathFrame.MaxPayload) return;

            if (!session.Window.Accept(header.Sequence))
            {
                Interlocked.Increment(ref Statistics._duplicates);

                return;
            }

            session.Outbound.SendTo(frame.Slice(MultipathFrame.HeaderLength, header.PayloadLength), SocketFlags.None, session.Destination(header.Address, header.Port));

            Interlocked.Increment(ref Statistics._forwarded);
        }

        private Session? OpenSession(in FrameHeader header, SocketAddress from)
        {
            long difference = (long)MultipathFrame.UnixTime() - header.Time;

            if (Math.Abs(difference) > (long)_options.MaxClockDifference.TotalSeconds)
            {
                Refuse(in header, RejectReason.ClockDifference, from);

                return null;
            }

            if (_sessions.Count >= _options.MaxSessions)
            {
                Refuse(in header, RejectReason.RelayFull, from);

                return null;
            }

            Socket outbound;

            try { outbound = CreateSocket(new IPEndPoint(IPAddress.Any, 0)); }
            catch (SocketException x)
            {
                Report($"No socket for a new session: {x.Message}");
                Refuse(in header, RejectReason.RelayFull, from);

                return null;
            }

            Session session = new Session(header.Session, outbound);

            // Only this thread adds sessions, so the ID cannot have appeared since the lookup.
            _sessions[header.Session] = session;

            Interlocked.Increment(ref Statistics._sessionsOpened);

            Report($"Session {Short(session.Id)} opened by {Describe(from)}; its game traffic leaves from port {((IPEndPoint)outbound.LocalEndPoint!).Port}");

            _ = Task.Run(() => ReturnLoopAsync(session));

            return session;
        }

        private void Refuse(in FrameHeader header, RejectReason reason, SocketAddress from)
        {
            Interlocked.Increment(ref Statistics._refused);

            Reply(FrameType.Reject, in header, stackalloc byte[] { (byte)reason }, from, MultipathFrame.UnixTime());
        }

        /// <summary>A short frame back to where one came from, echoing its session, route and number.</summary>
        private void Reply(FrameType type, in FrameHeader request, ReadOnlySpan<byte> payload, SocketAddress to, uint time)
        {
            Span<byte> frame = stackalloc byte[MultipathFrame.Overhead + 16];

            payload.CopyTo(frame.Slice(MultipathFrame.HeaderLength));

            FrameHeader header = new FrameHeader
            {
                Type = type,
                Path = request.Path,
                Session = request.Session,
                Sequence = request.Sequence,
                Time = time,
                PayloadLength = payload.Length,
            };

            int length = MultipathFrame.Write(frame, in header, _key);

            _listener.SendTo(frame.Slice(0, length), SocketFlags.None, to);
        }

        private bool IsAllowed(uint address, ushort port)
        {
            if (port < _options.FirstPort || port > _options.LastPort) return false;

            return _options.AllowPrivateDestinations || IsPublic(address);
        }

        /// <summary>Whether an IPv4 address is an ordinary internet host, not this machine, its network or a special range.</summary>
        public static bool IsPublic(uint address)
        {
            uint a = address >> 24, b = (address >> 16) & 0xFF, c = (address >> 8) & 0xFF;

            if (a == 0 || a == 10 || a == 127 || a >= 224) return false;        // "this" network, private, loopback, multicast and reserved
            if (a == 100 && b >= 64 && b <= 127) return false;                  // carrier-grade NAT
            if (a == 169 && b == 254) return false;                             // link-local
            if (a == 172 && b >= 16 && b <= 31) return false;                   // private
            if (a == 192 && b == 168) return false;                             // private
            if (a == 192 && b == 0 && (c == 0 || c == 2)) return false;         // protocol assignments, documentation
            if (a == 198 && (b == 18 || b == 19)) return false;                 // benchmarking
            if (a == 198 && b == 51 && c == 100) return false;                  // documentation
            if (a == 203 && b == 0 && c == 113) return false;                   // documentation

            return true;
        }

        // ---- from game servers -----------------------------------------------------------------------------------

        private async Task ReturnLoopAsync(Session session)
        {
            // The frame is built around the datagram where it was received: header in front, tag behind.
            byte[] buffer = new byte[MultipathFrame.MaxPayload + MultipathFrame.Overhead];
            Memory<byte> window = buffer.AsMemory(MultipathFrame.HeaderLength, MultipathFrame.MaxPayload);
            SocketAddress from = new SocketAddress(AddressFamily.InterNetwork);

            try
            {
                while (!session.Stop.IsCancellationRequested)
                {
                    int received;

                    try { received = await session.Outbound.ReceiveFromAsync(window, SocketFlags.None, from, session.Stop.Token).ConfigureAwait(false); }
                    catch (SocketException x) when (x.SocketErrorCode == SocketError.MessageSize || x.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        continue;
                    }

                    Return(session, buffer, received, from);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException x)
            {
                CloseSession(session, $"its socket failed ({x.Message})");
            }
        }

        private void Return(Session session, byte[] buffer, int received, SocketAddress from)
        {
            ReadOnlySpan<byte> raw = from.Buffer.Span;

            // sockaddr_in: the port and the address follow the two bytes that name the family, on every platform.
            ushort port = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(2));
            uint address = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(4));

            if (session.IsClosing) return;

            // Only servers this session has sent to may answer through it.
            if (!session.Knows(address, port))
            {
                Interlocked.Increment(ref Statistics._unsolicited);

                return;
            }

            FrameHeader header = new FrameHeader
            {
                Type = FrameType.RelayData,
                Session = session.Id,
                Sequence = ++session.ReturnSequence,
                Time = session.Opened,
                Address = address,
                Port = port,
                PayloadLength = received,
            };

            long now = Environment.TickCount64;

            for (int path = 0; path < MultipathFrame.MaxPaths; path++)
            {
                SocketAddress? to = session.LivePath(path, now, _pathTimeoutMs);

                if (to == null) continue;

                header.Path = (byte)path;

                int length = MultipathFrame.Write(buffer, in header, _key);

                try { _listener.SendTo(buffer.AsSpan(0, length), SocketFlags.None, to); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }

            Interlocked.Increment(ref Statistics._returned);
        }

        // ---- housekeeping ----------------------------------------------------------------------------------------

        private void Sweep()
        {
            long now = Environment.TickCount64;
            long idle = (long)_options.SessionIdleTimeout.TotalMilliseconds;

            foreach (KeyValuePair<ulong, Session> entry in _sessions)
            {
                Session session = entry.Value;

                if (session.IsClosing)
                {
                    if (now - session.ClosingSince > ClosingLingerMs) CloseSession(session, "closed by its client");
                }
                else if (now - session.LastActivity > idle) CloseSession(session, "idle");
            }
        }

        private void CloseSession(Session session, string why)
        {
            if (!_sessions.TryRemove(new KeyValuePair<ulong, Session>(session.Id, session))) return;

            session.Stop.Cancel();
            session.Outbound.Dispose();

            Report($"Session {Short(session.Id)} closed: {why}");
        }

        private void Report(string message)
        {
            try { Log?.Invoke(message); }
            catch { /* a faulty listener must not stop the relay */ }
        }

        private static string Short(ulong session) => (session >> 32).ToString("x8");

        private static string Describe(SocketAddress address)
        {
            ReadOnlySpan<byte> raw = address.Buffer.Span;

            return $"{raw[4]}.{raw[5]}.{raw[6]}.{raw[7]}:{BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(2))}";
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _stop.Cancel();
            _sweeper?.Dispose();
            _listener.Dispose();

            if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(2000);

            foreach (KeyValuePair<ulong, Session> entry in _sessions) CloseSession(entry.Value, "the relay is stopping");
        }

        /// <summary>One client socket: where its routes are, what it has sent, and the socket its game traffic leaves from.</summary>
        private sealed class Session
        {
            private sealed class PathSlot
            {
                public SocketAddress? Address;
                public long LastSeen;
                public uint HighestData;
                public uint HighestPing;
            }

            private readonly PathSlot[] _paths = new PathSlot[MultipathFrame.MaxPaths];
            private readonly Dictionary<ulong, SocketAddress> _destinations = new Dictionary<ulong, SocketAddress>();
            private long _lastActivity = Environment.TickCount64;

            public readonly ulong Id;
            public readonly Socket Outbound;

            /// <summary>When the session was opened. Sent with everything, so the client can tell a reopened session from the one before.</summary>
            public readonly uint Opened = MultipathFrame.UnixTime();
            public readonly CancellationTokenSource Stop = new CancellationTokenSource();

            /// <summary>Used by the listening thread only.</summary>
            public readonly ReplayWindow Window = new ReplayWindow();

            /// <summary>Used by the session's return loop only.</summary>
            public uint ReturnSequence;

            public long LastActivity => Volatile.Read(ref _lastActivity);

            private long _closingSince;

            public bool IsClosing => Volatile.Read(ref _closingSince) != 0;

            public long ClosingSince => Volatile.Read(ref _closingSince);

            public void BeginClosing(long now) => Volatile.Write(ref _closingSince, now | 1);

            public Session(ulong id, Socket outbound)
            {
                Id = id;
                Outbound = outbound;

                for (int i = 0; i < _paths.Length; i++) _paths[i] = new PathSlot();
            }

            /// <summary>
            /// Notes an authentic packet on a route. True when it is newer than anything seen on that route before,
            /// in which case the route is alive and is now known to be at <paramref name="from"/>.
            /// </summary>
            public bool Touch(int path, bool ping, uint sequence, SocketAddress from, long now, out bool moved)
            {
                moved = false;

                lock (_paths)
                {
                    PathSlot slot = _paths[path];

                    if (ping)
                    {
                        if (sequence <= slot.HighestPing) return false;

                        slot.HighestPing = sequence;
                    }
                    else
                    {
                        if (sequence <= slot.HighestData) return false;

                        slot.HighestData = sequence;
                    }

                    if (slot.Address == null || !slot.Address.Equals(from))
                    {
                        // A new object rather than a change in place: the return loop may be sending to the old one.
                        SocketAddress copy = new SocketAddress(from.Family, from.Size);

                        from.Buffer.Span.Slice(0, from.Size).CopyTo(copy.Buffer.Span);

                        slot.Address = copy;
                        moved = true;
                    }

                    slot.LastSeen = now;
                }

                Volatile.Write(ref _lastActivity, now);

                return true;
            }

            public SocketAddress? LivePath(int path, long now, long timeoutMs)
            {
                lock (_paths)
                {
                    PathSlot slot = _paths[path];

                    return slot.Address != null && now - slot.LastSeen <= timeoutMs ? slot.Address : null;
                }
            }

            /// <summary>The address to send to, remembered so that the server's answers are recognised.</summary>
            public SocketAddress Destination(uint address, ushort port)
            {
                ulong key = ((ulong)address << 16) | port;

                lock (_destinations)
                {
                    if (_destinations.TryGetValue(key, out SocketAddress? known)) return known;

                    // A game client talks to a handful of servers per socket. Far more than that is not a game client.
                    if (_destinations.Count >= 64) _destinations.Clear();

                    Span<byte> bytes = stackalloc byte[4];

                    BinaryPrimitives.WriteUInt32BigEndian(bytes, address);

                    SocketAddress created = new IPEndPoint(new IPAddress(bytes), port).Serialize();

                    _destinations[key] = created;

                    return created;
                }
            }

            public bool Knows(uint address, ushort port)
            {
                lock (_destinations) return _destinations.ContainsKey(((ulong)address << 16) | port);
            }
        }
    }
}
