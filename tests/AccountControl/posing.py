"""A program of its own that connects to Account Control, for test_28: started with a launch id on its command line, it is what
the manager takes for the Roblox it started for that account. Prints one line for each step it is told on its input.

usage: posing.py <anything> -t x -b <launch id>      (then lines: open <name> | req <command> | close | quit)"""
import asyncio, sys

from lib import *


async def main():
    client = None
    while True:
        line = (await asyncio.to_thread(sys.stdin.readline)).split()
        if not line or line[0] == "quit":
            os._exit(0)
        if line[0] == "open":
            client = Client(line[1])
            try:
                await client.open()
                await asyncio.sleep(0.5)
            except websockets.ConnectionClosed:
                pass  # let go before its first word
            print("open" if client.ws.state.name == "OPEN" else "refused", flush=True)
        elif line[0] == "req":
            print("yes" if (await client.req(line[1], timeout=3)).get("Error") != "NO ANSWER" else "no", flush=True)
        elif line[0] == "close":
            await client.close()
            print("closed", flush=True)


asyncio.run(main())
