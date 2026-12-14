using System;
using System.Net;
using System.Net.Sockets;

namespace RAM.NetRouting.Backends.WireGuard
{
    /// <summary>One WireGuard peer: the same information as a provider's .conf file.</summary>
    public sealed class WireGuardOptions
    {
        private const int KeySize = 32;

        /// <summary>This side's private key, 32 bytes.</summary>
        public byte[] PrivateKey { get; }

        /// <summary>The server's public key, 32 bytes.</summary>
        public byte[] PeerPublicKey { get; }

        /// <summary>Optional extra shared key, 32 bytes.</summary>
        public byte[]? PresharedKey { get; init; }

        public string EndpointHost { get; }
        public int EndpointPort { get; }

        /// <summary>This side's address inside the tunnel (the Address line of the config).</summary>
        public IPAddress Address { get; }

        /// <summary>Seconds between keep-alives; 0 for none. 25 keeps home routers from forgetting the tunnel.</summary>
        public ushort PersistentKeepalive { get; init; } = 25;

        /// <summary>How long the first handshake may take before the tunnel counts as unreachable.</summary>
        public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

        public WireGuardOptions(byte[] privateKey, byte[] peerPublicKey, string endpointHost, int endpointPort, IPAddress address)
        {
            if (privateKey == null || privateKey.Length != KeySize) throw Invalid("The private key must be 32 bytes.");
            if (peerPublicKey == null || peerPublicKey.Length != KeySize) throw Invalid("The peer's public key must be 32 bytes.");
            if (string.IsNullOrWhiteSpace(endpointHost)) throw Invalid("The endpoint host is missing.");
            if (endpointPort <= 0 || endpointPort > 65535) throw Invalid("The endpoint port is out of range.");
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) throw Invalid("The tunnel address must be an IPv4 address.");

            PrivateKey = privateKey;
            PeerPublicKey = peerPublicKey;
            EndpointHost = endpointHost.Trim();
            EndpointPort = endpointPort;
            Address = address;
        }

        /// <summary>
        /// Reads a standard WireGuard configuration ([Interface] and one [Peer]). Lines this library has no use for
        /// (DNS, MTU, AllowedIPs, ...) are ignored: nothing here changes the system's network settings.
        /// </summary>
        /// <exception cref="RouterException"><see cref="RouterError.WireGuardConfiguration"/></exception>
        public static WireGuardOptions Parse(string configuration)
        {
            if (string.IsNullOrWhiteSpace(configuration)) throw Invalid("The configuration is empty.");

            string section = string.Empty;
            string? privateKey = null, publicKey = null, presharedKey = null, endpoint = null, address = null, keepalive = null;
            int peers = 0;

            foreach (string raw in configuration.Split('\n'))
            {
                string line = raw;
                int comment = line.IndexOf('#');

                if (comment >= 0) line = line.Substring(0, comment);

                line = line.Trim();

                if (line.Length == 0) continue;

                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();

                    if (section == "peer") peers++;

                    continue;
                }

                // Keys are base64 and end in '=', so only the first '=' separates name from value.
                int equals = line.IndexOf('=');

                if (equals <= 0) continue;

                string name = line.Substring(0, equals).Trim().ToLowerInvariant();
                string value = line.Substring(equals + 1).Trim();

                if (section == "interface")
                {
                    if (name == "privatekey") privateKey = value;
                    else if (name == "address") address = value;
                }
                else if (section == "peer" && peers == 1)
                {
                    if (name == "publickey") publicKey = value;
                    else if (name == "presharedkey") presharedKey = value;
                    else if (name == "endpoint") endpoint = value;
                    else if (name == "persistentkeepalive") keepalive = value;
                }
            }

            if (peers > 1) throw Invalid("The configuration has more than one [Peer]. Use a configuration with a single server.");
            if (privateKey == null) throw Invalid("[Interface] has no PrivateKey.");
            if (address == null) throw Invalid("[Interface] has no Address.");
            if (publicKey == null) throw Invalid("[Peer] has no PublicKey.");
            if (endpoint == null) throw Invalid("[Peer] has no Endpoint.");

            (string host, int port) = SplitEndpoint(endpoint);

            WireGuardOptions options = new WireGuardOptions(DecodeKey(privateKey, "PrivateKey"), DecodeKey(publicKey, "PublicKey"), host, port, PickIpv4Address(address))
            {
                PresharedKey = presharedKey == null ? null : DecodeKey(presharedKey, "PresharedKey"),
                PersistentKeepalive = ParseKeepalive(keepalive),
            };

            return options;
        }

        /// <summary>"10.2.0.2/32, fd00::2/128" -> 10.2.0.2: the first IPv4 address, without its prefix length.</summary>
        private static IPAddress PickIpv4Address(string value)
        {
            foreach (string part in value.Split(','))
            {
                string candidate = part.Trim();
                int slash = candidate.IndexOf('/');

                if (slash >= 0) candidate = candidate.Substring(0, slash);

                if (IPAddress.TryParse(candidate, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork) return parsed;
            }

            throw Invalid("Address has no IPv4 address. Game traffic is relayed over IPv4 only.");
        }

        private static (string Host, int Port) SplitEndpoint(string endpoint)
        {
            int colon = endpoint.LastIndexOf(':');

            if (colon <= 0 || !int.TryParse(endpoint.AsSpan(colon + 1), out int port) || port <= 0 || port > 65535)
                throw Invalid("Endpoint must be written as host:port.");

            string host = endpoint.Substring(0, colon).Trim();

            if (host.StartsWith('[') && host.EndsWith(']')) throw Invalid("The endpoint is an IPv6 address. Only IPv4 endpoints are supported.");

            return (host, port);
        }

        private static ushort ParseKeepalive(string? value)
        {
            // Not given: keep the default, which suits a client behind a home router. "off" is an explicit choice.
            if (string.IsNullOrEmpty(value)) return 25;
            if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) return 0;

            if (!ushort.TryParse(value, out ushort seconds)) throw Invalid("PersistentKeepalive must be a number of seconds.");

            return seconds;
        }

        private static byte[] DecodeKey(string value, string name)
        {
            byte[] key;

            try { key = Convert.FromBase64String(value); }
            catch (FormatException) { throw Invalid($"{name} is not valid base64."); }

            if (key.Length != KeySize) throw Invalid($"{name} must be 32 bytes; this one is {key.Length}.");

            return key;
        }

        private static RouterException Invalid(string message) => new RouterException(RouterError.WireGuardConfiguration, "WireGuard configuration: " + message);

        /// <summary>Safe to log: never includes a key.</summary>
        public override string ToString() => $"wireguard://{EndpointHost}:{EndpointPort}/{Address}";
    }
}
