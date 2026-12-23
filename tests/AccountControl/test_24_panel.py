# seed: team
# page: Control
"""Controls scripts make, on the page itself: what the user does with them reaches the scripts and what a script does does
not, many made, changed and removed quickly, and a script that asks without end."""
import asyncio, json, os, subprocess, time

from lib import *

P = "Panel."


async def page(do, at=0, to=""):
    script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "panel_page.ps1")
    ran = await asyncio.to_thread(subprocess.run, ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Do", do, "-At", str(at), "-To", to], capture_output=True, text=True)
    if ran.stderr:
        print("        " + ran.stderr.strip()[:400])
    return [line.split("|") for line in ran.stdout.splitlines()]


async def make(client, kind, name, **more):
    await client.send(P + "Create", Kind=kind, Name=name, Text=name, **more)


async def value(client, name, timeout=20):
    return (await client.req(P + "Get", Name=name, timeout=timeout)).get("Value")


async def main():
    gamma, delta = await clients("gamma", "delta")

    def told():
        got = [m[15:] for m in gamma.inbox if m.startswith("ElementChanged:")]
        gamma.inbox = [m for m in gamma.inbox if not m.startswith("ElementChanged:")]
        return got

    await make(gamma, "CreateToggle", "On")
    await gamma.send("NewLine")
    await make(gamma, "CreateSlider", "Speed", Minimum="0", Maximum="1", Step="0.1", Value="0.2")
    await make(gamma, "CreateDropdown", "Area", Options=json.dumps(["Forest", "Cave"]))
    await gamma.send("NewLine")
    await gamma.send("CreateNumeric", Name="Amount", Content="1", DecimalPlaces="2", Increment="1")
    await gamma.send("CreateTextBox", Name="Note", Content="")
    await value(gamma, "On")
    await asyncio.sleep(0.7)

    for name, to in (("On", "true"), ("Speed", "0.5"), ("Area", "Cave"), ("Amount", "5"), ("Note", "by script")):
        await gamma.send(P + "Set", Name=name, Value=to)
    await asyncio.sleep(1.5)
    got = told()
    check("what a script changes itself is not told to it as the user's", got == [], got)
    shown = {kind: now for kind, _, _, _, now in await page("list")}
    check("and is shown", (shown.get("CheckBox"), shown.get("Slider")) == ("On", "0.5"), shown)

    await page("toggle")
    await page("slide", to="0.83")
    await page("pick", to="0")
    await page("type", at=1, to="typed")
    await asyncio.sleep(1)
    got = told()
    check("what the user changes is told once each", sorted(got) == ["Area Forest", "Note typed", "On false", "Speed 0.8"], got)

    await gamma.send(P + "Set", Name="Area", Value="Forest")
    await gamma.send(P + "Set", Name="Area", Options=json.dumps(["Forest", "Desert"]))
    await gamma.send(P + "Set", Name="Area", Value="Desert")
    check("a choice from options that were set just before it counts", await value(gamma, "Area") == "Desert", await value(gamma, "Area"))

    await gamma.send("CreateLabel", Name="Status", Content="old")
    await value(gamma, "Status")
    await gamma.send(P + "Set", Name="Status", Text="new")
    await gamma.send("GetText", Name="Status")
    await value(gamma, "Status")
    check("GetText gives a text that was set just before it", "ElementText:new" in gamma.inbox, gamma.inbox)

    # Taking controls away leaves the rows of the others as they would be if those had never been there
    await gamma.send(P + "Remove", Name="Status")
    await gamma.send(P + "Remove", Name="On")
    await gamma.send(P + "Remove", Name="Area")
    await make(gamma, "CreateToggle", "Late")
    await value(gamma, "Late")
    await asyncio.sleep(0.5)
    rows = await page("list")
    top = {kind: int(y) for kind, _, _, y, _ in rows}
    check("the others stay, in their rows", [r[0] for r in rows if r[0] != "Text"] == ["Slider", "Edit", "Edit", "CheckBox"] and top["Slider"] < top["Edit"] - 15 and abs(top["CheckBox"] - top["Edit"]) < 15, rows)
    await gamma.close()
    await gamma.open()
    await value(gamma, "On")

    for i in range(200):
        await make(gamma, ("CreateToggle", "CreateDropdown", "CreateSlider", "CreateProgress")[i % 4], f"c{i}", Options='["a","b"]')
    check("200 controls", await value(gamma, "c199") == 0)
    start = time.time()
    for i in range(200):
        await gamma.send(P + "Remove", Name=f"c{i}")
        await gamma.send(P + "Get", Name="c199", Id=f"r{i}")  # so each is taken away by itself
    gone = await value(gamma, "c199", 60)
    await asyncio.sleep(0.5)
    await value(delta, "c199", 60)
    took = time.time() - start - 0.5
    check("are taken away without the window standing still", gone is None and took < 2.5, round(took, 1))

    # A script that asks without end: others are still answered, and what is too much is refused
    many = json.dumps({"Name": P + "Create", "Payload": {"Name": "Same", "Kind": "CreateToggle", "Id": "x"}})
    flood = asyncio.gather(*(gamma.ws.send(many) for _ in range(30000)))
    slowest = 0
    for _ in range(10):
        start = time.time()
        await value(delta, "Same", 60)
        slowest = max(slowest, time.time() - start)
    await flood
    check("a script that asks without end holds nobody else up", slowest < 3, round(slowest, 1))


run(main)
