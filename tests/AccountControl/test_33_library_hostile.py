# seed: team Scripts=1
"""The saved scripts when a script asks for them in ways Nexus.lua never would: odd names, and nothing that changes them."""
import os

from lib import *

FOLDER = os.path.join(DIR, "Roblox Scripts")
PC = "\\\\.\\"


async def main():
    with open(os.path.join(DIR, "Secret.lua"), "w") as file:
        file.write("return 'secret'")
    os.makedirs(os.path.join(FOLDER, "Sub"), exist_ok=True)
    with open(os.path.join(FOLDER, "Sub", "Inner.lua"), "w") as file:
        file.write("return 'secret'")
    os.makedirs(os.path.join(FOLDER, "AFolder.lua"), exist_ok=True)
    for device in ["COM\u00b9", "LPT\u00b2 .x", "CONIN$"]:  # Windows 11 makes files of these; older ones open the device
        with open(os.path.join(FOLDER, device + ".lua"), "w") as file:
            file.write("return 1")
    before = {n: os.path.getmtime(os.path.join(FOLDER, n)) for n in os.listdir(FOLDER)}

    [gamma] = await clients("gamma")

    for bad in ["../Secret", "..\\Secret", "Sub/Inner", "Sub\\Inner", "/Secret", "\\\\localhost\\c$\\x", PC + "C:\\x", "\\\\?\\C:\\x", "C:Secret", "Adds::$DATA", "Adds.lua::$DATA", "Adds.lua:x",
                "Adds.", "Adds ", " Adds", ".", "..", "...", "*", "A*", "Add?", "Adds\0", "Adds\0.txt", "Adds\n", "AFolder", "\ud800", "x" * 60, "x" * 61, "x" * 200000, "%TEMP%", "~", "NUL ", "nul.x", "aux", "COM1", "com9 .x", "LPT1",
                "COM\u00b9", "com\u00b2", "COM\u00b3.x", "LPT\u00b9", "lpt\u00b2 .x", "LPT\u00b3", "COM0", "LPT0", "CONIN$", "conout$"]:
        got = await gamma.req("Script.Get", Name=bad)
        check(f"{bad[:30]!r} is no script", got["Ok"] is False and got["Error"].startswith("There is no saved script"), got)

    got = (await gamma.req("Script.List"))["Scripts"]
    check("the list has only what can be loaded", got == ["Adds", "Breaks", "Fails Late", "Mistake", "Never Ends", "Too Large", "Tools", "Waits"], got)
    got = await gamma.req("Script.Get")
    check("nor is no name at all", not got["Ok"] and got["Error"].startswith("There is no"), got)
    got = await gamma.req("Script.Get", Name="Too Large")
    check("one that is too large says nothing of this PC", not got["Ok"] and DIR.lower() not in got["Error"].lower(), got)

    for command in ["Script.Save", "Script.Set", "Script.Delete", "Script.Rename", "Script.Put", "Script.Write", "script.get", "Script.Get "]:
        await gamma.send(command, Id="1", Name="Adds", To="Other", Code="return 'changed'", Value="x", Content="x")
    await gamma.req("Script.List")
    check("nothing a script sends changes them", before == {n: os.path.getmtime(os.path.join(FOLDER, n)) for n in os.listdir(FOLDER)})


run(main)
