using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;
using RAM.NetRouting.Routing;
using RAM.NetRouting.Tests.Support;
using Xunit;

namespace RAM.NetRouting.Tests
{
    public class PacketTests
    {
        [Fact]
        public void A_written_packet_reads_back_with_the_same_fields()
        {
            byte[] payload = { 1, 2, 3, 4, 5 };
            byte[] packet = Wire.Udp(0x0A000001, 51000, 0x08080808, 53124, payload);

            Assert.True(Ipv4Udp.TryParse(packet, out UdpPacketInfo info));
            Assert.Equal(0x0A000001u, info.SourceAddress);
            Assert.Equal(0x08080808u, info.DestinationAddress);
            Assert.Equal(51000, info.SourcePort);
            Assert.Equal(53124, info.DestinationPort);
            Assert.Equal(28, info.PayloadOffset);
            Assert.Equal(5, info.PayloadLength);
            Assert.Equal(33, info.TotalLength);
            Assert.False(info.IsFragment);
            Assert.Equal(payload, packet.AsSpan(info.PayloadOffset, info.PayloadLength).ToArray());

            PidRouterTests.AssertChecksumsValid(packet);
        }

        [Fact]
        public void The_ip_header_length_is_honoured_and_trailing_bytes_are_ignored()
        {
            // 24-byte IP header (one option word) and 6 bytes of padding after the datagram, as a capture can have.
            byte[] packet = new byte[24 + 8 + 3 + 6];

            packet[0] = 0x46;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 24 + 8 + 3);
            packet[9] = 17;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), 50001);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26), 50002);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(28), 8 + 3);

            Assert.True(Ipv4Udp.TryParse(packet, out UdpPacketInfo info));
            Assert.Equal(50001, info.SourcePort);
            Assert.Equal(32, info.PayloadOffset);
            Assert.Equal(3, info.PayloadLength);
            Assert.Equal(35, info.TotalLength);
        }

        [Fact]
        public void Things_that_are_not_a_readable_udp_packet_are_rejected()
        {
            byte[] good = Wire.Udp(1, 2, 3, 4, new byte[10]);

            byte[] tcp = (byte[])good.Clone(); tcp[9] = 6;
            byte[] ipv6 = (byte[])good.Clone(); ipv6[0] = 0x60;
            byte[] lying = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(lying.AsSpan(2), 500);     // claims more than there is
            byte[] udpLying = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(udpLying.AsSpan(24), 400);
            byte[] laterFragment = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(laterFragment.AsSpan(6), 185);

            Assert.False(Ipv4Udp.TryParse(tcp, out _));
            Assert.False(Ipv4Udp.TryParse(ipv6, out _));
            Assert.False(Ipv4Udp.TryParse(lying, out _));
            Assert.False(Ipv4Udp.TryParse(udpLying, out _));
            Assert.False(Ipv4Udp.TryParse(laterFragment, out _));
            Assert.False(Ipv4Udp.TryParse(good.AsSpan(0, 20), out _));
            Assert.False(Ipv4Udp.TryParse(ReadOnlySpan<byte>.Empty, out _));
        }

        [Fact]
        public void The_first_piece_of_a_fragmented_datagram_is_recognised_as_such()
        {
            byte[] packet = Wire.Udp(1, 50000, 3, 50001, new byte[100]);

            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), 0x2000);    // more fragments follow
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), 3000);     // the UDP length of the whole datagram

            Assert.True(Ipv4Udp.TryParse(packet, out UdpPacketInfo info));
            Assert.True(info.IsFragment);
            Assert.Equal(50000, info.SourcePort);
            Assert.Equal(100, info.PayloadLength);
        }

        [Fact]
        public void The_source_port_of_an_ipv6_udp_packet_can_be_read()
        {
            Assert.True(Ipv4Udp.TryGetIpv6UdpSourcePort(Wire.UdpV6(51234, 50000), out ushort port));
            Assert.Equal(51234, port);

            Assert.False(Ipv4Udp.TryGetIpv6UdpSourcePort(Wire.Udp(1, 2, 3, 4, new byte[30]), out _));
        }

        [Fact]
        public void The_source_port_is_found_behind_ipv6_extension_headers_but_not_in_a_later_fragment()
        {
            Assert.True(Ipv4Udp.TryGetIpv6UdpSourcePort(Wire.UdpV6WithExtensions(51234, 50000), out ushort port));
            Assert.Equal(51234, port);

            Assert.False(Ipv4Udp.TryGetIpv6UdpSourcePort(Wire.UdpV6WithExtensions(51234, 50000, fragmentOffset: 100), out _));
        }

        [Fact]
        public void Addresses_convert_to_and_from_their_numeric_form()
        {
            Assert.Equal(0xC0A80132u, Ipv4Udp.ToUInt32(System.Net.IPAddress.Parse("192.168.1.50")));
            Assert.Equal("192.168.1.50", Ipv4Udp.ToIPAddress(0xC0A80132).ToString());
            Assert.Equal("192.168.1.50:51000", Ipv4Udp.Format(0xC0A80132, 51000));
            Assert.Throws<ArgumentException>(() => Ipv4Udp.ToUInt32(System.Net.IPAddress.IPv6Loopback));
        }
    }

    /// <summary>
    /// The parts of the WinDivert binding that can be checked without the driver: the layout of its address
    /// structure, its helper functions, and the files this build carries.
    /// </summary>
    public class WinDivertInteropTests
    {
        [Fact]
        public void The_address_structure_matches_the_c_header_byte_for_byte()
        {
            Assert.Equal(80, Unsafe.SizeOf<WinDivertAddress>());

            // Laid out by hand from windivert.h: Timestamp, then Layer:8 Event:8 and the flag bits, then the union.
            byte[] raw = new byte[80];

            BinaryPrimitives.WriteInt64LittleEndian(raw, 0x1122334455667788);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8), 3u | (4u << 8) | (1u << 17) | (1u << 20) | (1u << 23)); // SOCKET, CONNECT, outbound, IPv6, UDP checksum
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(16), 0xAAAABBBBCCCCDDDD);   // EndpointId
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(24), 0x1111222233334444);   // ParentEndpointId
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(32), 4242);                 // ProcessId
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(36), 0x01020304);           // LocalAddr[0]
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(40), 0x0000FFFF);           // LocalAddr[1]: IPv4-mapped
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(52), 0x05060708);           // RemoteAddr[0]
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(56), 0x0000FFFF);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(68), 51000);                // LocalPort
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(70), 53124);                // RemotePort
            raw[72] = 17;                                                                   // Protocol

            WinDivertAddress address = MemoryMarshal.Read<WinDivertAddress>(raw);

            Assert.Equal(0x1122334455667788, address.Timestamp);
            Assert.Equal(WinDivertLayer.Socket, address.Layer);
            Assert.Equal(WinDivertEvent.SocketConnect, address.Event);
            Assert.True(address.Outbound && address.IPv6 && address.UDPChecksum);
            Assert.False(address.Sniffed || address.Loopback || address.Impostor || address.IPChecksum || address.TCPChecksum);
            Assert.Equal(0xAAAABBBBCCCCDDDD, address.EndpointId);
            Assert.Equal(0x1111222233334444u, address.ParentEndpointId);
            Assert.Equal(4242u, address.ProcessId);
            Assert.True(address.TryGetLocalIPv4(out uint local));
            Assert.Equal(0x01020304u, local);
            Assert.True(address.TryGetRemoteIPv4(out uint remote));
            Assert.Equal(0x05060708u, remote);
            Assert.Equal(51000, address.LocalPort);
            Assert.Equal(53124, address.RemotePort);
            Assert.Equal(17, address.Protocol);

            // The network-layer view of the same union.
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16), 12);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(20), 34);

            address = MemoryMarshal.Read<WinDivertAddress>(raw);

            Assert.Equal(12u, address.IfIdx);
            Assert.Equal(34u, address.SubIfIdx);
        }

        [Fact]
        public void Flags_set_through_the_properties_land_on_the_right_bits()
        {
            WinDivertAddress address = default;

            address.Layer = WinDivertLayer.Network;
            address.Outbound = true;
            address.IPChecksum = true;
            address.UDPChecksum = true;
            address.Impostor = true;
            address.Impostor = false;

            byte[] raw = new byte[80];

            MemoryMarshal.Write(raw, in address);

            Assert.Equal((1u << 17) | (1u << 21) | (1u << 23), BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8)));
        }

        [Fact]
        public void An_ipv6_address_is_not_mistaken_for_ipv4()
        {
            byte[] raw = new byte[80];

            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(36), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(48), 0x20010DB8);

            Assert.False(MemoryMarshal.Read<WinDivertAddress>(raw).TryGetLocalIPv4(out _));
        }

        [Fact]
        public void The_embedded_windivert_files_are_the_official_2_2_2_build()
        {
            NativeAssets.EnsureWinDivert();

            string directory = NativeAssets.DirectoryOverride!;

            Assert.Equal(NativeAssets.WinDivertDllSha256, Hash(Path.Combine(directory, "WinDivert.dll")));
            Assert.Equal(NativeAssets.WinDivertSysSha256, Hash(Path.Combine(directory, "WinDivert64.sys")));

            static string Hash(string path)
            {
                using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                return Convert.ToHexString(SHA256.HashData(stream));
            }
        }

        [Fact]
        public void The_folder_for_native_files_is_locked_to_its_owner_whether_new_or_taken_over()
        {
            // The router does this as an administrator, for the Administrators group. Unelevated, the same code is
            // run with the current user as the owner, which exercises everything but the group itself.
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();

            SecurityIdentifier me = identity.User!;
            SecurityIdentifier users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            string path = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "lockdown-" + Guid.NewGuid().ToString("N"));

            try
            {
                NativeAssets.LockDown(path, me);    // creates it
                Check();

                // Someone else "prepared" the folder with rules of their own: everyone may write.
                DirectoryInfo info = new DirectoryInfo(path);
                DirectorySecurity loose = info.GetAccessControl();

                loose.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(loose);

                NativeAssets.LockDown(path, me);    // takes it over
                Check();

                // The owner can still put files there.
                File.WriteAllText(Path.Combine(path, "probe.txt"), "x");
            }
            finally
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }

            void Check()
            {
                DirectorySecurity security = new DirectoryInfo(path).GetAccessControl();

                Assert.True(security.AreAccessRulesProtected, "rules inherited from the parent folder would let others in");
                Assert.Equal(me, security.GetOwner(typeof(SecurityIdentifier)));

                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (rule.IdentityReference.Equals(users))
                        Assert.Equal(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, rule.FileSystemRights | FileSystemRights.Synchronize);
                    else
                        Assert.Contains(rule.IdentityReference, new IdentityReference[] { me, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) });
                }
            }
        }

        [Fact]
        public void WinDivert_accepts_the_filters_the_router_opens_its_handles_with()
        {
            RouterOptions options = new RouterOptions();

            Assert.Null(WinDivertFactory.ValidateFilter(options.NetworkFilter, WinDivertLayer.Network));
            Assert.Null(WinDivertFactory.ValidateFilter(options.EventFilter, WinDivertLayer.Socket));
            Assert.Null(WinDivertFactory.ValidateFilter(options.EventFilter, WinDivertLayer.Flow));

            Assert.NotNull(WinDivertFactory.ValidateFilter("outbound and udp.DstPort >=", WinDivertLayer.Network));

            // A network-layer filter is not valid at the socket layer: this is why the router uses three handles.
            Assert.NotNull(WinDivertFactory.ValidateFilter(options.NetworkFilter, WinDivertLayer.Socket));
        }

        [Fact]
        public void WinDiverts_checksum_helper_and_the_managed_one_agree_on_every_packet_size()
        {
            using WinDivertPacketDivert divert = new WinDivertPacketDivert(0); // no handle: the helper does not need one

            Random random = new Random(20261214);

            for (int length = 0; length <= 1472; length += length < 64 ? 1 : 37)
            {
                byte[] payload = new byte[length];

                random.NextBytes(payload);

                byte[] viaWinDivert = new byte[Ipv4Udp.Headroom + length];

                payload.CopyTo(viaWinDivert, Ipv4Udp.Headroom);
                Ipv4Udp.WriteHeaders(viaWinDivert, (uint)random.Next(), 50000, (uint)random.Next(), 50001, length, (ushort)length);

                byte[] managed = (byte[])viaWinDivert.Clone();
                WinDivertAddress address = default;

                divert.CalcChecksums(viaWinDivert, ref address);

                Assert.True(Ipv4Udp.ComputeChecksums(managed));
                Assert.Equal(viaWinDivert, managed);
                Assert.True(address.IPChecksum && address.UDPChecksum, "WinDivert must mark the checksums it computed as valid");

                PidRouterTests.AssertChecksumsValid(viaWinDivert);
            }
        }

        [Theory]
        [InlineData(5, RouterError.NotElevated)]
        [InlineData(2, RouterError.DriverFilesUnavailable)]
        [InlineData(577, RouterError.DriverSignatureRejected)]
        [InlineData(654, RouterError.DriverVersionConflict)]
        [InlineData(1275, RouterError.DriverBlocked)]
        [InlineData(1753, RouterError.FilteringEngineDisabled)]
        [InlineData(87, RouterError.InvalidFilter)]
        [InlineData(31, RouterError.DriverFailure)]
        public void Each_documented_open_error_gets_its_own_explanation(int win32, RouterError expected)
        {
            RouterException error = WinDivertFactory.DescribeOpenFailure(win32, WinDivertLayer.Network, "udp");

            Assert.Equal(expected, error.Error);
            Assert.Equal(win32, error.NativeError);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
        }
    }
}
