# seed: team-relaunch JoinTimeoutSeconds=6 LaunchesPerMinute=5
# launch: 1
"""With launches that always "work": joining in time or never, the ready signal, extra tries, the launch limit, auto relaunch."""
import asyncio

from lib import *


async def main():
    alpha, delta = await clients("alpha", "delta")

    check("alpha summons epsilon", (await alpha.req("Hive.Summon", Account="epsilon", PlaceId="7")).get("Account") == "epsilon")
    state = [a for a in (await alpha.req("Hive.Accounts"))["Accounts"] if a["Name"] == "epsilon"][0]
    check("it is shown as joining", state["Joining"] and not state["Online"], state)
    took = await until(lambda: free(alpha, "epsilon"), 15)
    check("it never connects, so after the join time it is freed", took is not None and took >= 4, took)
    await asyncio.sleep(0.3)
    check("and its owner is told it never joined", [e["Reason"] for e in alpha.events("LockLost")] == ["it never joined"])
    again = await delta.req("Hive.Summon", Account="epsilon", PlaceId="7")
    check("it is not handed out for another launch straight away", "failed to launch or join a moment ago" in again.get("Error", ""), again)

    check("alpha summons beta", (await alpha.req("Hive.Summon", Account="beta", PlaceId="7")).get("Ok"))
    await asyncio.sleep(1.5)
    beta, = await clients("beta")
    check("beta connects in time and its owner hears it", [(e["Account"], e["JobId"]) for e in alpha.events("AccountConnected")] == [("beta", "job-beta")])
    check("beta says it is ready", (await beta.req("Hive.Ready")).get("Ok"))
    await asyncio.sleep(0.3)
    check("its owner hears that too", [(e["Account"], e["Ready"]) for e in alpha.events("AccountReady")] == [("beta", True)])
    state = [a for a in (await alpha.req("Hive.Accounts"))["Accounts"] if a["Name"] == "beta"][0]
    check("and the account list shows it ready, not joining", state["Ready"] and not state["Joining"] and state["Mine"], state)
    await asyncio.sleep(8)
    check("well past the join time it is still alpha's", (await shared(alpha))["beta"] == "alpha" and alpha.events("LockLost") == [])
    await beta.close()
    await asyncio.sleep(0.6)
    state = [a for a in (await alpha.req("Hive.Accounts"))["Accounts"] if a["Name"] == "beta"][0]
    check("disconnecting clears ready", not state["Ready"], state)
    await alpha.req("Hive.Release")
    await asyncio.sleep(1)

    # extra tries: epsilon's cooldown is over only after a minute, so beta is used
    check("delta summons beta with one extra try", (await delta.req("Hive.Summon", Account="beta", PlaceId="7", Retries="1")).get("Ok"))
    took = await until(lambda: relaunched(delta), 15)
    check("it never joins, so it is launched again instead of freed", took is not None and took >= 4, took)
    check("and is still delta's", (await shared(delta))["beta"] == "delta")
    took = await until(lambda: free(delta, "beta"), 15)
    check("the second time there are no tries left: it is freed", took is not None and took >= 4, took)
    await asyncio.sleep(0.3)
    check("with the reason", [e["Reason"] for e in delta.events("LockLost")] == ["it never joined"])

    # the launch limit is 5 a minute per account; alpha has launched twice, delta twice (once more as a retry)
    check("alpha claims beta without launching", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
    results = [await alpha.req("Hive.Launch", Account="beta", PlaceId="7") for _ in range(4)]
    check("three more launches are allowed, the next is refused with the seconds to wait",
          [r["Ok"] for r in results] == [True, True, True, False] and results[3].get("RetryIn", 0) > 0 and "Too many launches" in results[3]["Error"], results)
    check("the web server keeps to the same limit", api("LaunchAndLock", Owner="alpha", Account="epsilon", PlaceId="7")[0] == 429)

    await asyncio.sleep(3)
    text = log()
    check("auto relaunch still launches an ordinary account (gamma)", "TEST launch of gamma into 5" in text)
    check("but never one that other accounts can use (beta), locked or free", "TEST launch of beta into 5" not in text)


async def free(client, name):
    return (await shared(client)).get(name) == ""


async def relaunched(client):
    return any(e["Account"] == "beta" and e["Reason"] == "it never joined" and e["RetriesLeft"] == 0 for e in client.events("Relaunching"))


run(main)
