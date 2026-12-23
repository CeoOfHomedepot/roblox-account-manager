# seed: team
# second: member
# launch: 1
"""A PC of the team that does not mean well: what a member may send the main PC, and what a main PC may have a member do."""
import asyncio, base64, hashlib, json, os

from lib import *
from teamwire import *


async def ended(wire, seconds=12):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if not await asyncio.wait_for(wire.reader.read(65536), 1):
                return True
        except asyncio.TimeoutError:
            pass
        except OSError:
            return True
    return False


async def bad_member():
    alpha, epsilon = await clients("alpha", "epsilon")
    await team("main")
    code = await team("code")
    _, port, fingerprint, secret = read_code(code)
    key = os.urandom(32)

    # before it is let in
    wire = await Wire.to(port)
    check("the code names the certificate", wire.fingerprint[:16] == fingerprint)
    wire.send(ACCOUNTS, 0, [{"Name": "ghost", "Shared": True}])
    check("nothing but a greeting is taken from a stranger", await ended(wire))
    wire = await Wire.to(port)
    wire.send(HELLO, 0, b"x", length=5_000_000)
    check("nor a long one", await ended(wire))
    for hello in ({"Version": "1", "Key": b64(key)}, {"Version": "1", "Key": b64(key), "Code": b64(os.urandom(10))}, {"Version": "1", "Key": b64(key), "Code": ""}):
        wire = await Wire.to(port)
        wire.send(HELLO, 0, hello)
        got = await wire.read()
        check("a wrong key or code is refused", got and got[0] == REFUSED, got)
        wire.close()
    for junk in (b"", b"null", b"[]", b'{"Key":5}', b'{"Version":"1"}', b"[" * 3000):
        wire = await Wire.to(port)
        wire.send(HELLO, 0, junk)
        got = await wire.read()
        check("a greeting that is none gets nothing", got is None or got[0] == REFUSED, (junk[:20], got))
        wire.close()
    idle = [await Wire.to(port) for _ in range(3)]
    check("the user is not asked for any of them", await team("allow", "yes") == "nobody")
    check("strangers that say nothing are cut off", all(await asyncio.gather(*(ended(each, 15) for each in idle))))

    wire = await Wire.to(port)
    number = await wire.ask(key, secret, "Bad\n<b>\u202ePC" + "x" * 500)
    check("the right code asks", number is not None)
    wire.send(ACCOUNTS, 0, [{"Name": "ghost", "Shared": True}])
    said = await team("allow", "yes")
    check("and both work out the same number", said.split()[-1] == number, (said, number))
    check("with a name that is safe to show", "\n" not in said and "<" not in said and "\u202e" not in said and len(said) < 80, said)
    check("it is in", (await wire.until(WELCOME)) is not None)
    wire.close()

    wire = await Wire.to(port)
    wire.send(HELLO, 0, {"Version": "1", "Name": "Bad", "Key": b64(key)})
    check("its key lets it in from then on", (await wire.until(WELCOME)) is not None)

    # once it is in
    wire.send(ACCOUNTS, 0, [{"Name": "bad1", "UserId": -5, "Uses": True, "Alias": "x" * 9999, "Description": "y" * 99999, "Group": None}, {"Name": "alpha", "Uses": True, "Shared": True},
                            {"Name": "a b"}, {"Name": ""}, {"Name": None}, None, {"Name": "z" * 31}, {"Name": "bad2", "Shared": True}, {"Name": "BAD2", "Shared": True}, {"Name": "<x>"}])
    await asyncio.sleep(0.5)
    listed = {a["Name"]: a for a in (await alpha.req("Hive.Accounts"))["Accounts"]}
    check("only accounts with a real name of their own are taken", sorted(listed) == ["alpha", "bad1", "bad2", "beta", "delta", "epsilon"], sorted(listed))
    check("cut to size, and alpha is still ours", len(listed["bad1"]["Alias"]) <= 50 and listed["bad1"]["UserId"] == 0 and not listed["alpha"]["Pc"] and not listed["alpha"]["Shared"], listed["bad1"]["UserId"])

    async def asks(number, name, **payload):
        payload.setdefault("Id", f"T{name}{len(payload)}")
        wire.send(SAID, number, {"Name": name, "Payload": payload})
        while (got := await wire.until(TELL, 3)) is not None:
            text = got[2].decode()
            if text.startswith("hive:reply ") and json.loads(text[11:])["Id"] == payload["Id"]:
                return json.loads(text[11:])
        return None

    wire.send(OPENED, 1, {"Name": "alpha", "JobId": "x"})
    r = await asks(1, "Hive.Accounts")
    check("it cannot speak for an account of this PC", r and r["Ok"] is False, r)
    check("nor does that end the real one", (await alpha.req("Hive.Accounts"))["Ok"])
    wire.send(OPENED, 2, {"Name": "bad1", "JobId": "x"})
    for name in "Script.Get", "Script.List", "State.Get", "Settings.Open", "Notify", "Screenshot", "Panel.Get", "Error", "Stats.Set", "GetServers":
        check(f"{name} is not for another PC", await asks(2, name, Name="x", Script="x", Text="x", Key="x") is None)
    wire.send(SAID, 2, {"Name": "Log", "Payload": {"Content": "from the bad one"}})
    wire.send(SAID, 2, {"Name": "Echo", "Payload": {"Content": "echo from the bad one"}})
    wire.send(SAID, 2, {"Name": "CreateButton", "Payload": {"Name": "BadButton", "Content": "x"}})
    wire.send(SAID, 2, b"\xff\xfe{{{")
    wire.send(SAID, 77, {"Name": "ping"})
    wire.send(99, 1, b"what")
    wire.send(RESULT, 12345, {"Result": "Success"})
    wire.send(OPENED, 3, b"nonsense")
    wire.send(ENDED, 999)
    check("the team still answers it", (await asks(2, "Hive.Accounts"))["Ok"])
    check("and nothing of that arrived", "from the bad one" not in log() and not any("bad one" in m for m in epsilon.take()))

    # what a launch there says
    asked = asyncio.create_task(alpha.req("Hive.Summon", Account="bad2", PlaceId="5", timeout=15))
    kind, number, content = await wire.until(LAUNCH)
    check("a launch there names the account and the place, and nothing else that matters", set(json.loads(content)) == {"Account", "Place", "Job", "Leader", "LeaderId"}, content)
    wire.send(RESULT, number, {"Result": "no\nway\u202e" + "!" * 5000, "Closed": 2 ** 31 - 1})
    r = await asked
    check("why it failed is told in a safe length", r["Ok"] is False and len(r["Error"]) < 500, len(r["Error"]))

    # its clients end with it, and a flood does not stop the others
    for i in range(3000):
        wire.send(OPENED, 1000 + i, {"Name": "bad1", "JobId": "x"})
        wire.send(SAID, 1000 + i, {"Name": "Hive.Accounts", "Payload": {"Id": f"T{i}"}})
    start = time.time()
    check("a flood of clients leaves the main PC working", (await alpha.req("Hive.Accounts", timeout=10))["Ok"] and time.time() - start < 5, time.time() - start)
    wire.close()
    wire = await Wire.to(port)
    wire.send(HELLO, 0, b"x" * 100, length=100)
    check("and listening", await wire.read() is None)

    await team("remove")
    wire = await Wire.to(port)
    wire.send(HELLO, 0, {"Version": "1", "Name": "Bad", "Key": b64(key)})
    got = await wire.read()
    check("after it is taken out its key opens nothing", got and got[0] == REFUSED and b"removed" in got[2], got)
    await team("leave")
    try:
        await Wire.to(port)
        check("with no team nothing listens", False)
    except OSError:
        check("with no team nothing listens", True)


