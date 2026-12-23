# seed: team StatRules=hostile
# launch: 1
# page: Stats
"""Rules against a script that wants them to act without end, two rules for one account, and a number no rule can have."""
import asyncio
import json

from lib import *


async def stat(client, text=None, **figures):
    return await client.req("Stats", Stats=text or json.dumps(figures))


def ran(client):
    return [m for m in client.inbox if m.startswith("execute ")]


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")
    launches = lambda: log().count("TEST launch of beta")

    # Two rules launch beta again, and both apply at the same moment
    await stat(beta, Gold=5000, State="stuck")
    for odd in ('{"Gold": NaN}', '{"Gold": Infinity}', '{"Gold": 1e999}', '{"Gold": -1e308}', '{"Gold": %s}' % ("9" * 300), '{"Gold": {"a": 1}}'):
        await stat(gamma, odd)

    # The figure goes away and comes back, again and again
    for _ in range(6):
        await stat(alpha, Gold=5000)
        await asyncio.sleep(2.2)
        await stat(alpha, Gold=None)
        await asyncio.sleep(2.2)
    check("a figure that goes away and comes back does not run the script each time", len(ran(alpha)) == 1, len(ran(alpha)))
    check("two rules that apply together launch the account once", launches() == 1, log()[-1500:])
    for _ in range(3):
        await stat(beta, Gold=None, State=None)
        await asyncio.sleep(2.2)
        await stat(beta, Gold=5000, State="stuck")
        await asyncio.sleep(2.2)
    await asyncio.sleep(2)
    check("nor is it launched each time", launches() == 1, launches())
    told = open(os.environ["RAM_TEST_DISCORD"], encoding="latin-1").read()
    check("odd numbers tell at most once", told.count("Gold is above") == 1, told)


run(main)
