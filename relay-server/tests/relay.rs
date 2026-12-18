//! The relay as a whole, on the loopback interface: real sockets, a real relay thread, a "game server" that
//! echoes. Each test starts what it needs and stops it again.

use std::net::{Ipv4Addr, SocketAddrV4, UdpSocket};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use ram_relayd::client::{self, Client, EchoServer, Frame};
use ram_relayd::config::{Allowlist, Config, Role};
use ram_relayd::proto::{self, FrameType, Header, MasterKey, OVERHEAD, RejectReason};
use ram_relayd::relay::{ExitMeasurement, Handle, INFO_RECORD, Relay, Snapshot};

const WAIT: Duration = Duration::from_secs(3);
const BRIEF: Duration = Duration::from_millis(200);

struct Running {
    handle: Handle,
    thread: Option<JoinHandle<()>>,
}

impl Running {
    fn address(&self) -> SocketAddrV4 {
        self.handle.address
    }

    fn stats(&self) -> Snapshot {
        self.handle.stats.snapshot()
    }
}

impl Drop for Running {
    fn drop(&mut self) {
        self.handle.stop();

        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

/// A relay on loopback that may send game traffic to loopback, which is where the tests' game server is.
/// An exit is number 1, which is also the exit the test client asks for unless told otherwise.
fn local(role: Role, master: &MasterKey) -> Config {
    numbered(role, if role == Role::Entry { 0 } else { 1 }, master)
}

fn numbered(role: Role, id: u16, master: &MasterKey) -> Config {
    let mut config = Config::new(role, id, SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0), master.clone());

    config.allow = Allowlist::parse("127.0.0.0/8").unwrap();
    config.first_port = 1;
    config.probe_interval = Duration::from_millis(100);

    config
}

fn start(config: Config) -> Running {
    let mut relay = Relay::bind(config).expect("the relay could not be started").quiet();
    let handle = relay.handle();
    let thread = std::thread::spawn(move || relay.run().expect("the relay failed"));

    Running { handle, thread: Some(thread) }
}

fn until(what: &str, mut condition: impl FnMut() -> bool) {
    let deadline = Instant::now() + Duration::from_secs(8);

    while !condition() {
        assert!(Instant::now() < deadline, "timed out waiting for: {what}");

        std::thread::sleep(Duration::from_millis(5));
    }
}

fn expect(client: &Client, path: usize) -> (Header, Vec<u8>) {
    client.receive(path, WAIT).unwrap().unwrap_or_else(|| panic!("nothing arrived on path {path}"))
}

fn silent(client: &Client, path: usize) {
    if let Some((header, _)) = client.receive(path, BRIEF).unwrap() {
        panic!("a {:?} frame arrived on path {path}, where nothing should", header.kind);
    }
}

fn reject_reason(payload: &[u8]) -> RejectReason {
    RejectReason::from_u8(payload[0])
}

// ---- exit ------------------------------------------------------------------------------------------------------

#[test]
fn two_copies_reach_the_game_server_once_and_the_answer_comes_back_on_both_paths() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 2).unwrap();

    client.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();
    client.send(exit.address(), &Frame::data(1, 1, server.address, b"hello")).unwrap();

    let (first, first_payload) = expect(&client, 0);
    let (second, second_payload) = expect(&client, 1);

    assert_eq!(first.kind, FrameType::RelayData);
    assert_eq!((first_payload.as_slice(), second_payload.as_slice()), (&b"hello"[..], &b"hello"[..]));

    // The same packet on both paths: same number, same session, from the game server's address.
    assert_eq!(first.sequence, second.sequence);
    assert_eq!((first.user, first.session), (7, client.session));
    assert_eq!((first.address, first.port), (u32::from(*server.address.ip()), server.address.port()));
    assert_eq!((first.path, second.path), (0, 1));

    until("the second copy to be counted as a duplicate", || exit.stats().duplicates == 1);

    let stats = exit.stats();

    assert_eq!(server.received(), 1);
    assert_eq!((stats.forwarded, stats.returned, stats.exit_sessions, stats.exit_sessions_opened), (1, 1, 1, 1));
}

#[test]
fn a_packet_that_only_makes_it_on_one_path_is_forwarded_all_the_same() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 2).unwrap();

    // Between them the paths lose every packet once; alone, either would lose half.
    for sequence in 1..=40u32 {
        let path = (sequence % 2) as u8;

        client.send(exit.address(), &Frame::data(path, sequence, server.address, &sequence.to_be_bytes())).unwrap();
    }

    // Both paths are known to the exit after the first two packets, so every answer comes on both.
    let answers: Vec<u32> = (0..40).map(|_| u32::from_be_bytes(expect(&client, 0).1.try_into().unwrap())).collect();

    assert_eq!(answers, (1..=40).collect::<Vec<u32>>());
    assert_eq!(server.received(), 40);
    assert_eq!(exit.stats().duplicates, 0);
}

