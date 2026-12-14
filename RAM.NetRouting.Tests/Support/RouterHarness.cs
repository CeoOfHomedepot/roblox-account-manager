using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using RAM.NetRouting.Backends;
using RAM.NetRouting.Interop;
using RAM.NetRouting.Probing;
using RAM.NetRouting.Routing;
using Xunit;

// Several tests compare latencies measured on loopback; running them side by side would make those comparisons noisy.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace RAM.NetRouting.Tests.Support
{
    internal static class TestSetup
    {
        /// <summary>The native files go to a scratch folder, not to the per-user folder the app itself would use.</summary>
        [ModuleInitializer]
        internal static void Initialise()
        {
            NativeAssets.DirectoryOverride = Path.Combine(Path.GetTempPath(), "RAM.NetRouting.Tests", "native");
        }
    }

    /// <summary>
    /// A running router on the fake driver, with one simulated client: this test process stands in for Roblox (the
    /// router needs a process ID that exists), and its packets are built by hand and fed in as "captured".
    /// </summary>
    internal sealed class RouterHarness : IAsyncDisposable
    {
        public FakeDivert Divert { get; } = new FakeDivert();
        public PidRouter Router { get; }
        public ConcurrentQueue<FlowDecision> Decisions { get; } = new ConcurrentQueue<FlowDecision>();
        public ConcurrentQueue<string> Logs { get; } = new ConcurrentQueue<string>();
        public ConcurrentQueue<RouterException> Faults { get; } = new ConcurrentQueue<RouterException>();

        public uint ProcessId { get; } = (uint)Environment.ProcessId;

        /// <summary>The simulated client's local UDP port.</summary>
        public ushort ClientPort { get; }

        public static RouterOptions FastOptions => new RouterOptions
        {
            // The game servers of these tests are on loopback, not in Roblox's networks.
            Destinations = AddressRanges.Any,
            SeedExistingSockets = false,
            OwnerLookupTimeout = TimeSpan.FromMilliseconds(2),
            RelayRetryInterval = TimeSpan.FromMilliseconds(100),
            Probe = new ProbeOptions { ProbeTimeout = TimeSpan.FromMilliseconds(200), ProbeInterval = TimeSpan.FromMilliseconds(1), SetupTimeout = TimeSpan.FromSeconds(2) },
        };

        public RouterHarness(RouterOptions? options = null, bool start = true)
        {
            Router = new PidRouter(options ?? FastOptions, Divert);
            Router.FlowDecided += Decisions.Enqueue;
            Router.Log += (level, message) => Logs.Enqueue($"{level}: {message}");
            Router.Faulted += Faults.Enqueue;

            ClientPort = FreeClientPort();

            if (start) Router.Start();
        }

        private static ushort FreeClientPort()
        {
            while (true)
            {
                ushort port = (ushort)Random.Shared.Next(50000, 60000);

                if (!OwnSockets.Contains(port)) return port;
            }
        }

        /// <summary>The driver reports that the client opened its socket. Applied at once, as if the report had already been read.</summary>
        public void Bind(ushort? port = null, uint? processId = null, ulong endpointId = 1, bool ipv6 = false) =>
            Router.HandleEvent(Wire.SocketEvent(WinDivertEvent.SocketBind, processId ?? ProcessId, port ?? ClientPort, endpointId, ipv6: ipv6));

        public void Close(ushort? port = null, ulong endpointId = 1, uint? processId = null, bool ipv6 = false) =>
            Router.HandleEvent(Wire.SocketEvent(WinDivertEvent.SocketClose, processId ?? ProcessId, port ?? ClientPort, endpointId, ipv6: ipv6));

        /// <summary>The client sends <paramref name="text"/> to a server on loopback (or <paramref name="destination"/>).</summary>
        public void Send(ushort serverPort, string text, uint destination = Wire.Loopback, ushort? fromPort = null) =>
            Divert.Network.Capture(Wire.Udp(Wire.ClientAddress, fromPort ?? ClientPort, destination, serverPort, Encoding.ASCII.GetBytes(text)), Wire.Outbound());

        public async Task<FlowDecision> NextDecisionAsync(int timeoutMs = 8000)
        {
            FlowDecision? decision = null;

            await Wire.UntilAsync(() => Decisions.TryDequeue(out decision), "a route decision", timeoutMs).ConfigureAwait(false);

            return decision!;
        }

        public bool Logged(string fragment) => Logs.Any(line => line.Contains(fragment, StringComparison.OrdinalIgnoreCase));

        public static string Text(SentPacket packet) => Encoding.ASCII.GetString(packet.Payload);

        public ValueTask DisposeAsync() => Router.DisposeAsync();
    }
}
