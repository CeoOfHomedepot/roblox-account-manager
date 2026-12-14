//! A C interface over BoringTun's `Tunn` for RAM.NetRouting (Backends/WireGuard/WireGuardNative.cs is the other side).
//!
//! One `RamWgTunnel` is one WireGuard peer session. The functions never do I/O: the caller hands in a packet and a
//! destination buffer, and the return code says what to do with what was written there:
//!
//! * `RAMWG_DONE`: nothing to do.
//! * `RAMWG_WRITE_TO_NETWORK`: send the buffer to the peer's endpoint over UDP.
//! * `RAMWG_WRITE_TO_TUNNEL_V4` / `_V6`: the buffer is a decrypted IP packet for the local side.
//! * negative: an error; see the `RAMWG_ERR_*` constants.
//!
//! Every function may be called from any thread. Calls on one tunnel are serialised by a mutex inside it.

use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::Mutex;
use std::{ptr, slice};

use boringtun::noise::errors::WireGuardError;
use boringtun::noise::{Tunn, TunnResult};
use boringtun::x25519::{PublicKey, StaticSecret};

/// Bumped whenever a signature or a constant below changes, so the managed side can refuse a mismatched DLL.
pub const RAMWG_ABI_VERSION: u32 = 1;

pub const RAMWG_DONE: i32 = 0;
pub const RAMWG_WRITE_TO_NETWORK: i32 = 1;
pub const RAMWG_WRITE_TO_TUNNEL_V4: i32 = 4;
pub const RAMWG_WRITE_TO_TUNNEL_V6: i32 = 6;

/// A null pointer or a length that cannot be right.
pub const RAMWG_ERR_ARGUMENT: i32 = -1;
/// The destination buffer is too small for what this call may need to write.
pub const RAMWG_ERR_BUFFER: i32 = -2;
/// The library panicked (a bug); the tunnel should be thrown away.
pub const RAMWG_ERR_PANIC: i32 = -3;
/// WireGuard protocol errors are `RAMWG_ERR_WIREGUARD - n`, `n` being the position of the error in BoringTun's
/// `WireGuardError` (0 = DestinationBufferTooSmall ... 16 = UnderLoad, 99 = one this library does not know).
pub const RAMWG_ERR_WIREGUARD: i32 = -100;

/// The largest message WireGuard writes on its own account (a handshake initiation).
const HANDSHAKE_INIT_SIZE: usize = 148;
/// What encryption adds to a packet: a 16-byte header and a 16-byte authentication tag.
const DATA_OVERHEAD: usize = 32;

const KEY_SIZE: usize = 32;

pub struct RamWgTunnel {
    tunn: Mutex<Tunn>,
}

#[repr(C)]
pub struct RamWgStats {
    /// Seconds since the last completed handshake, or -1 if there has not been one.
    pub seconds_since_handshake: i64,
    pub tx_bytes: u64,
    pub rx_bytes: u64,
    pub estimated_loss: f32,
    /// BoringTun's round-trip estimate in milliseconds, or -1 if it has none yet.
    pub estimated_rtt_ms: i32,
}

#[no_mangle]
pub extern "C" fn ramwg_abi_version() -> u32 {
    RAMWG_ABI_VERSION
}

/// Derives the public key that belongs to a private key. Both are 32 raw bytes.
///
/// # Safety
/// `private_key` must point to 32 readable bytes and `public_key` to 32 writable bytes.
#[no_mangle]
pub unsafe extern "C" fn ramwg_public_key(private_key: *const u8, public_key: *mut u8) -> i32 {
    if private_key.is_null() || public_key.is_null() {
        return RAMWG_ERR_ARGUMENT;
    }

    guard(|| {
        let secret = StaticSecret::from(read_key(private_key));
        let public = PublicKey::from(&secret);

        ptr::copy_nonoverlapping(public.as_bytes().as_ptr(), public_key, KEY_SIZE);

        RAMWG_DONE
    })
}

