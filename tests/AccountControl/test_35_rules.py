# seed: team StatRules=1
# launch: 1
# page: Stats
"""Rules: when they act, that they act once, for whom, what they do, and a damaged file."""
import asyncio
import json

from lib import *


def log():
    text = ""
    for folder, _, files in os.walk(DIR):
        for name in files:
            if name.endswith(".log") or name == "log.txt":
                text += open(os.path.join(folder, name), encoding="utf-8", errors="replace").read()
    return text


async def stat(client, **figures):
    return await client.req("Stats", Stats=json.dumps(figures))


def ran(client):
    return [m for m in client.inbox if m.startswith("execute ")]


async def main():
    alpha, beta = await clients("alpha", "beta")
    discord = os.environ["RAM_TEST_DISCORD"]
    await stat(alpha, Gold=5, State="farming", Level=1)
    await stat(beta, Gold=5, State="farming")
    await asyncio.sleep(3)
    check("nothing happens while no rule applies", not ran(alpha) and not ran(beta) and "TEST launch of" not in log())

    await stat(alpha, Gold=1500, State="Stuck")
    await stat(beta, Gold=1500, State="stuck")
    await asyncio.sleep(3)
    check("a figure above a number runs the saved script", len(ran(alpha)) == 1 and "from the rule" in ran(alpha)[0], alpha.inbox[-3:])
    check("on the account the rule is for, not on others", not ran(beta), beta.inbox[-3:])
    await asyncio.sleep(3)  # its Roblox is closed first
    check("a text launches it again, where its Place ID says", log().count("TEST launch of beta into 5") == 1 and "TEST launch of alpha" not in log(), log()[-1500:])

    await stat(alpha, Gold=1600)
    await asyncio.sleep(2.5)
    await stat(alpha, Gold=3)
    await asyncio.sleep(2.5)
    await stat(alpha, Gold=1700)
    await asyncio.sleep(3)
    check("it acts once, and at most once a minute", len(ran(alpha)) == 1, ran(alpha))
    await stat(alpha, Gold=None)
    await asyncio.sleep(2.5)
    await stat(alpha, Gold=1800)
    await asyncio.sleep(2.5)
    check("also when the figure was gone for a moment", len(ran(alpha)) == 1, ran(alpha))
    names = "\n".join(await window("names"))
    check("the Stats tab has the rules", "Rules" in names, names[-800:])
    kept = "\n".join(await window("rules"))
    check("the window lists the four that are whole, not the broken ones", kept.count("|When ") >= 4 and "is above 1,000, run Sell" in kept.replace(".", ",") and "Delete" in kept, kept[-2500:])


run(main)
