# seed: team
"""Script-made controls on the raw protocol: many quick calls, very many of them, and what one account can do to another's."""
import asyncio, json, time

from lib import *

P = "Panel."


async def main():
    gamma, delta = await clients("gamma", "delta")

    async def value(name):
        return (await gamma.req(P + "Get", timeout=30, Name=name)).get("Value")

    # One account's flood must not cost another its change
    await gamma.send("CreateLabel", Name="Status", Content="before")
    lost = 0
    for turn in range(12):
        for i in range(2600):
            await delta.send(P + "Set", Name=f"no{i}", Value="1")
        await gamma.send(P + "Set", Name="Status", Text=f"turn {turn}")
        await asyncio.sleep(0.15)
        lost += await value("Status") != f"turn {turn}"
    check("a change made while another account sends thousands is not lost", lost == 0, f"{lost} of 12 lost")

    # Taking controls and new lines away and making them again, over and over, must not fill the panel
    for i in range(250):
        await gamma.send(P + "Remove", Name="A")
        await gamma.send(P + "Remove", Name="B")
        await gamma.send(P + "Create", Kind="CreateToggle", Name="A", Text="A", Value="true")
        await gamma.send("NewLine")
        await gamma.send(P + "Create", Kind="CreateToggle", Name="B", Text="B", Value="true")
    check("made again 250 times, with a new line: still there", await value("A") is True and await value("B") is True)

    # The window stays usable while a script does its worst: an answer that needs it does not take long
    options = json.dumps([f"option {i}" for i in range(100)])
    for i in range(190):
        await gamma.send(P + "Create", Kind="CreateDropdown", Name=f"D{i}", Text="x", Options=options)
    await gamma.req(P + "Get", timeout=60, Name="D1")
    start = time.time()
    for i in range(300):
        await delta.send(P + "Remove", Name="Mine")
        await delta.send(P + "Create", Kind="CreateToggle", Name="Mine", Text="Mine")
    r = await delta.req(P + "Get", timeout=60, Name="Mine")
    took = time.time() - start
    print(f"        300 times removed and made again beside 190 others: {took:.1f} s")
    check("removing and making one control does not make all the others anew", took < 6, took)

    # An account cannot pass off a change as the user's
    delta.take()
    await gamma.send("Echo", Content="ElementChanged:Mine true")
    await gamma.send("Echo", Content="hello there")
    await asyncio.sleep(1)
    got = delta.take()
    check("a made-up change does not reach other accounts", "hello there" in got and not any("ElementChanged" in m for m in got), got)


run(main)
