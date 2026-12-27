# seed: team
# page: Output
"""The Output list against scripts that mean harm: text the window can't draw, floods from several accounts at once, a removed account."""
import asyncio

from lib import *

ACCENTS = "\u0301" * 1990


async def names():
    return "\n".join(await window("names")) + "\n"


async def main():
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    async def error(client, text, **more):
        return await client.req("Error", Text=text, **more)

    # Drawing any of these ended the whole app: thousands of accents on one letter, and accents on letters of another script
    await window("open", "OutputTab")
    for i, trace in enumerate(["z" + ACCENTS, ACCENTS, "\u0915" + "\u0301\u0915" * 990, "\u1100" + ("\u0301" * 8 + "\u1161") * 220, "a" + ("\u0301" * 8 + "\U0001F3FB") * 200]):
        await error(alpha, f"Drawn {i}", Trace=trace)
        await asyncio.sleep(1.3)
        await window("pick", f"alpha: Drawn {i}")
        await asyncio.sleep(0.7)
        await alpha.send("Log", Content=trace * 2, Kind="Warning")
        await asyncio.sleep(0.7)
    check("text the window can't draw does no harm", (await error(alpha, "Drawn all"))["Ok"])

    await error(alpha, "One line\rtwo\u2028three\u0085four")
    await error(alpha, "Safe\u202e gnp\u2066.\0exe")
    await asyncio.sleep(1.3)
    seen = await names()
    check("every kind of line break is one", "alpha: One line\n" in seen and "\r" not in seen and "\u2028" not in seen, seen[-2500:])
    check("nothing turns the text around or ends it", "alpha: Safe gnp. exe\n" in seen, seen[-2500:])

    # The same endless different errors from two accounts, as when both run the same script
    await error(beta, "What it had", Count=3)
    for i in range(210):
        await gamma.send("Error", Text=f"flood {i}")
        await delta.send("Error", Text=f"flood {i}")
    for i in range(30):  # one after the other: each of these is on both by the time the next one comes
        await error(gamma, f"flood again {i}")
        await error(delta, f"flood again {i}")
    await error(beta, "What it had")
    await asyncio.sleep(1.5)
    check("two accounts that flood together don't push out what another had", "What it had  (x4)" in (await names()).replace("\u00d7", "x"))  # it was still there

    async def cleared():
        return "What it had" not in await names()

    async def both():
        seen = await names()
        return "Only one" in seen and "2 accounts: Both" in seen

    await window("press", "Clear")
    await until(cleared, 10)  # the press is only on its way when it returns, and would take the next errors along
    await error(gamma, "Only one")
    await error(gamma, "Both")
    await error(beta, "Both")
    check("before it is removed", await until(both, 10) is not None, (await names())[-2500:])
    await window("select", "gamma")
    await window("press", "\uE74D")
    await asyncio.sleep(1)
    await window("press", "Yes")
    await asyncio.sleep(1.5)
    seen = await names()
    check("a removed account does not count any more", "beta: Both\n" in seen and "2 accounts" not in seen, seen[-2500:])


run(main)