#[test]
fn every_session_leaves_from_a_port_of_its_own_and_keeps_it() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let a = Client::new(&master.token(7), 2).unwrap();
    let b = Client::new(&master.token(7), 1).unwrap();

    a.send(exit.address(), &Frame::data(0, 1, server.address, b"a1")).unwrap();
    expect(&a, 0);

    b.send(exit.address(), &Frame::data(0, 1, server.address, b"b1")).unwrap();
    expect(&b, 0);

    a.send(exit.address(), &Frame::data(1, 2, server.address, b"a2")).unwrap();
    expect(&a, 0);

    until("all three packets to arrive", || server.received() == 3);

    let senders = server.senders();

    assert_eq!(senders[0], senders[2]); // session a, whichever path its packets took
    assert_ne!(senders[0], senders[1]); // session b
    assert_ne!(senders[0].port(), exit.address().port());
    assert_eq!(exit.stats().exit_sessions, 2);
}

#[test]
fn without_a_valid_tag_there_is_no_answer_and_nothing_is_opened() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let genuine = Client::new(&master.token(7), 1).unwrap();
    let stranger = Client::new(&MasterKey::generate().token(7), 1).unwrap();

    stranger.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();
    stranger.send(exit.address(), &Frame::new(FrameType::Ping, 0, 1)).unwrap();
    stranger.send(exit.address(), &Frame::new(FrameType::Probe, 0, 1)).unwrap();

    // A genuine frame with one bit changed on the way.
    let mut altered = genuine.build(&Frame::data(0, 1, server.address, b"hello"));

    altered[40] ^= 1;

    genuine.send_raw(0, exit.address(), &altered).unwrap();

    // And things that are not frames at all.
    genuine.send_raw(0, exit.address(), &[1, 2, 3]).unwrap();
    genuine.send_raw(0, exit.address(), &[0u8; 300]).unwrap();

    until("everything to be counted", || {
        let stats = exit.stats();

        stats.unauthenticated == 4 && stats.malformed == 2
    });

    silent(&stranger, 0);
    silent(&genuine, 0);

    assert_eq!(exit.stats().exit_sessions_opened, 0);
    assert_eq!(server.received(), 0);
}

#[test]
fn one_users_token_cannot_touch_another_users_session() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let victim = Client::new(&master.token(7), 1).unwrap();
    let mut intruder = Client::new(&master.token(8), 1).unwrap();

    victim.send(exit.address(), &Frame::data(0, 1, server.address, b"mine")).unwrap();
    expect(&victim, 0);

    // The intruder has seen the victim's session number on the wire and uses it with a token of their own.
    intruder.session = victim.session;
    intruder.send(exit.address(), &Frame::data(0, 2, server.address, b"theirs")).unwrap();

    assert_eq!(expect(&intruder, 0).1, b"theirs");

    // It became a session of the intruder's own: another port towards the server, and the victim's path untouched.
    victim.send(exit.address(), &Frame::data(0, 2, server.address, b"still mine")).unwrap();

    assert_eq!(expect(&victim, 0).1, b"still mine");
    silent(&intruder, 0);

    let senders = server.senders();

    assert_eq!(senders[0], senders[2]);
    assert_ne!(senders[0], senders[1]);
    assert_eq!(exit.stats().exit_sessions, 2);
}

#[test]
fn a_clock_far_off_or_a_recording_of_old_traffic_opens_nothing() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 1).unwrap();

    // To the relay these are the same thing: a frame whose time is an hour ago.
    client.send(exit.address(), &Frame::data(0, 1, server.address, b"from the past").at_time(proto::unix_time() - 3600)).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!(header.kind, FrameType::Reject);
    assert_eq!(reject_reason(&payload), RejectReason::ClockDifference);
    assert!((header.time as i64 - proto::unix_time() as i64).abs() <= 5); // the relay's own clock, to compare with

    // The same goes for the questions that leave no state behind.
    std::thread::sleep(Duration::from_millis(1100));
    client.send(exit.address(), &Frame::new(FrameType::Probe, 0, 2).at_time(proto::unix_time() + 3600)).unwrap();

    assert_eq!(expect(&client, 0).0.kind, FrameType::Reject);
    assert_eq!(exit.stats().exit_sessions_opened, 0);
    assert_eq!(server.received(), 0);
}

#[test]
fn an_exit_sends_game_traffic_only_where_its_allowlist_says() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    // As deployed: Roblox's networks and the game port range, nothing else.
    config.allow = Allowlist::parse("128.116.0.0/17\n141.193.3.0/24").unwrap();
    config.first_port = 49152;

    let exit = start(config);
    let client = Client::new(&master.token(7), 1).unwrap();

    let refused: [SocketAddrV4; 6] = [
        SocketAddrV4::new(*server.address.ip(), 55000),          // the relay's own machine
        "10.0.0.5:55000".parse().unwrap(),                       // its private network
        "169.254.169.254:55000".parse().unwrap(),                // where cloud metadata services live
        "8.8.8.8:55000".parse().unwrap(),                        // the rest of the internet
        "128.116.1.2:443".parse().unwrap(),                      // Roblox, but not a game port
        "128.116.128.1:55000".parse().unwrap(),                  // just outside the range
    ];

    for (number, destination) in refused.iter().enumerate() {
        client.send(exit.address(), &Frame::data(0, number as u32 + 1, *destination, b"hello")).unwrap();
    }

    until("every one of them to be refused", || exit.stats().refused == refused.len() as u64);

    // The client is told why, once: a refusal is not sent for every packet.
    let (header, payload) = expect(&client, 0);

    assert_eq!(header.kind, FrameType::Reject);
    assert_eq!(reject_reason(&payload), RejectReason::DestinationNotAllowed);
    silent(&client, 0);

    assert_eq!(exit.stats().forwarded, 0);
    assert_eq!(server.received(), 0);

    // An allowed destination is forwarded to (nothing answers from there; what matters is that it left).
    client.send(exit.address(), &Frame::data(0, 100, "128.116.1.2:55000".parse().unwrap(), b"hello")).unwrap();

    until("the allowed packet to be forwarded", || exit.stats().forwarded == 1);

    assert_eq!(exit.stats().refused, refused.len() as u64);
}

