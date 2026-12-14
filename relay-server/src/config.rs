//! What a relay is told to be: its role, its limits, where an exit may send and where an entry may forward.

use std::collections::HashSet;
use std::fmt;
use std::net::{Ipv4Addr, SocketAddrV4};
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::Deserialize;

use crate::proto::MasterKey;

pub const DEFAULT_PORT: u16 = 41820;

/// The environment variable that may hold the master key instead of a key file.
pub const MASTER_KEY_VARIABLE: &str = "RAM_RELAY_MASTER_KEY";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Role {
    /// Near the players: takes their frames and passes them on to an exit, and the exit's answers back.
    Entry,
    /// Near the game servers: the one place a session's game traffic leaves from and returns to.
    Exit,
    Both,
}

impl Role {
    pub fn is_entry(self) -> bool {
        self != Role::Exit
    }

    pub fn is_exit(self) -> bool {
        self != Role::Entry
    }
}

#[derive(Clone, Debug)]
pub struct Limits {
    /// Sessions the relay serves at once, in each role. An exit session costs one UDP socket.
    pub max_sessions: usize,
    pub max_sessions_per_user: u32,
    /// Frames per second one user may send, every copy counted, and how many may come in one burst.
    pub packets_per_second: u32,
    pub burst: u32,
    /// A session whose client has been silent this long on every path is closed.
    pub idle_timeout: Duration,
    /// A path the client has been silent on this long gets no more copies until it is heard from again.
    pub path_timeout: Duration,
    /// How far a client's clock may be from the relay's when it opens a session or asks a question. This is
    /// what stops a recording of old traffic from being played back at the relay later.
    pub max_clock_difference: Duration,
}

impl Default for Limits {
    fn default() -> Limits {
        Limits {
            max_sessions: 4096,
            max_sessions_per_user: 64,
            packets_per_second: 4000,
            burst: 8000,
            idle_timeout: Duration::from_secs(60),
            path_timeout: Duration::from_secs(10),
            max_clock_difference: Duration::from_secs(600),
        }
    }
}

/// The only addresses an exit sends game traffic to. An exit is not a proxy: whatever is not on the list, and
/// not on a port in the range, is refused.
#[derive(Clone, Debug, Default)]
pub struct Allowlist {
    networks: Vec<(u32, u32)>,
}

impl Allowlist {
    /// Parses one network per line, as `a.b.c.d/len`; `#` starts a comment.
    pub fn parse(text: &str) -> Result<Allowlist, ConfigError> {
        let mut networks = Vec::new();

        for (number, line) in text.lines().enumerate() {
            let line = line.split('#').next().unwrap_or("").trim();

            if line.is_empty() {
                continue;
            }

            let bad = || ConfigError(format!("allowlist line {}: '{line}' is not a network written as a.b.c.d/len", number + 1));
            let (address, length) = line.split_once('/').unwrap_or((line, "32"));
            let address: Ipv4Addr = address.trim().parse().map_err(|_| bad())?;
            let length: u32 = length.trim().parse().map_err(|_| bad())?;

            if length > 32 {
                return Err(bad());
            }

            // A /0 would be "everywhere", which is exactly what an exit must never be.
            if length < 8 {
                return Err(ConfigError(format!("allowlist line {}: '{line}' covers more than a /8, which no game operator's network does", number + 1)));
            }

            let mask = u32::MAX << (32 - length);

            networks.push((u32::from(address) & mask, mask));
        }

        Ok(Allowlist { networks })
    }

    pub fn contains(&self, address: u32) -> bool {
        self.networks.iter().any(|&(network, mask)| address & mask == network)
    }

    pub fn len(&self) -> usize {
        self.networks.len()
    }

    pub fn is_empty(&self) -> bool {
        self.networks.is_empty()
    }
}

