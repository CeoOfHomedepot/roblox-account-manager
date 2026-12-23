# seed: team General.HideUsernames=true
"""Nexus:Notify while usernames are hidden: a script usually puts the player's name in its text."""
import asyncio, os

from lib import *


async def main():
    gamma, = await clients("gamma")
    r = await gamma.req("Notify", Text="Gamma found an egg, beta saw it\u2028alpha crashed\u2029now")
    text = ""
    for _ in range(40):
        try:
            text = open(os.path.join(DIR, "test_discord.txt"), encoding="latin-1").read()
            break
        except OSError:
            await asyncio.sleep(0.25)
    check("it is sent", r["Discord"] and "found an egg" in text, text)
    check("no username is in it", not any(name in text.lower() for name in ("gamma", "beta", "alpha")), text)
    check("it stays on one line", "\u2028".encode().decode("latin-1") not in text and "\u2029".encode().decode("latin-1") not in text and "\\u202" not in text, text)


run(main)
