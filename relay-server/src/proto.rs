//! The wire format, version 2, and the keys that seal it.
//!
//! One UDP datagram is one frame:
//!
//! ```text
//!  0  magic (0xD7)       1  version (2)       2  type          3  path
//!  4  user (4)           8  session (8)      16  sequence (4)  20  time (4)
//! 24  address (4)       28  port (2)         30  exit (2)
//! 32  payload ...       then a 16-byte tag: HMAC-SHA256 with the user's key over everything before it
//! ```
//!
//! All numbers are big-endian. `address`/`port` name the game server (the destination on the way out, the source
//! on the way back). `exit` is the number of the exit relay the session belongs to. Relays are named by number,
//! never by address: an entry can only pass a frame on to an exit it was configured with, and an exit only
//! accepts frames made for it, so a frame recorded on its way to one exit is of no use at another.
//!
//! The tag is made with a key that belongs to one user, so both relays of a two-hop path can check a frame
//! without changing it: an entry relay forwards a client's frame byte for byte, and the exit relay recognises
//! the copies that arrive over different paths as the same packet by their sequence number.
//!
//! The payload is not encrypted. It is the game's own traffic, as it would have crossed the network anyway.

use std::fmt;

use base64::Engine as _;
use base64::engine::general_purpose::STANDARD as BASE64;
use hmac::{Hmac, KeyInit, Mac};
use sha2::Sha256;

pub type HmacSha256 = Hmac<Sha256>;

pub const MAGIC: u8 = 0xD7;
pub const VERSION: u8 = 2;
pub const HEADER_LEN: usize = 32;
pub const TAG_LEN: usize = 16;
pub const OVERHEAD: usize = HEADER_LEN + TAG_LEN;

/// The largest game datagram a frame carries: anything that fits an Ethernet packet.
pub const MAX_PAYLOAD: usize = 1472;
pub const MAX_FRAME: usize = MAX_PAYLOAD + OVERHEAD;

/// How many paths one session may use at once.
pub const MAX_PATHS: usize = 4;

/// The user ID relays use between themselves (an entry measuring its exits). No token is ever issued for it.
pub const RELAY_USER: u32 = 0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum FrameType {
    /// Client to exit: a game packet for `address:port`.
    ClientData = 1,
    /// Exit to client: a game packet that came from `address:port`.
    RelayData = 2,
    /// Client to exit, on every path, regularly: keeps the path known to the exit and measures all of it.
    Ping = 3,
    /// Exit to client: the ping, echoed.
    Pong = 4,
    /// Relay to client: why it will not serve. The payload is one `RejectReason`.
    Reject = 5,
    /// Client to exit: the session is over.
    Close = 6,
    /// To any relay, answered by that relay itself and leaving no state: measures one hop.
    Probe = 7,
    ProbeReply = 8,
    /// Client to entry: asks what the entry has measured towards each of its exits.
    Info = 9,
    InfoReply = 10,
    /// Client to exit: asks how far the game server at `address` is from the exit, by ping. Leaves no session.
    Measure = 11,
    MeasureReply = 12,
}