#[derive(Clone, Debug)]
pub struct Config {
    pub role: Role,
    /// The relay's number, unique among the operator's relays. Clients and entries name an exit by it.
    pub id: u16,
    pub listen: SocketAddrV4,
    pub master: MasterKey,
    /// Users whose tokens no longer work.
    pub revoked: HashSet<u32>,
    pub limits: Limits,

    /// Exit: where game traffic may go.
    pub allow: Allowlist,
    pub first_port: u16,
    pub last_port: u16,
    /// Exit: the local address game traffic leaves from, on a server that has several.
    pub source: Option<Ipv4Addr>,

    /// Entry: the exits it forwards to, by number, and no others.
    pub exits: Vec<(u16, SocketAddrV4)>,
    pub probe_interval: Duration,
}

impl Config {
    /// A relay with default limits and nothing it may reach yet.
    pub fn new(role: Role, id: u16, listen: SocketAddrV4, master: MasterKey) -> Config {
        Config {
            role,
            id,
            listen,
            master,
            revoked: HashSet::new(),
            limits: Limits::default(),
            allow: Allowlist::default(),
            first_port: 49152,
            last_port: 65535,
            source: None,
            exits: Vec::new(),
            probe_interval: Duration::from_secs(1),
        }
    }

    pub fn allows(&self, address: u32, port: u16) -> bool {
        port >= self.first_port && port <= self.last_port && self.allow.contains(address)
    }

    /// Reads a configuration file. Paths inside it are relative to the file itself.
    pub fn load(path: &Path) -> Result<Config, ConfigError> {
        let text = std::fs::read_to_string(path).map_err(|error| ConfigError(format!("{}: {error}", path.display())))?;
        let raw: RawConfig = toml::from_str(&text).map_err(|error| ConfigError(format!("{}: {error}", path.display())))?;
        let directory = path.parent().map(Path::to_path_buf).unwrap_or_default();
        let resolve = |file: &str| -> PathBuf { if Path::new(file).is_absolute() { PathBuf::from(file) } else { directory.join(file) } };

        let role = match raw.role.to_ascii_lowercase().as_str() {
            "entry" => Role::Entry,
            "exit" => Role::Exit,
            "both" => Role::Both,
            other => return Err(ConfigError(format!("role = \"{other}\": the role is \"entry\", \"exit\" or \"both\""))),
        };

        let listen = match raw.listen {
            Some(text) => text.parse().map_err(|_| ConfigError(format!("listen = \"{text}\": expected an IPv4 address and port, e.g. 0.0.0.0:{DEFAULT_PORT}")))?,
            None => SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, DEFAULT_PORT),
        };

        let master = match (&raw.master_key_file, std::env::var(MASTER_KEY_VARIABLE)) {
            (Some(file), _) => {
                let file = resolve(file);
                let text = std::fs::read_to_string(&file).map_err(|error| ConfigError(format!("master key file {}: {error}", file.display())))?;

                MasterKey::parse(&text).map_err(|error| ConfigError(format!("master key file {}: {error}", file.display())))?
            }
            (None, Ok(text)) if !text.trim().is_empty() => MasterKey::parse(&text).map_err(|error| ConfigError(format!("{MASTER_KEY_VARIABLE}: {error}")))?,
            _ => return Err(ConfigError(format!("no master key: set master_key_file, or the environment variable {MASTER_KEY_VARIABLE}"))),
        };

        let mut config = Config::new(role, raw.id.unwrap_or(0), listen, master);

        config.revoked = raw.revoked_users.unwrap_or_default().into_iter().collect();

