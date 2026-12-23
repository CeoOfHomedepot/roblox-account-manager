# seed: team
# phases: 2
"""Jobs with a priority, a time, a repeat, and jobs that wait for others; also after a restart."""
import json

from lib import *

J = "Hive.Jobs."


async def main():
    alpha, beta = await clients("alpha", "beta")

    async def add(data, queue="q", **options):
        return await alpha.req(J + "Add", Queue=queue, Data=json.dumps(data), **{k: str(v) for k, v in options.items()})

    async def take(queue="q", wait="0", who=beta):
        return await who.req(J + "Take", Queue=queue, Wait=wait)

    async def done(job, who=beta, how="Done"):
        return await who.req(J + how, Job=job["Job"], Turn=job["Turn"])

    async def count(queue="q"):
        r = await alpha.req(J + "Count", Queue=queue)
        return r["Waiting"], r["Taken"], r["Later"]

    if PHASE == 2:
        check("a restart keeps what cannot be taken yet", await count("keep") == (2, 1, 3), await count("keep"))
        check("and the priority", (await take("keep")).get("Data") == "high")
        mine = (await beta.req(J + "Mine"))["Jobs"]
        first = [j for j in mine if j["Data"] == "first"][0]
        await done(first)
        got = [(await take("keep")).get("Data") for _ in range(3)]
        check("the one that waited for a job goes on once that is done", got == ["low", "then", None] or got == ["then", "low", None], got)
        got = await take("round", "15")
        check("a time that passed while the app was closed has passed, also for the next round", got.get("Data") == "round" and got["Turn"] == 2, got)
        return

    for data, priority in ("a", 0), ("b", 5), ("c", -5), ("d", 5), ("e", 0), ("f", "1e999"), ("g", "nan"):
        await add(data, Priority=priority)
    got = [(await take())["Data"] for _ in range(7)]
    check("the highest first, then in the order they were added", got in (["f", "b", "d", "a", "e", "g", "c"], ["b", "d", "a", "e", "f", "g", "c"]), got)
    for each in (await beta.req(J + "Mine"))["Jobs"]:
        await done(each)

    await add("x", Priority=5)
    await add("y", Priority=9)
    first = await take()
    await add("z", Priority=9)
    await done(first, how="Fail")
    check("one that failed goes to the front of its own priority", [(await take())["Data"] for _ in range(3)] == ["y", "z", "x"])
    for each in (await beta.req(J + "Mine"))["Jobs"]:
        await done(each)

    start = time.time()
    await add("later", In=3)
    check("not before its time", "Job" not in await take() and await count() == (0, 0, 1))
    got = await take(wait="15")
    check("then whoever waits gets it", got.get("Data") == "later" and 2.5 < time.time() - start < 8, (got, time.time() - start))
    await done(got)

    again = await add("again", Once="again", Every=2)
    for turn in 1, 2:
        got = await take(wait="15")
        check(f"one that repeats, time {turn}", got.get("Data") == "again" and got["Job"] == again["Job"] and got["Turn"] == turn, got)
        await done(got)
        check("is not there right after", "Job" not in await take())
        check("nor added a second time", (await add("again", Once="again", Every=2)).get("Existed") is True)
    got = await take(wait="15")
    check("it can be removed while it is being done", (await alpha.req(J + "Remove", Job=again["Job"])).get("Removed") is True and (await done(got)).get("Lost") is True and await count() == (0, 0, 0))
    check("once", (await alpha.req(J + "Remove", Job=again["Job"])).get("Removed") is False)

    # a script that starts with an empty queue, while another account is still at the job it adds again
    await add("boss", "fresh", Once="boss", Every=2)
    got = await take("fresh")
    await alpha.req(J + "Clear", Queue="fresh")
    check("still there while it is being done", (await add("boss", "fresh", Once="boss", Every=2)).get("Existed") is True)
    await done(got)
    got = await take("fresh", "10")
    check("one that was cleared and added again while it was being done comes back", got.get("Turn") == 2, got)
    await alpha.req(J + "Clear", Queue="fresh")
    await done(got)
    check("one that was only cleared does not", await count("fresh") == (0, 0, 0))

    # waiting for others
    one, two = await add("one"), await add("two")
    await add("both", After=f"{one['Job']},{two['Job']}")
    first, second = await take(), await take()
    await done(first)
    check("not after the first of two", "Job" not in await take())
    waiting = await alpha.ask(J + "Take", Queue="q", Wait="10")
    await done(second)
    await asyncio.sleep(0.5)
    got = alpha.answer(waiting)
    check("right after the second", got and got.get("Data") == "both", got)
    await done(got, alpha)
    check("one that is over is not waited for", (await add("free", After=one["Job"]))["Ok"] and (await take()).get("Data") == "free")

    # several that can be taken from the same moment, while an account waits for one
    first = await add("first", "gate")
    await add("low", "two", After=first["Job"])
    await add("high", "two", After=first["Job"], Priority=5)
    waiting = await alpha.ask(J + "Take", Queue="two", Wait="10")
    await done(await take("gate"))
    await asyncio.sleep(0.5)
    got = alpha.answer(waiting)
    check("whoever waits gets the highest of those set free together", got and got.get("Data") == "high", got)
    await done(got, alpha)
    await done(await take("two"))

    # waiting for one that repeats
    again = await add("again", "loop", Every=1, Tries=1)
    await add("once", "after", After=again["Job"])
    await done(await take("loop"), how="Fail")
    check("a round that was given up on does not end those that wait for it", await count("after") == (0, 0, 1), await count("after"))
    await done(await take("loop", "15"))
    check("one that was done sets them free", await count("after") == (1, 0, 0), await count("after"))
    got = await take("loop", "15")
    await alpha.req(J + "Clear", Queue="loop")
    await done(got)
    await asyncio.sleep(3)
    check("after a clear the one that was being done does not come back", await count("loop") == (0, 0, 0), await count("loop"))
    await alpha.req(J + "Clear", Queue="after")

    # a chain, longer than functions can call each other, given up on from its first
    alpha.take()
    first = await add("0", "chain", Tries=1)
    for i in range(1500):
        await alpha.send(J + "Add", Queue="chain", Data=str(i), After=str(int(first["Job"]) + i))  # the ids count up
    check("a long chain", await count("chain") == (1, 0, 1500), await count("chain"))
    await done(await take("chain"), how="Fail")
    await asyncio.sleep(1)
    check("when a job is given up on, all that wait for it are", await count("chain") == (0, 0, 0) and len([m for m in alpha.take() if m.startswith("hive:job") and '"Ok":false' in m]) == 1501, await count("chain"))

    for label, bad in {"text": "x", "a negative one": "-1", "nothing between": "1,,2", "too many": ",".join(["1"] * 51), "very long": "1" * 5000}.items():
        r = await add("bad", After=bad)
        check(f"After is refused: {label}", r["Ok"] is False and r.get("Error"), r)
    r = await add("odd", "odd", In="1e999", Every="-5", Tries="nan")
    check("odd numbers are kept in their limits", r["Ok"] and await count("odd") == (0, 0, 1), r)
    check("clear takes those too", (await alpha.req(J + "Clear", Queue="odd"))["Count"] == 1 and await count("odd") == (0, 0, 0))

    # for after the restart
    first = await add("first", "keep")
    await take("keep")
    await add("low", "keep", Priority=-1)
    await add("high", "keep", Priority=1)
    await add("then", "keep", After=first["Job"])
    await add("far", "keep", In=5000)
    await add("far too", "keep", In=5, After=(await add("never", "other"))["Job"])
    await add("round", "round", Every=3)
    await done(await take("round"))
    await asyncio.sleep(1.5)


run(main)
