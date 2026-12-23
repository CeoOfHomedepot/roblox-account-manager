# seed: team
# page: Output
"""One account that floods the Output tab does not push out what the others have in it; a line that moves while it is filtered out."""
import asyncio

from lib import *


async def names():
    return "\n".join(await window("names")) + "\n"


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")
    await alpha.req("Error", Text="Mistake A")
    await alpha.send("Log", Content="alpha was here")
    await beta.req("Error", Text="Mistake B")
    await asyncio.sleep(1)

    for i in range(3000):
        await gamma.send("Error", Text="same again", Count=1)
    for i in range(1500):
        await gamma.send("Error", Text=f"flood {i}")
        await gamma.send("Log", Content=f"noise {i}")
    r = await gamma.req("Error", Text="last")
    stall = int((await window("stall", "3"))[-1])
    seen = await names()
    check("the window keeps answering", r["Ok"] and stall < 1500, (r, stall))
    top = "\n".join(await window("top", "OutputList"))
    check("the others' lines are still there", all(x in top for x in ("Mistake A", "alpha was here", "Mistake B")), [l for l in top.splitlines() if "ListItem" in l][:5])
    check("and the newest of the one that floods", "gamma: last" in seen, seen[-800:])

    seen = "\n".join(await window("drop", "Filter the output|Warnings"))
    for i in range(50):
        await gamma.send("Error", Text="last", Count=1)
        await alpha.send("Error", Text="Mistake A", Count=1)
        await alpha.send("Log", Content=f"warned {i}", Kind="Warning")
    await asyncio.sleep(2)
    seen = await names()
    check("lines that move while they are filtered out do no harm", "warned 49" in seen and "Mistake A" not in seen, seen[-800:])
    seen = "\n".join(await window("drop", "Filter the output|Warnings")) + "\n"
    check("and are there again without the filter", "Mistake A" in seen and "warned 49" in seen, seen[-800:])


run(main)
