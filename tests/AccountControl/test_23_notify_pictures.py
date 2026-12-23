# seed: team
"""Many notifications with a picture at once: only a few pictures wait for Discord, and the others say why they went without."""
import asyncio, os, subprocess, sys

from lib import *


async def main():
    window = subprocess.Popen([sys.executable, os.path.join(os.path.dirname(__file__), "fake_window.py")], stdout=subprocess.PIPE, text=True)
    try:
        hwnd = int(window.stdout.readline())
        all = await clients(*IDS)
        open(os.environ["RAM_TEST_WINDOWS"], "w").writelines(f"{name} {hwnd}\n" for name in IDS)
        await asyncio.sleep(1)

        told = []
        for _ in range(4):  # 20 of scripts can wait for Discord, more are refused
            told += await asyncio.gather(*(c.req("Notify", timeout=30, Text="look", Screenshot="true") for c in all))

        without = [r for r in told if not r.get("Screenshot")]
        check("every text is sent", len(told) == 20 and all_of(told, "Discord"), told)
        check("some with their picture, not all", 5 <= len(told) - len(without) < 20, len(without))
        check("the others say why not", all_of(without, "ScreenshotError") and "waiting to be sent" in without[0]["ScreenshotError"], without[:1])
    finally:
        window.kill()
        window.wait()


def all_of(replies, key):
    return all(r.get(key) for r in replies)


run(main)
