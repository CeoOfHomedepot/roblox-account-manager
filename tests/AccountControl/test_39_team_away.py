# seed: team LockGraceSeconds=20
# second: member
# phases: 2
# launch: 1
"""A team of two PCs after a restart of both, and when the other PC dies in the middle."""
import asyncio
import subprocess

from lib import *


async def second(name, user_id):
    return await Client(name, port=SECOND_PORT, user_id=user_id).open()


async def connected():
    return (await team("state")).split()[2] == "1" and (await team("state", second=True)).split()[1] == "True"


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    if PHASE == 1:
        await team("main")
        joining = asyncio.create_task(team("join", await team("code"), second=True))
        while await team("allow", "yes") == "nobody":
            await asyncio.sleep(0.2)
        check("it joins", await joining == "joined")
    check("they are connected" + (" again by themselves" if PHASE == 2 else ""), await until(connected, 25) is not None, await team("state", second=True))
    await asyncio.sleep(0.5)
    may, sue = await second("may", 501), await second("sue", 502)
    await asyncio.sleep(1.5)

    held = await shared(alpha)
    if PHASE == 1:
        check("both can be locked", (await alpha.req("Hive.Claim", Account="sue"))["Ok"] and (await may.req("Hive.Claim", Account="epsilon"))["Ok"])
        await asyncio.sleep(1)
        return

    check("the locks of both PCs are picked up after a restart", held.get("sue") == "alpha" and held.get("epsilon") == "may", held)
    await asyncio.sleep(3)
    held = await shared(alpha)
    check("and stay, as their owners are back", held.get("sue") == "alpha" and held.get("epsilon") == "may", held)
    await epsilon.req("Hive.Channel.Join", Channel="c")

    # a scripts asks and waits, and then the other PC dies
    waiting = await alpha.ask("Hive.Ask", To="may", Name="Where", Data="1", Seconds="60")
    await asyncio.sleep(0.5)
    subprocess.run(["powershell", "-NoProfile", "-Command", f"Stop-Process -Force -Id (Get-NetTCPConnection -LocalPort {SECOND_PORT} -State Listen)[0].OwningProcess"], check=True)
    await asyncio.sleep(1.5)
    r = alpha.answer(waiting)
    check("who waited for an answer from there is told", r is not None and r["Ok"] is False, r)
    listed = {a["Name"]: a for a in (await alpha.req("Hive.Accounts"))["Accounts"]}
    check("its accounts are there, not connected and not free", listed["sue"]["Online"] is False and listed["may"]["Online"] is False and listed["sue"]["Free"] is False, listed)
    check("the lock its account held stays for the time to come back", listed["epsilon"]["LockedBy"] == "may")
    r = await alpha.req("Hive.Launch", Account="sue", PlaceId="9", timeout=15)
    check("launching one there says why it does not work", r["Ok"] is False and "not connected" in r["Error"], r)
    await alpha.req("Hive.Release", Account="sue")
    await asyncio.sleep(2.5)
    r = await alpha.req("Hive.Claim", Account="sue")
    check("and so does locking one", r["Ok"] is False and "not connected" in r["Error"], r)
    check("the lock of the one that does not come back ends", await until(lambda: free(alpha, "epsilon"), 28) is not None)
    check("everything here goes on", (await alpha.req("Hive.Claim", Account="epsilon"))["Ok"])


async def free(client, name):
    return (await shared(client)).get(name) == ""


run(main)
