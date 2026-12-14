using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RAM.NetRouting.Tests.Support
{
    internal static class TestSockets
    {
        /// <summary>
        /// On Windows a UDP socket that sent to a port nobody listens on any more fails its next receive with a
        /// "connection reset". Probes close their sockets as soon as they are done, so the servers here must not care.
        /// </summary>
        public static void IgnoreUnreachable(Socket socket)
        {
            const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

            socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
    }

    /// <summary>
    /// Plays the game server: answers every datagram with the same bytes, as a server answers a connection request.
    /// It can be told to ignore some senders, which is how tests make one route "lossy".
    /// </summary>
    internal sealed class UdpEchoServer : IDisposable
    {
        private readonly Socket _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly ConcurrentQueue<IPEndPoint> _senders = new ConcurrentQueue<IPEndPoint>();
        private int _received;

        /// <summary>Return false to stay silent towards a sender.</summary>
        public Func<IPEndPoint, bool> ShouldReply { get; set; } = _ => true;

        public ushort Port { get; }

        public int Received => Volatile.Read(ref _received);

        /// <summary>Who has sent to the server, in order. This is "the address the game server sees".</summary>
        public IPEndPoint[] Senders => _senders.ToArray();

        public UdpEchoServer()
        {
            TestSockets.IgnoreUnreachable(_socket);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            Port = (ushort)((IPEndPoint)_socket.LocalEndPoint!).Port;

            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            byte[] buffer = new byte[4096];

            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token).ConfigureAwait(false);
                    IPEndPoint sender = (IPEndPoint)result.RemoteEndPoint;

                    Interlocked.Increment(ref _received);
                    _senders.Enqueue(sender);

                    if (ShouldReply(sender))
                        await _socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, sender, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
        }
    }

    /// <summary>
    /// A small but real SOCKS5 proxy with UDP ASSOCIATE, on loopback. It speaks the actual protocol, so the tests cover
    /// the handshake and the datagram format against an independent implementation rather than against themselves.
    /// </summary>
    internal sealed class FakeSocks5Server : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly ConcurrentBag<Socket> _connections = new ConcurrentBag<Socket>();
        private readonly ConcurrentBag<Socket> _udpSockets = new ConcurrentBag<Socket>();
        private readonly ConcurrentQueue<int> _outboundPorts = new ConcurrentQueue<int>();
        private int _associations;

        public int Port { get; }

        /// <summary>When set, clients must log in with exactly these.</summary>
        public string? RequiredUser { get; set; }
        public string? RequiredPassword { get; set; }

        /// <summary>False makes the proxy refuse UDP ASSOCIATE with "command not supported", like most HTTP-era proxies.</summary>
        public bool UdpSupported { get; set; } = true;

        /// <summary>Report 0.0.0.0 as the relay address, as proxies behind NAT do; the client must fall back to the proxy's own.</summary>
        public bool ReportUnspecifiedAddress { get; set; }

        /// <summary>Hang up right after agreeing to relay: the association is dead the moment the client gets it.</summary>
        public bool DropAfterAssociate { get; set; }

        /// <summary>Added to every datagram relayed back, to make this route measurably slower than loopback.</summary>
        public TimeSpan ReplyDelay { get; set; }

        public int Associations => Volatile.Read(ref _associations);

        /// <summary>The source ports the proxy uses towards servers: what a game server sees instead of the client.</summary>
        public int[] OutboundPorts => _outboundPorts.ToArray();

        public string Address => $"127.0.0.1:{Port}";

        /// <param name="port">A fixed port, to bring a proxy "back up" where a previous one was; 0 picks a free one.</param>
        public FakeSocks5Server(int port = 0)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _ = Task.Run(AcceptLoopAsync);
        }

        /// <summary>Closes every client's control connection, which ends their associations: the proxy "went down".</summary>
        public void DropClients()
        {
            foreach (Socket connection in _connections) connection.Dispose();
            foreach (Socket udp in _udpSockets) udp.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    Socket client = await _listener.AcceptSocketAsync(_stop.Token).ConfigureAwait(false);

                    _connections.Add(client);

                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private async Task ServeAsync(Socket client)
        {
            try
            {
                byte[] head = await ReadAsync(client, 2).ConfigureAwait(false);
                byte[] methods = await ReadAsync(client, head[1]).ConfigureAwait(false);

                bool needLogin = RequiredUser != null;
                byte wanted = needLogin ? (byte)2 : (byte)0;

                if (head[0] != 5 || Array.IndexOf(methods, wanted) < 0)
                {
                    await client.SendAsync(new byte[] { 5, 0xFF }).ConfigureAwait(false);
                    client.Dispose();

                    return;
                }

                await client.SendAsync(new byte[] { 5, wanted }).ConfigureAwait(false);

                if (needLogin)
                {
                    byte[] version = await ReadAsync(client, 2).ConfigureAwait(false);
                    string user = Encoding.UTF8.GetString(await ReadAsync(client, version[1]).ConfigureAwait(false));
                    byte[] passwordLength = await ReadAsync(client, 1).ConfigureAwait(false);
                    string password = Encoding.UTF8.GetString(await ReadAsync(client, passwordLength[0]).ConfigureAwait(false));

                    bool ok = user == RequiredUser && password == RequiredPassword;

                    await client.SendAsync(new byte[] { 1, ok ? (byte)0 : (byte)1 }).ConfigureAwait(false);

                    if (!ok) { client.Dispose(); return; }
                }

                byte[] request = await ReadAsync(client, 10).ConfigureAwait(false); // VER CMD RSV ATYP(1) ADDR(4) PORT(2)

                if (request[1] != 3 || !UdpSupported)
                {
                    await client.SendAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }).ConfigureAwait(false);
                    client.Dispose();

                    return;
                }

                Socket clientSide = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                Socket serverSide = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                TestSockets.IgnoreUnreachable(clientSide);
                TestSockets.IgnoreUnreachable(serverSide);
                clientSide.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                serverSide.Bind(new IPEndPoint(IPAddress.Loopback, 0));

                _udpSockets.Add(clientSide);
                _udpSockets.Add(serverSide);
                _outboundPorts.Enqueue(((IPEndPoint)serverSide.LocalEndPoint!).Port);

                byte[] reply = { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 };

                if (ReportUnspecifiedAddress) reply[4] = reply[5] = reply[6] = reply[7] = 0;

                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)((IPEndPoint)clientSide.LocalEndPoint!).Port);

                Interlocked.Increment(ref _associations);

                await client.SendAsync(reply).ConfigureAwait(false);

                if (DropAfterAssociate)
                {
                    client.Dispose();
                    clientSide.Dispose();
                    serverSide.Dispose();

                    return;
                }

                EndPoint?[] clientEndPoint = new EndPoint?[1];

                _ = Task.Run(() => ClientToServerAsync(clientSide, serverSide, clientEndPoint));
                _ = Task.Run(() => ServerToClientAsync(clientSide, serverSide, clientEndPoint));

                // The association lives exactly as long as the control connection.
                byte[] scratch = new byte[1];

                while (await client.ReceiveAsync(scratch, SocketFlags.None, _stop.Token).ConfigureAwait(false) > 0) { }

                clientSide.Dispose();
                serverSide.Dispose();
            }
            catch (Exception x) when (x is SocketException || x is ObjectDisposedException || x is OperationCanceledException || x is EndOfStreamException) { }
        }

        private async Task ClientToServerAsync(Socket clientSide, Socket serverSide, EndPoint?[] clientEndPoint)
        {
            byte[] buffer = new byte[4096];

            try
            {
                while (true)
                {
                    SocketReceiveFromResult result = await clientSide.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token).ConfigureAwait(false);

                    // RSV RSV FRAG ATYP=1 ADDR PORT DATA
                    if (result.ReceivedBytes < 10 || buffer[2] != 0 || buffer[3] != 1) continue;

                    Volatile.Write(ref clientEndPoint[0], result.RemoteEndPoint);

                    IPEndPoint target = new IPEndPoint(new IPAddress(buffer.AsSpan(4, 4)), BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(8)));

                    await serverSide.SendToAsync(buffer.AsMemory(10, result.ReceivedBytes - 10), SocketFlags.None, target, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception x) when (x is SocketException || x is ObjectDisposedException || x is OperationCanceledException) { }
        }

        private async Task ServerToClientAsync(Socket clientSide, Socket serverSide, EndPoint?[] clientEndPoint)
        {
            byte[] buffer = new byte[4096];

            try
            {
                while (true)
                {
                    SocketReceiveFromResult result = await serverSide.ReceiveFromAsync(buffer.AsMemory(10), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token).ConfigureAwait(false);
                    IPEndPoint from = (IPEndPoint)result.RemoteEndPoint;
                    EndPoint? client = Volatile.Read(ref clientEndPoint[0]);

                    if (client == null) continue;

                    buffer[0] = buffer[1] = buffer[2] = 0;
                    buffer[3] = 1;
                    from.Address.TryWriteBytes(buffer.AsSpan(4, 4), out _);
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(8), (ushort)from.Port);

                    if (ReplyDelay > TimeSpan.Zero) await Task.Delay(ReplyDelay, _stop.Token).ConfigureAwait(false);

                    await clientSide.SendToAsync(buffer.AsMemory(0, 10 + result.ReceivedBytes), SocketFlags.None, client, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception x) when (x is SocketException || x is ObjectDisposedException || x is OperationCanceledException) { }
        }

        private static async Task<byte[]> ReadAsync(Socket socket, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;

            while (read < count)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None).ConfigureAwait(false);

                if (n == 0) throw new EndOfStreamException();

                read += n;
            }

            return buffer;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();

            DropClients();
        }
    }
}
