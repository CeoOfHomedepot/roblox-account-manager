# seed: team LockGraceSeconds=5 JoinTimeoutSeconds=6
# launch: 1
"""Launches on another PC when things go wrong half way: it is freed, the connection is replaced or lost, or the account is gone there."""
import asyncio, json, os

from lib import *
from teamwire import *

ACCOUNTS_THERE = [{"Name": "boss", "Uses": True}, {"Name": "farm1", "UserId": 601, "Shared": True}, {"Name": "farm2", "UserId": 602, "Shared": True}]


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    _, port, _, secret = read_code(await team("code"))
    key = os.urandom(32)

    async def come():
        wire = await Wire.to(port)
        wire.send(HELLO, 0, {"Version": "1", "Name": "Laptop", "Key": b64(key)})
        await wire.until(WELCOME)
        wire.send(ACCOUNTS, 0, ACCOUNTS_THERE)
        await asyncio.sleep(0.3)
        return wire

    wire = await Wire.to(port)
    await wire.ask(key, secret, "Laptop")
    await team("allow", "yes")
    await wire.until(WELCOME)
    wire = await come()

    async def told(kind, wire, timeout=5):
        got = await wire.until(kind, timeout)
        return got and (got[1], json.loads(got[2]))

    async def holder(name):
        return (await shared(alpha)).get(name)

    # freed while it is being launched
    asked = await alpha.ask("Hive.Summon", Account="farm1", PlaceId="5")
    number, order = await told(LAUNCH, wire)
    await alpha.req("Hive.Release", Account="farm1")
    first = await told(CLOSE, wire)
    wire.send(RESULT, first[0], {"Closed": 0})
    r = await epsilon.req("Hive.Accounts")
    check("one that is still being launched there is not free", not next(a for a in r["Accounts"] if a["Name"] == "farm1")["Free"])
    wire.send(RESULT, number, {"Result": "Success"})
    stray = await told(CLOSE, wire)
    check("what was started for nobody is closed again", stray and stray[1]["Account"] == "farm1", stray)
    wire.send(RESULT, stray[0], {"Closed": 1})
    check("and the script is told", await until(lambda: said(alpha, asked), 5) is not None)

    # never joined: launched again, then freed
    asked = await alpha.ask("Hive.Summon", Account="farm1", PlaceId="6", Retries="1")
    number, order = await told(LAUNCH, wire)
    wire.send(RESULT, number, {"Result": "Success"})
    got = await told(CLOSE, wire, 12)
    wire.send(RESULT, got[0], {"Closed": 1})
    again = await told(LAUNCH, wire)
    check("one that never joined is launched again", again and again[1]["Place"] == 6, again)
    wire.send(OPENED, 11, {"Name": "farm1", "JobId": "j"})
    wire.send(SAID, 11, {"Name": "ping"})
    wire.send(RESULT, again[0], {"Result": "Success"})
    await asyncio.sleep(3)
    check("and stays when it joined", await holder("farm1") == "alpha")

    # a newer connection takes over while the old one hangs
    wire.send(OPENED, 12, {"Name": "boss", "JobId": "j"})
    wire.send(SAID, 12, {"Name": "Hive.Claim", "Payload": {"Id": "T1", "Account": "epsilon"}})
    await asyncio.sleep(0.5)
    check("one there holds one here", await holder("epsilon") == "boss")
    old, wire = wire, await come()
    for at, name in (21, "boss"), (22, "farm1"):
        wire.send(OPENED, at, {"Name": name, "JobId": "j"})
    old.send(SAID, 12, {"Name": "Hive.Release", "Payload": {"Id": "T2"}})
    pinging = True

    async def pings():
        while pinging:
            for at in 21, 22:
                wire.send(SAID, at, {"Name": "ping"})
            await asyncio.sleep(1)

    beat = asyncio.create_task(pings())
    await asyncio.sleep(8)
    check("locks stay when the connection is replaced", await holder("epsilon") == "boss" and await holder("farm1") == "alpha", await shared(alpha))

    # lost in the middle of a launch, and freed while it is away
    asked = await alpha.ask("Hive.Summon", Account="farm2", PlaceId="7")
    await told(LAUNCH, wire)
    pinging = False
    await beat
    wire.close()
    check("a launch that cannot be known about fails", await until(lambda: said(alpha, asked), 8) is not None)
    await alpha.req("Hive.Release", Account="farm1")
    await asyncio.sleep(1)
    wire = await come()
    closed = set()
    for _ in range(2):
        number, order = await told(CLOSE, wire)
        wire.send(RESULT, number, {"Closed": 1})
        closed.add(order["Account"])
    check("what was freed meanwhile is closed when it is back", closed == {"farm1", "farm2"}, closed)

    # the account goes away there while it is held and launched
    asked = await alpha.ask("Hive.Summon", Account="farm1", PlaceId="8", Wait="10")
    number, order = await told(LAUNCH, wire, 12)
    wire.send(ACCOUNTS, 0, ACCOUNTS_THERE[:1])
    await asyncio.sleep(0.5)
    wire.send(RESULT, number, {"Result": "Success"})
    got = await told(CLOSE, wire)
    wire.send(RESULT, got[0], {"Closed": 0})
    got = await told(CLOSE, wire)
    wire.send(RESULT, got[0], {"Closed": 0})
    check("a launch of one that is gone there ends", await until(lambda: said(alpha, asked), 8) is not None)
    wire.send(ACCOUNTS, 0, ACCOUNTS_THERE)
    await asyncio.sleep(0.5)
    r = await alpha.req("Hive.Claim", Account="farm1")
    check("and it can be had when it is back", r["Ok"], r)
    wire.close()
    await team("leave")


async def said(client, asked):
    return any(m.startswith("hive:reply ") and json.loads(m[11:])["Id"] == asked for m in client.inbox)


run(main)
