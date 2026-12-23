# seed: team
# script: test_24b_events_load.lua
"""Functions of a script in the Scripts tab that are called very often, and one that keeps too much in memory."""
import asyncio
import time

from lib import *


async def said(text, seconds):
    return await until(lambda: asyncio.sleep(0, result=any(text in l for l in script_output())), seconds, 0.1) is not None


async def main():
    check("it runs", await said("up", 20), script_output())
    [gamma, *others] = await clients("gamma", "alpha", "beta", "delta")
    check("one of the app's own functions can be the function: OnConnect(print)", await said("gamma", 10) and not script_done(), script_output())

    start = time.time()
    for _ in range(500):  # of each: more than 1000 of one account may not wait
        for each in (gamma, *others):
            await each.ask("TellManager", Content="count")
    # Under a second. Half a minute or more when every call makes the interpreter set aside 2 MB
    check("20000 calls are quick", await said("counted", 12), (time.time() - start, script_output()))

    for _ in range(400):  # 1.8 MB each
        await gamma.ask("TellManager", Content="keep")
    check("a function that keeps too much in memory is ended", await until(lambda: asyncio.sleep(0, result=script_done()), 20, 0.1) is not None and await said("too much memory", 2), script_output()[-3:])
    r = await gamma.req("TellManager", Content="anyone?")
    check("and the app goes on", r["Ok"] is False and "No script" in r["Error"], r)


run(main)
