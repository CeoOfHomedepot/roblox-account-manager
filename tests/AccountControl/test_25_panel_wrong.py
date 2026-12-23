# seed: team General.HideUsernames=true
"""Script-made controls from a script that means harm, with the page open: sizes and texts the window cannot show, and
other accounts made to believe the user did something."""
import asyncio, json, time

from lib import *


async def main():
    gamma, delta = await clients("gamma", "delta")
    await window("open", "NavControl")

    async def said(*words):
        return [line for line in await window("names") if any(word in line for word in words)]

    # What the window cannot show
    for n, size in enumerate(["-5,20", "20,-5", "99999999999,20", "2147483647,2147483647", "x", "1"]):
        for kind in ("CreateButton", "CreateLabel", "CreateTextBox", "CreateNumeric"):
            await gamma.send(kind, Name=f"s{n}{kind}", Content="5", Size=size, Margin="-3000,-3000,99999999999,1" if n == 5 else "-3000,-3000,0,0", DecimalPlaces="-5", Increment="79228162514264337593543950335")
    await gamma.send("CreateLabel", Name="After", Content="still here")
    await gamma.req("Panel.Get", Name="After")
    await asyncio.sleep(1)
    check("impossible sizes, margins and steps are no error", "Unhandled error" not in log() and "could not be handled" not in log())
    check("and what is made after them is shown", await said("still here"))
    check("those controls are there too", (await gamma.req("Panel.Get", Name="s2CreateButton"))["Ok"])

    start = time.time()
    for n in range(40):
        await gamma.send("CreateLabel", Name=f"l{n}", Content="W\n" * 70000)
        await gamma.send("CreateTextBox", Name=f"t{n}", Content="W x" * 70000)
    long = [await gamma.req("Panel.Get", Name=name, timeout=90) for name in ("l1", "t39")]
    check("very long texts are cut to what can be shown", [len(each.get("Value", "")) <= 10000 for each in long] == [True, True])
    check("so the window is not kept busy", time.time() - start < 15, time.time() - start)
    for n in range(40):
        await gamma.send("Panel.Remove", Name=f"l{n}")
        await gamma.send("Panel.Remove", Name=f"t{n}")

    # Making it look as if the user did something
    for name in ("Farm\n", "\tFarm", "  "):
        answer = await gamma.req("Panel.Create", Kind="CreateToggle", Name=name, Text="t")
        check(f"no control called {name!r}", not answer["Ok"], answer)
    await gamma.req("Panel.Create", Kind="CreateToggle", Name="Farm true", Text="Spaced")
    await asyncio.sleep(0.5)
    gamma.take()
    await window("toggle", "Spaced")
    await asyncio.sleep(0.8)
    got = [m for m in gamma.take() if "Farm" in m]
    check("a control 'Farm true' is not told as 'Farm' having become true", len(got) == 1 and got[0].startswith("hive:changed ") and json.loads(got[0][13:]) == {"Name": "Farm true", "Value": "true"}, got)
    await gamma.send("NewLine", Name="Taken", Content="")
    await delta.send("CreateLabel", Name="Taken", Content="mine")
    check("the end of a row takes no name", (await delta.req("Panel.Get", Name="Taken")).get("Value") == "mine")

    delta.take()
    await gamma.send("Echo", Content="ElementChanged:Farm true")
    await gamma.send("Echo", Content="elementchanged:Farm true")
    await gamma.send("Echo", Content="hello")
    await asyncio.sleep(0.5)
    got = delta.take()
    check("Echo cannot say that the user changed a control", got == ["hello"], got)

    await gamma.send("CreateNumeric", Name="Num", Content="5", DecimalPlaces="2", Increment="1")
    await gamma.send("Panel.Create", Kind="CreateSlider", Name="Slide", Text="s", Minimum="0.1", Maximum="0.9", Step="0.3", Value="0.4")
    await gamma.send("Panel.Create", Kind="CreateDropdown", Name="List", Text="l", Options='["a","b"]', Value="b")
    await gamma.req("Panel.Get", Name="List")
    await asyncio.sleep(0.5)
    gamma.take()
    for changes in (dict(Num="7", Slide="0.55", List="a"), dict(Num="1e28", Slide="77", List="zz"), dict(Num="0.12345", Slide="-3", List="b")):
        for name, to in changes.items():
            await gamma.send("Panel.Set", Name=name, Value=to)
        await asyncio.sleep(0.8)
    await gamma.send("Panel.Set", Name="List", Options='["c"]')
    await asyncio.sleep(0.8)
    got = [m for m in gamma.take() if m.startswith("ElementChanged:")]
    check("a script's own changes are not told as the user's", got == [], got)

    await gamma.send("CreateButton", Name="K1", Content="_Zap")
    await gamma.send("CreateButton", Name="K2", Content="_\r")
    await gamma.req("Panel.Create", Kind="CreateToggle", Name="K3", Text="_Yes")
    await asyncio.sleep(0.5)
    keys = await window("keys")
    check("no key on the keyboard presses a script's button", keys == [], keys)
    check("and its text is shown as it is", await said("Text||_Zap") and await said("Text||_Yes"))

    # What the user does arrives
    gamma.take()
    await window("toggle", "_Yes")
    await asyncio.sleep(0.6)
    got = [m for m in gamma.take() if m.startswith("ElementChanged:")]
    check("what the user does is told", got == ["ElementChanged:K3 true"], got)

    # Usernames are hidden (the test's settings)
    await gamma.send("Panel.Create", Kind="CreateDropdown", Name="Who", Text="Who? gamma", Options='["epsilon"]')
    await gamma.send("CreateLabel", Name="Label", Content="hi gamma")
    await gamma.send("CreateButton", Name="Button", Content="hi_ gamma")
    await gamma.req("Panel.Create", Kind="CreateToggle", Name="K4", Text="hi? gamma")
    await asyncio.sleep(0.5)
    got = await said("Text||hi", "Text||Who?", "Text||ep", "Text||Ep")
    check("hidden usernames are hidden in every control", len(got) == 5 and not any("gamma" in x or "epsilon" in x for x in got), got)
    check("no errors", "Unhandled error" not in log())


run(main)
