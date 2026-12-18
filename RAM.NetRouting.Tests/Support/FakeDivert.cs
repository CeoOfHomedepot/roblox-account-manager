using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RAM.NetRouting.Divert;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Tests.Support
{
    /// <summary>A packet the router handed to the "driver": passed through, or injected for the client.</summary>
    internal sealed class SentPacket
    {
        public byte[] Data { get; }
        public WinDivertAddress Address { get; }

        public SentPacket(byte[] data, WinDivertAddress address)
        {
            Data = data;
            Address = address;
        }

        public UdpPacketInfo Info
        {
            get
            {
                if (!Ipv4Udp.TryParse(Data, out UdpPacketInfo info)) throw new InvalidOperationException("Not an IPv4 UDP packet.");

                return info;
            }
        }

        public byte[] Payload => Data.AsSpan(Info.PayloadOffset, Info.PayloadLength).ToArray();
    }

    /// <summary>
    /// Stands in for WinDivert. Tests feed it the packets and events the driver would deliver and look at what the
    /// router sends back. No driver, no elevation.
    /// </summary>
    internal sealed class FakeDivert : IDivertFactory
    {
        public FakeNetwork Network { get; } = new FakeNetwork();
        public FakeEvents SocketEvents { get; } = new FakeEvents();
        public FakeEvents FlowEvents { get; } = new FakeEvents();

        public string? NetworkFilter { get; private set; }

        /// <summary>Makes opening the network handle fail the way the real driver would.</summary>
        public RouterException? OpenFailure { get; set; }

        public IPacketDivert OpenNetwork(string filter)
        {
            NetworkFilter = filter;

            if (OpenFailure != null) throw OpenFailure;

            return Network;
        }

        public IEventDivert OpenSocket(string filter) => SocketEvents;

        public IEventDivert OpenFlow(string filter) => FlowEvents;
    }

    internal sealed class FakeNetwork : IPacketDivert
    {
        private readonly BlockingCollection<(byte[] Packet, WinDivertAddress Address)> _incoming = new BlockingCollection<(byte[], WinDivertAddress)>();
        private readonly ConcurrentQueue<SentPacket> _sent = new ConcurrentQueue<SentPacket>();
        private readonly SemaphoreSlim _sentSignal = new SemaphoreSlim(0);
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly ConcurrentQueue<DivertReceiveStatus> _failures = new ConcurrentQueue<DivertReceiveStatus>();
        private long _sendCount;

        /// <summary>Off for allocation measurements: recording a packet copies it, which would be counted.</summary>
        public bool RecordSends { get; set; } = true;

        public long SendCount => Interlocked.Read(ref _sendCount);

        public bool IsShutdown => _shutdown.IsCancellationRequested;

        public bool IsDisposed { get; private set; }

        /// <summary>Delivers a packet to the router's capture loop, as if the filter had matched it.</summary>
        public void Capture(byte[] packet, WinDivertAddress address) => _incoming.Add((packet, address));

        /// <summary>The next receive (or the next several) fails with <paramref name="status"/>.</summary>
        public void FailReceive(DivertReceiveStatus status, int times = 1)
        {
            for (int i = 0; i < times; i++) _failures.Enqueue(status);

            // Wake the loop if it is waiting for a packet.
            _incoming.Add((Array.Empty<byte>(), default));
        }

        public DivertReceiveStatus Receive(Span<byte> buffer, out int length, out WinDivertAddress address, out int nativeError)
        {
            length = 0;
            address = default;
            nativeError = 0;

            while (true)
            {
                if (_failures.TryDequeue(out DivertReceiveStatus failure))
                {
                    nativeError = 1234;

                    return failure;
                }

                (byte[] Packet, WinDivertAddress Address) item;

                try { item = _incoming.Take(_shutdown.Token); }
                catch (OperationCanceledException) { return DivertReceiveStatus.Closed; }
                catch (InvalidOperationException) { return DivertReceiveStatus.Closed; }

                if (item.Packet.Length == 0) continue; // only a wake-up

                item.Packet.CopyTo(buffer);

                length = item.Packet.Length;
                address = item.Address;

                return DivertReceiveStatus.Ok;
            }
        }

        public bool Send(ReadOnlySpan<byte> packet, in WinDivertAddress address, out int nativeError)
        {
            nativeError = 0;

            Interlocked.Increment(ref _sendCount);

            if (RecordSends)
            {
                _sent.Enqueue(new SentPacket(packet.ToArray(), address));
                _sentSignal.Release();
            }

            return true;
        }

        public void CalcChecksums(Span<byte> packet, ref WinDivertAddress address)
        {
            Ipv4Udp.ComputeChecksums(packet);

            address.IPChecksum = true;
            address.UDPChecksum = true;
        }

        public async Task<SentPacket> NextSentAsync(int timeoutMs = 5000)
        {
            return await TryNextSentAsync(timeoutMs).ConfigureAwait(false)
                ?? throw new TimeoutException($"The router sent nothing within {timeoutMs} ms.");
        }

        public async Task<SentPacket?> TryNextSentAsync(int timeoutMs)
        {
            if (!await _sentSignal.WaitAsync(timeoutMs).ConfigureAwait(false)) return null;

            _sent.TryDequeue(out SentPacket? packet);

            return packet;
        }

        public List<SentPacket> DrainSent()
        {
            List<SentPacket> all = new List<SentPacket>();

            while (_sentSignal.Wait(0) && _sent.TryDequeue(out SentPacket? packet)) all.Add(packet);

            return all;
        }

        public void Shutdown() => _shutdown.Cancel();

        public void Dispose() => IsDisposed = true;
    }

    internal sealed class FakeEvents : IEventDivert
    {
        private readonly BlockingCollection<WinDivertAddress> _events = new BlockingCollection<WinDivertAddress>();
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private long _delivered;

        public long Delivered => Interlocked.Read(ref _delivered);

        public void Raise(WinDivertAddress address) => _events.Add(address);

        public DivertReceiveStatus Receive(out WinDivertAddress address, out int nativeError)
        {
            nativeError = 0;

            try
            {
                address = _events.Take(_shutdown.Token);

                Interlocked.Increment(ref _delivered);

                return DivertReceiveStatus.Ok;
            }
            catch (OperationCanceledException) { address = default; return DivertReceiveStatus.Closed; }
            catch (InvalidOperationException) { address = default; return DivertReceiveStatus.Closed; }
        }

        public void Shutdown() => _shutdown.Cancel();

        public void Dispose() { }
    }

    /// <summary>Builders for the packets and events a test feeds the router.</summary>
    internal static class Wire
    {
        public const uint ClientAddress = 0xC0A80132;   // 192.168.1.50, the "network card" of the simulated client
        public const uint Loopback = 0x7F000001;
        public const uint InterfaceIndex = 7;

        public static byte[] Udp(uint source, ushort sourcePort, uint destination, ushort destinationPort, ReadOnlySpan<byte> payload)
        {
            byte[] packet = new byte[Ipv4Udp.Headroom + payload.Length];

            payload.CopyTo(packet.AsSpan(Ipv4Udp.Headroom));

            Ipv4Udp.WriteHeaders(packet, source, sourcePort, destination, destinationPort, payload.Length, 1);
            Ipv4Udp.ComputeChecksums(packet);

            return packet;
        }

        /// <summary>A minimal IPv6 UDP packet; only the version, next header and source port matter to the router.</summary>
        public static byte[] UdpV6(ushort sourcePort, ushort destinationPort)
        {
            byte[] packet = new byte[48 + 4];

            packet[0] = 0x60;
            packet[5] = 12;     // payload length
            packet[6] = 17;     // next header: UDP
            packet[7] = 64;
            packet[40] = (byte)(sourcePort >> 8); packet[41] = (byte)sourcePort;
            packet[42] = (byte)(destinationPort >> 8); packet[43] = (byte)destinationPort;
            packet[45] = 12;

            return packet;
        }

        /// <summary>An IPv6 UDP packet with extension headers before the UDP header: hop-by-hop options and a fragment header.</summary>
        public static byte[] UdpV6WithExtensions(ushort sourcePort, ushort destinationPort, ushort fragmentOffset = 0)
        {
            byte[] packet = new byte[40 + 8 + 8 + 8 + 4];

            packet[0] = 0x60;
            packet[5] = (byte)(packet.Length - 40);
            packet[6] = 0;      // next header: hop-by-hop options
            packet[7] = 64;
            packet[40] = 44;    // then a fragment header
            packet[41] = 0;     // 8 bytes long
            packet[48] = 17;    // then UDP
            packet[50] = (byte)(fragmentOffset >> 5); packet[51] = (byte)(fragmentOffset << 3);
            packet[56] = (byte)(sourcePort >> 8); packet[57] = (byte)sourcePort;
            packet[58] = (byte)(destinationPort >> 8); packet[59] = (byte)destinationPort;
            packet[61] = 12;

            return packet;
        }

        public static WinDivertAddress Outbound(bool ipv6 = false)
        {
            WinDivertAddress address = default;

            address.Layer = WinDivertLayer.Network;
            address.Event = WinDivertEvent.NetworkPacket;
            address.Outbound = true;
            address.IPv6 = ipv6;
            address.IfIdx = InterfaceIndex;
            address.SubIfIdx = 0;

            return address;
        }

        public static WinDivertAddress SocketEvent(WinDivertEvent kind, uint processId, ushort localPort, ulong endpointId = 1, uint remote = 0, ushort remotePort = 0, bool ipv6 = false)
        {
            WinDivertAddress address = default;

            address.Layer = kind == WinDivertEvent.FlowEstablished || kind == WinDivertEvent.FlowDeleted ? WinDivertLayer.Flow : WinDivertLayer.Socket;
            address.Event = kind;
            address.Outbound = true;
            address.IPv6 = ipv6;
            address.EndpointId = endpointId;
            address.ProcessId = processId;
            address.LocalPort = localPort;
            address.RemotePort = remotePort;
            address.Protocol = 17;
            address.SetLocalIPv4(0);
            address.SetRemoteIPv4(remote);

            return address;
        }

        /// <summary>Waits until <paramref name="condition"/> holds; fails the test if it does not in time.</summary>
        public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;

            while (!condition())
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException($"Timed out waiting for: {what}");

                await Task.Delay(5).ConfigureAwait(false);
            }
        }
    }
}
