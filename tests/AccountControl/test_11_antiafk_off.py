# seed: team General.AntiAfk=false
"""Anti-AFK switched off: a script that connects is told "off" once (it may still have its own on from an earlier run of
the manager), and a script that never answers (an older Nexus.lua) is not told again and again."""
import asyncio

from lib import *


async def main():
    alpha, = await clients("alpha")
    told = await until(lambda: asyncio.sleep(0, "hive:antiafk off" in alpha.inbox), 15)
    check("a connected script is told to switch its anti-AFK off", told is not None, alpha.inbox)
    check("and not told to switch it on", "hive:antiafk on" not in alpha.inbox, alpha.inbox)

    alpha.take()
    await asyncio.sleep(12)  # no answer, like an older Nexus.lua
    check("a script that does not answer is told only once", not any("antiafk" in m for m in alpha.inbox), alpha.inbox)

    await alpha.close()
    alpha = await Client("alpha").open()
    told = await until(lambda: asyncio.sleep(0, "hive:antiafk off" in alpha.inbox), 15)
    check("after connecting again it is told once more", told is not None, alpha.inbox)


run(main)