#[test]
fn old_traffic_played_back_from_elsewhere_does_not_pull_a_path_over_to_that_address() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 1).unwrap();
    let attacker = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();

    let recorded = client.send(exit.address(), &Frame::data(0, 1, server.address, b"one")).unwrap();

    assert_eq!(expect(&client, 0).1, b"one");

    client.send(exit.address(), &Frame::data(0, 2, server.address, b"two")).unwrap();

    assert_eq!(expect(&client, 0).1, b"two");

    // The attacker sends the recording from its own address, hoping the exit now thinks the path is there.
    attacker.send_to(&recorded, exit.address()).unwrap();

    client.send(exit.address(), &Frame::data(0, 3, server.address, b"three")).unwrap();

    assert_eq!(expect(&client, 0).1, b"three");

    attacker.set_read_timeout(Some(BRIEF)).unwrap();

    assert!(attacker.recv_from(&mut [0u8; 2048]).is_err(), "the attacker received the client's traffic");
    assert_eq!(server.received(), 3); // and the recording was not forwarded a second time
}

#[test]
fn a_path_whose_address_changes_is_followed() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let mut client = Client::new(&master.token(7), 1).unwrap();

    client.send(exit.address(), &Frame::data(0, 1, server.address, b"one")).unwrap();

    assert_eq!(expect(&client, 0).1, b"one");

    // A home router handing the connection a new port, or a phone moving between cells.
    let old = client.move_path(0).unwrap();

    client.send(exit.address(), &Frame::data(0, 2, server.address, b"two")).unwrap();

    assert_eq!(expect(&client, 0).1, b"two");

    old.set_read_timeout(Some(BRIEF)).unwrap();

    assert!(old.recv_from(&mut [0u8; 2048]).is_err());
}

#[test]
fn a_path_that_has_gone_silent_gets_no_copies_until_it_is_heard_again() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.limits.path_timeout = Duration::from_millis(300);

    let exit = start(config);
    let client = Client::new(&master.token(7), 2).unwrap();

    client.send(exit.address(), &Frame::new(FrameType::Ping, 0, 1)).unwrap();
    client.send(exit.address(), &Frame::new(FrameType::Ping, 1, 1)).unwrap();

    assert_eq!(expect(&client, 0).0.kind, FrameType::Pong);
    assert_eq!(expect(&client, 1).0.kind, FrameType::Pong);

    std::thread::sleep(Duration::from_millis(500));

    // Only the first path speaks again.
    client.send(exit.address(), &Frame::data(0, 1, server.address, b"after the silence")).unwrap();

    assert_eq!(expect(&client, 0).1, b"after the silence");
    silent(&client, 1);

    client.send(exit.address(), &Frame::new(FrameType::Ping, 1, 2)).unwrap();

    assert_eq!(expect(&client, 1).0.kind, FrameType::Pong);

    client.send(exit.address(), &Frame::data(0, 2, server.address, b"both again")).unwrap();

    assert_eq!(expect(&client, 0).1, b"both again");
    assert_eq!(expect(&client, 1).1, b"both again");
}

#[test]
fn a_ping_is_answered_once_with_what_it_carried() {
    let master = MasterKey::generate();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 2).unwrap();

    let recorded = client.send(exit.address(), &Frame::new(FrameType::Ping, 1, 1).carrying(b"12345678")).unwrap();
    let (pong, payload) = expect(&client, 1);

    assert_eq!(pong.kind, FrameType::Pong);
    assert_eq!(payload, b"12345678");
    assert_eq!((pong.sequence, pong.path), (1, 1));
    assert!((pong.time as i64 - proto::unix_time() as i64).abs() <= 5); // when the session was opened: just now

    // The same ping again is a recording, not a ping.
    client.send_raw(1, exit.address(), &recorded).unwrap();
    silent(&client, 1);
}

#[test]
fn a_full_relay_and_a_user_at_their_limit_are_told_so() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.limits.max_sessions = 2;
    config.limits.max_sessions_per_user = 1;

    let exit = start(config);
    let open = |user: u32| {
        let client = Client::new(&master.token(user), 1).unwrap();

        client.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

        let (header, payload) = expect(&client, 0);

        (header.kind, payload)
    };

    assert_eq!(open(7).0, FrameType::RelayData);

    // User 7 already has the one session a user may have.
    let (kind, payload) = open(7);

    assert_eq!((kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::RelayFull));

    // Another user still fits, and then the relay itself is full.
    assert_eq!(open(8).0, FrameType::RelayData);

    let (kind, payload) = open(9);

    assert_eq!((kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::RelayFull));
    assert_eq!(server.received(), 2);
}

