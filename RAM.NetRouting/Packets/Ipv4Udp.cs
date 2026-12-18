using System;
using System.Buffers.Binary;
using System.Net;

namespace RAM.NetRouting.Packets
{
    /// <summary>
    /// What the forwarding loop needs from one IPv4 UDP packet. Addresses are numbers in the order people read them
    /// (1.2.3.4 is 0x01020304), which is also how WinDivert reports them.
    /// </summary>
    public struct UdpPacketInfo
    {
        public uint SourceAddress;
        public uint DestinationAddress;
        public ushort SourcePort;
        public ushort DestinationPort;

        /// <summary>Where the UDP payload starts in the packet.</summary>
        public int PayloadOffset;
        public int PayloadLength;

        /// <summary>The length the IP header claims, which is what counts; a captured buffer can be longer.</summary>
        public int TotalLength;

        /// <summary>The packet is one piece of a larger datagram (only the first piece has the UDP header).</summary>
        public bool IsFragment;
    }

    /// <summary>Reading and writing IPv4 UDP packets in place, without allocating.</summary>
    public static class Ipv4Udp
    {
        public const int IpHeaderLength = 20;
        public const int UdpHeaderLength = 8;

        /// <summary>
        /// Room to leave in front of a payload so that the IP and UDP headers can be written in place later.
        /// Relays receive at this offset; nothing is copied to turn a received datagram into a packet for the client.
        /// </summary>
        public const int Headroom = IpHeaderLength + UdpHeaderLength;

        private const byte ProtocolUdp = 17;

        public static bool TryParse(ReadOnlySpan<byte> packet, out UdpPacketInfo info)
        {
            info = default;

            if (packet.Length < Headroom) return false;
            if ((packet[0] >> 4) != 4) return false;

            int headerLength = (packet[0] & 0x0F) * 4;

            if (headerLength < IpHeaderLength || packet[9] != ProtocolUdp) return false;

            int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2));

            if (totalLength > packet.Length || totalLength < headerLength + UdpHeaderLength) return false;

