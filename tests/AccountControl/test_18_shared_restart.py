# seed: team
# phases: 2
"""Shared memory when the app starts again: a value that did not change meanwhile keeps its version, so whoever watches
it is not told of a change that never was."""
import asyncio, json

from lib import *

NOTES = os.path.join(DIR, "shared_restart.json")
S = "Hive.Shared."


async def main():
    (beta,) = await clients("beta")

    if PHASE == 1:
        kept = await beta.req(S + "Set", Key="Boss", Value='"alive"')
        json.dump(kept["Version"], open(NOTES, "w"))
        await asyncio.sleep(1.8)  # it is written a second after the last change
        return

    boss = await beta.req(S + "Get", Key="Boss")
    check("a value that did not change has the same version after a restart", boss.get("Version") == json.load(open(NOTES)), boss)
    more = await beta.req(S + "Set", Key="Boss", Value='"dead"')
    check("and a new one when it changes", int(more["Version"]) > int(boss["Version"]), more)


run(main)
