# seed: team LockGraceSeconds=30
# phases: 2
"""No job is lost or done twice: after a new script, after the PC slept, and when the app is closed in the middle of the work."""
import asyncio, ctypes, json, subprocess, time

from lib import *

J = "Hive.Jobs."


def app_id():
    """The process id of the test copy, by the port it listens on."""
    lines = subprocess.run(["netstat", "-ano", "-p", "TCP"], capture_output=True, text=True).stdout.splitlines()
    return next(int(l.split()[-1]) for l in lines if f"127.0.0.1:{PORT} " in l and "LISTENING" in l)


def freeze(seconds):
    """The whole app stands still for a while, as when the PC sleeps."""
    handle = ctypes.windll.kernel32.OpenProcess(0x0800, False, app_id())
    ctypes.windll.ntdll.NtSuspendProcess(ctypes.c_void_p(handle))
    time.sleep(seconds)
    return handle


def go_on(handle):
    ctypes.windll.ntdll.NtResumeProcess(ctypes.c_void_p(handle))
    ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(handle))


async def main():
    if PHASE == 2:
        alpha, = await clients("alpha")
        finished = json.load(open(os.path.join(DIR, "finished.json")))
        r = await alpha.req(J + "Count", Queue="end")
        check("the app was closed: nothing that was finished is there again", r["Waiting"] + r["Taken"] <= 5000 - finished, (r, finished))
        return

    alpha, beta, delta, epsilon = await clients("alpha", "beta", "delta", "epsilon")

    # a new script counts its takes from the start again, and may still have a job from the old one
    await alpha.req(J + "Add", Queue="q", Data="1")
    r = await beta.req(J + "Take", Queue="q", Token="1")
    beta.cut()
    beta, = await clients("beta")
    check("the new script finds the job", len((await beta.req(J + "Mine"))["Jobs"]) == 1)
    await beta.send(J + "Cancel", Token="1")
    await asyncio.sleep(0.3)
    check("a take of the new script that is given up on leaves that job alone", (await beta.req(J + "Done", Job=r["Job"], Turn=r["Turn"]))["Ok"])

    # the connection ends, and a job is taken, in the moment after the PC slept
    await alpha.req(J + "Add", Queue="s", Data="1")
    await beta.req(J + "Take", Queue="s")
    await alpha.req(J + "Add", Queue="slow", Data="1")
    handle = freeze(20)
    first = await epsilon.ask(J + "Take", Queue="slow", Seconds="5")
    beta.cut()
    go_on(handle)
    start = time.time()

    async def taken():
        return epsilon.answer(first) is not None

    await until(taken, 8, 0.02)  # else the next one, over another connection, can be the first to get the job
    got = await delta.req(J + "Take", Queue="slow", Wait="60", timeout=40)
    check("after the PC slept, a job has no more time than it was taken for", got.get("Turn") == 2 and time.time() - start < 15, (got, time.time() - start))
    got = await delta.req(J + "Take", Queue="s", Wait="60", timeout=60)
    check("nor does an account that is gone keep its job for longer", got.get("Turn") == 2 and time.time() - start < 42, (got, time.time() - start))

    ids = [await alpha.ask(J + "Add", Queue="end", Data=str(i)) for i in range(5000)]
    await asyncio.sleep(3)
    check("many jobs", (await alpha.req(J + "Count", Queue="end"))["Waiting"] == 5000)
    await asyncio.sleep(1.5)

    subprocess.run(["taskkill", "/PID", str(app_id())], capture_output=True)  # as if its window was closed
    finished, start = 0, time.time()
    try:
        while time.time() - start < 20 and delta.ws.close_code is None:
            r = await delta.req(J + "Take", Queue="end", timeout=2)
            if r.get("Job") and (await delta.req(J + "Done", Job=r["Job"], Turn=r["Turn"], timeout=2))["Ok"]:
                finished += 1
    except Exception as x:
        print("        ended:", type(x).__name__)
    print(f"        {finished} finished in {time.time() - start:.1f} s")
    check("the app closed", delta.ws.close_code is not None)
    json.dump(finished, open(os.path.join(DIR, "finished.json"), "w"))


run(main)
