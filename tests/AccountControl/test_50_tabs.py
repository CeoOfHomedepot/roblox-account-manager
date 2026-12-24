# seed: team
# page: Auto Execute
"""The tabs of Account Control: few of them, with every place a script can run under Scripts, and "-tab" still finds those."""
import asyncio

from lib import *


async def tabs():
    return [line.split("|", 2)[1] for line in await window("names") if line.startswith("ControlType.TabItem|")]


async def main():
    check("-tab Auto Execute opens it, within Scripts", any("|AutoExecBox|" in line for line in await window("names")))

    inside = ["AppScriptsTab", "ExecutorTab", "AutoExecuteTab"]
    seen = await tabs()
    check("six tabs, and three parts in Scripts", [each for each in seen if each not in inside] == ["ControlTab", "ScriptsTab", "OutputTab", "TeamworkTab", "StatsTab", "SettingsTab"] and [each for each in seen if each in inside] == inside, seen)

    for part, box in (("ExecutorTab", "ScriptBox"), ("AppScriptsTab", "AppScriptBox"), ("AutoExecuteTab", "AutoExecBox")):
        await window("open", part)
        check(f"{part} shows its own box", any(f"|{box}|" in line for line in await window("names")))

    await window("open", "OutputTab")
    await window("open", "ScriptsTab")
    check("Scripts comes back to the part that was open", any("|AutoExecBox|" in line for line in await window("names")))

    await window("open", "SettingsTab")
    names = "\n".join(await window("names"))
    check("Get Nexus.lua and the documentation are in Settings", "Get Nexus.lua" in names and "Documentation" in names)
    check("nothing went wrong", "Unhandled error" not in log())


asyncio.run(main())
finish()
