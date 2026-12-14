#!/usr/bin/env bash
# Refreshes the list of networks an exit may send game traffic to, from what Roblox (AS22697) announces today,
# and tells the relay to read it again. Running sessions are not disturbed.
#
#   sudo ram-relay-update-ranges            (installed under that name by install.sh)
#
# The new list replaces the old one only if it looks right: Roblox's main network must be in it, and nothing
# in it may be wider than a /16. The relay itself also refuses a list it cannot read and keeps the one it has.
set -euo pipefail

LIST="${1:-/etc/ram-relay/roblox-ranges.txt}"
SOURCE="https://stat.ripe.net/data/announced-prefixes/data.json?resource=AS22697"

fetched="$(curl -fsS --max-time 30 "$SOURCE")" || { echo "error: could not fetch $SOURCE" >&2; exit 1; }

# IPv4 prefixes only; the relay does not carry IPv6.
prefixes="$(printf '%s' "$fetched" | grep -oE '"prefix": *"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+/[0-9]+"' | grep -oE '[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+/[0-9]+' | sort -u)"

count="$(printf '%s\n' "$prefixes" | grep -c . || true)"

[ "$count" -ge 3 ] || { echo "error: only $count networks came back; the list was left as it is" >&2; exit 1; }
printf '%s\n' "$prefixes" | grep -q '^128\.116\.' || { echo "error: Roblox's main network (128.116.x.x) is missing from the answer; the list was left as it is" >&2; exit 1; }

while IFS=/ read -r _ length; do
    [ "$length" -ge 16 ] || { echo "error: the answer contains a network wider than a /16; the list was left as it is" >&2; exit 1; }
done <<< "$prefixes"

{
    echo "# The networks an exit relay may send game traffic to: what Roblox (AS22697) announces, IPv4."
    echo "# Source: RIPEstat announced-prefixes, fetched $(date -u +%Y-%m-%dT%H:%MZ) by update-roblox-ranges.sh."
    printf '%s\n' "$prefixes"
} > "$LIST.new"

chmod 0644 "$LIST.new"
mv "$LIST.new" "$LIST"

echo "$count networks written to $LIST"

if command -v systemctl >/dev/null && systemctl is-active --quiet ram-relay; then
    systemctl reload ram-relay && echo "ram-relay told to read it again"
fi
