# seed: team
# page: Output
"""The Output tab: errors once each with how often and where, wrong and endless values, a flood, and the filter."""
import asyncio
import re

from lib import *


async def names():
    return "\n".join(await window("names")) + "\n"


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")

    async def error(client, text, **more):
        return await client.req("Error", Text=text, **more)

    await alpha.send("Log", Content="just saying")
    await alpha.send("Log", Content="watch out", Kind="Warning")
    await alpha.send("Log", Content="odd kind", Kind="x")
    await error(alpha, "Farm:42: Chest is nil", Count=10, Trace="stack of alpha")
    await error(beta, "Farm:42: Chest is nil", Count=4)
    await error(gamma, "Only one")
    for bad in ({}, {"Text": ""}, {"Text": "  \n "}):
        await gamma.req("Error", **bad)
    await error(gamma, "Odd count", Count="-5")
    await error(gamma, "Odd count", Count="99999999999999")
    await asyncio.sleep(1.5)
    seen = await names()
    check("everything is shown while nothing is ticked", all(x in seen for x in ("just saying", "watch out", "odd kind", "Only one")), seen[-3000:])
    check("an error is one line, with how often and where", re.search(r"\|2 accounts: Farm:42: Chest is nil  \(.14\)", seen), seen[-3000:])
    check("odd numbers count once", "gamma: Odd count  (" in seen and "9999" not in seen, seen[-3000:])

    seen = "\n".join(await window("drop", "Filter the output|Warnings")) + "\n"
    check("only warnings", "watch out" in seen and "just saying" not in seen and "Only one" not in seen, seen[-900:])
    seen = "\n".join(await window("drop", "Filter the output|Errors")) + "\n"
    check("warnings and errors", "watch out" in seen and "just saying" not in seen and "Only one" in seen, seen[-900:])
    seen = "\n".join(await window("drop", "Filter the output|Warnings")) + "\n"
    check("only errors", "watch out" not in seen and "just saying" not in seen and "Only one" in seen, seen[-900:])

    await window("pick", "gamma: Only one")
    await alpha.send("Log", Content="between them, not shown")
    for _ in range(2):  # the first brings it to the end, the second leaves it there
        await error(gamma, "Only one")
        await asyncio.sleep(1.5)
    seen = await names()
    check("one that is selected stays so when it happens again", re.search(r"Only one  \(.3\)", seen) and "|ErrorWhere|" in seen, seen[-900:])

    # gamma floods; the window goes on, and nothing ticked is everything again
    for i in range(800):
        await gamma.send("Error", Text=f"flood {i}")
    r = await error(gamma, "L" * 200000, Trace="T" * 50000)
    stall = int((await window("stall", "3"))[-1])
    check("a flood of different ones is taken, and the window keeps answering", r["Ok"] and stall < 1500, (r, stall))
    seen = await names()
    check("a long one is cut", "L" * 500 in seen and "L" * 501 not in seen)
    await window("press", "Clear")
    await asyncio.sleep(1.2)
    seen = await names()
    check("Clear empties it, and says why nothing is there", "Nothing of what is ticked" in seen and "flood" not in seen, seen[-1500:])
    await alpha.send("Log", Content="after")
    seen = "\n".join(await window("drop", "Filter the output|Errors")) + "\n"
    check("nothing ticked is everything again", "after" in seen, seen[-1500:])


run(main)
