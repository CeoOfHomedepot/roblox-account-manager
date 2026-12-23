# seed: team
# phases: 2
"""What Nexus:SaveState keeps: the same value again is not written again, and an account that was removed leaves nothing behind."""
import asyncio, json, os

from lib import *

FILE = os.path.join(DIR, "AccountControlState.json")


def saved():
    return {each["Key"]: json.loads(each["Json"]) for each in json.load(open(FILE))}


async def main():
    if PHASE == 2:
        await asyncio.sleep(2)
        check("a removed account's progress is gone, the others' is not", saved() == {"101/": "alpha", "103/": 2}, saved())
        return

    alpha, beta, gamma = await clients("alpha", "beta", "gamma")
    await alpha.req("State.Save", Value='"alpha"')
    await beta.req("State.Save", Value='"beta"')
    await gamma.req("State.Save", Value="1")
    await asyncio.sleep(2)
    written = os.stat(FILE).st_mtime_ns

    for _ in range(5):
        r = await gamma.req("State.Save", Value="1")
    await asyncio.sleep(2)
    check("the same again is fine, and not written again", r["Ok"] and os.stat(FILE).st_mtime_ns == written, r)

    await gamma.req("State.Save", Value="2")
    await asyncio.sleep(2)
    check("a change is written", saved()["103/"] == 2, saved())

    # beta is gone from the account manager by its next start
    json.dump([{"Username": name, "UserID": id} for name, id in IDS.items() if name != "beta"], open(os.path.join(DIR, "AccountData.json"), "w"))


run(main)
