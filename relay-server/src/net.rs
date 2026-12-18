//! Sockets, and receiving and sending datagrams in batches.
//!
//! On Linux a batch is one system call (`recvmmsg`, `sendmmsg`) however many datagrams it carries, which is what
//! lets one thread serve a busy relay. Elsewhere the same interface loops over single calls; that is for
//! development on other systems, not for serving.
//!
//! Every buffer is allocated once, when the batch is made.

use std::io;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};

use mio::net::UdpSocket;
use socket2::{Domain, Protocol, Socket, Type};

/// Datagrams per batch.
pub const BATCH: usize = 32;

/// Room per datagram. Larger than any frame, so that one that is too large is seen to be.
pub const BUFFER: usize = 2048;

/// A non-blocking UDP socket with roomy buffers, ready to be registered with a poll.
pub fn bind(address: SocketAddrV4) -> io::Result<UdpSocket> {
    let socket = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;

    socket.set_nonblocking(true)?;

    // Best effort: the system may cap these (on Linux, at net.core.rmem_max and wmem_max).
    let _ = socket.set_recv_buffer_size(8 << 20);
    let _ = socket.set_send_buffer_size(8 << 20);

    socket.bind(&SocketAddr::V4(address).into())?;

    Ok(UdpSocket::from_std(socket.into()))
}

/// A socket for ICMP echo ("ping") that needs no special rights. Linux has these when the kernel setting
/// net.ipv4.ping_group_range includes the relay's group; elsewhere, and where that is not set, this fails and
/// the relay goes without.
pub fn ping_socket() -> io::Result<UdpSocket> {
    let socket = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::ICMPV4))?;

    socket.set_nonblocking(true)?;

    Ok(UdpSocket::from_std(socket.into()))
}

pub fn local_address(socket: &UdpSocket) -> io::Result<SocketAddrV4> {
    match socket.local_addr()? {
        SocketAddr::V4(address) => Ok(address),
        SocketAddr::V6(_) => Err(io::Error::new(io::ErrorKind::Unsupported, "not an IPv4 socket")),
    }
}

/// Errors on a UDP socket that say something about one datagram or one peer, not about the socket.
pub fn is_passing(error: &io::Error) -> bool {
    matches!(error.kind(), io::ErrorKind::ConnectionReset | io::ErrorKind::ConnectionRefused | io::ErrorKind::Interrupted)
        || error.raw_os_error() == Some(10040) // Windows: the datagram was larger than the buffer
}

const NOWHERE: SocketAddrV4 = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0);

pub struct RecvBatch {
    buffers: Box<[[u8; BUFFER]]>,
    lengths: [usize; BATCH],
    addresses: [SocketAddrV4; BATCH],
}

impl Default for RecvBatch {
    fn default() -> Self {
        RecvBatch::new()
    }
}

impl RecvBatch {
    pub fn new() -> RecvBatch {
        RecvBatch { buffers: vec![[0u8; BUFFER]; BATCH].into_boxed_slice(), lengths: [0; BATCH], addresses: [NOWHERE; BATCH] }
    }

    /// The datagram at `index` of the last batch received, and who sent it.
    pub fn datagram(&self, index: usize) -> (&[u8], SocketAddrV4) {
        (&self.buffers[index][..self.lengths[index]], self.addresses[index])
    }

    /// Receives what is waiting, up to `BATCH` datagrams. `Ok(0)` means nothing is waiting any more.
    #[cfg(target_os = "linux")]
    pub fn receive(&mut self, socket: &UdpSocket) -> io::Result<usize> {
        use std::os::fd::AsRawFd;

        let descriptor = socket.as_raw_fd();

        // SAFETY: zero is a valid value for all three plain C structures.
        let mut names: [libc::sockaddr_in; BATCH] = unsafe { std::mem::zeroed() };
        let mut vectors: [libc::iovec; BATCH] = unsafe { std::mem::zeroed() };
        let mut headers: [libc::mmsghdr; BATCH] = unsafe { std::mem::zeroed() };

        for index in 0..BATCH {
            vectors[index].iov_base = self.buffers[index].as_mut_ptr().cast();
            vectors[index].iov_len = BUFFER;

            headers[index].msg_hdr.msg_name = (&raw mut names[index]).cast();
            headers[index].msg_hdr.msg_namelen = size_of::<libc::sockaddr_in>() as libc::socklen_t;
            headers[index].msg_hdr.msg_iov = &raw mut vectors[index];
            headers[index].msg_hdr.msg_iovlen = 1;
        }

        loop {
            // SAFETY: every pointer in `headers` refers to storage that outlives the call: the name and vector
            // arrays above and this batch's buffers, each of the length stated.
            let result = socket.try_io(|| {
                let count = unsafe { libc::recvmmsg(descriptor, headers.as_mut_ptr(), BATCH as _, libc::MSG_DONTWAIT as _, std::ptr::null_mut()) };

                if count < 0 { Err(io::Error::last_os_error()) } else { Ok(count as usize) }
            });

            match result {
                Ok(count) => {
                    for index in 0..count {
                        self.lengths[index] = (headers[index].msg_len as usize).min(BUFFER);
                        self.addresses[index] = from_sockaddr(&names[index]);
                    }

                    return Ok(count);
                }
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => return Ok(0),
                Err(error) if is_passing(&error) => continue,
                Err(error) => return Err(error),
            }
        }
    }

