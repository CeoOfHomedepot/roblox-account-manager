# seed: team LockGraceSeconds=30
# second: member
# launch: 1
"""A team of two PCs while things change: Account Control stopped and started on either, and an account that was on both."""
import asyncio
import socket

from lib import *


async def second(name, user_id):
    return await Client(name, port=SECOND_PORT, user_id=user_id).open()


async def connected():
    return (await team("state")).split()[2] == "1" and (await team("state", second=True)).split()[1] == "True"


async def gone():
    return (await team("state")).split()[2] == "0"


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    port = await team("port")
    joining = asyncio.create_task(team("join", await team("code"), second=True))
    while await team("allow", "yes") == "nobody":
        await asyncio.sleep(0.2)
    check("it joins", await joining == "joined")
    check("they are connected", await until(connected, 15) is not None)
    await asyncio.sleep(1)

    # an account that is on both
    may, twin = await second("may", 501), await second("beta", 102)
    r = await twin.req("Hive.Accounts")
    check("an account that is on both is not in", r["Ok"] is False and "another PC" in r["Error"], r)
    await team("forget", "beta")
    await asyncio.sleep(3)
    check("once it is only there its script starts over", twin.ws.close_code is not None)
    if twin.ws.close_code is None:
        r = await twin.req("Hive.Accounts")
        check("and is in", r["Ok"], r)
    else:
        twin.inbox.clear()
        await twin.open()
        r = await twin.req("Hive.Accounts")
        check("and is in", r["Ok"], r)

    check("a lock over both", (await may.req("Hive.Claim", Account="epsilon"))["Ok"])
    for times in range(4):
        await team("stop")
        await team("start")
        check("the main PC listens on the same port again", await team("port") == port, (port, await team("port")))
        check("and the other PC is back", await until(connected, 25) is not None, (await team("state"), await team("state", second=True)))
    await team("stop")
    with socket.socket() as other:
        other.bind(("127.0.0.1", int(port)))
        other.listen()
        await team("start")
        check("when another program has the port, it says so and takes no other", await team("port") == "0" and f"port {port}" in await team("state"), (await team("port"), await team("state")))
    check("the other PC is back once the port is free", await until(connected, 30) is not None and await team("port") == port, await team("state"))
    await team("stop", second=True)
    await asyncio.sleep(1)
    check("the main PC notices one that stopped", await until(gone, 5) is not None)
    await team("start", second=True)
    check("and one that started again", await until(connected, 15) is not None)
    await team("main", "anywhere")
    check("another way in is on the same port", await team("port") == port, (port, await team("port")))
    check("and the other PC is back then", await until(connected, 25) is not None)
    await team("leave")

    async def alone():
        return (await team("state", second=True)).startswith("None")

    check("when the main PC ends the team the other one works on its own", await until(alone, 8) is not None, await team("state", second=True))


run(main)
