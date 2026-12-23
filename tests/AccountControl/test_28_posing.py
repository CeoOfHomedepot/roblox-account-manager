# seed: team
"""Every client has the same key. A script can still not pass its account off as another one: Windows tells which program
a connection came from, and the manager knows which account it started that Roblox for."""
import asyncio, subprocess, sys

from lib import *


class Roblox:
    def __init__(self, tracker):
        self.it = subprocess.Popen([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "posing.py"), "game", "-t", "x", "-b", TRACKER + tracker], stdin=-1, stdout=-1, text=True)

    async def do(self, what):
        self.it.stdin.write(what + "\n")
        self.it.stdin.flush()
        return (await asyncio.wait_for(asyncio.to_thread(self.it.stdout.readline), 20)).strip()


async def alive(client):
    return client.ws is not None and client.ws.state.name == "OPEN" and (await client.req("Hive.Accounts", timeout=3)).get("Error") != "NO ANSWER"


async def main():
    beta, gamma = Roblox("001"), Roblox("003")
    try:
        check("an account's own Roblox gets in as that account", await beta.do("open beta") == "open")
        check("another account's Roblox does not get in as it", await gamma.do("open beta") == "refused")
        check("nor as one that is not connected", await gamma.do("open alpha") == "refused")
        check("the output says whose it was", "came from gamma's Roblox" in log(), log()[-600:])
        check("the real one noticed nothing", await beta.do("req Hive.Accounts") == "yes")

        stranger = Client("beta")
        try:
            await stranger.open()
            await asyncio.sleep(0.5)
        except websockets.ConnectionClosed:
            pass
        check("a program that cannot be told does not take the place of the real one", stranger.ws.state.name != "OPEN")
        check("which is still there", await beta.do("req Hive.Accounts") == "yes")
        check("the real one can connect again itself", await beta.do("open beta") == "open" and await beta.do("req Hive.Accounts") == "yes")

        check("and gamma's gets in as gamma", await gamma.do("open gamma") == "open")
        await beta.do("close")
        await asyncio.sleep(0.3)
        (first,) = await clients("beta")
        check("from elsewhere it works as before, while its own Roblox is not connected", await alive(first))
        (second,) = await clients("beta")
        check("and there the newer one still takes the older one's place", await alive(second) and not await alive(first))
    finally:
        beta.it.kill(), gamma.it.kill()


run(main)
