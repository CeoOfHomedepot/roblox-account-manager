//! The relay itself: one thread, one loop, no locks.
//!
//! Everything a relay does happens on the thread that calls [`Relay::run`]. It waits for sockets to become
//! readable, takes what has arrived in batches, and sends what follows from it before waiting again. Nothing
//! is queued for later and nothing is handed to another thread, so a packet is never held up by anything but
//! the packets in front of it. Buffers are allocated when the relay starts and when a session opens; handling
//! a packet allocates nothing.
//!
//! **Exit.** A session is one UDP socket of one game client. The exit gives it a UDP socket of its own, so the
//! game server sees a stable address and port, as it would from a home router. The client sends every packet
//! over several paths; the exit forwards the first copy to arrive and drops the rest, and sends what the game
//! server answers back over every path it has recently heard the client on.
//!
//! **Entry.** An entry passes a client's frames on to the exit they name, unchanged, and the exit's frames back
//! to the client. To the exit an entry is simply where one of the session's paths comes from.
//!
//! Nothing is done for a frame until its tag has been checked against its user's key.

use std::collections::HashMap;
use std::io;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Duration, Instant};

use mio::net::UdpSocket;
use mio::{Events, Interest, Poll, Token};

use crate::config::Config;
use crate::net::{self, RecvBatch, SendBatch};
use crate::proto::{self, FrameType, HEADER_LEN, Header, HmacSha256, MAX_PATHS, MAX_PAYLOAD, RELAY_USER, RejectReason, ReplayWindow};
use crate::users::Users;

/// How many exits an entry can serve, and report on in one answer.
pub const MAX_EXITS: usize = 32;

/// Bytes per exit in an [`FrameType::InfoReply`]: the exit's number (2), samples (2), loss in thousandths (2),
/// round trip in microseconds (4), jitter in microseconds (4).
pub const INFO_RECORD: usize = 14;

/// The most a probe or ping may carry, all of which is echoed.
pub const MAX_ECHO: usize = 32;

/// The largest frame that crosses an ordinary 1500-byte network in one piece.
const UNFRAGMENTED: usize = 1500 - 28;

/// Bytes in a [`FrameType::MeasureReply`]: samples (2), loss in thousandths (2), round trip in microseconds (4),
/// jitter in microseconds (4).
pub const MEASURE_RECORD: usize = 12;

const LISTENER: Token = Token(0);
const PINGS: Token = Token(usize::MAX);
const MAX_TARGETS: usize = 64;
const TARGET_KEPT: Duration = Duration::from_secs(30);
const PING_INTERVAL: Duration = Duration::from_secs(1);
const TICK: Duration = Duration::from_millis(250);
const POLL: Duration = Duration::from_millis(50);
const CLOSING_LINGER: Duration = Duration::from_secs(3);
const PROBE_TIMEOUT: Duration = Duration::from_secs(2);
const PROBE_WINDOW: usize = 64;
const MAX_DESTINATIONS: usize = 16;

/// How much one readable socket is served before the others get their turn.
const LISTENER_BATCHES: usize = 8;
const SESSION_DATAGRAMS: usize = 256;

