# seed: team
# phases: 2
"""Shared memory over the wire: who may use it, what is refused, limits, and that it is still there after a restart."""
import asyncio, json

from lib import *


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")
    S = "Hive.Shared."

    if PHASE == 2:
        r = await alpha.req(S + "Get", Key="Kept")
        check("a value is still there after a restart", r.get("Value") == {"a": [1, "é"]} and r.get("By") == "beta", r)
        return

    check("an account with both switches off may not read", "not allowed" in (await gamma.req(S + "Get", Key="x")).get("Error", ""))
    check("nor write", "not allowed" in (await gamma.req(S + "Set", Key="x", Value="1")).get("Error", ""))
    r = await gamma.req(S + "Watch", Key="x", CanWait="true")
    check("it may ask to watch, which waits for a switch and tells nothing of the value", r["Ok"] and "not allowed" in r.get("Waiting", "") and "Version" not in r and "Value" not in r, r)

    deep = "[" * 40 + "]" * 40
    for label, value in {"not JSON": "{a:1}", "single quotes": "'a'", "two values": "1 2", "a comment": "1 /*x*/", "NaN": "NaN", "a constructor": "new Date(1)", "half a character": '"\\ud800"',
                         "too deep": deep, "a number out of range": "1e999", "nothing": "", "a trailing comma": "[1,]", "too large": json.dumps("x" * 66000)}.items():
        r = await alpha.req(S + "Set", Key="bad", Value=value)
        check(f"refused: {label}", r["Ok"] is False and r.get("Error"), r)
    check("none of it was kept", "Value" not in await alpha.req(S + "Get", Key="bad"))

    for label, key in {"no key": "", "a long key": "k" * 101, "a line break": "a\nb", "a star": "a*"}.items():
        check(f"refused: {label}", (await alpha.req(S + "Set", Key=key, Value="1"))["Ok"] is False)

    r = await alpha.req(S + "Set", Key="v", Value="1")
    ok = await alpha.req(S + "Set", Key="v", Value="2", IfVersion=r["Version"])
    old = await beta.req(S + "Set", Key="v", Value="3", IfVersion=r["Version"])
    check("a change on an old version is refused, and says what is there now", ok["Ok"] and not old["Ok"] and old.get("Conflict") and old["Value"] == 2 and old["Version"] == ok["Version"], old)
    check("version 0 only creates", (await alpha.req(S + "Set", Key="v", Value="9", IfVersion="0"))["Ok"] is False and (await alpha.req(S + "Set", Key="new", Value="9", IfVersion="0"))["Ok"])
    check("infinity cannot be added", (await alpha.req(S + "Add", Key="v", Amount="Infinity"))["Ok"] is False and (await alpha.req(S + "Add", Key="v", Amount="nan"))["Ok"] is False)

    big = json.dumps("y" * 60000)
    ids = [await alpha.ask(S + "Set", Key=f"big{i}", Value=big) for i in range(80)]
    await asyncio.sleep(2.5)
    replies = [alpha.answer(i) for i in ids]
    full = [r for r in replies if not r["Ok"]]
    check("it fills up at its limit of 4 MB and says so", all(replies) and 80 - len(full) == 4 * 1024 * 1024 // 60006 and "no room" in full[0]["Error"], len(full))
    r = await alpha.req(S + "All", timeout=15)
    check("everything can still be read at once", len(r["Values"]) >= 10)
    for i in range(80):
        await alpha.req(S + "Set", Key=f"big{i}")

    for i in range(100):
        await alpha.ask(S + "Watch", Key=f"w{i}")
    check("at most 100 watches", "at most 100" in (await alpha.req(S + "Watch", Key="one more")).get("Error", ""))
    await alpha.req(S + "Unwatch")
    alpha.take()
    await beta.req(S + "Set", Key="w1", Value="1")
    await asyncio.sleep(0.3)
    check("nothing is told after unwatching", not [m for m in alpha.take() if m.startswith("hive:shared")])

    await alpha.send("Echo", Content='hive:shared {"Key":"v","Value":666,"Version":"1"}')
    await asyncio.sleep(0.3)
    check("Echo cannot forge a change", not [m for m in beta.take() if m.startswith("hive:shared")])

    await beta.req(S + "Set", Key="Kept", Value='{"a":[1,"é"]}')
    await asyncio.sleep(1.8)  # it is written a second after the last change


run(main)
