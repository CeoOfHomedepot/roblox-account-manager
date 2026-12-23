# seed: crowd
"""The disk refuses what a script saves: the script is told, not that it is safe; and once it works again it is saved after
all, without the script doing anything. And how quick saving is when it does work."""
import asyncio, json, os, shutil, time

from lib import *


async def main():
    (one,) = await clients("w1")
    files = [os.path.join(DIR, "AccountControlState.json" + end) for end in (".changes-1", ".new")]
    for f in files:
        os.makedirs(f)  # a folder of that name: neither the change nor the whole file can be written

    r = await one.req("State.Save", Name="a", Value="1")
    check("a script is told when it could not be written", not r["Ok"] and "could not be written" in r["Error"], r)
    r = await one.req("State.Save", Name="a", Value="1")
    check("also when it saves the same again", not r["Ok"], r)
    check("the value is there meanwhile", (await one.req("State.Get", Name="a")).get("Value") == 1)
    for f in files:
        shutil.rmtree(f)
    r = await one.req("State.Save", Name="a", Value="1")
    check("and told that it is saved once it is", r["Ok"], r)
    until = time.time() + 14
    while time.time() < until and not os.path.isfile(files[0][:-10]):
        await asyncio.sleep(0.2)
    check("the whole file is written too, by itself", os.path.isfile(files[0][:-10]))

    some = await clients("w2", "w3", "w4", "w5")
    start = time.time()
    ids = [(c, await c.ask("State.Save", Name="n", Value=str(i))) for i in range(500) for c in some]
    left = ids
    while left and time.time() - start < 30:
        await asyncio.sleep(0.01)
        left = [(c, i) for c, i in left if c.answer(i) is None]
    took = time.time() - start
    print(f"        2000 values saved in {took:.2f} s")
    check("2000 values saved one by one take no more than a few seconds", not left and took < 6, (len(left), took))


run(main)
