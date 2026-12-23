# seed: team
"""Nexus:GetServers with a made-up Roblox behind it: pages, errors, and the request limit. (test_23 has the options.)"""
import asyncio
import http.server
import json
import os
import threading
import time
import urllib.parse

from lib import *

asked = []


class Roblox(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        address = urllib.parse.urlparse(self.path)
        place, query = address.path.split("/")[3], dict(urllib.parse.parse_qsl(address.query))
        page = int(query.get("cursor", "0"))
        asked.append((place, page, query))
        status, body, headers = 200, None, {}
        if place == "2" and page == 1:
            status = 500
        elif place == "3" or (place == "4" and page == 1):
            status, headers = 429, {"Retry-After": "60"}
        elif place == "5":
            status = 400
        elif place == "6":
            body = "<html>not today</html>"
        if body is None:
            servers = [{"id": f"p{page}-{i}", "playing": 1 + page, "maxPlayers": 10, "ping": 50} for i in range(100)]
            body = json.dumps({"nextPageCursor": str(page + 1), "data": servers + ([{"id": "p0-0", "playing": 2, "maxPlayers": 10}] if page else [])})
        body = body.encode()
        self.send_response(status)
        for name, value in headers.items():
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


async def main():
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Roblox)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    open(os.environ["RAM_TEST_SERVERS"], "w").write(f"http://127.0.0.1:{server.server_port}/")  # instead of a page: ask this one
    alpha, beta = await clients("alpha", "beta")

    async def ask(place, who=alpha, timeout=25, **options):
        return await who.req("GetServers", timeout=timeout, PlaceId=place, Limit=100, **options)

    r = await ask("1")
    check("a list", r["Ok"] and len(r["Servers"]) == 100, r)
    check("three pages and no more, without full servers", [a[1] for a in asked] == [0, 1, 2] and asked[0][2].get("excludeFullGames") == "true" and asked[0][2]["sortOrder"] == "Asc", asked)
    r = await ask("1", MinPlayers=3)
    check("the third page is in it too, from what was kept", len(r["Servers"]) == 100 and r["Servers"][0]["JobId"] == "p2-0" and len(asked) == 3, r["Servers"][:1])
    r = await ask("2")
    check("an error on a later page: what was read before it", r["Ok"] and len(r["Servers"]) == 100, r)
    r = await ask("5")
    check("an error on the first page: why", not r["Ok"] and "400" in r["Error"], r)
    r = await ask("6")
    check("no JSON: an error", not r["Ok"] and r["Error"] != "NO ANSWER", r)

    # Roblox asks for a minute of patience each time: an answer comes before Nexus.lua gives up (here the limit is 8 seconds)
    began = time.time()
    limited, partly = await asyncio.gather(ask("3"), ask("4", beta))
    check("limited all the time: an error, in time", not limited["Ok"] and limited["Error"] != "NO ANSWER" and time.time() - began < 15, limited)
    check("limited on a later page: what was read before it", partly["Ok"] and len(partly["Servers"]) == 100, partly)

    # While a look takes long, one script cannot pile up questions without end
    await asyncio.sleep(5.5)
    for i in range(300):
        await alpha.send("GetServers", Id=f"f{i}", PlaceId="3")
    await asyncio.sleep(1.5)
    refused = sum(m.startswith("hive:reply ") and "at once" in m for m in alpha.inbox)
    check("too many unanswered questions are refused", 200 <= refused < 300, refused)
    await alpha.send("GetServers", Id="z" * 5000, PlaceId="1")
    await asyncio.sleep(0.5)
    check("and so is an endless id", any("too long" in m for m in alpha.inbox))
    await asyncio.sleep(8)
    r = await ask("1", MinPlayers=1)
    check("afterwards it may ask again", r["Ok"], r)


run(main)
