"""Posts a release's update log to the Discord server, pinging the people who asked for it (.github/workflows/discord-update.yml).

Reads VERSION and NOTES (the release notes), ROLE_ID (the role to ping) and DISCORD_UPDATE_WEBHOOK from the environment.
The webhook address is a password: anyone who has it can post in the channel. It is never printed.
"""
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

LIMIT = 4000  # Discord takes 4096 characters in an embed's description
WEBHOOK = re.compile(r"https://(?:\w+\.)?discord(?:app)?\.com/api/(?:v\d+/)?webhooks/\d+/[\w-]+")


def description(notes):
    """The release notes as Discord text: no links (the download is not public there), no accidental formatting, not too long."""
    lines = []

    for line in notes.replace("\r", "").split("\n"):
        line = re.sub(r"\s*\(?\bhttps?://\S+", "", line).strip()
        line = re.sub(r"^[-*]\s+", "", line)

        if line:
            lines.append("- " + re.sub(r"([\\*_~`|<>\[\]])", r"\\\1", line))

    if not lines:
        return "- Small fixes and upkeep."

    kept, length = [], 0

    for line in lines:
        if length + len(line) + 1 > LIMIT - 40:
            break

        kept.append(line)
        length += len(line) + 1

    if not kept:  # one enormous line
        kept = [lines[0][:LIMIT - 40].rstrip("\\") + "..."]

    left = len(lines) - len(kept)

    if left:
        kept.append(f"- ...and {left} more")

    return "\n".join(kept)


def message(version, notes, role):
    if not re.fullmatch(r"\d+(\.\d+)+", version):
        raise ValueError("VERSION is not a version number.")

    if not re.fullmatch(r"\d{17,20}", role):
        raise ValueError("ROLE_ID is not a role ID.")

    return {
        "content": f"<@&{role}> Version {version} is out!",
        "embeds": [{
            "title": f"What's new in {version}",
            "description": description(notes),
            "color": 0xF26B21,
            "footer": {"text": "The account manager offers you the update by itself."},
        }],
        # Only this role can be pinged, whatever the notes say
        "allowed_mentions": {"parse": [], "roles": [role]},
    }


def post(url, body, wait=time.sleep):
    data = json.dumps(body).encode()

    for attempt in range(4):
        request = urllib.request.Request(url + "?wait=true", data, {
            "Content-Type": "application/json",
            "User-Agent": "DiscordBot (update-log, 1.0)",  # Discord turns Python's own name away
        })

        try:
            with urllib.request.urlopen(request, timeout=30):
                return
        except urllib.error.HTTPError as error:
            error.close()

            # Only an answer that says "not posted" is tried again, so nobody is pinged twice
            if error.code != 429 or attempt == 3:
                raise RuntimeError(f"Discord refused the message (HTTP {error.code}).") from None

            try:
                pause = float(error.headers.get("Retry-After") or 5)
            except ValueError:
                pause = 5

            wait(min(max(pause, 1), 60))
        except OSError:
            raise RuntimeError("Could not reach Discord.") from None


def main():
    url = os.environ.get("DISCORD_UPDATE_WEBHOOK", "").strip("\ufeff \r\n\t")

    if not url:
        print("::warning::DISCORD_UPDATE_WEBHOOK is not set, so nothing was posted to Discord.")
        return 0

    try:
        if not WEBHOOK.fullmatch(url):
            raise ValueError("DISCORD_UPDATE_WEBHOOK is not a Discord webhook address.")

        post(url, message(os.environ["VERSION"], os.environ.get("NOTES", ""), os.environ["ROLE_ID"]))
    except (ValueError, RuntimeError) as error:
        print(f"::error::{error}")
        return 1

    print("Posted to Discord.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
