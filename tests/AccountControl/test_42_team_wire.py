# seed: team
# second: member
# launch: 1
"""The connection between two PCs at bad moments: the main PC stops while one says hello, launches are asked for while one comes in, and one side sends faster than the other reads."""
import asyncio, json, os

from lib import *
from teamwire import *


async def hello(port, key):
    wire = await Wire.to(port)
    wire.send(HELLO, 0, {"Version": "1", "Name": "Laptop", "Key": b64(key)})
    return wire


async def at_the_main():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    _, port, _, secret = read_code(await team("code"))
    key = os.urandom(32)
    wire = await Wire.to(port)
    await wire.ask(key, secret, "Laptop")
    await team("allow", "yes")
    check("it is in", (await wire.until(WELCOME)) is not None)
    wire.close()

    # it connects while Account Control is stopped here
    wire = await Wire.to(port)
    await team("stop")
    wire.send(HELLO, 0, {"Version": "1", "Name": "Laptop", "Key": b64(key)})
    got = await wire.read()
    check("a PC that comes while the main PC stops is not told that it was taken out", got is None, got)
    await team("start")
    await alpha.open()

    # launches asked for all the time, while it comes in again and again
    wire = await hello(port, key)
    await wire.until(WELCOME)
    wire.send(ACCOUNTS, 0, [{"Name": "bad2", "Shared": True}])
    await asyncio.sleep(0.5)
    asking = True

    async def ask():
        while asking:
            await alpha.send("Hive.Summon", Account="bad2", PlaceId="5")
            await alpha.send("Hive.Release", Account="bad2")
            await asyncio.sleep(0.001)

    hammer, first = asyncio.create_task(ask()), []
    for _ in range(15):
        wire.close()
        await asyncio.sleep(0.2)
        wire = await hello(port, key)
        got = await wire.read()
        first.append(got and got[0])
    asking = False
    await hammer
    check("the first it hears is always that it is in", set(first) == {WELCOME}, first)
    wire.close()

    # a script here sends one there more than its PC takes in
    await asyncio.sleep(1)
    alpha = await Client("alpha").open()
    wire = await hello(port, key)
    await wire.until(WELCOME)
    wire.send(ACCOUNTS, 0, [{"Name": "bad1", "Uses": True}])
    await asyncio.sleep(0.3)
    wire.send(OPENED, 1, {"Name": "bad1", "JobId": "x"})
    await asyncio.sleep(0.3)
    wire.writer.transport.pause_reading()
    for _ in range(900):
        await alpha.send("Hive.Send", To="bad1", Content="x" * 200_000)
    r = await alpha.req("Hive.Accounts", timeout=10)
    check("the main PC still works", r["Ok"], r)
    wire.writer.transport.resume_reading()
    got = await wire.until(DROP, 8)
    check("the client that is behind is let go, as on one PC", got is not None and got[1] == 1, got and got[:2])
    wire.send(OPENED, 2, {"Name": "bad1", "JobId": "x"})
    wire.send(SAID, 2, {"Name": "Hive.Accounts", "Payload": {"Id": "T1"}})
    check("and its PC stays connected", (await wire.until(TELL)) is not None)
    wire.close()
    await team("leave")


async def at_the_other():
    context, fingerprint = certificate()
    came = asyncio.Queue()
    server = await asyncio.start_server(lambda r, w: came.put_nowait(Wire(r, w)), "127.0.0.1", 0, ssl=context, limit=2 ** 26)
    port = server.sockets[0].getsockname()[1]
    joining = asyncio.create_task(team("join", write_code("127.0.0.1", port, fingerprint, os.urandom(10)), second=True))
    wire = await asyncio.wait_for(came.get(), 10)
    await wire.take("Main")
    wire = await asyncio.wait_for(came.get(), 10)
    await wire.until(HELLO)
    wire.send(WELCOME, 0, {"Name": "Main"})
    check("it joins", await joining == "joined")
    await wire.until(ACCOUNTS)
    await asyncio.sleep(0.5)

    sue = await Client("sue", port=SECOND_PORT, user_id=502, ping=False).open()
    await wire.until(OPENED)
    wire.writer.transport.pause_reading()

    async def flood():
        for _ in range(900):
            await sue.send("Hive.Send", To="may", Content="x" * 200_000)
        await sue.send("Hive.Accounts", Id="T99")

    flooding = asyncio.create_task(flood())
    await asyncio.sleep(8)
    wire.writer.transport.resume_reading()
    count = 0
    while (got := await wire.read(8)) is not None and b"T99" not in got[2]:
        count += got[0] == SAID
    await asyncio.wait([flooding], timeout=1)
    check("a script that says more than the network takes waits, and nothing of it is lost", got is not None and count >= 900, (count, got and got[:2]))
    wire.close()
    server.close()
    await team("leave", second=True)


async def main():
    await at_the_main()
    await at_the_other()


if __name__ == "__main__":
    run(main)
