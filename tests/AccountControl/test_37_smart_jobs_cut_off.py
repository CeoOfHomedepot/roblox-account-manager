# seed: team
# phases: 2
"""The app ends in the middle of writing down what became of a job and of those that wait for it."""
import json, os, signal

from lib import *

J, NOTES = "Hive.Jobs.", os.path.join(DIR, "cut_notes.json")


async def main():
    alpha, beta = await clients("alpha", "beta")

    async def add(queue, **options):
        return (await alpha.req(J + "Add", Queue=queue, **{k: str(v) for k, v in options.items()}))["Job"]

    async def count(queue):
        r = await alpha.req(J + "Count", Queue=queue)
        return r["Waiting"], r["Taken"], r["Later"]

    if PHASE == 1:
        wood = await add("gather", Tries=1)
        house = await add("build", After=wood)
        roof = await add("build", After=f"{wood},{house}")
        boss = await add("boss", Every=5000)
        loot = await add("loot", After=boss)
        await beta.req(J + "Take", Queue="gather")
        await beta.req(J + "Take", Queue="boss")
        await asyncio.sleep(3)  # all of that is in the file
        await beta.req(J + "Fail", Job=wood, Turn="1")
        await beta.req(J + "Done", Job=boss, Turn="1")
        os.kill(int(os.environ["RAM_TEST_PID"]), signal.SIGTERM)
        await asyncio.sleep(0.5)
        path = max((os.path.join(DIR, f) for f in os.listdir(DIR) if f.startswith("AccountControlJobs.json.changes-")), key=lambda f: int(f.rsplit("-", 1)[1]))
        lines = open(path).read().splitlines()
        first = [next(l for l in lines if json.loads(l)["Id"] in map(int, those)) for those in ((wood, house, roof), (boss, loot))]
        check("each was more than one change", len(lines) == 5, lines)
        open(path, "w", newline="\n").write("\n".join(first) + "\n")  # as if it had ended after the first of each
        json.dump([wood, boss], open(NOTES, "w"))
        return

    wood, boss = json.load(open(NOTES))
    check("what waited for a job that was given up on is not handed out", (await count("build"))[0] == 0, await count("build"))
    check("what waited for a job that was done does not wait for its next round", await count("loot") == (1, 0, 0), await count("loot"))
    # the script had no answer, or has the job still: it says it again
    check("the rest is made up for", (await beta.req(J + "Fail", Job=wood, Turn="1"))["Ok"] and (await beta.req(J + "Done", Job=boss, Turn="1"))["Ok"])
    got = [await count(q) for q in ("gather", "build", "boss", "loot")]
    check("and then all is as it should be", got == [(0, 0, 0), (0, 0, 0), (0, 0, 1), (1, 0, 0)], got)


run(main)
