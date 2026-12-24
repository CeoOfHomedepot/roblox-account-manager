"""Shared pieces of the Account Control tests: a fake Nexus client, the web server caller, and pass/fail bookkeeping.

The tests talk to a Debug build of the app that run-tests.ps1 starts on its own data folder and its own ports, so they
never touch a real install. They need Python 3.10+ and `pip install websockets`."""
import asyncio, hashlib, hmac, json, os, sys, time, urllib.error, urllib.parse, urllib.request

import websockets

PORT = int(os.environ.get("RAM_TEST_PORT", "5299"))
WEB = int(os.environ.get("RAM_TEST_WEB", "7999"))
DIR = os.environ.get("RAM_TEST_DIR", ".")
PHASE = int(os.environ.get("RAM_TEST_PHASE", "1"))
PASSWORD = "test pass 99"
TRACKER = "9900" + str(PORT).zfill(5)  # how the launch ids of this run begin (see seed.py)

SALT = "000102030405060708090a0b0c0d0e0f"  # this test install's ConnectionSalt, written into its settings by seed.py

# What Nexus.lua sends: a key made from the web server password the slow way (NexusServer.ConnectionKey), never the password itself
KEY = hashlib.pbkdf2_hmac("sha256", PASSWORD.encode(), bytes.fromhex(SALT), 600000, 32).hex()

try:
    IDS = json.load(open(os.path.join(DIR, "ids.json")))
except OSError:
    IDS = {}

_failed, _passed = [], 0


def check(label, ok, got=None):
    """Records one expectation. `got` is shown when it fails (and is handy to pass always)."""
    global _passed
    if ok:
        _passed += 1
        print(f"  ok    {label}")
    else:
        _failed.append(label)
        print(f"  FAIL  {label}" + (f"\n        got: {got!r}" if got is not None else ""))
    return ok


def finish():
    print(f"  {_passed} passed, {len(_failed)} failed")
    sys.exit(1 if _failed else 0)


SECOND_PORT = int(os.environ.get("RAM_TEST_SECOND_PORT", "20299"))  # the second PC of a team ("# second:" in a test's head)
SECOND_DIR = os.environ.get("RAM_TEST_SECOND_DIR", ".")


def fingerprint():
    """What "Get Nexus.lua" writes into the file, and a client sends (NexusServer.Fingerprint)."""
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "RBX Alt Manager", "Nexus", "Nexus.lua")
    lines = [line.strip() for line in open(path, encoding="utf-8-sig").read().split("\n")]
    return hashlib.sha256("\n".join(line for line in lines if line and not line.startswith("--")).encode()).hexdigest()[:16]


BUILD = fingerprint()


async def team(what, value="-", second=False, timeout=30):
    """Works a PC's part in a team as its window does: main, code, allow yes/no, join CODE, leave, remove, state."""
    path = os.path.join(SECOND_DIR if second else DIR, "test_switch.txt")
    if os.path.exists(path + ".said"):
        os.remove(path + ".said")
    with open(path + ".new", "w") as file:
        file.write(f"team {what} {value}")
    os.replace(path + ".new", path)
    end = time.time() + timeout
    while os.path.exists(path):
        if time.time() > end:
            return "NO ANSWER"
        await asyncio.sleep(0.05)
    return open(path + ".said").read()


def url(name, key=KEY, user_id=None, job=None, extra="", port=PORT, build=BUILD):
    q = {"name": name, "id": IDS.get(name, 1) if user_id is None else user_id, "jobId": job or f"job-{name}"}
    if key is not None:
        q["key"] = key
    if build is not None:
        q["build"] = build
    return f"ws://127.0.0.1:{port}/Nexus?" + urllib.parse.urlencode(q) + extra


