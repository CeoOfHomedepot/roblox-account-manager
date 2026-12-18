use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::Duration;

use ram_relayd::config::Config;
use ram_relayd::diagnostics;
use ram_relayd::proto::{MasterKey, RELAY_USER};
use ram_relayd::relay::Relay;

const USAGE: &str = "ram-relayd: entry and exit relay for multipath routing of Roblox game traffic

  ram-relayd genkey [--out <file>]
      Makes the master key. Every relay you run needs the same one; nobody else may ever see it.

  ram-relayd token --key-file <file> --user <number>
      Makes the token for one user (1 to 4294967295). The token lets that user, and only that user, send
      through your relays. To withdraw it, add the number to revoked_users and reload the relays.

  ram-relayd run --config <file> [--quiet] [--stats-every <milliseconds>]
      Runs the relay until it is stopped. On Linux, SIGHUP reads the configuration again without
      disturbing running sessions (revoked users, limits, allowlist, exits).
      --stats-every prints every counter as a line of name=value pairs at that interval, for programs
      that watch the relay (the manager's tests do).

  ram-relayd check --config <file>
      Reads the configuration and says what the relay would do, without starting it.

  ram-relayd probe --relay <address:port> (--token-file <file> | --token <token>) [--count <n>]
      Measures the way to a running relay with a user's token, from wherever this is run, and asks an
      entry what it has measured towards its exits. The first thing to try after setting a server up.

  ram-relayd selftest
      Runs an exit, two entries and a two-path client inside this process and checks that the relay
      behaves. Needs no key, no configuration and no network.

  ram-relayd bench [--seconds <n>] [--rate <packets per second>] [--payload <bytes>]
      Measures, on the loopback interface, the delay the relay adds and how much it carries.";

fn main() -> ExitCode {
    let arguments: Vec<String> = std::env::args().skip(1).collect();

    let Some(command) = arguments.first() else {
        println!("{USAGE}");

        return ExitCode::from(2);
    };

    if matches!(command.as_str(), "-h" | "--help" | "help") {
        println!("{USAGE}");

        return ExitCode::SUCCESS;
    }

    let options = match parse_options(&arguments[1..]) {
        Ok(options) => options,
        Err(message) => return usage_error(&message),
    };

    let result = match command.as_str() {
        "genkey" => genkey(&options),
        "token" => token(&options),
        "run" => run(&options),
        "check" => check(&options),
        "probe" => probe(&options),
        "selftest" => diagnostics::selftest().map(|passed| if passed { ExitCode::SUCCESS } else { ExitCode::FAILURE }).map_err(|error| Failure::Runtime(error.to_string())),
        "bench" => bench(&options),
        other => Err(Failure::Usage(format!("unknown command '{other}'"))),
    };

    match result {
        Ok(code) => code,
        Err(Failure::Usage(message)) => usage_error(&message),
        Err(Failure::Runtime(message)) => {
            eprintln!("error: {message}");

            ExitCode::FAILURE
        }
    }
}

enum Failure {
    Usage(String),
    Runtime(String),
}

fn usage_error(message: &str) -> ExitCode {
    eprintln!("error: {message}\n\n{USAGE}");

    ExitCode::from(2)
}

/// `--name value` and `--flag` into a map.
fn parse_options(arguments: &[String]) -> Result<HashMap<String, Option<String>>, String> {
    let mut options = HashMap::new();
    let mut index = 0;

    while index < arguments.len() {
        let Some(name) = arguments[index].strip_prefix("--") else {
            return Err(format!("'{}' was not expected; options start with --", arguments[index]));
        };

        let value = arguments.get(index + 1).filter(|next| !next.starts_with("--") && name != "quiet").cloned();

        index += if value.is_some() { 2 } else { 1 };

        options.insert(name.to_string(), value);
    }

    Ok(options)
}

fn required<'a>(options: &'a HashMap<String, Option<String>>, name: &str, what: &str) -> Result<&'a str, Failure> {
    options.get(name).and_then(|value| value.as_deref()).ok_or_else(|| Failure::Usage(format!("--{name} <{what}> is required")))
}

fn number<T: std::str::FromStr>(options: &HashMap<String, Option<String>>, name: &str, default: T) -> Result<T, Failure> {
    match options.get(name) {
        None => Ok(default),
        Some(value) => value.as_deref().and_then(|text| text.parse().ok()).ok_or_else(|| Failure::Usage(format!("--{name} needs a number"))),
    }
}

fn genkey(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let key = MasterKey::generate().export();

    let Some(Some(path)) = options.get("out") else {
        println!("{key}");

        return Ok(ExitCode::SUCCESS);
    };

    write_secret(Path::new(path), &key)?;

    println!("Master key written to {path}. Copy this same file to every relay you run, and to nowhere else.");

    Ok(ExitCode::SUCCESS)
}

/// Writes a file only its owner can read, and never over one that exists: replacing a key by accident would
/// lock every user out.
fn write_secret(path: &Path, text: &str) -> Result<(), Failure> {
    use std::io::Write;

    let mut open = std::fs::OpenOptions::new();

    open.write(true).create_new(true);

    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;

        open.mode(0o600);
    }

    let mut file = open.open(path).map_err(|error| {
        Failure::Runtime(if error.kind() == std::io::ErrorKind::AlreadyExists { format!("{} already exists; it was left as it is", path.display()) } else { format!("{}: {error}", path.display()) })
    })?;

    writeln!(file, "{text}").map_err(|error| Failure::Runtime(format!("{}: {error}", path.display())))
}

