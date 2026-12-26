# seed: team WebServer.AllowAccountEditing=true WebServer.AllowGetCookie=true
# signed-in
# launch: 1
"""Every web server route with its switch on: the answers are what they were (web_replies.json). Never contacts Roblox."""
from webreplies import *

PLAIN = {}
A = "Account=beta"


def text(body, **headers):
    return {"body": body if isinstance(body, bytes) else body.encode(), "headers": {k.replace("_", "-"): v for k, v in headers.items()}}


REQUESTS = [
    # who may ask
    ("/Running", {"password": False}), ("/Running?x=1", PLAIN), ("/Running/", PLAIN), ("/running", PLAIN), ("/Running", text("body")), ("/favicon.ico", {"password": False}),
    ("/", PLAIN), ("", PLAIN), ("//GetAccounts", PLAIN), ("/v2/GetAccounts", PLAIN), ("/V2/GetAccounts", PLAIN), ("/v2GetAccounts", PLAIN), ("/Nothing", PLAIN), (f"/Nothing?{A}", PLAIN),
    ("/GetAccounts", {"password": False}), ("/GetAccounts", {"password": False, "headers": {"X-RAM-Password": "wrong one"}}), ("/GetAccounts", {"password": False, "headers": {"X-RAM-Password": ""}}),
    ("/GetAccounts?Password=test%20pass%2099", {"password": False}), ("/GetAccounts?password=test+pass+99", {"password": False}), ("/GetAccounts?Password=test%20pass%2099", {"password": False, "headers": {"X-RAM-Password": "wrong one"}}),
    ("/GetAccounts?Password=wrong", PLAIN), ("/GetAccounts", {"password": False, "headers": {"X-RAM-Password": PASSWORD + "9"}}), ("/GetAccounts", {"password": False, "headers": {"X-RAM-Password": PASSWORD.upper()}}),
    ("/GetAccounts", {"headers": {"Origin": "https://example.test"}}), ("/Running", {"headers": {"Origin": "null"}}), ("/GetAccounts", {"headers": {"Sec-Fetch-Site": "cross-site"}}),
    ("/GetAccounts", {"headers": {"Sec-Fetch-Site": "same-origin"}}), ("/GetAccounts", {"headers": {"Sec-Fetch-Site": "none"}}), ("/GetAccounts", {"headers": {"Host": "example.test"}}),
    ("/GetAccounts", {"headers": {"Host": f"127.0.0.1:{WEB}"}}), ("/GetAccounts", {"method": "DELETE"}), ("/GetAccounts", {"method": "HEAD"}),

    # accounts
    ("/GetAccounts", PLAIN), ("/GetAccounts?Group=Farmers", PLAIN), ("/GetAccounts?Group=2%20Farmers", PLAIN), ("/GetAccounts?Group=farmers", PLAIN), ("/GetAccounts?Group=", PLAIN), ("/GetAccounts?Group=Nobody", PLAIN),
    ("/GetAccountsJson", PLAIN), ("/GetAccountsJson?Group=Farmers", PLAIN), ("/GetAccountsJson?Group=Nobody", PLAIN), ("/GetAccountsJson?IncludeCookies=true&Group=Mains", PLAIN), ("/GetAccountsJson?IncludeCookies=True&Group=Mains", PLAIN),
    ("/ImportCookie", PLAIN), ("/ImportCookie", text("   ")), ("/ImportCookie?Cookie=", PLAIN),

    # finding the account
    ("/GetAlias", PLAIN), ("/GetAlias?Account=", PLAIN), (f"/GetAlias?{A}", PLAIN), ("/GetAlias?Account=102", PLAIN), ("/GetAlias?Account=0102", PLAIN), ("/GetAlias?Account=Beta", PLAIN), ("/GetAlias?Account=nobody", PLAIN),
    ("/GetAlias?Account=beta&Account=gamma", PLAIN), ("/GetAlias?account=beta", PLAIN), ("/GetAlias?Account=alpha", PLAIN), (f"/getalias?{A}", PLAIN), (f"/GetAlias/?{A}", PLAIN), (f"/GetAlias?{A}", text("not needed")),
    (f"/GetDescription?{A}", PLAIN), ("/GetDescription?Account=alpha", PLAIN), (f"/GetCSRFToken?{A}", PLAIN),

    # wrong values for routes that would ask Roblox
    (f"/LaunchAccount?{A}", PLAIN), (f"/LaunchAccount?{A}&PlaceId=abc", PLAIN), (f"/LaunchAccount?{A}&PlaceId=99999999999999999999", PLAIN), (f"/LaunchAccount?{A}&PlaceId=abc&FollowUser=true", PLAIN),
    (f"/FollowUser?{A}", PLAIN), (f"/FollowUser?{A}&Username=", PLAIN),
    (f"/BlockUser?{A}", PLAIN), (f"/BlockUser?{A}&UserId=", PLAIN), (f"/BlockUser?{A}&UserId=0", PLAIN), (f"/BlockUser?{A}&UserId=-1", PLAIN), (f"/BlockUser?{A}&UserId=1/../2", PLAIN), (f"/BlockUser?{A}&UserId=%201", PLAIN),
    (f"/UnblockUser?{A}&UserId=+5", PLAIN), (f"/UnblockUser?{A}&UserId=builderman", PLAIN),
    (f"/SetServer?{A}", PLAIN), (f"/SetServer?{A}&PlaceId=1", PLAIN), (f"/SetServer?{A}&JobId=1", PLAIN), (f"/SetServer?{A}&PlaceId=abc&JobId=1", PLAIN),
    (f"/SetRecommendedServer?{A}&PlaceId=abc", PLAIN), (f"/SetRecommendedServer?{A}&PlaceId=0", PLAIN), (f"/SetRecommendedServer?{A}&PlaceId=-5", PLAIN),

    # fields
    (f"/GetField?{A}", PLAIN), (f"/GetField?{A}&Field=Level", PLAIN), (f"/SetField?{A}&Field=Level&Value=12", PLAIN), (f"/GetField?{A}&Field=Level", PLAIN), (f"/GetField?{A}&Field=level", PLAIN),
    (f"/SetField?{A}&Field=Level&Value=", PLAIN), (f"/SetField?{A}&Field=&Value=1", PLAIN), (f"/SetField?{A}&Field=Two%20words&Value=a%3Db%26c%C3%A9%F0%9F%98%80+d", PLAIN), (f"/GetField?{A}&Field=Two+words", PLAIN),
    (f"/SetField?{A}&Field=Lines&Value=a%0D%0Ab%09c", PLAIN), (f"/GetField?{A}&Field=Lines", PLAIN), (f"/RemoveField?{A}", PLAIN), (f"/RemoveField?{A}&Field=Level", PLAIN), (f"/RemoveField?{A}&Field=Level", PLAIN), (f"/GetField?{A}&Field=Level", PLAIN),
    ("/GetAccountsJson?Group=Farmers", PLAIN),

    # alias and description
    (f"/SetAlias?{A}", PLAIN), (f"/SetAlias?{A}", text("")), (f"/SetAlias?{A}", text(" Bee é😀\nnext \"quoted\" ")), (f"/GetAlias?{A}", PLAIN), (f"/SetAlias?{A}", text("x" * 51)), (f"/GetAlias?{A}", PLAIN),
    (f"/SetAlias?{A}", text("caf\u00e9".encode("latin-1"), Content_Type="text/plain; charset=iso-8859-1")), (f"/GetAlias?{A}", PLAIN), (f"/SetAlias?{A}", text("bad charset", Content_Type="text/plain; charset=nonsense")), (f"/GetAlias?{A}", PLAIN),
    (f"/SetAlias?{A}", text(b"\xef\xbb\xbfmarked")), (f"/GetAlias?{A}", PLAIN), (f"/SetAlias?{A}", text(b"\xff\xfe\x41")), (f"/GetAlias?{A}", PLAIN), (f"/SetAlias?{A}", {"body": b"put", "method": "PUT"}), (f"/GetAlias?{A}", PLAIN),
    (f"/SetDescription?{A}", text("one")), (f"/AppendDescription?{A}", text(" two")), (f"/GetDescription?{A}", PLAIN), (f"/AppendDescription?{A}", PLAIN), (f"/SetDescription?{A}", PLAIN),
    (f"/SetDescription?{A}", text("y" * 5001)), (f"/AppendDescription?{A}", text("z" * 4999)), (f"/GetDescription?{A}", PLAIN), ("/AppendDescription?Account=alpha", text("first")), ("/GetDescription?Account=alpha", PLAIN),
    (f"/SetAlias?{A}", text("in parts", Transfer_Encoding="chunked")), (f"/GetAlias?{A}", PLAIN),

    # sizes: 64 KB is allowed (and then too long for a description), more is not
    (f"/SetDescription?{A}", text("w" * 65536)), (f"/SetDescription?{A}", text("w" * 65537)), (f"/SetDescription?{A}", text("w" * 70000, Transfer_Encoding="chunked")), (f"/GetDescription?{A}", PLAIN), ("/Running", text("w" * 70000)),
    ("/GetAccounts", text("w" * 65537)), ("/GetAccounts", {**text("w" * 65537), "password": False}),

    (f"/SetAvatar?{A}", PLAIN), (f"/SetAvatar?{A}", text("not json")), (f"/SetAvatar?{A}", text('{"a":1} more')),

    # accounts working together
    ("/GetLocks", PLAIN), ("/GetQueue", PLAIN), ("/LockAccount", PLAIN), ("/LockAccount?Owner=nobody", PLAIN), ("/LockAccount?Owner=beta", PLAIN), ("/LockAccount?Owner=alpha&Account=gamma", PLAIN), ("/LockAccount?Owner=alpha&Account=nobody", PLAIN),
    ("/UnlockAccount", PLAIN), ("/UnlockAccount?Account=beta", PLAIN), ("/UnlockAccount?Account=beta&Owner=alpha", PLAIN), ("/LockAccount?Owner=alpha&Account=beta&Seconds=600", PLAIN), ("/GetLocks", PLAIN),
    ("/UnlockAccount?Account=beta&Owner=delta", PLAIN), ("/UnlockAccount?Account=beta&Owner=nobody", PLAIN), ("/UnlockAccount?Account=beta&Owner=alpha", PLAIN), ("/LockAccount?Owner=ALPHA&Match=farmer&All=true&Online=true", PLAIN),
    ("/LockAccount?Owner=delta&Group=Farmers&Online=false&Seconds=NaN", PLAIN), ("/LockAccount?Owner=delta&Alias=eps&Seconds=-1&Online=maybe", PLAIN), ("/UnlockAccount?Account=beta", PLAIN), ("/UnlockAccount?Account=epsilon", PLAIN),
    ("/LaunchAndLock?Owner=alpha", PLAIN), ("/LaunchAndLock?Owner=alpha&PlaceId=0", PLAIN), ("/LaunchAndLock?Owner=alpha&PlaceId=x", PLAIN), ("/LaunchAndLock?PlaceId=5", PLAIN), ("/LaunchAndLock?Owner=alpha&PlaceId=5&Account=gamma", PLAIN),
    ("/LaunchAndLock?Owner=alpha&PlaceId=5&JobId=job&Retries=9", PLAIN), ("/GetAccounts", PLAIN),
]


async def main():
    compare("switches on", REQUESTS)

    first, *rest = together("/v2/GetAccountsJson")
    check("sixty at once are all answered, and the same", first[0] == 200 and all(each == first for each in rest), first)

    # a sender that says how much is coming and then hangs up does not hold up the next one
    import socket
    for _ in range(20):
        with socket.create_connection(("localhost", WEB)) as half:
            half.sendall(f"POST /SetAlias?{A} HTTP/1.1\r\nHost: localhost:{WEB}\r\nX-RAM-Password: {PASSWORD}\r\nContent-Length: 50\r\n\r\nabc".encode())
    check("after twenty that hung up it still answers", ask("/Running", password=False)[0] == 200)


run(main)