#[test]
fn a_session_ends_when_its_client_says_so_or_falls_silent() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.limits.idle_timeout = Duration::from_millis(600);

    let exit = start(config);
    let polite = Client::new(&master.token(7), 2).unwrap();
    let quiet = Client::new(&master.token(7), 1).unwrap();

    polite.send(exit.address(), &Frame::data(0, 1, server.address, b"polite")).unwrap();
    quiet.send(exit.address(), &Frame::data(0, 1, server.address, b"quiet")).unwrap();

    expect(&polite, 0);
    expect(&quiet, 0);

    assert_eq!(exit.stats().exit_sessions, 2);

    polite.send(exit.address(), &Frame::new(FrameType::Close, 0, 0)).unwrap();

    // A copy of the client's last packet arriving after its goodbye, over the slower path, starts nothing new.
    polite.send(exit.address(), &Frame::data(1, 1, server.address, b"polite")).unwrap();
    polite.send(exit.address(), &Frame::data(1, 2, server.address, b"late")).unwrap();

    until("the quiet session to be closed as idle", || exit.stats().exit_sessions <= 1);
    until("both sessions to be gone", || exit.stats().exit_sessions == 0);

    assert_eq!(exit.stats().exit_sessions_opened, 2);
    assert_eq!(server.received(), 2);
}

#[test]
fn only_servers_a_session_has_sent_to_can_answer_through_it() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 1).unwrap();
    let stranger = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();

    client.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    assert_eq!(expect(&client, 0).1, b"hello");

    // The session's port at the exit, as the game server saw it.
    stranger.send_to(b"unsolicited", server.senders()[0]).unwrap();

    until("the stranger's datagram to be turned away", || exit.stats().unsolicited == 1);

    silent(&client, 0);
}

#[test]
fn a_recording_played_back_at_an_exit_does_not_use_up_its_users_rate() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.limits.packets_per_second = 50;
    config.limits.burst = 20;

    let exit = start(config);
    let client = Client::new(&master.token(7), 1).unwrap();

    let recorded = client.send(exit.address(), &Frame::data(0, 1, server.address, b"once")).unwrap();

    assert_eq!(expect(&client, 0).1, b"once");

    // Someone on the way plays the frame back, many times over.
    for _ in 0..200 {
        client.send_raw(0, exit.address(), &recorded).unwrap();
    }

    until("the copies to be dropped as replays", || exit.stats().replayed == 200);

    // The user's own traffic still has its whole rate.
    for sequence in 2..=11u32 {
        client.send(exit.address(), &Frame::data(0, sequence, server.address, b"fresh")).unwrap();
    }

    until("the fresh packets to be forwarded", || exit.stats().forwarded == 11);

    assert_eq!(exit.stats().rate_limited, 0);
    assert_eq!(server.received(), 11);
}

#[test]
fn an_entry_passes_each_frame_on_once_per_path_and_drops_copies_played_back() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    let recorded = client.send(entry.address(), &Frame::data(0, 1, server.address, b"once")).unwrap();

    assert_eq!(expect(&client, 0).1, b"once");

    for _ in 0..50 {
        client.send_raw(0, entry.address(), &recorded).unwrap();
    }

    until("the copies to be dropped at the entry", || entry.stats().replayed == 50);

    assert_eq!(entry.stats().relayed_up, 1);
    assert_eq!(exit.stats().received, 1);
}

#[test]
fn a_user_sending_too_fast_is_slowed_and_told() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.limits.packets_per_second = 50;
    config.limits.burst = 20;

    let exit = start(config);
    let greedy = Client::new(&master.token(7), 1).unwrap();
    let modest = Client::new(&master.token(8), 1).unwrap();

    for sequence in 1..=200u32 {
        greedy.send(exit.address(), &Frame::data(0, sequence, server.address, b"flood")).unwrap();
    }

    until("the flood to be dealt with", || {
        let stats = exit.stats();

        stats.forwarded + stats.rate_limited == 200
    });

    let stats = exit.stats();

    // The burst and whatever trickled back while the flood was being read; nowhere near all of it.
    assert!(stats.forwarded >= 20 && stats.forwarded <= 40, "{} of 200 were forwarded", stats.forwarded);

    // Another user is not affected by the first one's flood.
    modest.send(exit.address(), &Frame::data(0, 1, server.address, b"modest")).unwrap();

    assert_eq!(expect(&modest, 0).1, b"modest");

    // The greedy one gets answers to what was let through and, among them, one refusal that says why.
    let mut reasons = Vec::new();

    while let Some((header, payload)) = greedy.receive(0, BRIEF).unwrap() {
        if header.kind == FrameType::Reject {
            reasons.push(reject_reason(&payload));
        }
    }

    assert_eq!(reasons, vec![RejectReason::RateLimited]);
}

