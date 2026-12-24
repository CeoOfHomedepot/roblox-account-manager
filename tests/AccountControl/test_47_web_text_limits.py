# seed: team WebServer.AllowAccountEditing=true
# signed-in
"""The web server's SetAlias, SetDescription and AppendDescription say so when a text is too long to save, and leave the old one."""
import json, urllib.error, urllib.parse, urllib.request

from lib import *


def send(method, body=None, v2=True):
    url = f"http://localhost:{os.environ.get('RAM_TEST_WEB', '7999')}/{'v2/' if v2 else ''}{method}?Account=beta"
    request = urllib.request.Request(url, None if body is None else body.encode(), {"X-RAM-Password": "test pass 99"})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            code, text = response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        code, text = error.code, error.read().decode()
    if not v2: return code, text
    reply = json.loads(text)
    return code, reply["Success"], reply["Message"]


async def main():
    check("an alias of exactly 50 characters is saved", send("SetAlias", "a" * 50)[:2] == (200, True) and send("GetAlias")[2] == "a" * 50)
    code, ok, message = send("SetAlias", "b" * 51)
    check("one of 51 is refused, and the reply says why", (code, ok) == (400, False) and "51" in message and "50 at most" in message, message)
    check("the old alias is still there", send("GetAlias")[2] == "a" * 50)
    check("without /v2/ it is refused too", send("SetAlias", "b" * 51, v2=False) == (400, "Alias too long"))

    check("a description of exactly 5000 characters is saved", send("SetDescription", "c" * 5000)[:2] == (200, True) and send("GetDescription")[2] == "c" * 5000)
    code, ok, message = send("SetDescription", "d" * 5001)
    check("one of 5001 is refused", (code, ok) == (400, False) and "5001" in message, message)
    code, ok, message = send("AppendDescription", "e")
    check("so is adding to a full one", (code, ok) == (400, False) and "5001" in message, message)
    check("the old description is still there", send("GetDescription")[2] == "c" * 5000)
    check("without /v2/ both are refused too", send("SetDescription", "d" * 5001, v2=False) == send("AppendDescription", "e", v2=False) == (400, "Description too long"))

    send("SetDescription", "f" * 4999)
    check("adding up to exactly 5000 works", send("AppendDescription", "g")[:2] == (200, True) and send("GetDescription")[2] == "f" * 4999 + "g")
    check("an empty text is still a 404", send("SetAlias", "")[0] == 404)


run(main)
