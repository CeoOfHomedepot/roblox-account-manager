# seed: team
"""What a script could send as figures to do harm: odd JSON, floods, and names that are not what they seem."""
import json, random, time

from lib import *


async def main():
    gamma, beta = await clients("gamma", "beta")

    async def stats(value, who=gamma):
        return await who.req("Stats", Stats=value if isinstance(value, str) else json.dumps(value))

    odd = {
        "a number too large for a computer": '{"a":1e999}', "a very long whole number": '{"a":' + "9" * 5000 + "}", "NaN": '{"a":NaN}',
        "a comment": '{/**/"a":1}', "text after it": '{"a":1} {"b":2}', "half a character": '{"a":"\\ud800"}', "nested very deep": '{"a":' * 5000 + "1" + "}" * 5000,
        "larger than 64 KB": json.dumps({"a": "x" * 70000}), "nothing": "", "null": "null", "text": '"a"', "single quotes": "{'a':1}",
    }
    for label, bad in odd.items():
        r = await stats(bad)
        check(f"refused: {label}", r["Ok"] is False and r.get("Error"), r)

    for label, good in {"a very long fraction": '{"a":0.' + "1" * 60000 + "}", "300 digits": '{"a":' + "9" * 300 + "}", "next to nothing": '{"a":5e-324}', "less than that": '{"a":1e-999}',
                        "the largest there is": '{"a":1.7976931348623157e308}', "the same name twice": '{"a":1,"a":null,"a":{"b":1},"a":"x"}', "a type name": '{"$type":"System.Object","$ref":"1","__proto__":"x"}'}.items():
        r = await stats(good)
        check(f"accepted: {label}", r["Ok"], r)

    # 13,000 names in one message, over and over, from two accounts: nobody else waits, and nothing piles up
    many = [json.dumps({f"{chr(97 + k)}{i}": i for i in range(4000)}) for k in range(3)]
    start = time.time()
    for _ in range(100):
        await gamma.send("Stats", Stats=random.choice(many))
        await beta.send("Stats", Stats='{"Gold":5e-324}')
    r = await stats({"last": None}, beta)
    check("another account is answered during a flood", r["Ok"] and time.time() - start < 5, time.time() - start)
    r = await stats({"last": None})
    check("and so is the one that floods", r["Ok"], r)

    check("still connected", gamma.ws is not None and gamma.ws.close_code is None)
    check("nothing failed inside Account Control", "failed:" not in log() and "could not be handled" not in log(), [l for l in log().splitlines() if "failed:" in l or "could not be handled" in l][:3])


run(main)
