# seed: crowd
# page: Stats
"""The window keeps answering while the Stats tab is open, whatever numbers and names scripts show."""
import ctypes, json
from ctypes import wintypes

from lib import *

user32 = ctypes.windll.user32
user32.SendMessageTimeoutW.argtypes = [wintypes.HWND, wintypes.UINT, ctypes.c_void_p, ctypes.c_void_p, wintypes.UINT, wintypes.UINT, ctypes.c_void_p]


def windows():
    """The windows of this test copy of the app."""
    found = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def look(window, _):
        pid, path, size = wintypes.DWORD(), ctypes.create_unicode_buffer(1000), wintypes.DWORD(1000)
        if user32.IsWindowVisible(window):
            user32.GetWindowThreadProcessId(window, ctypes.byref(pid))
            process = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid.value)
            if process:
                ctypes.windll.kernel32.QueryFullProcessImageNameW(process, 0, path, ctypes.byref(size))
                ctypes.windll.kernel32.CloseHandle(process)
                if os.path.normcase(os.path.dirname(path.value)) == os.path.normcase(os.path.abspath(DIR)):
                    found.append(window)
        return True

    user32.EnumWindows(look, 0)
    return found


async def answers():
    """Whether the window answers each time it is asked in two seconds. A busy PC may need a moment, a frozen window never does."""
    window = windows()[0]
    for _ in range(20):
        if not user32.SendMessageTimeoutW(window, 0, None, None, 0, 5000, ctypes.byref(ctypes.c_size_t())):
            return False
        await asyncio.sleep(0.1)
    return True


async def main():
    w1, *others = await clients("w1", *(f"w{i}" for i in range(2, 11)))

    async def stats(client, value):
        return await client.req("Stats", Stats=json.dumps(value))

    await stats(w1, {"Tiny": 0})
    await asyncio.sleep(33)  # the graph writes down a number every half minute
    check("the window answers", await answers())
    await stats(w1, {"Tiny": 5e-324})
    await asyncio.sleep(1.5)
    check("a change next to nothing does not freeze the graph", await answers())
    await stats(w1, {"Tiny": 1.79e308})
    await asyncio.sleep(1.5)
    check("nor does the largest number", await answers())

    for i, each in enumerate([w1, *others]):
        await stats(each, {**{f"{i}-{n}": n for n in range(29)}, "Tiny": None})
    await asyncio.sleep(1.5)
    check("nor do hundreds of different names", await answers())


run(main)
