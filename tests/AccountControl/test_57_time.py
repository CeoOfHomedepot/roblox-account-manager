# seed: team-loose
# script: test_57_time.lua
"""Time() of the app's own scripts: now, a date, a Unix time, the future and the past, by the clock of this PC."""
import asyncio
import time
from datetime import datetime, timedelta

from lib import *


def line(tag):
    """The rest of the output line that starts with this tag (its values are separated by tabs)."""
    for each in script_output():
        text = each.split("] ", 1)[-1] if each.startswith("[") else each
        if text.startswith(tag + "\t"):
            return text[len(tag) + 1:].split("\t")
    return ["(not printed)"] * 10


def fits(unix, shown):
    """Whether that is what the clock shows then. Twice a year two answers are right, or it is shown an hour later."""
    return int(unix) in (int(shown.timestamp()), int(shown.replace(fold=1).timestamp()))


async def main():
    check("the script comes to its end", await until(lambda: asyncio.sleep(0, result=any("PHASE over" in each for each in script_output())), 30, 0.1) is not None, script_output())

    now = line("now")
    unix = int(now[0])
    there = datetime.fromtimestamp(unix)
    check("Unix is the time now", 0 <= time.time() - unix < 120, now)
    check("the parts are those of the PC's clock, not UTC", now[1:7] == [str(each) for each in (there.year, there.month, there.day, there.hour, there.minute, there.second)], now)
    check("with the names of the month and the day", now[7:] == [there.strftime("%B"), there.strftime("%A")], now)
    check("it reads as a date and time", line("shown") == [str(there)] * 2, line("shown"))

    wanted = [there.replace(hour=18, minute=0, second=0), there.replace(minute=5, second=0), datetime(there.year, there.month, 1), datetime(there.year, 2, 1), datetime(2027, 1, 1), datetime(2027, 1, 5)]
    check("what is left out is today's before the first part given, and the lowest after it", all(fits(*each) for each in zip(line("today"), wanted)), line("today"))
    check("a Unix time, a fraction, 1970 and before it", line("unix") == [str(datetime.fromtimestamp(1798277771)), "1798277771", "0", "-31536000"], line("unix"))
    check("a leap day, and a day before 1970", line("names") == ["Thursday", "Sunday", "July"], line("names"))

    for tag, first in (("nights", datetime(2027, 1, 1, 2, 30)), ("noons", datetime(2027, 1, 1, 12))):
        days = line(tag)[0].split(",")
        wrong = [day for day, each in enumerate(days) if not fits(each, first + timedelta(days=day))]
        check(f"so many days later it is the same time of day, all year ({tag})", len(days) == 365 and not wrong, wrong)
    check("hours are always as long, also when the clocks change", line("hours") == ["true"], line("hours"))

    check("months and years end at a day that exists", line("months") == ["2028-02-29 09:08:07", "2027-02-28 09:08:07", "2026-11-30 09:08:07", "2028-05-01 09:08:07", "1928-01-31 09:08:07"], line("months"))
    check("several steps at once, and the time it came from stays as it was", line("mixed") == ["2028-02-06 10:38:00", "2028-01-31 09:08:07", "2028-01-31 09:08:07"], line("mixed"))
    check("a second before midnight is the day before", line("before-midnight") == ["2027-05-31 23:59:59"], line("before-midnight"))
    check("a far year to the second", line("far") == ["9912-09-10 11:16:50"], line("far"))
    check("a key that is nil does not count", line("nil-key") == ["2027-01-01 00:00:00", "2027-01-02 00:00:00"], line("nil-key"))
    check("a time prints what its Unix says", line("changed")[0] == line("changed")[1], line("changed"))
    check("the hour stays the same over more than a year", line("kept") == ["18"], line("kept"))

    for tag, says in {
        "no-date": "2027-02-30", "no-hour": "24:00:00", "no-half": "whole number", "no-text": "whole number", "plural": "Time():Add({ Days = 1 })", "singular": "does not know 'Day'",
        "list": "does not know", "string": "Time takes", "dot": "with a colon", "number": "Add takes a table", "half-day": "whole number", "nan": "1400 to 9999", "endless": "1400 to 9999",
        "endless-step": "1400 to 9999", "milliseconds": "1400 to 9999", "far": "1400 to 9999", "far-days": "1400 to 9999", "far-back": "1400 to 9999", "far-both": "1400 to 9999", "through-1399": "1400 to 9999", "no-unix": "no Unix", "year": "1400 to 9999", "huge": "there is no",
    }.items():
        got = line("bad " + tag)
        check(f"an error that says why: {tag}", got[0] == "false" and says in got[1], got)


run(main)
