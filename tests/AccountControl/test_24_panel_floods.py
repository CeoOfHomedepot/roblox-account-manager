# seed: team
"""Script-made controls when a script does not hold back, with the page open: the window and the other accounts go on."""
import asyncio, json, time

from lib import *

OPTIONS = json.dumps([str(i) for i in range(100)])


async def fill(client, rows=False):
    for i in range(95):
        if rows:
            await client.send("NewLine")
        await client.send("Panel.Create", Kind=["CreateDropdown", "CreateSlider", "CreateToggle"][i % 3], Name=f"c{i}", Text="t", Options=OPTIONS)
    return await client.req("Panel.Get", Name="c94", timeout=60)


async def main():
    gamma, delta = await clients("gamma", "delta")
    await window("open", "NavControl")

    await delta.send("CreateLabel", Name="Mine", Content="old")
    lost = 0
    for n in range(10):
        await asyncio.gather(*[gamma.send("Panel.Set", Name=f"x{i}", Text="a", Value="b") for i in range(1600)])
        await delta.send("Panel.Set", Name="Mine", Text=f"new{n}")
        await asyncio.sleep(0.3)
        lost += (await delta.req("Panel.Get", Name="Mine"))["Value"] != f"new{n}"
    check("one account's flood of changes never costs another a change", lost == 0, lost)

    check("a full panel", (await fill(gamma))["Ok"])
    stall = asyncio.create_task(window("stall", "7"))
    await asyncio.sleep(1.5)

    longest, going, end = 0, True, time.time() + 3

    async def flood(client):
        n = 0
        try:
            while going:
                await client.send("Panel.Remove", Name=f"c{n % 95}")
                await client.send("Panel.Create", Kind="CreateToggle", Name=f"c{n % 95}", Text="again")
                await client.send("Panel.Get", Name="c1")
                n += 1
        except (websockets.ConnectionClosed, AttributeError):
            pass

    flooding = asyncio.create_task(flood(gamma))
    while time.time() < end:
        start = time.time()
        await delta.req("Panel.Get", Name="Mine", timeout=20)
        longest = max(longest, time.time() - start)
        await asyncio.sleep(0.1)
    going = False
    check("while one makes and removes controls without end, another is still answered", longest < 5, longest)
    gamma.cut()
    await flooding
    start = time.time()
    await delta.req("Panel.Get", Name="Mine", timeout=60)
    check("and it is over when that one is gone", time.time() - start < 2, time.time() - start)
    stalled = await stall
    check("the window kept answering", stalled and int(stalled[-1]) < 1500, stalled)

    gamma = (await clients("gamma"))[0]
    await fill(gamma, rows=True)
    start = time.time()
    for _ in range(3):
        await gamma.close()
        gamma = (await clients("gamma"))[0]
        answer = await fill(gamma, rows=True)
    check("connecting again with a full panel is quick", answer["Ok"] and time.time() - start < 12, (answer, time.time() - start))
    check("no errors", "Unhandled error" not in log())


run(main)
