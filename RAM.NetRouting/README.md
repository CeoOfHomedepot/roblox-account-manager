# RAM.NetRouting: per-process routing of Roblox game traffic

Routes the gameplay traffic (UDP to ports 49152-65535) of chosen Roblox processes through a relay of their own, a
SOCKS5 proxy, a WireGuard tunnel, or over two routes at once to a relay that drops the duplicates
([Multipath](#multipath)), and leaves everything else on the machine untouched. TCP is never captured, so
asset downloads and API calls over 443 always take the normal route.

The manager uses it from its **Network** page; see [In the manager](#in-the-manager).

The relays themselves are [relay-server](../relay-server/README.md) (`ram-relayd`, Rust): entry and exit roles,
per-user tokens, a Roblox-only allowlist. This engine reaches them with `RelayBackend`; see
[Your own relays](#your-own-relays). The [Multipath](#multipath) section further down describes the earlier
single-hop relay (`ram-relay`, C#), which is still here until it is removed.

## Status

| Part | State |
| --- | --- |
| Router, forwarding loop, SOCKS5 backend, prober | Built and covered by over 100 automated tests that run the real code against a scripted driver, a real SOCKS5 proxy and a game server on loopback |
| WinDivert binding | Struct layout, filter strings and checksum helper verified against the real `WinDivert.dll`; opening a handle unelevated returns the expected "needs administrator" error |
| WireGuard backend | Compiled and tested where Rust is installed, and always by CI (see [Building](#building)) |
| Relay backend (`RelayBackend`) for `ram-relayd` | Tested against the real relay program on loopback: two hops, two entries at once, lossy and failing paths, a restarting exit, wrong and withdrawn tokens. Its frames are checked byte for byte against vectors computed independently of both programs. **Not run against a relay on another machine** |
| Choosing among relays (`RelayNetworkBackend`) | Tested with two exits and two entries (real relay programs) whose roads from the client are made longer, lossy or dead: the nearest are chosen, a dead relay is not, a running connection keeps its roads while the next gets the new best. **Only on loopback** |
| Capture scope: Roblox's addresses and processes only | The filter is evaluated by WinDivert's own code in the tests (what it would and would not capture). Routing by process name is tested with a real second process |
| Multipath: client, wire format, exit relay (`ram-relay`) | Built and tested on loopback: routes that lose packets, die, break and come back, a relay that restarts, wrong keys, replayed traffic. The relay's self-test also runs on Linux in CI. **Not run across a real network**, and the second-adapter route has only been exercised on the loopback adapter |
| **Capturing real traffic with the driver loaded** | **Run once**, on 2026-12-14: one real Roblox session through an exit relay on the same PC (`relay-server/tools/local-test.ps1`). In about 100 seconds 10,787 packets went out through the relay and 15,950 came back and were injected; none was dropped or blocked, and every connection's first packet was already attributed to the Roblox process. Not yet tried: a relay on another machine, several clients at once, a long session |

## How it works

The network layer, where packets can be captured and re-injected, does not know which process a packet belongs to.
The socket and flow layers know, and report it before the first packet of a socket reaches the network layer. So the
router opens three WinDivert handles:

```
SOCKET  (sniff)   bind / connect / close     ->  local UDP port 51234 belongs to PID 4120
FLOW    (sniff)   flow established / deleted ->  the same, confirmed per connection
NETWORK (divert)  outbound and !loopback and udp and udp.DstPort >= 49152 and udp.DstPort <= 65535
                  and (ipv6 or (ip.DstAddr >= 128.116.0.0 and ip.DstAddr <= 128.116.127.255) or ...)
```

The address part is Roblox's announced networks (`AddressRanges.Roblox`, the same list an exit relay is allowed to
send to). A packet to anywhere else never reaches the router, whichever program sends it: the driver does not hand
it over. `RouterOptions.Destinations` changes the list.

Which processes are routed is set per process ID (`Assign`) or by name (`AssignByName("RobloxPlayerBeta", policy)`).
By name, a process that starts later is picked up when the driver reports its first socket, which is before it can
have sent anything.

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

| `MultipathBackend` | Every packet is sent once per route to an exit relay of your own, which forwards the first copy and drops the rest | Needs a server to run the relay on; see [Multipath](#multipath) |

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

## Your own relays

`RelayBackend` sends a process's game traffic through relays you run yourself (`ram-relayd`, see
[relay-server](../relay-server/README.md) for the servers, the security model and how to deploy them).

```
                    path 1
 Roblox client  ->  entry relay A  -+
   (this engine)                    +->  exit relay  ->  Roblox game server
                    entry relay B  -+
                    path 2
```

Every packet is sent once on each path. A path is a relay to send through: an entry, which passes it on, or the
exit itself. The exit forwards the first copy and drops the rest; answers come back over every path and the
duplicates are dropped here. A session keeps the exit it started with for as long as it lives, because the game
server knows the client by the exit's address.

The configuration is a small JSON file. It holds your token, which is a password, so it belongs in
`relay-secrets/` (ignored by git) and never in source:

```json
{
  "token": "the output of: ram-relayd token --key-file master.key --user 1",
  "exit": 1,
  "paths": [
    "198.51.100.4:41820",
    { "relay": "203.0.113.9:41820", "via": "adapter:192.168.43.12" }
  ]
}
```

`"exit"` is the exit relay's number. A path may say how to reach its relay with `"via"`: `direct` (the default),
`adapter:<IPv4>`, `socks5://...` or `wireguard:<file>`. `"token_file"` may name a file holding the token instead.

```csharp
var relays = new RelayBackend(RelayOptions.Load(@"relay-secrets\client.json"));

relays.Log += message => logger.Info(message);

foreach (RelayPathMeasurement path in await relays.MeasurePathsAsync())   // round trip, jitter, loss per path
    logger.Info(path.ToString());

router.AssignByName("RobloxPlayerBeta", new RoutePolicy(relays) { ForceIpIsolation = true });
```

What happens when things go wrong:

* **A path stops answering**: it is reported, traffic continues on the others, and packets are still sent on it so
  it is back the moment it works.
* **Every path is silent for 10 seconds**: the relay counts as lost. With `ForceIpIsolation` the process's game
  traffic is blocked until a relay answers again; without it, new connections go out the normal way. A game that
  was running through the relay ends either way, because the game server only knows it by the exit's address.
* **The relays cannot be reached when a connection starts**: without `ForceIpIsolation` it simply uses the normal
  route.

**No waiting at the start of a connection.** Once the exit has answered (a measurement counts), new connections
send their first packet at once instead of waiting for the exit to answer first (`RelayOptions.TrustFor`, 30
seconds). If the exit turns out to be gone, that connection is declared lost about two seconds later.

### Letting the measurements choose

Instead of naming the paths, list every relay you have and let `RelayNetworkBackend` choose:

```json
{
  "token_file": "user1.token",
  "exits":   [ { "id": 1, "address": "203.0.113.9:41820" }, { "id": 2, "address": "198.51.100.7:41820" } ],
  "entries": [ "198.51.100.4:41820", "192.0.2.33:41820" ]
}
```

* Every relay is probed once a second from this PC, and every entry is asked what it measures towards each exit
  (entries probe their exits themselves). Each hop keeps its last 32 results: round trip, jitter, loss.
* A way to an exit is either straight to it, or through an entry: this PC to the entry plus the entry to the exit.
  Its cost is the round trip, plus twice the jitter, plus 10 for every percent lost, added up over its hops. A
  hop that loses half of what it is sent, or has not answered, is not used at all.
* **When a connection starts** it gets the exit with the cheapest way to it and the two cheapest ways to that exit
  (`"paths"` changes how many; `"exit"` pins one exit).
* **A connection keeps its exit and paths until it ends.** The game server knows the client by the exit, so a
  running game is never moved; the next connection chooses afresh.
* Because the relays have just answered probes, a connection sends its first packet at once.

`ram-netroute paths --relay <file>` prints all of it without administrator rights: every hop, every way to every
exit with its cost, and what a connection started now would get. `GetMeasurements()`, `GetRoutes()` and `Choose()`
give the same to a program.

The last leg, from an exit to the game server, is measured by the exit itself: asked by a client, an exit pings
that server once a second (only servers on its allowlist, and only while someone keeps asking). `GetServerLeg`
gives the result, and the manager adds it to the round trip to the exit to show the whole relayed ping beside the
direct one. Exits are still *chosen* by how well they can be reached, not by how near they are to the server a
game ends up on: the server is not known until the game has started, and by then the exit is fixed.

## Multipath

This section describes the earlier relay: `MultipathBackend` and the C# `ram-relay`, one hop, one shared key.
[Your own relays](#your-own-relays) above replaces it.

A game packet that is lost has to be noticed and sent again, and that is what shows up as lag. Multipath sends
every packet twice instead, over two different routes, so that one route losing it does not matter:

```
                     route 1 (e.g. the cable connection)
Roblox client  ->  [ copy ] ----------------------------->
   (router)        [ copy ] ----------------------------->   ram-relay   ->  game server
                     route 2 (e.g. a phone, or a proxy)      first copy on, rest dropped
```

The relay does the same on the way back: each packet from the game server is sent to the client over both routes
and the router hands the first copy to Roblox. A packet is lost only when both routes lose it. Roblox sends little
(roughly 50 to 300 kbit/s), so the doubled traffic costs next to nothing.

It needs two things the other backends do not:

* **A relay of your own**: any small server with a public IPv4 address, running `ram-relay`
  (`RAM.NetRouting.Relay`). Both copies have to meet somewhere before the game server, or it would see two clients.
  The game server sees the relay's address, so the relay is also the exit, like a proxy.
* **Two routes that are actually different.** Two routes that leave the house over the same cable share that
  cable's losses. A second connection (`adapter:`, e.g. a tethered phone next to the cable) covers everything; a
  proxy or tunnel as the second route (`socks5://`, `wireguard:`) covers what lies beyond the provider.

| Route | Written as | What it is |
| --- | --- | --- |
| Direct | `direct` | Straight to the relay, the way Windows routes it |
| Second adapter | `adapter:192.168.43.12` | Straight to the relay from the adapter that has this IPv4 address |
| SOCKS5 proxy | `socks5://user:password@host:port` | To the relay through the proxy's UDP relay |
| WireGuard | `wireguard:C:\path\tunnel.conf` | To the relay through the tunnel |

Up to four routes can be given. One works too, as a plain relay with no redundancy.

### Setting it up

On the server (Linux or Windows; CI keeps a Linux build as the `ram-relay-linux-x64` artifact):

```bash
./ram-relay genkey --out relay.key
./ram-relay run --key-file relay.key
```

Open UDP port 41820 in the server's firewall (`--listen` changes it). Copy `relay.key` to the PC; it is the
password to the relay, so treat it as one.

On the PC, from an elevated console:

```powershell
dotnet run --project RAM.NetRouting.Cli -c Release -- route --process RobloxPlayerBeta --multipath 203.0.113.9 --key-file relay.key --via direct --via adapter:192.168.43.12 --force
```

Keep `--force` (`ForceIpIsolation` in code). Without it the router measures the direct route against the relay
with five packets per connection and picks the faster one, and a detour through a relay is rarely faster over five
packets: the point of multipath is the packets that get lost later, which that measurement cannot see.

Routes going up and down are printed as they happen, and every ten seconds a line like
`multipath: sent 5120, received 9870, duplicates dropped 9641 | direct: up, 23 ms, first on 6120, lost 0.4% | adapter ...: up, 61 ms, first on 3750, lost 2.1%`.
"lost" is the share of the relay's packets that never arrived on that route, which is exactly what the other route
saved.

In code:

```csharp
var multipath = new MultipathBackend(new MultipathOptions("203.0.113.9:41820", MultipathKey.Parse(keyText), new[]
{
    MultipathRoute.Direct(),
    MultipathRoute.Adapter(IPAddress.Parse("192.168.43.12")),
}));

multipath.Log += message => logger.Info(message);

router.Assign(robloxProcessId, new RoutePolicy(multipath) { ForceIpIsolation = true });
```

### How it holds together

* **One session per client socket.** The relay gives each session a UDP port of its own, so the game server sees a
  stable address and port per client socket, as it would from a home router.
* **Duplicates are told apart by number.** Every packet carries a sequence number that all its copies share; each
  end keeps the last 2048 numbers (`ReplayWindow`). Sending allocates nothing: the frame header (28 bytes) is the
  size of the IP and UDP headers it replaces.
* **A route that stops answering is still sent on**, so it is back the moment it works again. Each route is pinged
  once a second; a route silent for 4 seconds is reported as down, and when every route has been silent for 10 the
  relay counts as lost and the router does what it does for any lost relay (block if isolated, otherwise direct).
  A route that breaks outright (a proxy hanging up, an adapter unplugged) is reopened every 5 seconds.
* **A relay that restarts is picked up again** by the sessions it had, without the client reconnecting.
* **Only holders of the key can use the relay.** Every datagram carries a 16-byte HMAC-SHA256 tag over all of it; to
  anything else the relay stays silent, so it cannot be probed or used to amplify traffic. A recording of old
  traffic cannot open a session later (the relay compares clocks, within 60 seconds by default) and cannot redirect a route.
* **The relay forwards only to public addresses and only to ports 49152-65535** unless told otherwise, so the key
  cannot be used to reach the server's own network.
* The payload is not encrypted by the relay protocol. It is the game's own traffic, as it would have crossed the
  network anyway. A WireGuard route encrypts its leg.

### What it costs and where it stops

* Each copy is 44 bytes larger than the original packet, and there are two of them.
* For the first moments of a connection only the faster route carries the server's replies: the relay sends copies
  on a route once it has heard from the client on it.
* All sockets of all clients that share a relay share its address. Accounts that must not share an address need a
  relay each.
* The relay speaks IPv4 only.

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
both routes are probed and the faster one is used. `--wireguard file.conf` uses a tunnel instead of a proxy, and
`--multipath` is described under [Multipath](#multipath).

With relays of your own (`--relay <file>`, see [Your own relays](#your-own-relays)), measure the paths first; this
needs no administrator rights:

```powershell
dotnet run --project RAM.NetRouting.Cli -c Release -- paths --relay relay-secrets\client.json
```

**Without any server**, the whole chain can be tried on real Roblox traffic with an exit relay on this PC. Roblox
sees the address it always sees; what is exercised is capture, the relay and putting the answers back:

```powershell
.\relay-server\tools\local-test.ps1
```

and, in an elevated console:

```powershell
dotnet run --project RAM.NetRouting.Cli -c Release -- route --process RobloxPlayerBeta --relay relay-secrets\local.json --force
```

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

## In the manager

The **Network** page switches relay routing on and off and shows, for every connection of every Roblox client:
the game server, the route, the direct ping with its jitter and loss, the round trip to the exit, and the loss that
two paths did not save. Which account a client belongs to comes from the manager's own tracking.

Routing needs administrator rights and the manager must not have them (Roblox clients it starts would inherit
them). So the work is done by a second copy of the manager's exe, started elevated with `--netroute-helper`
(`RoutingHost`): no window, no accounts, only the relay configuration. It sends a status line of JSON over a named
pipe once a second and takes one instruction, `stop`. Only the manager's user may open the pipe. The helper ends
when the manager does.

Finished games are appended to `RelaySessions.jsonl` next to the manager, one line each: when, how long, the
route, the game server and the averaged measurements. No account, user name or process ID is written, and the
file is not sent anywhere.

## What the first real session showed

One Roblox client, one game, routed with `--force` through a local exit (2026-12-14):

* The client was picked up by name about seven seconds before its first game packet, and the driver's socket
  reports were always there before the packets: nothing waited for an owner and nothing was attributed late.
* A connection's route was settled with two packets held, in total, across two connections.
* Joining is a burst: about 430 packets a second up and 910 down for the first ten seconds. In play it was about
  70 a second each way. A relay's default limit of 4000 packets a second per user leaves room for that with two
  paths, but not for many clients on one token.
* No frame was too large for a 1500-byte network (the relay's `large` counter stayed at 0), so on this evidence
  the 48 bytes a frame adds do not cause packets to be split.
* Stopping the router ended the game's connection, as expected: the server knew the client by the relay's port.

## What is not done

* **The relayed ping is two measurements added up**: this PC to the exit (the relay protocol's own ping) and the
  exit to the game server (ICMP ping by the exit). The direct ping is ICMP from this PC. They are comparable but
  not the same kind of packet as the game's, and a server that does not answer pings gives no figure at all.
  Whether Roblox's game servers answer pings from a relay has not been tried.
* **The Network page has not been seen on screen.** It compiles, and the helper mode of the real exe was run, but
  the page was not opened: the test copy of the manager would not start next to a running one.
* **A router fault is fail-open.** If the capture handle dies, WinDivert stops diverting and all traffic, isolated
  clients included, goes out directly. `Faulted` is raised so the caller can close those clients.
* **Start the router before the clients it should isolate.** Sockets that already exist are picked up from Windows'
  socket table once at start-up; anything missed there is only held back for the 250 ms grace period. While a
  process is isolated, a new connection to a Roblox address on a game port can lose its first packets for up to
  that long when the driver's report about its socket is late. Other destinations are never captured.
* **The list of Roblox's networks is built in** (as of the date in `relay-server/deploy/roblox-ranges.txt`). If
  Roblox starts using a network that is not on it, traffic to that network is not routed: it goes out the normal
  way, also for an isolated process. Refreshing the list means a new build for now.
* **Relays on other machines have not been tried.** `RelayBackend` is tested against the real relay program, but
  on loopback.
* **Multipath has only been run on one machine.** Its tests use real sockets and a real relay, but over loopback:
  real loss, real latency differences between routes, home routers and a relay on a rented server have not been
  tried. Sending from a second adapter relies on Windows keeping a packet on the adapter that owns its source
  address; that has been checked with the loopback adapter only, not with two real connections. WireGuard as a
  route is tested in CI at the level of the route, not end to end through a relay.
* **IPv6 is not relayed** (passed through, or dropped for isolated processes).
* **Fragmented datagrams are not relayed.** Roblox keeps its packets under the MTU, so this should not come up.
* **WireGuard adds 60 bytes per packet.** A client that sends full 1500-byte packets gets them fragmented on the way
  to the tunnel endpoint; no MTU signalling is done.
* **Whether Roblox servers answer the probe has not been observed.** If they do not, non-isolated processes always
  get "inconclusive" and use the relay. The decision event shows which it was.

## Licences of what is embedded

* WinDivert 2.2.2, (c) basil, LGPL-3.0-or-later or GPL-2.0: <https://github.com/basil00/WinDivert>
* BoringTun 0.7.1, (c) Cloudflare, BSD-3-Clause: <https://github.com/cloudflare/boringtun>

`ram-relay` embeds neither; it is plain .NET.
