# seed: team JoinTimeoutSeconds=0 LaunchesPerMinute=1
# launch: joinsoff
"""Summon with Follow while the owner's joins are off: a clear error, nothing is launched, and the account is free at once."""
import asyncio

from lib import *


async def main():
    alpha, = await clients("alpha")

    got = await alpha.req("Hive.Summon", Account="beta", PlaceId="7", Follow="true", Retries="3")
    check("the reason says alpha's joins are off", got["Ok"] is False and "alpha's joins are off" in got.get("Error", ""), got)
    lost = [e["Reason"] for e in alpha.events("LockLost")]
    check("so does LockLost", len(lost) == 1 and "joins are off" in lost[0], lost)
    check("nothing was launched", "TEST launch of beta" not in log())
    check("and it was not tried again, as that cannot help", alpha.events("Relaunching") == [])
    await until(lambda: free(alpha), 8)
    check("beta is free again", await free(alpha))
    got = await alpha.req("Hive.Summon", Account="beta", PlaceId="7")
    check("it can be summoned the usual way straight away, as the refusal did not count as a launch", got.get("Ok") and "TEST launch of beta into 7" in log(), got)


async def free(client):
    return any(a["Name"] == "beta" and a["Free"] for a in (await client.req("Hive.Accounts"))["Accounts"])


run(main)
