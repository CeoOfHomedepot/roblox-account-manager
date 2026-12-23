# seed: team
"""What a script's notification becomes in Discord."""
import asyncio, os

from lib import *


def sent():
    try:
        return open(os.path.join(DIR, "test_discord.txt"), encoding="latin-1").read()
    except OSError:
        return ""


async def main():
    gamma, = await clients("gamma")
    r = await gamma.req("Notify", Text="Found a *rare* item @everyone\nsecond line")
    for _ in range(40):
        if sent(): break
        await asyncio.sleep(0.25)
    check("it says who it is from", r["Discord"] and "**gamma**" in sent(), sent())
    check("nothing in it is formatting, a mention or a second line", "\\\\*rare\\\\*" in sent() and "\\\\@everyone second line" in sent() and '"parse":[]' in sent(), sent())


run(main)
