# seed: team AutoExecute=1
"""The script an account runs each time it connects: sent once, to the connection it belongs to, and only once it listens."""
import asyncio

import websockets

from lib import *

SCRIPT = 'execute print("hello")\nprint(2)'


async def bare(name):
    """A connection that has not pinged yet."""
    ws = await websockets.connect(url(name), max_size=None)
    got = []

    async def pump():
        try:
            async for message in ws:
                got.append(message)
        except Exception:
            pass

    asyncio.create_task(pump())
    return ws, got


async def ping(ws):
    await ws.send(json.dumps({"Name": "ping"}))
    await asyncio.sleep(0.4)


def runs(got):
    return [m for m in got if m.startswith("execute ")]


async def main():
    gamma, alpha = await clients("gamma", "alpha")
    await asyncio.sleep(2.5)
    check("it runs once, however often it pings", runs(gamma.inbox) == [SCRIPT], gamma.inbox)
    check("an account without a script gets none", runs(alpha.inbox) == [], alpha.inbox)
    await gamma.close()
    await asyncio.sleep(0.5)

    one, first = await bare("gamma")
    await asyncio.sleep(0.5)
    check("nothing is sent before it listens", runs(first) == [], first)
    two, second = await bare("gamma")
    await asyncio.sleep(0.3)
    await ping(two)
    await ping(two)
    check("of two connections right after each other only the newer one gets it, once", runs(first) == [] and runs(second) == [SCRIPT], (first, second))
    await two.close()
    await asyncio.sleep(0.5)

    three, third = await bare("gamma")
    await ping(three)
    check("and again the next time it connects", runs(third) == [SCRIPT], third)


run(main)
