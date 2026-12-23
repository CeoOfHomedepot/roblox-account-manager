# seed: team
"""Nexus:GetServers and Nexus:Barrier against a script that does not play fair: floods, endless ids, odd values, dead connections."""
import asyncio, json, os, random, time

from lib import *

PAGE = os.environ["RAM_TEST_SERVERS"]
B = "Hive.Barrier"


def looks():
    return open(PAGE + ".log").read().splitlines() if os.path.exists(PAGE + ".log") else []


async def main():
    if os.path.exists(PAGE + ".log"):
        os.remove(PAGE + ".log")  # of the test before this one
    json.dump({"data": [{"id": f"s{i}", "playing": i % 10, "maxPlayers": 10, "ping": i} for i in range(300)]}, open(PAGE, "w"))
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    # Memory: what is kept while Roblox takes its time
    ids = [await gamma.ask("GetServers", PlaceId="408") for _ in range(100)]
    await asyncio.sleep(1)
    refused = [r for r in map(gamma.answer, ids) if r]
    check("one account cannot have requests without end wait for Roblox", len(refused) == 80 and all("at once" in r["Error"] for r in refused), len(refused))
    check("the others are still served meanwhile", (await delta.req("GetServers", PlaceId="1818"))["Ok"])
    await asyncio.sleep(4.5)
    check("the ones that waited are answered", sum(1 for i in ids if (gamma.answer(i) or {}).get("Ok")) == 20)
    check("and it can ask again", (await gamma.req("GetServers", PlaceId="408"))["Ok"])

    for name, more in (("GetServers", {"PlaceId": "1818"}), (B, {"Name": "Id", "Count": 2})):
        await alpha.send(name, Id="i" * 200000, **more)
        await asyncio.sleep(0.5)
        check(f"{name} with an endless id is refused, not kept", "too long" in (alpha.answer("i" * 200000) or {}).get("Error", ""))

    # Roblox: one account may not use up what the others may look up
    got = [await gamma.req("GetServers", PlaceId=str(7000 + i)) for i in range(15)]
    check("one account gets only its part of the looks", sum(r["Ok"] for r in got) == 5, [r.get("Error") for r in got])  # 408 was its first
    check("and another account can still look", (await beta.req("GetServers", PlaceId="8000"))["Ok"])
    got = [await who.req("GetServers", PlaceId=str(9000 + i)) for who in (alpha, beta, delta) for i in range(0, 10)]
    check("all together stay under the limit", len(looks()) <= 12, looks())

    # Odd values: always an answer, and never an address of the script's own making
    before = looks()
    for bad in ("-1", "0", "1.5", "1e3", " 1", "1?cursor=x", "1/../2", "99999999999999999999", "", "١"):
        r = await alpha.req("GetServers", PlaceId=bad)
        check(f"place {ascii(bad)} is refused", r["Ok"] is False and "PlaceId" in r["Error"], r)
    check("and nothing was looked up for them", looks() == before)
    await beta.req("GetServers", PlaceId="1818")
    for odd in ({"Limit": "NaN"}, {"Limit": "-5"}, {"Limit": "1e300"}, {"MinPlayers": "-Infinity", "MaxPlayers": "Infinity"}, {"FreeSlots": "x" * 1000}, {"Not": "s" * 100000}):
        r = await alpha.req("GetServers", PlaceId="1818", **odd)
        check(f"odd option {list(odd)} gets an answer", (r["Ok"] and len(r["Servers"]) <= 100) or "Too many" in r.get("Error", ""), str(r)[:200])
    for odd in ("NaN", "-1", "1e400", "x"):
        rid = await alpha.ask(B, Name="odd" + odd, Count=2, Seconds=odd)
        check(f"Seconds={odd} still waits, and with an end", (await beta.req(B, Name="odd" + odd, Count=2))["Ok"] and (alpha.answer(rid) or await asyncio.sleep(0.5) or alpha.answer(rid) or {}).get("Ok"))

    # Barrier: how much one account can hold, and that everything it held is let go
    ids = [await alpha.ask(B, Name=f"p{i}", Count=200, Seconds=3600) for i in range(500)]
    await asyncio.sleep(1.5)
    refused = [r for r in map(alpha.answer, ids) if r]
    check("one account waits at 20 points at most", len(refused) == 480, len(refused))
    alpha.cut()
    await asyncio.sleep(1)
    r = await beta.req(B, Name="p0", Count=1)
    check("a crashed client holds no point any more", r["Ok"], r)

    # A connection that was replaced but takes nothing in lingers for seconds: it may not count as an account that is there
    for i in range(60):
        await beta.req("Hive.Shared.Set", Key=f"big{i}", Value=json.dumps("x" * 60000))
    stuck = await websockets.connect(url("alpha"), max_size=None, max_queue=1)
    await stuck.send(json.dumps({"Name": B, "Payload": {"Id": "1", "Name": "Dead", "Count": 2}}))
    await asyncio.sleep(0.3)
    for i in range(6):
        await stuck.send(json.dumps({"Name": "Hive.Shared.All", "Payload": {"Id": "2"}}))
    await asyncio.sleep(1)
    alpha = await Client("alpha").open()
    await asyncio.sleep(0.3)
    rid = await beta.ask(B, Name="Dead", Count=2, Seconds=20)
    await asyncio.sleep(1.5)
    r = beta.answer(rid)
    check("an account whose connection was replaced is not counted", r is None, r)
    r = await alpha.req(B, Name="Dead", Count=2)
    check("its new connection is", r["Ok"] and r["Place"] == 2, r)
    stuck.transport.abort()

    # Races: everybody comes, goes and drops at once; nobody is left behind and no place is given twice
    async def one(name, rounds):
        c = await Client(name).open()
        for n in range(rounds):
            r = await c.req(B, Name="Race", Count=2, Seconds=2, timeout=8)
            if r.get("Error") == "NO ANSWER":
                return False
            if random.random() < 0.2:
                c.cut()
                c = await Client(name).open()
        await c.close()
        return True
    check("no request goes unanswered in a crowd that keeps reconnecting", all(await asyncio.gather(*(one(n, 40) for n in ("alpha", "beta", "delta", "epsilon")))))

    # Speed: a flood at a barrier does not hold the app up
    gamma2 = (await clients("gamma"))[0]
    flood = (await clients("epsilon"))[0]
    for i in range(20000):
        await flood.send(B, Name=f"f{i % 20}", Count=200)
    began = time.time()
    r = await gamma2.req("GetServers", PlaceId="1818")
    check("others are answered during a flood", r.get("Error") != "NO ANSWER" and time.time() - began < 2, (r.get("Error"), time.time() - began))
    check("nothing went wrong inside", "failed:" not in log() and "could not be handled" not in log(), [l for l in log().splitlines() if "failed" in l or "could not be" in l][:5])


run(main)
