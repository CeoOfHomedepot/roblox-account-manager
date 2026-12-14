using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Backends.Socks5
{
    /// <summary>Where the proxy is and how to log in to it.</summary>
    public sealed class Socks5Options
    {
        public string Host { get; }
        public int Port { get; }
        public string? Username { get; }
        public string? Password { get; }

        /// <summary>How long connecting and the SOCKS handshake may take together.</summary>
        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

        public Socks5Options(string host, int port, string? username = null, string? password = null)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A proxy host is required.", nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));

            // RFC 1929 gives each one length byte.
            if (username != null && Encoding.UTF8.GetByteCount(username) > 255) throw new ArgumentException("The user name is longer than SOCKS5 allows (255 bytes).", nameof(username));
            if (password != null && Encoding.UTF8.GetByteCount(password) > 255) throw new ArgumentException("The password is longer than SOCKS5 allows (255 bytes).", nameof(password));

            Host = host.Trim();
            Port = port;
            Username = string.IsNullOrEmpty(username) ? null : username;
            Password = Username == null ? null : password ?? string.Empty;
        }

        /// <summary>Parses "host:port", "socks5://host:port" or "socks5://user:password@host:port".</summary>
        public static Socks5Options Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("The proxy address is empty.");

            string candidate = text.Trim();

            if (!candidate.Contains("://", StringComparison.Ordinal)) candidate = "socks5://" + candidate;

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0)
                throw new FormatException("A SOCKS5 proxy is written as host:port or socks5://user:password@host:port.");

            if (!uri.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase) && !uri.Scheme.Equals("socks5h", StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"'{uri.Scheme}' is not a SOCKS5 proxy. Only SOCKS5 can relay UDP.");

            string? user = null, password = null;

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                int colon = uri.UserInfo.IndexOf(':');

                user = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo.Substring(0, colon));
                password = colon < 0 ? string.Empty : Uri.UnescapeDataString(uri.UserInfo.Substring(colon + 1));
            }

            return new Socks5Options(uri.Host, uri.Port, user, password);
        }

        /// <summary>Safe to log: never includes the credentials.</summary>
        public override string ToString() => $"socks5://{Host}:{Port}";
    }

    /// <summary>The SOCKS5 UDP request header (RFC 1928 section 7): RSV RSV FRAG ATYP ADDR PORT, then the data.</summary>
    internal static class Socks5Datagram
    {
        /// <summary>The header for an IPv4 destination, the only kind this library sends.</summary>
        public const int Ipv4HeaderLength = 10;

        private const byte AddressIpv4 = 1;
        private const byte AddressDomain = 3;
        private const byte AddressIpv6 = 4;

        public static void WriteIpv4Header(Span<byte> header, uint address, ushort port)
        {
            header[0] = 0; header[1] = 0;   // reserved
            header[2] = 0;                  // not a fragment
            header[3] = AddressIpv4;
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(4), address);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(8), port);
        }

        /// <summary>
        /// Reads the header of a datagram the proxy relayed back. Only IPv4 senders are accepted: the router relays
        /// IPv4 only, so anything else cannot belong to a flow it knows.
        /// </summary>
        public static bool TryReadHeader(ReadOnlySpan<byte> datagram, out uint address, out ushort port, out int headerLength)
        {
            address = 0; port = 0; headerLength = 0;

            if (datagram.Length < Ipv4HeaderLength) return false;

            // FRAG != 0 is a piece of a fragmented datagram. Reassembly is optional in the RFC and nobody does it.
            if (datagram[2] != 0 || datagram[3] != AddressIpv4) return false;

            address = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(4));
            port = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(8));
            headerLength = Ipv4HeaderLength;

            return true;
        }

        public static bool IsKnownAddressType(byte type) => type == AddressIpv4 || type == AddressDomain || type == AddressIpv6;
    }

    /// <summary>
    /// One UDP ASSOCIATE: the TCP control connection that keeps it alive and the UDP socket that carries the datagrams.
    /// The proxy forgets the association when the TCP connection closes, so the two live and die together.
    /// </summary>
    internal sealed class Socks5UdpAssociation : IDisposable
    {
        private readonly Socket _control;
        private Socket? _udp;
        private int _disposed;

        public Socket Udp => _udp ?? throw new ObjectDisposedException(nameof(Socks5UdpAssociation));

        /// <summary>Where the proxy wants the datagrams sent.</summary>
        public IPEndPoint RelayEndPoint { get; }

        private Socks5UdpAssociation(Socket control, Socket udp, IPEndPoint relay)
        {
            _control = control;
            _udp = udp;
            RelayEndPoint = relay;
        }

        /// <exception cref="RouterException">Unreachable proxy, refused login, or a proxy that does not relay UDP.</exception>
        public static async Task<Socks5UdpAssociation> OpenAsync(Socks5Options options, CancellationToken cancellationToken)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            timeout.CancelAfter(options.ConnectTimeout);

            Socket? control = null;

            try
            {
                IPAddress proxyAddress = await ResolveAsync(options.Host, timeout.Token).ConfigureAwait(false);

                control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

                await control.ConnectAsync(new IPEndPoint(proxyAddress, options.Port), timeout.Token).ConfigureAwait(false);

                await NegotiateAsync(control, options, timeout.Token).ConfigureAwait(false);

                IPEndPoint relay = await RequestAssociateAsync(control, proxyAddress, timeout.Token).ConfigureAwait(false);

                // Idle proxies drop quiet control connections; keep-alives stop that without any SOCKS traffic.
                control.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

                Socket udp = OwnSockets.CreateConnected(relay);
                Socks5UdpAssociation association = new Socks5UdpAssociation(control, udp, relay);

                control = null; // owned by the association now

                return association;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RouterException(RouterError.RelayUnreachable, $"The proxy {options} did not answer within {options.ConnectTimeout.TotalSeconds:0.#} seconds.");
            }
            catch (SocketException x)
            {
                throw new RouterException(RouterError.RelayUnreachable, $"Could not reach the proxy {options}: {x.Message}", x, x.ErrorCode);
            }
            finally
            {
                control?.Dispose();
            }
        }

        /// <summary>
        /// Completes when the proxy closes the control connection, which ends the association. Nothing is ever sent
        /// on that connection after the handshake, so any read returning means it is over.
        /// </summary>
        public async Task WaitForCloseAsync(CancellationToken cancellationToken)
        {
            byte[] scratch = new byte[16];

            try
            {
                while (await _control.ReceiveAsync(scratch.AsMemory(), SocketFlags.None, cancellationToken).ConfigureAwait(false) > 0) { }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private static async Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(host, out IPAddress? literal))
            {
                if (literal.IsIPv4MappedToIPv6) literal = literal.MapToIPv4();

                if (literal.AddressFamily != AddressFamily.InterNetwork)
                    throw new RouterException(RouterError.RelayUnreachable, $"The proxy address {host} is IPv6. Only IPv4 proxies are supported.");

                return literal;
            }

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);

            if (addresses.Length == 0)
                throw new RouterException(RouterError.RelayUnreachable, $"The proxy host name {host} has no IPv4 address.");

            return addresses[0];
        }

        private static async Task NegotiateAsync(Socket control, Socks5Options options, CancellationToken cancellationToken)
        {
            bool haveCredentials = options.Username != null;

            // Version 5, then the methods we can do: 0 = no login, 2 = user name and password.
            byte[] greeting = haveCredentials ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 };

            await SendAllAsync(control, greeting, cancellationToken).ConfigureAwait(false);

            byte[] choice = new byte[2];

            await ReceiveExactAsync(control, choice, cancellationToken).ConfigureAwait(false);

            if (choice[0] != 5)
                throw new RouterException(RouterError.RelayProtocol, $"{options} did not answer as a SOCKS5 proxy. It may be an HTTP or SOCKS4 proxy, which cannot relay UDP.");

            switch (choice[1])
            {
                case 0: return;

                case 2 when haveCredentials:
                    break;

                case 0xFF:
                    throw new RouterException(RouterError.RelayAuthentication, haveCredentials
                        ? $"{options} accepts neither anonymous access nor a user name and password."
                        : $"{options} requires a user name and password.");

                default:
                    throw new RouterException(RouterError.RelayAuthentication, $"{options} asked for a login method that is not supported (method {choice[1]}).");
            }

            byte[] user = Encoding.UTF8.GetBytes(options.Username!);
            byte[] password = Encoding.UTF8.GetBytes(options.Password ?? string.Empty);
            byte[] login = new byte[3 + user.Length + password.Length];

            login[0] = 1; // version of the login sub-protocol (RFC 1929)
            login[1] = (byte)user.Length;
            user.CopyTo(login, 2);
            login[2 + user.Length] = (byte)password.Length;
            password.CopyTo(login, 3 + user.Length);

            await SendAllAsync(control, login, cancellationToken).ConfigureAwait(false);

            Array.Clear(login);
            Array.Clear(password);

            byte[] verdict = new byte[2];

            await ReceiveExactAsync(control, verdict, cancellationToken).ConfigureAwait(false);

            if (verdict[1] != 0)
                throw new RouterException(RouterError.RelayAuthentication, $"{options} rejected the user name or password.");
        }

        private static async Task<IPEndPoint> RequestAssociateAsync(Socket control, IPAddress proxyAddress, CancellationToken cancellationToken)
        {
            // CMD 3 = UDP ASSOCIATE. The address is where we will send from; all zeroes means "not known", which is
            // the honest answer behind a home router and what the RFC says to send then.
            byte[] request = { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 };

            await SendAllAsync(control, request, cancellationToken).ConfigureAwait(false);

            byte[] head = new byte[4];

            await ReceiveExactAsync(control, head, cancellationToken).ConfigureAwait(false);

            if (head[0] != 5)
                throw new RouterException(RouterError.RelayProtocol, "The proxy sent a malformed reply to the UDP request.");

            if (head[1] != 0) throw DescribeReply(head[1]);

            IPAddress bound;

            switch (head[3])
            {
                case 1:
                {
                    byte[] raw = new byte[4];

                    await ReceiveExactAsync(control, raw, cancellationToken).ConfigureAwait(false);

                    bound = new IPAddress(raw);

                    break;
                }

                case 3:
                {
                    byte[] length = new byte[1];

                    await ReceiveExactAsync(control, length, cancellationToken).ConfigureAwait(false);

                    byte[] name = new byte[length[0]];

                    await ReceiveExactAsync(control, name, cancellationToken).ConfigureAwait(false);

                    bound = await ResolveAsync(Encoding.ASCII.GetString(name), cancellationToken).ConfigureAwait(false);

                    break;
                }

                case 4:
                {
                    byte[] raw = new byte[16];

                    await ReceiveExactAsync(control, raw, cancellationToken).ConfigureAwait(false);

                    IPAddress v6 = new IPAddress(raw);

                    if (v6.IsIPv4MappedToIPv6) bound = v6.MapToIPv4();
                    else if (v6.Equals(IPAddress.IPv6Any)) bound = IPAddress.Any;
                    else throw new RouterException(RouterError.RelayProtocol, "The proxy only offers an IPv6 address for UDP. Only IPv4 is supported.");

                    break;
                }

                default:
                    throw new RouterException(RouterError.RelayProtocol, "The proxy sent a malformed reply to the UDP request.");
            }

            byte[] portBytes = new byte[2];

            await ReceiveExactAsync(control, portBytes, cancellationToken).ConfigureAwait(false);

            int port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);

            if (port == 0)
                throw new RouterException(RouterError.RelayProtocol, "The proxy accepted the UDP request but gave no port to send to.");

            // Proxies behind a NAT report the address they see on their own network card. Any answer that cannot be
            // reached from here (unspecified, or private when the proxy itself is public) means "same host as before".
            if (bound.Equals(IPAddress.Any) || (IsPrivate(bound) && !IsPrivate(proxyAddress))) bound = proxyAddress;

            return new IPEndPoint(bound, port);
        }

        private static RouterException DescribeReply(byte code)
        {
            switch (code)
            {
                case 7:
                    return new RouterException(RouterError.RelayUdpUnsupported, "This proxy does not relay UDP (it refused UDP ASSOCIATE). Game traffic needs a SOCKS5 proxy with UDP support; many web proxies do not have it.");
                case 2:
                    return new RouterException(RouterError.RelayUdpUnsupported, "The proxy's rules do not allow UDP relaying for this account.");
                case 1:
                    return new RouterException(RouterError.RelayProtocol, "The proxy reported a general failure setting up the UDP relay.");
                default:
                    return new RouterException(RouterError.RelayProtocol, $"The proxy refused the UDP relay (SOCKS5 reply code {code}).");
            }
        }

        private static bool IsPrivate(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;

            uint value = Ipv4Udp.ToUInt32(address);

            return (value >> 24) == 10                       // 10.0.0.0/8
                || (value >> 20) == 0xAC1                    // 172.16.0.0/12
                || (value >> 16) == 0xC0A8                   // 192.168.0.0/16
                || (value >> 22) == (0x64400000u >> 22)      // 100.64.0.0/10, carrier NAT
                || (value >> 16) == 0xA9FE;                  // 169.254.0.0/16
        }

        private static async Task SendAllAsync(Socket socket, byte[] data, CancellationToken cancellationToken)
        {
            int sent = 0;

            while (sent < data.Length)
                sent += await socket.SendAsync(data.AsMemory(sent), SocketFlags.None, cancellationToken).ConfigureAwait(false);
        }

        private static async Task ReceiveExactAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
        {
            int read = 0;

            while (read < buffer.Length)
            {
                int n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, cancellationToken).ConfigureAwait(false);

                if (n == 0) throw new RouterException(RouterError.RelayProtocol, "The proxy closed the connection during the SOCKS5 handshake.");

                read += n;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            OwnSockets.Close(Interlocked.Exchange(ref _udp, null));

            _control.Dispose();
        }
    }
}
