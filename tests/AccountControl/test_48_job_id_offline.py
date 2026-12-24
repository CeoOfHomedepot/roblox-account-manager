# seed: team
"""The Job ID column of the Account Control list: there while an account is in a game, gone once it is offline."""
import asyncio

import websockets

from lib import *


async def shown(job, there):
    async def now():
        names = [line.split("|", 2)[-1] for line in await window("names")]
        return "beta" in names and (job in names) == there  # the list itself has to be on screen
    return await until(now, 20) is not None


async def main():
    await window("open", "NavControl")
    await window("maximize")  # with little room there is no Job ID column
    first = await websockets.connect(url("beta", job="job-1st"))
    other = await websockets.connect(url("gamma", job="job-own"))
    check("in a game: its Job ID is in the list", await shown("job-1st", True))

    second = await websockets.connect(url("beta", job="job-2nd"))
    check("in another server before the first connection ended: the new Job ID", await shown("job-2nd", True))
    await first.close()
    await asyncio.sleep(1)
    check("the end of the older connection leaves the new Job ID", await shown("job-2nd", True))

    await second.close()
    check("offline: no Job ID", await shown("job-2nd", False))
    check("an account that is still in its game keeps its own", await shown("job-own", True))

    third = await websockets.connect(url("beta", job="job-3rd"))
    check("back in a game: the Job ID is there again", await shown("job-3rd", True))
    await third.close()
    await other.close()


asyncio.run(main())
finish()
