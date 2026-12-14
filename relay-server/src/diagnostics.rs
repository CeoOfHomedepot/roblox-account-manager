//! Two things to run on a server before trusting it: a self-test that the relay behaves, and a measurement of
//! what it costs. Both run entirely on the loopback interface and need no key, no configuration and no network.

use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use crate::client::{Client, EchoServer, Frame};
use crate::config::{Allowlist, Config, Role};
use crate::proto::{FrameType, MasterKey, RejectReason};
use crate::relay::{Handle, Relay};

/// How this build moves datagrams, which is the first thing to know about a measurement.
pub fn batching() -> &'static str {
    if cfg!(target_os = "linux") { "recvmmsg/sendmmsg, up to 32 datagrams per system call" } else { "one system call per datagram (this is not a Linux build; serve from Linux)" }
}

struct Running {
    handle: Handle,
    thread: Option<JoinHandle<()>>,
}

impl Drop for Running {
    fn drop(&mut self) {
        self.handle.stop();

        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn start(config: Config) -> std::io::Result<Running> {
    let mut relay = Relay::bind(config)?.quiet();
    let handle = relay.handle();

    Ok(Running { handle, thread: Some(std::thread::spawn(move || { let _ = relay.run(); })) })
}

fn loopback(role: Role, id: u16, master: &MasterKey, allow: &str) -> Config {
    let mut config = Config::new(role, id, SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0), master.clone());

    config.allow = Allowlist::parse(allow).expect("a valid allowlist");
    config.first_port = 1;
    config.probe_interval = Duration::from_millis(100);

    // Measurements are about the relay, not about its limits.
    config.limits.packets_per_second = 100_000_000;
    config.limits.burst = 100_000_000;

    config
}

fn wait_until(mut condition: impl FnMut() -> bool) -> bool {
    let deadline = Instant::now() + Duration::from_secs(5);

    while !condition() {
        if Instant::now() >= deadline {
            return false;
        }

        std::thread::sleep(Duration::from_millis(5));
    }

    true
}

fn check(what: String, passed: bool) -> bool {
    println!("  {}  {what}", if passed { "ok  " } else { "FAIL" });

    passed
}

/// Runs an exit, two entries and a two-path client in this process and checks what matters most: that a packet
/// lost on one path still arrives, that duplicates are dropped, and that the relay cannot be used by a stranger
/// or as a proxy.
pub fn selftest() -> std::io::Result<bool> {
    const PACKETS: u32 = 50;

    println!("Datagram handling: {}", batching());

    let master = MasterKey::generate();
    let server = EchoServer::start()?;
    let exit = start(loopback(Role::Exit, 1, &master, "127.0.0.0/8"))?;

    let entry = |master: &MasterKey| -> std::io::Result<Running> {
        let mut config = loopback(Role::Entry, 0, master, "");

        config.exits = vec![(1, exit.handle.address)];

        start(config)
    };

    let (near, far) = (entry(&master)?, entry(&master)?);
    let client = Client::new(&master.token(7), 2)?;
    let entries = [near.handle.address, far.handle.address];

    // Every packet goes out over both entries, except that each path "loses" some.
    let mut copies = 0u64;

    for sequence in 1..=PACKETS {
        for path in 0..2u8 {
            let lost = if path == 0 { sequence % 2 == 0 } else { sequence % 3 == 0 && sequence % 2 != 0 };

            if !lost {
                client.send(entries[path as usize], &Frame::data(path, sequence, server.address, &sequence.to_be_bytes()))?;

                copies += 1;
            }
        }
    }

    // Answers come back over both entries; a client keeps the first copy of each.
    let mut window = crate::proto::ReplayWindow::new();
    let (mut unique, mut arrived) = (0u32, 0u32);
    let deadline = Instant::now() + Duration::from_secs(5);

    while arrived < 2 * PACKETS && Instant::now() < deadline {
        for path in 0..2 {
            while let Some((header, _)) = client.receive(path, Duration::from_millis(20))? {
                if header.kind == FrameType::RelayData {
                    arrived += 1;

                    if window.accept(header.sequence) {
                        unique += 1;
                    }
                }
            }
        }
    }

    let duplicates = copies - PACKETS as u64;

    wait_until(|| exit.handle.stats.snapshot().duplicates == duplicates);

    let mut ok = true;

    ok &= check(format!("every packet reached the game server exactly once, through two hops ({} of {PACKETS}, from {copies} copies sent)", server.received()), server.received() == PACKETS as u64);
    ok &= check(format!("the exit dropped the duplicates ({} of {duplicates})", exit.handle.stats.snapshot().duplicates), exit.handle.stats.snapshot().duplicates == duplicates);
    ok &= check(format!("every answer came back ({unique} of {PACKETS}, {arrived} copies over two entries)"), unique == PACKETS && arrived == 2 * PACKETS);
    ok &= check("the game server saw one client at one address".into(), server.senders().iter().collect::<std::collections::HashSet<_>>().len() == 1);

    // A stranger: the right shape, the wrong key.
    let stranger = Client::new(&MasterKey::generate().token(7), 1)?;

    stranger.send(exit.handle.address, &Frame::data(0, 1, server.address, b"hello"))?;
    stranger.send(near.handle.address, &Frame::data(0, 1, server.address, b"hello"))?;

    let ignored = wait_until(|| exit.handle.stats.snapshot().unauthenticated == 1 && near.handle.stats.snapshot().unauthenticated == 1);

    ok &= check("a frame without a valid tag gets no answer from the exit or the entry and goes nowhere".into(),
        ignored && stranger.receive(0, Duration::from_millis(200))?.is_none() && server.received() == PACKETS as u64);

    // An exit set up as on a real server: Roblox's networks only. The game server of this test is not one of them.
    let strict = start(loopback(Role::Exit, 2, &master, "128.116.0.0/17\n141.193.3.0/24"))?;
    let mut tourist = Client::new(&master.token(8), 1)?;

    tourist.exit = 2;
    tourist.send(strict.handle.address, &Frame::data(0, 1, server.address, b"hello"))?;

    let refused = matches!(tourist.receive(0, Duration::from_secs(2))?, Some((header, payload)) if header.kind == FrameType::Reject && RejectReason::from_u8(payload[0]) == RejectReason::DestinationNotAllowed);

    ok &= check("an exit refuses to send anywhere that is not on its allowlist".into(), refused && server.received() == PACKETS as u64);

    // An entry asked for an exit it was not set up with.
    let lost = Client::new(&master.token(9), 1)?;
    let passed_on = near.handle.stats.snapshot().relayed_up;

    lost.send(near.handle.address, &Frame::data(0, 1, server.address, b"hello").for_exit(99))?;

    let refused = matches!(lost.receive(0, Duration::from_secs(2))?, Some((header, payload)) if header.kind == FrameType::Reject && RejectReason::from_u8(payload[0]) == RejectReason::ExitNotAllowed);

    ok &= check("an entry passes frames on to its own exits and to nothing else".into(), refused && near.handle.stats.snapshot().relayed_up == passed_on);

    println!("{}", if ok { "Self-test passed." } else { "Self-test FAILED." });

    Ok(ok)
}

// ---- a relay somewhere else ------------------------------------------------------------------------------------

/// Measures the way to a running relay with a user's token, and asks it what it has measured towards its exits.
/// This is how to find out, from anywhere, whether a server that was just set up is reachable and accepts a token.
pub fn probe(token: &crate::proto::Token, relay: SocketAddrV4, count: u32) -> std::io::Result<bool> {
    let local = if relay.ip().is_loopback() { Ipv4Addr::LOCALHOST } else { Ipv4Addr::UNSPECIFIED };
    let client = Client::bound(token, 1, local)?;
    let timeout = Duration::from_secs(1);
    let mut times = Vec::new();

    println!("Probing {relay} as user {} ...", token.user);

    for sequence in 1..=count {
        let sent = Instant::now();

        client.send(relay, &Frame::new(FrameType::Probe, 0, sequence).carrying(&sequence.to_be_bytes()))?;

        // Answers to earlier probes that came late are not this one's.
        loop {
            match client.receive(0, timeout.saturating_sub(sent.elapsed()))? {
                Some((header, _)) if header.kind == FrameType::ProbeReply && header.sequence == sequence => {
                    times.push(sent.elapsed().as_micros() as u32);

                    break;
                }
                Some((header, payload)) if header.kind == FrameType::Reject => {
                    println!("The relay refused: {:?}.", RejectReason::from_u8(payload.first().copied().unwrap_or(0)));

                    return Ok(false);
                }
                Some(_) => continue,
                None => break,
            }
        }

        std::thread::sleep(Duration::from_millis(100));
    }

    if times.is_empty() {
        println!("No answer to {count} probes. Either the relay is not running there, its UDP port is closed by a firewall,");
        println!("or the token was not made with that relay's master key: a relay says nothing to a key it does not know.");

        return Ok(false);
    }

    let jitter = if times.len() < 2 { 0 } else { times.windows(2).map(|pair| pair[0].abs_diff(pair[1]) as u64).sum::<u64>() / (times.len() as u64 - 1) };
    let average = times.iter().map(|&time| time as u64).sum::<u64>() / times.len() as u64;
    let lost = count - times.len() as u32;

    println!("  round trip {:.1} ms on average, jitter {:.1} ms, {lost} of {count} lost", average as f64 / 1000.0, jitter as f64 / 1000.0);

    // An entry also says what it has measured towards its exits. The question is padded to the size of the
    // largest answer, because a relay never answers with more than it was sent.
    let room = vec![0u8; 1 + crate::relay::MAX_EXITS * crate::relay::INFO_RECORD];

    client.send(relay, &Frame::new(FrameType::Info, 0, count + 1).carrying(&room))?;

    match client.receive(0, timeout)? {
        Some((header, payload)) if header.kind == FrameType::InfoReply => {
            let exits = crate::relay::ExitMeasurement::read_all(&payload);

            println!("  It is an entry with {} exit(s):", exits.len());

            for exit in exits {
                if exit.samples == 0 {
                    println!("    exit {:<5} not measured yet", exit.exit);
                } else {
                    println!("    exit {:<5} round trip {:.1} ms, jitter {:.1} ms, loss {:.1}% (last {} probes)", exit.exit, exit.round_trip_us as f64 / 1000.0, exit.jitter_us as f64 / 1000.0, exit.loss_permille as f64 / 10.0, exit.samples);
                }
            }
        }
        Some((header, payload)) if header.kind == FrameType::Reject && RejectReason::from_u8(payload.first().copied().unwrap_or(0)) == RejectReason::WrongRole => {
            println!("  It is an exit only (it forwards to no other relay).");
        }
        _ => println!("  It did not say whether it is an entry."),
    }

    Ok(true)
}

// ---- measurement -----------------------------------------------------------------------------------------------

fn percentile(sorted: &[u32], fraction: f64) -> u32 {
    if sorted.is_empty() { 0 } else { sorted[((sorted.len() - 1) as f64 * fraction).round() as usize] }
}

/// Sends `count` packets at a steady `rate` and times each answer. Returns round trips in microseconds, sorted,
/// and how many answers never came.
fn round_trips(count: u32, rate: u32, payload: usize, mut exchange: impl FnMut(u32, &[u8]) -> std::io::Result<bool>) -> std::io::Result<(Vec<u32>, u32)> {
    let body = vec![0xA5u8; payload];
    let spacing = Duration::from_secs_f64(1.0 / rate.max(1) as f64);
    let started = Instant::now();
    let (mut times, mut lost) = (Vec::with_capacity(count as usize), 0u32);

    for number in 1..=count {
        // Kept to the schedule by spinning: sleeping is too coarse for the times being measured.
        let due = started + spacing * number;

        while Instant::now() < due {
            std::hint::spin_loop();
        }

        let sent = Instant::now();

        if exchange(number, &body)? {
            times.push(sent.elapsed().as_micros().min(u32::MAX as u128) as u32);
        } else {
            lost += 1;
        }
    }

    times.sort_unstable();

    Ok((times, lost))
}

fn report(label: &str, times: &[u32], lost: u32) {
    println!(
        "  {label:<28} median {:>6} us   99% under {:>6} us   worst {:>7} us   lost {lost}",
        percentile(times, 0.5),
        percentile(times, 0.99),
        times.last().copied().unwrap_or(0)
    );
}

/// What a trip through the relay costs, and how much it can carry, on this machine's loopback interface.
///
/// The delay figures compare a packet sent straight to an echoing "game server" with the same packet sent
/// through one relay and through two. The difference is what the relay software itself adds; a real path adds
/// the network's own delay on top, which this cannot know.
pub fn bench(seconds: u32, rate: u32, payload: usize) -> std::io::Result<()> {
    println!("Datagram handling: {}", batching());

    if cfg!(debug_assertions) {
        println!("This is a debug build: the figures below are several times worse than a release build's.");
    }

    let master = MasterKey::generate();
    let server = EchoServer::start()?;
    let exit = start(loopback(Role::Exit, 1, &master, "127.0.0.0/8"))?;
    let mut entry_config = loopback(Role::Entry, 0, &master, "");

    entry_config.exits = vec![(1, exit.handle.address)];

    let entry = start(entry_config)?;
    let count = (rate * seconds).clamp(100, 200_000);
    let timeout = Duration::from_millis(200);

    println!("\nAdded delay: {count} packets of {payload} bytes at {rate} per second, each timed until its answer is back");

    // Straight to the game server and back.
    let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0))?;

    socket.set_read_timeout(Some(timeout))?;
    socket.connect(server.address)?;

    let mut answer = [0u8; 2048];
    let (direct, lost) = round_trips(count, rate, payload, |_, body| {
        socket.send(body)?;

        Ok(socket.recv(&mut answer).is_ok())
    })?;

    report("straight to the server", &direct, lost);

    let through = |relay: SocketAddrV4, first_sequence: u32| -> std::io::Result<(Vec<u32>, u32)> {
        let client = Client::new(&master.token(7), 1)?;

        round_trips(count, rate, payload, |number, body| {
            client.send(relay, &Frame::data(0, first_sequence + number, server.address, body))?;

            Ok(matches!(client.receive(0, timeout)?, Some((header, _)) if header.kind == FrameType::RelayData))
        })
    };

    let (one_hop, lost) = through(exit.handle.address, 0)?;

    report("through the exit", &one_hop, lost);

    let (two_hops, lost) = through(entry.handle.address, 0)?;

    report("through entry and exit", &two_hops, lost);

    let added = |times: &[u32]| percentile(times, 0.5) as i64 - percentile(&direct, 0.5) as i64;

    println!("  At the median, one relay adds about {} us to a round trip and a second one about {} us more.", added(&one_hop), added(&two_hops) - added(&one_hop));
    println!("  That includes the test client making and checking each frame's tag, which a real client also does.");

    // How much one relay thread carries: several senders, each a session of its own, as fast as they can go.
    // Senders spin flat out. With one per processor the relay's thread would be measured fighting them for time.
    let processors = std::thread::available_parallelism().map_or(4, |count| count.get());
    let senders = (processors.saturating_sub(3) / 2).clamp(1, 4);
    let stop = Arc::new(AtomicBool::new(false));
    let sent = Arc::new(AtomicU64::new(0));
    let before = (exit.handle.stats.snapshot(), server.received());
    let started = Instant::now();

    let threads: Vec<JoinHandle<()>> = (0..senders)
        .map(|number| {
            let (stop, sent, master) = (stop.clone(), sent.clone(), master.clone());
            let (relay, game) = (exit.handle.address, server.address);

            std::thread::spawn(move || {
                let Ok(client) = Client::new(&master.token(100 + number as u32), 1) else { return };
                let body = vec![0x5Au8; payload];
                let mut sequence = 0u32;

                // Answers are taken off the socket by a thread of their own, so that neither the socket's
                // buffer nor the sender's waiting decides the result.
                let drain = client.socket(0).try_clone().ok().map(|socket| {
                    let stop = stop.clone();

                    std::thread::spawn(move || {
                        let mut answer = [0u8; 2048];
                        let _ = socket.set_read_timeout(Some(Duration::from_millis(50)));

                        while !stop.load(Ordering::Relaxed) {
                            let _ = socket.recv_from(&mut answer);
                        }
                    })
                });

                while !stop.load(Ordering::Relaxed) {
                    sequence += 1;

                    if client.send(relay, &Frame::data(0, sequence, game, &body)).is_ok() {
                        sent.fetch_add(1, Ordering::Relaxed);
                    }
                }

                if let Some(drain) = drain {
                    let _ = drain.join();
                }
            })
        })
        .collect();

    std::thread::sleep(Duration::from_secs(seconds.clamp(1, 30) as u64));
    stop.store(true, Ordering::Relaxed);

    for thread in threads {
        let _ = thread.join();
    }

    let elapsed = started.elapsed().as_secs_f64();

    std::thread::sleep(Duration::from_millis(300));

    let after = exit.handle.stats.snapshot();
    let offered = sent.load(Ordering::Relaxed);
    let forwarded = after.forwarded - before.0.forwarded;
    let returned = after.returned - before.0.returned;

    let received = after.received - before.0.received;

    println!("\nThroughput: {senders} sessions sending {payload}-byte packets as fast as they can for {elapsed:.1} s ({processors} processors)");
    println!("  offered    {:>9.0} packets/s", offered as f64 / elapsed);
    println!("  taken in   {:>9.0} packets/s by the relay; the rest overflowed its receive buffer", received as f64 / elapsed);
    println!("  forwarded  {:>9.0} packets/s to the game server ({:.1}% of what was offered)", forwarded as f64 / elapsed, 100.0 * forwarded as f64 / offered.max(1) as f64);
    println!("  returned   {:>9.0} packets/s back to the clients", returned as f64 / elapsed);
    println!("  send drops {} (the system's buffers were full)", after.send_dropped - before.0.send_dropped);
    println!("  The senders and the echoing server share this machine's processors with the relay's one thread,");
    println!("  so this is a floor for what the relay carries, not its limit.");

    Ok(())
}