impl FrameType {
    pub fn from_u8(value: u8) -> Option<FrameType> {
        Some(match value {
            1 => FrameType::ClientData,
            2 => FrameType::RelayData,
            3 => FrameType::Ping,
            4 => FrameType::Pong,
            5 => FrameType::Reject,
            6 => FrameType::Close,
            7 => FrameType::Probe,
            8 => FrameType::ProbeReply,
            9 => FrameType::Info,
            10 => FrameType::InfoReply,
            11 => FrameType::Measure,
            12 => FrameType::MeasureReply,
            _ => return None,
        })
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum RejectReason {
    Unknown = 0,
    /// The client's clock and the relay's differ by more than the relay accepts.
    ClockDifference = 1,
    /// The relay, or this user on it, has as many sessions as it is set up for.
    RelayFull = 2,
    /// The exit does not forward to that address or port.
    DestinationNotAllowed = 3,
    /// The user is sending faster than the relay allows.
    RateLimited = 4,
    /// The relay knows no exit with that number.
    ExitNotAllowed = 5,
    /// The user's token has been withdrawn.
    Revoked = 6,
    /// This relay does not play the part it was asked to (an entry asked to be an exit, or the reverse).
    WrongRole = 7,
}

impl RejectReason {
    pub fn from_u8(value: u8) -> RejectReason {
        match value {
            1 => RejectReason::ClockDifference,
            2 => RejectReason::RelayFull,
            3 => RejectReason::DestinationNotAllowed,
            4 => RejectReason::RateLimited,
            5 => RejectReason::ExitNotAllowed,
            6 => RejectReason::Revoked,
            7 => RejectReason::WrongRole,
            _ => RejectReason::Unknown,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Header {
    pub kind: FrameType,
    /// Which of the session's paths this copy travels on.
    pub path: u8,
    pub user: u32,
    /// One per local socket of a game client; chosen at random by the client.
    pub session: u64,
    /// For data: the packet's number in its direction, the same on every copy. For pings: the ping's own number on its path.
    pub sequence: u32,
    /// Seconds since 1970. From a client and in rejects and probes: the sender's clock now. In an exit's pongs and
    /// data: when the exit opened the session, which is how a client tells a reopened session from the one before.
    pub time: u32,
    /// The game server's IPv4 address, most significant byte first.
    pub address: u32,
    pub port: u16,
    /// The number of the exit relay the session belongs to. Not used by probes and questions, which are for
    /// whichever relay they are sent to.
    pub exit: u16,
}

impl Header {
    pub fn new(kind: FrameType, user: u32, session: u64) -> Header {
        Header { kind, path: 0, user, session, sequence: 0, time: 0, address: 0, port: 0, exit: 0 }
    }
}

/// Writes the header at the start of `buffer`. The payload, if any, belongs right behind it.
pub fn write_header(buffer: &mut [u8], header: &Header) {
    buffer[0] = MAGIC;
    buffer[1] = VERSION;
    buffer[2] = header.kind as u8;
    buffer[3] = header.path;
    buffer[4..8].copy_from_slice(&header.user.to_be_bytes());
    buffer[8..16].copy_from_slice(&header.session.to_be_bytes());
    buffer[16..20].copy_from_slice(&header.sequence.to_be_bytes());
    buffer[20..24].copy_from_slice(&header.time.to_be_bytes());
    buffer[24..28].copy_from_slice(&header.address.to_be_bytes());
    buffer[28..30].copy_from_slice(&header.port.to_be_bytes());
    buffer[30..32].copy_from_slice(&header.exit.to_be_bytes());
}

/// Appends the tag to a header and payload that are in place. Returns the frame's length. Allocates nothing.
pub fn seal(buffer: &mut [u8], payload_len: usize, mac: &HmacSha256) -> usize {
    let signed = HEADER_LEN + payload_len;
    let mut mac = mac.clone();

    mac.update(&buffer[..signed]);

    let tag = mac.finalize().into_bytes();

    buffer[signed..signed + TAG_LEN].copy_from_slice(&tag[..TAG_LEN]);

    signed + TAG_LEN
}

/// Writes a whole frame: header, the payload already at `HEADER_LEN`, tag.
pub fn write_frame(buffer: &mut [u8], header: &Header, payload_len: usize, mac: &HmacSha256) -> usize {
    write_header(buffer, header);

    seal(buffer, payload_len, mac)
}

/// Reads the header of something that has the shape of a frame. This proves nothing about who sent it:
/// nothing may be done on the strength of it until `verify` has passed.
pub fn parse(frame: &[u8]) -> Option<Header> {
    if frame.len() < OVERHEAD || frame.len() > MAX_FRAME || frame[0] != MAGIC || frame[1] != VERSION {
        return None;
    }

    let kind = FrameType::from_u8(frame[2])?;
    let path = frame[3];

    if path as usize >= MAX_PATHS {
        return None;
    }

    Some(Header {
        kind,
        path,
        user: u32::from_be_bytes(frame[4..8].try_into().unwrap()),
        session: u64::from_be_bytes(frame[8..16].try_into().unwrap()),
        sequence: u32::from_be_bytes(frame[16..20].try_into().unwrap()),
        time: u32::from_be_bytes(frame[20..24].try_into().unwrap()),
        address: u32::from_be_bytes(frame[24..28].try_into().unwrap()),
        port: u16::from_be_bytes(frame[28..30].try_into().unwrap()),
        exit: u16::from_be_bytes(frame[30..32].try_into().unwrap()),
    })
}

/// Whether the frame's tag was made with this key. Compares in constant time.
pub fn verify(frame: &[u8], mac: &HmacSha256) -> bool {
    if frame.len() < OVERHEAD {
        return false;
    }

    let signed = frame.len() - TAG_LEN;
    let mut mac = mac.clone();

    mac.update(&frame[..signed]);

    mac.verify_truncated_left(&frame[signed..]).is_ok()
}

pub fn payload(frame: &[u8]) -> &[u8] {
    &frame[HEADER_LEN..frame.len() - TAG_LEN]
}

pub fn unix_time() -> u32 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|elapsed| elapsed.as_secs() as u32).unwrap_or(0)
}

// ---- keys ------------------------------------------------------------------------------------------------------

#[derive(Debug)]
pub struct KeyError(pub String);

impl fmt::Display for KeyError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for KeyError {}

/// The secret every relay of one operator shares. A user's key is derived from it and the user's number, so a
/// relay needs no list of users to check a frame, and no user can make frames in another's name.
#[derive(Clone)]
pub struct MasterKey([u8; 32]);

impl MasterKey {
    pub fn generate() -> MasterKey {
        let mut bytes = [0u8; 32];

        getrandom::fill(&mut bytes).expect("the operating system's random number generator failed");

        MasterKey(bytes)
    }

    pub fn from_bytes(bytes: [u8; 32]) -> MasterKey {
        MasterKey(bytes)
    }

    /// Parses a key as `genkey` prints it: 32 bytes in base64.
    pub fn parse(text: &str) -> Result<MasterKey, KeyError> {
        let bytes = BASE64.decode(text.trim()).map_err(|_| KeyError("the master key is not valid base64; it is 32 random bytes in base64, as 'ram-relayd genkey' prints it".into()))?;

        let bytes: [u8; 32] = bytes.try_into().map_err(|wrong: Vec<u8>| KeyError(format!("the master key is {} bytes long; it must be 32", wrong.len())))?;

        Ok(MasterKey(bytes))
    }

    /// For writing to the key file. Never log this.
    pub fn export(&self) -> String {
        BASE64.encode(self.0)
    }

    pub fn user_key(&self, user: u32) -> UserKey {
        let mut mac = HmacSha256::new_from_slice(&self.0).expect("HMAC takes a key of any length");

        mac.update(b"ram-relay/user-key/v2");
        mac.update(&user.to_be_bytes());

        UserKey(mac.finalize().into_bytes().into())
    }

    /// What a user is given: their number and their key, as one string.
    pub fn token(&self, user: u32) -> Token {
        Token { user, key: self.user_key(user) }
    }
}

// Keys never show up in logs or panics, however they are printed.
impl fmt::Debug for MasterKey {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("MasterKey(..)")
    }
}

impl fmt::Debug for UserKey {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("UserKey(..)")
    }
}

impl fmt::Debug for Token {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "Token(user {}, ..)", self.user)
    }
}

