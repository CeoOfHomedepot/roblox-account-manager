using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.Relay
{
    /// <summary>
    /// Routes a process's game traffic through relays of the user's own (ram-relayd, see relay-server/).
    ///
    /// Every packet is sent once on each path. A path leads to a relay: an entry near the player, which passes it
    /// on, or the exit itself. The exit forwards the first copy to the game server and drops the rest; what the
    /// server answers comes back over every path and the duplicates are dropped here. A packet is then only lost
    /// when it is lost on every path.
    ///
    /// The game server sees the exit's address, and a session never changes its exit: one instance, one exit.
    /// Each local socket of the process is a session of its own.
    /// </summary>
    public sealed class RelayBackend : IRouteBackend
    {
        private sealed class PathCounters
        {
            public long Sent, Received, First;
            public int RoundTripMs = -1;
        }

        private readonly RelayOptions _options;
        private readonly PathCounters[] _counters;
        private readonly IPEndPoint?[] _endpoints;
        private readonly ConcurrentDictionary<Session, byte> _sessions = new ConcurrentDictionary<Session, byte>();
        private readonly SemaphoreSlim _resolveGate = new SemaphoreSlim(1, 1);

        private long _sent, _received, _duplicates;
        private long _lastAnswer = long.MinValue / 2;
        private int _disposed;

        public RelayBackend(RelayOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _counters = options.Paths.Select(_ => new PathCounters()).ToArray();
            _endpoints = new IPEndPoint?[options.Paths.Count];

            Name = $"relay exit {options.Exit} over {string.Join(" + ", options.Paths.Select(path => path.Name))}";
        }

        /// <summary>Identifies this exit and its paths in logs. Never contains the token.</summary>
        public string Name { get; }

        public RouteBackendKind Kind => RouteBackendKind.Relay;

        /// <summary>The number of the exit this backend's sessions belong to.</summary>
        public ushort Exit => _options.Exit;

        /// <summary>Paths going up and down, and what the relays refuse. Never contains the token.</summary>
        public event Action<string>? Log;

        public RelayStatistics GetStatistics()
        {
            long received = Interlocked.Read(ref _received);
            bool[] up = new bool[_counters.Length];

            foreach (Session session in _sessions.Keys)
                for (int i = 0; i < up.Length; i++) up[i] |= session.IsUp(i);

            return new RelayStatistics
            {
                Sent = Interlocked.Read(ref _sent),
                Received = received,
                Duplicates = Interlocked.Read(ref _duplicates),
                Sessions = _sessions.Count,
                Paths = _counters.Select((counters, i) =>
                {
                    long arrived = Interlocked.Read(ref counters.Received);

                    return new RelayPathStatistics
                    {
                        Name = _options.Paths[i].Name,
                        Up = up[i],
                        Sent = Interlocked.Read(ref counters.Sent),
                        Received = arrived,
                        First = Interlocked.Read(ref counters.First),
                        RoundTripMs = Volatile.Read(ref counters.RoundTripMs),
                        LossPercent = received == 0 ? 0 : Math.Clamp(100.0 * (received - arrived) / received, 0, 100),
                    };
                }).ToArray(),
            };
        }

        public async ValueTask<IFlowRelay> OpenRelayAsync(IRelaySink sink, CancellationToken cancellationToken)
        {
            Relay relay = new Relay(sink);

            relay.Session = await OpenSessionAsync(relay, cancellationToken).ConfigureAwait(false);

            return relay;
        }

        public async ValueTask<IProbeChannel> OpenProbeChannelAsync(uint address, ushort port, CancellationToken cancellationToken)
        {
            ProbeChannel channel = new ProbeChannel(address, port);

            channel.Session = await OpenSessionAsync(channel, cancellationToken).ConfigureAwait(false);

            return channel;
        }

        /// <summary>Told by whoever has just had an answer from these relays some other way: sessions opened now need not wait for one.</summary>
        internal void NoteAnswer() => Volatile.Write(ref _lastAnswer, Environment.TickCount64);

        private async Task<Session> OpenSessionAsync(ISessionUser user, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            Session session = new Session(this, user);

            _sessions[session] = 0;

            try
            {
                await session.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                session.Close(sayGoodbye: false);

                throw;
            }

            // Disposed meanwhile: the sweep over the sessions may have missed this one.
            if (Volatile.Read(ref _disposed) != 0)
            {
                session.Close(sayGoodbye: true);

                throw new ObjectDisposedException(nameof(RelayBackend));
            }

            return session;
        }

        /// <summary>
        /// Measures each path to its relay with a few probes: round trip, jitter and loss of that one hop. It opens
        /// no session and sends no game traffic. A successful answer also counts as proof that the relays work,
        /// so the sessions opened right after it start without waiting (<see cref="RelayOptions.TrustFor"/>).
        /// </summary>
        public async Task<IReadOnlyList<RelayPathMeasurement>> MeasurePathsAsync(int probes = 5, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            return await Task.WhenAll(Enumerable.Range(0, _options.Paths.Count).Select(path => MeasurePathAsync(path, Math.Clamp(probes, 1, 100), cancellationToken))).ConfigureAwait(false);
        }

        private async Task<RelayPathMeasurement> MeasurePathAsync(int path, int probes, CancellationToken cancellationToken)
        {
            string name = _options.Paths[path].Name;
            HopProbe probe = new HopProbe(_options.Token);

            try
            {
                IPEndPoint relay = await ResolveAsync(path, cancellationToken).ConfigureAwait(false);

                using IDatagramPath route = await _options.Paths[path].Provider.OpenPathAsync(relay, path, probe, cancellationToken).ConfigureAwait(false);

                byte[] buffer = new byte[64 + RelayFrame.Overhead + 8];

                for (uint sequence = 1; sequence <= probes && probe.Refusal == null; sequence++)
                {
                    BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(64 + RelayFrame.HeaderLength), Stopwatch.GetTimestamp());

                    RelayHeader header = new RelayHeader { Type = RelayFrameType.Probe, Path = (byte)path, User = _options.Token.User, Session = probe.Session, Sequence = sequence, Time = RelayFrame.UnixTime(), PayloadLength = 8 };

                    route.Send(buffer, 64, RelayFrame.Write(buffer.AsSpan(64), in header, _options.Token));

                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }

                // The last answers are still on their way.
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
            catch (RouterException x) { return new RelayPathMeasurement { Name = name, Sent = probes, Error = x.Message }; }
            catch (Exception x) when (x is SocketException || x is IOException) { return new RelayPathMeasurement { Name = name, Sent = probes, Error = x.Message }; }

            double[] times = probe.RoundTrips();

            if (times.Length > 0) Volatile.Write(ref _lastAnswer, Environment.TickCount64);

            return new RelayPathMeasurement
            {
                Name = name,
                Sent = probes,
                Received = times.Length,
                AverageMs = times.Length == 0 ? 0 : times.Average(),
                JitterMs = times.Length < 2 ? 0 : times.Zip(times.Skip(1), (a, b) => Math.Abs(a - b)).Average(),
                Error = probe.Refusal == null ? null : $"the relay refused: {Describe(probe.Refusal.Value)}",
            };
        }

        /// <summary>Collects the answers to one path's probes.</summary>
        private sealed class HopProbe : IDatagramPathSink
        {
            private readonly RelayToken _token;
            private readonly List<double> _roundTrips = new List<double>();

            public readonly ulong Session = (ulong)Random.Shared.NextInt64() | 1;

            public RelayRejectReason? Refusal;

            public HopProbe(RelayToken token) => _token = token;

            public double[] RoundTrips()
            {
                lock (_roundTrips) return _roundTrips.ToArray();
            }

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                if (!RelayFrame.TryRead(buffer.AsSpan(offset, length), _token, out RelayHeader header) || header.Session != Session) return;

                if (header.Type == RelayFrameType.ProbeReply && header.PayloadLength == 8)
                {
                    double elapsed = Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(offset + RelayFrame.HeaderLength))).TotalMilliseconds;

                    lock (_roundTrips) _roundTrips.Add(elapsed);
                }
                else if (header.Type == RelayFrameType.Reject && header.PayloadLength > 0)
                {
                    Refusal = (RelayRejectReason)buffer[offset + RelayFrame.HeaderLength];
                }
            }

            public void OnPathFaulted(int path, RouterException error) { }
        }

        private async Task<IPEndPoint> ResolveAsync(int path, CancellationToken cancellationToken)
        {
            IPEndPoint? known = Volatile.Read(ref _endpoints[path]);

            if (known != null) return known;

            RelayPath target = _options.Paths[path];

            await _resolveGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (_endpoints[path] != null) return _endpoints[path]!;

                IPAddress? address;

                if (IPAddress.TryParse(target.RelayHost, out IPAddress? literal))
                {
                    if (literal.AddressFamily != AddressFamily.InterNetwork)
                        throw new RouterException(RouterError.RelayUnreachable, $"The relay {target.RelayHost} is an IPv6 address. Only IPv4 relays are supported.");

                    address = literal;
                }
                else
                {
                    try
                    {
                        address = (await Dns.GetHostAddressesAsync(target.RelayHost, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
                    }
                    catch (SocketException x)
                    {
                        throw new RouterException(RouterError.RelayUnreachable, $"The relay {target.RelayHost} could not be looked up: {x.Message}", x, x.ErrorCode);
                    }

                    if (address == null) throw new RouterException(RouterError.RelayUnreachable, $"The relay {target.RelayHost} has no IPv4 address.");
                }

                IPEndPoint relay = new IPEndPoint(address, target.RelayPort);

                Volatile.Write(ref _endpoints[path], relay);

                return relay;
            }
            finally
            {
                _resolveGate.Release();
            }
        }

        private void Report(string message)
        {
            try { Log?.Invoke(message); }
            catch { /* a faulty listener must not break routing */ }
        }

        private static string Describe(RelayRejectReason reason) => reason switch
        {
            RelayRejectReason.ClockDifference => "this PC's clock and the relay's differ too much",
            RelayRejectReason.RelayFull => "it is serving as many sessions as it is set up for",
            RelayRejectReason.DestinationNotAllowed => "it does not forward to that address or port",
            RelayRejectReason.RateLimited => "this user is sending faster than it allows",
            RelayRejectReason.ExitNotAllowed => "it does not know the exit this configuration names",
            RelayRejectReason.Revoked => "this token has been withdrawn",
            RelayRejectReason.WrongRole => "it does not play that part (an entry asked to be the exit, or an exit asked to pass on to another)",
            _ => "no reason given",
        };

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            foreach (Session session in _sessions.Keys) session.Close(sayGoodbye: true);

            foreach (RelayPath path in _options.Paths)
                if (path.CarrierBackend != null) await path.CarrierBackend.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>Whoever a session works for: the router's socket, or a probe.</summary>
        private interface ISessionUser
        {
            string Name { get; }

            /// <summary>A game packet from the exit, first copy only. <see cref="Ipv4Udp.Headroom"/> bytes in front of the payload may be overwritten.</summary>
            void OnData(byte[] buffer, int payloadOffset, int payloadLength, uint address, ushort port);

            void OnFault(RouterException error);
        }

        /// <summary>One local socket's conversation with the exit, over all paths.</summary>
        private sealed class Session : IDatagramPathSink
        {
            // Room in front of a frame for what a path's carrier adds there: a SOCKS header (10) or inner IP and UDP headers (28).
            private const int Front = 32;

            private sealed class PathState
            {
                public volatile IDatagramPath? Path;
                public uint PingSequence;
                public long LastHeard;
                public long NextOpen;
                public int Up;
                public int Opening;
                public int Refused;
                public string? LastError;
            }

            private readonly RelayBackend _owner;
            private readonly RelayOptions _options;
            private readonly RelayToken _token;
            private readonly ISessionUser _user;
            private readonly ulong _id;
            private readonly PathState[] _paths;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly TaskCompletionSource<bool> _answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Sending: one frame buffer shared by the capture loop, the flush of held packets and the pings.
            private readonly object _sendGate = new object();
            private readonly byte[] _frame = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);
            private readonly byte[] _control = new byte[Front + RelayFrame.Overhead + 16];
            private uint _sequence;

            // Receiving: the paths' receive loops all end up here.
            private readonly object _receiveGate = new object();
            private readonly DuplicateFilter _filter = new DuplicateFilter();
            private uint _exitSession;

            private long _lastHeard = Environment.TickCount64;
            private int _noticeGiven;
            private int _closed;

            public Session(RelayBackend owner, ISessionUser user)
            {
                _owner = owner;
                _options = owner._options;
                _token = _options.Token;
                _user = user;
                _paths = _options.Paths.Select(_ => new PathState()).ToArray();

                Span<byte> id = stackalloc byte[8];

                System.Security.Cryptography.RandomNumberGenerator.Fill(id);

                _id = BinaryPrimitives.ReadUInt64BigEndian(id) | 1; // never zero
            }

            public bool IsUp(int path) => Volatile.Read(ref _paths[path].Up) != 0;

            private string PathName(int path) => _options.Paths[path].Name;

            private void Report(string message) => _owner.Report($"{_user.Name}: {message}");

            // ---- opening -----------------------------------------------------------------------------------------

            /// <summary>
            /// Opens the paths. If the exit has answered recently, that is all: the session sends at once and checks
            /// in the background that the exit is still there. Otherwise it waits for the exit's first answer.
            /// </summary>
            public async Task StartAsync(CancellationToken cancellationToken)
            {
                bool[] opened = await Task.WhenAll(Enumerable.Range(0, _paths.Length).Select(path => OpenPathAsync(path, cancellationToken))).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                if (!opened.Any(isOpen => isOpen))
                    throw new RouterException(RouterError.RelayUnreachable,
                        "No path to the relays could be opened. " + string.Join(" ", _paths.Select((state, path) => $"{PathName(path)}: {state.LastError}")));

                long trust = (long)_options.TrustFor.TotalMilliseconds;

                if (trust > 0 && Environment.TickCount64 - Volatile.Read(ref _owner._lastAnswer) <= trust)
                {
                    Volatile.Write(ref _lastHeard, Environment.TickCount64);

                    PingAll();

                    _ = Task.Run(MaintainAsync);
                    _ = Task.Run(VerifyAsync);

                    return;
                }

                long deadline = Environment.TickCount64 + (long)_options.ConnectTimeout.TotalMilliseconds;

                while (true)
                {
                    PingAll();

                    await Task.WhenAny(_answered.Task, Task.Delay(200, cancellationToken)).ConfigureAwait(false);

                    if (_answered.Task.IsCompleted)
                    {
                        await _answered.Task.ConfigureAwait(false); // throws what the relay refused us with

                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    if (Environment.TickCount64 >= deadline) throw Unanswered();
                }

                Volatile.Write(ref _lastHeard, Environment.TickCount64);

                _ = Task.Run(MaintainAsync);
            }

            private RouterException Unanswered() => new RouterException(RouterError.RelayUnreachable,
                $"Exit {_options.Exit} did not answer on any path ({string.Join(", ", _options.Paths.Select(path => path.Name))}) within {_options.ConnectTimeout.TotalSeconds:0.#} seconds. " +
                "Check the relay addresses, that the relays are running and their UDP port is open, and the token: a relay stays silent to a token it does not know.");

            /// <summary>A session that started on trust: the exit has a moment to prove it is still there.</summary>
            private async Task VerifyAsync()
            {
                try
                {
                    Task finished = await Task.WhenAny(_answered.Task, Task.Delay(_options.ConnectTimeout, _stop.Token)).ConfigureAwait(false);

                    if (finished == _answered.Task)
                    {
                        // Refused after all; the reason was reported where it arrived.
                        if (_answered.Task.IsFaulted) Fault((RouterException)_answered.Task.Exception!.InnerException!);

                        return;
                    }

                    if (!_stop.IsCancellationRequested) Fault(Unanswered());
                }
                catch (OperationCanceledException) { }
            }

            private async Task<bool> OpenPathAsync(int path, CancellationToken cancellationToken)
            {
                PathState state = _paths[path];
                string? error;

                try
                {
                    IPEndPoint relay = await _owner.ResolveAsync(path, cancellationToken).ConfigureAwait(false);
                    IDatagramPath opened = await _options.Paths[path].Provider.OpenPathAsync(relay, path, this, cancellationToken).ConfigureAwait(false);

                    lock (_sendGate)
                    {
                        if (_closed != 0 || opened.Headroom > Front)
                        {
                            opened.Dispose();

                            return false;
                        }

                        state.Path = opened;
                    }

                    state.LastError = null;

                    return true;
                }
                catch (OperationCanceledException) { return false; }
                catch (RouterException x) { error = x.Message; }
                catch (Exception x) when (x is SocketException || x is IOException || x is ObjectDisposedException) { error = x.Message; }

                state.NextOpen = Environment.TickCount64 + (long)_options.ReopenInterval.TotalMilliseconds;

                // Said once, not on every retry.
                if (state.LastError != error)
                {
                    state.LastError = error;

                    Report($"path '{PathName(path)}' could not be opened: {error}");
                }

                return false;
            }

            // ---- sending -----------------------------------------------------------------------------------------

            /// <summary>One game packet, once on every open path. Does not block and does not allocate.</summary>
            public bool Send(ReadOnlySpan<byte> payload, uint address, ushort port)
            {
                if (payload.Length > RelayFrame.MaxPayload) return false;

                lock (_sendGate)
                {
                    if (_closed != 0) return false;

                    payload.CopyTo(_frame.AsSpan(Front + RelayFrame.HeaderLength));

                    RelayHeader header = new RelayHeader
                    {
                        Type = RelayFrameType.ClientData,
                        User = _token.User,
                        Session = _id,
                        Sequence = ++_sequence,
                        Time = RelayFrame.UnixTime(),
                        Address = address,
                        Port = port,
                        Exit = _options.Exit,
                        PayloadLength = payload.Length,
                    };

                    bool sent = false;

                    for (int path = 0; path < _paths.Length; path++)
                    {
                        IDatagramPath? route = _paths[path].Path;

                        if (route == null) continue;

                        // The path's number is part of what the tag covers, so each copy is sealed on its own.
                        header.Path = (byte)path;

                        int length = RelayFrame.Write(_frame.AsSpan(Front), in header, _token);

                        if (!route.Send(_frame, Front, length)) continue;

                        Interlocked.Increment(ref _owner._counters[path].Sent);

                        sent = true;
                    }

                    if (sent) Interlocked.Increment(ref _owner._sent);

                    return sent;
                }
            }

            private void PingAll()
            {
                lock (_sendGate)
                {
                    if (_closed != 0) return;

                    for (int path = 0; path < _paths.Length; path++)
                    {
                        PathState state = _paths[path];
                        IDatagramPath? route = state.Path;

                        if (route == null) continue;

                        // The time of sending travels in the ping and comes back in the pong.
                        BinaryPrimitives.WriteInt64BigEndian(_control.AsSpan(Front + RelayFrame.HeaderLength), Stopwatch.GetTimestamp());

                        SendControl(route, path, RelayFrameType.Ping, ++state.PingSequence, payloadLength: 8);
                    }
                }
            }

            /// <summary>Call with the send gate held.</summary>
            private void SendControl(IDatagramPath route, int path, RelayFrameType type, uint sequence, int payloadLength)
            {
                RelayHeader header = new RelayHeader
                {
                    Type = type,
                    Path = (byte)path,
                    User = _token.User,
                    Session = _id,
                    Sequence = sequence,
                    Time = RelayFrame.UnixTime(),
                    Exit = _options.Exit,
                    PayloadLength = payloadLength,
                };

                route.Send(_control, Front, RelayFrame.Write(_control.AsSpan(Front), in header, _token));
            }

            // ---- receiving ---------------------------------------------------------------------------------------

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                if (Volatile.Read(ref _closed) != 0) return;
                if (!RelayFrame.TryRead(buffer.AsSpan(offset, length), _token, out RelayHeader header) || header.Session != _id || header.User != _token.User) return;

                switch (header.Type)
                {
                    case RelayFrameType.Pong:
                        if (header.PayloadLength == 8)
                        {
                            long sentAt = BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(offset + RelayFrame.HeaderLength));

                            Volatile.Write(ref _owner._counters[path].RoundTripMs, (int)Math.Clamp(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds, 0, 60000));
                        }

                        Heard(path);

                        _answered.TrySetResult(true);

                        break;

                    case RelayFrameType.RelayData:
                        Heard(path);

                        _answered.TrySetResult(true);

                        Interlocked.Increment(ref _owner._counters[path].Received);

                        lock (_receiveGate)
                        {
                            // The exit opened this session anew (it restarted, or had closed the session as idle) and
                            // is numbering from 1 again. Frames of the session before are of no use any more.
                            if (header.Time < _exitSession) return;

                            if (header.Time > _exitSession)
                            {
                                _exitSession = header.Time;

                                _filter.Reset();
                            }

                            if (!_filter.Accept(header.Sequence))
                            {
                                Interlocked.Increment(ref _owner._duplicates);

                                return;
                            }

                            Interlocked.Increment(ref _owner._received);
                            Interlocked.Increment(ref _owner._counters[path].First);

                            _user.OnData(buffer, offset + RelayFrame.HeaderLength, header.PayloadLength, header.Address, header.Port);
                        }

                        break;

                    case RelayFrameType.Reject:
                        Refused(path, header.PayloadLength > 0 ? (RelayRejectReason)buffer[offset + RelayFrame.HeaderLength] : RelayRejectReason.Unknown, header.Time);

                        break;
                }
            }

            private void Heard(int path)
            {
                long now = Environment.TickCount64;
                PathState state = _paths[path];

                Volatile.Write(ref state.LastHeard, now);
                Volatile.Write(ref _lastHeard, now);
                Volatile.Write(ref _owner._lastAnswer, now);

                if (Interlocked.Exchange(ref state.Up, 1) == 0)
                {
                    int roundTrip = Volatile.Read(ref _owner._counters[path].RoundTripMs);

                    Report($"path '{PathName(path)}' is up" + (roundTrip >= 0 ? $" ({roundTrip} ms to the exit and back)" : string.Empty));
                }
            }

            private void Refused(int path, RelayRejectReason reason, uint relayTime)
            {
                switch (reason)
                {
                    // About one destination or one moment, not about the session.
                    case RelayRejectReason.DestinationNotAllowed:
                    case RelayRejectReason.RateLimited:
                        if (Interlocked.Exchange(ref _noticeGiven, 1) == 0)
                            Report(reason == RelayRejectReason.RateLimited
                                ? "the relay is dropping packets because this user is sending faster than it allows."
                                : "the exit refuses to forward to a server this client is talking to. Its allowlist does not cover that address or port.");

                        return;

                    // About one path: the relay at its end cannot do what this configuration asks of it.
                    case RelayRejectReason.ExitNotAllowed:
                    case RelayRejectReason.WrongRole:
                        if (Interlocked.Exchange(ref _paths[path].Refused, 1) == 0)
                            Report($"path '{PathName(path)}' cannot be used: {Describe(reason)}.");

                        return;
                }

                long difference = (long)RelayFrame.UnixTime() - relayTime;

                RouterException error = reason switch
                {
                    RelayRejectReason.ClockDifference => new RouterException(RouterError.RelayProtocol,
                        $"The relay refused the session because this PC's clock and the relay's differ by about {Math.Abs(difference)} seconds (the relay allows 60 by default). Set the clock (Windows: Settings, Time & language, Sync now)."),
                    RelayRejectReason.Revoked => new RouterException(RouterError.RelayAuthentication, "The relay refused the session: this token has been withdrawn."),
                    RelayRejectReason.RelayFull => new RouterException(RouterError.RelayUnreachable, "The relay refused the session: it, or this user on it, has as many sessions as it is set up for."),
                    _ => new RouterException(RouterError.RelayProtocol, "The relay refused the session."),
                };

                // While opening, the caller gets the reason; later, whoever uses the session does.
                if (!_answered.TrySetException(error)) Fault(error);
            }

            public void OnPathFaulted(int path, RouterException error)
            {
                PathState state = _paths[path];
                IDatagramPath? dead;

                lock (_sendGate)
                {
                    dead = state.Path;
                    state.Path = null;
                }

                if (dead == null) return;

                dead.Dispose();

                state.NextOpen = Environment.TickCount64 + (long)_options.ReopenInterval.TotalMilliseconds;

                Interlocked.Exchange(ref state.Up, 0);

                Report($"path '{PathName(path)}' failed: {error.Message}" + (_paths.Any(other => other.Path != null) ? " Traffic continues on the other path." : string.Empty));
            }

            // ---- keeping it alive --------------------------------------------------------------------------------

            private async Task MaintainAsync()
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        await Task.Delay(_options.PingInterval, _stop.Token).ConfigureAwait(false);

                        long now = Environment.TickCount64;

                        for (int path = 0; path < _paths.Length; path++)
                        {
                            PathState state = _paths[path];

                            if (state.Path == null)
                            {
                                if (now >= state.NextOpen && Interlocked.Exchange(ref state.Opening, 1) == 0) _ = ReopenAsync(path);
                            }
                            else if (now - Volatile.Read(ref state.LastHeard) > (long)_options.PathTimeout.TotalMilliseconds && Interlocked.Exchange(ref state.Up, 0) != 0)
                            {
                                Report($"path '{PathName(path)}' stopped answering." + (_paths.Any(other => Volatile.Read(ref other.Up) != 0) ? " Traffic continues on the other path." : string.Empty));
                            }
                        }

                        if (now - Volatile.Read(ref _lastHeard) > (long)_options.RelayTimeout.TotalMilliseconds)
                        {
                            Fault(new RouterException(RouterError.RelayLost, $"Exit {_options.Exit} has not answered on any path for {_options.RelayTimeout.TotalSeconds:0.#} seconds."));

                            return;
                        }

                        PingAll();
                    }
                }
                catch (OperationCanceledException) { }
            }

            private async Task ReopenAsync(int path)
            {
                try { await OpenPathAsync(path, _stop.Token).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref _paths[path].Opening, 0); }
            }

            private void Fault(RouterException error)
            {
                if (Close(sayGoodbye: false)) _user.OnFault(error);
            }

            /// <summary>Ends the session. True if this call is the one that ended it.</summary>
            public bool Close(bool sayGoodbye)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

                _stop.Cancel();
                _answered.TrySetCanceled();

                lock (_sendGate)
                {
                    for (int path = 0; path < _paths.Length; path++)
                    {
                        IDatagramPath? route = _paths[path].Path;

                        if (route == null) continue;

                        // Lets the relays free the session now instead of when they notice the silence.
                        if (sayGoodbye) SendControl(route, path, RelayFrameType.Close, 0, payloadLength: 0);

                        _paths[path].Path = null;

                        Interlocked.Exchange(ref _paths[path].Up, 0);

                        route.Dispose();
                    }

                    // Under the gate: a sender is either done with the buffer or will see the session closed.
                    PacketBufferPool.Return(_frame);
                }

                _owner._sessions.TryRemove(this, out _);

                return true;
            }
        }

        private sealed class Relay : IFlowRelay, ISessionUser
        {
            private readonly IRelaySink _sink;

            public Session? Session;

            public Relay(IRelaySink sink) => _sink = sink;

            public string Name => $"relay :{_sink.LocalPort}";

            public bool Send(Span<byte> packet, in UdpPacketInfo info)
            {
                // A fragment is not a whole datagram, and the exit would forward it as one.
                if (info.IsFragment) return false;

                return Session != null && Session.Send(packet.Slice(info.PayloadOffset, info.PayloadLength), info.DestinationAddress, info.DestinationPort);
            }

            public void OnData(byte[] buffer, int payloadOffset, int payloadLength, uint address, ushort port) =>
                _sink.DeliverDatagram(buffer, payloadOffset, payloadLength, address, port);

            public void OnFault(RouterException error) => _sink.RelayFaulted(error);

            public void Dispose() => Session?.Close(sayGoodbye: true);
        }

        private sealed class ProbeChannel : IProbeChannel, ISessionUser
        {
            private readonly uint _address;
            private readonly ushort _port;
            private readonly Channel<byte[]> _replies = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });

            public Session? Session;

            public ProbeChannel(uint address, ushort port)
            {
                _address = address;
                _port = port;
            }

            public string Name => "relay probe";

            public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            {
                Session?.Send(payload.Span, _address, _port);

                return default;
            }

            public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                byte[] reply = await _replies.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int length = Math.Min(reply.Length, buffer.Length);

                reply.AsMemory(0, length).CopyTo(buffer);

                return length;
            }

            public void OnData(byte[] buffer, int payloadOffset, int payloadLength, uint address, ushort port)
            {
                if (address == _address && port == _port) _replies.Writer.TryWrite(buffer.AsSpan(payloadOffset, payloadLength).ToArray());
            }

            public void OnFault(RouterException error) => _replies.Writer.TryComplete(error);

            public ValueTask DisposeAsync()
            {
                Session?.Close(sayGoodbye: true);

                _replies.Writer.TryComplete();

                return default;
            }
        }
    }
}
