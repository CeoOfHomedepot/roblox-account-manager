using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Backends.Relay;
using Xunit;

namespace RAM.NetRouting.Tests.Support
{
    /// <summary>
    /// The real relay: relay-server's ram-relayd, built by cargo. The client's tests run against it, so that client
    /// and relay are checked against each other and not each against a copy of itself.
    /// </summary>
    internal static class RelayBinary
    {
        /// <summary>CI sets this: there, a missing relay is a failure, not a reason to skip.</summary>
        public static bool Required => Environment.GetEnvironmentVariable("RAM_REQUIRE_RELAY") == "1";

        public static string? Path { get; } = Find();

        private static string? Find()
        {
            for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                string candidate = System.IO.Path.Combine(directory.FullName, "relay-server", "target", "release", "ram-relayd.exe");

                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }
    }

    /// <summary>A test that needs the relay binary. Skipped where it has not been built (no Rust on the machine), except in CI.</summary>
    public sealed class RelayFactAttribute : FactAttribute
    {
        public RelayFactAttribute()
        {
            if (RelayBinary.Path == null && !RelayBinary.Required)
                Skip = "relay-server has not been built (cargo build --release in relay-server). CI always runs this test.";
        }
    }

    /// <summary>One operator's relays for the length of a test: a master key, and the relays started with it.</summary>
    internal sealed class RelayFleet : IDisposable
    {
        private readonly List<RustRelay> _relays = new List<RustRelay>();
        private readonly byte[] _masterKey = RandomNumberGenerator.GetBytes(32);

        public byte[] MasterKey => _masterKey;

        public string Directory { get; }

        public RelayFleet()
        {
            Assert.True(RelayBinary.Path != null, "relay-server/target/release/ram-relayd.exe was not found. Build it with: cargo build --release --manifest-path relay-server/Cargo.toml");

            Directory = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "relay-" + Guid.NewGuid().ToString("N").Substring(0, 12));

            System.IO.Directory.CreateDirectory(Directory);

            File.WriteAllText(Path.Combine(Directory, "master.key"), Convert.ToBase64String(_masterKey));

            // The game server of these tests is on loopback, so that is what the exits may send to.
            File.WriteAllText(Path.Combine(Directory, "ranges.txt"), "127.0.0.0/8\n");
        }

        /// <summary>A user's token, worked out the way the relay's documentation says: so the tests also check that description.</summary>
        public RelayToken Token(uint user) => RelayToken.Parse(MintToken(_masterKey, user));

        public static string MintToken(byte[] masterKey, uint user)
        {
            byte[] label = Encoding.ASCII.GetBytes("ram-relay/user-key/v2");
            byte[] input = new byte[label.Length + 4];

            label.CopyTo(input, 0);
            BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(label.Length), user);

            byte[] token = new byte[36];

            BinaryPrimitives.WriteUInt32BigEndian(token, user);
            HMACSHA256.HashData(masterKey, input).CopyTo(token, 4);