    /// Receives what is waiting, up to `BATCH` datagrams. `Ok(0)` means nothing is waiting any more.
    #[cfg(not(target_os = "linux"))]
    pub fn receive(&mut self, socket: &UdpSocket) -> io::Result<usize> {
        let mut count = 0;

        while count < BATCH {
            match socket.recv_from(&mut self.buffers[count]) {
                Ok((length, SocketAddr::V4(from))) => {
                    self.lengths[count] = length;
                    self.addresses[count] = from;

                    count += 1;
                }
                Ok(_) => continue,
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => break,
                Err(error) if is_passing(&error) => continue,
                Err(error) => return if count > 0 { Ok(count) } else { Err(error) },
            }
        }

        Ok(count)
    }
}

pub struct SendBatch {
    buffers: Box<[[u8; BUFFER]]>,
    lengths: [usize; BATCH],
    addresses: [SocketAddrV4; BATCH],
    count: usize,

    /// Datagrams handed to the system.
    pub sent: u64,

    /// Datagrams the system would not take: its send buffer was full, or the destination was unreachable.
    pub dropped: u64,
}

impl Default for SendBatch {
    fn default() -> Self {
        SendBatch::new()
    }
}

impl SendBatch {
    pub fn new() -> SendBatch {
        SendBatch { buffers: vec![[0u8; BUFFER]; BATCH].into_boxed_slice(), lengths: [0; BATCH], addresses: [NOWHERE; BATCH], count: 0, sent: 0, dropped: 0 }
    }