#[test]
fn a_withdrawn_token_stops_working() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let mut config = local(Role::Exit, &master);

    config.revoked.insert(7);

    let exit = start(config);
    let revoked = Client::new(&master.token(7), 1).unwrap();
    let other = Client::new(&master.token(8), 1).unwrap();

    revoked.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    let (header, payload) = expect(&revoked, 0);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::Revoked));

    other.send(exit.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    assert_eq!(expect(&other, 0).0.kind, FrameType::RelayData);
    assert_eq!(server.received(), 1);
}

#[test]
fn a_probe_measures_one_hop_and_leaves_nothing_behind() {
    let master = MasterKey::generate();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 1).unwrap();

    client.send(exit.address(), &Frame::new(FrameType::Probe, 0, 9).carrying(b"when I sent it")).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!((header.kind, header.sequence), (FrameType::ProbeReply, 9));
    assert_eq!(payload, b"when I sent it");
    assert_eq!(exit.stats().exit_sessions_opened, 0);
}

#[test]
fn nobody_can_use_the_relays_own_identity_to_send_game_traffic() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));

    // Only someone holding the master key could even make this frame; it is refused all the same.
    let mut insider = Client::new(&master.token(7), 1).unwrap();

    insider.user = proto::RELAY_USER;

    let mac = master.user_key(proto::RELAY_USER).mac();
    let mut frame = vec![0u8; OVERHEAD + 5];
    let mut header = Header::new(FrameType::ClientData, proto::RELAY_USER, 1);

    header.sequence = 1;
    header.time = proto::unix_time();
    header.address = u32::from(*server.address.ip());
    header.port = server.address.port();

    frame[proto::HEADER_LEN..proto::HEADER_LEN + 5].copy_from_slice(b"hello");
    proto::write_frame(&mut frame, &header, 5, &mac);

    insider.send_raw(0, exit.address(), &frame).unwrap();

    until("the frame to be refused", || exit.stats().refused == 1);

    assert_eq!(server.received(), 0);
}

// ---- entry -----------------------------------------------------------------------------------------------------

fn entry_for(master: &MasterKey, exits: &[(u16, SocketAddrV4)]) -> Config {
    let mut config = local(Role::Entry, master);

    config.exits = exits.to_vec();

    config
}

#[test]
fn a_packet_crosses_two_hops_and_its_answer_comes_back_the_same_way() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    client.send(entry.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!(header.kind, FrameType::RelayData);
    assert_eq!(payload, b"hello");
    assert_eq!((header.address, header.port), (u32::from(*server.address.ip()), server.address.port()));

    // The game server saw the exit's session port: not the client, not the entry, not the exit's own port.
    let seen = server.senders()[0];

    assert!(seen != client.address(0) && seen != entry.address() && seen != exit.address());

    let (entry_stats, exit_stats) = (entry.stats(), exit.stats());

    assert_eq!((entry_stats.relayed_up, entry_stats.relayed_down, entry_stats.entry_sessions), (1, 1, 1));
    assert_eq!((exit_stats.forwarded, exit_stats.returned), (1, 1));
    assert_eq!(entry_stats.forwarded, 0); // an entry never sends game traffic anywhere itself
}

#[test]
fn copies_sent_through_two_entries_meet_at_the_exit_as_one_packet() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let near = start(entry_for(&master, &[(1, exit.address())]));
    let far = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 2).unwrap();

    for sequence in 1..=20u32 {
        let payload = sequence.to_be_bytes();

        client.send(near.address(), &Frame::data(0, sequence, server.address, &payload)).unwrap();
        client.send(far.address(), &Frame::data(1, sequence, server.address, &payload)).unwrap();
    }

    // Every answer arrives over both entries.
    let over_near: Vec<u32> = (0..20).map(|_| expect(&client, 0).0.sequence).collect();
    let over_far: Vec<u32> = (0..20).map(|_| expect(&client, 1).0.sequence).collect();

    assert_eq!(over_near, (1..=20).collect::<Vec<u32>>());
    assert_eq!(over_far, (1..=20).collect::<Vec<u32>>());

    until("the duplicates to be counted", || exit.stats().duplicates == 20);

    assert_eq!(server.received(), 20);
    assert_eq!(server.senders().iter().collect::<std::collections::HashSet<_>>().len(), 1); // one client, as far as the server can tell
    assert_eq!((near.stats().relayed_up, far.stats().relayed_up), (20, 20));
}

#[test]
fn an_entry_forwards_to_its_own_exits_and_nowhere_else() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    // A frame has no way of naming an address to forward to, only an exit's number, and the entry knows one exit.
    client.send(entry.address(), &Frame::data(0, 1, server.address, b"hello").for_exit(99)).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::ExitNotAllowed));
    assert_eq!(entry.stats().relayed_up, 0);

    // Nor does it pass on anything that is not genuine, even to a real exit.
    let stranger = Client::new(&MasterKey::generate().token(7), 1).unwrap();

    stranger.send(entry.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    until("the stranger's frame to be counted", || entry.stats().unauthenticated == 1);

    assert_eq!(entry.stats().relayed_up, 0);
    assert_eq!(exit.stats().received, 0);
}