macro_rules! counters {
    ($($(#[$doc:meta])* $name:ident),* $(,)?) => {
        /// What the relay has done since it started. Readable from any thread.
        #[derive(Default)]
        pub struct Stats { $($(#[$doc])* pub $name: AtomicU64,)* }

        /// A copy of [`Stats`] at one moment.
        #[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
        pub struct Snapshot { $(pub $name: u64,)* }

        impl Stats {
            pub fn snapshot(&self) -> Snapshot {
                Snapshot { $($name: self.$name.load(Ordering::Relaxed),)* }
            }
        }

        impl Snapshot {
            /// Every counter by name, for printing in a form a program can read.
            pub fn pairs(&self) -> Vec<(&'static str, u64)> {
                vec![$((stringify!($name), self.$name),)*]
            }
        }
    };
}

counters! {
    /// Datagrams that arrived on the relay's port.
    received,
    /// Datagrams that were not frames at all.
    malformed,
    /// Frames whose tag did not match their user's key. Nothing is ever sent in answer to these.
    unauthenticated,
    /// Genuine frames the relay turned down: destination, exit, clock, capacity, role, a revoked user.
    refused,
    /// Genuine frames dropped because their user was sending too fast.
    rate_limited,
    /// Exit: game packets sent on to their server, each one once however many copies arrived.
    forwarded,
    /// Exit: copies dropped because the packet had already been forwarded.
    duplicates,
    /// Frames dropped before counting towards their user's rate because the same one had already been seen on its
    /// path: a recording played back, or a packet the network delivered twice.
    replayed,
    /// Exit: game packets from servers, sent back to their client over every live path.
    returned,
    /// Exit: datagrams from addresses the session had not sent to.
    unsolicited,
    /// Entry: frames passed on towards an exit.
    relayed_up,
    /// Entry: frames passed back towards a client.
    relayed_down,
    /// Frames too large to cross a 1500-byte network in one piece: something on the way had to split them.
    large,
    /// Datagrams the system would not take for sending.
    send_dropped,
    exit_sessions_opened,
    entry_sessions_opened,
    /// Sessions being served right now.
    exit_sessions,
    entry_sessions,
}

impl std::fmt::Display for Snapshot {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "sessions {} exit / {} entry; forwarded {}, duplicates dropped {}, returned {}, relayed {} up / {} down; \
             refused {}, rate-limited {}, not authentic {}, malformed {}, unsolicited {}, large {}, send drops {}",
            self.exit_sessions, self.entry_sessions, self.forwarded, self.duplicates, self.returned, self.relayed_up, self.relayed_down,
            self.refused, self.rate_limited, self.unauthenticated, self.malformed, self.unsolicited, self.large, self.send_dropped
        )
    }
}

fn count(counter: &AtomicU64) {
    counter.fetch_add(1, Ordering::Relaxed);
}

/// What other threads hold on to a running relay by.
#[derive(Clone)]
pub struct Handle {
    pub stats: Arc<Stats>,
    pub address: SocketAddrV4,
    stop: Arc<AtomicBool>,
    reload: Arc<AtomicBool>,
}

impl Handle {
    /// Asks the relay to stop. `run` returns within a moment.
    pub fn stop(&self) {
        self.stop.store(true, Ordering::Relaxed);
    }

    /// Asks the relay to read its configuration file again.
    pub fn reload(&self) {
        self.reload.store(true, Ordering::Relaxed);
    }

    pub fn stop_flag(&self) -> Arc<AtomicBool> {
        self.stop.clone()
    }

    pub fn reload_flag(&self) -> Arc<AtomicBool> {
        self.reload.clone()
    }
}

/// Where one of a session's paths is, and the newest thing heard on it.
#[derive(Clone, Copy)]
struct PathSlot {
    address: Option<SocketAddrV4>,
    last_seen: Instant,
    highest_data: u32,
    highest_ping: u32,
}

impl PathSlot {
    fn new(now: Instant) -> PathSlot {
        PathSlot { address: None, last_seen: now, highest_data: 0, highest_ping: 0 }
    }

    /// Notes a genuine frame on the path. True when it is newer than anything seen on the path before; only
    /// then is the path taken to be where the frame came from. A copy of old traffic sent from somewhere else
    /// therefore cannot pull the path over to that address.
    fn touch(&mut self, ping: bool, sequence: u32, from: SocketAddrV4, now: Instant) -> bool {
        let highest = if ping { &mut self.highest_ping } else { &mut self.highest_data };

        if sequence <= *highest {
            return false;
        }

        *highest = sequence;

        self.address = Some(from);
        self.last_seen = now;

        true
    }

    fn live(&self, now: Instant, timeout: Duration) -> Option<SocketAddrV4> {
        self.address.filter(|_| now.saturating_duration_since(self.last_seen) <= timeout)
    }
}

struct ExitSession {
    user: u32,
    id: u64,
    socket: UdpSocket,
    paths: [PathSlot; MAX_PATHS],
    window: ReplayWindow,
    /// The data numbers seen on each path, so that a copy played back on a path is turned down before it counts
    /// towards the user's rate. (`window` is across paths: it lets each packet through once.)
    path_windows: [ReplayWindow; MAX_PATHS],
    return_sequence: u32,
    /// When the session was opened, sent with everything so the client can tell a reopened session from the one before.
    opened: u32,
    last_activity: Instant,
    /// Closed by its client, and lingering deaf: a copy of its last packets may still be on its way over the
    /// slower path, and without the session it would look like the start of a new one.
    closing: Option<Instant>,
    /// The servers the session has sent to; only they can answer through it.
    destinations: Vec<SocketAddrV4>,
}

struct EntrySession {
    exit: u16,
    exit_address: SocketAddrV4,
    paths: [PathSlot; MAX_PATHS],
    /// The data numbers seen on each path. Every path carries its own copy of each packet, so each has its own window.
    windows: [ReplayWindow; MAX_PATHS],
    last_activity: Instant,
    closing: Option<Instant>,
}

/// What an entry has measured towards one exit, over the last probes.
struct ExitPeer {
    id: u16,
    address: SocketAddrV4,
    probes: [Probe; PROBE_WINDOW],
    next_sequence: u32,
}

#[derive(Clone, Copy, Default)]
struct Probe {
    sequence: u32,
    sent: Option<Instant>,
    round_trip_us: Option<u32>,
}

/// One exit's figures as an entry reports them.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ExitMeasurement {
    /// The exit's number.
    pub exit: u16,
    /// Probes the figures are based on; 0 means nothing is known yet.
    pub samples: u16,
    pub loss_permille: u16,
    pub round_trip_us: u32,
    pub jitter_us: u32,
}

impl ExitMeasurement {
    pub fn write(&self, record: &mut [u8]) {
        record[0..2].copy_from_slice(&self.exit.to_be_bytes());
        record[2..4].copy_from_slice(&self.samples.to_be_bytes());
        record[4..6].copy_from_slice(&self.loss_permille.to_be_bytes());
        record[6..10].copy_from_slice(&self.round_trip_us.to_be_bytes());
        record[10..14].copy_from_slice(&self.jitter_us.to_be_bytes());
    }

    pub fn read(record: &[u8]) -> ExitMeasurement {
        ExitMeasurement {
            exit: u16::from_be_bytes(record[0..2].try_into().unwrap()),
            samples: u16::from_be_bytes(record[2..4].try_into().unwrap()),
            loss_permille: u16::from_be_bytes(record[4..6].try_into().unwrap()),
            round_trip_us: u32::from_be_bytes(record[6..10].try_into().unwrap()),
            jitter_us: u32::from_be_bytes(record[10..14].try_into().unwrap()),
        }
    }

    /// Reads the payload of an [`FrameType::InfoReply`].
    pub fn read_all(payload: &[u8]) -> Vec<ExitMeasurement> {
        let Some((&count, records)) = payload.split_first() else { return Vec::new() };

        records.chunks_exact(INFO_RECORD).take(count as usize).map(ExitMeasurement::read).collect()
    }
}

impl ExitPeer {
    fn new(id: u16, address: SocketAddrV4) -> ExitPeer {
        ExitPeer { id, address, probes: [Probe::default(); PROBE_WINDOW], next_sequence: 1 }
    }

    fn sent(&mut self, now: Instant) -> u32 {
        let sequence = self.next_sequence;

        self.next_sequence = self.next_sequence.wrapping_add(1).max(1);
        self.probes[sequence as usize % PROBE_WINDOW] = Probe { sequence, sent: Some(now), round_trip_us: None };

        sequence
    }

    /// The same for an answer that only carries the low 16 bits of the number, as a ping does.
    fn answered_short(&mut self, sequence: u16, now: Instant) {
        let full = self.probes[sequence as usize % PROBE_WINDOW].sequence;

        if full as u16 == sequence {
            self.answered(full, now);
        }
    }

    fn answered(&mut self, sequence: u32, now: Instant) {
        let probe = &mut self.probes[sequence as usize % PROBE_WINDOW];

        if probe.sequence == sequence && probe.round_trip_us.is_none() {
            if let Some(sent) = probe.sent {
                probe.round_trip_us = Some(now.saturating_duration_since(sent).as_micros().min(u32::MAX as u128) as u32);
            }
        }
    }

    /// Loss counts probes that have had their chance to be answered; one sent a moment ago is not lost yet.
    fn measurement(&self, now: Instant) -> ExitMeasurement {
        let (mut decided, mut lost, mut total, mut answered) = (0u32, 0u32, 0u64, 0u32);
        let (mut jitter, mut steps, mut previous) = (0u64, 0u32, None::<u32>);

        // Oldest first, so that jitter compares each probe with the one before it.
        for offset in 0..PROBE_WINDOW {
            let probe = &self.probes[(self.next_sequence as usize + offset) % PROBE_WINDOW];

            let Some(sent) = probe.sent else { continue };

            match probe.round_trip_us {
                Some(round_trip) => {
                    decided += 1;
                    answered += 1;
                    total += round_trip as u64;

                    if let Some(before) = previous {
                        jitter += round_trip.abs_diff(before) as u64;
                        steps += 1;
                    }

                    previous = Some(round_trip);
                }
                None if now.saturating_duration_since(sent) >= PROBE_TIMEOUT => {
                    decided += 1;
                    lost += 1;
                }
                None => {}
            }
        }

        ExitMeasurement {
            exit: self.id,
            samples: decided as u16,
            loss_permille: if decided == 0 { 0 } else { (lost * 1000 / decided) as u16 },
            round_trip_us: if answered == 0 { 0 } else { (total / answered as u64) as u32 },
            jitter_us: if steps == 0 { 0 } else { (jitter / steps as u64) as u32 },
        }
    }
}

pub struct Relay {
    config: Config,
    config_path: Option<PathBuf>,
    quiet: bool,

    poll: Poll,
    socket: UdpSocket,
    address: SocketAddrV4,
    out: SendBatch,

    users: Users,
    relay_mac: HmacSha256,

    exit_index: HashMap<(u32, u64), usize>,
    exit_sessions: Vec<Option<ExitSession>>,
    exit_free: Vec<usize>,

    entry_sessions: HashMap<(u32, u64), EntrySession>,
    peers: Vec<ExitPeer>,
    last_probe: Option<Instant>,

    /// Exit: the socket pings to game servers go out on, where the system allows one, and the servers being
    /// measured because a client asked lately.
    pings: Option<UdpSocket>,
    targets: Vec<(ExitPeer, Instant)>,
    last_ping: Option<Instant>,

    stats: Arc<Stats>,
    stop: Arc<AtomicBool>,
    reload: Arc<AtomicBool>,
}

impl Relay {
    /// Opens the relay's port. Nothing is served until [`Relay::run`] is called.
    pub fn bind(config: Config) -> io::Result<Relay> {
        config.check().map_err(|error| io::Error::new(io::ErrorKind::InvalidInput, error.0))?;

        let poll = Poll::new()?;
        let mut socket = net::bind(config.listen)?;
        let address = net::local_address(&socket)?;

        poll.registry().register(&mut socket, LISTENER, Interest::READABLE)?;

        // Measuring the way to a game server is an extra: an exit that may not open a ping socket still relays.
        let pings = if config.role.is_exit() {
            net::ping_socket().and_then(|mut pings| poll.registry().register(&mut pings, PINGS, Interest::READABLE).map(|()| pings)).ok()
        } else {
            None
        };

        Ok(Relay {
            users: Users::new(config.master.clone(), config.revoked.clone(), config.limits.packets_per_second, config.limits.burst),
            relay_mac: config.master.user_key(RELAY_USER).mac(),
            peers: config.exits.iter().map(|&(id, address)| ExitPeer::new(id, address)).collect(),
            config,
            config_path: None,
            quiet: false,
            poll,
            socket,
            address,
            out: SendBatch::new(),
            exit_index: HashMap::new(),
            exit_sessions: Vec::new(),
            exit_free: Vec::new(),
            entry_sessions: HashMap::new(),
            last_probe: None,
            pings,
            targets: Vec::new(),
            last_ping: None,
            stats: Arc::new(Stats::default()),
            stop: Arc::new(AtomicBool::new(false)),
            reload: Arc::new(AtomicBool::new(false)),
        })
    }

    /// The file to read again when asked to reload.
    pub fn reload_from(mut self, path: PathBuf) -> Relay {
        self.config_path = Some(path);
        self
    }

    /// No log lines: for tests and measurements.
    pub fn quiet(mut self) -> Relay {
        self.quiet = true;
        self
    }

    pub fn handle(&self) -> Handle {
        Handle { stats: self.stats.clone(), address: self.address, stop: self.stop.clone(), reload: self.reload.clone() }
    }

    fn log(&self, message: std::fmt::Arguments<'_>) {
        if !self.quiet {
            eprintln!("{message}");
        }
    }

    /// Serves until [`Handle::stop`] is called.
    pub fn run(&mut self) -> io::Result<()> {
        let mut events = Events::with_capacity(256);
        let mut incoming = RecvBatch::new();
        let mut scratch = vec![0u8; net::BUFFER];
        let mut last_tick = Instant::now();

        while !self.stop.load(Ordering::Relaxed) {
            match self.poll.poll(&mut events, Some(POLL)) {
                Ok(()) => {}
                Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
                Err(error) => return Err(error),
            }

            let now = Instant::now();

            for event in events.iter() {
                match event.token() {
                    LISTENER => self.serve_listener(&mut incoming, now),
                    PINGS => self.serve_pings(now),
                    Token(number) => self.serve_session(number - 1, &mut scratch, now),
                }
            }

            self.flush();

            if now.saturating_duration_since(last_tick) >= TICK {
                last_tick = now;

                self.tick(now);
                self.flush();
            }
        }

        Ok(())
    }

    fn flush(&mut self) {
        let before = self.out.dropped;

        self.out.flush(&self.socket);

        self.stats.send_dropped.fetch_add(self.out.dropped - before, Ordering::Relaxed);
    }

    // ---- what arrives on the relay's port ------------------------------------------------------------------

    fn serve_listener(&mut self, incoming: &mut RecvBatch, now: Instant) {
        for _ in 0..LISTENER_BATCHES {
            let received = match incoming.receive(&self.socket) {
                Ok(0) => return,
                Ok(received) => received,
                Err(error) => {
                    self.log(format_args!("receiving failed: {error}"));

                    return;
                }
            };

            for index in 0..received {
                let (frame, from) = incoming.datagram(index);

                self.handle_frame(frame, from, now);
            }

            // Sent before more is read: nothing waits for a later batch.
            self.flush();
        }

        // Still more waiting, but the sessions' sockets get their turn first. The poll only speaks up when
        // something new arrives, so it has to be asked to speak up again for what is already there.
        let _ = self.poll.registry().reregister(&mut self.socket, LISTENER, Interest::READABLE);
    }

    fn handle_frame(&mut self, frame: &[u8], from: SocketAddrV4, now: Instant) {
        count(&self.stats.received);

        let Some(header) = proto::parse(frame) else {
            count(&self.stats.malformed);

            return;
        };

        // Before this passes, nothing is remembered and nothing is sent.
        if !self.users.authenticate(header.user, frame, now) {
            count(&self.stats.unauthenticated);

            return;
        }

        if frame.len() > UNFRAGMENTED {
            count(&self.stats.large);
        }

        let from_client = matches!(header.kind, FrameType::ClientData | FrameType::Ping | FrameType::Close | FrameType::Probe | FrameType::Info | FrameType::Measure);

        // The relays' own identity is for measuring each other and nothing else.
        if header.user == RELAY_USER && !matches!(header.kind, FrameType::Probe | FrameType::ProbeReply) {
            count(&self.stats.refused);

            return;
        }

        if from_client {
            if self.users.is_revoked(header.user) {
                return self.refuse(&header, from, RejectReason::Revoked, now);
            }

            // A frame already seen on its path is dropped before it counts towards the user's rate, so a recording
            // played back at the relay cannot use the rate up, and is not passed on to an exit either.
            if self.is_replay(&header) {
                count(&self.stats.replayed);

                return;
            }

            if !self.users.admit(header.user, now) {
                count(&self.stats.rate_limited);

                return self.notify(&header, from, RejectReason::RateLimited, now);
            }
        }

        match header.kind {
            FrameType::Probe => self.answer_probe(&header, frame, from, now),
            FrameType::Info => self.answer_info(&header, frame, from, now),

            FrameType::ClientData | FrameType::Ping | FrameType::Close => {
                // A session belongs to one exit, named by number. If that is this relay it serves the session;
                // otherwise, if it is an entry, it passes the frame on to that exit, provided it knows it.
                let for_this_relay = header.exit != 0 && header.exit == self.config.id;

                if for_this_relay && self.config.role.is_exit() {
                    self.exit_frame(&header, frame, from, now);
                } else if !for_this_relay && self.config.role.is_entry() {
                    self.entry_forward(&header, frame, from, now);
                } else {
                    self.refuse(&header, from, RejectReason::WrongRole, now);
                }
            }

            FrameType::RelayData | FrameType::Pong | FrameType::Reject => {
                if self.config.role.is_entry() {
                    self.entry_return(&header, frame, from);
                }
            }

            FrameType::ProbeReply => self.probe_answered(&header, from, now),
            FrameType::Measure => self.answer_measure(&header, frame, from, now),
            FrameType::InfoReply | FrameType::MeasureReply => {}
        }
    }

    /// Whether a session frame has already been seen, as far as this relay can tell without remembering it.
    fn is_replay(&self, header: &Header) -> bool {
        if !matches!(header.kind, FrameType::ClientData | FrameType::Ping | FrameType::Close) {
            return false;
        }

        let key = (header.user, header.session);
        let path = header.path as usize;
        let ping = header.kind == FrameType::Ping;

        if header.exit != 0 && header.exit == self.config.id && self.config.role.is_exit() {
            let Some(session) = self.exit_index.get(&key).and_then(|&index| self.exit_sessions[index].as_ref()) else { return false };

            return if ping { header.sequence <= session.paths[path].highest_ping } else { header.kind == FrameType::ClientData && session.path_windows[path].seen(header.sequence) };
        }

        let Some(session) = self.entry_sessions.get(&key) else { return false };

        if ping { header.sequence <= session.paths[path].highest_ping } else { header.kind == FrameType::ClientData && session.windows[path].seen(header.sequence) }
    }

    /// Counts a refusal and tells the user, if they have not just been told something.
    fn refuse(&mut self, request: &Header, to: SocketAddrV4, reason: RejectReason, now: Instant) {
        count(&self.stats.refused);

        self.notify(request, to, reason, now);
    }

    fn notify(&mut self, request: &Header, to: SocketAddrV4, reason: RejectReason, now: Instant) {
        if self.users.may_notify(request.user, now) {
            self.reply(FrameType::Reject, request, &[reason as u8], to, proto::unix_time());
        }
    }

    /// A short frame back to where one came from, echoing its user, session, path and number.
    fn reply(&mut self, kind: FrameType, request: &Header, payload: &[u8], to: SocketAddrV4, time: u32) {
        let Some(mac) = self.users.mac(request.user) else { return };

        let header = Header { kind, path: request.path, user: request.user, session: request.session, sequence: request.sequence, time, address: 0, port: 0, exit: request.exit };

        self.out.push(&self.socket, to, |buffer| {
            buffer[HEADER_LEN..HEADER_LEN + payload.len()].copy_from_slice(payload);

            proto::write_frame(buffer, &header, payload.len(), mac)
        });
    }

    /// Whether a question that leaves no state behind is recent enough to answer. Without this a recording of
    /// one could be played back at the relay for ever.
    fn is_current(&self, header: &Header) -> bool {
        (proto::unix_time() as i64 - header.time as i64).unsigned_abs() <= self.config.limits.max_clock_difference.as_secs()
    }

    fn answer_probe(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4, now: Instant) {
        if !self.is_current(header) {
            return self.refuse(header, from, RejectReason::ClockDifference, now);
        }

        let payload = proto::payload(frame);

        self.reply(FrameType::ProbeReply, header, &payload[..payload.len().min(MAX_ECHO)], from, proto::unix_time());
    }

    /// Tells a client what this entry has measured towards its exits. The answer is never longer than the
    /// question: a client that wants every exit pads its question to the size of the answer, so the relay can
    /// not be made to send more than it was sent.
    fn answer_info(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4, now: Instant) {
        if !self.config.role.is_entry() {
            return self.refuse(header, from, RejectReason::WrongRole, now);
        }

        if !self.is_current(header) {
            return self.refuse(header, from, RejectReason::ClockDifference, now);
        }

        let room = proto::payload(frame).len();
        let mut answer = [0u8; 1 + MAX_EXITS * INFO_RECORD];
        let mut length = 1;

        for peer in &self.peers {
            if length + INFO_RECORD > room.min(answer.len()) {
                break;
            }

            peer.measurement(now).write(&mut answer[length..length + INFO_RECORD]);

            answer[0] += 1;
            length += INFO_RECORD;
        }

        if room >= 1 {
            self.reply(FrameType::InfoReply, header, &answer[..length], from, proto::unix_time());
        }
    }

    /// Whether this exit can measure the way to game servers at all (the system let it open a ping socket).
    pub fn can_ping(&self) -> bool {
        self.pings.is_some()
    }

    /// Tells a client how far a game server is from this exit, and keeps measuring that server for as long as
    /// someone keeps asking. Only servers the exit may send game traffic to are ever pinged, and never more
    /// often than once a second each, whoever asks and however often.
    fn answer_measure(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4, now: Instant) {
        if !self.config.role.is_exit() {
            return self.refuse(header, from, RejectReason::WrongRole, now);
        }

        if !self.is_current(header) {
            return self.refuse(header, from, RejectReason::ClockDifference, now);
        }

        if !self.config.allow.contains(header.address) {
            return self.refuse(header, from, RejectReason::DestinationNotAllowed, now);
        }

        // As with every question: the answer is never longer than what was asked with.
        if proto::payload(frame).len() < MEASURE_RECORD {
            return;
        }

        let address = SocketAddrV4::new(Ipv4Addr::from(header.address), 0);

        let position = match self.targets.iter().position(|(target, _)| target.address == address) {
            Some(position) => position,
            None => {
                if self.targets.len() >= MAX_TARGETS {
                    // The one nobody has asked about for longest makes room.
                    if let Some(oldest) = (0..self.targets.len()).min_by_key(|&index| self.targets[index].1) {
                        self.targets.swap_remove(oldest);
                    }
                }

                self.targets.push((ExitPeer::new(0, address), now));
                self.targets.len() - 1
            }
        };

        self.targets[position].1 = now;

        let measured = if self.pings.is_some() { self.targets[position].0.measurement(now) } else { ExitMeasurement::default() };
        let mut record = [0u8; MEASURE_RECORD];

        record[0..2].copy_from_slice(&measured.samples.to_be_bytes());
        record[2..4].copy_from_slice(&measured.loss_permille.to_be_bytes());
        record[4..8].copy_from_slice(&measured.round_trip_us.to_be_bytes());
        record[8..12].copy_from_slice(&measured.jitter_us.to_be_bytes());

        // Like `reply`, but saying which server the figures are for: a client may ask about several.
        let Some(mac) = self.users.mac(header.user) else { return };
        let answer = Header { kind: FrameType::MeasureReply, time: proto::unix_time(), port: 0, ..*header };

        self.out.push(&self.socket, from, |buffer| {
            buffer[HEADER_LEN..HEADER_LEN + MEASURE_RECORD].copy_from_slice(&record);

            proto::write_frame(buffer, &answer, MEASURE_RECORD, mac)
        });
    }

    fn ping_targets(&mut self, now: Instant) {
        self.targets.retain(|(_, wanted)| now.saturating_duration_since(*wanted) < TARGET_KEPT);

        let Some(pings) = &self.pings else { return };

        if self.targets.is_empty() || self.last_ping.is_some_and(|last| now.saturating_duration_since(last) < PING_INTERVAL) {
            return;
        }

        self.last_ping = Some(now);

        for (target, _) in &mut self.targets {
            let sequence = target.sent(now) as u16;

            // An ICMP echo request: type 8, code 0, checksum, identifier, sequence number.
            let mut packet = [8u8, 0, 0, 0, 0x52, 0x41, 0, 0, b'r', b'a', b'm', b'-', b'p', b'i', b'n', b'g'];

            packet[6..8].copy_from_slice(&sequence.to_be_bytes());

            let sum: u32 = packet.chunks(2).map(|pair| u16::from_be_bytes([pair[0], pair[1]]) as u32).sum();
            let folded = (sum & 0xFFFF) + (sum >> 16);
            let checksum = !((folded & 0xFFFF) + (folded >> 16)) as u16;

            packet[2..4].copy_from_slice(&checksum.to_be_bytes());

            let _ = pings.send_to(&packet, SocketAddr::V4(target.address));
        }
    }

    fn serve_pings(&mut self, now: Instant) {
        let mut buffer = [0u8; 256];

        for _ in 0..SESSION_DATAGRAMS {
            let Some(pings) = &self.pings else { return };

            let (length, from) = match pings.recv_from(&mut buffer) {
                Ok((length, SocketAddr::V4(from))) => (length, from),
                Ok(_) => continue,
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => return,
                Err(error) if net::is_passing(&error) => continue,
                Err(_) => return,
            };

            // Some systems hand over the IP header as well; the echo reply follows it.
            let start = if length > 20 && buffer[0] >> 4 == 4 { (buffer[0] & 0x0F) as usize * 4 } else { 0 };

            if length < start + 8 || buffer[start] != 0 {
                continue; // not an echo reply
            }

            let sequence = u16::from_be_bytes([buffer[start + 6], buffer[start + 7]]);

            if let Some((target, _)) = self.targets.iter_mut().find(|(target, _)| target.address.ip() == from.ip()) {
                target.answered_short(sequence, now);
            }
        }
    }

    // ---- exit ----------------------------------------------------------------------------------------------

    fn exit_frame(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4, now: Instant) {
        let key = (header.user, header.session);

        let index = match self.exit_index.get(&key) {
            Some(&index) => index,
            None if header.kind == FrameType::Close => return,
            None => match self.open_exit_session(header, from, now) {
                Some(index) => index,
                None => return,
            },
        };

        let Some(session) = self.exit_sessions[index].as_mut() else { return };

        if session.closing.is_some() {
            return;
        }

        if header.kind == FrameType::Close {
            session.closing = Some(now);

            return;
        }

        let is_ping = header.kind == FrameType::Ping;

        if !is_ping && !session.path_windows[header.path as usize].accept(header.sequence) {
            count(&self.stats.replayed);

            return;
        }

        let newer = session.paths[header.path as usize].touch(is_ping, header.sequence, from, now);

        if newer {
            session.last_activity = now;
        }

        if is_ping {
            if newer {
                let opened = session.opened;
                let payload = proto::payload(frame);

                self.reply(FrameType::Pong, header, &payload[..payload.len().min(MAX_ECHO)], from, opened);
            }

            return;
        }

        if !self.config.allows(header.address, header.port) {
            count(&self.stats.refused);

            if newer {
                self.notify(header, from, RejectReason::DestinationNotAllowed, now);
            }

            return;
        }

        let payload = proto::payload(frame);

        if payload.is_empty() || payload.len() > MAX_PAYLOAD {
            return;
        }

        if !session.window.accept(header.sequence) {
            count(&self.stats.duplicates);

            return;
        }

        let destination = SocketAddrV4::new(Ipv4Addr::from(header.address), header.port);

        if !session.destinations.contains(&destination) {
            // A game client talks to a handful of servers per socket. Far more than that is not a game client.
            if session.destinations.len() == MAX_DESTINATIONS {
                session.destinations.remove(0);
            }

            session.destinations.push(destination);
        }

        match session.socket.send_to(payload, SocketAddr::V4(destination)) {
            Ok(_) => count(&self.stats.forwarded),
            Err(_) => count(&self.stats.send_dropped),
        }
    }

    fn open_exit_session(&mut self, header: &Header, from: SocketAddrV4, now: Instant) -> Option<usize> {
        if !self.is_current(header) {
            self.refuse(header, from, RejectReason::ClockDifference, now);

            return None;
        }

        let per_user = self.users.get(header.user).map_or(0, |user| user.exit_sessions);

        if self.exit_index.len() >= self.config.limits.max_sessions || per_user >= self.config.limits.max_sessions_per_user {
            self.refuse(header, from, RejectReason::RelayFull, now);

            return None;
        }

        let local = SocketAddrV4::new(self.config.source.unwrap_or(Ipv4Addr::UNSPECIFIED), 0);
        let index = self.exit_free.pop().unwrap_or(self.exit_sessions.len());

        let socket = net::bind(local).and_then(|mut socket| {
            self.poll.registry().register(&mut socket, Token(index + 1), Interest::READABLE)?;

            Ok(socket)
        });

        let socket = match socket {
            Ok(socket) => socket,
            Err(error) => {
                self.log(format_args!("no socket for a new session: {error}"));

                if index < self.exit_sessions.len() {
                    self.exit_free.push(index);
                }

                self.refuse(header, from, RejectReason::RelayFull, now);

                return None;
            }
        };

        let port = net::local_address(&socket).map_or(0, |address| address.port());

        let session = ExitSession {
            user: header.user,
            id: header.session,
            socket,
            paths: [PathSlot::new(now); MAX_PATHS],
            window: ReplayWindow::new(),
            path_windows: std::array::from_fn(|_| ReplayWindow::new()),
            return_sequence: 0,
            opened: proto::unix_time(),
            last_activity: now,
            closing: None,
            destinations: Vec::with_capacity(MAX_DESTINATIONS),
        };

        if index == self.exit_sessions.len() {
            self.exit_sessions.push(Some(session));
        } else {
            self.exit_sessions[index] = Some(session);
        }

        self.exit_index.insert((header.user, header.session), index);

        if let Some(user) = self.users.get(header.user) {
            user.exit_sessions += 1;
        }

        count(&self.stats.exit_sessions_opened);

        self.stats.exit_sessions.store(self.exit_index.len() as u64, Ordering::Relaxed);

        self.log(format_args!("session {:08x} of user {} opened from {from}; its game traffic leaves from port {port}", header.session >> 32, header.user));

        Some(index)
    }

    /// What a game server sent to a session's socket: back to the client, once over every live path.
    fn serve_session(&mut self, index: usize, scratch: &mut [u8], now: Instant) {
        for _ in 0..SESSION_DATAGRAMS {
            let Some(session) = self.exit_sessions.get_mut(index).and_then(Option::as_mut) else { return };

            // One byte more than the largest payload, so that one that is too large is seen to be.
            let (length, from) = match session.socket.recv_from(&mut scratch[HEADER_LEN..HEADER_LEN + MAX_PAYLOAD + 1]) {
                Ok((length, SocketAddr::V4(from))) => (length, from),
                Ok(_) => continue,
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => return,
                Err(error) if net::is_passing(&error) => continue,
                Err(_) => return,
            };

            if session.closing.is_some() || length == 0 {
                continue;
            }

            if length > MAX_PAYLOAD {
                count(&self.stats.large);

                continue;
            }

            if !session.destinations.contains(&from) {
                count(&self.stats.unsolicited);

                continue;
            }

            let Some(mac) = self.users.mac(session.user) else { continue };

            session.return_sequence = session.return_sequence.wrapping_add(1);

            let mut header = Header::new(FrameType::RelayData, session.user, session.id);

            header.sequence = session.return_sequence;
            header.time = session.opened;
            header.address = u32::from(*from.ip());
            header.port = from.port();

            if HEADER_LEN + length + proto::TAG_LEN > UNFRAGMENTED {
                count(&self.stats.large);
            }

            let payload = &scratch[HEADER_LEN..HEADER_LEN + length];
            let mut sent = false;

            for path in 0..MAX_PATHS {
                let Some(to) = session.paths[path].live(now, self.config.limits.path_timeout) else { continue };

                // The path's number is part of what the tag covers, so each copy is sealed on its own.
                header.path = path as u8;

                self.out.push(&self.socket, to, |buffer| {
                    buffer[HEADER_LEN..HEADER_LEN + length].copy_from_slice(payload);

                    proto::write_frame(buffer, &header, length, mac)
                });

                sent = true;
            }

            if sent {
                count(&self.stats.returned);
            }
        }

        // As in `serve_listener`: more is waiting and the poll has to be asked to say so again.
        if let Some(session) = self.exit_sessions.get_mut(index).and_then(Option::as_mut) {
            let _ = self.poll.registry().reregister(&mut session.socket, Token(index + 1), Interest::READABLE);
        }
    }

    fn close_exit_session(&mut self, index: usize, why: &str) {
        let Some(mut session) = self.exit_sessions[index].take() else { return };

        let _ = self.poll.registry().deregister(&mut session.socket);

        self.exit_index.remove(&(session.user, session.id));
        self.exit_free.push(index);

        if let Some(user) = self.users.get(session.user) {
            user.exit_sessions = user.exit_sessions.saturating_sub(1);
        }

        self.stats.exit_sessions.store(self.exit_index.len() as u64, Ordering::Relaxed);

        self.log(format_args!("session {:08x} of user {} closed: {why}", session.id >> 32, session.user));
    }

    // ---- entry ---------------------------------------------------------------------------------------------

    /// A client's frame, on its way to the exit it names.
    fn entry_forward(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4, now: Instant) {
        // An entry forwards to the exits it was set up with and nowhere else. A frame cannot even name another
        // destination: it carries the exit's number, and the address comes from this relay's own configuration.
        let Some(exit_address) = self.peers.iter().find(|peer| peer.id == header.exit).map(|peer| peer.address) else {
            return self.refuse(header, from, RejectReason::ExitNotAllowed, now);
        };

        let exit = header.exit;

        let key = (header.user, header.session);

        if !self.entry_sessions.contains_key(&key) {
            if header.kind == FrameType::Close {
                return;
            }

            if !self.is_current(header) {
                return self.refuse(header, from, RejectReason::ClockDifference, now);
            }

            let per_user = self.users.get(header.user).map_or(0, |user| user.entry_sessions);

            if self.entry_sessions.len() >= self.config.limits.max_sessions || per_user >= self.config.limits.max_sessions_per_user {
                return self.refuse(header, from, RejectReason::RelayFull, now);
            }

            self.entry_sessions.insert(key, EntrySession { exit, exit_address, paths: [PathSlot::new(now); MAX_PATHS], windows: std::array::from_fn(|_| ReplayWindow::new()), last_activity: now, closing: None });

            if let Some(user) = self.users.get(header.user) {
                user.entry_sessions += 1;
            }

            count(&self.stats.entry_sessions_opened);

            self.stats.entry_sessions.store(self.entry_sessions.len() as u64, Ordering::Relaxed);
        }

        let Some(session) = self.entry_sessions.get_mut(&key) else { return };

        // A session keeps the exit it started with. Changing it would change the address the game server sees,
        // which ends the game; a frame that asks for it is a mistake or a trick.
        if session.exit != exit {
            count(&self.stats.refused);

            return;
        }

        if session.closing.is_some() {
            return;
        }

        let is_ping = header.kind == FrameType::Ping;

        // Each frame is passed on once per path: an older ping or a data number seen before is a copy.
        if header.kind == FrameType::ClientData && !session.windows[header.path as usize].accept(header.sequence) {
            count(&self.stats.replayed);

            return;
        }

        if session.paths[header.path as usize].touch(is_ping, header.sequence, from, now) {
            session.last_activity = now;
        } else if is_ping {
            count(&self.stats.replayed);

            return;
        }

        if header.kind == FrameType::Close {
            session.closing = Some(now);
        }

        // Sent to where the session's exit was when the session began, even if the configuration has changed since.
        let exit_address = session.exit_address;

        // Unchanged: the tag the client made is the one the exit checks.
        self.out.push(&self.socket, exit_address, |buffer| {
            buffer[..frame.len()].copy_from_slice(frame);

            frame.len()
        });

        count(&self.stats.relayed_up);
    }

    /// An exit's frame, on its way back to the client.
    fn entry_return(&mut self, header: &Header, frame: &[u8], from: SocketAddrV4) {
        let Some(session) = self.entry_sessions.get(&(header.user, header.session)) else { return };

        // Only the session's own exit speaks for it.
        if session.exit_address != from {
            count(&self.stats.refused);

            return;
        }

        let Some(to) = session.paths[header.path as usize].address else { return };

        self.out.push(&self.socket, to, |buffer| {
            buffer[..frame.len()].copy_from_slice(frame);

            frame.len()
        });

        count(&self.stats.relayed_down);
    }

    fn probe_exits(&mut self, now: Instant) {
        if self.peers.is_empty() || self.last_probe.is_some_and(|last| now.saturating_duration_since(last) < self.config.probe_interval) {
            return;
        }

        self.last_probe = Some(now);

        for peer in &mut self.peers {
            let mut header = Header::new(FrameType::Probe, RELAY_USER, 0);

            header.sequence = peer.sent(now);
            header.time = proto::unix_time();

            let mac = &self.relay_mac;

            self.out.push(&self.socket, peer.address, |buffer| proto::write_frame(buffer, &header, 0, mac));
        }
    }

    fn probe_answered(&mut self, header: &Header, from: SocketAddrV4, now: Instant) {
        if header.user != RELAY_USER {
            return;
        }

        if let Some(peer) = self.peers.iter_mut().find(|peer| peer.address == from) {
            peer.answered(header.sequence, now);
        }
    }

    // ---- housekeeping --------------------------------------------------------------------------------------

    fn tick(&mut self, now: Instant) {
        if self.reload.swap(false, Ordering::Relaxed) {
            self.reload_config();
        }

        let idle = self.config.limits.idle_timeout;

        for index in 0..self.exit_sessions.len() {
            let Some(session) = &self.exit_sessions[index] else { continue };

            if session.closing.is_some_and(|since| now.saturating_duration_since(since) >= CLOSING_LINGER) {
                self.close_exit_session(index, "closed by its client");
            } else if session.closing.is_none() && now.saturating_duration_since(session.last_activity) >= idle {
                self.close_exit_session(index, "idle");
            }
        }

        let users = &mut self.users;

        self.entry_sessions.retain(|&(user, _), session| {
            let keep = match session.closing {
                Some(since) => now.saturating_duration_since(since) < CLOSING_LINGER,
                None => now.saturating_duration_since(session.last_activity) < idle,
            };

            if !keep {
                if let Some(user) = users.get(user) {
                    user.entry_sessions = user.entry_sessions.saturating_sub(1);
                }
            }

            keep
        });

        self.stats.entry_sessions.store(self.entry_sessions.len() as u64, Ordering::Relaxed);

        if self.config.role.is_entry() {
            self.probe_exits(now);
        }

        self.ping_targets(now);
    }

    /// Takes over what can change while sessions are running: who is revoked, the limits, where an exit may
    /// send, which exits an entry serves. The port and the role need a restart, which ends every session.
    fn reload_config(&mut self) {
        let Some(path) = self.config_path.clone() else { return };

        let fresh = match Config::load(&path) {
            Ok(fresh) => fresh,
            Err(error) => {
                self.log(format_args!("configuration not reloaded, the old one stays in force: {error}"));

                return;
            }
        };

        if fresh.role != self.config.role || fresh.listen != self.config.listen || fresh.master.export() != self.config.master.export() {
            self.log(format_args!("the role, the listening address and the master key only change with a restart; the rest was reloaded"));
        }

        self.users.configure(fresh.revoked.clone(), fresh.limits.packets_per_second, fresh.limits.burst);

        // Measurements of exits that stay are kept.
        let mut peers = Vec::with_capacity(fresh.exits.len());

        for &(id, address) in &fresh.exits {
            match self.peers.iter().position(|peer| peer.id == id && peer.address == address) {
                Some(position) => peers.push(self.peers.swap_remove(position)),
                None => peers.push(ExitPeer::new(id, address)),
            }
        }

        self.peers = peers;

        self.config.revoked = fresh.revoked;
        self.config.limits = fresh.limits;
        self.config.allow = fresh.allow;
        self.config.first_port = fresh.first_port;
        self.config.last_port = fresh.last_port;
        self.config.exits = fresh.exits;
        self.config.probe_interval = fresh.probe_interval;

        self.log(format_args!("configuration reloaded: {}", self.config.summary()));
    }
}
