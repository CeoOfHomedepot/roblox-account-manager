# seed: team ScriptSettings=1
# page: Control
# phases: 2
"""Script settings: whose value counts, what does not fit, changing one in the window, limits, and that they are kept."""
import asyncio
import json

from lib import *

LIST = [{"Name": "At", "Default": 50, "Min": 0, "Max": 100}, {"Name": "Area", "Default": "Cave", "Options": ["Cave", "Forest"]}, {"Name": "On", "Default": False, "Text": "Sell by itself"}]


async def open_(client, script="Farm", listed=LIST):
    return await client.req("Settings.Open", Script=script, List=json.dumps(listed))


def told(client):
    got = [json.loads(m[14:]) for m in client.inbox if m.startswith("hive:settings ")]
    return max(got, key=lambda m: m["Round"])["Values"] if got else None


async def main():
    alpha, beta = await clients("alpha", "beta")
    a, b = await open_(alpha), await open_(beta)
    if PHASE == 2:
        check("after a restart the changed value is still there", a["Values"]["On"] is True and b["Values"]["On"] is True, (a, b))
        return

    check("everyone's value counts for an account without its own", a["Ok"] and a["Values"] == {"At": 60, "Area": "Cave", "On": False}, a)
    check("its own value counts before its group's, and is kept within Max", b["Values"]["At"] == 100, b)

    await asyncio.sleep(1.5)
    names = "\n".join(await window("names"))
    check("the window shows the settings", "Script settings" in names and "Sell by itself" in names, names[-1500:])
    before = await window("id", "Sell by itself")
    await window("toggle", "Sell by itself")
    await asyncio.sleep(1)
    check("the switch is not made anew, so the keyboard and the next click stay with it", before and await window("id", "Sell by itself") == before, before)
    check("a change in the window reaches every account at once", (told(alpha) or {}).get("On") is True and (told(beta) or {}).get("On") is True, (told(alpha), told(beta)))
    saved = json.load(open(os.path.join(DIR, "ScriptSettings.json"), encoding="utf-8"))
    check("and is saved, with what was there before", saved["Farm"]["Values"]["*"]["On"] is True and saved["Farm"]["Values"]["a:102/"]["At"] == 8000 and "Old" in saved, saved)

    # An older version of the script on another account lists fewer
    alpha.take()
    r = await open_(beta, listed=LIST[:1])
    await asyncio.sleep(0.5)
    check("a shorter list is only for the script that listed it", r["Values"] == {"At": 100} and told(alpha) is None, (r, told(alpha)))
    await open_(beta)

    for bad in ("x", "{}", "[1]", "[]", "[[]]", "null", '[{"Name":"a","Default":1e999}]', '[{"Name":"a","Default":"%s"}]' % ("x" * 600), '[{"Name":1,"Default":1}]', '[{"Name":"a","Default":null}]', "[" * 5000, json.dumps([{"Name": f"n{i}", "Default": 1} for i in range(51)])):
        r = await alpha.req("Settings.Open", Script="Bad", List=bad)
        check(f"refused: {bad[:40]}", r["Ok"] is False and r["Error"] != "NO ANSWER" and "could not handle" not in r["Error"], r)
    got = [await open_(alpha, f"s{i}") for i in range(25)]
    check("20 scripts for one account", sum(r["Ok"] for r in got) == 19, sum(r["Ok"] for r in got))
    await asyncio.sleep(1.5)
    names = json.load(open(os.path.join(DIR, "ScriptSettings.json"), encoding="utf-8"))
    check("what was refused is not kept", "Bad" not in names and "s18" in names and "s19" not in names, list(names))


run(main)
