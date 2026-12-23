# seed: team
"""Leaders and locks against a script that does not play fair: silent and replaced connections, floods, forged messages, switches turned off."""
import asyncio, json, time

from lib import *

J, L, P = "Hive.Leader.Join", "Hive.Lock", "Hive.Leader.Pass"


def raw(name, **payload):
    return json.dumps({"Name": name, "Payload": payload})


async def main():
    alpha, beta, delta, epsilon = await clients("alpha", "beta", "delta", "epsilon")

    # Every message about teams and locks of others is only for those they belong to
    held = await alpha.req(L, Name="Mine")
    waits = await alpha.ask(L, Name="Mine")
    await beta.req(J, Name="Mine")
    await beta.req("Hive.Lock.Free", Turn=held["Turn"])
    await beta.req("Hive.Lock.Leave", Name="Mine", Waiting=waits)
    await beta.req("Hive.Lock.Leave", Name="Mine")
    check("nobody ends another account's lock", not (await beta.req(L, Name="Mine", Seconds="0"))["Ok"] and alpha.answer(waits) is None)
    await alpha.req("Hive.Lock.Free", Turn=held["Turn"])
    check("nor its place in the line", (alpha.answer(waits) or {}).get("Ok"))
    await alpha.req("Hive.Leader.Leave", Name="Mine")
    check("nor its place in a team", (await beta.req(P, Name="Mine"))["Error"].startswith("No other"))
    for text in ('hive:leader {"Name":"Mine","Leader":"alpha","Term":999}', " HIVE:turnover x", 'hive:reply {"Id":"1","Turn":"x"}'):
        await alpha.send("Echo", Content=text)
    await asyncio.sleep(0.5)
    check("a message that looks like one of Account Control's is not passed on", not [m for m in beta.inbox if "999" in m or "turnover" in m or '"x"' in m], beta.inbox)

    # A flood of changes ends at the first that plays fair: it leads, and does not pass it on
    for c in (alpha, beta, delta):
        await c.req(J, Name="Flood")
    before = len(delta.inbox)
    for _ in range(3000):
        await alpha.ws.send(raw(P, Name="Flood"))
        await beta.ws.send(raw(P, Name="Flood"))
    start = time.time()
    await delta.req(L, Name="Other")
    check("the others are answered in a flood", time.time() - start < 3, time.time() - start)
    await asyncio.sleep(1)
    check("and hear little of it", len(delta.inbox) - before < 20, len(delta.inbox) - before)

    # A connection that takes nothing in is replaced: it ends only seconds later, but what it had is free at once
    await delta.req("Hive.Shared.Set", Key="big", Value=json.dumps("x" * 60000))
    took = []
    for n in range(5):
        stuck = await websockets.connect(url("epsilon"), max_size=None, ping_interval=None)
        await stuck.send(raw(L, Id="1", Name=f"stuck{n}"))
        while '"Turn"' not in await stuck.recv():
            pass
        stuck.transport.pause_reading()
        for _ in range(150):
            await stuck.send(raw("Hive.Shared.Get", Id="2", Key="big"))
        await asyncio.sleep(0.3)
        epsilon = await Client("epsilon").open()
        start = time.time()
        r = await epsilon.req(L, Name=f"stuck{n}", Seconds="5")
        took.append(round(time.time() - start, 2) if r["Ok"] else r)
        stuck.transport.abort()
    check("what a replaced connection had is free at once", all(isinstance(t, float) and t < 0.4 for t in took), took)

    # Both switches off: it loses what it had, and learns nothing more
    held = await alpha.req(L, Name="Off")
    await alpha.req(J, Name="Off")
    await beta.req(J, Name="Off")
    alpha.take()
    await switch("alpha", "CanUseOthers", False)
    await asyncio.sleep(3)
    got = alpha.take()
    check("it hears that its turn is over, and no leader's name", f"hive:turnover {held['Turn']}" in got and not [m for m in got if m.startswith("hive:leader") and '"Leader":null' not in m], got)
    await delta.req(J, Name="Off")
    await beta.req(P, Name="Off")
    await alpha.req(J, Name="Off2")
    await asyncio.sleep(2.5)
    got = [m for m in alpha.inbox if m.startswith("hive:leader") or m.startswith("hive:turn")]
    check("and nothing of what the others do", got == [], got)
    check("nor may it pass or take", not any([(await alpha.req(c, Name="Off", Turn="x"))["Ok"] for c in (P, L, "Hive.Lock.Leave")]))
    theirs = await beta.req(L, Name="Off")
    await alpha.req("Hive.Lock.Free", Name="Off", Turn=theirs["Turn"])
    check("and what it frees is only ever its own", theirs["Ok"] and not (await delta.req(L, Name="Off", Wait="0"))["Ok"], theirs)


run(main)
