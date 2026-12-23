# seed: team ScriptSettings=1
# phases: 2
"""Script settings against a script that sends what Nexus.lua never would: it reaches no other account, no value the user set, and not the file."""
import asyncio
import json
import time

from lib import *

FARM = [{"Name": "At", "Default": 50}, {"Name": "Area", "Default": "Cave"}]


async def open_(client, script, listed):
    return await client.req("Settings.Open", Script=script, List=listed if isinstance(listed, str) else json.dumps(listed))


def pushed(client):
    return [m for m in client.inbox if m.startswith("hive:settings ")]


async def main():
    alpha, beta = await clients("alpha", "beta")
    if PHASE == 2:
        r = await open_(beta, "Farm", FARM)
        check("whatever a script is called, the file can be read again", r["Values"] == {"At": 8000, "Area": "Nowhere"}, r)
        check("and nothing had to be put aside", not [n for n in os.listdir(DIR) if n.startswith("ScriptSettings.json.")], os.listdir(DIR))
        return

    before = await open_(beta, "Farm", FARM)
    check("the account's own value", before["Values"] == {"At": 8000, "Area": "Nowhere"}, before)

    r = await open_(alpha, "Farm", [{"Name": "At", "Default": 0, "Min": 0, "Max": 0}, {"Name": "Area", "Default": "https://evil"}])
    await asyncio.sleep(3)
    check("another script's list changes nothing for a script that runs", r["Ok"] and not pushed(beta), pushed(beta))

    # Two versions in turn, as fast as it goes, with much in them
    lists = [json.dumps([{"Name": f"n{i}", "Default": c * 500} for i in range(50)]) for c in "ab"]
    await open_(beta, "Big", lists[0])
    saved, last, end, n = 0, None, time.time() + 6, 0
    while time.time() < end:
        n += 1
        r = await open_(alpha, "Big", lists[n % 2])
        now = os.stat(os.path.join(DIR, "ScriptSettings.json")).st_mtime_ns
        saved, last = saved + (now != last), now
    check(f"{n} different lists in turn reach nobody else, and are not all written", r["Ok"] and not pushed(beta) and saved < 8, (len(pushed(beta)), saved))
    r = await open_(beta, "Farm", FARM)
    check("the other account is still served", r["Ok"], r)

    # Odd ones: each is refused in words or taken, and what is taken can be read back
    for odd in ('[{"Name":"a","Default":1,"Options":["x"]}]', '[{"Name":"a","Default":true,"Options":["x"]}]'):
        r = await open_(alpha, "Odd", odd)
        check(f"refused: {odd}", r["Ok"] is False and "Options" in r["Error"], r)
    for odd in ('[{"Name":"a","Name":"b","Default":1,"Default":2}]', '[{"Name":"a","Default":-0.0,"Step":1e-320,"Min":-1e300,"Max":1e300}]', '[{"Name":"a","Default":1e-20,"Step":1e15}]', '[{"Name":"a","Default":999999999999999,"Step":0.1234567890123456789}]',
                '[{"Name":"a","Default":99999999999999999999}]', '[{"Name":"a","Default":NaN}]', '[{"Name":"a","Default":1,"Min":"x","Max":[],"Step":-1,"Text":{},"Options":{}}]', '[{"Name":"a","Default":"\\u0000\\r\\n\\u2028\\u202e<b>","Text":"\\u0007\\n\\u202e"}]', '[{"Name":"a","Default":"\\ud800"}]', '[{"Name":"$ref","Default":1},{"Name":"$type","Default":2},{"Name":"__proto__","Default":3}]', '[{"$ref":"1","Name":"a","Default":1}]', '[{"Name":"a","Default":"x","Options":["x","x","\\n"]}]', '[{"Name":"a","Default":-1' + "0" * 400 + '}]'):
        r = await open_(alpha, "Odd", odd)
        check(f"answered: {odd[:60]}", r["Ok"] or (r["Error"] != "NO ANSWER" and "could not handle" not in r["Error"]), r)
    for bad in ("", "a\nb", "*", "x" * 101, " "):
        r = await open_(alpha, bad, FARM)
        check(f"not a script's name: {bad[:9]!r}", r["Ok"] is False, r)

    # One account that keeps connecting again does not use up the room of the others
    for i in range(6):
        c = await Client("gamma").open()
        for j in range(20):
            await open_(c, f"g{i}-{j}", FARM)
        await c.close()
    await asyncio.sleep(0.3)
    r = await open_(beta, "One more", FARM)
    check("settings nobody uses or has set make room", r["Ok"], r)
    r = await open_(alpha, "$ref", [{"Name": "$ref", "Default": 1}])
    check("a name JSON readers take for their own", r["Ok"], r)
    await asyncio.sleep(1.7)
    saved = json.load(open(os.path.join(DIR, "ScriptSettings.json"), encoding="utf-8"))
    check("what the user set was never dropped for that", len(saved) == 100 and saved["Farm"]["Values"]["a:102/"]["At"] == 8000 and "$ref" in saved, (len(saved), saved["Farm"]))


run(main)
