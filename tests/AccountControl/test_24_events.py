# seed: team
# script: test_24_events.lua
"""Scripts in the Scripts tab that are called when something happens, and Nexus:TellManager."""
import json

import asyncio
from lib import *


def lines(tag):
    out = [each.split("] ", 1)[-1] if each.startswith("[") else each for each in script_output()]
    return [each[len(tag) + 1:].split("\t") for each in out if each == tag or each.startswith(tag + "\t")]


async def has(tag, wanted, seconds=15):
    return await until(lambda: asyncio.sleep(0, result=wanted in lines(tag)), seconds, 0.1) is not None


async def main():
    check("it runs", await until(lambda: asyncio.sleep(0, result=bool(lines("PHASE waiting"))), 20, 0.1) is not None, script_output())
    alpha, gamma = await clients("alpha", "gamma")

    async def tell(who, value):
        if isinstance(value, str):
            return await who.req("TellManager", Content=value)
        return await who.req("TellManager", Content=json.dumps(value), Table="true")

    check("connecting is heard, while the script waits in Wait", await has("connect", ["alpha", "true"]) and await has("connect", ["gamma", "true"]), script_output())
    check("text", (await tell(gamma, "hello"))["Ok"] and await has("text", ["gamma", "hello"]), script_output())
    check("a table", (await tell(gamma, {"Event": "Died", "List": [1, "two", None], "Deep": {"On": True}, "Big": 123456789012}))["Ok"] and await has("table", ["gamma", "Died", "two", "true", "123456789012"]), script_output())
    r = await gamma.req("TellManager", Content="{x", Table="true")
    check("what is not JSON is refused", r["Ok"] is False and r.get("Error"), r)
    check("Every, five times and then ended", await has("ticks", ["5"]), script_output())
    check("its own end is after its wait, not later", await until(lambda: asyncio.sleep(0, result=bool(lines("PHASE end"))), 15, 0.1) is not None and float(lines("waited")[0][0]) <= 6, lines("waited"))

    await alpha.req("Hive.Ready", Ready="true")
    check("ready is heard, now that the script came to its end", await has("ready", ["alpha"]), script_output())
    check("an error in a function", (await tell(gamma, "fail"))["Ok"] and await until(lambda: asyncio.sleep(0, result=any("Error in OnMessage's function" in l and "on purpose" in l for l in script_output())), 10, 0.1) is not None, script_output())
    check("does not end the script", (await tell(gamma, "after"))["Ok"] and await has("text", ["gamma", "after"]))
    await tell(gamma, "slow")
    await tell(gamma, "next")
    check("one at a time, in order", await has("text", ["gamma", "next"]) and [l for l in script_output() if "slow done" in l or "next" in l][0].endswith("slow done") and not lines("overlap"), script_output()[-5:])
    for i in range(1, 501):
        await gamma.ask("TellManager", Content=json.dumps({"Many": i}), Table="true")
    check("500 at once: all of them", await has("many", ["500"], 20), lines("many"))
    await alpha.close()
    check("leaving is heard", await has("disconnect", ["alpha"]), script_output())

    await tell(gamma, "endless")
    check("a function that never ends", await until(lambda: asyncio.sleep(0, result=any("endless begins" in l for l in script_output())), 10, 0.1) is not None)
    big = [await tell(gamma, "x" * 200_000) for _ in range(50)]
    check("what waits for it is limited, and the sender hears so", big[0]["Ok"] and not big[-1]["Ok"] and "too much waiting" in big[-1]["Error"], big[-1])
    script_stop()
    check("Stop ends it", await until(lambda: asyncio.sleep(0, result=script_done()), 10, 0.1) is not None and any(l.endswith("Stopped.") for l in script_output()), script_output()[-3:])
    r = await tell(gamma, "anyone?")
    check("nobody listens: the reason", r["Ok"] is False and "No script" in r["Error"], r)


run(main)
