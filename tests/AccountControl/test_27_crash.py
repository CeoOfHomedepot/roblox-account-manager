# seed: crowd
# phases: 3
"""The app is ended from outside in the middle of scripts saving things: whatever a script was told is saved, is there
afterwards. Large stores, whose files are only written every so many seconds, so it has to come from the changes beside them."""
import asyncio, json, os, signal

from lib import *

NOTES, S, J = os.path.join(DIR, "crash_notes.json"), "Hive.Shared.", "Hive.Jobs."


def files(end=""):
    return [f for f in os.listdir(DIR) if ".json.changes-" in f and f.endswith(end)]


def end_app():
    os.kill(int(os.environ["RAM_TEST_PID"]), signal.SIGTERM)  # TerminateProcess: nothing in it runs any more


async def compare(some, notes):
    values = (await some[0].req(S + "All", timeout=20))["Values"]
    behind = {k: (v, values.get(k)) for k, v in notes["shared"].items() if (values.get(k) or 0) < v}
    check(f"every shared value is there ({sum(notes['shared'].values())} changes)", behind == {}, behind)
    check("one that was taken away stays away", "gone" not in values)
    states = [(await c.req("State.Get", Name="step")).get("Value") or 0 for c in some]
    check("so is everyone's saved progress", all(a >= b for a, b in zip(states, notes["state"])), (states, notes["state"]))
    held = {j["Data"] for j in (await some[1].req(J + "Mine"))["Jobs"]}
    check("the job it had is still its job", "held" in held, held)
    late = (await some[3].req(J + "Count", Queue="late"))["Waiting"]
    check("and the jobs added just before the end are there", late == 5 * (PHASE - 1), late)
    order = []
    while (job := await some[2].req(J + "Take", Queue="line")).get("Job"):
        order.append(job["Data"])
        await some[2].req(J + "Done", Job=job["Job"], Turn=job["Turn"])
    wanted = notes["line"]
    check("the jobs that wait are in their order, finished ones are gone and one given back is in front", order[:len(wanted)] == wanted and all(isinstance(e, int) and e > wanted[-1] for e in order[len(wanted):]), (order[:8], len(order), wanted[:8], len(wanted)))


async def storm(some, seconds, notes, from_=0):
    """Everyone saves without end, noting only what was answered."""
    async def one(n, c):
        i = from_
        while True:
            i += 1
            if (await c.req(S + "Set", Key=f"k{n}", Value=str(i), timeout=3))["Ok"]:
                notes["shared"][f"k{n}"] = i
            if (await c.req("State.Save", Name="step", Value=str(i), timeout=3))["Ok"]:
                notes["state"][n] = i
            if n == 0 and (await c.req(J + "Add", Queue="line", Data=str(1000 + i), timeout=3))["Ok"]:
                notes["line"].append(1000 + i)

    work = [asyncio.create_task(one(n, c)) for n, c in enumerate(some)]
    await asyncio.sleep(seconds)
    [w.cancel() for w in work]
    await asyncio.gather(*work, return_exceptions=True)
    for i in range(5000, 5005):  # the very last thing before the end: these cannot be in a file as a whole yet
        if (await some[2].req(J + "Add", Queue="late", Data=str(i)))["Ok"]:
            notes["late"] = i
    end_app()
    await asyncio.sleep(0.3)
    json.dump(notes, open(NOTES, "w"))


async def main():
    some = await clients("w1", "w2", "w3", "w4")
    if PHASE == 1:
        big = json.dumps("x" * 64000)
        for n in range(48):
            await some[n % 4].req(S + "Set", Key=f"big{n}", Value=big)
        await some[0].req(S + "Set", Key="gone", Value="1")
        await some[1].req(J + "Add", Queue="own", Data='"held"')
        for i in range(6):
            await some[0].req(J + "Add", Queue="line", Data=str(i))
        await asyncio.sleep(2.5)  # all of that is in the files now: what follows is not, for the next 12 seconds
        old = os.stat(os.path.join(DIR, "AccountControlShared.json")).st_mtime_ns
        await some[0].req(S + "Set", Key="gone")
        await some[1].req(J + "Take", Queue="own")
        for back in (False, False, True):  # 0 and 1 are done, 2 goes back in front
            job = await some[3].req(J + "Take", Queue="line")
            await some[3].req(J + ("Fail" if back else "Done"), Job=job["Job"], Turn=job["Turn"], Reason="r")
        await storm(some, 4, {"shared": {}, "state": [0] * 4, "line": [2, 3, 4, 5]})
        check("the large file was not written again before the end", os.stat(os.path.join(DIR, "AccountControlShared.json")).st_mtime_ns == old)
        check("the changes are beside it", files() != [], files())
        for f in files():
            open(os.path.join(DIR, f), "ab").write(b'{"Key":"k0","Json":"-')  # and the PC went off in the middle of one
        return

    notes = json.load(open(NOTES))
    await compare(some, notes)
    if PHASE == 2:
        check("the log says they were put back", "were put back" in log() and "were made again" in log())
        await some[0].req(J + "Add", Queue="line", Data="1")
        await storm(some, 0.4, {**notes, "line": [1]}, from_=max(notes["shared"].values()) + 10)  # ended again, soon after its start
        return
    await asyncio.sleep(14)
    check("once the files are written whole, nothing is left beside them", files() == [], files())
    check("no errors", not [l for l in log().splitlines() if "could not" in l.lower() and "could not be read" not in l], [l for l in log().splitlines() if "could not" in l.lower() and "could not be read" not in l][:3])


run(main)
