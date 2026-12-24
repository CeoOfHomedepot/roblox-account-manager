# seed: team
# page: Scripts
"""Scripts opens on "In this app"."""
import asyncio

from lib import *


async def main():
    names = await window("names")
    check("In this app is what Scripts opens on", any("|AppScriptBox|" in line for line in names) and not any("|ScriptBox|" in line for line in names), names[-40:])


asyncio.run(main())
finish()
