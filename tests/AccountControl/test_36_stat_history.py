# seed: team StatHistory=1
# page: Stats
"""The numbers of the last week: read again after a restart, added to while accounts are connected, and shown over a day or a week."""
import json

from lib import *
from test_22b_stats_page import page

FOLDER = os.path.join(DIR, "Stat History")


def written():
    return "".join(open(os.path.join(FOLDER, name)).read() for name in sorted(os.listdir(FOLDER)) if name.startswith("202"))


async def main():
    seen = await page(Choose="Gold")
    check("what earlier runs saved is there before any account connects", seen and [row[0] for row in seen["Rows"]] == ["alpha", "beta"] and seen["Now"].startswith("Nobody"), seen)
    check("days that are too old are gone, and other files are left alone", sorted(os.listdir(FOLDER))[-1] == "mine.txt" and "2020-01-01.txt" not in os.listdir(FOLDER), os.listdir(FOLDER))

    seen = await page(Pick="alpha", Span="Last week")
    # 426 steps of ten minutes: 100 more in each
    check("the week of one account, and how much that is in an hour", seen and "+42,600 in 71 hours" in seen["Now"] and "+600 an hour" in seen["Now"], seen)
    seen = await page(Pick="beta", Span="Last day")
    check("the last day of another", seen and "+60 an hour" in seen["Now"], seen)

    alpha, = await clients("alpha")
    await alpha.req("Stats", Stats=json.dumps({"Gold": 50000, "Zone": "Cave", "Odd \n=name": 0.1, "Huge": 1.7e308}))
    before = written()
    for _ in range(130):
        if "=50000 " in written():
            break
        await asyncio.sleep(0.3)
    new = written()[len(before):]
    check("numbers are written down, text is not", "=50000 " in new and "=1.7E+308" in new and "Zone" not in new and new.endswith(" .\n"), new)
    check("on a line of their own, after one that was cut off", "1=77\n" in written(), new)
    await asyncio.sleep(31)
    check("once in ten minutes", written().count("=50000 ") <= 2 and (written().count("=50000 ") == 1 or int(time.time()) % 600 < 75), written()[-600:])
    seen = await page(Pick="alpha", Span="Last week")
    check("and shown after those from before", seen and seen["Now"].startswith("50,000"), seen)


if __name__ == "__main__":
    run(main)
