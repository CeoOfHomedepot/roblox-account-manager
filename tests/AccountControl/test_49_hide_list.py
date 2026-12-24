# seed: team
# phases: 2
"""The account list of Account Control can be hidden for more room. It stays hidden after a restart."""
import asyncio

from lib import *


async def on_page():
    return [line.split("|", 2) for line in await window("names")]


async def has(name, there):
    async def now():
        return any(line[-1] == name for line in await on_page()) == there
    return await until(now, 20) is not None


async def main():
    beta = await Client("beta").open()
    gamma = await Client("gamma").open()
    await window("open", "NavControl")

    if PHASE == 1:
        check("the list is there at first", await has("beta", True) and await has("Hide the account list", True))
        await window("press", "Hide the account list")
        check("hidden: the accounts are gone, the way back is there", await has("beta", False) and await has("Show the account list", True))
        await window("press", "Show the account list")
        check("shown again", await has("beta", True) and await has("Show the account list", False))
        await window("press", "Hide the account list")
        check("hidden again", await has("beta", False))
        check("the tabs are still there", await has("Output", True))
    else:
        check("still hidden after a restart", await has("Show the account list", True) and await has("beta", False))
        await window("press", "Show the account list")
        check("and it comes back", await has("beta", True))


asyncio.run(main())
finish()
