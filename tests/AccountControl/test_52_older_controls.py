# seed: team
"""The older controls and settings on the raw protocol: what is optional, how scripts write numbers, and what is not taken."""
import asyncio

from lib import *


async def main():
    gamma, alpha = await clients("gamma", "alpha")

    async def value(name):
        return (await gamma.req("Panel.Get", Name=name)).get("Value")

    await gamma.send("CreateNumeric", Name="Plain", Content="5")
    check("a number box without its optional values", await value("Plain") == "5", await value("Plain"))
    await gamma.send("CreateNumeric", Name="Large", Content="1e+20", Increment="1e+3")
    check("a large number as Lua writes it", await value("Large") == "1" + "0" * 20, await value("Large"))
    await gamma.send("CreateNumeric", Name="Half", Content="2.5", DecimalPlaces="1", Increment="0.5")
    check("a point is a decimal point on every PC", await value("Half") == "2.5", await value("Half"))
    for name, wrong in dict(NoNumber=dict(Content="five"), TooLarge=dict(Content="1e+40"), BadStep=dict(Content="5", Increment="x"), BadPlaces=dict(Content="5", DecimalPlaces="1.5"), NoContent={}).items():
        await gamma.send("CreateNumeric", Name=name, **wrong)
        check(f"{name} is not made", await value(name) is None)
    for kind in ("0", "CreateButton, CreateLabel", "createbutton", "CreateToggle"):
        await gamma.send(kind, Name="Odd", Content="x")
    check("only the exact name of a control makes one", await value("Odd") is None)

    # What cannot be read is dropped, and the connection goes on
    for text in ("", "x", "null", "[]", "5", "{}", '{"Name":null}', '{"Name":"Log","Payload":{"Content":{"a":1}}}', '{"Name":"Echo","Payload":null}'):
        await gamma.ws.send(text)
    await gamma.ws.send('{"Name":"Echo","Payload":{"Content":12.5}}')
    await asyncio.sleep(0.5)
    check("a number counts as text", "12.5" in alpha.take())

    # Echo: not a script, not in the app's name
    for text in ("execute print(1)", "EXECUTE print(1)", "execute", " hive:event {}", "Hive:event {}"):
        await gamma.send("Echo", Content=text)
    await gamma.send("Echo", Content="executed all")
    await asyncio.sleep(0.5)
    check("Echo passes on messages, no scripts", alpha.take() == ["executed all"])
    check("nothing went wrong", "could not be handled" not in log() and "Unhandled error" not in log())


run(main)
