# seed: team General.AntiAfk=true General.AntiAfkMinutes=1
"""Anti-AFK: connected scripts are told to keep themselves awake (and other clients cannot fake that), and a Roblox window
in the background gets its key press while see-through, then is put back as it was with the window in front unchanged.

The window part borrows focus for a moment like the real thing, so leave the keyboard and mouse alone while it runs."""
import asyncio, ctypes, os, subprocess, sys

from lib import *

user32 = ctypes.windll.user32
GWL_EXSTYLE, WS_EX_LAYERED, SW_MINIMIZE = -20, 0x80000, 6


def keys_seen(path):
    try:
        return [line.split(" ", 1)[1] for line in open(path).read().splitlines()]
    except OSError:
        return []


def note_front(front):
    """Whether the window in front is the one from before. Only shown, not checked: you may have clicked something else meanwhile."""
    now = user32.GetForegroundWindow()
    print(f"  note  the window in front {'is the same as before' if now == front else f'changed ({front} -> {now}); fine if you used the PC meanwhile'}")


class LASTINPUTINFO(ctypes.Structure):
    _fields_ = [("cbSize", ctypes.c_uint), ("dwTime", ctypes.c_uint)]


def idle_ms():
    info = LASTINPUTINFO(ctypes.sizeof(LASTINPUTINFO), 0)
    user32.GetLastInputInfo(ctypes.byref(info))
    return (ctypes.windll.kernel32.GetTickCount() - info.dwTime) & 0xFFFFFFFF


async def wait_for_press(path, already, seconds):
    longest = [0]

    async def pressed():
        longest[0] = max(longest[0], idle_ms())
        got = keys_seen(path)[already:]
        return "down Left" in got and "up Right" in got
    waited = await until(pressed, seconds, 0.5)
    if waited is None:  # say why, so a run spoiled by someone using the PC is told apart from a real failure
        print(f"  note  longest time without keyboard or mouse input while waiting: {longest[0] / 1000:.1f} s (3 s are needed)")
        for line in [l for l in log().splitlines() if "Anti-AFK" in l][-3:]:
            print(f"  note  {line}")
    return waited


async def main():
    # Account Control: the script is asked, says yes, and is not asked again while it stays connected
    alpha, beta = await clients("alpha", "beta")
    asked = await until(lambda: asyncio.sleep(0, any(m == "hive:antiafk on" for m in alpha.inbox)), 15)
    check("a connected script is asked to keep its account awake", asked is not None, alpha.inbox)

    await beta.send("Echo", Content="hive:antiafk off")  # one client must not be able to switch it off for the others
    await asyncio.sleep(1.5)
    check("a client cannot pass hive:antiafk on to others through Echo", "hive:antiafk off" not in alpha.inbox, alpha.inbox)

    await alpha.send("AntiAfk", Content="on")
    ok = await until(lambda: asyncio.sleep(0, "alpha's script turned its anti-AFK on" in log()), 5)
    check("the script's answer is heard", ok is not None)
    alpha.take()
    await asyncio.sleep(7)
    check("a script that answered is not asked again", not any("antiafk" in m for m in alpha.inbox), alpha.inbox)

    await alpha.close()
    alpha = await Client("alpha").open()
    asked = await until(lambda: asyncio.sleep(0, "hive:antiafk on" in alpha.inbox), 15)
    check("after connecting again (a teleport), it is asked again", asked is not None, alpha.inbox)

    # The window: a stand-in Roblox in the background
    notes = os.path.join(DIR, "fake_roblox.txt")
    if os.path.exists(notes):
        os.remove(notes)
    window = subprocess.Popen([sys.executable, os.path.join(os.path.dirname(__file__), "fake_roblox.py"), notes])
    try:
        await until(lambda: asyncio.sleep(0, any(n.startswith("ready") for n in keys_seen(notes))), 10)
        hwnd = int([n for n in keys_seen(notes) if n.startswith("ready")][0].split()[1])

        await asyncio.sleep(1)
        if user32.GetForegroundWindow() == hwnd:  # Tk brings its window forward when it starts: send it behind, like a Roblox in the background
            user32.ShowWindow(hwnd, 7)  # SW_SHOWMINNOACTIVE hands the front to the next window
            await asyncio.sleep(0.5)
            user32.ShowWindow(hwnd, 4)  # SW_SHOWNOACTIVATE: open again, behind it
            await asyncio.sleep(1)
        front = user32.GetForegroundWindow()  # whatever you are using
        check("the stand-in is not the window in front", front != hwnd, front)

        waited = await wait_for_press(notes, 0, 110)
        check("a background window is pressed within the interval (camera left and back)", waited is not None, keys_seen(notes))
        await asyncio.sleep(1)
        check("it is no longer see-through afterwards", user32.GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_LAYERED == 0)
        check("the stand-in is not left in front", user32.GetForegroundWindow() != hwnd)
        note_front(front)
        seen = keys_seen(notes)
        check("every key that went down came up", seen.count("down Left") == seen.count("up Left") and seen.count("down Right") == seen.count("up Right"), seen)

        # Minimized, as Performance Mode leaves windows: restored to be pressed, then minimized again
        user32.ShowWindow(hwnd, SW_MINIMIZE)
        await asyncio.sleep(1)
        front = user32.GetForegroundWindow()
        count = len(keys_seen(notes))
        waited = await wait_for_press(notes, count, 110)
        check("a minimized window is pressed too", waited is not None, keys_seen(notes)[count:])
        await asyncio.sleep(1)
        check("and is minimized again afterwards", user32.IsIconic(hwnd) != 0)
        check("and is no longer see-through", user32.GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_LAYERED == 0)
        check("the stand-in is not left in front", user32.GetForegroundWindow() != hwnd)
        note_front(front)
        check("the log says what was pressed", "Anti-AFK pressed 1 Roblox window(s)" in log())
    finally:
        window.kill()


run(main)
