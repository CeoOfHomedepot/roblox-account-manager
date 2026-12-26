# seed: team
"""A lock outlives stopping and starting Account Control, however fast the scripts ask again while it stops and as soon as it is back."""
import asyncio, websockets

from lib import *


async def greedy(name, more, got):
    """Asks for beta all the time, and connects again at once."""
    while more():
        try:
            async with websockets.connect(url(name), max_size=None) as ws:
                while more():
                    await ws.send(json.dumps({"Name": "Hive.Claim", "Payload": {"Id": "T1", "Account": "beta"}}))
                    reply = await ws.recv()
                    if reply.startswith("hive:reply ") and json.loads(reply[11:]).get("Ok"):
                        got.append(name)
        except (OSError, websockets.WebSocketException):
            await asyncio.sleep(0.01)


async def main():
    alpha, = await clients("alpha")
    check("alpha has beta", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
    await asyncio.sleep(1)

    going, got = True, []
    asking = asyncio.create_task(greedy("delta", lambda: going, got))
    await asyncio.sleep(0.5)

    for _ in range(5):
        await team("stop")
        await team("start")
        await asyncio.sleep(0.7)

    going = False
    await asyncio.wait([asking], timeout=5)
    check("nobody else got it meanwhile", got == [], len(got))

    alpha, = await clients("alpha")
    held = await shared(alpha)
    check("and alpha still has it", held.get("beta") == "alpha", held)


run(main)
