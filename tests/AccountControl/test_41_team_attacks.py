# seed: team
# second: member
# launch: 1
"""What somebody on the network, or a PC of the team that turned bad, could try beyond test_40."""
import asyncio, hashlib, json, os, subprocess, time

from lib import *
from teamwire import *


async def swapped_code():
    """The code was swapped for another on its way to the second PC (a chat somebody else can write in), whose PC stands in between and uses the real one."""
    await team("main")
    _, port, _, secret = read_code(await team("code"))
    context, fingerprint = certificate()
    came = asyncio.Queue()
    server = await asyncio.start_server(lambda r, w: came.put_nowait(Wire(r, w)), "127.0.0.1", 0, ssl=context, limit=2 ** 26)

    joining = asyncio.create_task(team("join", write_code("127.0.0.1", server.sockets[0].getsockname()[1], fingerprint, secret), second=True))
    member = await came.get()
    hello, key = json.loads((await member.until(HELLO))[2]), os.urandom(32)
    main = await Wire.to(port)
    hello["Key"] = b64(hashlib.sha256(key).digest())
    main.send(HELLO, 0, hello)
    asked = await main.until(ASKED)
    member.send(ASKED, 0, asked[2])  # passed on as it is: whatever the main PC says, the other one is shown
    await asyncio.sleep(1)
    main.send(HELLO, 0, {"Version": "1", "Key": b64(key)})
    await asyncio.sleep(1)
    here = (await team("allow", "no")).split()[-1]
    there = open(os.path.join(SECOND_DIR, "test_switch.txt.number")).read()
    check("both numbers are there", here.isdigit() and there.isdigit(), (here, there))
    check("somebody in between cannot make them the same", here != there, (here, there))
    member.close()
    main.close()
    await joining
    server.close()

    await asyncio.sleep(1.5)
    idle = [await Wire.to(port) for _ in range(4)]
    try:
        (await Wire.to(port, 1)).close()
        check("only so many strangers are let in at once", False)
    except OSError:
        check("only so many strangers are let in at once", True)
    for each in idle:
        each.close()


async def join(port, name):
    """A PC that joins by hand. Returns its key."""
    _, _, _, secret = read_code(await team("code"))
    key, wire = os.urandom(32), await Wire.to(port)
    number = await wire.ask(key, secret, name)
    said = await team("allow", "yes")
    check(f"{name} joins", said.split()[-1] == number and await wire.until(WELCOME) is not None, said)
    wire.close()
    return key


async def enter(port, key, name, accounts):
    wire = await Wire.to(port)
    wire.send(HELLO, 0, {"Version": "1", "Name": name, "Key": b64(key)})
    check(f"{name} is in", await wire.until(WELCOME) is not None)
    wire.send(ACCOUNTS, 0, accounts)
    await asyncio.sleep(0.5)
    return wire


async def asks(wire, number, name, **payload):
    payload["Id"] = f"T{time.time()}"
    wire.send(SAID, number, {"Name": name, "Payload": payload})
    while (got := await wire.until(TELL, 3)) is not None:
        if got[2].startswith(b"hive:reply ") and json.loads(got[2][11:])["Id"] == payload["Id"]:
            return json.loads(got[2][11:])
    return None


def memory(port):
    """MB of the app that listens there."""
    said = subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-Process -Id (Get-NetTCPConnection -LocalPort {port} -State Listen)[0].OwningProcess).PrivateMemorySize64"], capture_output=True, text=True, check=True)
    return int(said.stdout) / 2 ** 20


