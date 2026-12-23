# seed: team
"""Nexus:Screenshot: an account gets a picture of its own window (covered or minimized too), nobody else's, and the window
is left as it was."""
import asyncio, base64, ctypes, io, os, subprocess, sys

from PIL import Image

from lib import *

user32 = ctypes.windll.user32
QUARTERS = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0)]


def picture(reply):
    return Image.open(io.BytesIO(base64.b64decode(reply["Data"])))


def right_colours(image):
    w, h = image.size
    got = [image.convert("RGB").getpixel((int(w * x), int(h * y))) for y in (.1, .9) for x in (.1, .9)]
    return all(abs(a - b) < 12 for g, q in zip(got, QUARTERS) for a, b in zip(g, q)), got


class Placement(ctypes.Structure):
    _fields_ = [("length", ctypes.c_uint), ("flags", ctypes.c_uint), ("show", ctypes.c_uint), ("rest", ctypes.c_long * 8)]


def placement(hwnd):
    p = Placement(ctypes.sizeof(Placement))
    user32.GetWindowPlacement(hwnd, ctypes.byref(p))
    return p.flags, p.show, list(p.rest)


def stand_in(*args):
    made = subprocess.Popen([sys.executable, os.path.join(os.path.dirname(__file__), "fake_window.py"), *args], stdout=subprocess.PIPE, text=True)
    return made, int(made.stdout.readline())


async def main():
    listed = os.environ["RAM_TEST_WINDOWS"]
    if os.path.exists(listed):
        os.remove(listed)

    gamma, alpha = await clients("gamma", "alpha")  # gamma takes no part in working together: it may still take its own picture

    r = await gamma.req("Screenshot")
    check("without a window it says so", not r["Ok"] and "window" in r["Error"], r)

    window, hwnd = stand_in()
    try:
        open(listed, "w").write(f"gamma {hwnd}\n")
        await asyncio.sleep(1)
        front = user32.GetForegroundWindow()

        r = await gamma.req("Screenshot")
        check("an open window gives a picture", r["Ok"], r.get("Error"))
        image = picture(r)
        check("a jpeg, scaled to 1280 on its longest side", (image.format, image.size, r["MediaType"], r["Width"], r["Height"]) == ("JPEG", (1280, 720), "image/jpeg", 1280, 720), (image.format, image.size, r["Width"]))
        check("of the whole inside of the window", *right_colours(image))
        check("no one else got it", not any("Data" in m for m in alpha.inbox))

        r = await gamma.req("Screenshot", Format="png", MaxSize="3000")
        image = picture(r)
        check("png at full size", (image.format, image.size) == ("PNG", (1600, 900)), (image.format, image.size))
        r = await gamma.req("Screenshot", MaxSize="1", Quality="-5")
        check("sizes out of range are brought into it", r["Ok"] and r["Width"] == 64, r.get("Width"))
        r = await gamma.req("Screenshot", MaxSize="nan", Quality="hello")
        check("and nonsense gives the usual size", r["Ok"] and r["Width"] == 1280, r.get("Width"))
        r = await gamma.req("Screenshot", Format="gif")
        check("an unknown format is refused", not r["Ok"] and "Format" in r["Error"], r)
        r = await alpha.req("Screenshot", Account="gamma")
        check("an account cannot take another's", not r["Ok"] and "Data" not in r, r)

        user32.SetWindowPos(hwnd, 1, 0, 0, 0, 0, 0x13)  # to the bottom: covered by whatever is open
        await asyncio.sleep(0.3)
        check("a covered window is still in full", *right_colours(picture(await gamma.req("Screenshot"))))

        for name, first in (("a minimized window", 4), ("a minimized window that was maximized", 3)):
            user32.ShowWindow(hwnd, first)
            await asyncio.sleep(0.5)
            user32.ShowWindow(hwnd, 6)
            await asyncio.sleep(1)
            before, front = placement(hwnd), user32.GetForegroundWindow()
            r = await gamma.req("Screenshot", timeout=15)
            check(f"{name} gives a picture", r["Ok"], r.get("Error"))
            if r["Ok"]:
                check("  with the game in it", *right_colours(picture(r)))
            await asyncio.sleep(0.5)
            check("  and is minimized again, just as it was", user32.IsIconic(hwnd) != 0 and placement(hwnd) == before, (before, placement(hwnd)))
            check("  without coming to the front", user32.GetForegroundWindow() != hwnd)

        ids = [await gamma.ask("Screenshot") for _ in range(5)]
        await asyncio.sleep(4)
        replies = [gamma.answer(i) for i in ids]
        check("asking five times at once: every one is answered, the extra ones refused", all(replies) and replies[0]["Ok"] and any(not x["Ok"] and "already" in x["Error"] for x in replies), [(x or {}).get("Error") for x in replies])
        good = 0
        for _ in range(10):
            good += (await gamma.req("Screenshot"))["Ok"]
        check("ten in a row all work", good == 10, good)

        # Frozen, a moment ago (Windows itself only notices after 5 seconds): no picture, but nobody else is held up by it
        ntdll, handle = ctypes.windll.ntdll, ctypes.windll.kernel32.OpenProcess(0x0800, False, window.pid)
        other, other_hwnd = stand_in("blank")
        try:
            open(listed, "w").write(f"gamma {hwnd}\nalpha {other_hwnd}\n")
            await asyncio.sleep(1)
            ntdll.NtSuspendProcess(handle)
            r = await gamma.req("Screenshot", timeout=5)
            check("a window that has just frozen gives a reason", not r["Ok"] and "not responding" in r["Error"], r.get("Error"))
            r = await alpha.req("Screenshot", timeout=5)
            check("and another account's still works", r["Ok"], r.get("Error"))
            ntdll.NtResumeProcess(handle)

            # A window that stays one colour is open for 3 seconds: long enough to move it meanwhile, as a window layout does
            user32.ShowWindow(other_hwnd, 6)
            await asyncio.sleep(0.5)
            asked = await alpha.ask("Screenshot")
            await asyncio.sleep(1.2)
            check("a minimized window is open while its picture is taken", user32.IsIconic(other_hwnd) == 0)
            user32.SetWindowPos(other_hwnd, 0, 300, 200, 700, 500, 0x14)
            await asyncio.sleep(3.5)
            r = alpha.answer(asked)
            check("a blank screen gives a blank picture after a while", r is not None and r["Ok"], (r or {}).get("Error"))
            flags, show, rest = placement(other_hwnd)
            check("a window moved meanwhile is minimized but keeps its new size", user32.IsIconic(other_hwnd) != 0 and (rest[6] - rest[4], rest[7] - rest[5]) == (700, 500), rest)
        finally:
            ntdll.NtResumeProcess(handle)
            other.kill()
            other.wait()
    finally:
        window.kill()
        window.wait()

    await asyncio.sleep(0.3)
    r = await gamma.req("Screenshot")
    check("a window that closed gives a reason", not r["Ok"] and "not open" in r["Error"], r)


run(main)
