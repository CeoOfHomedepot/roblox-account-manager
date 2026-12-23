# seed: team
# page: Teamwork
"""The window "Several PCs": what it says when things change while it is open."""
import asyncio, base64, json, os

from lib import *
from teamwire import *


async def says(words):
    seen = ""
    for _ in range(5):
        seen = "\n".join(await window("names"))
        if words in seen:
            break
        await asyncio.sleep(1)
    return words in seen, [line for line in seen.splitlines() if "eam" in line or "ode" in line or "onnect" in line]


async def main():
    context, fingerprint = certificate()
    came = asyncio.Queue()
    server = await asyncio.start_server(lambda r, w: came.put_nowait(Wire(r, w)), "127.0.0.1", 0, ssl=context, limit=2 ** 26)
    port = server.sockets[0].getsockname()[1]
    joining = asyncio.create_task(team("join", write_code("127.0.0.1", port, fingerprint, os.urandom(10))))
    wire = await asyncio.wait_for(came.get(), 10)
    await wire.take("Upstairs")
    wire = await asyncio.wait_for(came.get(), 10)
    await wire.until(HELLO)
    wire.send(WELCOME, 0, {"Name": "Upstairs"})
    check("it joins", await joining == "joined")
    await asyncio.sleep(1)
    await window("press", "Several PCs\u2026")
    ok, seen = await says("Connected to Upstairs.")
    check("a PC that joined says that it is connected", ok, seen)
    wire.send(LEAVE)
    ok, seen = await says("Upstairs took this PC out of its team.")
    check("and then that it was taken out", ok and not any("Connected to Upstairs" in line for line in seen), seen)
    server.close()

    await window("press", "Make main PC")
    await asyncio.sleep(1)
    await window("press", "Add a PC")
    ok, seen = await says("The code works once")
    check("the main PC shows a code", ok, seen)
    await team("stop")
    ok, seen = await says("Start Account Control to let the other PCs connect.")
    check("not after Account Control was stopped: the code does not work then", ok and not any("works once" in line for line in seen), seen)
    await team("start")
    await asyncio.sleep(2)
    ok, seen = await says("No other PC has joined yet.")
    check("nor does it ask for a start that was done", ok and not any("Start Account Control" in line for line in seen), seen)


if __name__ == "__main__":
    run(main)
