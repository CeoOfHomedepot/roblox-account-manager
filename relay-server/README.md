# ram-relayd: entry and exit relay for Roblox game traffic

The server side of the manager's relay routing. One small program, written in Rust, that runs on Linux servers
of your own in one of two roles:

```
                    path 1                                    
 Roblox client  ->  entry relay A  ─┐                         
   (the manager's                   ├─>  exit relay  ->  Roblox game server
    routing engine)  entry relay B ─┘    first copy on,
                    path 2               duplicates dropped
```

* An **exit** sits near Roblox. A game client's packets leave from it and the server's answers return to it, so
  the game server sees the exit's address. Each session (one UDP socket of one client) gets a UDP socket of its
  own on the exit.
* An **entry** sits near the players. It passes a client's frames on to an exit, unchanged, and the exit's
  frames back. It never sends game traffic anywhere itself.
* The client sends every packet over its best two paths (two entries, or an entry and the exit directly). The
  exit forwards the first copy and drops the rest by sequence number, and sends each answer back over every path.
  A packet is lost only if it is lost on both paths.

The client side is the manager's routing engine: `RelayBackend` in [RAM.NetRouting](../RAM.NetRouting/README.md#your-own-relays),
whose tests run against this program. Nothing here has carried real Roblox traffic yet; `tools/local-test.ps1`
sets up an exit on your own PC for a first try without any server.

## What it can and cannot do for ping

A relay cannot make the direct route faster. It helps in two cases only:

* **Your provider's route to Roblox is worse than a route through the relays.** That depends entirely on the
  provider and on where the relays are, and is unknown until measured. For many players the direct route is
  already the best one, and then a relay only adds delay.
* **Packets get lost on the way.** Two paths at once hide loss on either one. That removes lag spikes; it does
  not lower the ping that the game shows when nothing is being lost.

The entry-to-exit measurements below, and the client-side probing of a later phase, exist to tell these cases
apart before a session starts, and to stay on the direct route when relaying would not help.

## Security

* **Per-user tokens.** Every frame carries its user's number and a 16-byte HMAC-SHA256 tag made with that
  user's key. A user's key is derived from the fleet's master key and the user's number, so a relay needs no
  user list, and one user cannot make frames in another's name or touch another's sessions.
* **Silent to strangers.** A datagram without a valid tag gets no answer and leaves no trace: nothing is
  remembered about a user until one of their frames has verified.
