# seed: team-noid
# phases: 2
"""What scripts saved: while the app closes, for accounts without a user id, and of accounts that are gone."""
import asyncio, ctypes, json, os, subprocess, time
from ctypes import wintypes

from lib import *

FILE = os.path.join(DIR, "AccountControlState.json")
NOTE = os.path.join(DIR, "test_state_saved.txt")


def close_app():
    """Closes the test copy's main window, as its X does. Found by who listens on this run's port. Returns its process id."""
    lines = subprocess.run(["netstat", "-ano", "-p", "TCP"], capture_output=True, text=True).stdout.splitlines()
    pid = next(int(l.split()[-1]) for l in lines if f":{PORT} " in l and "LISTENING" in l)
    user, found = ctypes.windll.user32, []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def each(window, _):
        owner, title = wintypes.DWORD(), ctypes.create_unicode_buffer(200)
        user.GetWindowThreadProcessId(window, ctypes.byref(owner))
        user.GetWindowTextW(window, title, 200)
        if owner.value == pid and user.IsWindowVisible(window) and title.value:
            found.append(window)
        return True

    user.EnumWindows(each, 0)
    for window in found:
        user.PostMessageW(window, 0x0010, 0, 0)
    return pid


def running(pid):
    return str(pid) in subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, text=True).stdout


async def first():
    one, two, gamma = await clients("noid1", "noid2", "gamma")
    await one.req("State.Save", Value='"one"')
    check("two accounts without a user id do not share", "Value" not in await two.req("State.Get"), await two.req("State.Get"))
    saved = 0
    pid = None
    start = time.time()
    try:
        while time.time() - start < 25:
            reply = await gamma.req("State.Save", timeout=3, Value=str(saved + 1))
            if not reply["Ok"]:
                break
            saved += 1
            if saved == 20:
                pid = close_app()
    except Exception:
        pass  # the app is gone
    check("the app closed", await until(lambda: asyncio.to_thread(lambda: not running(pid)), 25) is not None)
    open(NOTE, "w").write(str(saved))
    kept = json.load(open(FILE, encoding="utf-8"))
    kept.append({"Key": "999/", "Json": '"of an account that is gone"', "By": None})
    json.dump(kept, open(FILE, "w", encoding="utf-8"))


async def second():
    one, two, gamma = await clients("noid1", "noid2", "gamma")
    saved, now = int(open(NOTE).read()), await gamma.req("State.Get")
    check("what the app said it saved while closing is there", now.get("Value", 0) >= saved, (saved, now))
    check("so is that of an account without a user id", (await one.req("State.Get")).get("Value") == "one")
    await gamma.req("State.Save", Value="1")
    await asyncio.sleep(1.6)
    keys = [each["Key"] for each in json.load(open(FILE, encoding="utf-8"))]
    check("that of an account no longer in the list is gone", "999/" not in keys, keys)


run(first if PHASE == 1 else second)
