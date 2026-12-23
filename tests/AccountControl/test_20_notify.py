# seed: team AllowScriptNotifications=false
"""Notifications from scripts turned off by the user."""
import asyncio, os

from lib import *


async def main():
    gamma, = await clients("gamma")
    r = await gamma.req("Notify", Text="hello")
    check("turned off: refused, with the reason", r["Ok"] is False and "turned off" in r["Error"], r)
    await asyncio.sleep(1)
    check("and nothing was sent", not os.path.exists(os.path.join(DIR, "test_discord.txt")))


run(main)
