# seed: team
# phases: 2
"""Many jobs that become ready at the same moment: the right one first, and without holding up everybody else's jobs."""
import json

from lib import *

J = "Hive.Jobs."


def written():
    return sum(os.path.getsize(os.path.join(DIR, each)) for each in os.listdir(DIR) if each.startswith("AccountControlJobs.json.changes-"))


async def main():
    alpha, beta = await clients("alpha", "beta")

    async def add(data, queue="q", **options):
        return (await alpha.req(J + "Add", Queue=queue, Data=json.dumps(data), **{k: str(v) for k, v in options.items()}))["Job"]

    async def finish(queue):
        got = await beta.req(J + "Take", Queue=queue)
        return await beta.req(J + "Done", timeout=60, Job=got["Job"], Turn=got["Turn"])

    if PHASE == 2:
        check("after a crash it waits only for what is not done yet", [(await alpha.req(J + "Count", Queue=each))["Later"] for each in ("once", "again")] == [1, 1])
        await finish("two")
        check("and can be taken after that", [(await alpha.req(J + "Count", Queue=each))["Waiting"] for each in ("once", "again")] == [1, 1])
        return

    # an account waits already when they become ready
    first = await add("first", "steps")
    await add("low", After=first, Priority=-1)
    await add("high", After=first, Priority=1)
    waiting = await alpha.ask(J + "Take", Queue="q", Wait="10")
    await finish("steps")
    await asyncio.sleep(0.5)
    got = alpha.answer(waiting)
    check("the highest of those that waited for a job goes to who waits", got and got.get("Data") == "high", got)
    await alpha.req(J + "Clear", Queue="q")

    waiting = await alpha.ask(J + "Take", Queue="q", Wait="15")
    await alpha.send(J + "Add", Queue="q", Data='"low"', In="2", Priority="-1")
    await alpha.send(J + "Add", Queue="q", Data='"high"', In="2.001", Priority="1")
    await asyncio.sleep(6)
    got = alpha.answer(waiting)
    check("and so does the highest of those whose time comes together", got and got.get("Data") == "high", got)
    await alpha.req(J + "Clear", Queue="q")

    # each of these waits for forty others: one of those being done is one change, not one for each that waits
    others = [await add(i, "others") for i in range(40)]
    for i in range(300):
        await alpha.send(J + "Add", Queue="many", Data="1", After=",".join(others))
    check("all of them wait", (await alpha.req(J + "Count", Queue="many"))["Later"] == 300)
    most = 0
    for i in range(40):
        before = written()
        await finish("others")
        most = max(most, written() - before)
    check("little is written when one of the others is done", most < 80000, most)
    check("and they can be taken after the last", (await alpha.req(J + "Count", Queue="many"))["Waiting"] == 300)
    await alpha.req(J + "Clear", Queue="many")

    # the worst order: each new one belongs in front of all before it
    async def release(priority):
        root = await add("root", "root")
        for i in range(9000):
            await alpha.send(J + "Add", Queue="flood", Data="1", After=root, Priority=str(priority(i)))
        await alpha.req(J + "Count", timeout=60, Queue="flood")
        start = time.time()
        await finish("root")
        took = time.time() - start
        await alpha.req(J + "Clear", timeout=60, Queue="flood")
        return took

    same, rising = await release(lambda i: 0), await release(lambda i: i // 5 - 900)
    check("thousands with different priorities take about as long as with the same", rising < same * 2 + 0.3, (same, rising))

    # for after the restart: the app is ended before the whole file is written
    two = await add("two", "two")
    for queue, every in ("once", 0), ("again", 5000):
        one = await add("one", "one", Every=every)
        await add("then", queue, After=f"{one},{two}")
        await finish("one")


run(main)
