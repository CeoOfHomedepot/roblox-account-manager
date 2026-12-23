# seed: team
"""What older scripts may count on (names with spaces, margins below 0), and a switch that is turned on only after a script
began to listen. Works the window from outside, not needing it in front."""
import asyncio, json

from lib import *

S = "Hive.Shared."


async def main():
    alpha, gamma = await clients("alpha", "gamma")
    await window("open", "NavControl")

    # Older controls
    await gamma.send("CreateButton", Name="My Button", Content="Spaced", Margin="-5,-3,-5,0")
    await gamma.send("CreateTextBox", Name="My Box", Content="hello there", Margin="-1900,-1900,0,0")
    r = await gamma.req("Panel.Get", Name="My Button")
    check("a button with a space in its name is made", r["Ok"], r)
    await asyncio.sleep(0.6)
    gamma.take()
    await window("tick", "gamma")  # a click goes to the ticked accounts
    await window("press", "Spaced")
    await asyncio.sleep(0.4)
    got = gamma.take()
    check("and says so when it is clicked", [m for m in got if "antiafk" not in m] == ["ButtonClicked:My Button"], got)
    await gamma.send("GetText", Name="My Box")
    await asyncio.sleep(0.4)
    got = gamma.take()
    check("a text box with one gives its text", got == ["ElementText:hello there"], got)
    check("the page still works", (await window("names")) != [] and "Unhandled error" not in log())

    # Both of gamma's switches are off
    await alpha.req(S + "Set", Key="Boss", Value='"before"')
    r = await gamma.req(S + "Watch", Key="Boss", CanWait="true")
    check("it may ask, and is told that it waits", r["Ok"] and "Waiting" in r and "Value" not in r, r)
    await gamma.req(S + "Watch", Key="Same", CanWait="true")
    r = await gamma.req(S + "Watch", Key="Old")
    check("a Nexus.lua from before that is refused as it was", not r["Ok"] and "not allowed" in r["Error"], r)
    await gamma.req("Hive.Channel.Join", Channel="news")
    await alpha.req(S + "Set", Key="Boss", Value='"secret"')
    r = await alpha.req("Hive.Channel.Send", Channel="news", Content="secret")
    await asyncio.sleep(0.4)
    check("nothing is told while they are off", gamma.take() == [] and r["Delivered"] == 0, r)
    check("nor may it read or change anything", not (await gamma.req(S + "Get", Key="Boss"))["Ok"] and not (await gamma.req("Hive.Channel.Send", Channel="news", Content="x"))["Ok"])

    await switch("gamma", "Shared", True)
    await asyncio.sleep(0.6)
    got = [json.loads(m[12:]) for m in gamma.take() if m.startswith("hive:shared ")]
    check("turned on: it hears what changed meanwhile, once", [(m["Key"], m.get("Value")) for m in got] == [("Boss", "secret")], got)
    await alpha.req(S + "Set", Key="Same", Value="1")
    r = await alpha.req("Hive.Channel.Send", Channel="news", Content="hello")
    await asyncio.sleep(0.4)
    got = gamma.take()
    check("and everything from there on, without connecting again", r["Delivered"] == 1 and len(got) == 2, (r, got))

    # Asked, and turned off before it answers
    asked = await alpha.ask("Hive.Ask", To="gamma", Name="x", Seconds="20")
    await asyncio.sleep(0.4)
    ticket = json.loads([m for m in gamma.take() if m.startswith("hive:ask ")][0][9:])["Ticket"]
    await switch("gamma", "Shared", False)
    await gamma.send("Hive.Answer", Ticket=ticket, Ok="true", Data='"secret"')
    await asyncio.sleep(0.4)
    r = alpha.answer(asked)
    check("an answer that is no longer allowed is told as that at once", r is not None and not r["Ok"] and "not allowed" in r["Error"] and "Data" not in r, r)
    await alpha.req(S + "Set", Key="Boss", Value='"after"')
    await asyncio.sleep(0.4)
    check("turned off again: it hears nothing", gamma.take() == [])


run(main)
