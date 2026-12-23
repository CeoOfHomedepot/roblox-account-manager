# seed: team StatRules=launching SaveOutput=true
# launch: 1
# minute: 2000
"""Rules that launch again, together with everything else that launches: another rule, other accounts, and the account that holds this one."""
import asyncio
import json
import shutil
import subprocess
import time

from lib import *

FAKE = os.path.join(DIR, "..", "fake35c", "RobloxPlayerBeta.exe")


async def stat(client, **figures):
    return await client.req("Stats", Stats=json.dumps(figures))


def launches(name):
    return [line.split(f"launch of {name} ")[1].strip() for line in log().splitlines() if f"TEST launch of {name} " in line]


def output():
    folder = os.path.join(DIR, "Output")
    return "".join(open(os.path.join(folder, each), encoding="utf-8").read() for each in os.listdir(folder)) if os.path.isdir(folder) else ""


async def main():
    os.makedirs(os.path.dirname(FAKE), exist_ok=True)
    shutil.copy(os.environ["ComSpec"], FAKE)
    # cmd.exe under Roblox's name, with an account's launch id the way Roblox carries it
    games = {name: subprocess.Popen([FAKE, "/c", f"ping -n 120 127.0.0.1 >nul & rem +browsertrackerid:{TRACKER}00{number}+"], creationflags=0x08000000) for name, number in (("beta", 1), ("gamma", 3))}

    try:
        alpha, beta, gamma = await clients("alpha", "beta", "gamma")

        # Two rules at once are one launch, and two accounts at once go one after the other
        await asyncio.gather(stat(gamma, Mood="bad", Gold=1), stat(beta, Mood="bad"))
        closed = {}
        end = time.time() + 8
        while time.time() < end:
            for name, game in games.items():
                if name not in closed and game.poll() is not None:
                    closed[name] = time.time()
            await asyncio.sleep(0.05)
        check("two rules that apply at once launch it once", launches("gamma") == ["into 5"], launches("gamma"))
        check("the other one is launched as well", launches("beta") == ["into 5"], launches("beta"))
        check("both were closed first, and the second only when the first was launched", len(closed) == 2 and abs(closed["beta"] - closed["gamma"]) > 1.2, closed)
        await beta.close()
        await asyncio.sleep(1)

        # What it showed before is still there when it connects, until its script says something
        await stat(gamma, Mood="good", Gold=50)
        await asyncio.sleep(9)
        await stat(gamma, Mood="bad")
        await gamma.close()
        await asyncio.sleep(3)
        gamma, = await clients("gamma")
        await asyncio.sleep(3)
        check("a figure from before it connected does not launch it", len(launches("gamma")) == 1, launches("gamma"))
        await stat(gamma, Mood="bad")
        await asyncio.sleep(5)
        check("the same figure said again does", len(launches("gamma")) == 2, launches("gamma"))

        # An account that is held goes back to where its owner launched it
        check("alpha summons beta", (await alpha.req("Hive.Summon", Account="beta", PlaceId="77")).get("Ok"))
        beta, = await clients("beta")
        await stat(beta, Mood="good")
        await asyncio.sleep(2.5)
        await stat(beta, Mood="bad")
        await asyncio.sleep(5)
        check("a held account goes back to its owner's game", launches("beta")[1:] == ["into 77", "into 77"], launches("beta"))
        check("and is still its owner's", (await shared(alpha))["beta"] == "alpha")

        # Freed while the rule closes it, which takes a second and a half: it stays closed
        await alpha.req("Hive.Summon", Account="epsilon", PlaceId="78")
        epsilon, = await clients("epsilon")
        await stat(epsilon, Mood="bad")
        await until(lambda: asyncio.sleep(0, "epsilon: Mood is bad" in output()), 4, 0.05)
        await alpha.req("Hive.Release", Account="epsilon")
        await asyncio.sleep(4)
        check("one that is freed meanwhile is not launched", launches("epsilon") == ["into 78"], launches("epsilon"))
    finally:
        for game in games.values():
            if game.poll() is None:
                game.kill()


run(main)
