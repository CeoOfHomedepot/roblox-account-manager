# seed: team
# page: Output
"""The Errors list: the same error once, how often and where, wrong and endless values, a flood of different ones."""
import asyncio

from lib import *


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")

    async def error(client, text, **more):
        return await client.req("Error", Text=text, **more)

    await window("open", "ErrorsTab")
    await error(alpha, "Farm:42: Chest is nil\nsecond line", Count=10, Trace="stack of alpha")
    await error(beta, "Farm:42: Chest is nil\nsecond line", Count=4)
    await error(gamma, "Only gamma")
    for bad in ({}, {"Text": ""}, {"Text": "  \n "}):
        await gamma.req("Error", **bad)
    await error(gamma, "Odd count", Count="-5")
    await error(gamma, "Odd count", Count="99999999999999")
    await error(gamma, "L" * 200000, Trace="T" * 50000)
    await asyncio.sleep(1.5)
    seen = "\n".join(await window("names")) + "\n"
    check("each error is one line, the tab says how many", "Errors (4)" in seen, seen[-3000:])
    check("with how often, and on how many accounts", "|14\n" in seen and "2 accounts" in seen and "gamma" in seen, seen[-3000:])
    check("only the first line of it", "Farm:42: Chest is nil" in seen)
    check("odd numbers count once", "|2\n" in seen, seen[-3000:])
    check("and a long one is cut", "L" * 500 in seen and "L" * 501 not in seen)

    # gamma floods; what the others had stays
    for i in range(1500):
        await gamma.send("Error", Text=f"flood {i}")
    r = await error(gamma, "last")
    await asyncio.sleep(2)
    check("a flood of different ones is taken", r["Ok"], r)
    seen = "\n".join(await window("names")) + "\n"
    check("at most 200 are kept", "Errors (200)" in seen, [l for l in seen.splitlines() if "Errors" in l])
    stall = int((await window("stall", "3"))[-1])
    check("the window keeps answering", stall < 1500, stall)

    await window("press", "Clear")
    await asyncio.sleep(1.2)
    seen = "\n".join(await window("names")) + "\n"
    check("Clear empties it", "No errors." in seen and "Errors (" not in seen, seen[-1500:])


run(main)
