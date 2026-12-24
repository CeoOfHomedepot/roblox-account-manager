# seed: team SaveOutput=true General.HideUsernames=true
# page: Output
"""While usernames are hidden, the name before a logged line is hidden as well, on screen and in the saved file."""
import asyncio, glob, os

from lib import *


def saved():
    return "".join(open(each, encoding="utf-8", errors="replace").read() for each in glob.glob(os.path.join(DIR, "Output", "*.txt")))


async def main():
    for each in glob.glob(os.path.join(DIR, "Output", "*.txt")): os.remove(each)  # of the test before this one, which hides nothing
    alpha, gamma = await clients("alpha", "gamma")
    await alpha.send("Log", Content="same words")
    await gamma.send("Log", Content="same words")
    await gamma.send("Log", Content="careful", Kind="Warning")
    await alpha.send("Log", Content="first\nsecond")
    await gamma.req("Error", Text="broken")
    await asyncio.sleep(1.5)
    seen = "\n".join(await window("names")) + "\n"
    check("the lines are shown and saved", "same words" in seen and "same words" in saved(), (seen[-1500:], saved()[-1500:]))
    check("something stands before them", ": same words" in seen and ": same words" in saved(), (seen[-1500:], saved()[-1500:]))
    logged = [each for each in (seen + saved()).splitlines() if any(x in each for x in ("same words", "careful", "first", "broken"))]
    check("no username in them", logged and not any(name in each for each in logged for name in ("alpha", "gamma")), logged)


run(main)
