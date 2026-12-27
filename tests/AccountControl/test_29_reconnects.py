# seed: crowd
"""Clients that connect again very quickly: the newer connection stays, in whatever order the two get through the handshake."""
import asyncio, socket

from lib import *


def dial():
    made = socket.create_connection(("127.0.0.1", PORT))
    made.setblocking(False)
    return made


async def shake(name, made):
    return await websockets.connect(url(name), sock=made, max_size=None)


async def works(ws):
    try:
        await ws.send(json.dumps({"Name": "Hive.Accounts", "Payload": {"Id": "9"}}))
        while True:
            if '"Id":"9"' in await asyncio.wait_for(ws.recv(), 10):
                return True
    except websockets.ConnectionClosed:
        return False


async def ended(ws):
    try:
        await asyncio.wait_for(ws.wait_closed(), 10)
        return True
    except asyncio.TimeoutError:
        return False


async def main():
    # The older one is held up until the newer one is in
    older, newer = dial(), dial()
    two = await shake("w1", newer)
    check("the newer one is in", await works(two))
    one = await shake("w1", older)
    check("the older one, coming through later, is let go", await ended(one))
    check("and the newer one stays", await works(two))
    await two.close()

    wrong = []

    async def rounds(name):
        for n in range(200):
            older, newer = dial(), dial()
            one, two = await asyncio.gather(shake(name, older), shake(name, newer))
            if not await works(two) or not await ended(one):
                wrong.append((name, n))
            if n % 2:
                await two.close()
            else:
                two.transport.abort()

    await asyncio.gather(*(rounds(f"w{n}") for n in range(1, 9)))
    check("1600 times two at once: always the newer one", wrong == [], wrong[:5])
    # "773 error fix": said at every start on a PC without Roblox. "display names": Roblox's own server did not answer
    wrong = [l for l in log().splitlines() if "ERROR" in l and "presence" not in l and "a second time" not in l and "Updater:" not in l and "773 error fix" not in l and "Failed to look up display names" not in l]
    check("nothing went wrong", wrong == [], wrong[:3])


run(main)