class Client:
    """One Roblox client running Nexus.lua, as far as Account Control can tell."""

    def __init__(self, name, ping=True, port=PORT, user_id=None):
        self.port, self.user_id = port, user_id
        self.name, self.inbox, self.rid, self.pinging, self.ws = name, [], 0, ping, None

    async def open(self):
        self.ws = await websockets.connect(url(self.name, user_id=self.user_id, port=self.port), max_size=None)
        await self.send("ping")  # in the instant of connecting, like Nexus.lua (this used to get clients dropped)
        asyncio.create_task(self._pump())
        asyncio.create_task(self._ping(self.ws))
        return self

    async def _pump(self):
        try:
            async for message in self.ws:
                self.inbox.append(message)
        except Exception:
            pass

    async def _ping(self, ws):
        while self.ws is ws:
            if self.pinging:
                try:
                    await ws.send(json.dumps({"Name": "ping"}))
                except Exception:
                    return
            await asyncio.sleep(1)

    async def send(self, name, **payload):
        await self.ws.send(json.dumps({"Name": name, "Payload": payload}))

    async def ask(self, name, **payload):
        """Sends a request and returns its id straight away; `answer(id)` picks the reply up later."""
        self.rid += 1
        rid = ("T" if name.startswith("Hive.") else "") + str(self.rid)  # as Nexus.lua marks what it asks the team
        await self.send(name, Id=rid, **payload)
        return rid

    def answer(self, rid):
        for message in self.inbox:
            if message.startswith("hive:reply "):
                reply = json.loads(message[11:])
                if reply["Id"] == rid[:100]:  # the app keeps no more of an id
                    self.inbox.remove(message)
                    reply.pop("Id")
                    return reply
        return None

    async def req(self, name, timeout=8, **payload):
        rid = await self.ask(name, **payload)
        end = time.time() + timeout
        while time.time() < end:
            reply = self.answer(rid)
            if reply is not None:
                return reply
            await asyncio.sleep(0.05)
        return {"Ok": False, "Error": "NO ANSWER"}

    def events(self, kind=None):
        """Takes the hive:event messages (of one kind) out of the inbox."""
        got, keep = [], []
        for message in self.inbox:
            event = json.loads(message[11:]) if message.startswith("hive:event ") else None
            if event is not None and (kind is None or event["Event"] == kind):
                got.append(event)
            else:
                keep.append(message)
        self.inbox = keep
        return got

    def messages(self):
        got = [json.loads(m[13:]) for m in self.inbox if m.startswith("hive:message ")]
        self.inbox = [m for m in self.inbox if not m.startswith("hive:message ")]
        return got

    def take(self):
        got, self.inbox = self.inbox, []
        return got

    async def close(self):
        ws, self.ws = self.ws, None
        if ws is not None:
            await ws.close()

    def cut(self):
        """The connection drops with no goodbye, as when Roblox crashes."""
        ws, self.ws = self.ws, None
        ws.transport.abort()


async def clients(*names):
    made = [await Client(n).open() for n in names]
    await asyncio.sleep(0.4)
    return made


async def shared(client):
    """{shared account: who holds it ('' when free)} as this client is told."""
    reply = await client.req("Hive.Accounts")
    return {a["Name"]: a["LockedBy"] for a in reply.get("Accounts", []) if a["Shared"]}


async def until(condition, seconds, step=0.3):
    """Waits until the (async) condition is true. Returns how long it took, or None when it never was."""
    start = time.time()
    while time.time() - start < seconds:
        if await condition():
            return time.time() - start
        await asyncio.sleep(step)
    return None


def api(method, password=PASSWORD, **query):
    request = urllib.request.Request(f"http://localhost:{WEB}/{method}?" + urllib.parse.urlencode(query), headers={"X-RAM-Password": password})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


async def window(do, what=""):
    """Works the test copy's window from outside, not needing it in front (window.ps1 says what it can do)."""
    here = os.path.join(os.path.dirname(os.path.abspath(__file__)), "window.ps1")
    process = await asyncio.create_subprocess_exec("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", here, "-Port", str(PORT), "-Do", do, "-With", what, stdout=-1)
    return (await process.communicate())[0].decode(errors="replace").splitlines()


async def switch(name, which, on):
    """Turns "Shared" (Other accounts can use it) or "CanUseOthers" on or off for an account, as a click on its box does."""
    path = os.environ["RAM_TEST_SWITCH"]
    with open(path, "w") as file:
        file.write(f"{name} {which} {on}")
    while os.path.exists(path):
        await asyncio.sleep(0.02)


def log():
    try:
        return open(os.path.join(DIR, "log.txt"), encoding="utf-8", errors="replace").read()
    except OSError:
        return ""


def script_output():
    """What the app's own script (# script: in the test's head) has printed so far, one entry per line."""
    try:
        return open(os.path.join(DIR, "test_script.lua.out"), encoding="utf-8", errors="replace").read().splitlines()
    except OSError:
        return []


def script_done():
    return os.path.exists(os.path.join(DIR, "test_script.lua.done"))


def script_stop():
    open(os.path.join(DIR, "test_script.lua.stop"), "w").close()


def run(main):
    asyncio.run(main())
    finish()
