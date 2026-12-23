# seed: team
# second: member
"""The real Nexus.lua on the PC that joined, also while the main PC is started again (lua/team_member.lua)."""
import asyncio, os

from lib import *

HERE = os.path.dirname(os.path.abspath(__file__))


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    joining = asyncio.create_task(team("join", await team("code"), second=True))
    while await team("allow", "yes") == "nobody":
        await asyncio.sleep(0.2)
    await joining
    may = await Client("may", port=SECOND_PORT, user_id=501).open()
    await asyncio.sleep(2)

    script = await asyncio.create_subprocess_exec(
        os.path.join(HERE, "LuaRunner", "bin", "Debug", "net10.0", "LuaRunner.exe"), os.path.join(HERE, "..", "..", "RBX Alt Manager", "Nexus", "Nexus.lua"),
        os.path.join(HERE, "lua", "roblox.lua"), os.path.join(HERE, "lua", "team_member.lua"), str(SECOND_PORT), KEY, stdout=-1, stderr=-2)
    output = asyncio.create_task(script.communicate())

    async def value(name, wanted):
        return wanted in str((await alpha.req("Hive.Shared.Get", Key=name)).get("Value"))

    await until(lambda: value("Hello", "x"), 15)
    await alpha.req("Hive.Shared.Set", Key="Gold", Value="1")
    await alpha.req("Hive.Barrier", Name="door", Count="2", Seconds="20", timeout=20)
    await until(lambda: value("Now", "restart"), 15)
    await team("stop")
    await team("start")
    alpha = (await clients("alpha"))[0]
    await asyncio.sleep(8)
    await alpha.req("Hive.Shared.Set", Key="Gold", Value="2")
    try:
        said = (await asyncio.wait_for(output, 60))[0].decode(errors="replace")
    except asyncio.TimeoutError:
        script.kill()
        said = "it never came to its end"
    print("\n".join("      " + each for each in said.splitlines()))
    check("all of it went well there", script.returncode == 0, said[-300:])


run(main)
