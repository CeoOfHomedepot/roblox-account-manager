//! Who is sending, whether their frames are genuine, and how fast they may send.

use std::collections::{HashMap, HashSet};
use std::time::{Duration, Instant};

use crate::proto::{self, HmacSha256, MasterKey, RELAY_USER};

/// What a relay remembers about one user. Only ever created for a user who has sent a frame with a valid tag,
/// so nobody without a token can make the relay remember anything.
pub struct User {
    mac: HmacSha256,
    allowance: f64,
    refilled: Instant,
    last_notice: Option<Instant>,
    pub exit_sessions: u32,
    pub entry_sessions: u32,
}

pub struct Users {
    master: MasterKey,
    known: HashMap<u32, User>,
    revoked: HashSet<u32>,
    rate: f64,
    burst: f64,
}

impl Users {
    pub fn new(master: MasterKey, revoked: HashSet<u32>, packets_per_second: u32, burst: u32) -> Users {
        Users { master, known: HashMap::new(), revoked, rate: packets_per_second as f64, burst: burst.max(1) as f64 }
    }

    pub fn configure(&mut self, revoked: HashSet<u32>, packets_per_second: u32, burst: u32) {
        self.revoked = revoked;
        self.rate = packets_per_second as f64;
        self.burst = burst.max(1) as f64;
    }

    /// Whether the frame's tag was made with this user's key. Remembers nothing about a user until one is.
    pub fn authenticate(&mut self, user: u32, frame: &[u8], now: Instant) -> bool {
        if let Some(known) = self.known.get(&user) {
            return proto::verify(frame, &known.mac);
        }

        let mac = self.master.user_key(user).mac();

        if !proto::verify(frame, &mac) {
            return false;
        }

        self.known.insert(user, User { mac, allowance: self.burst, refilled: now, last_notice: None, exit_sessions: 0, entry_sessions: 0 });

        true
    }

    pub fn is_revoked(&self, user: u32) -> bool {
        self.revoked.contains(&user)
    }

    /// The key state for sealing frames to a user who has authenticated.
    pub fn mac(&self, user: u32) -> Option<&HmacSha256> {
        self.known.get(&user).map(|known| &known.mac)
    }

    pub fn get(&mut self, user: u32) -> Option<&mut User> {
        self.known.get_mut(&user)
    }

    /// Takes one frame out of the user's allowance. False when it is used up: the frame is to be dropped.
    pub fn admit(&mut self, user: u32, now: Instant) -> bool {
        // The relays' own probes are few and come from servers the operator runs.
        if user == RELAY_USER {
            return true;
        }

        let (rate, burst) = (self.rate, self.burst);

        let Some(known) = self.known.get_mut(&user) else { return false };

        let elapsed = now.saturating_duration_since(known.refilled).as_secs_f64();

        known.allowance = (known.allowance + elapsed * rate).min(burst);
        known.refilled = now;

        if known.allowance < 1.0 {
            return false;
        }

        known.allowance -= 1.0;

        true
    }

    /// Whether the user may be sent a refusal now. At most one a second, so refusing never becomes a way of sending traffic.
    pub fn may_notify(&mut self, user: u32, now: Instant) -> bool {
        let Some(known) = self.known.get_mut(&user) else { return false };

        if known.last_notice.is_some_and(|last| now.saturating_duration_since(last) < Duration::from_secs(1)) {
            return false;
        }

        known.last_notice = Some(now);

        true
    }

    pub fn known(&self) -> usize {
        self.known.len()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::proto::{FrameType, Header, OVERHEAD};

    fn frame(master: &MasterKey, user: u32) -> Vec<u8> {
        let mut frame = vec![0u8; OVERHEAD];

        proto::write_frame(&mut frame, &Header::new(FrameType::Probe, user, 1), 0, &master.user_key(user).mac());

        frame
    }

    #[test]
    fn only_a_valid_tag_makes_the_relay_remember_a_user() {
        let master = MasterKey::generate();
        let mut users = Users::new(master.clone(), HashSet::new(), 100, 100);
        let now = Instant::now();

        // A flood of made-up users with tags from the wrong key leaves nothing behind.
        let stranger = MasterKey::generate();

        for user in 1..500 {
            assert!(!users.authenticate(user, &frame(&stranger, user), now));
        }

        assert_eq!(users.known(), 0);
        assert!(users.authenticate(7, &frame(&master, 7), now));
        assert!(users.authenticate(7, &frame(&master, 7), now));
        assert_eq!(users.known(), 1);

        // One user's frame is not another's.
        let mut forged = frame(&master, 7);

        forged[4..8].copy_from_slice(&8u32.to_be_bytes());

        assert!(!users.authenticate(8, &forged, now));
        assert_eq!(users.known(), 1);
    }

    #[test]
    fn a_user_gets_a_burst_and_then_a_steady_rate() {
        let master = MasterKey::generate();
        let mut users = Users::new(master.clone(), HashSet::new(), 100, 20);
        let start = Instant::now();

        assert!(users.authenticate(7, &frame(&master, 7), start));

        let admitted = (0..50).filter(|_| users.admit(7, start)).count();

        assert_eq!(admitted, 20);

        // Half a second later, half a second's worth is back, and never more than the burst.
        let later = start + Duration::from_millis(500);

        assert_eq!((0..100).filter(|_| users.admit(7, later)).count(), 20);

        let much_later = later + Duration::from_millis(100);

        assert_eq!((0..100).filter(|_| users.admit(7, much_later)).count(), 10);

        // Someone the relay has never authenticated has no allowance at all.
        assert!(!users.admit(99, start));
    }

    #[test]
    fn refusals_are_sent_at_most_once_a_second_per_user() {
        let master = MasterKey::generate();
        let mut users = Users::new(master.clone(), HashSet::from([7]), 100, 100);
        let start = Instant::now();

        assert!(users.authenticate(7, &frame(&master, 7), start));
        assert!(users.is_revoked(7));
        assert!(!users.is_revoked(8));

        assert!(users.may_notify(7, start));
        assert!(!users.may_notify(7, start + Duration::from_millis(900)));
        assert!(users.may_notify(7, start + Duration::from_millis(1100)));
    }
}