            return Convert.ToBase64String(token);
        }

        /// <param name="settings">More lines for the configuration's top level and [limits], e.g. "revoked_users = [7]".</param>
        /// <param name="exitSettings">Lines replacing the [exit] section's defaults (allowlist of loopback, every port).</param>
        public RustRelay StartExit(ushort id = 1, int port = 0, string settings = "", string limits = "", string? exitSettings = null) =>
            Start(id, port, "exit", settings, limits, exitSettings ?? "allow_file = \"ranges.txt\"\nports = \"1-65535\"", null);

        public RustRelay StartEntry(ushort id, params RustRelay[] exits) =>
            StartEntry(id, exits.Select(exit => (exit.Id, exit.Address)).ToArray());

        public RustRelay StartEntry(ushort id, (ushort Id, string Address)[] exits, string settings = "", string limits = "") =>
            Start(id, 0, "entry", settings, limits, null, "exits = [" + string.Join(", ", exits.Select(exit => $"{{ id = {exit.Id}, address = \"{exit.Address}\" }}")) + "]\nprobe_interval_ms = 100");

        private RustRelay Start(ushort id, int port, string role, string settings, string limits, string? exit, string? entry)
        {
            StringBuilder config = new StringBuilder();

            config.Append($"role = \"{role}\"\nid = {id}\nlisten = \"127.0.0.1:{port}\"\nmaster_key_file = \"master.key\"\n{settings}\n");

            if (limits.Length > 0) config.Append($"\n[limits]\n{limits}\n");
            if (exit != null) config.Append($"\n[exit]\n{exit}\n");
            if (entry != null) config.Append($"\n[entry]\n{entry}\n");

            string path = Path.Combine(Directory, $"relay-{id}-{_relays.Count}.toml");

            File.WriteAllText(path, config.ToString());

            RustRelay relay = new RustRelay(id, path);

            _relays.Add(relay);

            WaitUntilAnswering(relay);

            return relay;
        }

        /// <summary>
        /// A relay that has printed its port is not necessarily answering yet: on a busy machine a program that was
        /// just started can take some hundreds of milliseconds over its first packets. Tests are about what the relay
        /// does, not about how fast it starts, so each one is asked until it answers.
        /// </summary>
        private void WaitUntilAnswering(RustRelay relay)
        {
            RelayToken token = Token(0xFFFFFF00);
            byte[] frame = new byte[RelayFrame.Overhead];
            byte[] answer = new byte[256];

            using System.Net.Sockets.Socket socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);

            TestSockets.IgnoreUnreachable(socket);

            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.ReceiveTimeout = 100;

            long deadline = Environment.TickCount64 + 15000;

            for (uint sequence = 1; Environment.TickCount64 < deadline; sequence++)
            {
                RelayHeader header = new RelayHeader { Type = RelayFrameType.Probe, User = token.User, Session = 1, Sequence = sequence, Time = RelayFrame.UnixTime() };

                socket.SendTo(frame, 0, RelayFrame.Write(frame, in header, token), System.Net.Sockets.SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relay.Port));

                try
                {
                    int received = socket.Receive(answer);

                    if (RelayFrame.TryRead(answer.AsSpan(0, received), token, out RelayHeader reply) && reply.Type == RelayFrameType.ProbeReply) return;
                }
                catch (System.Net.Sockets.SocketException x) when (x.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut) { }
            }

            throw new InvalidOperationException($"The relay on port {relay.Port} was started but did not answer within 15 seconds: " + string.Join(" | ", relay.Log));
        }

        public void Dispose()
        {
            foreach (RustRelay relay in _relays) relay.Dispose();

            try { System.IO.Directory.Delete(Directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>One running ram-relayd process.</summary>
    internal sealed class RustRelay : IDisposable
    {
        private readonly Process _process;
        private readonly TaskCompletionSource<int> _listening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();
        private volatile Dictionary<string, long> _stats = new Dictionary<string, long>();
        private int _stopped;

        public ushort Id { get; }

        public int Port { get; }

        public string Address => $"127.0.0.1:{Port}";

        /// <summary>What the relay has logged, apart from its counters.</summary>
        public string[] Log => _lines.ToArray();

        public RustRelay(ushort id, string configPath)
        {
            Id = id;

            _process = new Process
            {
                StartInfo = new ProcessStartInfo(RelayBinary.Path!)
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            foreach (string argument in new[] { "run", "--config", configPath, "--stats-every", "40" }) _process.StartInfo.ArgumentList.Add(argument);

            _process.ErrorDataReceived += (_, e) => OnLine(e.Data);
            _process.Start();
            _process.BeginErrorReadLine();

            if (!_listening.Task.Wait(10000))
            {
                Dispose();

                throw new InvalidOperationException("The relay did not start: " + string.Join(" | ", _lines));
            }

            Port = _listening.Task.Result;
        }

        private void OnLine(string? line)
        {
            if (line == null) return;

            if (line.StartsWith("stats ", StringComparison.Ordinal))
            {
                Dictionary<string, long> stats = new Dictionary<string, long>();

                foreach (string pair in line.Substring(6).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = pair.IndexOf('=');

                    if (equals > 0 && long.TryParse(pair.AsSpan(equals + 1), out long value)) stats[pair.Substring(0, equals)] = value;
                }

                _stats = stats;

                return;
            }

            _lines.Enqueue(line);

            if (line.StartsWith("listening on ", StringComparison.Ordinal) && IPEndPoint.TryParse(line.Substring(13), out IPEndPoint? address))
                _listening.TrySetResult(address.Port);
            else if (line.StartsWith("error:", StringComparison.Ordinal))
                _listening.TrySetException(new InvalidOperationException(line));
        }

        /// <summary>One of the relay's counters, as it last printed them (every 40 ms).</summary>
        public long Stat(string name) => _stats.TryGetValue(name, out long value) ? value : 0;

        /// <summary>Stops the relay the hard way, as a crash or a reboot would.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

            try
            {
                if (!_process.HasExited) _process.Kill();

                _process.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            _process.Dispose();
        }
    }

    /// <summary>
    /// A path to a relay that loses what it is told to lose. It is the plain path underneath, so everything else
    /// about it is real: sockets, the relay's replies, timing.
    /// </summary>
    internal sealed class LossyPath : IDatagramPathProvider
    {
        private readonly SocketPathProvider _inner = new SocketPathProvider(null);
        private readonly ConcurrentDictionary<Wrapper, byte> _open = new ConcurrentDictionary<Wrapper, byte>();
        private int _opened;

        /// <summary>Given a frame's type and number: true to lose it on its way to the relay.</summary>
        public Func<RelayFrameType, uint, bool> LoseOutbound { get; set; } = (_, _) => false;

        /// <summary>The same for frames coming from the relay.</summary>
        public Func<RelayFrameType, uint, bool> LoseInbound { get; set; } = (_, _) => false;

        /// <summary>Nothing gets through in either direction: a cable pulled somewhere along the way.</summary>
        public volatile bool Dead;

        /// <summary>Everything from the relay arrives this many milliseconds late: a longer road.</summary>
        public volatile int DelayMs;

        /// <summary>The path cannot even be opened: the adapter is gone, the proxy refuses.</summary>
        public volatile bool Unpluggable;

        public int Opened => Volatile.Read(ref _opened);

        public RelayPath To(string relay, string name) => new RelayPath(relay, name, this);

        public async ValueTask<IDatagramPath> OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken)
        {
            if (Unpluggable) throw new RouterException(RouterError.RelayUnreachable, "the test path is unplugged");

            Wrapper wrapper = new Wrapper(this, path, sink);

            wrapper.Inner = await _inner.OpenPathAsync(destination, path, wrapper, cancellationToken).ConfigureAwait(false);

            _open[wrapper] = 0;

            Interlocked.Increment(ref _opened);

            return wrapper;
        }

        /// <summary>Every open instance of the path breaks, the way a proxy hanging up does.</summary>
        public void Break(string why)
        {
            foreach (Wrapper wrapper in _open.Keys) wrapper.Break(why);
        }

        private static (RelayFrameType Type, uint Sequence) Peek(byte[] buffer, int offset) =>
            ((RelayFrameType)buffer[offset + 2], BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset + 16)));

        private sealed class Wrapper : IDatagramPath, IDatagramPathSink
        {
            private readonly LossyPath _owner;
            private readonly int _path;
            private readonly IDatagramPathSink _sink;
            private int _closed;

            public IDatagramPath? Inner;

            public Wrapper(LossyPath owner, int path, IDatagramPathSink sink)
            {
                _owner = owner;
                _path = path;
                _sink = sink;
            }

            public int Headroom => 0;

            public bool Send(byte[] buffer, int offset, int length)
            {
                (RelayFrameType type, uint sequence) = Peek(buffer, offset);

                // Lost on the way, which the sender cannot tell from sent.
                if (_owner.Dead || _owner.LoseOutbound(type, sequence)) return true;

                return Inner != null && Inner.Send(buffer, offset, length);
            }

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                (RelayFrameType type, uint sequence) = Peek(buffer, offset);

                if (_owner.Dead || _owner.LoseInbound(type, sequence)) return;

                int delay = _owner.DelayMs;

                if (delay <= 0)
                {
                    _sink.OnDatagram(path, buffer, offset, length);

                    return;
                }

                // The buffer goes back to its owner now, so what arrives later is a copy, with the same room in front.
                byte[] copy = new byte[64 + length];

                buffer.AsSpan(offset, length).CopyTo(copy.AsSpan(64));

                _ = Task.Delay(delay).ContinueWith(_ => { if (Volatile.Read(ref _closed) == 0) _sink.OnDatagram(path, copy, 64, length); });
            }

            public void OnPathFaulted(int path, RouterException error) => _sink.OnPathFaulted(path, error);

            public void Break(string why)
            {
                if (Volatile.Read(ref _closed) == 0) _sink.OnPathFaulted(_path, new RouterException(RouterError.RelayLost, why));
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;

                _owner._open.TryRemove(this, out _);

                Inner?.Dispose();
            }
        }
    }
}
