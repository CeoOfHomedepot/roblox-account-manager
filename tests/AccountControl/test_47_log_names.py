# seed: team SaveOutput=true
# page: Output
"""Each line a script logs says which account it came from, in the Output tab and in the saved file."""
import asyncio, glob, os

from lib import *


def saved():
    return "".join(open(each, encoding="utf-8", errors="replace").read() for each in glob.glob(os.path.join(DIR, "Output", "*.txt")))


async def main():
    alpha, gamma = await clients("alpha", "gamma")
    await alpha.send("Log", Content="same words")
    await gamma.send("Log", Content="same words")
    await gamma.send("Log", Content="careful", Kind="Warning")
    await alpha.send("Log", Content="first\nsecond")
    await gamma.req("Error", Text="broken")
    await asyncio.sleep(1.5)
    seen = "\n".join(await window("names")) + "\n"
    for line in ("alpha: same words", "gamma: same words", "gamma: careful", "alpha: first"):
        check(f"shown: {line}", line in seen, seen[-1500:])
        check(f"saved: {line}", line in saved(), saved()[-1500:])
    check("an error has the name once", "gamma: broken" in seen and "gamma: gamma" not in seen + saved(), seen[-1500:])


run(main)
