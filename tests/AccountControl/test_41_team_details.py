# seed: team
# second: member
"""What people run into with a team of PCs: what is told about accounts that take no part, clients that were there first, and an old Nexus.lua."""
import asyncio, json, os, urllib.request

from lib import *
from teamwire import *

async def let_in(code, name):
    """A made-up PC that joins and is connected."""
    _, port, _, secret = read_code(code)
    key = os.urandom(32)
    wire = await Wire.to(port)
    await wire.ask(key, secret, name)
    while await team("allow", "yes") == "nobody":
        await asyncio.sleep(0.1)
    await wire.until(WELCOME)
    wire.close()
    wire = await Wire.to(port)
    wire.send(HELLO, 0, {"Version": "1", "Name": name, "Key": b64(key)})
    await wire.until(WELCOME)
    return wire


async def connected():
    return (await team("state")).split()[2] == "1" and (await team("state", second=True)).split()[1] == "True"


async def main():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    wire = await let_in(await team("code"), "OTHER")

    # a client connects in the moment its account is put under Account Control there
    wire.send(OPENED, 1, {"Name": "tom", "JobId": "x"})
    wire.send(SAID, 1, {"Name": "Hive.Accounts", "Payload": {"Id": "T1"}})
    got = await wire.until(TELL)
    check("a client of an account that is not known yet is told so", got and b"not part of the team yet" in got[2], got)
    wire.send(ACCOUNTS, 0, [{"Name": "tom", "UserId": 9, "Uses": True}, {"Name": "beta", "UserId": 102, "Shared": True}])
    wire.send(SAID, 1, {"Name": "ping"})
    got = await wire.until(DROP)
    check("once it is known the client starts over, and is in", got and got[1] == 1, got)
    wire.send(OPENED, 2, {"Name": "tom", "JobId": "x"})
    wire.send(SAID, 2, {"Name": "Hive.Accounts", "Payload": {"Id": "T2"}})
    got = await wire.until(TELL)
    check("then it is answered", got and json.loads(got[2][11:])["Ok"], got)
    wire.send(OPENED, 3, {"Name": "beta", "JobId": "x"})
    for _ in range(3):
        wire.send(SAID, 3, {"Name": "ping"})
    check("one that counts on this PC is not sent away again and again", await wire.until(DROP, 1.5) is None)
    wire.close()
    await team("remove")

    # the real second copy
    joining = asyncio.create_task(team("join", await team("code"), second=True))
    while await team("allow", "yes") == "nobody":
        await asyncio.sleep(0.2)
    await joining
    check("they are connected", await until(connected, 15) is not None)
    old = await Client("sue", port=SECOND_PORT, user_id=502).open()
    for each in range(3):
        await old.send("Hive.Accounts", Id=f"1-{each}")
    await asyncio.sleep(1)
    there = open(os.path.join(SECOND_DIR, "log.txt"), encoding="utf-8", errors="replace").read()
    check("an old Nexus.lua is told of in the activity there, once", there.count("sue's Nexus.lua is too old") == 1, there.count("too old"))

    try:
        got = urllib.request.urlopen(urllib.request.Request(f"http://localhost:{SECOND_PORT + 10000}/GetLocks", headers={"X-RAM-Password": PASSWORD}), timeout=5).read().decode()
    except urllib.error.HTTPError as error:
        got = error.read().decode()
    check("the web server there does not call every account free", "Part of a team" in got, got)


run(main)
