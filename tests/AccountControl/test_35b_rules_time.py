# seed: team StatRules=time
# minute: 2000
"""Rules that wait: a figure that has not gone up or changed, over reconnects, a figure that is text for a moment, and a PC that slept."""
import asyncio
import ctypes
import json

from lib import *


async def stat(client, **figures):
    return await client.req("Stats", Stats=json.dumps(figures))


def ran(client, name):
    return sum(m.startswith("execute ") and f"'{name}'" in m for m in client.inbox)


async def main():
    # A rule waits 3 "minutes" of 2 seconds and is looked at every 2 seconds: it acts after 6 to 8, and again after a pause of 2
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")
    await asyncio.gather(stat(alpha, Gold=5, Area="A"), stat(beta, Gold=100, Area="A"), stat(gamma, Gold=5), stat(delta, Gold=5))

    for i in range(1, 7):  # 12 seconds
        await asyncio.sleep(2)
        # beta: up a little, and down again. gamma: text for a moment
        await asyncio.gather(stat(beta, Gold=100 + i, Area="AB"[i % 2]), stat(gamma, Gold="loading" if i % 2 else 5))
        if i == 2:
            check("nothing before its time", not ran(alpha, "Flat") and not ran(alpha, "Still"), alpha.inbox)
            await delta.close()
            delta, = await clients("delta")  # says nothing: its script did not start
        if i == 4:
            check("a new connection starts the time again", ran(alpha, "Flat") == 1 and not ran(delta, "Flat"), (alpha.inbox, delta.inbox))
    await asyncio.sleep(1)
    check("one that stands still: once each", ran(alpha, "Flat") == 1 and ran(alpha, "Still") == 1, alpha.inbox)
    check("one that goes up or changes: never", not ran(beta, "Flat") and not ran(beta, "Still"), beta.inbox)
    check("one that is text for a moment did not go up", ran(gamma, "Flat") == 1, gamma.inbox)
    check("the time counts from the new connection, also when the script never shows it again", ran(delta, "Flat") == 1, delta.inbox)

    alpha.inbox.clear()
    await stat(alpha, Gold=6, Area="B")
    await asyncio.sleep(10.5)
    check("after it went up it counts again", ran(alpha, "Flat") == 1 and ran(alpha, "Still") == 1, alpha.inbox)

    await stat(alpha, Gold=7, Area="C")
    alpha.inbox.clear()
    await asyncio.sleep(2)
    app = ctypes.windll.kernel32.OpenProcess(0x0800, False, int(os.environ["RAM_TEST_PID"]))  # may suspend and resume
    ctypes.windll.ntdll.NtSuspendProcess(ctypes.c_void_p(app))
    try:
        await asyncio.sleep(12)
    finally:
        ctypes.windll.ntdll.NtResumeProcess(ctypes.c_void_p(app))
    await asyncio.sleep(1.5)
    check("the time the PC slept does not count", not ran(alpha, "Flat") and not ran(alpha, "Still"), alpha.inbox)
    await asyncio.sleep(8)
    check("and then it goes on", ran(alpha, "Flat") == 1 and ran(alpha, "Still") == 1, alpha.inbox)


run(main)
