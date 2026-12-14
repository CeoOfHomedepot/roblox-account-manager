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
using RAM.NetRouting.Multipath;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.Multipath
{
    /// <summary>
    /// Sends every game packet of a process over several routes at once to one exit relay
    /// (<see cref="MultipathRelayServer"/>), which forwards the first copy and drops the rest. Replies come back the
    /// same way and the duplicates are dropped here. A packet is then only lost when it is lost on every route.
    ///
    /// The game server sees the relay's address, so this is an exit like a proxy or a tunnel: one instance, one
    /// address. Each local socket of the process is a session of its own at the relay.
    /// </summary>
    public sealed class MultipathBackend : IRouteBackend
    {
        private sealed class RouteCounters
        {
            public long Sent, Received, First;
            public int RoundTripMs = -1;
        }

        private readonly MultipathOptions _options;
        private readonly RouteCounters[] _counters;
        private readonly ConcurrentDictionary<Session, byte> _sessions = new ConcurrentDictionary<Session, byte>();
        private readonly SemaphoreSlim _resolveGate = new SemaphoreSlim(1, 1);

        private IPEndPoint? _relay;
        private long _sent, _received, _duplicates;
        private int _disposed;

        public MultipathBackend(MultipathOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _counters = options.Routes.Select(_ => new RouteCounters()).ToArray();

            Name = $"multipath://{options.RelayHost}:{options.RelayPort} over {string.Join(" + ", options.Routes.Select(route => route.Name))}";
        }

        public string Name { get; }

        public RouteBackendKind Kind => RouteBackendKind.Multipath;

        /// <summary>Routes going up and down, and what the relay refuses. Never contains the key.</summary>
        public event Action<string>? Log;

        public MultipathStatistics GetStatistics()
        {
            long received = Interlocked.Read(ref _received);
            bool[] up = new bool[_counters.Length];

            foreach (Session session in _sessions.Keys)
                for (int i = 0; i < up.Length; i++) up[i] |= session.IsUp(i);

            return new MultipathStatistics
            {
                Sent = Interlocked.Read(ref _sent),
                Received = received,
                Duplicates = Interlocked.Read(ref _duplicates),
                Sessions = _sessions.Count,
                Routes = _counters.Select((counters, i) =>
                {
                    long arrived = Interlocked.Read(ref counters.Received);

                    return new MultipathRouteStatistics
                    {
                        Name = _options.Routes[i].Name,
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

        private async Task<Session> OpenSessionAsync(ISessionUser user, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            IPEndPoint relay = await ResolveRelayAsync(cancellationToken).ConfigureAwait(false);
            Session session = new Session(this, relay, user);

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

                throw new ObjectDisposedException(nameof(MultipathBackend));
            }

            return session;
        }

        private async Task<IPEndPoint> ResolveRelayAsync(CancellationToken cancellationToken)
        {
            IPEndPoint? known = Volatile.Read(ref _relay);

            if (known != null) return known;

            await _resolveGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (_relay != null) return _relay;

                IPAddress? address = null;

                if (IPAddress.TryParse(_options.RelayHost, out IPAddress? literal))
                {
                    if (literal.AddressFamily != AddressFamily.InterNetwork)
                        throw new RouterException(RouterError.RelayUnreachable, $"The multipath relay {_options.RelayHost} is an IPv6 address. Only IPv4 relays are supported.");

                    address = literal;
                }
                else
                {
                    try
                    {
                        address = (await Dns.GetHostAddressesAsync(_options.RelayHost, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
                    }
                    catch (SocketException x)
                    {
                        throw new RouterException(RouterError.RelayUnreachable, $"The multipath relay {_options.RelayHost} could not be looked up: {x.Message}", x, x.ErrorCode);
                    }

                    if (address == null) throw new RouterException(RouterError.RelayUnreachable, $"The multipath relay {_options.RelayHost} has no IPv4 address.");
                }

                IPEndPoint relay = new IPEndPoint(address, _options.RelayPort);

                Volatile.Write(ref _relay, relay);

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

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            foreach (Session session in _sessions.Keys) session.Close(sayGoodbye: true);

            foreach (MultipathRoute route in _options.Routes)
                if (route.Backend != null) await route.Backend.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>Whoever a session works for: the router's socket, or a probe.</summary>
        private interface ISessionUser
        {
            string Name { get; }

            /// <summary>A game packet from the relay, first copy only. <see cref="Ipv4Udp.Headroom"/> bytes in front of the payload may be overwritten.</summary>
            void OnData(byte[] buffer, int payloadOffset, int payloadLength, uint address, ushort port);

            void OnFault(RouterException error);
        }

        /// <summary>One local socket's conversation with the relay, over all routes.</summary>
        private sealed class Session : IDatagramPathSink
        {
            // Room in front of a frame for what a route adds there: a SOCKS header (10) or inner IP and UDP headers (28).
            private const int Front = 32;

            private sealed class PathState
            {
                public volatile IDatagramPath? Path;
                public uint PingSequence;
                public long LastHeard;
                public long NextOpen;
                public int Up;
                public int Opening;
                public string? LastError;
            }

            private readonly MultipathBackend _owner;
            private readonly MultipathOptions _options;
            private readonly MultipathKey _key;
            private readonly IPEndPoint _relay;
            private readonly ISessionUser _user;
            private readonly ulong _id;
            private readonly PathState[] _paths;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly TaskCompletionSource<bool> _answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Sending: one frame buffer shared by the capture loop, the flush of held packets and the pings.
            private readonly object _sendGate = new object();
            private readonly byte[] _frame = PacketBufferPool.Rent(PacketBufferPool.DatagramSize);
            private readonly byte[] _control = new byte[Front + MultipathFrame.Overhead + 16];
            private uint _sequence;

            // Receiving: the routes' receive loops all end up here.
            private readonly object _receiveGate = new object();
            private readonly ReplayWindow _window = new ReplayWindow();
            private uint _relaySession;

            private long _lastHeard = Environment.TickCount64;
            private int _refusalReported;
            private int _closed;

            public Session(MultipathBackend owner, IPEndPoint relay, ISessionUser user)
            {
                _owner = owner;
                _options = owner._options;
                _key = _options.Key;
                _relay = relay;
                _user = user;
                _paths = _options.Routes.Select(_ => new PathState()).ToArray();

                Span<byte> id = stackalloc byte[8];

                System.Security.Cryptography.RandomNumberGenerator.Fill(id);

                _id = BinaryPrimitives.ReadUInt64BigEndian(id) | 1; // never zero
            }

            public bool IsUp(int path) => Volatile.Read(ref _paths[path].Up) != 0;

            private string RouteName(int path) => _options.Routes[path].Name;

            private void Report(string message) => _owner.Report($"{_user.Name}: {message}");

            // ---- opening -----------------------------------------------------------------------------------------

            /// <summary>Opens the routes and waits for the relay to answer on one of them.</summary>
            public async Task StartAsync(CancellationToken cancellationToken)
            {
                bool[] opened = await Task.WhenAll(Enumerable.Range(0, _paths.Length).Select(path => OpenPathAsync(path, cancellationToken))).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                if (!opened.Any(isOpen => isOpen))
                    throw new RouterException(RouterError.RelayUnreachable,
                        $"No route to the multipath relay {_relay} could be opened. " + string.Join(" ", _paths.Select((state, path) => $"{RouteName(path)}: {state.LastError}")));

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

                    if (Environment.TickCount64 >= deadline)
                        throw new RouterException(RouterError.RelayUnreachable,
                            $"The multipath relay {_relay} did not answer on any route ({string.Join(", ", _options.Routes.Select(route => route.Name))}) within {_options.ConnectTimeout.TotalSeconds:0.#} seconds. " +
                            "Check the address, that the relay is running and its UDP port is open, and the key: a relay stays silent to a key it does not know.");
                }

                Volatile.Write(ref _lastHeard, Environment.TickCount64);

                _ = Task.Run(MaintainAsync);
            }

            private async Task<bool> OpenPathAsync(int path, CancellationToken cancellationToken)
            {
                PathState state = _paths[path];
                string? error;

                try
                {
                    IDatagramPath opened = await _options.Routes[path].Provider.OpenPathAsync(_relay, path, this, cancellationToken).ConfigureAwait(false);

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

                    Report($"route '{RouteName(path)}' could not be opened: {error}");
                }

                return false;
            }

            // ---- sending -----------------------------------------------------------------------------------------

            /// <summary>One game packet, once on every open route. Does not block and does not allocate.</summary>
            public bool Send(ReadOnlySpan<byte> payload, uint address, ushort port)
            {
                if (payload.Length > MultipathFrame.MaxPayload) return false;

                lock (_sendGate)
                {
                    if (_closed != 0) return false;

                    payload.CopyTo(_frame.AsSpan(Front + MultipathFrame.HeaderLength));

                    FrameHeader header = new FrameHeader
                    {
                        Type = FrameType.ClientData,
                        Session = _id,
                        Sequence = ++_sequence,
                        Time = MultipathFrame.UnixTime(),
                        Address = address,
                        Port = port,
                        PayloadLength = payload.Length,
                    };

                    bool sent = false;

                    for (int path = 0; path < _paths.Length; path++)
                    {
                        IDatagramPath? route = _paths[path].Path;

                        if (route == null) continue;

                        // The route's number is part of what the tag covers, so each copy is sealed on its own.
                        header.Path = (byte)path;

                        int length = MultipathFrame.Write(_frame.AsSpan(Front), in header, _key);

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
                        BinaryPrimitives.WriteInt64BigEndian(_control.AsSpan(Front + MultipathFrame.HeaderLength), Stopwatch.GetTimestamp());

                        SendControl(route, path, FrameType.Ping, ++state.PingSequence, payloadLength: 8);
                    }
                }
            }

            /// <summary>Call with the send gate held.</summary>
            private void SendControl(IDatagramPath route, int path, FrameType type, uint sequence, int payloadLength)
            {
                FrameHeader header = new FrameHeader
                {
                    Type = type,
                    Path = (byte)path,
                    Session = _id,
                    Sequence = sequence,
                    Time = MultipathFrame.UnixTime(),
                    PayloadLength = payloadLength,
                };

                route.Send(_control, Front, MultipathFrame.Write(_control.AsSpan(Front), in header, _key));
            }

            // ---- receiving ---------------------------------------------------------------------------------------

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                if (Volatile.Read(ref _closed) != 0) return;
                if (!MultipathFrame.TryRead(buffer.AsSpan(offset, length), _key, out FrameHeader header) || header.Session != _id) return;

                switch (header.Type)
                {
                    case FrameType.Pong:
                        if (header.PayloadLength == 8)
                        {
                            long sentAt = BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(offset + MultipathFrame.HeaderLength));

                            Volatile.Write(ref _owner._counters[path].RoundTripMs, (int)Math.Clamp(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds, 0, 60000));
                        }

                        Heard(path);

                        _answered.TrySetResult(true);

                        break;

                    case FrameType.RelayData:
                        Heard(path);

                        Interlocked.Increment(ref _owner._counters[path].Received);

                        lock (_receiveGate)
                        {
                            // The relay opened this session anew (it restarted, or had closed the session as idle)
                            // and is numbering from 1 again. Frames of the session before are of no use any more.
                            if (header.Time < _relaySession) return;

                            if (header.Time > _relaySession)
                            {
                                _relaySession = header.Time;

                                _window.Reset();
                            }

                            if (!_window.Accept(header.Sequence))
                            {
                                Interlocked.Increment(ref _owner._duplicates);

                                return;
                            }

                            Interlocked.Increment(ref _owner._received);
                            Interlocked.Increment(ref _owner._counters[path].First);

                            _user.OnData(buffer, offset + MultipathFrame.HeaderLength, header.PayloadLength, header.Address, header.Port);
                        }

                        break;

                    case FrameType.Reject:
                        Refused(header.PayloadLength > 0 ? (RejectReason)buffer[offset + MultipathFrame.HeaderLength] : RejectReason.Unknown, header.Time);

                        break;
                }
            }

            private void Heard(int path)
            {
                long now = Environment.TickCount64;
                PathState state = _paths[path];

                Volatile.Write(ref state.LastHeard, now);
                Volatile.Write(ref _lastHeard, now);

                if (Interlocked.Exchange(ref state.Up, 1) == 0)
                {
                    int roundTrip = Volatile.Read(ref _owner._counters[path].RoundTripMs);

                    Report($"route '{RouteName(path)}' is up" + (roundTrip >= 0 ? $" ({roundTrip} ms to the relay)" : string.Empty));
                }
            }

            private void Refused(RejectReason reason, uint relayTime)
            {
                if (reason == RejectReason.DestinationNotAllowed)
                {
                    // Not the end of the session: another server on the same socket may be fine.
                    if (Interlocked.Exchange(ref _refusalReported, 1) == 0)
                        Report($"the relay {_relay} refuses to forward to a server this client is talking to. Its settings do not allow that address or port.");

                    return;
                }

                long difference = (long)MultipathFrame.UnixTime() - relayTime;

                RouterException error = reason switch
                {
                    RejectReason.ClockDifference => new RouterException(RouterError.RelayProtocol,
                        $"The multipath relay {_relay} refused the session because this PC's clock and the relay's differ by about {Math.Abs(difference) / 60} minutes. Set the clock (Windows: Settings, Time & language, Sync now)."),
                    RejectReason.RelayFull => new RouterException(RouterError.RelayUnreachable,
                        $"The multipath relay {_relay} is serving as many sessions as it is set up to and refused another."),
                    _ => new RouterException(RouterError.RelayProtocol, $"The multipath relay {_relay} refused the session."),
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

                Report($"route '{RouteName(path)}' failed: {error.Message}" + (OpenPaths() > 0 ? " Traffic continues on the other route." : string.Empty));
            }

            private int OpenPaths() => _paths.Count(state => state.Path != null);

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
                            else if (now - Volatile.Read(ref state.LastHeard) > (long)_options.RouteTimeout.TotalMilliseconds && Interlocked.Exchange(ref state.Up, 0) != 0)
                            {
                                Report($"route '{RouteName(path)}' stopped answering." + (_paths.Any(other => Volatile.Read(ref other.Up) != 0) ? " Traffic continues on the other route." : string.Empty));
                            }
                        }

                        if (now - Volatile.Read(ref _lastHeard) > (long)_options.RelayTimeout.TotalMilliseconds)
                        {
                            Fault(new RouterException(RouterError.RelayLost, $"The multipath relay {_relay} has not answered on any route for {_options.RelayTimeout.TotalSeconds:0.#} seconds."));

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

                        // Lets the relay free the session's port now instead of when it notices the silence.
                        if (sayGoodbye) SendControl(route, path, FrameType.Close, 0, payloadLength: 0);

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

            public string Name => $"multipath :{_sink.LocalPort}";

            public bool Send(Span<byte> packet, in UdpPacketInfo info)
            {
                // A fragment is not a whole datagram, and the relay would forward it as one.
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

            public string Name => "multipath probe";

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
