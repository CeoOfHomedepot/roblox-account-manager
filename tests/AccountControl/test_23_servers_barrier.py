# seed: team
"""Nexus:GetServers (one look for everybody; the servers come from a file here) and Nexus:Barrier over the wire."""
import asyncio
import json
import os
import time

from lib import *

PAGE = os.environ["RAM_TEST_SERVERS"]


def looks():
    return open(PAGE + ".log").read().splitlines() if os.path.exists(PAGE + ".log") else []


async def main():
    json.dump({"nextPageCursor": None, "data": [{"id": f"s{i}", "playing": i, "maxPlayers": 10, "fps": 60.0, "ping": i * 20} for i in range(1, 11)] + [{"id": "s1", "playing": 1, "maxPlayers": 10}]}, open(PAGE, "w"))
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    async def ask(who, **options):
        return await who.req("GetServers", timeout=20, PlaceId="1818", **options)

    got = await asyncio.gather(*(ask(c, Not="s2") for c in (alpha, beta, gamma, delta) for _ in range(5)))
    check("twenty at once: all get them, full and own server left out", all(r["Ok"] and [s["JobId"] for s in r["Servers"]] == ["s1"] + [f"s{i}" for i in range(3, 10)] for r in got), got[0])
    check("and Roblox is asked once", looks() == ["1818 False"], looks())
    r = await ask(gamma, MinPlayers=3, MaxPlayers=6, MaxPing=100, FreeSlots=5, Limit=2)
    check("the options narrow it down", [s["JobId"] for s in r["Servers"]] == ["s3", "s4"], r)
    r = await gamma.req("GetServers", timeout=20, PlaceId="404")
    check("an error is passed on", r["Ok"] is False and "404" in r["Error"], r)
    check("a wrong place", not (await gamma.req("GetServers", PlaceId="1/../x"))["Ok"] and not (await gamma.req("GetServers"))["Ok"])
    many = await asyncio.gather(*(gamma.req("GetServers", timeout=20, PlaceId=str(5000 + i)) for i in range(20)))
    check("one script cannot send the app looking without end", sum(r["Ok"] for r in many) <= 12 and len(looks()) <= 13, len(looks()))

    # Barrier. gamma and delta have both switches off until they are given one
    B = "Hive.Barrier"
    r = await gamma.req(B, Name="Go", Count=2)
    check("not for an account that does not work with others", r["Ok"] is False, r)

    first = asyncio.create_task(alpha.req(B, timeout=20, Name="Go", Count=2))
    await asyncio.sleep(0.5)
    check("one of two waits", not first.done())
    r = await beta.req(B, Name="Go", Count=3)
    check("another number is an error, and the one waiting goes on waiting", r["Ok"] is False and "for 2" in r["Error"] and not first.done(), r)
    second = await beta.req(B, Name="Go", Count=2)
    check("the second lets both go, in the order they came", (await first).get("Place") == 1 and second.get("Place") == 2, second)

    old = asyncio.create_task(alpha.req(B, timeout=20, Name="Twice", Count=2))
    await asyncio.sleep(0.3)
    new = asyncio.create_task(alpha.req(B, timeout=20, Name="Twice", Count=2))
    check("the same account twice counts once", (await old)["Ok"] is False and not new.done())
    r = await beta.req(B, Name="Twice", Count=2)
    check("and its newer request goes on", r["Ok"] and (await new)["Ok"], r)

    began = time.time()
    r = await alpha.req(B, timeout=20, Name="Alone", Count=2, Seconds=1)
    check("gives up after its time", r["Ok"] is False and "in time" in r["Error"] and time.time() - began < 6, r)
    for bad in ({"Count": 2}, {"Name": "x"}, {"Name": "x", "Count": 0}, {"Name": "x", "Count": 1.5}, {"Name": "x", "Count": -1}, {"Name": "x", "Count": 999999999999}):
        r = await alpha.req(B, **bad)
        check(f"refused: {bad}", r["Ok"] is False and r.get("Error"), r)

    left = asyncio.create_task(alpha.req(B, timeout=20, Name="Left", Count=2))
    await asyncio.sleep(0.3)
    await alpha.ws.close()
    left.cancel()
    await asyncio.sleep(0.5)
    waiting = asyncio.create_task(beta.req(B, timeout=20, Name="Left", Count=2))
    await asyncio.sleep(1)
    check("an account that disconnected is not counted", not waiting.done())
    waiting.cancel()

    # The old client hangs and does not say goodbye when the same account connects again
    alpha = await Client("alpha").open()
    await asyncio.sleep(0.3)
    hung = asyncio.create_task(alpha.req(B, timeout=20, Name="Hung", Count=2))
    await asyncio.sleep(0.3)
    alpha.pinging = False
    alpha.ws.transport.pause_reading()
    for _ in range(400):
        await beta.send("Hive.Send", To="alpha", Content="x" * 50000)  # more than the PC keeps for it: the goodbye cannot reach it
    newer = await Client("alpha").open()
    await asyncio.sleep(0.5)
    waiting = asyncio.create_task(beta.req(B, timeout=20, Name="Hung", Count=2))
    await asyncio.sleep(1)
    check("nor is a client that hangs, once the account has connected again", not waiting.done())
    r = await newer.req(B, Name="Hung", Count=2)
    check("the newer client is", r["Ok"] and (await waiting)["Ok"], r)
    hung.cancel()
    alpha.ws.transport.abort()

    await beta.send(B, Id="y" * 5000, Name="Long", Count=2)
    await asyncio.sleep(0.5)
    check("an endless id is not kept", any(m.startswith("hive:reply ") and "too long" in m for m in beta.inbox))


run(main)