fn token(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let key_file = required(options, "key-file", "file")?;
    let user: u32 = required(options, "user", "number")?.parse().map_err(|_| Failure::Usage("--user needs a number from 1 to 4294967295".into()))?;

    if user == RELAY_USER {
        return Err(Failure::Usage("user 0 is the relays' own identity; users are numbered from 1".into()));
    }

    let text = std::fs::read_to_string(key_file).map_err(|error| Failure::Runtime(format!("{key_file}: {error}")))?;
    let master = MasterKey::parse(&text).map_err(|error| Failure::Runtime(format!("{key_file}: {error}")))?;

    // The token and nothing else on standard output, so it can be piped straight into a file.
    println!("{}", master.token(user).export());

    Ok(ExitCode::SUCCESS)
}

fn load(options: &HashMap<String, Option<String>>) -> Result<(PathBuf, Config), Failure> {
    let path = PathBuf::from(required(options, "config", "file")?);
    let config = Config::load(&path).map_err(|error| Failure::Runtime(error.to_string()))?;

    Ok((path, config))
}

fn check(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let (path, config) = load(options)?;

    println!("{} is valid: {}", path.display(), config.summary());
    println!("Datagram handling in this build: {}", diagnostics::batching());

    Ok(ExitCode::SUCCESS)
}

fn run(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let (path, config) = load(options)?;
    let quiet = options.contains_key("quiet");
    let summary = config.summary();
    let listen = config.listen;

    let mut relay = Relay::bind(config).map_err(|error| Failure::Runtime(format!("could not open {listen} (UDP): {error}")))?.reload_from(path);

    if quiet {
        relay = relay.quiet();
    }

    let handle = relay.handle();
    let can_ping = relay.can_ping();

    #[cfg(unix)]
    {
        use signal_hook::consts::{SIGHUP, SIGINT, SIGTERM};

        for signal in [SIGINT, SIGTERM] {
            signal_hook::flag::register(signal, handle.stop_flag()).map_err(|error| Failure::Runtime(format!("signal handling: {error}")))?;
        }

        signal_hook::flag::register(SIGHUP, handle.reload_flag()).map_err(|error| Failure::Runtime(format!("signal handling: {error}")))?;
    }

    eprintln!("ram-relayd {}: {summary}", env!("CARGO_PKG_VERSION"));
    eprintln!("datagram handling: {}", diagnostics::batching());

    // The port actually bound, which is not the configured one when that was 0 ("any free port").
    eprintln!("listening on {}", handle.address);

    if !can_ping && summary.contains("role exit") || !can_ping && summary.contains("role both") {
        eprintln!("this exit cannot ping game servers (no unprivileged ping socket; on Linux set net.ipv4.ping_group_range), so clients will not be told how far the servers are from here; relaying is not affected");
    }

    let stats_every: u64 = number(options, "stats-every", 0)?;

    if stats_every > 0 {
        let stats = handle.stats.clone();

        std::thread::spawn(move || {
            loop {
                std::thread::sleep(Duration::from_millis(stats_every.max(10)));

                let line: Vec<String> = stats.snapshot().pairs().iter().map(|(name, value)| format!("{name}={value}")).collect();

                eprintln!("stats {}", line.join(" "));
            }
        });
    }

    // Once an hour, if anything happened, what the relay has done. Off the relay's own thread.
    let stats = handle.stats.clone();

    std::thread::spawn(move || {
        let mut last = stats.snapshot();

        loop {
            std::thread::sleep(Duration::from_secs(3600));

            let now = stats.snapshot();

            if now != last {
                eprintln!("so far: {now}");
            }

            last = now;
        }
    });

    relay.run().map_err(|error| Failure::Runtime(format!("the relay stopped: {error}")))?;

    eprintln!("stopped. in total: {}", handle.stats.snapshot());

    Ok(ExitCode::SUCCESS)
}

fn probe(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let relay = required(options, "relay", "address:port")?;
    let relay = relay.parse().map_err(|_| Failure::Usage(format!("--relay \"{relay}\": expected an IPv4 address and port, e.g. 203.0.113.9:41820")))?;
    let count: u32 = number(options, "count", 10)?;

    let text = match (options.get("token-file"), options.get("token")) {
        (Some(Some(file)), _) => std::fs::read_to_string(file).map_err(|error| Failure::Runtime(format!("{file}: {error}")))?,
        (_, Some(Some(text))) => text.clone(),
        _ => return Err(Failure::Usage("probe needs a token: --token-file <file> or --token <token>".into())),
    };

    let token = ram_relayd::proto::Token::parse(&text).map_err(|error| Failure::Runtime(error.to_string()))?;
    let reached = diagnostics::probe(&token, relay, count.clamp(1, 1000)).map_err(|error| Failure::Runtime(error.to_string()))?;

    Ok(if reached { ExitCode::SUCCESS } else { ExitCode::FAILURE })
}

fn bench(options: &HashMap<String, Option<String>>) -> Result<ExitCode, Failure> {
    let seconds: u32 = number(options, "seconds", 3)?;
    let rate: u32 = number(options, "rate", 2000)?;
    let payload: usize = number(options, "payload", 200)?;

    if seconds == 0 || rate == 0 || payload == 0 || payload > ram_relayd::proto::MAX_PAYLOAD {
        return Err(Failure::Usage(format!("--seconds and --rate must be above 0, and --payload from 1 to {}", ram_relayd::proto::MAX_PAYLOAD)));
    }

    diagnostics::bench(seconds, rate, payload).map_err(|error| Failure::Runtime(error.to_string()))?;

    Ok(ExitCode::SUCCESS)
}