    /// Queues one datagram for `to`. `fill` writes it into the buffer it is given and returns its length
    /// (0 to queue nothing). A full batch is sent first.
    pub fn push(&mut self, socket: &UdpSocket, to: SocketAddrV4, fill: impl FnOnce(&mut [u8]) -> usize) {
        if self.count == BATCH {
            self.flush(socket);
        }

        let length = fill(&mut self.buffers[self.count]);

        if length == 0 {
            return;
        }

        self.lengths[self.count] = length;
        self.addresses[self.count] = to;
        self.count += 1;
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    /// Sends everything queued. Never waits: what the system will not take now is dropped and counted.
    #[cfg(target_os = "linux")]
    pub fn flush(&mut self, socket: &UdpSocket) {
        use std::os::fd::AsRawFd;

        if self.count == 0 {
            return;
        }

        let descriptor = socket.as_raw_fd();

        // SAFETY: zero is a valid value for all three plain C structures.
        let mut names: [libc::sockaddr_in; BATCH] = unsafe { std::mem::zeroed() };
        let mut vectors: [libc::iovec; BATCH] = unsafe { std::mem::zeroed() };
        let mut headers: [libc::mmsghdr; BATCH] = unsafe { std::mem::zeroed() };

        for index in 0..self.count {
            names[index] = to_sockaddr(self.addresses[index]);

            vectors[index].iov_base = self.buffers[index].as_mut_ptr().cast();
            vectors[index].iov_len = self.lengths[index];

            headers[index].msg_hdr.msg_name = (&raw mut names[index]).cast();
            headers[index].msg_hdr.msg_namelen = size_of::<libc::sockaddr_in>() as libc::socklen_t;
            headers[index].msg_hdr.msg_iov = &raw mut vectors[index];
            headers[index].msg_hdr.msg_iovlen = 1;
        }

        let mut done = 0;

        while done < self.count {
            // SAFETY: as in `RecvBatch::receive`; the range passed lies within the arrays filled above.
            let result = socket.try_io(|| {
                let count = unsafe { libc::sendmmsg(descriptor, headers.as_mut_ptr().add(done), (self.count - done) as _, libc::MSG_DONTWAIT as _) };

                if count < 0 { Err(io::Error::last_os_error()) } else { Ok(count as usize) }
            });

            match result {
                Ok(0) => break,
                Ok(count) => {
                    self.sent += count as u64;

                    done += count;
                }
                Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
                Err(error) if error.kind() == io::ErrorKind::WouldBlock => break,
                Err(_) => {
                    // An error is reported for the first datagram of the range only: that one is lost, the rest go on.
                    self.dropped += 1;

                    done += 1;
                }
            }
        }

        self.dropped += (self.count - done) as u64;
        self.count = 0;
    }

    /// Sends everything queued. Never waits: what the system will not take now is dropped and counted.
    #[cfg(not(target_os = "linux"))]
    pub fn flush(&mut self, socket: &UdpSocket) {
        for index in 0..self.count {
            match socket.send_to(&self.buffers[index][..self.lengths[index]], SocketAddr::V4(self.addresses[index])) {
                Ok(_) => self.sent += 1,
                Err(_) => self.dropped += 1,
            }
        }

        self.count = 0;
    }
}

#[cfg(target_os = "linux")]
fn to_sockaddr(address: SocketAddrV4) -> libc::sockaddr_in {
    // SAFETY: zero is a valid sockaddr_in; the fields that matter are set below.
    let mut name: libc::sockaddr_in = unsafe { std::mem::zeroed() };

    name.sin_family = libc::AF_INET as libc::sa_family_t;
    name.sin_port = address.port().to_be();
    name.sin_addr = libc::in_addr { s_addr: u32::from(*address.ip()).to_be() };

    name
}

#[cfg(target_os = "linux")]
fn from_sockaddr(name: &libc::sockaddr_in) -> SocketAddrV4 {
    SocketAddrV4::new(Ipv4Addr::from(u32::from_be(name.sin_addr.s_addr)), u16::from_be(name.sin_port))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    fn wait_for(batch: &mut RecvBatch, socket: &UdpSocket, wanted: usize) -> Vec<(Vec<u8>, SocketAddrV4)> {
        let mut got = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(5);

        while got.len() < wanted && Instant::now() < deadline {
            let count = batch.receive(socket).unwrap();

            for index in 0..count {
                let (bytes, from) = batch.datagram(index);

                got.push((bytes.to_vec(), from));
            }

            if count == 0 {
                std::thread::sleep(Duration::from_millis(2));
            }
        }

        got
    }

    #[test]
    fn a_batch_sent_is_a_batch_received_with_contents_and_senders_intact() {
        let a = bind("127.0.0.1:0".parse().unwrap()).unwrap();
        let b = bind("127.0.0.1:0".parse().unwrap()).unwrap();
        let (a_address, b_address) = (local_address(&a).unwrap(), local_address(&b).unwrap());

        let mut out = SendBatch::new();
        let mut incoming = RecvBatch::new();

        // More than one batch, of different lengths, so that the flush in the middle and the bookkeeping are exercised.
        let total = BATCH * 2 + 5;

        for number in 0..total {
            out.push(&a, b_address, |buffer| {
                let length = 10 + number * 7;

                buffer[..length].fill(number as u8);

                length
            });
        }

        out.push(&a, b_address, |_| 0); // nothing queued
        out.flush(&a);

        assert!(out.is_empty());
        assert_eq!(out.sent, total as u64);
        assert_eq!(out.dropped, 0);

        let got = wait_for(&mut incoming, &b, total);

        assert_eq!(got.len(), total);

        for (number, (bytes, from)) in got.iter().enumerate() {
            assert_eq!(bytes.len(), 10 + number * 7);
            assert!(bytes.iter().all(|&byte| byte == number as u8));
            assert_eq!(*from, a_address);
        }

        // Nothing waiting is not an error.
        assert_eq!(incoming.receive(&b).unwrap(), 0);
    }

    #[test]
    fn a_datagram_larger_than_any_frame_does_not_stop_the_ones_behind_it() {
        let a = bind("127.0.0.1:0".parse().unwrap()).unwrap();
        let b = bind("127.0.0.1:0".parse().unwrap()).unwrap();
        let b_address = SocketAddr::V4(local_address(&b).unwrap());

        a.send_to(&vec![1u8; BUFFER + 500], b_address).unwrap();
        a.send_to(&[2u8; 100], b_address).unwrap();

        // The large one is cut to the buffer (Linux) or dropped by the system (Windows); the small one arrives.
        let mut incoming = RecvBatch::new();
        let mut got = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(5);

        while !got.iter().any(|(bytes, _): &(Vec<u8>, SocketAddrV4)| bytes.len() == 100 && bytes[0] == 2) {
            assert!(Instant::now() < deadline, "the datagram behind the large one never arrived");

            got.extend(wait_for(&mut incoming, &b, 1));
        }

        assert!(got.iter().all(|(bytes, _)| bytes.len() <= BUFFER));
    }
}
