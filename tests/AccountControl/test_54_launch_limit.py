# seed: team-relaunch LaunchesPerMinute=1
# launch: 1
"""Launches asked for at the same moment keep to the limit too, and the ones turned down lock nothing."""
import asyncio

from lib import *


async def main():
    alpha, = await clients("alpha")
    loop = asyncio.get_running_loop()
    got = await asyncio.gather(*[loop.run_in_executor(None, lambda: api("LaunchAndLock", Owner="alpha", PlaceId="7")) for _ in range(8)])

    check("of eight at once one is launched, the others get 429", sorted(g[0] for g in got) == [200] + [429] * 7, got)
    held = [name for name, owner in (await shared(alpha)).items() if owner == "alpha"]
    check("and only the launched account is locked", held == [g[1] for g in got if g[0] == 200], held)
    check("a script is turned down too", "Too many launches" in (await alpha.req("Hive.Summon", PlaceId="7")).get("Error", ""))


run(main)
