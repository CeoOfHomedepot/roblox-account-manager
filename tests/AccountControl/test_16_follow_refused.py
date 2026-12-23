# seed: team JoinTimeoutSeconds=0
# launch: nofollow
"""Summon with Follow when Roblox refuses for a reason that may pass (not joins off): extra tries are used, then the reason is given."""
from lib import *


async def main():
    alpha, = await clients("alpha")

    got = await alpha.req("Hive.Summon", timeout=15, Account="beta", PlaceId="7", Follow="true", Retries="1")
    check("the answer has Roblox's reason and the owner's setting", got["Ok"] is False and "Test refusal." in got.get("Error", "") and '"Friends"' in got.get("Error", ""), got)
    check("it was tried once more first", [e["RetriesLeft"] for e in alpha.events("Relaunching")] == [0])
    got = await alpha.req("Hive.Summon", timeout=15, Group="Farmers", PlaceId="7", Follow="true")
    check("asking for the group next tries another account than the refused one", "epsilon" in got.get("Error", ""), got)
    got = await alpha.req("Hive.Summon", timeout=15, Group="Farmers", PlaceId="7", Follow="true")
    check("and then the one refused longest ago", "beta" in got.get("Error", ""), got)
    check("nothing was launched", "TEST launch of beta" not in log())


run(main)