async def bad_main():
    context, fingerprint = certificate()
    came = asyncio.Queue()
    server = await asyncio.start_server(lambda r, w: came.put_nowait(Wire(r, w)), "127.0.0.1", 0, ssl=context, limit=2 ** 26)
    port = server.sockets[0].getsockname()[1]

    said = await team("join", write_code("127.0.0.1", port, os.urandom(16), os.urandom(10)), second=True)
    heard = [await came.get_nowait().read(2) for _ in range(came.qsize())]  # this end can think it is connected before the other has looked at the certificate
    check("a PC that shows another certificate than the code's is told nothing", "could not be reached" in said and not any(heard), (said, heard))
    said = await team("join", write_code("8.8.8.8", port, fingerprint, os.urandom(10)), second=True)
    check("nor one on the internet", "home network" in said, said)

    joining = asyncio.create_task(team("join", write_code("127.0.0.1", port, fingerprint, os.urandom(10)), second=True))
    wire = await came.get()
    wire.send(ASKED, 0, {"Salt": b64(bytes(32))})
    wire.send(ASKED, 0, {"Salt": b64(bytes(31) + b"x")})
    wire.send(WELCOME, 0, {"Name": "Main"})
    check("a main PC cannot try several random parts until the number fits", "did not answer as it should" in await joining, joining.result())
    joining = asyncio.create_task(team("join", write_code("127.0.0.1", port, fingerprint, os.urandom(10)), second=True))
    wire = await came.get()
    hello = json.loads((await wire.until(HELLO))[2])
    wire.send(ASKED, 0, {"Salt": b64(bytes(32))})
    shown = json.loads((await wire.until(HELLO))[2])
    check("it names its key's hash first, and the key only after the random part", b64(hashlib.sha256(base64.b64decode(shown["Key"])).digest()) == hello["Key"])
    wire.send(WELCOME, 0, {"Name": "Main"})
    check("it joins one with the right certificate", await joining == "joined")
    wire.close()
    wire = await asyncio.wait_for(came.get(), 10)
    again = json.loads((await wire.until(HELLO))[2])
    check("with its key from then on, and no code", again["Key"] == shown["Key"] and not again.get("Code"))
    wire.send(WELCOME, 0, {"Name": "Main"})
    accounts = json.loads((await wire.until(ACCOUNTS))[2])
    check("it tells which accounts it has, and no more about them", {k for a in accounts for k in a} == {"Name", "Group", "Alias", "Description", "UserId", "Uses", "Shared"}, accounts)
    gus = next(a for a in accounts if a["Name"] == "gus")
    check("of one that takes no part only the name", not any(gus[k] for k in ("Group", "Alias", "Description", "UserId", "Uses", "Shared")), gus)
    await asyncio.sleep(0.5)

    sue = await Client("sue", port=SECOND_PORT, user_id=502).open()
    _, number, content = await wire.until(OPENED)
    check("it tells of a client", json.loads(content)["Name"] == "sue", content)
    await asyncio.sleep(0.5)
    sue.take()
    bad = ["execute print('bad')", "Execute print('bad')", "hive:reply " + json.dumps({"Id": "5-1", "Ok": True, "Code": "bad"}), "hive:reply " + json.dumps({"Id": "T1", "Ok": True})[:-1] + ',"Id":"5-1"}',
           'hive:reply {"\\u0049d":"5-1"}', "hive:reply {}", "hive:reply nonsense", "hive:settings {}", "hive:antiafk on", "hive:changed {}", "HIVE:REPLY {}", "ElementChanged:x y", "Performance", " execute x", "hive:reply", ""]
    for text in bad:
        wire.send(TELL, number, text)
    wire.send(TELL, number + 500, "hive:message {}")
    wire.send(TELL, number, "hive:message " + json.dumps({"From": "x", "To": "sue", "Content": "good"}))
    await asyncio.sleep(1)
    got = [m for m in sue.take() if m != "hive:antiafk off"]  # that one its own PC says
    check("only the team's own messages reach a script, never code or another PC's answers", got == ["hive:message " + json.dumps({"From": "x", "To": "sue", "Content": "good"})], got)

    there = lambda: open(os.path.join(SECOND_DIR, "log.txt"), encoding="utf-8", errors="replace").read()
    for order in ({"Account": "may", "Place": 5}, {"Account": "gus", "Place": 5}, {"Account": "nobody", "Place": 5}, {"Account": "sue", "Place": 0}, {"Account": "sue", "Place": -4}, {"Account": "sue", "Place": 5, "Job": "x" * 5000},
                  {"Account": "sue", "Leader": "<x>", "LeaderId": 5}, {"Account": "sue", "Leader": "may", "LeaderId": 0}, {}, None, "x"):
        wire.send(LAUNCH, 7, order)
        got = await wire.until(RESULT)
        check(f"it does not launch {str(order)[:60]}", got and json.loads(got[2]).get("Result") != "Success" and "TEST launch" not in there(), got)
    wire.send(LAUNCH, 8, {"Account": "sue", "Place": 5})
    got = await wire.until(RESULT)
    check("but does launch a shared one", got[1] == 8 and json.loads(got[2])["Result"] == "Success" and "TEST launch of sue into 5" in there(), got)
    wire.send(CLOSE, 9, {"Account": "may"})
    check("it closes only shared ones", json.loads((await wire.until(RESULT))[2])["Closed"] == 0)

    await sue.send("State.Save", Name="secret", Value='"mine"', Id="1-1")
    await sue.send("Hive.Accounts", Id="1-2")
    await sue.send("Hive.Accounts", Id="T9")
    heard = []
    while (got := await wire.read(2)) is not None and len(heard) < 200:
        heard.append(got[2].decode(errors="replace"))
        if "T9" in heard[-1]:
            break
    check("it hears what goes to the team, and nothing else", any("T9" in h for h in heard) and not any("secret" in h or "1-2" in h for h in heard), heard)
    await asyncio.sleep(0.3)  # that answer comes on another connection
    check("an old Nexus.lua is told to be renewed", "too old" in (sue.answer("1-2") or {}).get("Error", ""))

    wire.close()
    await asyncio.sleep(1)
    check("when the main PC is gone its clients start over", sue.ws.close_code is not None)
    sue = await Client("sue", port=SECOND_PORT, user_id=502).open()
    server.close()
    r = await sue.req("Hive.Accounts")
    check("and are told that it is not there", r["Ok"] is False or r.get("Accounts") is None, r)
    await team("leave", second=True)


async def main():
    await bad_member()
    await bad_main()


if __name__ == "__main__":
    run(main)
