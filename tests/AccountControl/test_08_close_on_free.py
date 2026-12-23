# seed: team
"""A freed account's Roblox is closed, and only that one. Uses stand-in processes named like Roblox."""
import asyncio, os, shutil, subprocess

from lib import *

FAKE = os.path.join(DIR, "..", "fake", "RobloxPlayerBeta.exe")


def stand_in(tracker):
    # cmd.exe under Roblox's name, idling, with the launch id on its command line the way Roblox carries it
    return subprocess.Popen([FAKE, "/c", f"ping -n 120 127.0.0.1 >nul & rem +browsertrackerid:{tracker}+"], creationflags=0x08000000)


def roblox_count():
    out = subprocess.run(["tasklist", "/fi", "imagename eq RobloxPlayerBeta.exe", "/fo", "csv", "/nh"], capture_output=True, text=True).stdout
    return sum("RobloxPlayerBeta" in line for line in out.splitlines())


async def main():
    os.makedirs(os.path.dirname(FAKE), exist_ok=True)
    shutil.copy(os.environ["ComSpec"], FAKE)

    beta, epsilon, other = stand_in(TRACKER + "001"), stand_in(TRACKER + "002"), stand_in(TRACKER + "777")
    await asyncio.sleep(1)
    before = roblox_count()

    try:
        alpha, delta = await clients("alpha", "delta")

        check("alpha locks beta", (await alpha.req("Hive.Claim", Account="beta")).get("Ok"))
        await asyncio.sleep(3)
        check("while it is locked its Roblox stays open", beta.poll() is None)
        check("alpha releases it", (await alpha.req("Hive.Release", Account="beta")).get("Ok"))
        await asyncio.sleep(3)
        check("its Roblox is closed", beta.poll() is not None)
        check("the other accounts' Roblox is not", epsilon.poll() is None and other.poll() is None)

        check("delta locks epsilon for 2 seconds", (await delta.req("Hive.Claim", Account="epsilon", Seconds="2")).get("Ok"))
        await asyncio.sleep(7)
        check("when the time runs out its Roblox is closed too", epsilon.poll() is not None)
        check("a Roblox that belongs to no account here is never touched", other.poll() is None)
        check("and no other Roblox on this PC was closed", roblox_count() == before - 2, (before, roblox_count()))
    finally:
        for each in (beta, epsilon, other):
            if each.poll() is None:
                each.kill()


run(main)
