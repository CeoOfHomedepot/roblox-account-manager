# seed: team
"""Nexus:SetStat over the wire: what is refused, and the limits. What is shown is checked by looking (shot.ps1)."""
import json

from lib import *


async def main():
    gamma, = await clients("gamma")

    async def stats(value):
        return await gamma.req("Stats", Stats=value if isinstance(value, str) else json.dumps(value))

    check("numbers, text and true/false, without any tick box", (await stats({"Gold": 5, "Area": "Forest", "Boss": True, "Big": 1e300, "Date": "2026-01-01T00:00:00Z"}))["Ok"])
    for label, bad in {"a list": [1], "just a number": "5", "not JSON": "{x", "a table inside": {"A": {"B": 1}}, "no name": {" ": 1}}.items():
        r = await stats(bad)
        check(f"refused: {label}", r["Ok"] is False and r.get("Error"), r)
    check("nothing at all", (await gamma.req("Stats"))["Ok"] is False)
    r = await stats({f"s{i}": i for i in range(60)})
    check("at most 30", r["Ok"] is False and "at most 30" in r["Error"], r)
    r = await stats({f"s{i}": None for i in range(60)})
    check("taking them away makes room", r["Ok"] and (await stats({f"t{i}": i for i in range(25)}))["Ok"], r)
    r = await stats({**{f"n{i}": i for i in range(25)}, **{f"t{i}": None for i in range(25)}})
    check("also when new ones come in the same message, before those that go", r["Ok"], r)
    check("a huge number does not break anything", (await stats('{"Gold": 123456789012345678901234567890}'))["Ok"])


run(main)
