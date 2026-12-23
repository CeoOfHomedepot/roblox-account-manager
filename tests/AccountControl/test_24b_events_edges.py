# seed: team
# script: test_24b_events_edges.lua
"""The odd corners of OnMessage, OnConnect, OnDisconnect, OnReady and Every: see test_24_events for what they normally do."""
import asyncio, json

from lib import *


def printed(text):
    return any(text in line for line in script_output())


def shown_so_far():
    return [ascii(line)[1:200] for line in script_output()]


async def seen(text, seconds=10):
    return await until(lambda: asyncio.sleep(0, result=printed(text)), seconds, 0.1) is not None


async def main():
    check("it runs", await seen("PHASE waiting", 20), shown_so_far())
    gamma, alpha = await clients("gamma", "alpha")

    async def tell(value):
        if isinstance(value, str):
            return await gamma.req("TellManager", Content=value)
        return await gamma.req("TellManager", Content=json.dumps(value), Table="true")

    check("connecting is heard", await seen("in\tgamma\ttrue"), shown_so_far())
    await alpha.req("Hive.Ready", Ready="true")
    check("print itself as the function", await seen("alpha", 5) and await seen("PHASE end"), shown_so_far())
    check("Every keeps its beat next to it", printed("beats\ttrue"), shown_so_far())

    for label, value, shown in (
            ("no text at all", "", "string\t"), ("text in another writing", "héllo 😀 日本", "string\théllo 😀 日本"), ("text that looks like a number", "12.50", "string\t12.50"),
            ("a list with a hole", [1, None, "c"], "table\t1=1 3=c"), ("a list with nothing", [], "table\t"),
            ("names that are numbers stay text", {"1": True, "": 2.5}, "table\t=2.5 1=true")):
        await tell(value)
        check(label, await seen(shown, 5), shown_so_far()[-3:])
    for value, shown in (("5", "number\t5"), ("true", "boolean\ttrue"), ("null", "nil\tnil"), ("9" * 300, "number\t9.99"), ('"2026-01-01T00:00:00Z"', "string\t2026-01-01T00:00:00Z")):
        r = await gamma.req("TellManager", Content=value, Table="true")
        check(f"a bare value: {value[:12]}", r["Ok"] and await seen(shown, 5), shown_so_far()[-3:])

    for bad in ("date", "format", "char", "deep", "own table", "nothing"):
        before = len([l for l in shown_so_far() if l.startswith("Error in")])
        await tell({"Bad": bad})
        await tell(f"after {bad}")
        check(f"goes on after an error: {bad}", await seen(f"string\tafter {bad}", 5), shown_so_far()[-3:])

    await tell("once")
    await tell("first")
    await tell("second")
    check("a function set inside another one, ended by itself", await seen("nested\tfirst", 5) and await seen("string\tsecond", 5) and not printed("nested\tsecond"), shown_so_far()[-5:])

    for i in range(5):  # the client is replaced by a newer one each time, as after a teleport
        await clients("alpha")
    order = lambda: [line.split("\t")[0] for line in script_output() if line.startswith(("in\talpha", "out\talpha"))]
    await until(lambda: asyncio.sleep(0, result=len(order()) >= 11), 5)
    check("each connection taken over: out, then in", order() == ["in"] + ["out", "in"] * 5, order())

    quiet = await websockets.connect(url("beta"))
    await asyncio.sleep(1)
    check("a client that is not listening yet: OnConnect waits for it", not printed("in\tbeta"), shown_so_far()[-3:])
    await quiet.send('{"Name":"ping"}')
    check("and comes with the first thing it sends", await seen("in\tbeta\ttrue", 5), shown_so_far()[-3:])
    await quiet.close()
    check("then out", await seen("out\tbeta", 5))

    async def flicker(name):  # comes and goes as fast as it can: the old connection ends while the new one comes in
        opened = []
        for i in range(150):
            client = Client(name)
            try:
                await client.open()
            except websockets.exceptions.ConnectionClosed:  # one that was opened before it got in after it
                pass
            opened.append(client.ws)
            await asyncio.sleep(0.002 * (i % 4))
            ws, client.ws = client.ws, None
            if i % 3 == 0:
                ws.transport.abort()
            elif i % 3 == 1:
                asyncio.create_task(ws.close())
        await asyncio.sleep(0.5)
        for ws in opened:  # whichever of them the app took last
            await ws.close()

    names = ("beta", "delta", "epsilon")
    await asyncio.gather(*[flicker(name) for name in names])
    await asyncio.sleep(1)
    await tell("all of that")
    await seen("string\tall of that", 40)
    for name in names:
        turns = [line.split("\t")[0] for line in script_output() if line.startswith((f"in\t{name}", f"out\t{name}"))]
        check(f"{name} comes and goes quickly: always in, then out", len(turns) > 50 and turns == ["in", "out"] * (len(turns) // 2), turns[:12])

    for i in range(3000):
        await gamma.ask("TellManager", Content='{"Burst":3000}', Table="true")
    check("3000 messages", await seen("burst\t3000", 40), shown_so_far()[-3:])

    for i in range(700):
        await gamma.ask("TellManager", Content="grow")
    check("a script that keeps too much is ended, though its functions are short", await until(lambda: asyncio.sleep(0, result=script_done()), 30, 0.1) is not None and printed("too much memory"), shown_so_far()[-3:])


run(main)
