# seed: team
"""A script that causes line after line in the activity list, or sends huge values, holds nobody up."""
import asyncio, time

from lib import *


async def main():
    alpha, delta = await clients("alpha", "delta")
    began = time.time()

    await asyncio.gather(*[delta.req("Hive.Ready", Ready="true" if n % 2 == 0 else "false") for n in range(600)])
    check("the others are still answered", (await alpha.req("Hive.Accounts")).get("Ok"), time.time() - began)

    long = await alpha.req("Hive.Summon", PlaceId="7", JobId="j" * 5000)
    check("a job id that can't be one is refused", not long["Ok"] and "at most" in long["Error"], long)
    check("so is a name nobody has, however long", not (await alpha.req("Hive.Claim", Account="x" * 60000)).get("Ok"))
    lines = [l for l in log().splitlines() if "Account Control: " in l]
    check("no line in the log is endless", max(map(len, lines)) < 1200, max(map(len, lines)))
    check("a normal claim works after that", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))


run(main)
