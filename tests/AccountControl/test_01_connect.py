# seed: team
"""Who gets in: the key, web pages, wrong identities, bad requests, oversized messages, and the connect race."""
import asyncio, json, urllib.error, urllib.request

import websockets

from lib import *


async def outcome(address, **options):
    """How the server treats a connection: 'open', 'closed <code>' or 'refused <http status>'."""
    try:
        ws = await websockets.connect(address, **options)
    except websockets.exceptions.InvalidStatus as error:
        return f"refused {error.response.status_code}"
    except Exception as error:
        return f"failed {type(error).__name__}"
    try:
        await asyncio.wait_for(ws.recv(), 3)
        return "got a message"
    except websockets.exceptions.ConnectionClosed as error:
        return f"closed {error.rcvd.code if error.rcvd else 'without a code'}"
    except asyncio.TimeoutError:
        await ws.close()
        return "open"


async def main():
    answered = 0
    for _ in range(25):  # a message in the instant of connecting: the old websocket library dropped these clients
        ws = await websockets.connect(url("alpha"))
        await ws.send(json.dumps({"Name": "ping"}))
        await ws.send(json.dumps({"Name": "Hive.Accounts", "Payload": {"Id": "1"}}))
        try:
            answered += (await asyncio.wait_for(ws.recv(), 3)).startswith("hive:reply")
        except Exception:
            pass
        await ws.close()
    check("a client that sends in the instant it connects is answered, 25 times out of 25", answered == 25, answered)

    check("no key: closed with a policy code", await outcome(url("alpha", key=None)) == "closed 1008")
    check("a wrong key: closed with a policy code", await outcome(url("alpha", key="0" * 64)) == "closed 1008")
    check("the web server password itself is not the key", await outcome(url("alpha", key=PASSWORD)) == "closed 1008")
    check("the old password parameter no longer works", await outcome(url("alpha", key=None, extra="&password=test%20pass%2099")) == "closed 1008")
    check("the right key from a web page: refused", await outcome(url("alpha"), origin="https://evil.example") == "closed 1008")
    check("the right key from a local web page: refused", await outcome(url("alpha"), origin="http://localhost:5242") == "closed 1008")
    check("the right key from a sandboxed page (Origin null): refused", await outcome(url("alpha"), origin="null") == "closed 1008")
    check("the right key from an extension: refused", await outcome(url("alpha"), origin="chrome-extension://abc") == "closed 1008")
    check("the right key with the websocket address as Origin (some executors): stays open", await outcome(url("alpha"), origin=f"ws://localhost:{PORT}") == "open")
    check("the right key with a wss Origin: stays open", await outcome(url("alpha"), origin="WSS://localhost") == "open")
    check("the right key but another user's id: closed", await outcome(url("alpha", user_id=999)) == "closed 1000")
    check("the right key but an account that is not in Account Control: closed", await outcome(url("nobody", user_id=1)) == "closed 1000")
    check("the right key and identity: stays open", await outcome(url("alpha")) == "open")
    check("another path than /Nexus: refused", await outcome(url("alpha").replace("/Nexus?", "/Other?")) == "refused 404")

    try:
        urllib.request.urlopen(f"http://127.0.0.1:{PORT}/Nexus?name=alpha&id=101", timeout=5)
        status = 200
    except urllib.error.HTTPError as error:
        status = error.code
    check("a plain web request to the port: 400", status == 400, status)

    reader, writer = await asyncio.open_connection("127.0.0.1", PORT)
    writer.write(b"A" * 9000)
    await writer.drain()
    try:
        head = await asyncio.wait_for(reader.read(60), 5)
    except Exception as error:
        head = repr(error).encode()
    writer.close()
    check("9 KB of junk instead of a request: 431 and dropped", head.startswith(b"HTTP/1.1 431"), head)

    first, = await clients("alpha")
    second, = await clients("alpha")
    await asyncio.sleep(1)
    try:
        await first.ws.send("x")
        await asyncio.wait_for(first.ws.wait_closed(), 3)
        closed = True
    except Exception:
        closed = True
    check("the same account connecting again closes its older connection", closed and first.ws.close_code is not None, first.ws.close_code)
    check("and the newer connection works", (await second.req("Hive.Accounts"))["Ok"])

    big, = await clients("delta")
    await big.send("Log", Content="x" * 300000)
    await asyncio.sleep(1.5)
    check("a 300 KB message closes that client (too big)", big.ws.close_code == 1009, big.ws.close_code)

    sender, = await clients("delta")
    reply = await sender.req("Hive.Send", To="alpha", Content="y" * 100000)
    await asyncio.sleep(0.5)
    got = second.messages()
    check("a 100 KB message is delivered whole", reply.get("Delivered") == 1 and len(got) == 1 and len(got[0]["Content"]) == 100000, reply)


run(main)
