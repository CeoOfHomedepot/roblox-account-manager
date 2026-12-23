# seed: team
"""Leaders and locks over the wire: frozen clients, switches, wrong values, limits. gamma has no switch on until it is given one."""
import asyncio
import json
import time

from lib import *


def leads(client, name="Farm"):
    """Who the client was last told leads (False: it was told nothing)."""
    told = [json.loads(m[12:]) for m in client.inbox if m.startswith("hive:leader ")]
    told = [m["Leader"] for m in sorted(told, key=lambda m: m["Term"]) if m["Name"] == name]
    return told[-1] if told else False


async def main():
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")
    J, L = "Hive.Leader.Join", "Hive.Lock"

    r = await gamma.req(J, Name="Farm")
    check("an account without a switch may join, and is told it waits", r["Ok"] and "Waiting" in r, r)
    check("but it does not lead", leads(gamma) is False, gamma.inbox)
    for c in (alpha, beta, delta):
        await c.req(J, Name="Farm")
    check("the first that may leads", leads(alpha) == "alpha" and leads(beta) == "alpha")
    check("gamma hears nothing of it", leads(gamma) is False)
    check("it may not use locks", not (await gamma.req(L, Name="X"))["Ok"])

    held = await alpha.req(L, Name="X")
    waits = await beta.ask(L, Name="X")
    queue = await beta.req(L, Name="Q")
    await alpha.ask(L, Name="Q")
    alpha.pinging = False
    t = time.time()
    while leads(beta) != "beta" and time.time() - t < 25:
        await asyncio.sleep(0.2)
    check("a frozen leader is replaced within 20 seconds", leads(beta) == "beta" and 10 < time.time() - t < 20, time.time() - t)
    await asyncio.sleep(0.5)
    check("and it loses its lock to the next in line", f"hive:turnover {held['Turn']}" in alpha.inbox and (beta.answer(waits) or {}).get("Ok"))
    check("it hears that another leads", leads(alpha) == "beta", leads(alpha))
    await beta.req("Hive.Lock.Free", Turn=queue["Turn"])
    r = await beta.req(L, Name="Q", Seconds="0")
    check("a lock only a frozen account waits for is not in use", r["Ok"], r)
    alpha.pinging = True
    await asyncio.sleep(3)
    check("thawed, it does not take over again", leads(beta) == "beta")
    await beta.req("Hive.Leader.Pass", Name="Farm")
    await asyncio.sleep(0.3)
    check("it stands behind those that came after it", leads(alpha) == leads(delta) == "delta", (leads(alpha), leads(delta)))
    await delta.req("Hive.Leader.Leave", Name="Farm")
    await asyncio.sleep(0.3)
    check("but it can lead again", leads(alpha) == "alpha" and leads(beta) == "alpha", (leads(alpha), leads(beta)))

    # Both switches are off for a moment, just when the script is done with its lock
    r = await alpha.req(L, Name="W")
    await switch("alpha", "CanUseOthers", False)
    await alpha.req("Hive.Lock.Free", Turn=r["Turn"])
    await switch("alpha", "CanUseOthers", True)
    r = await beta.req(L, Name="W", Seconds="4")
    check("a lock is let go of while the switches are off", r["Ok"], r)

    # Wrong values
    for bad in ({}, {"Name": ""}, {"Name": "x" * 500}, {"Name": "a\nb"}):
        for command in (J, L, "Hive.Leader.Pass", "Hive.Leader.Leave"):
            r = await alpha.req(command, **bad)
            check(f"{command} {str(bad)[:20]!r} is refused", r["Ok"] is False, r)
    for bad in ("0", "-1", "201", "1.5", "x", ""):
        r = await alpha.req(L, Name="Y", Places=bad)
        check(f"{bad!r} places are refused", r["Ok"] is False, r)
    await beta.req("Hive.Lock.Free", Turn="")
    r = await alpha.req(L, Name="Z")
    await beta.req("Hive.Lock.Free", Turn=r["Turn"])
    check("nobody can free another account's lock", not (await beta.req(L, Name="Z", Seconds="0"))["Ok"])
    for odd in ("NaN", "Infinity", "-5", "1e300"):
        rid = await beta.ask(L, Name="Z", Seconds=odd)
        await beta.req("Hive.Lock.Leave", Name="Z", Waiting=rid)

    # Limits
    got = [await alpha.req(J, Name=f"t{i}") for i in range(25)]
    check("20 teams each", sum(r["Ok"] for r in got) == 19, sum(r["Ok"] for r in got))
    got = [await beta.req(L, Name=f"l{i}") for i in range(60)]
    check("50 locks each", 45 < sum(r["Ok"] for r in got) <= 50, sum(r["Ok"] for r in got))
    await beta.ws.close()
    await asyncio.sleep(1)
    r = await alpha.req(L, Name="l0", Seconds="0")
    check("all of them come free when the connection ends", r["Ok"], r)


asyncio.run(main())
finish()
