# seed: team
# page: Control
"""A client with an older Nexus.lua gets in and works, and the user is told that there is a newer file."""
import asyncio

from lib import *

BANNER = "an older Nexus.lua"


async def banner(wanted):
    """What the page's note says, once it is there (or gone)."""
    line = None
    for _ in range(6):
        line = next((seen for seen in await window("names") if BANNER in seen), None)
        if (line is not None) == wanted:
            break
        await asyncio.sleep(0.5)
    return line


async def old(name, build=None):
    ws = await websockets.connect(url(name, build=build))
    await asyncio.sleep(0.4)
    return ws


async def main():
    current, = await clients("alpha")
    line = await banner(False)
    check("an account with the current Nexus.lua: no note", line is None, line)

    first = await old("beta")
    line = await banner(True)
    check("a Nexus.lua that does not say which one it is: the note names the account", line is not None and "beta runs" in line, line)

    await first.send(json.dumps({"Name": "ping"}))
    await first.send(json.dumps({"Name": "Hive.Accounts", "Payload": {"Id": "1"}}))
    try:
        answer = await asyncio.wait_for(first.recv(), 5)
    except Exception as error:
        answer = repr(error)
    check("and it still works", answer.startswith("hive:reply"), answer[:100])

    second = await old("delta", "0123456789abcdef")
    line = await banner(True)
    for _ in range(6):
        if line and "2 accounts run" in line:
            break
        await asyncio.sleep(0.5)
        line = await banner(True)
    check("another version's: both are counted", line is not None and "2 accounts run" in line, line)

    renewed, = await clients("beta")
    for _ in range(6):
        line = await banner(True)
        if line and "delta runs" in line:
            break
        await asyncio.sleep(0.5)
    check("an account that came back with the new file is no longer counted", line is not None and "delta runs" in line, line)

    updating = await websockets.connect(url("beta", build="0123456789abcdef", extra="&updates=1"))
    await asyncio.sleep(1.5)
    line = await banner(True)
    check("one that updates itself is not told to get the file", line is not None and "delta runs" in line and "Get the new file" in line, line)

    await second.close()
    for _ in range(6):
        line = await banner(True)
        if line and "beta runs" in line:
            break
        await asyncio.sleep(0.5)
    check("but that joining again is enough", line is not None and "beta runs" in line and "by itself" in line, line)

    await updating.close()
    line = await banner(False)
    check("and when the last one leaves, the note goes away", line is None, line)

    await current.close()

    # The newest script, as a saved file asks for it
    async def ask(address, **options):
        async with websockets.connect(address, max_size=None, **options) as ws:
            await ws.send("script")
            return await asyncio.wait_for(ws.recv(), 5)

    base = f"ws://127.0.0.1:{PORT}/Nexus?get=script&build=old"
    given = await ask(f"{base}&key={KEY}")
    check("the newest script is handed over, whole", given.startswith(f"nexus:script {BUILD}\n") and given.rstrip().endswith("end") and len(given) > 50000, given[:80])
    check("one that has it already is told so", await ask(f"ws://127.0.0.1:{PORT}/Nexus?get=script&build={BUILD}&key={KEY}") == "nexus:same")

    for what, address, options in (("without the key", base, {}), ("from a web page", f"{base}&key={KEY}", {"origin": "https://evil.example"})):
        try:
            got = await ask(address, **options)
        except websockets.exceptions.ConnectionClosed as error:
            got = error.rcvd.code if error.rcvd else None
        check(f"{what}: refused, no script", got in (1008, None), str(got)[:80])  # None: dropped before the close code came through


run(main)