#[test]
fn a_session_keeps_the_exit_it_started_with() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let first = start(numbered(Role::Exit, 1, &master));
    let second = start(numbered(Role::Exit, 2, &master));
    let entry = start(entry_for(&master, &[(1, first.address()), (2, second.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    client.send(entry.address(), &Frame::data(0, 1, server.address, b"one")).unwrap();

    assert_eq!(expect(&client, 0).1, b"one");

    // The same session, now naming the other exit: the game server would see a new address and end the game.
    client.send(entry.address(), &Frame::data(0, 2, server.address, b"two").for_exit(2)).unwrap();

    until("the frame to be refused", || entry.stats().refused == 1);

    silent(&client, 0);

    assert_eq!(second.stats().received, 0);
    assert_eq!(server.received(), 1);

    // It carries on with the exit it has.
    client.send(entry.address(), &Frame::data(0, 3, server.address, b"three")).unwrap();

    assert_eq!(expect(&client, 0).1, b"three");
}

#[test]
fn only_a_sessions_own_exit_can_send_to_its_client_through_the_entry() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    client.send(entry.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    assert_eq!(expect(&client, 0).1, b"hello");

    // Someone who has the user's own token, sending from an address that is not the session's exit.
    let impostor = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
    let mut forged = vec![0u8; OVERHEAD + 6];
    let mut header = Header::new(FrameType::RelayData, 7, client.session);

    header.sequence = 99;
    header.time = proto::unix_time();

    forged[proto::HEADER_LEN..proto::HEADER_LEN + 6].copy_from_slice(b"forged");
    proto::write_frame(&mut forged, &header, 6, &master.user_key(7).mac());

    impostor.send_to(&forged, entry.address()).unwrap();

    until("the forged frame to be refused", || entry.stats().refused == 1);

    silent(&client, 0);
}

#[test]
fn an_entry_measures_its_exits_and_says_what_it_found() {
    let master = MasterKey::generate();
    let exit = start(local(Role::Exit, &master));

    // An exit that is down: a port nothing listens on.
    let dead = {
        let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();

        match socket.local_addr().unwrap() {
            std::net::SocketAddr::V4(address) => address,
            _ => unreachable!(),
        }
    };

    let entry = start(entry_for(&master, &[(1, exit.address()), (2, dead)]));
    let client = Client::new(&master.token(7), 1).unwrap();
    let question = vec![0u8; 1 + 2 * INFO_RECORD];
    let mut sequence = 0;

    let mut ask = |room: &[u8]| {
        sequence += 1;

        client.send(entry.address(), &Frame::new(FrameType::Info, 0, sequence).carrying(room)).unwrap();

        let (header, payload) = expect(&client, 0);

        assert_eq!(header.kind, FrameType::InfoReply);
        assert!(payload.len() <= room.len(), "the answer ({} bytes) is longer than the question ({})", payload.len(), room.len());

        ExitMeasurement::read_all(&payload)
    };

    // Probes are sent ten times a second here; after a few seconds the dead exit's first ones have timed out.
    let mut measured = Vec::new();

    until("the entry to have measured both exits", || {
        measured = ask(&question);

        measured.len() == 2 && measured[0].samples >= 5 && measured[1].samples >= 5
    });

    assert_eq!(measured[0].exit, 1);
    assert_eq!(measured[0].loss_permille, 0);
    assert!(measured[0].round_trip_us > 0 && measured[0].round_trip_us < 500_000, "round trip {} us", measured[0].round_trip_us);

    assert_eq!(measured[1].exit, 2);
    assert_eq!(measured[1].loss_permille, 1000);
    assert_eq!(measured[1].round_trip_us, 0);

    // A short question gets a short answer: the relay cannot be made to send more than it was sent.
    assert_eq!(ask(&question[..1 + INFO_RECORD]).len(), 1);
    assert_eq!(ask(&[0u8; 1]).len(), 0);
}

#[test]
fn a_relay_asked_to_play_a_part_it_does_not_have_says_so() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let mut config = entry_for(&master, &[(1, exit.address())]);

    config.id = 10;

    let entry = start(config);
    let client = Client::new(&master.token(7), 3).unwrap();

    // An entry asked to be the exit itself.
    client.send(entry.address(), &Frame::data(0, 1, server.address, b"hello").for_exit(10)).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::WrongRole));

    // An exit asked to pass a frame on to another exit.
    client.send(exit.address(), &Frame::data(1, 1, server.address, b"hello").for_exit(2)).unwrap();

    let (header, payload) = expect(&client, 1);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::WrongRole));

    // And asked what it has measured, which only an entry does. (A second later: refusals are not sent more often.)
    std::thread::sleep(Duration::from_millis(1100));
    client.send(exit.address(), &Frame::new(FrameType::Info, 2, 1).carrying(&[0u8; 64])).unwrap();

    let (header, payload) = expect(&client, 2);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::WrongRole));
    assert_eq!(server.received(), 0);
    assert_eq!(exit.stats().relayed_up, 0);
}

