# seed: team
# launch: 1
# page: Stats
"""Scripts that make up names without end, and text the window can't draw in every place a script can put it: neither may cost others anything."""
import json, subprocess, tempfile

from lib import *

PILE = "\u0301" * 1900  # on one letter: drawing it ends the whole app


async def main():
    # The app's own code with what would take days to send
    here = os.path.dirname(os.path.abspath(__file__))
    with tempfile.TemporaryDirectory(dir=DIR) as folder:
        done = await asyncio.to_thread(subprocess.run, ["dotnet", "run", os.path.join(here, "stat_days.cs"), "--", os.path.join(DIR, "Roblox Account Manager.dll")], cwd=folder, capture_output=True, timeout=90)
    try:
        days = json.loads(done.stdout.decode())
    except ValueError:
        days = {}
        print(done.stdout.decode(errors="replace")[-1500:], done.stderr.decode(errors="replace")[-1500:])
    check("numbers a file only names do not take the place of real ones", days.get("Room") == 1, days)
    check("after a restart, a script that was given 30 other names has all of those", days.get("Renamed") == 30, days)
    check("one account can't fill the day's file with new names", days.get("MadeUp") == 300 and days["Bad"] == 30, days)
    check("and the others' numbers are still written down", days.get("Others"), days)
    head = days.get("Head", "")
    check("a spreadsheet runs no name as a formula", all(f"'{name}" in head for name in ("=1", " =1", "\t+1", "\u00a0-1", "\u200b@1", "\uff1d1", "\uff0b1", "\uff0d1", "\uff201")) and "'=me" in days["Row"], days)
    check("and other names stay as they are", "'Fine" not in head and "'5" not in head and '"a\tb"' in head and '"a""b"' in head, days)

    alpha, beta = await clients("alpha", "beta")

    async def alive(what):
        await asyncio.sleep(1.2)
        try:
            check(f"the window can draw {what}", (await alpha.req("Stats", Stats='{"Alive": 1}'))["Ok"])
        except Exception as problem:
            check(f"the window can draw {what}", False, problem)
            finish()

    await alpha.req("Stats", Stats=json.dumps({"n" + PILE: 1, "Text": "v" + PILE}))
    await alive("a figure")

    await window("open", "ControlTab")
    for kind in ("CreateLabel", "CreateButton", "CreateTextBox"):
        await alpha.send(kind, Name=kind, Content="z" + PILE, Size="200,30")
        await alive("the text of " + kind)
    for i, pile in enumerate(("\u200d", "\ufe0f", "\u0e49", "\U000E0100")):
        await alpha.send("CreateLabel", Name=f"Other{i}", Content="z" + pile * 1900)
    await alive("other marks")
    await alpha.req("Panel.Create", Name="List", Kind="CreateDropdown", Text="z" + PILE, Options=json.dumps(["\u2764\ufe0f Heal", "z" + PILE]), Value="\u2764\ufe0f Heal")
    await alpha.req("Panel.Set", Name="CreateTextBox", Value="y" + PILE)
    await alive("a list and a new text")
    check("a choice comes back exactly as the script wrote it", (await alpha.req("Panel.Get", Name="List")).get("Value") == "\u2764\ufe0f Heal")

    await alpha.send("SetJobId", Content="j" + PILE)
    await window("select", "alpha")
    await alive("a server id")

    await window("open", "TeamworkTab")
    delta, = await clients("delta")
    check("delta holds beta", (await delta.req("Hive.Claim", Username="beta"))["Ok"])
    waiting = await alpha.ask("Hive.Claim", Username="beta", Description="d" + PILE, Wait="true")
    await delta.ask("Hive.Launch", Account="beta", PlaceId="5", JobId="j" + PILE)
    await asyncio.sleep(1)
    check("alpha waits for it", alpha.answer(waiting) is None)
    await alive("what an account waits for and the activity")

    await alpha.req("Notify", Text="t" + PILE)
    await window("open", "NavLogs")
    await alive("the log")


if __name__ == "__main__":
    run(main)
