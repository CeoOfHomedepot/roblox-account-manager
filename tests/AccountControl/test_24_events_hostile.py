# seed: team
# script: test_24_events_hostile.lua
"""What an account's script can do to a script in the Scripts tab, and to the app, with what it sends to it."""
import json

import asyncio
from lib import *


async def printed(text, seconds=15):
    return await until(lambda: asyncio.sleep(0, result=any(text in line for line in script_output())), seconds, 0.1) is not None


async def main():
    check("it runs", await printed("PHASE ready", 20), script_output())
    alpha, gamma = await clients("alpha", "gamma")

    async def tell(who, timeout=8, **value):
        return await who.req("TellManager", timeout, Content=json.dumps(value), Table="true")

    await gamma.req("TellManager", Content="straight to print")
    check("a function of the app can be what is called", await printed("straight to print"), script_output()[-3:])
    await tell(gamma, Quiet=True)
    check("and ended", await printed("quiet"), script_output()[-3:])

    await tell(gamma, When=1e300)
    await tell(gamma, Say="after the date")
    check("a number no date has ends only that call", await printed("after the date"), script_output()[-3:])

    # The error's text holds what was sent: hundreds of thousands of lines, which made the window hang for more than 20 seconds
    for _ in range(4):
        await tell(gamma, Fail=900_000)
    slowest = 0
    for _ in range(20):
        start = time.time()
        await alpha.send("GetText", Name="none")
        await until(lambda: asyncio.sleep(0, result=any(m.startswith("ElementText:") for m in alpha.take())), 30, 0.01)
        slowest = max(slowest, time.time() - start)
        await asyncio.sleep(0.1)
    check("errors with endless lines do not freeze the window", slowest < 1.5, slowest)

    await tell(gamma, Slow=6)
    check("busy", await printed("slow"))
    for i in range(6000):
        await gamma.send("TellManager", Id=f"f{i}", Content="x")
    check("one account is told when it sent too much", (await tell(gamma, 20, Say="too much"))["Ok"] is False)
    check("and does not take the place of the others", (await tell(alpha, Say="still heard"))["Ok"])
    await alpha.close()
    await gamma.close()
    check("which are heard", await printed("say\talpha\tstill heard") and await printed("disconnect\talpha"), script_output()[-5:])
    check("and so is that it left itself", await printed("disconnect\tgamma"), script_output()[-5:])
    [gamma] = await clients("gamma")
    check("and it is heard again itself afterwards", (await tell(gamma, Say="again"))["Ok"] and await printed("say\tgamma\tagain"), script_output()[-5:])

    for how in ("find", "match", "gsub", "gmatch"):
        await tell(gamma, Find="a-" * 30_000, How=how, With="x" if how == "gsub" else None)
        check(f"string.{how} with an endless pattern does not end the app", (await tell(gamma, Say=f"after {how}"))["Ok"] and await printed(f"say\tgamma\tafter {how}"), script_output()[-3:])
    await tell(gamma, Plain="a-" * 30_000)
    check("plain text of any length can be looked for", await printed("plain\t2\t60001"), [l[:200] for l in script_output()[-3:]])

    many = json.dumps({"Keep": [[]] * 16_000})
    for _ in range(400):
        if script_done():
            break
        await gamma.req("TellManager", Content=many, Table="true")
        await asyncio.sleep(0.02)
    check("a script that keeps all it is sent is ended before it fills the PC's memory", await until(lambda: asyncio.sleep(0, result=script_done()), 20, 0.1) is not None and any("too much memory" in l for l in script_output()), [l[:200] for l in script_output()[-3:]])


run(main)
