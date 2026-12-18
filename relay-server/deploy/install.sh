#!/usr/bin/env bash
# Installs or updates ram-relayd on a Linux server with systemd. Run it there as root, from the folder that
# holds this script, the ram-relayd binary and the files beside them (deploy.ps1 copies them over for you).
#
#   sudo ./install.sh --role exit  --id 1
#   sudo ./install.sh --role entry --id 10 --exit 1@203.0.113.9:41820 --exit 2@198.51.100.4:41820
#
# What it changes on the server, all of it shown as it happens:
#   - adds a system user "ramrelay" that the relay runs as
#   - /usr/local/bin/ram-relayd, /etc/ram-relay/, /etc/systemd/system/ram-relay.service
#   - opens the relay's UDP port in ufw or firewalld, if one of them is active
#   - raises the kernel's limit on UDP socket buffers (/etc/sysctl.d/90-ram-relay.conf), unless --no-sysctl
#
# Running it again updates the binary and the service and restarts the relay, which ends the games running
# through it. It never overwrites an existing relay.toml or master.key.
set -euo pipefail

ROLE="" ID="" PORT=41820 EXITS=() MASTER_KEY_FILE="" SYSCTL=1 FIREWALL=1
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BINARY="$HERE/ram-relayd"
ETC=/etc/ram-relay

die() { echo "error: $*" >&2; exit 1; }
say() { echo "==> $*"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --role) ROLE="${2:-}"; shift 2 ;;
        --id) ID="${2:-}"; shift 2 ;;
        --port) PORT="${2:-}"; shift 2 ;;
        --exit) EXITS+=("${2:-}"); shift 2 ;;
        --master-key-file) MASTER_KEY_FILE="${2:-}"; shift 2 ;;
        --binary) BINARY="${2:-}"; shift 2 ;;
        --no-sysctl) SYSCTL=0; shift ;;
        --no-firewall) FIREWALL=0; shift ;;
        -h|--help) sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) die "unknown option '$1' (see --help)" ;;
    esac
done

[ "$(id -u)" -eq 0 ] || die "run this as root (sudo ./install.sh ...)"
[ "$(uname -s)" = "Linux" ] || die "this installs on Linux"
command -v systemctl >/dev/null || die "this server has no systemd"
[ -f "$BINARY" ] || die "the relay binary was not found at $BINARY"

FRESH=1; [ -f "$ETC/relay.toml" ] && FRESH=0

