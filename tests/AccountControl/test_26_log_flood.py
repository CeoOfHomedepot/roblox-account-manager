# seed: team
# page: Output
"""A script that logs without end: the others are still answered, and the memory stays small."""
import asyncio, json, os, subprocess, time

from lib import *


def memory():
    ran = subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-Process -Id {os.environ['RAM_TEST_PID']}).PrivateMemorySize64"], capture_output=True, text=True)
    return int(ran.stdout) / 1048576


async def main():
    gamma, delta = await clients("gamma", "delta")
    before = await asyncio.to_thread(memory)
    line = json.dumps({"Name": "Log", "Payload": {"Content": "x" * 5000}})
    flood = asyncio.gather(*(gamma.ws.send(line) for _ in range(40000)))
    slowest = most = 0
    for _ in range(6):
        start = time.time()
        await delta.req("Panel.Get", Name="Nothing", timeout=60)
        slowest = max(slowest, time.time() - start)
        most = max(most, await asyncio.to_thread(memory))
    await flood
    check("the window still answers", slowest < 3, round(slowest, 1))
    check("the lines that wait do not fill the memory", most - before < 250, round(most - before))
    await gamma.send("Log", Content="the last line")
    await asyncio.sleep(1)
    check("and the connection is still there", (await gamma.req("Panel.Get", Name="Nothing", timeout=30)) is not None)


run(main)
