"""What the web server answers to a fixed list of requests, compared with web_replies.json.

That file was recorded from the app itself, so it catches any change in what scripts get: code, ws-error header, type and
body. After a wanted change, record it again with RAM_RECORD=1 set and look at the difference in git."""
import concurrent.futures, http.client, re

from lib import *

SAVED = os.path.join(os.path.dirname(os.path.abspath(__file__)), "web_replies.json")
RIGHT = {"X-RAM-Password": PASSWORD}


def ask(path, body=None, headers=None, method=None, password=True):
    """One request, as written: nothing is encoded or added but the password."""
    connection = http.client.HTTPConnection("localhost", WEB, timeout=20)
    try:
        connection.request(method or ("GET" if body is None else "POST"), path, body, {**(RIGHT if password else {}), **(headers or {})}, encode_chunked=bool(headers and "Transfer-Encoding" in headers))
        reply = connection.getresponse()
        return [reply.status, reply.getheader("ws-error"), reply.getheader("Content-Type"), re.sub(r'("(?:HeldSeconds|SecondsLeft|WaitedSeconds)\\?": ?)[\d.]+', r"\1N", reply.read().decode("utf-8", "replace"))]
    except (http.client.HTTPException, OSError) as error:
        return ["no answer", type(error).__name__, None, ""]
    finally:
        connection.close()


def compare(part, requests):
    """requests: a list of (path, other arguments of ask). Asked in order, and each both plain and with /v2/ in front."""
    got = {}
    for path, more in requests:
        for front in ("", "/v2"):
            name = f"{len(got):03} {front}{path[:90]} {json.dumps({k: str(v)[:60] for k, v in more.items()})}".replace(f":{WEB}", ":PORT")  # differs by slot
            got[name] = ask(front + path, **more)

    saved = json.load(open(SAVED, encoding="utf-8")) if os.path.exists(SAVED) else {}

    if os.environ.get("RAM_RECORD"):
        saved[part] = got
        with open(SAVED, "w", encoding="utf-8", newline="\n") as file:
            json.dump(saved, file, indent=1, ensure_ascii=False)
            file.write("\n")

    wanted = saved.get(part, {})
    check("the same requests were recorded", list(wanted) == list(got))
    for name, reply in got.items():
        check(name, wanted.get(name) == reply, {"now": reply, "recorded": wanted.get(name)})


def together(path, count=60):
    """The same request many times at once: every one is answered, the same way."""
    with concurrent.futures.ThreadPoolExecutor(20) as pool:
        return list(pool.map(lambda _: ask(path), range(count)))