* **Not a proxy.** An exit sends game traffic only to the networks in its allowlist (Roblox's announced ranges)
  and only to ports 49152-65535; without an allowlist it refuses to start. An entry forwards only to the exits
  in its configuration: a frame names an exit by number, so it cannot even ask for another destination.
* **Rate limits.** Per user: packets per second (every copy counted) and sessions. Per relay: sessions.
* **No replays.** Old traffic played back cannot open a session (clocks are compared, within 60 seconds by default), cannot
  move a path to another address, and a frame made for one exit is refused at every other. Entries and exits
  both keep a window of numbers seen on each path, and a copy played back is dropped before it counts towards
  its user's rate, so it can neither use that rate up nor be passed on.
* **No amplification.** A relay never answers with more than it was sent, and refusals go out at most once a
  second per user.
* **Tokens can be withdrawn** by number, without restarting anything.

The payload is not encrypted by the relay. It is the game's own traffic, as it would have crossed the internet
without the relay.

Everything in this list has a test in `tests/relay.rs` that fails if it stops being true.

## How it is built

* One thread and one loop (`src/relay.rs`), no locks. A packet is received, checked and sent on before the
  loop waits again; nothing is queued for later or handed to another thread.
* No garbage collector, and no allocation while handling a packet: buffers are made when the relay starts and
  when a session opens.
* On Linux, datagrams are received and sent in batches of up to 32 per system call (`recvmmsg`, `sendmmsg`,
  `src/net.rs`). The Windows build exists for development and tests; it makes one call per datagram.
* A session is closed after 60 seconds of silence from its client, or at once when the client says goodbye.
* Frames add 48 bytes to a game packet. A frame too large for a 1500-byte network is still carried, and
  counted (`large` in the statistics), because something on the way then has to split it.

The wire format is described at the top of `src/proto.rs`. `protocol-vectors.txt` holds frames and keys
computed by a separate program (`tools/make-vectors.py`) from that description alone; the relay's tests check
that it produces the same bytes, and a client's tests should check the same file.

## Where to put relays

Roblox (AS22697) lists these peering locations on PeeringDB (queried 2026-12-14; 28 facilities, 30 exchanges):

| Region | Cities |
| --- | --- |
| North America | Ashburn and Reston, Atlanta, Chicago, Dallas, Los Angeles, Miami, New York and Secaucus, San Jose and Palo Alto, Seattle |
| Europe | Amsterdam, Frankfurt, London (Slough), Paris, Warsaw |
| Asia-Pacific | Tokyo, Singapore, Sydney, Mumbai, Manila |
| South America | São Paulo |

Put an **exit** in the same city as the Roblox location your players' game servers are in, with a provider
that is present at the same exchange if you can tell (Equinix, DE-CIX, AMS-IX, LINX and so on); an exit a few
hundred kilometres away gives back what the relay gained. Put **entries** close to the players. PeeringDB says
where Roblox connects to other networks, not which game server a given player gets, so the first exits are a
guess to be checked with measurements.

## Setting it up

You need the Linux build of the relay (`ram-relayd`): the `ram-relayd-linux-x64` artifact of the repository's
CI run, or build it on any system with Rust:

```
rustup target add x86_64-unknown-linux-musl
cargo build --release --target x86_64-unknown-linux-musl
```

**1. Make the master key, once, and keep it out of the repository.** Every relay shares it. The folder
`relay-secrets/` at the top of the repository is ignored by git.

```powershell
ram-relayd genkey --out ..\relay-secrets\master.key
```

**2. Install an exit**, then an entry that knows it. From this PC (`deploy/deploy.ps1`, over SSH):

```powershell
.\deploy\deploy.ps1 -Server root@203.0.113.9 -Role exit -Id 1 -MasterKeyFile ..\relay-secrets\master.key
```

```powershell
.\deploy\deploy.ps1 -Server root@198.51.100.4 -Role entry -Id 10 -Exit 1@203.0.113.9:41820 -MasterKeyFile ..\relay-secrets\master.key
```

Or copy the `deploy` folder and the binary to the server and run `sudo ./install.sh --role exit --id 1` there.
`install.sh` lists at its top everything it changes on the server: a `ramrelay` user, the binary, `/etc/ram-relay/`,
a locked-down systemd service, the relay's UDP port in ufw or firewalld, and the kernel's UDP buffer limit.
If your provider has a firewall of its own, open UDP 41820 there too.

**3. Make a token per user and check the relay from your PC.**

```powershell
ram-relayd token --key-file ..\relay-secrets\master.key --user 1 > ..\relay-secrets\user1.token
```

```powershell
ram-relayd probe --relay 198.51.100.4:41820 --token-file ..\relay-secrets\user1.token
```

`probe` prints the round trip, jitter and loss to that relay and, for an entry, what the entry has measured
towards each of its exits (it probes them once a second and keeps the last 64 results).

### Running it

| To | Do |
| --- | --- |
| see what it is doing | `journalctl -u ram-relay -f` (sessions opening and closing, an hourly summary) |
| withdraw a token | add the user's number to `revoked_users` in `/etc/ram-relay/relay.toml`, then `systemctl reload ram-relay` |
| change limits, the allowlist or an entry's exits | edit `relay.toml`, then `systemctl reload ram-relay` |
| refresh Roblox's address ranges | `sudo ram-relay-update-ranges` (fetches what AS22697 announces and reloads) |
| update the relay | run `deploy.ps1 -Server ...` or `install.sh` again |

A reload does not disturb running sessions. A restart or an update ends them: the game server knows a client
by the port its exit session had. A broken `relay.toml` is refused on reload and the relay keeps the
configuration it has.

`deploy/relay.example.toml` shows every setting.

## Checking and measuring

```
ram-relayd selftest      an exit, two entries and a two-path client in one process, on loopback
ram-relayd bench         the delay the relay adds and how much it carries, on loopback
cargo test               the same things and many more, as tests
```

`bench` on loopback says what the software costs, not what a network path costs. Measured on 2026-12-14 with
200-byte packets:

| | Linux (GitHub runner, 4 shared processors) | Windows (development PC) |
| --- | --- | --- |
| One relay adds to a round trip, median | 44 µs | 114 µs |
| A second relay adds | 42 µs more | 95 µs more |
| 99% of round trips through two relays | under 135 µs | under 810 µs |
| Carried by the one relay thread, both directions | 65,000 packets/s each way | 17,500 packets/s in, less back |

A round trip crosses each relay twice, so one relay costs a packet about 20 µs each way on Linux. The Linux
throughput figure is a floor: the sender and the echoing server shared the runner's processors with the relay.
The Windows build makes one system call per datagram and is for development only. Run `bench` on your own
server for the number that matters there.

## Not done yet

* Choosing an exit by the server. An exit tells a client how far a game server is from it (ICMP ping, only to
  allowlisted addresses, needs `net.ipv4.ping_group_range`, which `install.sh` sets). That is shown and logged,
  but exits are still chosen by how well the client reaches them: the game server is only known once the game
  has started.
* Nothing has been run on a real server or carried real game traffic. CI runs `install.sh` on a GitHub runner
  with real systemd (first install, reload, withdrawing a token, installing again, refreshing the ranges); the
  firewall step found no ufw or firewalld there, so opening the port is untested. `deploy.ps1` has only been
  syntax-checked.
* IPv4 only.
* One relay thread. That is deliberate for latency and is far more than a personal fleet needs; a relay for
  thousands of players at once would want one loop per core.