        if let Some(limits) = raw.limits {
            let defaults = Limits::default();

            config.limits = Limits {
                max_sessions: limits.max_sessions.unwrap_or(defaults.max_sessions),
                max_sessions_per_user: limits.max_sessions_per_user.unwrap_or(defaults.max_sessions_per_user),
                packets_per_second: limits.packets_per_second.unwrap_or(defaults.packets_per_second),
                burst: limits.burst.or(limits.packets_per_second.map(|rate| rate.saturating_mul(2))).unwrap_or(defaults.burst),
                idle_timeout: limits.idle_timeout_secs.map(Duration::from_secs).unwrap_or(defaults.idle_timeout),
                path_timeout: limits.path_timeout_secs.map(Duration::from_secs).unwrap_or(defaults.path_timeout),
                max_clock_difference: limits.max_clock_difference_secs.map(Duration::from_secs).unwrap_or(defaults.max_clock_difference),
            };

            if config.limits.max_sessions == 0 || config.limits.max_sessions_per_user == 0 || config.limits.packets_per_second == 0 {
                return Err(ConfigError("[limits]: max_sessions, max_sessions_per_user and packets_per_second must be above 0".into()));
            }
        }

        if let Some(exit) = raw.exit {
            if let Some(file) = &exit.allow_file {
                let file = resolve(file);
                let text = std::fs::read_to_string(&file).map_err(|error| ConfigError(format!("allowlist {}: {error}", file.display())))?;

                config.allow = Allowlist::parse(&text).map_err(|error| ConfigError(format!("allowlist {}: {error}", file.display())))?;
            }

            if let Some(ports) = &exit.ports {
                let parsed = ports.split_once('-').and_then(|(first, last)| Some((first.trim().parse::<u16>().ok()?, last.trim().parse::<u16>().ok()?)));

                match parsed {
                    Some((first, last)) if first >= 1 && first <= last => {
                        config.first_port = first;
                        config.last_port = last;
                    }
                    _ => return Err(ConfigError(format!("[exit] ports = \"{ports}\": expected a range such as 49152-65535"))),
                }
            }

            if let Some(source) = &exit.source {
                config.source = Some(source.parse().map_err(|_| ConfigError(format!("[exit] source = \"{source}\": expected an IPv4 address of this server")))?);
            }
        }

        if let Some(entry) = raw.entry {
            for exit in entry.exits.unwrap_or_default() {
                let address: SocketAddrV4 = exit.address.parse().map_err(|_| ConfigError(format!("[entry] exits: \"{}\" is not an IPv4 address and port", exit.address)))?;

                if address.ip().is_unspecified() || address.port() == 0 {
                    return Err(ConfigError(format!("[entry] exits: \"{}\" is not an address a relay can be reached at", exit.address)));
                }

                config.exits.push((exit.id, address));
            }

            if let Some(interval) = entry.probe_interval_ms {
                config.probe_interval = Duration::from_millis(interval.clamp(100, 60_000));
            }
        }

        config.check()?;

        Ok(config)
    }

    /// The mistakes that would leave a relay running but useless, or open.
    pub fn check(&self) -> Result<(), ConfigError> {
        if self.role.is_exit() && self.allow.is_empty() {
            return Err(ConfigError("this relay is an exit but its allowlist is empty: set [exit] allow_file to the list of networks it may send game traffic to".into()));
        }

        if self.role.is_exit() && self.id == 0 {
            return Err(ConfigError("this relay is an exit but has no number: set id to a number from 1 to 65535 that no other relay of yours has".into()));
        }

        if self.role == Role::Entry && self.exits.is_empty() {
            return Err(ConfigError("this relay is an entry but has no exits: list them under [entry] exits".into()));
        }

        for (position, &(id, _)) in self.exits.iter().enumerate() {
            if id == 0 {
                return Err(ConfigError("[entry] exits: an exit's id is a number from 1 to 65535".into()));
            }

            if id == self.id {
                return Err(ConfigError(format!("[entry] exits: {id} is this relay's own id; a relay that is its own exit needs no entry for it")));
            }

            if self.exits[..position].iter().any(|&(earlier, _)| earlier == id) {
                return Err(ConfigError(format!("[entry] exits: the id {id} is listed twice")));
            }
        }

        if self.exits.len() > crate::relay::MAX_EXITS {
            return Err(ConfigError(format!("[entry] exits: at most {} exits", crate::relay::MAX_EXITS)));
        }

        Ok(())
    }

    /// One line for the log. Says nothing about the key.
    pub fn summary(&self) -> String {
        let mut text = format!("relay {}, role {:?}, listening on {} (UDP)", self.id, self.role, self.listen).to_lowercase();

        if self.role.is_exit() {
            text += &format!("; forwards to {} allowed networks, ports {}-{}", self.allow.len(), self.first_port, self.last_port);
        }

        if self.role.is_entry() {
            text += &format!("; {} exit(s)", self.exits.len());
        }

        text + &format!("; {} packets/s and {} sessions per user, {} sessions in all, {} revoked user(s)",
            self.limits.packets_per_second, self.limits.max_sessions_per_user, self.limits.max_sessions, self.revoked.len())
    }
}