/// Creates a tunnel to one peer. Keys are 32 raw bytes each; `preshared_key` may be null.
/// `keepalive_seconds` of 0 turns persistent keep-alives off. `index` tells this tunnel's sessions apart from
/// others on the same socket; any value that is unique within the process will do.
///
/// Returns null on bad arguments. Free the result with `ramwg_tunnel_free`.
///
/// # Safety
/// The key pointers must each point to 32 readable bytes (or be null where allowed).
#[no_mangle]
pub unsafe extern "C" fn ramwg_tunnel_new(
    private_key: *const u8,
    peer_public_key: *const u8,
    preshared_key: *const u8,
    keepalive_seconds: u16,
    index: u32,
) -> *mut RamWgTunnel {
    if private_key.is_null() || peer_public_key.is_null() {
        return ptr::null_mut();
    }

    let created = catch_unwind(AssertUnwindSafe(|| {
        let secret = StaticSecret::from(read_key(private_key));
        let peer = PublicKey::from(read_key(peer_public_key));
        let preshared = if preshared_key.is_null() { None } else { Some(read_key(preshared_key)) };
        let keepalive = if keepalive_seconds == 0 { None } else { Some(keepalive_seconds) };

        Tunn::new(secret, peer, preshared, keepalive, index, None)
    }));

    match created {
        Ok(tunn) => Box::into_raw(Box::new(RamWgTunnel { tunn: Mutex::new(tunn) })),
        Err(_) => ptr::null_mut(),
    }
}

/// Frees a tunnel. Null is ignored. The caller must make sure no other call on the tunnel is running or follows.
///
/// # Safety
/// `tunnel` must be null or a pointer from `ramwg_tunnel_new` that has not been freed.
#[no_mangle]
pub unsafe extern "C" fn ramwg_tunnel_free(tunnel: *mut RamWgTunnel) {
    if !tunnel.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(tunnel))));
    }
}

/// Encrypts one IP packet for the peer. `dst` must hold at least `src_len + 32` bytes and never fewer than 148,
/// because without a session the call writes a handshake initiation instead (and keeps the packet to send once
/// the handshake completes).
///
/// # Safety
/// `src` must point to `src_len` readable bytes, `dst` to `dst_capacity` writable bytes that do not overlap `src`,
/// and `written` to a writable `usize`.
#[no_mangle]
pub unsafe extern "C" fn ramwg_encapsulate(
    tunnel: *const RamWgTunnel,
    src: *const u8,
    src_len: usize,
    dst: *mut u8,
    dst_capacity: usize,
    written: *mut usize,
) -> i32 {
    if tunnel.is_null() || src.is_null() || dst.is_null() || written.is_null() {
        return RAMWG_ERR_ARGUMENT;
    }

    *written = 0;

    if dst_capacity < HANDSHAKE_INIT_SIZE || dst_capacity < src_len.saturating_add(DATA_OVERHEAD) {
        return RAMWG_ERR_BUFFER;
    }

    with_tunnel(tunnel, dst, dst_capacity, written, |tunn, out| {
        tunn.encapsulate(slice::from_raw_parts(src, src_len), out)
    })
}

/// Processes one UDP datagram received from the peer. Pass `src_len` 0 to flush: after this function returns
/// `RAMWG_WRITE_TO_NETWORK`, call it again with an empty datagram until it returns `RAMWG_DONE`, sending whatever
/// each call writes (those are the packets that waited for the handshake).
///
/// # Safety
/// As for `ramwg_encapsulate`; `src` may be null when `src_len` is 0.
#[no_mangle]
pub unsafe extern "C" fn ramwg_decapsulate(
    tunnel: *const RamWgTunnel,
    src: *const u8,
    src_len: usize,
    dst: *mut u8,
    dst_capacity: usize,
    written: *mut usize,
) -> i32 {
    if tunnel.is_null() || dst.is_null() || written.is_null() || (src.is_null() && src_len != 0) {
        return RAMWG_ERR_ARGUMENT;
    }

    *written = 0;

    if dst_capacity < HANDSHAKE_INIT_SIZE || dst_capacity < src_len {
        return RAMWG_ERR_BUFFER;
    }

    with_tunnel(tunnel, dst, dst_capacity, written, |tunn, out| {
        let datagram: &[u8] = if src_len == 0 { &[] } else { slice::from_raw_parts(src, src_len) };

        tunn.decapsulate(None, datagram, out)
    })
}

/// Runs the protocol's timers: handshake retries, key rotation, keep-alives. Call it about four times a second.
///
/// # Safety
/// `dst` must point to `dst_capacity` writable bytes (at least 148) and `written` to a writable `usize`.
#[no_mangle]
pub unsafe extern "C" fn ramwg_tick(
    tunnel: *const RamWgTunnel,
    dst: *mut u8,
    dst_capacity: usize,
    written: *mut usize,
) -> i32 {
    if tunnel.is_null() || dst.is_null() || written.is_null() {
        return RAMWG_ERR_ARGUMENT;
    }

    *written = 0;

    if dst_capacity < HANDSHAKE_INIT_SIZE {
        return RAMWG_ERR_BUFFER;
    }

    with_tunnel(tunnel, dst, dst_capacity, written, |tunn, out| tunn.update_timers(out))
}

