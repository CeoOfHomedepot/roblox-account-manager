# RAM.NetRouting: per-process routing of Roblox game traffic

Routes the gameplay traffic (UDP to ports 49152-65535) of chosen Roblox processes through a relay of their own, a
SOCKS5 proxy or a WireGuard tunnel, and leaves everything else on the machine untouched. TCP is never captured, so
asset downloads and API calls over 443 always take the normal route.

This is the engine only. It has no UI and the manager does not call it yet; see [What is not done](#what-is-not-done).

## Status

| Part | State |
| --- | --- |
| Router, forwarding loop, SOCKS5 backend, prober | Built and covered by over 100 automated tests that run the real code against a scripted driver, a real SOCKS5 proxy and a game server on loopback |
| WinDivert binding | Struct layout, filter strings and checksum helper verified against the real `WinDivert.dll`; opening a handle unelevated returns the expected "needs administrator" error |
| WireGuard backend | Compiled and tested by CI only (this needs Rust, see [Building](#building)) |
| **Capturing real traffic with the driver loaded** | **Not tested.** It needs an elevated process and loads a kernel driver, which was not done unattended. Try it with the [console tool](#trying-it) |

## How it works

The network layer, where packets can be captured and re-injected, does not know which process a packet belongs to.
The socket and flow layers know, and report it before the first packet of a socket reaches the network layer. So the
router opens three WinDivert handles:

```
SOCKET  (sniff)   bind / connect / close     ->  local UDP port 51234 belongs to PID 4120
FLOW    (sniff)   flow established / deleted ->  the same, confirmed per connection
NETWORK (divert)  outbound and !loopback and udp and udp.DstPort >= 49152 and udp.DstPort <= 65535
```

A captured packet is looked up by its local port (one array read) and then:

| The packet is from | What happens |
| --- | --- |
| a process with no route, or the router's own relay sockets | re-injected untouched |
| a routed process, route still being decided | held (up to 32 packets, a fraction of a second), then sent the way chosen |
| a routed process on the direct route | re-injected untouched |
| a routed process on a relay | handed to its backend; the original never leaves |
| an isolated process whose relay is down | dropped, never sent directly |
| a socket the driver has not reported yet, while any process is isolated | dropped for up to 250 ms (`OwnerGracePeriod`) waiting for the report, then treated as not routed |

Who owns a port is tracked per address family (`PortOwners`): IPv4 and IPv6 sockets may share a port number without
being related, so an IPv6 event never takes over an IPv4 port someone is known to hold. An IPv6 bind does claim a
free IPv4 port, because the socket may be dual-stack. Ownership is dropped when the driver reports the socket closed
or the process exits, so the next program to get that port number never inherits the previous one's route.

The hold in the last row exists because the socket events and the packets arrive on different handles, and a packet
can be read a moment before the event that explains it. Passing it straight away would let an isolated client's
first packet out directly. The client simply retransmits. A socket that is never reported (it was opened before the
router started and missed at start-up) passes after the grace period; if it then turns out to belong to a routed
process, that is logged as a warning and counted in `Statistics.LateOwner`.

Replies come back through the backend and are injected as inbound packets from the game server on the adapter the
client's packets were leaving through. Their IP and UDP checksums are recomputed with `WinDivertHelperCalcChecksums`
first: Windows validates them on injected packets and drops the packet silently if they are stale.

Nothing in the per-packet path allocates. Buffers are rented once per loop from a dedicated `ArrayPool`
(`PacketBufferPool`), relays rewrite headers in place instead of copying payloads, and state is created per socket
and per connection, never per packet. A test measures this (`Forwarding_a_packet_allocates_nothing...`).

### Backends

| Backend | How | Notes |
| --- | --- | --- |
| `DirectBackend` | Packets are handed back to Windows as they were | Also the "ISP" side of every probe |
| `Socks5Backend` | One UDP ASSOCIATE per client socket. The SOCKS header is written over the IP/UDP headers of the captured packet, so the payload is not copied | The proxy must support UDP; most HTTP-oriented ones do not, and the error says so |
| `WireGuardBackend` | BoringTun in user space (`native/ram-wgtun`). No adapter, no route, nothing system-wide: only packets the router feeds it use the tunnel | The source address is rewritten to the tunnel's inner address; replies are matched back by port |

One backend instance is one exit address. Give each account its own instance to keep their addresses apart.

### Choosing between ISP and relay

Unless isolation is forced, the first packet of every new connection triggers a probe of both routes: 5 packets
each, one at a time, measuring round-trip time, jitter and loss. The client's packets are held meanwhile.

A game server does not answer arbitrary packets, so there is nothing generic to "ping" it with. It does answer the
first packet of a connection attempt, so that is what the probe sends: a copy of the datagram the client itself just
tried to send, from separate ports. If neither route gets an answer the result is inconclusive and the relay the
user picked is used.

The rule (`RouteProber.Decide`): **stay on the ISP when it is no slower than the relay (within 2 ms) and loses no more
packets.** With a clean line that is exactly "lower latency and 0% loss". Otherwise use the relay. A relay that
cannot be reached or does not relay UDP means the ISP, with the reason attached to the decision. Results are cached
for 60 seconds per server and relay.

`ForceIpIsolation` skips all of this: always the relay, and if the relay is down the traffic is **blocked**, not
leaked. The router retries the relay every 2 seconds for as long as the client keeps sending. IPv6 game packets of an
isolated process are dropped so the client falls back to IPv4 (only IPv4 is relayed).

## Using it

```csharp
await using var router = new PidRouter();

router.Log += (level, message) => logger.Info(message);
router.FlowDecided += decision => logger.Info(decision.ToString());
router.Faulted += error => { /* routing stopped: all traffic is direct again, isolated clients included */ };

router.Start();   // throws RouterException: NotElevated, DriverBlocked, ...

var proxy = new Socks5Backend(Socks5Options.Parse("socks5://user:password@203.0.113.9:1080"));

router.Assign(robloxProcessId, new RoutePolicy(proxy) { ForceIpIsolation = true });
```

Assign a process before it joins a game. A connection that is already running is tied to the address it started
from and does not survive being moved. The route is removed when the process exits.

Every failure the library reports on purpose is a `RouterException` with a `RouterError` to branch on and a
message written for the user. The ones from opening the driver:

| `RouterError` | Meaning |
| --- | --- |
| `NotElevated` | The process is not running as administrator |
| `DriverFilesUnavailable` | The driver files could not be written or were removed (antivirus quarantine is the usual cause) |
| `DriverSignatureRejected`, `DriverBlocked` | Windows or security software refused the driver |
| `DriverVersionConflict` | Another program has a different WinDivert version loaded |
| `FilteringEngineDisabled` | The Base Filtering Engine service is off |

## Trying it

`ram-netroute` (the `RAM.NetRouting.Cli` project) drives the engine from a console:

```powershell
dotnet run --project RAM.NetRouting.Cli -c Release -- check
```

From an **elevated** console, with Roblox not yet in a game:

```powershell
dotnet run --project RAM.NetRouting.Cli -c Release -- route --process RobloxPlayerBeta --socks5 socks5://user:password@host:port --force
```

Then join a game. Each connection prints its decision; Ctrl+C stops and restores normal routing. Without `--force`
both routes are probed and the faster one is used. `--wireguard file.conf` uses a tunnel instead of a proxy.

## Building

`dotnet build` is enough. Two native pieces are embedded in the assembly:

* **WinDivert 2.2.2** comes from the `Native.WinDivert` NuGet package, pinned to that exact version. Its two files
  are byte-identical to the official release and their SHA-256 hashes are checked at build time and again before
  loading.
* **`native/ram-wgtun`** (Rust, around BoringTun 0.7.1) is built by `cargo` if it is installed. Without Rust the
  build succeeds with a warning and the WireGuard backend reports `WireGuardUnavailable`; direct and SOCKS5 routing
  are unaffected. CI always builds and tests it.

At run time the native files are written to `%ProgramData%\RAM.NetRouting\` when elevated. That folder is made
administrators-only on every start and each file is hash-checked and held open while it is loaded, because an
elevated process must not load a DLL that an unelevated one could have replaced.

## What is not done

* **The manager does not use this yet.** It runs unelevated, and Roblox must not be started elevated, so it needs a
  small elevated helper process that owns the router and takes "route PID x through y" requests, plus per-account
  proxy/tunnel settings in the UI.
* **A router fault is fail-open.** If the capture handle dies, WinDivert stops diverting and all traffic, isolated
  clients included, goes out directly. `Faulted` is raised so the caller can close those clients.
* **Start the router before the clients it should isolate.** Sockets that already exist are picked up from Windows'
  socket table once at start-up; anything missed there is only held back for the 250 ms grace period. While a
  process is isolated, every program's new game-port connections can lose their first packets for up to that long
  when the driver's report is late.
* **IPv6 is not relayed** (passed through, or dropped for isolated processes).
* **Fragmented datagrams are not relayed.** Roblox keeps its packets under the MTU, so this should not come up.
* **WireGuard adds 60 bytes per packet.** A client that sends full 1500-byte packets gets them fragmented on the way
  to the tunnel endpoint; no MTU signalling is done.
* **Whether Roblox servers answer the probe has not been observed.** If they do not, non-isolated processes always
  get "inconclusive" and use the relay. The decision event shows which it was.

## Licences of what is embedded

* WinDivert 2.2.2, (c) basil, LGPL-3.0-or-later or GPL-2.0: <https://github.com/basil00/WinDivert>
* BoringTun 0.7.1, (c) Cloudflare, BSD-3-Clause: <https://github.com/cloudflare/boringtun>
