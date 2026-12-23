# seed: team JoinTimeoutSeconds=0
# launch: flaky
"""Each account's first launch fails and later ones work: extra tries make the difference. Also: a late answer never
reaches a newer connection of the same account."""
import asyncio

from lib import *


async def main():
    alpha, = await clients("alpha")

    plain = await alpha.req("Hive.Summon", Account="epsilon", PlaceId="7")
    check("without extra tries the failed launch is the answer", plain["Ok"] is False and "test launch failure" in plain.get("Error", ""), plain)
    await asyncio.sleep(1)
    check("and the account is free again", (await shared(alpha))["epsilon"] == "")

    # Launch on a claimed account, with tries of its own. The first try fails, the second (5 s later) works.
    check("alpha claims beta", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
    asked = await alpha.ask("Hive.Launch", Account="beta", PlaceId="7", Retries="2")
    await asyncio.sleep(1.5)
    told = alpha.events("Relaunching")
    check("the owner hears about the try that failed, and how many are left", [(e["Account"], e["RetriesLeft"]) for e in told] == [("beta", 1)], told)
    check("the launch has not been answered yet", alpha.answer(asked) is None)

    # Meanwhile the owner teleports: its script starts over on a new connection and counts its requests from 1 again
    alpha.cut()
    again, = await clients("alpha")
    again.rid = int(asked.lstrip("T")) - 1
    mine = await again.ask("Hive.Accounts")  # the new run's request has the very number the old run's launch had
    check("(the two requests really do share a number)", mine == asked, (mine, asked))
    await asyncio.sleep(7)
    replies = [m for m in again.inbox if m.startswith("hive:reply ")]
    check("the old run's late launch answer does not reach the new connection: it gets exactly its own answer",
          len(replies) == 1 and "Accounts" in replies[0], replies)
    check("which is the answer to what it asked", (again.answer(mine) or {}).get("Ok") is True)
    state = [a for a in (await again.req("Hive.Accounts"))["Accounts"] if a["Name"] == "beta"][0]
    check("the launch itself went through on the second try: beta is still alpha's and was launched", state["Mine"] and "TEST launch of beta into 7" in log(), state)
    check("with the join time turned off, an account that never connects stays locked", state["LockedBy"] == "alpha")


run(main)
