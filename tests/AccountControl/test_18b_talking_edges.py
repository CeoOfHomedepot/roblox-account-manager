# seed: team
"""Questions and channels over the wire: names with other letters than A to Z, odd values, and accounts that leave while they are asked."""
import asyncio, json

from lib import *


async def main():
    alpha, beta, delta = await clients("alpha", "beta", "delta")

    # Scripts can only lower A to Z, so Account Control must see the same names as equal as they do
    await beta.req("Hive.Channel.Join", Channel="Équipe")
    check("capital A to Z do not matter", (await alpha.req("Hive.Channel.Send", Channel="ÉQUIPE", Content="x")).get("Delivered") == 1)
    check("other letters must be the same, as in the scripts", (await alpha.req("Hive.Channel.Send", Channel="équipe", Content="x")).get("Delivered") == 0)
    await beta.req("Hive.Channel.Leave", Channel="ÉQUIPE")
    check("leaving by another spelling", (await alpha.req("Hive.Channel.Send", Channel="Équipe", Content="x")).get("Delivered") == 0)

    for payload in ({}, {"To": "beta"}, {"Name": "x"}, {"To": "beta", "Name": "a*"}, {"To": "beta", "Name": "a\nb"}, {"To": "beta", "Name": "n" * 101}, {"To": "beta", "Name": "x", "Data": "{'a':1}"}, {"To": "beta", "Name": "x", "Data": "NaN"}, {"To": "beta", "Name": "x", "Data": '"\\ud800"'}, {"To": "beta", "Name": "x", "Data": ""}):
        r = await alpha.req("Hive.Ask", **payload)
        check(f"refused with a reason: {json.dumps(payload)[:60]}", not r["Ok"] and r["Error"] not in ("", "NO ANSWER") and not r["Error"].startswith(" "), r)
    await alpha.send("Hive.Answer")
    await alpha.send("Hive.Answer", Ticket="nope", Ok="true")
    check("still there after answers to nothing", (await alpha.req("Hive.Queue"))["Ok"])

    # An account that leaves in the very moment it is asked: every question must still get an end
    lost = 0
    for round in range(25):
        ids = []

        async def asking():
            for _ in range(60):
                ids.append(await alpha.ask("Hive.Ask", To="beta", Name="x", Seconds="600"))
                await asyncio.sleep(0)

        await asyncio.gather(asking(), beta.close())
        for _ in range(40):
            await asyncio.sleep(0.05)
            for rid in list(ids):
                if alpha.answer(rid) is not None:
                    ids.remove(rid)
            if not ids:
                break
        lost += len(ids)
        beta = (await clients("beta"))[0]
    check("no question to an account that just left is forgotten", lost == 0, lost)

    # Replaced by a newer connection of the same account: the old one's question ends
    ask = await alpha.ask("Hive.Ask", To="beta", Name="x", Seconds="600")
    await asyncio.sleep(0.2)
    newer = (await clients("beta"))[0]
    await asyncio.sleep(0.5)
    r = alpha.answer(ask)
    check("a question to a replaced connection ends", r is not None and "disconnected" in r.get("Error", ""), r)
    ask = await alpha.ask("Hive.Ask", To="beta", Name="x")
    await asyncio.sleep(0.3)
    check("the newer one is asked next", any(m.startswith("hive:ask ") for m in newer.inbox))


run(main)