#[derive(Clone)]
pub struct UserKey([u8; 32]);

impl UserKey {
    pub fn mac(&self) -> HmacSha256 {
        HmacSha256::new_from_slice(&self.0).expect("HMAC takes a key of any length")
    }
}

/// A user's credentials for the relays: who they are and the key that proves it.
#[derive(Clone)]
pub struct Token {
    pub user: u32,
    pub key: UserKey,
}

impl Token {
    pub fn parse(text: &str) -> Result<Token, KeyError> {
        let bytes = BASE64.decode(text.trim()).map_err(|_| KeyError("the token is not valid base64".into()))?;

        if bytes.len() != 36 {
            return Err(KeyError(format!("the token is {} bytes long; it must be 36", bytes.len())));
        }

        let user = u32::from_be_bytes(bytes[..4].try_into().unwrap());

        if user == RELAY_USER {
            return Err(KeyError("user 0 is reserved for the relays themselves".into()));
        }

        Ok(Token { user, key: UserKey(bytes[4..].try_into().unwrap()) })
    }

    /// Never log this.
    pub fn export(&self) -> String {
        let mut bytes = [0u8; 36];

        bytes[..4].copy_from_slice(&self.user.to_be_bytes());
        bytes[4..].copy_from_slice(&self.key.0);

        BASE64.encode(bytes)
    }
}

