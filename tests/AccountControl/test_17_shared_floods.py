# seed: crowd
"""Shared memory when a script does not hold back: an account that is busy for a moment (a game that loads) and reads
nothing meanwhile is not dropped and misses no value, and the disk gets a rest."""
import asyncio, json, os, time

from lib import *

S = "Hive.Shared."


async def busy(name):
    """A client that takes nothing in until `take_all` is called."""
    return await websockets.connect(url(name), max_size=None, max_queue=1)


async def take_all(ws, enough):
    got = []
    try:
        while not enough(got):
            got.append(await asyncio.wait_for(ws.recv(), 3))
    except (asyncio.TimeoutError, websockets.ConnectionClosed):
        pass
    return got


async def main():
    w1, w2 = await clients("w1", "w2")

    watcher = await busy("w3")
    await watcher.send(json.dumps({"Name": S + "Watch", "Payload": {"Key": "*"}}))
    await asyncio.sleep(0.3)

    for n in range(12):
        for key in range(1900):
            await w1.send(S + "Set", Key=f"k{key}", Value=json.dumps(f"{n} " + "x" * 700))
        await asyncio.sleep(0.1)
    await w1.req(S + "Get", Key="k1", timeout=20)

    there = (await w1.req(S + "All", timeout=20))["Values"]
    told = {m["Key"]: m.get("Value") for m in (json.loads(x[12:]) for x in await take_all(watcher, lambda got: False) if x.startswith("hive:shared "))}
    check("an account that watches everything was not dropped", watcher.close_code is None, watcher.close_code)
    check("and was told the last value of every key", len(there) == 1900 and all(told.get(k) == v for k, v in there.items()), (len(there), len(told)))
    await watcher.close()

    for key in there:
        await w1.send(S + "Set", Key=key)
    big = json.dumps("é" * 30000, ensure_ascii=False)
    for i in range(80):
        if not (await w1.req(S + "Set", Key=f"big{i}", Value=big))["Ok"]:
            break

    asker = await busy("w4")
    for i in range(40):
        await asker.send(json.dumps({"Name": S + "All", "Payload": {"Id": str(i)}}))
    await asyncio.sleep(2)
    got = await take_all(asker, lambda got: len(got) == 40)
    check("40 times everything, asked at once, is answered", len(got) == 40, (len(got), asker.close_code))
    await asker.close()

    path, saves, end = os.path.join(DIR, "AccountControlShared.json"), set(), time.time() + 10
    while time.time() < end:
        await w1.send(S + "Add", Key="n", Amount="1")
        try:
            saves.add(os.stat(path).st_mtime_ns)
        except OSError:
            pass
        await asyncio.sleep(0.05)
    check("a full store is not written every second", len(saves) <= 4, len(saves))


run(main)
