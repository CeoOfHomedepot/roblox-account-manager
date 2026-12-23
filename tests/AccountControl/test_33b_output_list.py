# seed: team
# page: Output
"""The Output tab while errors keep coming: the one that is read stays selected, with and without a filter, and lines stay in order."""
import asyncio

from lib import *


async def names():
    return "\n".join(await window("names")).replace("  (\u00d7", "  (x")  # as the console's letters allow


def lines(seen, *parts):
    """Which of these texts the list shows, in its order."""
    at = [(seen.find(part), part) for part in parts]
    return [part for where, part in sorted(at) if where >= 0]


async def main():
    alpha, beta = await clients("alpha", "beta")
    await alpha.send("Log", Content="line one")
    await alpha.req("Error", Text="Farm:1: first", Trace="trace of first")
    await alpha.req("Error", Text="Farm:2: second", Trace="trace of second")
    await alpha.send("Log", Content="line two")
    await asyncio.sleep(1.5)
    await window("pick", "alpha: Farm:1: first")
    seen = await names()
    check("clicking an error tells more about it", "ErrorText" in seen, seen[-1500:])
    check("lines are in the order they came", lines(seen, "line one", "Farm:1", "Farm:2", "line two") == ["line one", "Farm:1", "Farm:2", "line two"], seen[-1500:])

    for _ in range(3):
        await alpha.req("Error", Text="Farm:1: first")
    await asyncio.sleep(1.5)
    seen = await names()
    check("one that happens again counts up, at the end", lines(seen, "line two", "Farm:1") == ["line two", "Farm:1"] and "Farm:1: first  (x4)" in seen, seen[-1500:])
    check("and stays selected", "ErrorText" in seen, seen[-1500:])

    await window("drop", "Filter the output|Errors")
    seen = await names()
    check("also when a filter comes on that shows it", "ErrorText" in seen, seen[-1500:])
    await beta.req("Error", Text="Farm:2: second")
    await alpha.req("Error", Text="Farm:1: first")
    await asyncio.sleep(1.5)
    seen = await names()
    check("in the filtered list it moves as well", lines(seen, "Farm:2", "Farm:1") == ["Farm:2", "Farm:1"] and "line two" not in seen, seen[-1500:])
    check("and stays selected there", "ErrorText" in seen, seen[-1500:])

    await window("open", "NavAccounts")
    await alpha.send("Log", Content="while away")
    await beta.req("Error", Text="Farm:2: second", Count="7")
    await asyncio.sleep(1)
    await window("open", "NavControl")
    await asyncio.sleep(1)
    seen = await names()
    check("the filter is the same after leaving the page and coming back", "while away" not in seen and "2 accounts: Farm:2: second  (x9)" in seen, seen[-1500:])


run(main)
