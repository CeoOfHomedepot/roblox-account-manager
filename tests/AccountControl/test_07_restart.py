# seed: team
# phases: 4
"""Locks survive the app being closed and started again; an owner that does not come back loses them, an owner that
never had to be connected (a lock taken through the web server) does not."""
import asyncio

from lib import *


async def main():
    if PHASE == 1:
        alpha, = await clients("alpha")
        check("alpha locks beta", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
        check("the web server locks epsilon for delta, which is not connected", api("LockAccount", Owner="delta", Account="epsilon") == (200, "epsilon"))
        await asyncio.sleep(1)
        return  # the runner now kills the app, as a crash or a restart would

    if PHASE == 2:
        alpha, = await clients("alpha")  # alpha's Roblox reconnects after the restart
        held = await shared(alpha)
        check("after the restart both locks are back", held == {"beta": "alpha", "epsilon": "delta"}, held)
        check("alpha still holds its account", [a["Name"] for a in (await alpha.req("Hive.Accounts"))["Accounts"] if a["Mine"]] == ["beta"])
        await asyncio.sleep(36)  # well past the half minute a restored lock's owner gets
        held = await shared(alpha)
        check("the owner that came back keeps its account", held["beta"] == "alpha", held)
        check("and the lock for an owner that never had to be connected is kept as well", held["epsilon"] == "delta", held)
        return

    if PHASE == 3:
        delta, = await clients("delta")  # this time alpha does not come back; delta looks on
        check("after another restart both locks are back again", await shared(delta) == {"beta": "alpha", "epsilon": "delta"})
        await asyncio.sleep(10)
        check("10 s in, alpha's lock is still there (a restored lock gets half a minute, however short the grace period)", (await shared(delta))["beta"] == "alpha")
        took = await until(lambda: gone(delta, "beta"), 40)
        check("an owner that does not come back loses its account", took is not None, took)
        check("delta releases epsilon", (await delta.req("Hive.Release")).get("Released") == ["epsilon"])
        await asyncio.sleep(3)
        return

    alpha, = await clients("alpha")
    check("locks that were freed are not brought back by the next restart", await shared(alpha) == {"beta": "", "epsilon": ""})


async def gone(client, name):
    return (await shared(client))[name] == ""


run(main)
