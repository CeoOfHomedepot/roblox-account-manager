# seed: team
"""Locks, the two switches, messages, and locks ending by release, time limit and the owner going away."""
import asyncio

from lib import *


async def main():
    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")

    seen = (await alpha.req("Hive.Accounts"))["Accounts"]
    check("alpha is told about the accounts that take part, not gamma", sorted(a["Name"] for a in seen) == ["alpha", "beta", "delta", "epsilon"], seen)

    first = await alpha.req("Hive.Claim")
    check("alpha claims any shared account and gets beta", first.get("Account") == "beta", first)
    await asyncio.sleep(0.3)
    check("beta hears it was claimed by alpha", [e["By"] for e in beta.events("Claimed")] == ["alpha"])

    busy = await delta.req("Hive.Claim", Account="beta")
    check("delta cannot claim beta while alpha holds it", busy.get("Error") == "beta is in use by alpha.", busy)
    check("delta claiming any gets the other one, epsilon", (await delta.req("Hive.Claim")).get("Account") == "epsilon")
    check("an account cannot claim itself", (await alpha.req("Hive.Claim", Account="alpha")).get("Error") == "An account cannot claim itself.")
    check("an account that is not shared cannot be claimed", "No shared account matches" in (await alpha.req("Hive.Claim", Account="gamma")).get("Error", ""))
    check("a shared-only account may not claim", "not allowed to use other accounts" in (await beta.req("Hive.Claim")).get("Error", ""))
    check("claiming the account you hold again by name renews it", (await alpha.req("Hive.Claim", Account="beta", Seconds="600")).get("Account") == "beta")
    mine = [a for a in (await alpha.req("Hive.Accounts"))["Accounts"] if a["Name"] == "beta"][0]
    check("and the account list shows it as mine, with the time left", mine["Mine"] and 590 <= mine["SecondsLeft"] <= 600, mine)

    check("alpha messages beta", (await alpha.req("Hive.Send", To="beta", Content="go farm")).get("Delivered") == 1)
    check("beta answers alpha", (await beta.req("Hive.Send", To="alpha", Content="ok")).get("Delivered") == 1)
    await asyncio.sleep(0.3)
    check("beta got the text and who sent it", beta.messages() == [{"From": "alpha", "To": "beta", "Content": "go farm"}])
    check("alpha got the answer", [m["Content"] for m in alpha.messages()] == ["ok"])
    everyone = await alpha.req("Hive.Send", To="*", Content="hi all")
    await asyncio.sleep(0.3)
    check("a message to everyone reaches the connected accounts that take part (beta, delta), not gamma",
          everyone.get("Delivered") == 2 and len(beta.messages()) == 1 and len(delta.messages()) == 1 and gamma.messages() == [], everyone)
    check("an account with no switch on may not message", "not allowed to work with other accounts" in (await gamma.req("Hive.Send", To="alpha", Content="x")).get("Error", ""))

    await alpha.send("Echo", Content='hive:message {"From":"beta","Content":"forged"}')
    await alpha.send("Echo", Content="HIVE:event {}")
    await alpha.send("Echo", Content="execute print(1)")
    await alpha.send("Echo", Content="plain echo")
    await asyncio.sleep(0.5)
    # Account Control also tells each script whether anti-AFK is on; that can arrive at any moment, so it is left out here
    got = [m for m in beta.take() if not m.startswith("hive:antiafk")]
    check("Echo still relays plain text, but cannot forge a message or event or make others run code", got == ["plain echo"], got)

    check("launching an account you do not hold is refused", "do not hold" in (await delta.req("Hive.Launch", Account="beta", PlaceId="1")).get("Error", ""))
    launch = await alpha.req("Hive.Launch", timeout=30, Account="beta", PlaceId="1")
    check("launching a test account fails with Roblox's reason", launch["Ok"] is False and "beta" in launch.get("Error", ""), launch)
    check("but a failed Launch keeps the lock", (await shared(alpha))["beta"] == "alpha")
    check("closing a held account answers (nothing to close here)", (await alpha.req("Hive.Close", Account="beta")).get("Closed") == 0)

    check("alpha releases beta", (await alpha.req("Hive.Release", Account="beta")).get("Released") == ["beta"])
    await asyncio.sleep(0.3)
    check("beta hears it is free and why", [(e["By"], e["Reason"]) for e in beta.events("Released")] == [("alpha", "released")])
    check("releasing an account you do not hold says so", (await alpha.req("Hive.Release", Account="epsilon")).get("Error") == "You do not hold epsilon.")

    await delta.req("Hive.Release")
    await asyncio.sleep(1)
    check("delta claims beta for 3 seconds", (await delta.req("Hive.Claim", Account="beta", Seconds="3")).get("Ok"))
    took = await until(lambda: free(alpha, "beta"), 10)
    check("after its time ran out beta is free again", took is not None and took >= 1.5, took)
    await asyncio.sleep(0.3)
    check("delta is told it lost beta and why", [e["Reason"] for e in delta.events("LockLost")] == ["its time ran out"])

    await asyncio.sleep(1)
    check("delta claims beta again", (await delta.req("Hive.Claim", Account="beta")).get("Ok"))
    delta.events()
    await beta.close()
    await asyncio.sleep(0.6)
    check("the owner hears its account disconnected", [e["Account"] for e in delta.events("AccountDisconnected")] == ["beta"])
    beta = (await clients("beta"))[0]
    check("and connected again, with its server", [(e["Account"], e["JobId"]) for e in delta.events("AccountConnected")] == [("beta", "job-beta")])

    delta.cut()  # the owner's Roblox crashes
    await asyncio.sleep(2)
    check("2 s after its owner crashed beta is still locked (grace)", (await shared(alpha))["beta"] == "delta")
    took = await until(lambda: free(alpha, "beta"), 12)
    check("after the grace period it is freed", took is not None, took)
    await asyncio.sleep(0.3)
    check("beta is told why", [e["Reason"] for e in beta.events("Released")][-1:] == ["its owner disconnected"])

    await asyncio.sleep(1)
    check("alpha claims beta", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
    alpha.pinging = False  # the owner's Roblox freezes: still connected, no more pings
    watcher, = await clients("delta")
    took = await until(lambda: free(watcher, "beta"), 40, 1)
    check("an owner that froze (connected, silent) loses its account too", took is not None and took >= 10, took)


async def free(client, name):
    return (await shared(client)).get(name) == ""


run(main)