/// Writes a handshake initiation. With `force` 0 nothing is written while a handshake is already under way.
///
/// # Safety
/// As for `ramwg_tick`.
#[no_mangle]
pub unsafe extern "C" fn ramwg_handshake(
    tunnel: *const RamWgTunnel,
    dst: *mut u8,
    dst_capacity: usize,
    written: *mut usize,
    force: u8,
) -> i32 {
    if tunnel.is_null() || dst.is_null() || written.is_null() {
        return RAMWG_ERR_ARGUMENT;
    }

    *written = 0;

    if dst_capacity < HANDSHAKE_INIT_SIZE {
        return RAMWG_ERR_BUFFER;
    }

    with_tunnel(tunnel, dst, dst_capacity, written, |tunn, out| {
        tunn.format_handshake_initiation(out, force != 0)
    })
}

/// # Safety
/// `tunnel` must be a live tunnel and `stats` must point to a writable `RamWgStats`.
#[no_mangle]
pub unsafe extern "C" fn ramwg_stats(tunnel: *const RamWgTunnel, stats: *mut RamWgStats) -> i32 {
    if tunnel.is_null() || stats.is_null() {
        return RAMWG_ERR_ARGUMENT;
    }

    guard(|| {
        let tunn = match (*tunnel).tunn.lock() {
            Ok(tunn) => tunn,
            Err(_) => return RAMWG_ERR_PANIC,
        };

        let (since_handshake, tx_bytes, rx_bytes, estimated_loss, estimated_rtt) = tunn.stats();

        ptr::write(
            stats,
            RamWgStats {
                seconds_since_handshake: since_handshake.map_or(-1, |d| d.as_secs() as i64),
                tx_bytes: tx_bytes as u64,
                rx_bytes: rx_bytes as u64,
                estimated_loss,
                estimated_rtt_ms: estimated_rtt.map_or(-1, |ms| ms as i32),
            },
        );

        RAMWG_DONE
    })
}

unsafe fn read_key(key: *const u8) -> [u8; KEY_SIZE] {
    let mut bytes = [0u8; KEY_SIZE];

    ptr::copy_nonoverlapping(key, bytes.as_mut_ptr(), KEY_SIZE);

    bytes
}

/// Runs `body`, turning a panic into `RAMWG_ERR_PANIC`: unwinding into the caller's runtime would abort the process.
fn guard(body: impl FnOnce() -> i32) -> i32 {
    catch_unwind(AssertUnwindSafe(body)).unwrap_or(RAMWG_ERR_PANIC)
}

/// Locks the tunnel, runs one BoringTun operation that writes into `dst`, and reports the outcome in the terms
/// of this interface. Whatever was written always ends up at the start of `dst`.
unsafe fn with_tunnel<F>(
    tunnel: *const RamWgTunnel,
    dst: *mut u8,
    dst_capacity: usize,
    written: *mut usize,
    operation: F,
) -> i32
where
    F: for<'a> FnOnce(&mut Tunn, &'a mut [u8]) -> TunnResult<'a>,
{
    guard(|| {
        let mut tunn = match (*tunnel).tunn.lock() {
            Ok(tunn) => tunn,
            // A panic while the lock was held: the session state can no longer be trusted.
            Err(_) => return RAMWG_ERR_PANIC,
        };

        let (code, start, length) = match operation(&mut *tunn, slice::from_raw_parts_mut(dst, dst_capacity)) {
            TunnResult::Done => return RAMWG_DONE,
            TunnResult::Err(error) => return RAMWG_ERR_WIREGUARD - error_index(&error),
            TunnResult::WriteToNetwork(out) => (RAMWG_WRITE_TO_NETWORK, out.as_ptr(), out.len()),
            TunnResult::WriteToTunnelV4(out, _) => (RAMWG_WRITE_TO_TUNNEL_V4, out.as_ptr(), out.len()),
            TunnResult::WriteToTunnelV6(out, _) => (RAMWG_WRITE_TO_TUNNEL_V6, out.as_ptr(), out.len()),
        };

        // BoringTun returns a slice of `dst`. It starts at the beginning today; this keeps the promise if it ever does not.
        if start != dst as *const u8 {
            ptr::copy(start, dst, length);
        }

        *written = length;

        code
    })
}

