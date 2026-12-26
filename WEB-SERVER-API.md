# Web server API

The web server lets scripts and programs control Flam's Account Manager over HTTP: list accounts, launch them, change
their details and share them between scripts.

- [Set it up](#set-it-up)
- [Make a request](#make-a-request)
- [Endpoints at a glance](#endpoints-at-a-glance)
- [Accounts](#accounts)
- [Launching and servers](#launching-and-servers)
- [Alias, description and fields](#alias-description-and-fields)
- [Blocking](#blocking)
- [Avatar](#avatar)
- [Accounts working together](#accounts-working-together)
- [Errors](#errors)
- [Using it from Lua](#using-it-from-lua)

## Set it up

1. Turn on **Settings > General > Advanced > Show advanced settings**.
2. Open the **Developer** tab in Settings. Under **Local web server**, turn on **Enable the web server**.
3. Set a **Password** of at least 6 characters (letters, numbers and spaces only, no space at the start or end). Do not reuse a real password.
4. Turn on only the switches you need (see below).
5. Restart the app. Turning the server on, its port and external connections need a restart. The password and the other switches apply at once.

| Switch | Default | What it allows |
|---|---|---|
| Port | `7963` | |
| Allow GetCookie | Off | Reading account cookies. **Anyone who gets a cookie can take over that account.** |
| Allow GetAccounts | Off | Listing accounts, locks and the waiting line |
| Allow LaunchAccount | Off | Launching, following, locking and unlocking accounts |
| Allow account modification methods | Off | Importing cookies; changing aliases, descriptions, fields and avatars |
| Allow external connections | Off | Requests from other devices on your network |

The password is saved encrypted for your Windows account. On another PC or Windows account it can't be read: set it again there.
A program can no longer read it from `RAMSettings.ini`. A `Password=` line you write there yourself is encrypted at the next start.

The password is also used to make the Account Control (Hive) key. After changing it, click **Get Hive.lua** again.

> Some endpoints have no switch of their own and work with only the password: `GetCSRFToken`, `GetAlias`,
> `GetDescription`, `GetField`, `BlockUser`, `UnblockUser`, `GetBlockedList`, `UnblockEveryone`, `SetServer` and
> `SetRecommendedServer`.

## Make a request

The address is `http://localhost:7963/<Endpoint>`. Names are case-sensitive.

Send the password in the `X-RAM-Password` header. `?Password=` in the address also works, but addresses can end up in logs.

PowerShell:

```powershell
$Headers = @{ 'X-RAM-Password' = 'your password' }
Invoke-RestMethod 'http://localhost:7963/GetAccounts' -Headers $Headers
```

Python:

```python
import requests

reply = requests.get(
    "http://localhost:7963/LaunchAccount",
    params={"Account": "MyAlt", "PlaceId": 4924922222},
    headers={"X-RAM-Password": "your password"},
)
print(reply.status_code, reply.text)
```

**Rules that apply to every request**

- `Account` is a username (exact capitals) or a user id.
- After 30 different wrong passwords in a minute from another device (3000 from this PC), that sender gets 401 for the rest
  of the minute, also with the right password. Sending the same wrong one again does not count.
- `true` for `FollowUser`, `JoinVIP` and `IncludeCookies` has to be in small letters. Python sends `True` with a capital, which
  counts as not given: write `"true"` there.
- URL-encode values that hold spaces or symbols.
- Values go in the address. Where an endpoint takes a **body**, send it with POST, as plain text. The limit is 64 KB.
- A body has to arrive within 30 seconds, and an answer has to be read within a minute. Otherwise the connection is closed.
- Requests sent by web pages are refused, so `fetch()` from a website does not work.
- From another device, use the PC's IP address, such as `http://192.168.1.20:7963/`. A computer name is refused. This is
  plain HTTP, so the password is not encrypted on the network. Never open the port to the internet, and do not
  put a tunnel or proxy on this PC in front of it: everyone who comes through it would count as this PC.
- Endpoints that take `Account` contact Roblox first to check its sign-in, even for something small like `GetAlias`
  (the ones under [Accounts working together](#accounts-working-together) do not). When Roblox cannot be reached they also
  answer 400 `Invalid Account`, after several seconds. Try again later before you treat an account as signed out.

### Plain replies and `/v2/` replies

Without a prefix, the reply is plain text. Put `/v2/` in front of any endpoint to get JSON instead:

```
GET /GetAlias?Account=MyAlt        ->  Farmer 1
GET /v2/GetAlias?Account=MyAlt     ->  {"Success":true,"Message":"Farmer 1"}
```

`Message` is always text. For endpoints that return JSON (such as `GetAccountsJson`), decode the reply, then decode `Message` again.

## Endpoints at a glance

| Endpoint | Needs | Values | Body |
|---|---|---|---|
| `Running` | No password | | |
| `GetAccounts` | Allow GetAccounts | `Group`? | |
| `GetAccountsJson` | Allow GetAccounts | `Group`?, `IncludeCookies`? | |
| `GetCookie` | Allow GetCookie | `Account` | |
| `GetCSRFToken` | Password | `Account` | |
| `ImportCookie` | Account modification | | Cookie |
| `LaunchAccount` | Allow LaunchAccount | `Account`, `PlaceId`, `JobId`?, `FollowUser`?, `JoinVIP`? | |
| `FollowUser` | Allow LaunchAccount | `Account`, `Username` | |
| `SetServer` | Password | `Account`, `PlaceId`, `JobId` | |
| `SetRecommendedServer` | Password | `Account`, `PlaceId`? | |
| `GetAlias` | Password | `Account` | |
| `SetAlias` | Account modification | `Account` | Alias |
| `GetDescription` | Password | `Account` | |
| `SetDescription` | Account modification | `Account` | Description |
| `AppendDescription` | Account modification | `Account` | Text to add |
| `GetField` | Password | `Account`, `Field` | |
| `SetField` | Account modification | `Account`, `Field`, `Value` | |
| `RemoveField` | Account modification | `Account`, `Field` | |
| `BlockUser` | Password | `Account`, `UserId` | |
| `UnblockUser` | Password | `Account`, `UserId` | |
| `GetBlockedList` | Password | `Account` | |
| `UnblockEveryone` | Password | `Account` | |
| `SetAvatar` | Account modification | `Account` | Avatar JSON |
| `GetLocks` | Allow GetAccounts | | |
| `GetQueue` | Allow GetAccounts | | |
| `LockAccount` | Allow LaunchAccount | `Owner`, filters?, `Online`?, `Seconds`? | |
| `LaunchAndLock` | Allow LaunchAccount | `Owner`, `PlaceId`, `JobId`?, `Retries`?, and the same as `LockAccount` | |
| `UnlockAccount` | Allow LaunchAccount | `Account`, `Owner`? | |

`?` means optional.

## Accounts

### Running

`GET /Running` returns `true` while the app is open. It is the only endpoint that needs no password.

### GetAccounts

`GET /GetAccounts?Group=Farmers` returns usernames separated by commas: `MyAlt,MyAlt2`.

Leave out `Group` for every account. The group name must match exactly, including capitals and any number in front.

### GetAccountsJson

`GET /GetAccountsJson?Group=Farmers` returns a list:

```json
[
  {
    "Username": "MyAlt",
    "UserID": 123456,
    "Alias": "Farmer 1",
    "Description": "",
    "Group": "Farmers",
    "CSRFToken": "...",
    "LastUsed": 1798000000.0,
    "Cookie": null,
    "Fields": { "Level": "12" }
  }
]
```

- `LastUsed` is seconds since 1 January 1970, counted in this PC's local time rather than UTC.
- `Cookie` is filled in only with `IncludeCookies=true` **and** Allow GetCookie on. Otherwise it is `null`, with no error.

### GetCookie

`GET /GetCookie?Account=MyAlt` returns the account's cookie.

### GetCSRFToken

`GET /GetCSRFToken?Account=MyAlt` returns a Roblox security token. It is also a simple way to check that an account is still signed in.

### ImportCookie

`POST /ImportCookie` with the cookie as the body adds that account, or renews the sign-in of one already in the list.
Returns `true` or `false`.

`?Cookie=` still works for old scripts, but it puts the cookie in the address.

## Launching and servers

### LaunchAccount

`GET /LaunchAccount?Account=MyAlt&PlaceId=4924922222`

| Value | Meaning |
|---|---|
| `PlaceId` | The game to join. With `FollowUser=true`, the **user id** to follow |
| `JobId` | A server to join. A private server link holding `privateServerLinkCode=` works here too (URL-encode it) |
| `FollowUser` | `true` to join the game that user is in |
| `JoinVIP` | `true` when `JobId` is a private server's access code |

Returns `Launched MyAlt to 4924922222`. The reply comes once Roblox has been started, not once the account is in the game, so allow a long timeout. A
request you stop waiting for is still carried out: do not send it again straight away.

### FollowUser

`GET /FollowUser?Account=MyAlt&Username=SomeFriend` joins the game that user is in. The user's privacy settings must allow it.

### SetServer

`GET /SetServer?Account=MyAlt&PlaceId=4924922222&JobId=<server id>` asks Roblox to put the account in that server. **It does not start Roblox**; use `LaunchAccount` for that.

Returns `Success`, or Roblox's own reply when it accepted the request but gave no join link yet.

### SetRecommendedServer

`GET /SetRecommendedServer?Account=MyAlt&PlaceId=4924922222` does the same as `SetServer`, with a public server that has free slots. It tries up to 11 servers per request and skips ones it tried recently.

Without `PlaceId`, it uses the place on the app's Servers page.

## Alias, description and fields

| Request | Body | Limit |
|---|---|---|
| `GET /GetAlias?Account=MyAlt` | | |
| `POST /SetAlias?Account=MyAlt` | The new alias | 50 characters |
| `GET /GetDescription?Account=MyAlt` | | |
| `POST /SetDescription?Account=MyAlt` | The new description | 5000 characters |
| `POST /AppendDescription?Account=MyAlt` | Text to add at the end | 5000 characters in total |

Text over the limit answers 400 and the old text stays. An empty body answers 404, so these cannot clear a value.

Send text as UTF-8. Windows PowerShell 5.1 does not do so by itself: add `-ContentType 'text/plain; charset=utf-8'` to
`Invoke-RestMethod`, or letters such as ë are lost.

Fields are your own named values, saved with the account:

```
GET /SetField?Account=MyAlt&Field=Level&Value=12
GET /GetField?Account=MyAlt&Field=Level
GET /RemoveField?Account=MyAlt&Field=Level
```

`GetField` returns empty text when the field does not exist.

## Blocking

`UserId` must be a number, not a username.

| Request | Reply |
|---|---|
| `GET /BlockUser?Account=MyAlt&UserId=1` | Roblox's own reply and status code |
| `GET /UnblockUser?Account=MyAlt&UserId=1` | Roblox's own reply and status code |
| `GET /GetBlockedList?Account=MyAlt` | `{"blockedUsers":[{"userId":1}]}` |
| `GET /UnblockEveryone?Account=MyAlt` | `Unblocking Everyone`; it carries on in the background |

## Avatar

`POST /SetAvatar?Account=MyAlt` with JSON as the body. Every part is optional:

```json
{
  "playerAvatarType": "R15",
  "scales": { "height": 1, "width": 1, "head": 1, "depth": 1, "proportion": 0, "bodyType": 0 },
  "bodyColors": { },
  "assets": [ { "id": 1234567 } ]
}
```

`scales`, `bodyColors` and `assets` are passed to Roblox's avatar API as they are, so use the shapes Roblox uses.

The reply only means the change was **attempted**. It does not say whether Roblox accepted it. If the account does not own some of the items, the app shows a window listing them.

## Accounts working together

These share accounts between scripts through Account Control. A script's account (the **owner**) locks a free shared account so nothing else uses it.

Before you use them:

- Account Control must be running (`GetLocks` and `GetQueue` answer without it).
- The owner needs **Can use other accounts** ticked, and the accounts it uses need **Other accounts can use it**.
- If this PC is a member of another PC's team, send these requests to the main PC instead.

### GetLocks

`GET /GetLocks` returns a list of the accounts that work together:

| Key | Meaning |
|---|---|
| `Name`, `UserId`, `Group`, `Alias`, `Description` | The account |
| `Online`, `Ready`, `Joining` | Connected to Account Control; reported ready; launched for its owner and still joining |
| `JobId` | The server it is in, or empty |
| `Shared`, `CanUseOthers` | Its two switches in Account Control |
| `Pc` | The other PC it is on, or empty for this one |
| `LockedBy` | Who holds it, or empty |
| `HeldSeconds` | How long it has been held |
| `SecondsLeft` | Time left on the lock; `-1` means no time limit |
| `Free` | Whether it can be locked now |
| `Mine`, `Self` | Always `false` here; they are for Hive scripts |

### GetQueue

`GET /GetQueue` returns who is waiting in line, oldest first, with `Position`, `Owner`, `For`, `Launch` and `WaitedSeconds`. `Mine` is always `false` and `Ticket` always empty here. Web requests never wait in line themselves.

### LockAccount

`GET /LockAccount?Owner=MainAccount&Group=Farmers&Seconds=600` locks a free shared account and returns its username.

| Value | Meaning |
|---|---|
| `Owner` | The account that will hold the lock. Required |
| `Account` | A username (not a user id) |
| `Group` | A group; a number in front of the group's name can be left out |
| `Alias` | The whole alias |
| `Description` | Part of the description |
| `Match` | Any of the above |
| `All` | `true` if every filter must fit. Otherwise one is enough |
| `Online` | `true` or `false` to take only accounts that are, or are not, connected |
| `Seconds` | Free it again after this long, up to 24 hours. Left out: no time limit |

Filters ignore capitals. With no filter, any free shared account is used.

### LaunchAndLock

`GET /LaunchAndLock?Owner=MainAccount&Match=farmer&PlaceId=4924922222` locks an account as above, launches it and returns its username.

- `PlaceId` is required and `JobId` is optional.
- `Retries` (0 to 5) tries a failed launch again. Left out, it uses the setting in Account Control.
- The reply comes before the launch finishes. If the launch fails, the account is freed again and the Teamwork tab says so.
- Over the launches-per-minute limit (6 by default, for each owner), it answers 429 and locks nothing.

### UnlockAccount

`GET /UnlockAccount?Account=Farmer1&Owner=MainAccount` frees an account and returns its username. **This closes that account's Roblox.**

Without `Owner`, or with an empty one, it is freed whoever holds it.

## Errors

| Code | Usual reason |
|---|---|
| 200 | It worked |
| 400 | A missing or wrong value, an alias or description over its limit, a signed-out account, a failed launch, or a refused lock. The reply says which |
| 401 | Wrong password, password under 6 characters, a switch that is off, or an outside connection that is not allowed |
| 403 | The request came from a web page |
| 404 | No such endpoint (400 `Empty Account` when the request has no `Account`), or a value or body it needs is missing |
| 413 | The body is over 64 KB |
| 429 | Too many `LaunchAndLock` launches in a minute |
| 500 | Blocking failed before Roblox answered, or something went wrong inside the app (its log says what) |
| 503 | The app is already busy with 450 requests that wait for something, or, for `LaunchAccount` and `FollowUser`, with 250 of those two. Nothing was done: try again later |

`BlockUser`, `UnblockUser` and `GetBlockedList` can also return any code Roblox gives.

Any error reply from the app also carries its message in the `ws-error` header (up to 1024 characters). `/v2/` often
gives a fuller message than the plain reply.

Windows itself refuses some damaged requests before the app sees them, such as a POST without a length (411), a far too long
address (414) or a wrong host name (400). Those replies are HTML and have no `ws-error`.

## Using it from Lua

[`RAMAccount.lua`](RAMAccount.lua) has a function for every endpoint except `Running`. It needs an environment with an HTTP `request` function.

```lua
local Account, Settings = loadstring(readfile('RAMAccount.lua'))()

Settings:SetPort('7963')
Settings:SetPassword('your password')

local Alt = Account.new('MyAlt') -- false when the account is not found or signed out

if Alt then
    Alt:SetAlias('Farmer 1')
    Alt:SetField('Level', 12)
    Alt:LaunchAccount(4924922222)
end

for _, Name in ipairs(Account.GetAccounts('Farmers') or {}) do
    print(Name)
end
```

Functions return `false` when the web server refuses the request.

Every other script in the same Roblox client, and every program you run on this PC, can read this password. Turn on only the switches you need, and leave
Allow GetCookie off.