async def bad_member():
    alpha = (await clients("alpha"))[0]
    _, port, _, _ = read_code(await team("code"))
    bad_key, good_key = await join(port, "Bad"), await join(port, "Good")
    bad = await enter(port, bad_key, "Bad", [{"Name": "bad1", "Uses": True}])
    good = await enter(port, good_key, "Good", [{"Name": "good1", "Uses": True, "Shared": True}])
    good.send(OPENED, 1, {"Name": "good1", "JobId": "x"})
    check("the other PC's account works", (await asks(good, 1, "Hive.Accounts"))["Ok"])

    # another PC's account
    bad.send(ACCOUNTS, 0, [{"Name": "bad1", "Uses": True}, {"Name": "GOOD1", "Uses": True, "Shared": True}])
    await asyncio.sleep(0.6)
    bad.send(OPENED, 1, {"Name": "GOOD1", "JobId": "x"})
    r = await asks(bad, 1, "Hive.Accounts")
    check("a PC that joined earlier cannot take over an account of another one", r and r["Ok"] is False, r and r.get("Error"))
    check("which goes on as it was", ((await asks(good, 1, "Hive.Accounts")) or {}).get("Ok"))

    # strangers fill all the places for those who have not shown who they are
    good.close()
    await asyncio.sleep(1.5)
    idle = [await Wire.to(port) for _ in range(4)]
    try:
        late = await Wire.to(port, 1)
        late.send(HELLO, 0, {"Version": "1", "Name": "Good", "Key": b64(good_key)})
        got = await late.until(WELCOME)
        late.close()
    except OSError as error:
        got = error
    check("a PC of the team comes in although strangers took all places", isinstance(got, tuple), got)
    for each in idle:
        each.close()
    good = await enter(port, good_key, "Good", [{"Name": "good1", "Uses": True, "Shared": True}])

    # it connects many times at once
    await asyncio.sleep(1.5)
    many = []
    for _ in range(6):
        many += await asyncio.gather(*(Wire.to(port) for _ in range(4)))
        for each in many[-4:]:
            each.send(HELLO, 0, {"Version": "1", "Name": "Bad", "Key": b64(bad_key)})
    await asyncio.sleep(3)
    left = 0
    for each in many:
        while (got := await each.read(0.3)) is not None:
            pass
        left += not each.reader.at_eof()
    check("only the newest connection of a PC stays", left <= 1, left)
    for each in many:
        each.close()

    # other accounts all the time
    bad = await enter(port, bad_key, "Bad", [{"Name": "bad1", "Uses": True}])
    for i in range(40):
        bad.send(ACCOUNTS, 0, [{"Name": f"n{i}_{j}", "Uses": True} for j in range(10)])
    bad.send(OPENED, 9, {"Name": "n39_1", "JobId": "x"})
    bad.send(SAID, 9, {"Name": "Hive.Accounts", "Payload": {"Id": "T1"}})
    start = time.time()
    check("a PC that changes its accounts without end is slowed down", await bad.until(TELL, 2) is None)
    check("and holds nobody up", (await alpha.req("Hive.Accounts"))["Ok"] and time.time() - start < 6, time.time() - start)
    bad.close()

    # the team is over
    good.send(OPENED, 5, {"Name": "good1", "JobId": "x"})
    check("it is still heard", (await asks(good, 5, "Hive.Accounts"))["Ok"])
    await team("leave")
    alpha = (await clients("alpha"))[0]
    good.send(OPENED, 6, {"Name": "good1", "JobId": "x"})
    good.send(SAID, 6, {"Name": "Hive.Send", "Payload": {"To": "alpha", "Content": "too late"}})
    await asyncio.sleep(1)
    check("once the team is over nothing from another PC counts", not any("too late" in m for m in alpha.take()))
    good.close()


async def bad_main():
    context, fingerprint = certificate()
    came = asyncio.Queue()
    server = await asyncio.start_server(lambda r, w: came.put_nowait(Wire(r, w)), "127.0.0.1", 0, ssl=context, limit=2 ** 16)
    joining = asyncio.create_task(team("join", write_code("127.0.0.1", server.sockets[0].getsockname()[1], fingerprint, os.urandom(10)), second=True))
    wire = await came.get()
    wire.send(ASKED, 0, {"Salt": b64(bytes(32))})
    wire.send(WELCOME, 0, {"Name": "Main"})
    check("it joins", await joining == "joined")
    wire.close()
    wire = await asyncio.wait_for(came.get(), 10)
    await wire.until(HELLO)
    wire.send(WELCOME, 0, {"Name": "Main"})
    accounts = {a["Name"]: a for a in json.loads((await wire.until(ACCOUNTS))[2])}
    check("of an account that takes no part only the name is told", accounts["gus"] == {"Name": "gus", "Group": "", "Alias": "", "Description": "", "UserId": 0, "Uses": False, "Shared": False} or not any(v for k, v in accounts["gus"].items() if k != "Name"), accounts["gus"])
    check("of one that does, more", accounts["sue"]["UserId"] == 502 and accounts["sue"]["Alias"] == "Suzy")
    await asyncio.sleep(1)
    gus = await Client("gus", port=SECOND_PORT, user_id=503).open()
    check("nor that it is playing, and where", await wire.until(OPENED, 2) is None)
    await gus.close()

    # orders that are far longer than they have to be
    order = json.dumps({"Account": "sue", "Place": 5}).encode()
    before = memory(SECOND_PORT)
    wire.send(LAUNCH, 1, b" " * 30_000_000 + order)
    got = await wire.until(RESULT, 15)
    check("an order that is far too long is not carried out", got and json.loads(got[2]).get("Result") != "Success", got)
    wire.send(LAUNCH, 2, order)
    got = await wire.until(RESULT)
    check("a normal one is", json.loads(got[2])["Result"] == "Success", got)

    # a script there sends more than the network can take
    sue = await Client("sue", port=SECOND_PORT, user_id=502).open()
    await wire.until(OPENED)

    async def flood():
        try:
            for i in range(900):
                await sue.send("Hive.Shared.Set", Key="k", Value="x" * 250_000)
        except Exception:
            pass

    flooding, start, heard = asyncio.create_task(flood()), time.time(), 0
    while time.time() - start < 10:
        got = await wire.read(5)
        if got is None:
            break
        heard += 1
        await asyncio.sleep(0.05)
    check("a script that sends without end does not end the PC's connection", time.time() - start >= 10, (time.time() - start, heard))
    check("nor fill its memory", memory(SECOND_PORT) - before < 200, (before, memory(SECOND_PORT)))
    flooding.cancel()
    wire.close()
    server.close()


async def main():
    await swapped_code()
    await bad_member()
    await bad_main()


run(main)
