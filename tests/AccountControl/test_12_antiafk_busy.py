# seed: team General.AntiAfk=true General.AntiAfkMinutes=1 General.AntiAfkLastResortMinutes=2
"""Anti-AFK while the PC is in use non-stop (here: a mouse "move" of 0 pixels every half second, which moves nothing): a
background window is still pressed once it gets close to being kicked (2 minutes in this test instead of 17)."""
import asyncio, ctypes, os, subprocess, sys

from lib import *

user32 = ctypes.windll.user32


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long), ("mouseData", ctypes.c_ulong), ("dwFlags", ctypes.c_ulong),
                ("time", ctypes.c_ulong), ("dwExtraInfo", ctypes.c_void_p)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_ulong), ("mi", MOUSEINPUT)]


def busy():
    """Counts as using the mouse, without moving it."""
    event = INPUT(0, MOUSEINPUT(0, 0, 0, 0x1, 0, None))  # INPUT_MOUSE, MOUSEEVENTF_MOVE by 0
    user32.SendInput(1, ctypes.byref(event), ctypes.sizeof(INPUT))


async def main():
    notes = os.path.join(DIR, "fake_roblox.txt")
    if os.path.exists(notes):
        os.remove(notes)
    window = subprocess.Popen([sys.executable, os.path.join(os.path.dirname(__file__), "fake_roblox.py"), notes])
    try:
        def seen():
            try:
                return [line.split(" ", 1)[1] for line in open(notes).read().splitlines()]
            except OSError:
                return []

        await until(lambda: asyncio.sleep(0, any(n.startswith("ready") for n in seen())), 10)
        hwnd = int([n for n in seen() if n.startswith("ready")][0].split()[1])
        if user32.GetForegroundWindow() == hwnd:
            user32.ShowWindow(hwnd, 7)
            await asyncio.sleep(0.5)
            user32.ShowWindow(hwnd, 4)

        start = time.time()
        pressed_at = None
        while time.time() - start < 200:
            busy()
            if "down Left" in seen() and "up Right" in seen():
                pressed_at = time.time() - start
                break
            await asyncio.sleep(0.5)

        check("with the mouse in use non-stop, the window is not pressed at the normal interval", pressed_at is None or pressed_at > 90, pressed_at)
        check("but it is pressed once it is close to being kicked", pressed_at is not None, [l for l in log().splitlines() if "Anti-AFK" in l][-3:])
        check("the log says why", "while the keyboard or mouse is in use" in log(), [l for l in log().splitlines() if "Anti-AFK" in l][-3:])
        # The key-up is seen a moment before the app gives the front back, so it gets a second to do that
        for _ in range(20):
            if user32.GetForegroundWindow() != hwnd:
                break
            await asyncio.sleep(0.05)
        check("it is not left in front", user32.GetForegroundWindow() != hwnd, [l for l in log().splitlines() if "Anti-AFK" in l][-3:])
    finally:
        window.kill()


run(main)