            ushort fragment = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6));

            // A later piece of a fragmented datagram: no UDP header, so nothing here can be attributed to a socket.
            if ((fragment & 0x1FFF) != 0) return false;

            info.IsFragment = (fragment & 0x2000) != 0;
            info.SourceAddress = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12));
            info.DestinationAddress = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16));
            info.SourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength));
            info.DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 2));
            info.PayloadOffset = headerLength + UdpHeaderLength;
            info.TotalLength = totalLength;

            int udpLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 4));

            // A whole datagram says how long it is; a first fragment's UDP length describes the reassembled one.
            if (info.IsFragment)
                info.PayloadLength = totalLength - info.PayloadOffset;
            else
            {
                if (udpLength < UdpHeaderLength || headerLength + udpLength > totalLength) return false;

                info.PayloadLength = udpLength - UdpHeaderLength;
            }

            return true;
        }

        /// <summary>
        /// The source port of an IPv6 UDP packet that has no extension headers, which is all the router needs from IPv6:
        /// it does not relay it, it only has to know whose packet it is.
        /// </summary>
        public static bool TryGetIpv6UdpSourcePort(ReadOnlySpan<byte> packet, out ushort sourcePort)
        {
            sourcePort = 0;

            if (packet.Length < 40 || (packet[0] >> 4) != 6) return false;

            // Extension headers may sit between the IPv6 header and UDP; each says what follows it.
            byte next = packet[6];
            int offset = 40;

            for (int headers = 0; next != ProtocolUdp; headers++)
            {
                if (headers >= 8 || packet.Length < offset + 8) return false;

                switch (next)
                {
                    case 0:  // hop-by-hop options
                    case 43: // routing
                    case 60: // destination options
                        next = packet[offset];
                        offset += (packet[offset + 1] + 1) * 8;
                        break;

                    case 44: // fragment: only the first fragment carries the UDP header
                        if ((BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2)) & 0xFFF8) != 0) return false;

                        next = packet[offset];
                        offset += 8;
                        break;

                    case 51: // authentication header
                        next = packet[offset];
                        offset += (packet[offset + 1] + 2) * 4;
                        break;

                    default: // encrypted (ESP) or unknown: the port cannot be read
                        return false;
                }
            }

            if (packet.Length < offset + 8) return false;

            sourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset));

            return true;
        }

        /// <summary>
        /// Writes a 20-byte IPv4 header and an 8-byte UDP header at the start of <paramref name="packet"/> for a payload
        /// that is already in place right behind them. Checksums are left zero: the caller computes them, either with
        /// WinDivert's helper (packets handed to Windows) or <see cref="ComputeChecksums"/> (packets sent into a tunnel).
        /// </summary>
        /// <returns>The length of the whole packet.</returns>
        public static int WriteHeaders(Span<byte> packet, uint sourceAddress, ushort sourcePort, uint destinationAddress, ushort destinationPort, int payloadLength, ushort identification)
        {
            int totalLength = Headroom + payloadLength;

            if (payloadLength < 0 || totalLength > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(payloadLength));
            if (packet.Length < totalLength) throw new ArgumentException("The buffer is shorter than the packet.", nameof(packet));

            packet[0] = 0x45;                                                         // version 4, five 32-bit words of header
            packet[1] = 0;                                                            // no special treatment
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2), (ushort)totalLength);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(4), identification);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(6), 0x4000);           // do not fragment
            packet[8] = 64;                                                           // time to live
            packet[9] = ProtocolUdp;
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(10), 0);               // checksum, later
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(12), sourceAddress);
            BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(16), destinationAddress);

            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(20), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(22), destinationPort);
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(24), (ushort)(UdpHeaderLength + payloadLength));
            BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(26), 0);               // checksum, later

            return totalLength;
        }

        public static void SetSourceAddress(Span<byte> packet, uint address) => BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(12), address);

        public static void SetDestinationAddress(Span<byte> packet, uint address) => BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(16), address);

        /// <summary>
        /// Recomputes the IPv4 header checksum and the UDP checksum of a whole (unfragmented) packet, in place.
        /// Needed for anything that goes into a tunnel: there is no network card behind it to fill them in, and packets
        /// captured on their way out often carry placeholder checksums because the card was going to.
        /// </summary>
        public static bool ComputeChecksums(Span<byte> packet)
        {
            if (packet.Length < Headroom || (packet[0] >> 4) != 4) return false;

            int headerLength = (packet[0] & 0x0F) * 4;
            int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2));

            if (headerLength < IpHeaderLength || totalLength > packet.Length || totalLength < headerLength) return false;

            Span<byte> header = packet.Slice(0, headerLength);

            header[10] = 0; header[11] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(10), (ushort)~Fold(Sum(header, 0)));

            if (packet[9] != ProtocolUdp) return true;

            ushort fragment = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6));

            // The UDP checksum covers the whole datagram, which a single fragment does not have.
            if ((fragment & 0x3FFF) != 0) return true;

            Span<byte> udp = packet.Slice(headerLength, totalLength - headerLength);

            if (udp.Length < UdpHeaderLength) return false;

            udp[6] = 0; udp[7] = 0;

            // Pseudo-header: both addresses, the protocol and the UDP length.
            uint sum = Sum(packet.Slice(12, 8), 0);

            sum += ProtocolUdp;
            sum += (uint)udp.Length;
            sum = Sum(udp, sum);

            ushort checksum = (ushort)~Fold(sum);

            // Zero on the wire means "no checksum"; a computed zero is sent as all ones.
            if (checksum == 0) checksum = 0xFFFF;

            BinaryPrimitives.WriteUInt16BigEndian(udp.Slice(6), checksum);

            return true;
        }

        /// <summary>Adds the 16-bit big-endian words of <paramref name="data"/> to <paramref name="sum"/> (RFC 1071).</summary>
        private static uint Sum(ReadOnlySpan<byte> data, uint sum)
        {
            int i = 0;

            for (; i + 1 < data.Length; i += 2)
            {
                sum += (uint)((data[i] << 8) | data[i + 1]);

                // Fold early enough that a 64 KB packet cannot overflow the accumulator.
                if ((sum & 0x80000000) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            }

            if (i < data.Length) sum += (uint)(data[i] << 8);

            return sum;
        }

        private static ushort Fold(uint sum)
        {
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);

            return (ushort)sum;
        }

        public static uint ToUInt32(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

            Span<byte> bytes = stackalloc byte[4];

            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !address.TryWriteBytes(bytes, out _))
                throw new ArgumentException("An IPv4 address is required.", nameof(address));

            return BinaryPrimitives.ReadUInt32BigEndian(bytes);
        }

        public static IPAddress ToIPAddress(uint address)
        {
            Span<byte> bytes = stackalloc byte[4];

            BinaryPrimitives.WriteUInt32BigEndian(bytes, address);

            return new IPAddress(bytes);
        }

        public static string Format(uint address, ushort port) => $"{address >> 24}.{(address >> 16) & 0xFF}.{(address >> 8) & 0xFF}.{address & 0xFF}:{port}";
    }
}
