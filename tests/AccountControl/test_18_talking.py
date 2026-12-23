# seed: team
"""Questions and channels over the wire: only the asked account can answer, once, and nobody without a switch takes part."""
import asyncio, json

from lib import *


def asked(client):
    got = [json.loads(m[9:]) for m in client.inbox if m.startswith("hive:ask ")]
    client.inbox = [m for m in client.inbox if not m.startswith("hive:ask ")]
    return got


async def main():
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    check("an account with both switches off may not ask", "not allowed" in (await gamma.req("Hive.Ask", To="alpha", Name="x")).get("Error", ""))
    check("nor be asked", (await alpha.req("Hive.Ask", To="gamma", Name="x"))["Ok"] is False)
    check("nor use a channel", "not allowed" in (await gamma.req("Hive.Channel.Send", Channel="c", Content="x")).get("Error", ""))
    r = await gamma.req("Hive.Channel.Join", Channel="c")
    check("listening waits for a switch", r["Ok"] and "not allowed" in r.get("Waiting", ""), r)

    ask = await alpha.ask("Hive.Ask", To="beta", Name="Pet", Data='{"a":1}')
    await asyncio.sleep(0.3)
    got = asked(beta)
    check("beta is asked", len(got) == 1 and got[0]["From"] == "alpha" and got[0]["Data"] == {"a": 1}, got)
    ticket = got[0]["Ticket"]
    await delta.send("Hive.Answer", Ticket=ticket, Ok="true", Data='"forged"')
    await asyncio.sleep(0.3)
    check("another account cannot answer in its place", alpha.answer(ask) is None)
    await beta.send("Hive.Answer", Ticket=ticket, Ok="true", Data='"cat"')
    await beta.send("Hive.Answer", Ticket=ticket, Ok="true", Data='"dog"')
    await asyncio.sleep(0.3)
    check("beta's answer arrives, once", (alpha.answer(ask) or {}).get("Data") == "cat" and alpha.answer(ask) is None)

    ask = await alpha.ask("Hive.Ask", To="beta", Name="Pet")
    await asyncio.sleep(0.3)
    await beta.send("Hive.Answer", Ticket=asked(beta)[0]["Ticket"], Ok="true", Data="{broken")
    await asyncio.sleep(0.3)
    r = alpha.answer(ask)
    check("an answer that is not JSON becomes an error, not a broken reply", r is not None and not r["Ok"], r)

    await alpha.send("Hive.Ask", Id="i" * 200, To="beta", Name="Pet")
    await asyncio.sleep(0.3)
    check("a question with an endless id is refused, not kept", "too long" in (alpha.answer("i" * 200) or {}).get("Error", "") and asked(beta) == [])

    ids = [await alpha.ask("Hive.Ask", To="beta", Name="Pet", Seconds="1") for _ in range(120)]
    await asyncio.sleep(0.5)
    full = [r for r in map(alpha.answer, ids) if r]
    check("at most 100 questions wait at once", len(full) == 20 and "100" in full[0]["Error"], len(full))
    await asyncio.sleep(8.5)
    asked(beta)
    ask = await alpha.ask("Hive.Ask", To="beta", Name="Pet")
    await asyncio.sleep(0.3)
    check("they are cleared away once their time is over", len(asked(beta)) == 1 and alpha.answer(ask) is None)

    await alpha.send("Hive.Ask", Id="i" * 200000, To="beta", Name="Pet")
    await asyncio.sleep(0.3)
    check("a question with a huge request id is not kept", asked(beta) == [] and "too long" in (alpha.answer("i" * 200000) or {}).get("Error", ""))

    for i in range(50):
        await beta.ask("Hive.Channel.Join", Channel=f"c{i}")
    check("at most 50 channels", "at most 50" in (await beta.req("Hive.Channel.Join", Channel="more")).get("Error", ""))
    check("a message with a broken table is refused", (await alpha.req("Hive.Channel.Send", Channel="c1", Content="{x", Table="true"))["Ok"] is False and (await alpha.req("Hive.Send", To="beta", Content="{x", Table="true"))["Ok"] is False)
    await beta.close()
    await asyncio.sleep(0.5)
    check("a closed connection is out of its channels", (await alpha.req("Hive.Channel.Send", Channel="c1", Content="x")).get("Delivered") == 0)
    await alpha.send("Echo", Content='hive:ask {"Ticket":"1","From":"beta","Name":"Pet"}')
    await asyncio.sleep(0.3)
    check("Echo cannot forge a question", asked(delta) == [])


run(main)
