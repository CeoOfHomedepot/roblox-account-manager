using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Backends.Multipath;
using RAM.NetRouting.Multipath;

namespace RAM.NetRouting.Tests.Support
{
    /// <summary>
    /// A route to the relay that loses what it is told to lose. It is the plain route underneath, so everything
    /// else about it is real: sockets, the relay's replies, timing.
    /// </summary>
    internal sealed class LossyRoute : IDatagramPathProvider
    {
        private readonly SocketPathProvider _inner = new SocketPathProvider(null);
        private readonly ConcurrentDictionary<Wrapper, byte> _open = new ConcurrentDictionary<Wrapper, byte>();
        private int _opened;

        /// <summary>Given a frame's type and number: true to lose it on its way to the relay.</summary>
        public Func<FrameType, uint, bool> LoseOutbound { get; set; } = (_, _) => false;

        /// <summary>The same for frames coming from the relay.</summary>
        public Func<FrameType, uint, bool> LoseInbound { get; set; } = (_, _) => false;

        /// <summary>Nothing gets through in either direction: a cable pulled somewhere along the way.</summary>
        public volatile bool Dead;

        /// <summary>The route cannot even be opened: the adapter is gone, the proxy refuses.</summary>
        public volatile bool Unpluggable;

        public int Opened => Volatile.Read(ref _opened);

        public MultipathRoute AsRoute(string name) => MultipathRoute.Custom(name, this);

        public async ValueTask<IDatagramPath> OpenPathAsync(IPEndPoint destination, int path, IDatagramPathSink sink, CancellationToken cancellationToken)
        {
            if (Unpluggable) throw new RouterException(RouterError.RelayUnreachable, "the test route is unplugged");

            Wrapper wrapper = new Wrapper(this, path, sink);

            wrapper.Inner = await _inner.OpenPathAsync(destination, path, wrapper, cancellationToken).ConfigureAwait(false);

            _open[wrapper] = 0;

            Interlocked.Increment(ref _opened);

            return wrapper;
        }

        /// <summary>Every open instance of the route breaks, the way a proxy hanging up does.</summary>
        public void Break(string why)
        {
            foreach (Wrapper wrapper in _open.Keys) wrapper.Break(why);
        }

        private static (FrameType Type, uint Sequence) Peek(byte[] buffer, int offset) =>
            ((FrameType)(buffer[offset + 1] & 0x0F), BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset + 12)));

        private sealed class Wrapper : IDatagramPath, IDatagramPathSink
        {
            private readonly LossyRoute _owner;
            private readonly int _path;
            private readonly IDatagramPathSink _sink;
            private int _closed;

            public IDatagramPath? Inner;

            public Wrapper(LossyRoute owner, int path, IDatagramPathSink sink)
            {
                _owner = owner;
                _path = path;
                _sink = sink;
            }

            public int Headroom => 0;

            public bool Send(byte[] buffer, int offset, int length)
            {
                (FrameType type, uint sequence) = Peek(buffer, offset);

                // Lost on the way, which the sender cannot tell from sent.
                if (_owner.Dead || _owner.LoseOutbound(type, sequence)) return true;

                return Inner != null && Inner.Send(buffer, offset, length);
            }

            public void OnDatagram(int path, byte[] buffer, int offset, int length)
            {
                (FrameType type, uint sequence) = Peek(buffer, offset);

                if (_owner.Dead || _owner.LoseInbound(type, sequence)) return;

                _sink.OnDatagram(path, buffer, offset, length);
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

    /// <summary>A multipath client reduced to its frames: one socket per route, nothing automatic. For testing the relay on its own.</summary>
    internal sealed class RawMultipathClient : IDisposable
    {
        private readonly MultipathKey _key;
        private readonly IPEndPoint _relay;

        public Socket[] Routes { get; }

        public ulong Session { get; set; } = (ulong)Random.Shared.NextInt64() | 1;

        /// <summary>The last frame sent, byte for byte: what someone listening on the line would have recorded.</summary>
        public byte[] LastFrame { get; private set; } = Array.Empty<byte>();

        public RawMultipathClient(MultipathRelayServer relay, MultipathKey key, int routes = 2)
        {
            _key = key;
            _relay = relay.LocalEndPoint;

            Routes = new Socket[routes];

            for (int i = 0; i < routes; i++) Routes[i] = NewSocket();
        }

        public static Socket NewSocket()
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            TestSockets.IgnoreUnreachable(socket);

            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            return socket;
        }

        public void Send(int route, FrameType type, uint sequence, ushort port = 0, string payload = "", uint address = Wire.Loopback, uint? time = null, MultipathKey? key = null)
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(payload);
            byte[] frame = new byte[MultipathFrame.Overhead + bytes.Length];

            bytes.CopyTo(frame, MultipathFrame.HeaderLength);

            FrameHeader header = new FrameHeader
            {
                Type = type,
                Path = (byte)route,
                Session = Session,
                Sequence = sequence,
                Time = time ?? MultipathFrame.UnixTime(),
                Address = address,
                Port = port,
                PayloadLength = bytes.Length,
            };

            MultipathFrame.Write(frame, in header, key ?? _key);

            LastFrame = frame;

            Routes[route].SendTo(frame, _relay);
        }

        public void SendRaw(Socket from, byte[] datagram) => from.SendTo(datagram, _relay);

        /// <summary>The next frame from the relay on a route, or null if none comes in time.</summary>
        public (FrameHeader Header, string Payload)? Receive(int route, int timeoutMs = 2000) => Receive(Routes[route], timeoutMs);

        public (FrameHeader Header, string Payload)? Receive(Socket socket, int timeoutMs = 2000)
        {
            byte[] buffer = new byte[4096];

            socket.ReceiveTimeout = timeoutMs;

            try
            {
                int received = socket.Receive(buffer);

                if (!MultipathFrame.TryRead(buffer.AsSpan(0, received), _key, out FrameHeader header))
                    throw new InvalidOperationException("The relay sent something that is not a valid frame.");

                return (header, System.Text.Encoding.ASCII.GetString(buffer, MultipathFrame.HeaderLength, header.PayloadLength));
            }
            catch (SocketException x) when (x.SocketErrorCode == SocketError.TimedOut)
            {
                return null;
            }
        }

        public void Dispose()
        {
            foreach (Socket route in Routes) route.Dispose();
        }
    }
}