fn error_index(error: &WireGuardError) -> i32 {
    match error {
        WireGuardError::DestinationBufferTooSmall => 0,
        WireGuardError::IncorrectPacketLength => 1,
        WireGuardError::UnexpectedPacket => 2,
        WireGuardError::WrongPacketType => 3,
        WireGuardError::WrongIndex => 4,
        WireGuardError::WrongKey => 5,
        WireGuardError::InvalidTai64nTimestamp => 6,
        WireGuardError::WrongTai64nTimestamp => 7,
        WireGuardError::InvalidMac => 8,
        WireGuardError::InvalidAeadTag => 9,
        WireGuardError::InvalidCounter => 10,
        WireGuardError::DuplicateCounter => 11,
        WireGuardError::InvalidPacket => 12,
        WireGuardError::NoCurrentSession => 13,
        WireGuardError::LockFailed => 14,
        WireGuardError::ConnectionExpired => 15,
        WireGuardError::UnderLoad => 16,
        #[allow(unreachable_patterns)]
        _ => 99,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const BUFFER: usize = 2048;

    struct Peer {
        tunnel: *mut RamWgTunnel,
        public: [u8; KEY_SIZE],
    }

    unsafe fn keypair(seed: u8) -> ([u8; KEY_SIZE], [u8; KEY_SIZE]) {
        let private = [seed; KEY_SIZE];
        let mut public = [0u8; KEY_SIZE];

        assert_eq!(ramwg_public_key(private.as_ptr(), public.as_mut_ptr()), RAMWG_DONE);

        (private, public)
    }

    unsafe fn pair() -> (Peer, Peer) {
        let (private_a, public_a) = keypair(0x11);
        let (private_b, public_b) = keypair(0x22);

        let a = ramwg_tunnel_new(private_a.as_ptr(), public_b.as_ptr(), ptr::null(), 0, 1);
        let b = ramwg_tunnel_new(private_b.as_ptr(), public_a.as_ptr(), ptr::null(), 0, 2);

        assert!(!a.is_null() && !b.is_null());

        (Peer { tunnel: a, public: public_a }, Peer { tunnel: b, public: public_b })
    }

    /// A minimal IPv4 UDP packet: BoringTun reads the header's length field to trim what it decrypted.
    fn ipv4_packet(payload: &[u8]) -> Vec<u8> {
        let total = 28 + payload.len();
        let mut packet = vec![0u8; total];

        packet[0] = 0x45;
        packet[2] = (total >> 8) as u8;
        packet[3] = total as u8;
        packet[8] = 64;
        packet[9] = 17;
        packet[12..16].copy_from_slice(&[10, 0, 0, 2]);
        packet[16..20].copy_from_slice(&[10, 0, 0, 1]);
        packet[24] = ((8 + payload.len()) >> 8) as u8;
        packet[25] = (8 + payload.len()) as u8;
        packet[28..].copy_from_slice(payload);

        packet
    }

    unsafe fn decapsulate(peer: &Peer, datagram: &[u8]) -> (i32, Vec<u8>) {
        let mut out = vec![0u8; BUFFER];
        let mut written = 0usize;
        let code = ramwg_decapsulate(peer.tunnel, datagram.as_ptr(), datagram.len(), out.as_mut_ptr(), out.len(), &mut written);

        out.truncate(written);

        (code, out)
    }

    unsafe fn handshake(a: &Peer, b: &Peer) {
        let mut out = vec![0u8; BUFFER];
        let mut written = 0usize;

        assert_eq!(ramwg_handshake(a.tunnel, out.as_mut_ptr(), out.len(), &mut written, 1), RAMWG_WRITE_TO_NETWORK);
        assert_eq!(written, HANDSHAKE_INIT_SIZE);

        let (code, response) = decapsulate(b, &out[..written]);
        assert_eq!(code, RAMWG_WRITE_TO_NETWORK);

        // The initiator confirms the session with a keep-alive, which the responder consumes silently.
        let (code, keepalive) = decapsulate(a, &response);
        assert_eq!(code, RAMWG_WRITE_TO_NETWORK);

        let (code, _) = decapsulate(b, &keepalive);
        assert_eq!(code, RAMWG_DONE);
    }

    #[test]
    fn abi_version_is_reported() {
        assert_eq!(ramwg_abi_version(), RAMWG_ABI_VERSION);
    }

    #[test]
    fn public_keys_differ_per_private_key() {
        unsafe {
            let (a, b) = pair();

            assert_ne!(a.public, b.public);
            assert_ne!(a.public, [0u8; KEY_SIZE]);

            ramwg_tunnel_free(a.tunnel);
            ramwg_tunnel_free(b.tunnel);
        }
    }

    #[test]
    fn packets_cross_the_tunnel_in_both_directions() {
        unsafe {
            let (a, b) = pair();

            handshake(&a, &b);

            for (from, to, text) in [(&a, &b, &b"client to server"[..]), (&b, &a, &b"server to client"[..])] {
                let packet = ipv4_packet(text);
                let mut wire = vec![0u8; BUFFER];
                let mut written = 0usize;

                let code = ramwg_encapsulate(from.tunnel, packet.as_ptr(), packet.len(), wire.as_mut_ptr(), wire.len(), &mut written);

                assert_eq!(code, RAMWG_WRITE_TO_NETWORK);
                assert_eq!(written, packet.len() + DATA_OVERHEAD);

                let (code, plain) = decapsulate(to, &wire[..written]);

                assert_eq!(code, RAMWG_WRITE_TO_TUNNEL_V4);
                assert_eq!(plain, packet);
            }

            let mut stats = RamWgStats { seconds_since_handshake: 0, tx_bytes: 0, rx_bytes: 0, estimated_loss: 0.0, estimated_rtt_ms: 0 };

            assert_eq!(ramwg_stats(a.tunnel, &mut stats), RAMWG_DONE);
            assert!(stats.seconds_since_handshake >= 0);

            ramwg_tunnel_free(a.tunnel);
            ramwg_tunnel_free(b.tunnel);
        }
    }

    #[test]
    fn a_packet_sent_before_the_handshake_is_delivered_after_it() {
        unsafe {
            let (a, b) = pair();
            let packet = ipv4_packet(b"queued");
            let mut wire = vec![0u8; BUFFER];
            let mut written = 0usize;

            // No session yet: the packet is kept and a handshake initiation comes out instead.
            let code = ramwg_encapsulate(a.tunnel, packet.as_ptr(), packet.len(), wire.as_mut_ptr(), wire.len(), &mut written);

            assert_eq!(code, RAMWG_WRITE_TO_NETWORK);
            assert_eq!(written, HANDSHAKE_INIT_SIZE);

            let (code, response) = decapsulate(&b, &wire[..written]);
            assert_eq!(code, RAMWG_WRITE_TO_NETWORK);

            // The response completes the session. The first thing out is the keep-alive that confirms it...
            let (code, keepalive) = decapsulate(&a, &response);
            assert_eq!(code, RAMWG_WRITE_TO_NETWORK);

            let (code, _) = decapsulate(&b, &keepalive);
            assert_eq!(code, RAMWG_DONE);

            // ...and flushing with an empty datagram releases the packet that was waiting, then reports DONE.
            let (code, queued) = decapsulate(&a, &[]);
            assert_eq!(code, RAMWG_WRITE_TO_NETWORK);

            let (code, plain) = decapsulate(&b, &queued);
            assert_eq!(code, RAMWG_WRITE_TO_TUNNEL_V4);
            assert_eq!(plain, packet);

            let (code, _) = decapsulate(&a, &[]);
            assert_eq!(code, RAMWG_DONE);

            ramwg_tunnel_free(a.tunnel);
            ramwg_tunnel_free(b.tunnel);
        }
    }

    #[test]
    fn small_buffers_and_null_pointers_are_refused() {
        unsafe {
            let (a, b) = pair();
            let packet = ipv4_packet(b"x");
            let mut small = [0u8; 64];
            let mut written = 7usize;

            assert_eq!(ramwg_encapsulate(a.tunnel, packet.as_ptr(), packet.len(), small.as_mut_ptr(), small.len(), &mut written), RAMWG_ERR_BUFFER);
            assert_eq!(written, 0);
            assert_eq!(ramwg_encapsulate(ptr::null(), packet.as_ptr(), packet.len(), small.as_mut_ptr(), small.len(), &mut written), RAMWG_ERR_ARGUMENT);
            assert_eq!(ramwg_tick(a.tunnel, small.as_mut_ptr(), small.len(), &mut written), RAMWG_ERR_BUFFER);
            assert!(ramwg_tunnel_new(ptr::null(), b.public.as_ptr(), ptr::null(), 0, 3).is_null());

            ramwg_tunnel_free(a.tunnel);
            ramwg_tunnel_free(b.tunnel);
            ramwg_tunnel_free(ptr::null_mut());
        }
    }

    #[test]
    fn garbage_from_the_network_is_an_error_not_a_crash() {
        unsafe {
            let (a, b) = pair();

            handshake(&a, &b);

            let (code, out) = decapsulate(&a, &[0xFFu8; 96]);

            assert!(code <= RAMWG_ERR_WIREGUARD, "expected a WireGuard error, got {code}");
            assert!(out.is_empty());

            ramwg_tunnel_free(a.tunnel);
            ramwg_tunnel_free(b.tunnel);
        }
    }
}
