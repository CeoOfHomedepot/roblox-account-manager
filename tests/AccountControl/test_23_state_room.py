# seed: crowd
"""Nexus:SaveState when some accounts save as much as they can: there must be room left for the others."""
import asyncio

from lib import *


async def main():
    names = [f"w{i}" for i in range(1, 6)]
    *greedy, last = await clients(*names)
    big = json.dumps("x" * 65000)
    answers = [[await c.req("State.Save", Name=f"n{i}", Value=big) for i in range(20)] for c in greedy]
    check("each could save something", all(a[0]["Ok"] for a in answers), [a[0] for a in answers])
    check("but not everything", all("256 KB" in a[-1].get("Error", "") for a in answers), [a[-1] for a in answers])
    r = await last.req("State.Save", Value=big)
    check("another account still can, also something large", r["Ok"], r)
    r = await greedy[0].req("State.Save", Name="n0", Value=big.replace("x", "y"))
    check("one that is there can be replaced by one as large", r["Ok"], r)
    r = await greedy[0].req("State.Save", Name="n0", Value="1")
    check("or a smaller one", r["Ok"], r)


run(main)