#[test]
fn a_frame_made_for_one_exit_is_of_no_use_at_another() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let first = start(numbered(Role::Exit, 1, &master));
    let second = start(numbered(Role::Exit, 2, &master));
    let client = Client::new(&master.token(7), 1).unwrap();
    let attacker = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();

    let recorded = client.send(first.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();

    assert_eq!(expect(&client, 0).1, b"hello");

    // Someone on the line plays the recording at another exit, where the game server would see it as a second client.
    attacker.send_to(&recorded, second.address()).unwrap();

    until("the recording to be refused", || second.stats().refused == 1);

    assert_eq!(second.stats().exit_sessions_opened, 0);
    assert_eq!(server.received(), 1);
}

#[test]
fn one_relay_can_be_entry_and_exit_at_once() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let mut config = numbered(Role::Both, 2, &master);

    config.exits = vec![(1, exit.address())];

    let both = start(config);
    let mut direct = Client::new(&master.token(7), 1).unwrap();
    let through = Client::new(&master.token(7), 1).unwrap();

    direct.exit = 2;

    direct.send(both.address(), &Frame::data(0, 1, server.address, b"as exit")).unwrap();
    through.send(both.address(), &Frame::data(0, 1, server.address, b"as entry")).unwrap();

    assert_eq!(expect(&direct, 0).1, b"as exit");
    assert_eq!(expect(&through, 0).1, b"as entry");

    let stats = both.stats();

    assert_eq!((stats.forwarded, stats.relayed_up, stats.relayed_down), (1, 1, 1));
}

#[test]
fn a_session_closed_through_an_entry_is_closed_at_both_relays() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let exit = start(local(Role::Exit, &master));
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 1).unwrap();

    client.send(entry.address(), &Frame::data(0, 1, server.address, b"hello")).unwrap();
    expect(&client, 0);

    assert_eq!((entry.stats().entry_sessions, exit.stats().exit_sessions), (1, 1));

    client.send(entry.address(), &Frame::new(FrameType::Close, 0, 0)).unwrap();

    until("both relays to let the session go", || entry.stats().entry_sessions == 0 && exit.stats().exit_sessions == 0);
}

// ---- running relays ----------------------------------------------------------------------------------------

#[test]
fn a_token_can_be_withdrawn_while_the_relay_is_running_without_disturbing_anyone_else() {
    let master = MasterKey::generate();
    let server = EchoServer::start().unwrap();
    let directory = std::env::temp_dir().join(format!("ram-relayd-reload-{}", std::process::id()));

    let _ = std::fs::remove_dir_all(&directory);
    std::fs::create_dir_all(&directory).unwrap();
    std::fs::write(directory.join("master.key"), master.export()).unwrap();
    std::fs::write(directory.join("ranges.txt"), "127.0.0.0/8\n").unwrap();

    let path = directory.join("relay.toml");
    let text = |revoked: &str| format!("role = \"exit\"\nid = 1\nlisten = \"127.0.0.1:0\"\nmaster_key_file = \"master.key\"\nrevoked_users = [{revoked}]\n\n[exit]\nallow_file = \"ranges.txt\"\nports = \"1-65535\"\n");

    std::fs::write(&path, text("")).unwrap();

    let mut relay = Relay::bind(Config::load(&path).unwrap()).unwrap().reload_from(path.clone()).quiet();
    let handle = relay.handle();
    let exit = Running { handle: handle.clone(), thread: Some(std::thread::spawn(move || relay.run().unwrap())) };

    let leaving = Client::new(&master.token(7), 1).unwrap();
    let staying = Client::new(&master.token(8), 1).unwrap();

    leaving.send(exit.address(), &Frame::data(0, 1, server.address, b"before")).unwrap();
    staying.send(exit.address(), &Frame::data(0, 1, server.address, b"before")).unwrap();

    assert_eq!(expect(&leaving, 0).0.kind, FrameType::RelayData);
    assert_eq!(expect(&staying, 0).0.kind, FrameType::RelayData);

    let port_before = server.senders()[1];

    std::fs::write(&path, text("7")).unwrap();
    handle.reload();

    until("user 7 to be turned away", || {
        leaving.send(exit.address(), &Frame::data(0, 100, server.address, b"after")).unwrap();

        matches!(leaving.receive(0, BRIEF).unwrap(), Some((header, _)) if header.kind == FrameType::Reject)
    });

    // User 8's session went on through the reload: same session, same port towards the game server.
    staying.send(exit.address(), &Frame::data(0, 2, server.address, b"after")).unwrap();

    assert_eq!(expect(&staying, 0).1, b"after");
    assert_eq!(*server.senders().last().unwrap(), port_before);

    // A broken file changes nothing: the relay keeps the configuration it has.
    std::fs::write(&path, "role = \"exit\"\nid = 1\nthis is not a configuration").unwrap();
    handle.reload();
    std::thread::sleep(Duration::from_millis(600));

    staying.send(exit.address(), &Frame::data(0, 3, server.address, b"still")).unwrap();

    assert_eq!(expect(&staying, 0).1, b"still");

    drop(exit);

    let _ = std::fs::remove_dir_all(&directory);
}

