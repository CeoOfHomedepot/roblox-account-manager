"""Writes a release's notes (what the app's update log shows) from the commits in it. Used by .github/workflows/release.yml.

    python tools/release_notes.py [<tag of the release before> [<other commits whose changes are out already>...]]

A commit says what it changed in its body, one line each, and its title starts with the feature:

    PC Check: one-click fixes and an account estimate

    + **One-click fixes** - finds Windows settings that slow Roblox down
    ~ **Screen rate** - ...            (changed or fixed)
    - **Old check** - ...              (removed)

All lines about one feature go under one header. A thing that several commits mention is listed once, with where it ended up.
A commit without such lines is listed by its title, unless its body has the line "Update log: none".
A line may go on over the next ones. "-" only counts as removed with a bold name and a dash after it, so that an ordinary
list in a body is not taken for a list of things that were removed. A commit that was reverted in the same release is left out.
"""
import re
import subprocess
import sys

NOTHING = "- Maintenance release, nothing you would notice.\n"
OTHER = "Other"
ORDER = "+~-*"  # * is a title, which has no sign

REMOVED = re.compile(r"(-)\s+\*\*(.+?)\*\*\s*[-–—]\s+(.*)")
NAMED = re.compile(r"([+~])\s+\*\*(.+?)\*\*\s*(?:[-–—:]\s+)?(.*)")
UNNAMED = re.compile(r"([+~])\s+()(.+)")
BULLET = re.compile(r"[+~*-]\s")
TRAILER = re.compile(r"[A-Z][\w-]*-[Bb]y: ")
VERSION = re.compile(r"(?:version|release)\s+v?\d+(?:\.\d+)+\s*(?::.*)?", re.I)
UNDONE = re.compile(r'(Revert|Reapply) "(.*)"')
SILENT = re.compile(r"update log:\s*none\.?", re.I)


def key(text):
    return re.sub(r"\W+", " ", text).strip().casefold() or text.strip()


def signed(body):
    """The lines of a body that say what changed, as (sign, name, text)."""
    whole = []  # each line with the ones it goes on in
    going = False

    for line in map(str.strip, body.splitlines()):
        if BULLET.match(line):
            whole.append(line)
            going = True
        elif not line or TRAILER.match(line):
            going = False
        elif going:
            whole[-1] += " " + line

    found = (REMOVED.fullmatch(line) or NAMED.fullmatch(line) or UNNAMED.fullmatch(line) for line in whole)

    return [(match[1], match[2].strip().rstrip(":"), match[3].strip()) for match in found if match]


def title_of(message):
    return message.strip().partition("\n")[0].strip()


def without_reverted(messages):
    left, gone = [], {}

    for message in messages:
        undone = UNDONE.fullmatch(title_of(message))

        if undone:
            kind, title = undone.groups()
            again = UNDONE.fullmatch(title)

            if kind == "Reapply" or (again and again[1] == "Revert"):
                title = title if kind == "Reapply" else again[2]

                if title in gone:
                    left.append(gone.pop(title))
                    continue
            else:
                at = next((at for at in reversed(range(len(left))) if title_of(left[at]) == title), None)

                if at is not None:
                    gone[title] = left.pop(at)
                    continue

        left.append(message)

    return left


def split_title(title):
    """The feature a title starts with, and the rest. A long first part is a sentence, not a feature."""
    feature, colon, rest = title.partition(": ")

    if colon and rest.strip() and len(feature) <= 30 and len(feature.split()) <= 4:
        return feature.strip(), rest.strip()

    return OTHER, title


def merge(old, new):
    """What is left of two lines about the same thing in one release. None: nothing, it came and went."""
    if old is None:
        return new

    new = new[:2] + (new[2] or old[2],)

    if old[0] == "+":
        if new[0] == "-":
            return None

        return old if new[0] == "~" else new  # new in this release: that it was also fixed is no news

    if old[0] == "-" and new[0] == "+":
        return ("~",) + new[1:]  # it was there before, and it still is

    return new


def notes(messages):
    """The notes for these commit messages, oldest first."""
    features = {}  # key of the feature: [its name, {key of the thing: (sign, name, text)}]

    def add(feature, thing, line):
        lines = features.setdefault(key(feature), [feature, {}])[1]
        left = merge(lines.pop(thing, None), line)

        if left:
            lines[thing] = left

    for message in without_reverted(messages):
        title, _, body = message.strip().partition("\n")
        title = title.strip()

        if not title or any(SILENT.fullmatch(line.strip()) for line in body.splitlines()):
            continue

        feature, rest = split_title(title)
        found = signed(body)

        for line in found:
            add(OTHER if VERSION.fullmatch(title) else feature, key(line[1] or line[2]), line)

        # The version is what the notes are the notes of, so it is not listed in them
        if not found and not VERSION.fullmatch(title):
            add(feature, "title " + key(rest), ("*", "", rest[0].upper() + rest[1:]))

    groups = [(name, lines) for name, lines in features.values() if lines]
    groups.sort(key=lambda group: key(group[0]) == key(OTHER))  # last

    if not groups:
        return NOTHING

    parts, listed = [], set()

    for name, lines in groups:
        part = [] if len(groups) == 1 and key(name) == key(OTHER) else [f"### {name}"]

        for sign, thing, text in sorted(lines.values(), key=lambda line: ORDER.index(line[0])):
            if thing and text:
                if (key(thing), key(text)) in listed:  # word for word under another feature already
                    continue

                listed.add((key(thing), key(text)))

            # The sign is written as text: GitHub shows a bare +, - and * all as the same dot
            words = " - ".join(filter(None, [thing and f"**{thing}**", text]))
            part.append(f"- {words}" if sign == "*" else f"- **{sign}** {words}")

        if part and not (len(part) == 1 and part[0].startswith("### ")):
            parts.append("\n".join(part))

    return "\n\n".join(parts) + "\n"


def commits(previous, *others):
    # Without a release before this one the whole history is not news, so only the newest change is listed
    which = ["--reverse", "HEAD", "--not", previous, *others] if previous else ["-1"]
    out = subprocess.run(["git", "log", "--no-merges", "-z", "--format=%B", *which], check=True, stdout=subprocess.PIPE).stdout

    return [message for message in out.decode("utf-8", "replace").split("\0") if message.strip()]


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    sys.stdout.write(notes(commits(*(sys.argv[1:] or [""]))))