// ---- duplicates ------------------------------------------------------------------------------------------------

/// Tells a packet's first copy from its later ones, by sequence number.
///
/// It remembers the last `SIZE` numbers below the highest one seen. A copy that arrives later than that is
/// refused too: by then the game has long given the packet up.
pub struct ReplayWindow {
    seen: [u64; ReplayWindow::SIZE as usize / 64],
    highest: u32,
    started: bool,
}

impl Default for ReplayWindow {
    fn default() -> Self {
        ReplayWindow::new()
    }
}

impl ReplayWindow {
    pub const SIZE: u32 = 2048;

    pub fn new() -> ReplayWindow {
        ReplayWindow { seen: [0; ReplayWindow::SIZE as usize / 64], highest: 0, started: false }
    }

    /// True the first time a number is offered, false for a duplicate or for one too old to tell.
    pub fn accept(&mut self, sequence: u32) -> bool {
        if !self.started {
            self.started = true;
            self.highest = sequence;
            self.mark(sequence);

            return true;
        }

        if sequence > self.highest {
            let ahead = sequence - self.highest;

            // Every number skipped over is one not seen yet, whatever was in its slot a window ago.
            if ahead >= ReplayWindow::SIZE {
                self.seen = [0; ReplayWindow::SIZE as usize / 64];
            } else {
                let mut skipped = self.highest.wrapping_add(1);

                while skipped != sequence {
                    self.unmark(skipped);

                    skipped = skipped.wrapping_add(1);
                }

                self.unmark(sequence);
            }

            self.highest = sequence;
            self.mark(sequence);

            return true;
        }

        if self.highest - sequence >= ReplayWindow::SIZE || self.is_marked(sequence) {
            return false;
        }

        self.mark(sequence);

        true
    }

    /// Whether [`ReplayWindow::accept`] would turn this number down, without remembering anything.
    pub fn seen(&self, sequence: u32) -> bool {
        self.started && sequence <= self.highest && (self.highest - sequence >= ReplayWindow::SIZE || self.is_marked(sequence))
    }

    pub fn reset(&mut self) {
        *self = ReplayWindow::new();
    }

    fn slot(sequence: u32) -> (usize, u64) {
        (((sequence % ReplayWindow::SIZE) >> 6) as usize, 1u64 << (sequence & 63))
    }

    fn mark(&mut self, sequence: u32) {
        let (word, bit) = ReplayWindow::slot(sequence);

        self.seen[word] |= bit;
    }

    fn unmark(&mut self, sequence: u32) {
        let (word, bit) = ReplayWindow::slot(sequence);

        self.seen[word] &= !bit;
    }

