# seed: team
# page: Stats
"""The Stats tab itself while figures change: what is picked stays, constant numbers stay constant, no number freezes it."""
import ctypes, json, subprocess

from lib import *


async def page(**ask):
    """What the tab shows, or None when it does not answer."""
    command = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(os.path.dirname(os.path.abspath(__file__)), "stats_page.ps1")]
    for name, value in ask.items():
        command += ["-" + name, value]
    try:
        done = await asyncio.to_thread(subprocess.run, command, capture_output=True, timeout=30)
        return json.loads(done.stdout.decode("utf-8"))
    except (subprocess.TimeoutExpired, ValueError) as problem:
        print("       ", type(problem).__name__, getattr(problem, "doc", ""), "" if isinstance(problem, subprocess.TimeoutExpired) else done.stderr.decode(errors="replace")[:600])
        return None


async def main():
    # The app writes figures down at every half minute of the PC's clock since it started: 25 and 55 seconds from here, when Gold is a number
    await asyncio.sleep((5 - ctypes.windll.kernel32.GetTickCount64() / 1000) % 30)

    alpha, gamma = await clients("alpha", "gamma")
    start = time.time()

    async def stats(client, **values):
        reply = await client.req("Stats", Stats=json.dumps(values))
        if not reply["Ok"]:
            print("       ", reply)

    await stats(alpha, Big=1, Gold=1, Rate=0.1, Tiny=0)
    await stats(gamma, Area="Forest", Big=123456789, Gold=5, Rate=0.1, Huge=1e300)
    delta = await Client("delta").open()
    await stats(delta, Lonely=3)
    await asyncio.sleep(1.5)

    # an account leaves: all of them together follows at once, not at the next half minute
    seen = await page(Choose="Lonely")
    check("all together", seen and seen["Title"].startswith("All") and seen["Now"].startswith("3"), seen)
    await delta.close()
    await asyncio.sleep(1.5)
    seen = await page()
    check("an account that left does not count any more", seen and seen["Now"].startswith("Nobody"), seen)

    seen = await page(Pick="gamma", Choose="Gold")
    check("a row for each account that shows something", seen and [row[0] for row in seen["Rows"]] == ["alpha", "gamma", "delta"], seen)
    check("the picked account's number", seen and seen["Title"] == "gamma" and seen["Chosen"] == "Gold" and seen["Now"].startswith("5"), seen)
    before = seen

    await stats(gamma, Gold=7)
    await asyncio.sleep(1.5)
    seen = await page()
    check("a new figure keeps the row, and that it is picked", seen and seen["Selected"] == ["gamma"] and seen["Ids"] == before["Ids"] and seen["Now"].startswith("7"), (before, seen))

    # one that goes and comes back
    await stats(alpha, Gold=None)
    await stats(gamma, Gold="nan")
    await asyncio.sleep(1.5)
    seen = await page()
    check("the graph stays with it while there is none, or shows another number", seen and (seen["Chosen"] != "Gold" or seen["Now"].startswith("It does not")), seen)
    await stats(alpha, First=1)
    await stats(gamma, Gold=8)
    await asyncio.sleep(1.5)
    seen = await page()
    check("and goes back to the one that was picked", seen and seen["Chosen"] == "Gold" and seen["Selected"] == ["gamma"], seen)
    check("columns stay where they were, new ones come last", seen and [c for c in seen["Columns"] if c][:2] == [c for c in before["Columns"] if c][:2] and seen["Columns"].index("First") > seen["Columns"].index("Huge"), (before["Columns"], seen and seen["Columns"]))

    # at least one sample is taken with Tiny = 0
    await asyncio.sleep(max(0, start + 33 - time.time()))
    await stats(alpha, Tiny=5e-324)
    await stats(gamma, Gold="nan")
    await asyncio.sleep(1.5)
    await stats(gamma, Gold=11)
    check("a number next to nothing does not freeze the page", await page(Pick="alpha", Choose="Tiny"))
    await stats(alpha, Tiny=1.79e308)
    await asyncio.sleep(1.5)
    check("nor does the largest there is", await page())
    await stats(alpha, Tiny=-1.79e308)
    await asyncio.sleep(1.5)
    check("nor from one end to the other", await page())

    await asyncio.sleep(max(0, start + 66 - time.time()))
    seen = await page(Pick="gamma", Choose="Big")
    check("a large number that never changed did not change", seen and "+0 in" in seen["Now"], seen)
    seen = await page(Choose="Rate")
    check("nor did a fraction", seen and "+0 in" in seen["Now"], seen)
    seen = await page(Choose="Gold")
    check("being text for a moment does not lose what a number was before", seen and seen["Now"].startswith("11") and "+" in seen["Now"] and "+0" not in seen["Now"], seen)


if __name__ == "__main__":
    run(main)