#[derive(Debug)]
pub struct ConfigError(pub String);

impl fmt::Display for ConfigError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ConfigError {}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawConfig {
    role: String,
    id: Option<u16>,
    listen: Option<String>,
    master_key_file: Option<String>,
    revoked_users: Option<Vec<u32>>,
    limits: Option<RawLimits>,
    exit: Option<RawExit>,
    entry: Option<RawEntry>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawLimits {
    max_sessions: Option<usize>,
    max_sessions_per_user: Option<u32>,
    packets_per_second: Option<u32>,
    burst: Option<u32>,
    idle_timeout_secs: Option<u64>,
    path_timeout_secs: Option<u64>,
    max_clock_difference_secs: Option<u64>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawExit {
    allow_file: Option<String>,
    ports: Option<String>,
    source: Option<String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawEntry {
    exits: Option<Vec<RawExitPeer>>,
    probe_interval_ms: Option<u64>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawExitPeer {
    id: u16,
    address: String,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_allowlist_admits_what_is_on_it_and_nothing_else() {
        let list = Allowlist::parse("# Roblox\n128.116.0.0/17\n\n141.193.3.0/24   # one more\n205.201.62.7\n").unwrap();

        assert_eq!(list.len(), 3);

        for inside in ["128.116.0.1", "128.116.127.255", "141.193.3.200", "205.201.62.7"] {
            assert!(list.contains(u32::from(inside.parse::<Ipv4Addr>().unwrap())), "{inside} was refused");
        }

        for outside in ["128.116.128.0", "128.115.255.255", "141.193.4.1", "205.201.62.8", "127.0.0.1", "10.0.0.1", "8.8.8.8"] {
            assert!(!list.contains(u32::from(outside.parse::<Ipv4Addr>().unwrap())), "{outside} was admitted");
        }
    }

    #[test]
    fn an_allowlist_that_would_open_the_relay_is_refused() {
        assert!(Allowlist::parse("0.0.0.0/0").unwrap_err().0.contains("more than a /8"));
        assert!(Allowlist::parse("128.0.0.0/1").is_err());
        assert!(Allowlist::parse("128.116.0.0/33").is_err());
        assert!(Allowlist::parse("roblox.com/24").is_err());
        assert!(!Allowlist::default().contains(0x8074_0001));
    }

    #[test]
    fn an_exit_forwards_only_to_allowed_networks_on_allowed_ports() {
        let mut config = Config::new(Role::Exit, 1, "127.0.0.1:0".parse().unwrap(), MasterKey::generate());

        config.allow = Allowlist::parse("128.116.0.0/17").unwrap();

        assert!(config.allows(0x8074_0102, 55000));
        assert!(!config.allows(0x8074_0102, 443));
        assert!(!config.allows(0x0808_0808, 55000));
    }

    fn write(directory: &Path, name: &str, text: &str) -> PathBuf {
        let path = directory.join(name);

        std::fs::write(&path, text).unwrap();

        path
    }

    fn scratch(name: &str) -> PathBuf {
        let directory = std::env::temp_dir().join(format!("ram-relayd-test-{}-{name}", std::process::id()));

        let _ = std::fs::remove_dir_all(&directory);
        std::fs::create_dir_all(&directory).unwrap();

        directory
    }

    #[test]
    fn a_configuration_file_is_read_with_its_key_and_allowlist_beside_it() {
        let directory = scratch("full");

        write(&directory, "master.key", &MasterKey::generate().export());
        write(&directory, "ranges.txt", "128.116.0.0/17\n");

        let path = write(&directory, "relay.toml", r#"
            role = "both"
            id = 4
            listen = "0.0.0.0:5000"
            master_key_file = "master.key"
            revoked_users = [7, 9]

            [limits]
            packets_per_second = 1000
            max_sessions_per_user = 8

            [exit]
            allow_file = "ranges.txt"
            ports = "50000-60000"

            [entry]
            exits = [{ id = 1, address = "203.0.113.9:41820" }, { id = 2, address = "203.0.113.10:41820" }]
            probe_interval_ms = 250
        "#);

        let config = Config::load(&path).unwrap();

        assert_eq!(config.role, Role::Both);
        assert_eq!(config.id, 4);
        assert_eq!(config.listen.port(), 5000);
        assert!(config.revoked.contains(&9));
        assert_eq!(config.limits.packets_per_second, 1000);
        assert_eq!(config.limits.burst, 2000);
        assert_eq!(config.limits.max_sessions_per_user, 8);
        assert_eq!(config.limits.max_sessions, Limits::default().max_sessions);
        assert_eq!((config.first_port, config.last_port), (50000, 60000));
        assert_eq!(config.exits, vec![(1, "203.0.113.9:41820".parse().unwrap()), (2, "203.0.113.10:41820".parse().unwrap())]);
        assert_eq!(config.probe_interval, Duration::from_millis(250));
        assert!(!config.summary().contains(&config.master.export()));

        let _ = std::fs::remove_dir_all(&directory);
    }

    #[test]
    fn mistakes_in_a_configuration_are_named() {
        let directory = scratch("mistakes");
        let key = MasterKey::generate().export();

        write(&directory, "master.key", &key);
        write(&directory, "ranges.txt", "128.116.0.0/17\n");

        let cases = [
            ("role = \"exit\"\nid = 1\nmaster_key_file = \"master.key\"", "allowlist is empty"),
            ("role = \"exit\"\nmaster_key_file = \"master.key\"\n[exit]\nallow_file = \"ranges.txt\"", "has no number"),
            ("role = \"entry\"\nmaster_key_file = \"master.key\"", "has no exits"),
            ("role = \"entry\"\nmaster_key_file = \"master.key\"\n[entry]\nexits = [{ id = 1, address = \"203.0.113.9:1\" }, { id = 1, address = \"203.0.113.10:1\" }]", "listed twice"),
            ("role = \"both\"\nid = 3\nmaster_key_file = \"master.key\"\n[exit]\nallow_file = \"ranges.txt\"\n[entry]\nexits = [{ id = 3, address = \"203.0.113.9:1\" }]", "own id"),
            ("role = \"proxy\"\nmaster_key_file = \"master.key\"", "\"entry\", \"exit\" or \"both\""),
            ("role = \"exit\"\nmaster_key_file = \"missing.key\"", "master key file"),
            ("role = \"exit\"\nmaster_key_file = \"master.key\"\nopen_proxy = true", "unknown field"),
            ("role = \"exit\"\nid = 1\nmaster_key_file = \"master.key\"\n[exit]\nallow_file = \"ranges.txt\"\nports = \"all\"", "expected a range"),
            ("role = \"entry\"\nmaster_key_file = \"master.key\"\n[entry]\nexits = [{ id = 1, address = \"relay.example:41820\" }]", "is not an IPv4 address and port"),
        ];

        for (text, expected) in cases {
            let error = Config::load(&write(&directory, "relay.toml", text)).unwrap_err().0;

            assert!(error.contains(expected), "expected '{expected}' in: {error}");
            assert!(!error.contains(&key));
        }

        let _ = std::fs::remove_dir_all(&directory);
    }
}