    fn is_marked(&self, sequence: u32) -> bool {
        let (word, bit) = ReplayWindow::slot(sequence);

        self.seen[word] & bit != 0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> (Header, HmacSha256, Vec<u8>) {
        let master = MasterKey::from_bytes([7u8; 32]);
        let mac = master.user_key(42).mac();
        let header = Header {
            kind: FrameType::ClientData,
            path: 3,
            user: 42,
            session: 0xFEDC_BA98_7654_3210,
            sequence: 0xA1B2_C3D4,
            time: 1_800_000_000,
            address: 0x8074_0102,
            port: 55123,
            exit: 0x0102,
        };
        let payload = b"game packet";
        let mut frame = vec![0u8; OVERHEAD + payload.len()];

        frame[HEADER_LEN..HEADER_LEN + payload.len()].copy_from_slice(payload);

        let length = write_frame(&mut frame, &header, payload.len(), &mac);

        assert_eq!(length, frame.len());

        (header, mac, frame)
    }

    /// The bytes in protocol-vectors.txt were worked out by a separate program (tools/make-vectors.py) from the
    /// description of the format alone. Agreeing with them is what "implements the wire format" means, here and
    /// in any client.
    #[test]
    fn frames_and_keys_match_the_independently_computed_vectors() {
        let vectors: std::collections::HashMap<&str, &str> = include_str!("../protocol-vectors.txt")
            .lines()
            .filter(|line| !line.starts_with('#'))
            .filter_map(|line| line.split_once(" = "))
            .collect();

        let hex = |bytes: &[u8]| bytes.iter().map(|byte| format!("{byte:02x}")).collect::<String>();
        let master = MasterKey::parse(vectors["master_key"]).unwrap();
        let token = master.token(42);
        let mac = token.key.mac();

        assert_eq!(token.export(), vectors["token"]);
        assert_eq!(hex(&master.user_key(RELAY_USER).0), vectors["relay_token_key"]);

        let build = |kind: FrameType, path: u8, sequence: u32, time: u32, address: u32, port: u16, payload: &[u8]| {
            let header = Header { kind, path, user: 42, session: 0x0123_4567_89AB_CDEF, sequence, time, address, port, exit: 3 };
            let mut frame = vec![0u8; OVERHEAD + payload.len()];

            frame[HEADER_LEN..HEADER_LEN + payload.len()].copy_from_slice(payload);
            write_frame(&mut frame, &header, payload.len(), &mac);

            hex(&frame)
        };

        let server = u32::from(std::net::Ipv4Addr::new(128, 116, 1, 2));
        let forty: Vec<u8> = (0..40).collect();

        assert_eq!(build(FrameType::ClientData, 1, 7, 1_800_000_000, server, 55000, b"hello"), vectors["client_data"]);
        assert_eq!(build(FrameType::RelayData, 0, 9, 1_800_000_123, server, 55000, &forty), vectors["relay_data"]);
        assert_eq!(build(FrameType::Ping, 2, 1, 1_800_000_000, 0, 0, &[0, 1, 2, 3, 4, 5, 6, 7]), vectors["ping"]);
        assert_eq!(build(FrameType::Close, 0, 0, 1_800_000_000, 0, 0, b""), vectors["close"]);
    }

    #[test]
    fn a_frame_reads_back_with_the_same_fields() {
        let (header, mac, frame) = sample();

        assert_eq!(parse(&frame), Some(header));
        assert!(verify(&frame, &mac));
        assert_eq!(payload(&frame), b"game packet");
    }

    #[test]
    fn a_frame_changed_anywhere_is_refused() {
        let (_, mac, frame) = sample();

        for i in 0..frame.len() {
            let mut altered = frame.clone();

            altered[i] ^= 1;

            assert!(!verify(&altered, &mac), "a change in byte {i} went unnoticed");
        }
    }

    #[test]
    fn another_users_key_or_a_cut_frame_is_refused() {
        let (_, mac, frame) = sample();
        let master = MasterKey::from_bytes([7u8; 32]);

        assert!(!verify(&frame, &master.user_key(43).mac()));
        assert!(!verify(&frame, &MasterKey::from_bytes([8u8; 32]).user_key(42).mac()));
        assert!(!verify(&frame[..frame.len() - 1], &mac));
        assert!(parse(&frame[..OVERHEAD - 1]).is_none());
        assert!(parse(&[]).is_none());
    }

    #[test]
    fn frames_of_another_version_type_or_path_are_not_frames() {
        let (_, _, frame) = sample();

        for (index, value) in [(0usize, 0xD6u8), (1, 1), (2, 0), (2, 13), (3, MAX_PATHS as u8)] {
            let mut altered = frame.clone();

            altered[index] = value;

            assert!(parse(&altered).is_none(), "byte {index} = {value} was accepted");
        }

        assert!(parse(&vec![0xD7; MAX_FRAME + 1]).is_none());
    }

    #[test]
    fn tokens_and_keys_survive_being_written_down() {
        let master = MasterKey::generate();
        let again = MasterKey::parse(&format!(" {}\r\n", master.export())).unwrap();
        let token = Token::parse(&master.token(17).export()).unwrap();

        assert_eq!(master.export(), again.export());
        assert_eq!(master.export().len(), 44);
        assert_eq!(token.user, 17);
        assert_eq!(token.export().len(), 48);

        // The token alone is enough to make frames the relay accepts for that user, and for nobody else.
        let (header, _, _) = sample();
        let mut frame = vec![0u8; OVERHEAD];
        let length = write_frame(&mut frame, &Header { user: 17, ..header }, 0, &token.key.mac());

        assert!(verify(&frame[..length], &again.user_key(17).mac()));
        assert!(!verify(&frame[..length], &again.user_key(18).mac()));
    }

    #[test]
    fn malformed_keys_and_tokens_are_explained() {
        assert!(MasterKey::parse("not base64 !!").unwrap_err().0.contains("genkey"));
        assert!(MasterKey::parse("c2hvcnQ=").unwrap_err().0.contains("5 bytes"));
        assert!(Token::parse("c2hvcnQ=").is_err());

        // Nobody is handed the relays' own identity.
        let relay = MasterKey::generate().token(RELAY_USER).export();

        assert!(Token::parse(&relay).unwrap_err().0.contains("reserved"));
    }

    #[test]
    fn the_first_copy_is_accepted_and_every_later_one_refused() {
        let mut window = ReplayWindow::new();

        assert!(window.accept(1));
        assert!(!window.accept(1));
        assert!(window.accept(2));
        assert!(!window.accept(2));
        assert!(!window.accept(1));
    }

    #[test]
    fn packets_overtaking_each_other_are_each_accepted_once() {
        let mut window = ReplayWindow::new();

        for sequence in [5, 3, 9, 4, 8, 6, 7] {
            assert!(window.accept(sequence), "{sequence} was refused");
        }

        for sequence in [3, 4, 5, 6, 7, 8, 9] {
            assert!(!window.accept(sequence), "{sequence} was accepted twice");
        }
    }

    #[test]
    fn a_copy_older_than_the_window_is_refused_even_if_never_seen() {
        let mut window = ReplayWindow::new();

        assert!(window.accept(10));
        assert!(window.accept(10 + ReplayWindow::SIZE));
        assert!(!window.accept(10));
        assert!(!window.accept(9));
        assert!(window.accept(11));
    }

    #[test]
    fn the_window_agrees_with_a_plain_set_on_a_long_disordered_stream() {
        // A small deterministic generator: the test must not depend on a random-number crate.
        let mut state = 0x2545_F491_4F6C_DD1Du64;
        let mut random = |limit: u32| {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;

            (state % limit as u64) as u32
        };

        let mut window = ReplayWindow::new();
        let mut seen = std::collections::HashSet::new();
        let (mut highest, mut next) = (0u32, 1u32);

        for step in 0..200_000 {
            let sequence = match random(10) {
                0 => {
                    next += 1 + random(49);
                    next
                }
                1 | 2 => next.saturating_sub(random(3 * ReplayWindow::SIZE)).max(1),
                _ => {
                    next += 1;
                    next - 1
                }
            };

            let expected = seen.is_empty() || sequence > highest || (highest - sequence < ReplayWindow::SIZE && !seen.contains(&sequence));

            assert_eq!(window.accept(sequence), expected, "step {step}: {sequence} (highest {highest})");

            if expected {
                seen.insert(sequence);
            }

            highest = highest.max(sequence);
        }
    }
}
