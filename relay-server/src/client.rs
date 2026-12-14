//! A client reduced to its frames: one socket per path, nothing automatic.
//!
//! This is what the tests, the self-test and the measurements drive the relay with. It is also the shortest
//! complete statement of what a real client has to send.

use std::io;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};
use std::time::Duration;

use crate::proto::{self, FrameType, HEADER_LEN, Header, HmacSha256, OVERHEAD, Token};

/// One frame as a client describes it.
#[derive(Clone, Copy)]
pub struct Frame<'a> {
    pub kind: FrameType,
    pub path: u8,
    pub sequence: u32,
    /// The game server, for data.
    pub server: Option<SocketAddrV4>,
    /// The number of the exit the session belongs to; the client's usual one unless a test says otherwise.
    pub exit: Option<u16>,
    pub payload: &'a [u8],
    /// The sender's clock; the real one unless a test says otherwise.
    pub time: Option<u32>,
}

impl<'a> Frame<'a> {
    pub fn new(kind: FrameType, path: u8, sequence: u32) -> Frame<'a> {
        Frame { kind, path, sequence, server: None, exit: None, payload: &[], time: None }
    }

    /// A game packet for `server`.
    pub fn data(path: u8, sequence: u32, server: SocketAddrV4, payload: &'a [u8]) -> Frame<'a> {
        Frame { server: Some(server), payload, ..Frame::new(FrameType::ClientData, path, sequence) }
    }

    /// Names another exit than the client's usual one.
    pub fn for_exit(mut self, exit: u16) -> Frame<'a> {
        self.exit = Some(exit);
        self
    }

    pub fn carrying(mut self, payload: &'a [u8]) -> Frame<'a> {
        self.payload = payload;
        self
    }

    pub fn at_time(mut self, time: u32) -> Frame<'a> {
        self.time = Some(time);
        self
    }
}

pub struct Client {
    pub user: u32,
    pub session: u64,
    /// The number of the exit this client's session belongs to. 1 unless changed.
    pub exit: u16,
    mac: HmacSha256,
    paths: Vec<UdpSocket>,
}

impl Client {
    /// A client with `paths` sockets on the loopback interface and a session number of its own.
    pub fn new(token: &Token, paths: usize) -> io::Result<Client> {
        Client::bound(token, paths, Ipv4Addr::LOCALHOST)
    }

    /// A client whose sockets are bound to `local`; the unspecified address to reach relays on other machines.
    pub fn bound(token: &Token, paths: usize, local: Ipv4Addr) -> io::Result<Client> {
        let mut session = [0u8; 8];

        getrandom::fill(&mut session).map_err(|error| io::Error::other(error.to_string()))?;

        let sockets = (0..paths).map(|_| UdpSocket::bind((local, 0))).collect::<io::Result<Vec<_>>>()?;

        Ok(Client { user: token.user, session: u64::from_be_bytes(session) | 1, exit: 1, mac: token.key.mac(), paths: sockets })
    }

    pub fn address(&self, path: usize) -> SocketAddrV4 {
        match self.paths[path].local_addr() {
            Ok(SocketAddr::V4(address)) => address,
            _ => SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0),
        }
    }

    pub fn socket(&self, path: usize) -> &UdpSocket {
        &self.paths[path]
    }

    /// Gives a path a new socket, as a home router handing out a new port does.
    pub fn move_path(&mut self, path: usize) -> io::Result<UdpSocket> {
        Ok(std::mem::replace(&mut self.paths[path], UdpSocket::bind((Ipv4Addr::LOCALHOST, 0))?))
    }

    pub fn build(&self, frame: &Frame<'_>) -> Vec<u8> {
        let mut bytes = vec![0u8; OVERHEAD + frame.payload.len()];

        bytes[HEADER_LEN..HEADER_LEN + frame.payload.len()].copy_from_slice(frame.payload);

        let header = Header {
            kind: frame.kind,
            path: frame.path,
            user: self.user,
            session: self.session,
            sequence: frame.sequence,
            time: frame.time.unwrap_or_else(proto::unix_time),
            address: frame.server.map_or(0, |server| u32::from(*server.ip())),
            port: frame.server.map_or(0, |server| server.port()),
            exit: frame.exit.unwrap_or(self.exit),
        };

        proto::write_frame(&mut bytes, &header, frame.payload.len(), &self.mac);

        bytes
    }

    /// Sends a frame to `relay` from the socket of the frame's path. Returns the bytes sent: what someone
    /// listening on the line would have recorded.
    pub fn send(&self, relay: SocketAddrV4, frame: &Frame<'_>) -> io::Result<Vec<u8>> {
        let bytes = self.build(frame);

        self.paths[frame.path as usize].send_to(&bytes, relay)?;

        Ok(bytes)
    }

    pub fn send_raw(&self, path: usize, relay: SocketAddrV4, bytes: &[u8]) -> io::Result<()> {
        self.paths[path].send_to(bytes, relay).map(|_| ())
    }

    /// The next genuine frame for this client's session on a path, or `None` if none comes in time. Anything
    /// that is not a frame sealed with the client's key is an error: a relay must never send such a thing.
    pub fn receive(&self, path: usize, timeout: Duration) -> io::Result<Option<(Header, Vec<u8>)>> {
        receive_on(&self.paths[path], &self.mac, timeout)
    }
}

