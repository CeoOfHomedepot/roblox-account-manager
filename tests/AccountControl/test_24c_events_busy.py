# seed: team
# script: test_24c_events_busy.lua
"""More messages than fit wait for a script that is busy: it still hears who left. And a script that fails stops listening."""
import asyncio

from lib import *


async def seen(text, seconds=15):
    return await until(lambda: asyncio.sleep(0, result=any(text in line for line in script_output())), seconds, 0.1) is not None


async def main():
    check("it runs", await seen("PHASE waiting", 20))
    gamma, alpha = await clients("gamma", "alpha")
    for i in range(5100):
        await gamma.ask("TellManager", Content="m")
    r = await gamma.req("TellManager", Content="one more")
    check("too many are waiting, and the sender hears so", r["Ok"] is False and "too much waiting" in r["Error"], r)
    check("the script is still busy", not await seen("PHASE woke", 0.1))
    await alpha.close()
    check("who left meanwhile is heard all the same", await seen("PHASE woke") and await seen("out\talpha", 5), script_output()[-4:])
    r = await gamma.req("TellManager", Content="caught up")
    check("messages are taken again", r["Ok"] and await seen("heard\tcaught up", 5), r)
    check("an error in the script itself ends it", await until(lambda: asyncio.sleep(0, result=script_done()), 10, 0.1) is not None, script_output()[-3:])
    r = await gamma.req("TellManager", Content="anyone?")
    check("and then nobody listens", r["Ok"] is False and "No script" in r["Error"], r)


run(main)
