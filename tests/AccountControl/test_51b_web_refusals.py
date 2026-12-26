# seed: team WebServer.AllowLaunchAccount=false WebServer.AllowGetAccounts=false
# signed-in
"""Every web server route with every switch off: refused as before, and nothing is changed."""
from webreplies import *

A, BODY = "Account=beta", {"body": b"changed"}

REQUESTS = [(f"/{route}?{A}&PlaceId=5&JobId=x&Username=x&Field=f&Value=v&Owner=alpha&IncludeCookies=true", more) for route, more in [
    ("GetAccounts", {}), ("GetAccountsJson", {}), ("ImportCookie", BODY), ("ImportCookie", {}), ("GetCookie", {}), ("LaunchAccount", {}), ("FollowUser", {}), ("SetField", {}), ("GetField", {}), ("RemoveField", {}),
    ("SetAlias", BODY), ("GetAlias", {}), ("SetDescription", BODY), ("AppendDescription", BODY), ("GetDescription", {}), ("SetAvatar", {"body": b"{}"}), ("SetAvatar", {"body": b"no"}),
    ("GetLocks", {}), ("GetQueue", {}), ("LockAccount", {}), ("LaunchAndLock", {}), ("UnlockAccount", {}), ("Running", {})]]


async def main():
    compare("switches off", REQUESTS)


run(main)
