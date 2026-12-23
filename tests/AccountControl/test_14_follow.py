# seed: team JoinTimeoutSeconds=4
# launch: 1
"""Summon with Follow: the account is launched after its owner (the owner's user id), not into a place, also when it is tried again."""
import asyncio

from lib import *


async def main():
    alpha, = await clients("alpha")

    got = await alpha.req("Hive.Summon", Account="beta", PlaceId="7", JobId="some-server", Follow="true", Retries="1")
    check("alpha summons beta by following", got.get("Account") == "beta", got)
    check("it is launched after alpha's user id, not into the place", "TEST launch of beta after user 101" in log() and "TEST launch of beta into" not in log())
    took = await until(lambda: twice(), 15)
    check("it never joined, so it follows again", took is not None and "TEST launch of beta into" not in log(), took)
    await alpha.req("Hive.Release")
    await asyncio.sleep(3)

    check("a claim ignores Follow", (await alpha.req("Hive.Claim", Account="beta", Follow="true")).get("Ok"))
    check("a plain launch of the same account goes into the place again", (await alpha.req("Hive.Launch", Account="beta", PlaceId="7")).get("Ok") and "TEST launch of beta into 7" in log())
    check("a summon without Follow is as before", (await alpha.req("Hive.Summon", Account="epsilon", PlaceId="7")).get("Ok") and "TEST launch of epsilon into 7" in log())


async def twice():
    return log().count("TEST launch of beta after user 101") == 2


run(main)
