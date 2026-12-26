# seed: team Damaged=1
# script: test_53_unreadable_list.lua
"""A list of accounts that cannot be read is kept beside the new one: the next save (here an account is added) writes over it."""
import asyncio, os

from lib import *

PATH = os.path.join(DIR, "AccountControlData.json")


async def main():
    await until(lambda: asyncio.sleep(0, script_done()), 15)
    check("the app started with it, and an account can be added", "added" in script_output(), script_output())
    check("the log says that it could not be read", "could not be read" in log(), log()[-600:])
    kept = open(PATH + ".unreadable").read() if os.path.exists(PATH + ".unreadable") else None
    check("the damaged list is kept", kept == '[{"Username":"alpha","AutoExe', kept)
    check("and the new one is whole", [each["Username"] for each in json.load(open(PATH, encoding="utf-8"))] == ["alpha"])


run(main)