if [ "$FRESH" -eq 1 ]; then
    case "$ROLE" in entry|exit|both) ;; *) die "--role entry, exit or both is required for a first install" ;; esac
    [[ "$ID" =~ ^[0-9]+$ ]] && [ "$ID" -ge 1 ] && [ "$ID" -le 65535 ] || die "--id needs a number from 1 to 65535 that no other relay of yours has"
    [[ "$PORT" =~ ^[0-9]+$ ]] && [ "$PORT" -ge 1 ] && [ "$PORT" -le 65535 ] || die "--port needs a port number"
    [ "$ROLE" = exit ] || [ "${#EXITS[@]}" -gt 0 ] || [ "$ROLE" = both ] || die "an entry needs its exits: --exit <id>@<address>:<port>, once per exit"

    for exit in ${EXITS[@]+"${EXITS[@]}"}; do
        [[ "$exit" =~ ^[0-9]+@[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+:[0-9]+$ ]] || die "--exit '$exit': expected <id>@<IPv4 address>:<port>, e.g. 1@203.0.113.9:41820"
    done
fi

say "Checking that the relay works on this server"
chmod +x "$BINARY"
"$BINARY" selftest || die "the relay's self-test failed on this server; nothing was installed"

say "Installing /usr/local/bin/ram-relayd"
id ramrelay >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin ramrelay
install -m 0755 "$BINARY" /usr/local/bin/ram-relayd.new
mv -f /usr/local/bin/ram-relayd.new /usr/local/bin/ram-relayd

install -d -m 0750 -o root -g ramrelay "$ETC"

if [ -f "$ETC/master.key" ]; then
    say "Keeping the master key that is already here"
elif [ -n "$MASTER_KEY_FILE" ]; then
    [ -f "$MASTER_KEY_FILE" ] || die "master key file not found: $MASTER_KEY_FILE"
    say "Installing the master key you supplied"
    install -m 0640 -o root -g ramrelay "$MASTER_KEY_FILE" "$ETC/master.key"
else
    say "Making a new master key"
    /usr/local/bin/ram-relayd genkey --out "$ETC/master.key" >/dev/null
    chown root:ramrelay "$ETC/master.key"; chmod 0640 "$ETC/master.key"
    NEW_KEY=1
fi

if [ ! -f "$ETC/roblox-ranges.txt" ]; then
    [ -f "$HERE/roblox-ranges.txt" ] || die "roblox-ranges.txt was not found beside this script"
    install -m 0644 "$HERE/roblox-ranges.txt" "$ETC/roblox-ranges.txt"
fi

[ -f "$HERE/update-roblox-ranges.sh" ] && install -m 0755 "$HERE/update-roblox-ranges.sh" /usr/local/bin/ram-relay-update-ranges

if [ "$FRESH" -eq 1 ]; then
    say "Writing $ETC/relay.toml"
    {
        echo "# Written by install.sh on $(date -u +%Y-%m-%d). See relay.example.toml for every setting."
        echo "role = \"$ROLE\""
        echo "id = $ID"
        echo "listen = \"0.0.0.0:$PORT\""
        echo "master_key_file = \"master.key\""
        echo "revoked_users = []"

        if [ "$ROLE" != entry ]; then
            echo; echo "[exit]"; echo "allow_file = \"roblox-ranges.txt\""; echo "ports = \"49152-65535\""
        fi

        if [ "${#EXITS[@]}" -gt 0 ]; then
            echo; echo "[entry]"; echo "exits = ["
            for exit in ${EXITS[@]+"${EXITS[@]}"}; do echo "    { id = ${exit%%@*}, address = \"${exit#*@}\" },"; done
            echo "]"
        fi
    } > "$ETC/relay.toml.new"
    chown root:ramrelay "$ETC/relay.toml.new"; chmod 0640 "$ETC/relay.toml.new"
    mv "$ETC/relay.toml.new" "$ETC/relay.toml"
else
    say "Keeping the relay.toml that is already here"
    PORT="$(sed -n 's/^listen *= *".*:\([0-9]*\)".*/\1/p' "$ETC/relay.toml" | head -1)"; PORT="${PORT:-41820}"
fi

say "Checking the configuration"
runuser -u ramrelay -- /usr/local/bin/ram-relayd check --config "$ETC/relay.toml" || die "the configuration in $ETC/relay.toml is not valid; the relay was not (re)started"

if [ "$SYSCTL" -eq 1 ]; then
    say "Raising the limit on UDP socket buffers to 8 MB and allowing unprivileged ping (/etc/sysctl.d/90-ram-relay.conf)"
    printf '# ram-relayd: room for bursts of game traffic, and permission to ping game servers without special rights\n# (an exit measures how far they are). Remove this file and reboot to undo.\nnet.core.rmem_max = 8388608\nnet.core.wmem_max = 8388608\nnet.ipv4.ping_group_range = 0 2147483647\n' > /etc/sysctl.d/90-ram-relay.conf
    sysctl -q -p /etc/sysctl.d/90-ram-relay.conf || echo "    (could not be applied now; it will be at the next boot)"
fi

say "Installing and starting the service"
install -m 0644 "$HERE/ram-relay.service" /etc/systemd/system/ram-relay.service
systemctl daemon-reload
systemctl enable ram-relay >/dev/null 2>&1
systemctl restart ram-relay
sleep 1
systemctl is-active --quiet ram-relay || { journalctl -u ram-relay -n 20 --no-pager >&2; die "the relay did not stay running; its last lines are above"; }

if [ "$FIREWALL" -eq 1 ]; then
    if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q "Status: active"; then
        say "Opening UDP port $PORT in ufw"
        ufw allow "$PORT/udp" >/dev/null
    elif command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
        say "Opening UDP port $PORT in firewalld"
        firewall-cmd --quiet --permanent --add-port="$PORT/udp" && firewall-cmd --quiet --reload
    else
        say "No active ufw or firewalld here. If your provider has a firewall of its own (most do), open UDP port $PORT there."
    fi
fi

echo
journalctl -u ram-relay -n 3 --no-pager 2>/dev/null || true
echo
say "ram-relayd is running. Check it from your own PC:  ram-relayd probe --relay <this server's address>:$PORT --token-file <a user's token>"

if [ "${NEW_KEY:-0}" -eq 1 ]; then
    echo
    echo "A NEW MASTER KEY was made on this server: $ETC/master.key"
    echo "Every other relay you run must have this same file (install.sh --master-key-file ...), and tokens are made from it:"
    echo "    sudo ram-relayd token --key-file $ETC/master.key --user 1"
    echo "Whoever has the master key can make tokens. Keep it on your relays and in one safe place of your own."
fi
