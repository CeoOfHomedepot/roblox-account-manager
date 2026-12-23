# seed: team
# phases: 2
"""Jobs over the wire: a crashed account's job goes back, nobody can finish another's, limits, and a restart keeps them."""
import asyncio, json, os

from lib import *

J = "Hive.Jobs."


async def main():
    if PHASE == 2:
        alpha, beta = await clients("alpha", "beta")
        r = await beta.req(J + "Mine")
        check("after a restart an account still has its job", [j["Data"] for j in r["Jobs"]] == ["held"], r)
        r = await alpha.req(J + "Take", Queue="saved")
        check("and the waiting ones are there, in order", r.get("Data") == 0, r)
        r = await alpha.req(J + "Count", Queue="saved")
        check("counted right", (r["Waiting"], r["Taken"]) == (4, 2), r)
        r = await alpha.req(J + "Take", Queue="none", Wait="1")
        check("a damaged job in the file is skipped, and time limits still run", r["Ok"] and "Job" not in r, r)
        return

    alpha, beta, gamma, delta = await clients("alpha", "beta", "gamma", "delta")
    check("both switches off: no jobs", all(["not allowed" in (await gamma.req(J + c, Queue="q")).get("Error", "") for c in ("Add", "Take", "Count", "Clear")]))
    check("bad data is refused", (await alpha.req(J + "Add", Queue="q", Data="{x"))["Ok"] is False)

    await alpha.req(J + "Add", Queue="q", Data="1")
    r = await beta.req(J + "Take", Queue="q")
    theft = await delta.req(J + "Done", Job=r["Job"], Turn=r["Turn"], Result='"mine"')
    check("another account cannot finish it", theft["Ok"] is False and theft.get("Lost"), theft)
    check("nor with a wrong turn", (await beta.req(J + "Done", Job=r["Job"], Turn=99))["Ok"] is False)

    # the grace time in the test settings is short
    wait = await delta.ask(J + "Take", Queue="q", Wait="60")
    beta.cut()
    got = None
    for _ in range(80):
        await asyncio.sleep(0.5)
        got = delta.answer(wait)
        if got: break
    check("a crashed account's job goes to the next one", got and got.get("Job") == r["Job"] and got["Turn"] == 2, got)
    beta = (await clients("beta"))[0]
    check("the crashed one comes back too late", (await beta.req(J + "Done", Job=r["Job"], Turn=r["Turn"])).get("Lost") is True)
    await delta.req(J + "Done", Job=got["Job"], Turn=got["Turn"])

    for _ in range(20): await alpha.ask(J + "Take", Queue="none", Wait="100")
    check("at most 20 waiting takes", "20 times" in (await alpha.req(J + "Take", Queue="none", Wait="100")).get("Error", ""))
    alpha.cut()
    await asyncio.sleep(0.5)
    alpha = (await clients("alpha"))[0]
    await delta.req(J + "Add", Queue="none", Data="1")
    r = await delta.req(J + "Count", Queue="none")
    check("the takes of a lost connection are gone", r["Waiting"] == 1 and r["Taken"] == 0, r)

    await delta.req(J + "Clear", Queue="none")
    await alpha.req(J + "Add", Queue="c", Data="1", Tries="1")
    r = await beta.req(J + "Take", Queue="c", Token="t1")
    await beta.send(J + "Cancel", Token="t1")
    await beta.req(J + "Count", Queue="c")  # so the cancel has been handled
    again = await delta.req(J + "Take", Queue="c")
    check("a take that was given up on costs the job nothing", again.get("Job") == r["Job"], again)
    await delta.req(J + "Done", Job=again.get("Job"), Turn=again.get("Turn"))
    await alpha.req(J + "Add", Queue="t", Data="1")
    await beta.req(J + "Take", Queue="t", Token="1")
    await beta.close()
    beta = (await clients("beta"))[0]
    await beta.req(J + "Mine")
    await beta.send(J + "Cancel", Token="1")  # its new script counts from 1 again
    await asyncio.sleep(0.3)
    r = await beta.req(J + "Mine")
    check("a new script giving up on a take does not give back the job it already had", len(r["Jobs"]) == 1, r)
    await beta.req(J + "Done", Job=r["Jobs"][0]["Job"], Turn=r["Jobs"][0]["Turn"]) if r["Jobs"] else await alpha.req(J + "Clear", Queue="t")
    await alpha.req(J + "Add", Queue="l", Data="1", Tries="1")
    check("a huge token is not kept", "too long" in (await beta.req(J + "Take", Queue="l", Token="k" * 200000)).get("Error", ""))
    await alpha.req(J + "Clear", Queue="l")
    await alpha.req(J + "Add", Queue="l", Data="1", Tries="1")
    r = await beta.req(J + "Take", Queue="l")
    await beta.req(J + "Fail", Job=r["Job"], Turn=r["Turn"], Reason="REASON\u202812:00:00  alpha is free again\x0b.")
    check("a reason cannot start a line of its own in the activity list", "REASON 12:00:00  alpha is free again ." in log())

    big = json.dumps("z" * 60000)
    ids = [await alpha.ask(J + "Add", Queue="big", Data=big) for _ in range(90)]
    await asyncio.sleep(2)
    replies = [alpha.answer(i) for i in ids]
    check("they fill up at their limit", all(replies) and any("no room" in r.get("Error", "") for r in replies), sum(r["Ok"] for r in replies if r))
    r = await alpha.req(J + "Clear", Queue="big")
    check("and are cleared", r["Count"] == sum(x["Ok"] for x in replies), r)

    await alpha.req(J + "Add", Queue="saved", Data='"held"')
    await beta.req(J + "Take", Queue="saved")
    for i in range(5): await alpha.req(J + "Add", Queue="saved", Data=str(i))
    await asyncio.sleep(1.8)

    file = os.path.join(DIR, "AccountControlJobs.json")
    saved = json.load(open(file, encoding="utf-8"))
    json.dump(saved + [{"Id": 1, "Queue": "odd", "TakenBy": "beta", "Turn": 1, "Tries": 1, "Seconds": 1e300}], open(file, "w"))

run(main)
