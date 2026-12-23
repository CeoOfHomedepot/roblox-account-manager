# seed: team
# second: member
# launch: 1
"""Two PCs as one team: joining, locks, launches, messages, values and jobs across them, and what happens when one is away."""
import asyncio
import json

from lib import *


async def second(name, user_id):
    return await Client(name, port=SECOND_PORT, user_id=user_id).open()


async def back(client):
    """Connects again when the app ended the connection, as Nexus.lua does."""
    if client.ws.close_code is not None:
        client.inbox.clear()
        await client.open()


async def join():
    code = await team("code")
    joining = asyncio.create_task(team("join", code, second=True))
    for _ in range(40):
        await asyncio.sleep(0.25)
        said = await team("allow", "yes")
        if said != "nobody":
            break
    return code, said, await joining


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    check("the first becomes the main PC", await team("main") == "done")

    code = await team("code")
    wrong = ("0" if code[10] != "0" else "1").join([code[:10], code[11:]])
    check("a mistyped code is noticed", "whole code" in await team("join", wrong, second=True))

    joining = asyncio.create_task(team("join", code, second=True))
    said = "nobody"
    while said == "nobody":
        await asyncio.sleep(0.2)
        said = await team("allow", "no")
    check("one that is not allowed is not in", "not allowed" in await joining, joining.result())
    check("and its code is used up", "does not work any more" in await team("join", code, second=True))

    code, said, joined = await join()
    check("one that is allowed joins", joined == "joined" and said.startswith("True"), (said, joined))
    number = open(os.path.join(SECOND_DIR, "test_switch.txt.number")).read()
    check("both show the same number", said.split()[-1] == number and len(number) == 4, (said, number))

    async def connected():
        return (await team("state")).split()[2] == "1" and (await team("state", second=True)).split()[1] == "True"

    check("they are connected", await until(connected, 15) is not None, await team("state", second=True))
    saved = open(os.path.join(DIR, "Team.dat"), "rb").read() + open(os.path.join(SECOND_DIR, "Team.dat"), "rb").read()
    check("what they keep is encrypted", b"Key" not in saved and b"alpha" not in saved)

    may, sue, gus = await second("may", 501), await second("sue", 502), await second("gus", 503)
    twin = await second("beta", 102)
    await asyncio.sleep(1.5)

    listed = {a["Name"]: a for a in (await alpha.req("Hive.Accounts"))["Accounts"]}
    check("the accounts of both are one team, each name once", sorted(listed) == ["alpha", "beta", "delta", "epsilon", "may", "sue"], sorted(listed))
    check("and it says which PC they are on", listed["sue"]["Pc"] and not listed["beta"]["Pc"] and listed["sue"]["Online"] and listed["sue"]["Alias"] == "Suzy", listed.get("sue"))
    check("the other PC is told the same", sorted(a["Name"] for a in (await may.req("Hive.Accounts"))["Accounts"]) == sorted(listed))
    r = await twin.req("Hive.Accounts")
    check("an account that is on both counts on the main PC only", r["Ok"] is False and "another PC" in r["Error"], r)
    r = await gus.req("Hive.Claim", Account="beta")
    check("one that may not work with others may not here either", r["Ok"] is False, r)

    # locks and launches, both ways
    r = await alpha.req("Hive.Summon", Group="Laptop", PlaceId="77", JobId="server-1")
    check("the main PC's account launches one on the other PC", r["Ok"] and r["Account"] == "sue", r)
    there = open(os.path.join(SECOND_DIR, "log.txt"), encoding="utf-8", errors="replace").read()
    check("it is started there and not here", "TEST launch of sue into 77" in there and "TEST launch of sue" not in log())
    r = await may.req("Hive.Claim", Account="sue")
    check("it is locked for the other PC too", r["Ok"] is False and "alpha" in r["Error"], r)
    r = await may.req("Hive.Summon", Account="beta", PlaceId="78")
    check("the other PC's account launches one here", r["Ok"] and "TEST launch of beta into 78" in log(), r)
    r = await alpha.req("Hive.Release", Account="sue")
    check("it is freed", r["Ok"] and r["Released"] == ["sue"], r)
    r = await may.req("Hive.Summon", Account="sue", PlaceId="1", Follow="true", Wait="10", timeout=15)
    there = open(os.path.join(SECOND_DIR, "log.txt"), encoding="utf-8", errors="replace").read()
    check("one follows another of its own PC", r["Ok"] and "TEST launch of sue after user 501" in there, r)
    await sue.close()
    sue = await second("sue", 502)
    check("whoever holds it hears that it connected", await until(lambda: _has(may, "AccountConnected"), 5) is not None)
    await sue.req("Hive.Ready", Ready="true")
    check("and that it is ready", await until(lambda: _has(may, "AccountReady"), 5) is not None)

    # talking
    await alpha.req("Hive.Send", To="sue", Content="hello")
    await asyncio.sleep(0.4)
    check("a message arrives on the other PC", [m["Content"] for m in sue.messages()] == ["hello"])
    await sue.req("Hive.Channel.Join", Channel="news")
    await alpha.req("Hive.Channel.Send", Channel="news", Content="now")
    await asyncio.sleep(0.4)
    check("so does one on a channel", any(m.startswith("hive:channel ") and "now" in m for m in sue.take()))
    await may.req("Hive.Shared.Set", Key="Gold", Value="5")
    r = await epsilon.req("Hive.Shared.Get", Key="Gold")
    check("a shared value is the same on both", str(r.get("Value")) == "5", r)
    await alpha.req("Hive.Jobs.Add", Queue="q", Data=json.dumps("dig"))
    job = await sue.req("Hive.Jobs.Take", Queue="q", Wait="0")
    check("a job from one is done on the other", job.get("Data") == "dig" and (await sue.req("Hive.Jobs.Done", Job=job["Job"], Turn=job["Turn"]))["Ok"], job)
    await alpha.req("Hive.Leader.Join", Name="Farm")
    await may.req("Hive.Leader.Join", Name="Farm")
    await asyncio.sleep(0.3)
    check("they have one leader", any('"alpha"' in m for m in may.take() if m.startswith("hive:leader ")))

    # what stays on its own PC
    await sue.send("Log", Content="only on the laptop")
    await sue.req("State.Save", Name="x", Value="1")
    await asyncio.sleep(0.5)
    check("a script's lines and saved values do not leave their PC", "only on the laptop" not in log() and (await sue.req("State.Get", Name="x"))["Value"] == 1)
    r = api("GetAccounts") and api("LockAccount", Owner="alpha", Account="epsilon")
    check("the web server locks at the main PC", r[0] == 200, r)

    await switch_second("sue", "Shared", False)
    await asyncio.sleep(3)
    r = await alpha.req("Hive.Summon", Account="sue", PlaceId="5")
    check("one that is not shared any more cannot be launched", r["Ok"] is False and "TEST launch of sue into 5" not in open(os.path.join(SECOND_DIR, "log.txt"), encoding="utf-8", errors="replace").read(), r)
    await switch_second("sue", "Shared", True)

    # taken out
    await may.req("Hive.Claim", Account="epsilon", Wait="0")
    check("the main PC takes it out", await team("remove") == "done")
    await asyncio.sleep(2.5)
    listed = {a["Name"]: a for a in (await alpha.req("Hive.Accounts"))["Accounts"]}
    check("its accounts are gone, and what they held is free", sorted(listed) == ["alpha", "beta", "delta", "epsilon"] and listed["beta"]["LockedBy"] == "", listed)
    state = await team("state", second=True)
    check("the other PC works on its own again", state.startswith("None") and "took this PC out" in state, state)
    may = await second("may", 501)
    sue = await second("sue", 502)
    r = await may.req("Hive.Claim", Account="sue")
    check("with its own locks", r["Ok"], r)


async def _has(client, kind):
    return any(f'"{kind}"' in m for m in client.inbox)


async def switch_second(name, which, on):
    path = os.path.join(SECOND_DIR, "test_switch.txt")
    with open(path, "w") as file:
        file.write(f"{name} {which} {on}")
    while os.path.exists(path):
        await asyncio.sleep(0.02)


run(main)
