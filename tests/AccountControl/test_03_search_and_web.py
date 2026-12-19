# seed: team
"""Finding an account by alias, group, description or any of them, and the web server's lock methods."""
import asyncio, json

from lib import *


async def main():
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    async def claim(**what):
        reply = await alpha.req("Hive.Claim", **what)
        return reply.get("Account") or reply.get("Error")

    async def release():
        await alpha.req("Hive.Release")
        await asyncio.sleep(2.5)  # a freed account's Roblox is closed first (that takes a moment); then it can be taken again

    check("by alias, whatever the capitals", await claim(Alias="eps") == "epsilon"); await release()
    check("by a word in the description", await claim(Description="GOLD") == "beta")
    check("by group: the one left, whose group carries an ordering number (2 Farmers)", await claim(Group="farmers") == "epsilon")
    check("by group when all of them are taken", await claim(Group="Farmers") == 'Every shared account that matches group "Farmers" is in use.')
    check("by a group no shared account is in", await claim(Group="Mains") == 'No shared account matches group "Mains".'); await release()
    check("Match looks in the description too", await claim(Match="wood farmer") == "epsilon"); await release()
    check("All needs every one to fit", await claim(Group="Farmers", Description="wood", All="true") == "epsilon"); await release()
    check("All with one that does not fit finds nothing", "No shared account matches" in await claim(Group="Farmers", Description="iron", All="true"))
    check("either of two things, and only one that is not in a game", await claim(Alias="Bee", Description="wood", Online="false") == "epsilon"); await release()

    summon = await alpha.req("Hive.Summon", timeout=30, Group="Farmers", PlaceId="1")
    check("Summon takes the account that is not in a game first, and says why the launch failed", summon["Ok"] is False and summon.get("Account") == "epsilon", summon)
    await asyncio.sleep(1)
    check("an account that could not be launched is free again", (await shared(alpha))["epsilon"] == "")
    check("Summon needs a place", (await alpha.req("Hive.Summon", Group="Farmers")).get("Error") == "PlaceId is needed.")
    cooling = await alpha.req("Hive.Summon", Account="epsilon", PlaceId="1")
    check("the account that just failed is not handed out to launch again straight away", "failed to launch or join a moment ago" in cooling.get("Error", ""), cooling)

    status, body = api("GetLocks")
    listed = json.loads(body)
    check("GetLocks lists the accounts with their groups and who holds them", status == 200 and {a["Name"]: a["Group"] for a in listed}["epsilon"] == "2 Farmers", body[:200])
    check("a wrong web server password is refused", api("GetLocks", password="nope12")[0] == 401)
    check("the Account Control key is not a web server password", api("GetLocks", password=KEY)[0] == 401)
    check("LockAccount locks a match for the owner and names it", api("LockAccount", Owner="alpha", Group="Farmers") == (200, "beta"))
    check("an owner that may not use others is refused", api("LockAccount", Owner="gamma", Group="Farmers")[0] == 400)
    check("so is a request without an owner", api("LockAccount", Group="Farmers")[0] == 400)
    check("UnlockAccount as somebody else is refused", api("UnlockAccount", Account="beta", Owner="delta")[0] == 400)
    check("UnlockAccount as its owner works", api("UnlockAccount", Account="beta", Owner="alpha") == (200, "beta"))
    check("LaunchAndLock straight after: it waits for the freed account's Roblox to close", api("LaunchAndLock", Owner="delta", Alias="Bee", PlaceId="1") == (200, "beta"))
    await asyncio.sleep(1.5)
    check("its launch fails (a test account), which frees it", {a["Name"]: a["LockedBy"] for a in json.loads(api("GetLocks")[1])}["beta"] == "")
    check("and its owner is told", [e["Reason"] for e in delta.events("LockLost")] == ["it could not be launched"])

    await delta.close()
    await asyncio.sleep(0.5)
    check("a lock for an owner that is not connected is allowed", api("LockAccount", Owner="delta", Account="epsilon") == (200, "epsilon"))
    await asyncio.sleep(8)
    check("and it is kept although its owner is away (it never was here)", {a["Name"]: a["LockedBy"] for a in json.loads(api("GetLocks")[1])}["epsilon"] == "delta")
    check("GetQueue answers with the (empty) line", api("GetQueue") == (200, "[]"))
    check("UnlockAccount without an owner frees it", api("UnlockAccount", Account="epsilon") == (200, "epsilon"))
    check("and says so when there is nothing to unlock", api("UnlockAccount", Account="epsilon")[0] == 400)


run(main)