#[test]
fn a_relay_without_an_allowlist_or_without_exits_does_not_start() {
    let master = MasterKey::generate();
    let listen = SocketAddrV4::new(Ipv4Addr::LOCALHOST, 0);

    assert!(Relay::bind(Config::new(Role::Exit, 1, listen, master.clone())).is_err());
    assert!(Relay::bind(Config::new(Role::Entry, 0, listen, master.clone())).is_err());
    assert!(Relay::bind(Config::new(Role::Both, 1, listen, master.clone())).is_err());

    // An exit that has somewhere to send but no number of its own.
    let mut unnumbered = Config::new(Role::Exit, 0, listen, master);

    unnumbered.allow = Allowlist::parse("127.0.0.0/8").unwrap();

    assert!(Relay::bind(unnumbered).is_err());
}

#[test]
fn the_client_helper_refuses_anything_not_sealed_for_it() {
    // The tests above lean on this: `expect` and `silent` would notice a relay sending something it should not.
    let master = MasterKey::generate();
    let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
    let sender = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();

    sender.send_to(b"not a frame", socket.local_addr().unwrap()).unwrap();

    assert!(client::receive_on(&socket, &master.user_key(7).mac(), WAIT).is_err());
}

// ---- how far the game server is from the exit ------------------------------------------------------------------

fn measured(payload: &[u8]) -> (u16, u16, u32) {
    (u16::from_be_bytes([payload[0], payload[1]]), u16::from_be_bytes([payload[2], payload[3]]), u32::from_be_bytes(payload[4..8].try_into().unwrap()))
}

#[test]
fn an_exit_says_how_far_a_game_server_is_from_it() {
    let master = MasterKey::generate();
    let exit = start(local(Role::Exit, &master));
    let client = Client::new(&master.token(7), 1).unwrap();
    let server: SocketAddrV4 = "127.0.0.1:55000".parse().unwrap(); // nothing has to listen there: it is pinged, not sent to
    let room = [0u8; ram_relayd::relay::MEASURE_RECORD];
    let mut sequence = 0;

    let mut ask = || {
        sequence += 1;

        client.send(exit.address(), &Frame { server: Some(server), ..Frame::new(FrameType::Measure, 0, sequence) }.carrying(&room)).unwrap();

        let (header, payload) = expect(&client, 0);

        assert_eq!(header.kind, FrameType::MeasureReply);
        assert_eq!(payload.len(), ram_relayd::relay::MEASURE_RECORD);
        assert_eq!(header.address, u32::from(*server.ip()));

        measured(&payload)
    };

    // The first answer comes at once and says "nothing yet": asking is what starts the measuring.
    assert_eq!(ask().0, 0);

    if cfg!(target_os = "linux") && ram_relayd::net::ping_socket().is_ok() {
        let mut latest = (0, 0, 0);

        until("the exit to have pinged the server a few times", || {
            std::thread::sleep(Duration::from_millis(200));

            latest = ask();
            latest.0 >= 3
        });

        let (_, loss_permille, round_trip_us) = latest;

        assert_eq!(loss_permille, 0);
        assert!(round_trip_us > 0 && round_trip_us < 200_000, "round trip {round_trip_us} us");
    } else {
        // No unprivileged ping here (Windows, or a Linux that does not allow it): the exit says it knows nothing
        // rather than making something up, and relays as before.
        std::thread::sleep(Duration::from_millis(1500));

        assert_eq!(ask().0, 0);
    }

    assert_eq!(exit.stats().exit_sessions_opened, 0);
}

#[test]
fn an_exit_pings_only_servers_on_its_allowlist_and_an_entry_pings_nothing() {
    let master = MasterKey::generate();
    let mut config = local(Role::Exit, &master);

    config.allow = Allowlist::parse("128.116.0.0/17").unwrap();

    let exit = start(config);
    let entry = start(entry_for(&master, &[(1, exit.address())]));
    let client = Client::new(&master.token(7), 2).unwrap();
    let room = [0u8; ram_relayd::relay::MEASURE_RECORD];

    // Somebody's server that is not a game server: the exit will not be made to ping it.
    let elsewhere: SocketAddrV4 = "8.8.8.8:55000".parse().unwrap();

    client.send(exit.address(), &Frame { server: Some(elsewhere), ..Frame::new(FrameType::Measure, 0, 1) }.carrying(&room)).unwrap();

    let (header, payload) = expect(&client, 0);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::DestinationNotAllowed));

    // An entry is not where game traffic leaves from, so what it would measure is of no use.
    let game: SocketAddrV4 = "128.116.1.2:55000".parse().unwrap();

    client.send(entry.address(), &Frame { server: Some(game), ..Frame::new(FrameType::Measure, 1, 1) }.carrying(&room)).unwrap();

    let (header, payload) = expect(&client, 1);

    assert_eq!((header.kind, reject_reason(&payload)), (FrameType::Reject, RejectReason::WrongRole));

    // A question too short to hold the answer gets none: the relay never sends more than it was sent.
    std::thread::sleep(Duration::from_millis(1100));
    client.send(exit.address(), &Frame { server: Some(game), ..Frame::new(FrameType::Measure, 0, 2) }).unwrap();
    silent(&client, 0);
}
