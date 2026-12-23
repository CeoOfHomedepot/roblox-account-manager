# seed: team-relaunch StatRules=close RelaunchDelay=3 SaveOutput=true
# launch: 1
"""A rule that closes an account's Roblox: Auto Relaunch leaves it closed, and one that can't be closed is told of."""
import glob, shutil, subprocess

from lib import *

FAKE = os.path.join(DIR, "..", "fake", "RobloxPlayerBeta.exe")


def output():
    return "".join(open(each, encoding="utf-8", errors="replace").read() for each in glob.glob(os.path.join(DIR, "Output", "*.txt")))


async def main():
    os.makedirs(os.path.dirname(FAKE), exist_ok=True)
    shutil.copy(os.environ["ComSpec"], FAKE)

    # cmd.exe under Roblox's name, as in test_08
    roblox = subprocess.Popen([FAKE, "/c", f"ping -n 120 127.0.0.1 >nul & rem +browsertrackerid:{TRACKER}003+"], creationflags=0x08000000)

    try:
        gamma, epsilon = await clients("gamma", "epsilon")
        before = log().count("TEST launch of gamma")  # it may have been launched before it connected

        await gamma.req("Stats", Stats=json.dumps({"Level": 51}))
        await epsilon.req("Stats", Stats=json.dumps({"Level": 51}))
        await asyncio.sleep(5)
        check("its Roblox is closed", roblox.poll() is not None)
        await gamma.close()
        await asyncio.sleep(8)
        check("Auto Relaunch leaves it closed", log().count("TEST launch of gamma") == before, log()[-1500:])
        check("the output says of whom nothing could be closed", "epsilon's Roblox was not closed" in output() and "gamma's Roblox was not closed" not in output(), output())

        await gamma.open()
        await asyncio.sleep(1)
        await gamma.close()
        await asyncio.sleep(8)
        check("once it was in a game again it is relaunched as before", log().count("TEST launch of gamma") > before, log()[-1500:])
    finally:
        if roblox.poll() is None:
            roblox.kill()


run(main)
