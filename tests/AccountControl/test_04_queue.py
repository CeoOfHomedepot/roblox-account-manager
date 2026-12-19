# seed: crowd
"""The waiting line: first come first served, leaving, disconnecting, giving up, and several wanting one account."""
import asyncio, json

from lib import *


async def main():
    w = dict(zip(range(1, 11), await clients(*[f"w{i}" for i in range(1, 11)])))

    got = [(await w[i].req("Hive.Claim", Group="Farmers")).get("Account") for i in (1, 2, 3)]
    check("three accounts take the three farmers", got == ["f1", "f2", "f3"], got)
    check("a fourth that does not wait is told they are all in use", "is in use" in (await w[4].req("Hive.Claim", Group="Farmers")).get("Error", ""))
    check("waiting for something no shared account fits fails straight away", "No shared account matches" in (await w[4].req("Hive.Claim", Group="Mains", Wait="true")).get("Error", ""))

    ticket = {}
    for i in range(4, 11):
        ticket[i] = await w[i].ask("Hive.Claim", Group="Farmers", Wait="true")
        await asyncio.sleep(0.15)
    await asyncio.sleep(0.5)
    places = [w[i].events("Queued")[0]["Position"] for i in range(4, 11)]
    check("seven more wait and are told their places", places == [1, 2, 3, 4, 5, 6, 7], places)
    check("nobody is answered before an account is freed", not any(w[i].answer(ticket[i]) for i in range(4, 11)))
    line = (await w[5].req("Hive.Queue"))["Waiting"]
    check("the line is listed in order, and each account sees which entry is its own",
          [(q["Position"], q["Owner"], q["Mine"]) for q in line] == [(n, f"w{n + 3}", n == 2) for n in range(1, 8)], line)
    check("the web server shows the same line", [q["Owner"] for q in json.loads(api("GetQueue")[1])] == [f"w{i}" for i in range(4, 11)])

    async def freed_goes_to(owner, account):
        await w[owner].req("Hive.Release", Account=account)
        await asyncio.sleep(3.5)  # a freed account is handed on once its Roblox has been closed, which takes a moment
        got = {i: reply.get("Account") for i in list(ticket) if (reply := w[i].answer(ticket[i]))}
        for i in got:
            ticket.pop(i)
        return got

    check("the first farmer freed goes to the first in line, and only to it", await freed_goes_to(1, "f1") == {4: "f1"})
    check("the next one to the second", await freed_goes_to(2, "f2") == {5: "f2"})

    check("the third in line leaves", (await w[6].req("Hive.Leave")).get("Left") == 1)
    await asyncio.sleep(0.3)
    left = w[6].answer(ticket.pop(6))
    check("its waiting call returns with the reason", left == {"Left": True, "Ok": False, "Error": "You left the line."}, left)
    check("so the next farmer skips it", await freed_goes_to(3, "f3") == {7: "f3"})

    await w[8].close()
    ticket.pop(8)
    await asyncio.sleep(0.6)
    check("an account that disconnects is out of the line", [q["Owner"] for q in (await w[1].req("Hive.Queue"))["Waiting"]] == ["w9", "w10"])
    check("and is skipped", await freed_goes_to(4, "f1") == {9: "f1"})

    limited = await w[6].ask("Hive.Claim", Group="Farmers", Wait="3")
    await asyncio.sleep(6.5)
    gave_up = w[6].answer(limited)
    check("waiting with a 3 s limit gives up", gave_up == {"TimedOut": True, "Ok": False, "Error": "No account came free in time."}, gave_up)

    for owner, account in ((5, "f2"), (7, "f3"), (9, "f1")):
        await w[owner].req("Hive.Release", Account=account)
    await asyncio.sleep(3.5)  # a freed account is handed on once its Roblox has been closed, which takes a moment
    last = w[10].answer(ticket.pop(10))
    check("the last in line gets one when everything is released", last and last.get("Ok") and last["Account"] in ("f1", "f2", "f3"), last)

    check("w1 claims the single account solo", (await w[1].req("Hive.Claim", Account="solo")).get("Ok"))
    second = await w[2].ask("Hive.Claim", Account="solo", Wait="true")
    await asyncio.sleep(0.15)
    third = await w[3].ask("Hive.Claim", Account="solo", Wait="true")
    await asyncio.sleep(0.3)
    await w[1].req("Hive.Release", Account="solo")
    await asyncio.sleep(3.5)  # a freed account is handed on once its Roblox has been closed, which takes a moment
    check("two wait for that one account: freed, it goes to the first of them", (w[2].answer(second) or {}).get("Account") == "solo" and w[3].answer(third) is None)
    await w[2].req("Hive.Release", Account="solo")
    await asyncio.sleep(3.5)  # a freed account is handed on once its Roblox has been closed, which takes a moment
    check("and then to the second", (w[3].answer(third) or {}).get("Account") == "solo")

    waiting = await w[1].ask("Hive.Summon", Account="solo", PlaceId="1", Wait="true")
    await asyncio.sleep(0.3)
    await w[3].req("Hive.Release", Account="solo")
    await asyncio.sleep(4.5)
    reply = w[1].answer(waiting)
    check("waiting to launch: it gets its turn, and hears why the launch failed", reply and reply["Ok"] is False and reply.get("Account") == "solo", reply)
    check("which leaves the account free", (await shared(w[1]))["solo"] == "")


run(main)
