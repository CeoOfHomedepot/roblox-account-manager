# seed: team
"""The PC slept: every client is silent for a while, and some take longer than others to go on. Nobody loses the lead or a lock for it."""
import asyncio
import ctypes
import json
import os

from lib import *


async def main():
    alpha, beta = await clients("alpha", "beta")
    await alpha.req("Hive.Leader.Join", Name="Farm")
    await beta.req("Hive.Leader.Join", Name="Farm")
    held = await alpha.req("Hive.Lock", Name="X")
    await asyncio.sleep(3)

    app = ctypes.windll.kernel32.OpenProcess(0x0800, False, int(os.environ["RAM_TEST_PID"]))  # may suspend and resume
    alpha.pinging = beta.pinging = False
    ctypes.windll.ntdll.NtSuspendProcess(ctypes.c_void_p(app))
    try:
        await asyncio.sleep(12)
    finally:
        ctypes.windll.ntdll.NtResumeProcess(ctypes.c_void_p(app))
    beta.pinging = True
    await asyncio.sleep(8)  # alpha's Roblox is slower to wake
    alpha.pinging = True
    await asyncio.sleep(3)

    told = [json.loads(m[12:])["Leader"] for m in alpha.inbox + beta.inbox if m.startswith("hive:leader ")]
    check("the leader is still the leader", told == ["alpha", "alpha"], told)
    check("and still has its lock", f"hive:turnover {held['Turn']}" not in alpha.inbox and not (await beta.req("Hive.Lock", Name="X", Seconds="0"))["Ok"])

    # From here on the usual counts again
    alpha.pinging = False
    beta.inbox.clear()
    took = await until(lambda: asyncio.sleep(0, any(m.startswith("hive:leader ") for m in beta.inbox)), 25)
    check("one that freezes later is replaced as always", took is not None, took)


run(main)
