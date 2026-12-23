# seed: team
# second: crowd
# launch: 1
"""The real Nexus.lua on a PC that joined: what its tests expect of one PC holds when the team is kept on another."""
import asyncio, subprocess, sys

from lib import *

HERE = os.path.dirname(os.path.abspath(__file__))
RUNNER = os.path.join(HERE, "LuaRunner", "bin", "Debug", "net10.0", "LuaRunner.exe")


async def connected():
    return (await team("state")).split()[2] == "1" and (await team("state", second=True)).split()[1] == "True"


async def main():
    await team("main")
    joining = asyncio.create_task(team("join", await team("code"), second=True))
    while await team("allow", "yes") == "nobody":
        await asyncio.sleep(0.2)
    check("it joins", await joining == "joined")
    check("they are connected", await until(connected, 15) is not None)
    await asyncio.sleep(1)
    for name in sys.argv[1:] or ("test_shared", "test_talking", "test_jobs"):
        done = await asyncio.create_subprocess_exec(RUNNER, os.path.join(HERE, "..", "..", "RBX Alt Manager", "Nexus", "Nexus.lua"), os.path.join(HERE, "lua", "roblox.lua"),
                                                    os.path.join(HERE, "lua", name + ".lua"), str(SECOND_PORT), KEY, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        said = (await done.communicate())[0].decode(errors="replace")
        check(name, done.returncode == 0, "\n".join(line for line in said.splitlines() if "  ok " not in line)[-1500:])


run(main)