pub fn receive_on(socket: &UdpSocket, mac: &HmacSha256, timeout: Duration) -> io::Result<Option<(Header, Vec<u8>)>> {
    let mut buffer = [0u8; 2048];

    socket.set_read_timeout(Some(timeout.max(Duration::from_millis(1))))?;

    let length = match socket.recv_from(&mut buffer) {
        Ok((length, _)) => length,
        Err(error) if matches!(error.kind(), io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut) => return Ok(None),
        // Windows reports an unreachable destination of an earlier send here; it says nothing about what is to come.
        Err(error) if error.kind() == io::ErrorKind::ConnectionReset => return Ok(None),
        Err(error) => return Err(error),
    };

    let frame = &buffer[..length];

    match proto::parse(frame) {
        Some(header) if proto::verify(frame, mac) => Ok(Some((header, proto::payload(frame).to_vec()))),
        _ => Err(io::Error::new(io::ErrorKind::InvalidData, "the relay sent something that is not a frame sealed with this client's key")),
    }
}

/// Plays the game server: answers every datagram with the same bytes, and remembers who sent what.
pub struct EchoServer {
    pub address: SocketAddrV4,
    state: std::sync::Arc<EchoState>,
}

#[derive(Default)]
struct EchoState {
    stop: std::sync::atomic::AtomicBool,
    received: std::sync::atomic::AtomicU64,
    senders: std::sync::Mutex<Vec<SocketAddrV4>>,
}

impl EchoServer {
    pub fn start() -> io::Result<EchoServer> {
        let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0))?;

        socket.set_read_timeout(Some(Duration::from_millis(50)))?;

        let address = match socket.local_addr()? {
            SocketAddr::V4(address) => address,
            SocketAddr::V6(_) => return Err(io::Error::new(io::ErrorKind::Unsupported, "not an IPv4 socket")),
        };

        let state = std::sync::Arc::new(EchoState::default());
        let shared = state.clone();

        std::thread::spawn(move || {
            let mut buffer = [0u8; 2048];

            while !shared.stop.load(std::sync::atomic::Ordering::Relaxed) {
                let Ok((length, SocketAddr::V4(from))) = socket.recv_from(&mut buffer) else { continue };

                shared.received.fetch_add(1, std::sync::atomic::Ordering::Relaxed);

                if let Ok(mut senders) = shared.senders.lock() {
                    // Enough to tell sessions apart; a measurement sends millions.
                    if senders.len() < 4096 {
                        senders.push(from);
                    }
                }

                let _ = socket.send_to(&buffer[..length], from);
            }
        });

        Ok(EchoServer { address, state })
    }

    pub fn received(&self) -> u64 {
        self.state.received.load(std::sync::atomic::Ordering::Relaxed)
    }

    /// Who has sent to the server, in order: the addresses "the game server sees".
    pub fn senders(&self) -> Vec<SocketAddrV4> {
        self.state.senders.lock().map(|senders| senders.clone()).unwrap_or_default()
    }
}

impl Drop for EchoServer {
    fn drop(&mut self) {
        self.state.stop.store(true, std::sync::atomic::Ordering::Relaxed);
    }
}
