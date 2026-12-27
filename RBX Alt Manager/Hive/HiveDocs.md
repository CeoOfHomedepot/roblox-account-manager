# Hive

Hive.lua connects a Roblox account to Account Control, and gives the scripts of that account the functions on this page.

After each name comes what it is, and after a function what it returns. With a `?` you may leave it out, or there may be nothing.

* **1.** Add your accounts on the Account Control page and start it.
* **2.** Set a web server password of at least 6 characters (Settings page, Developer tab, Local web server).
* **3.** Click **Get Hive.lua** on Account Control's Settings tab and put the file in the autoexec folder of your script tool.
* **4.** Launch an account. It shows as online in the list as soon as its Hive.lua has connected.

## Hive.Connected
### Fires when this account is connected to Account Control, each time again
```lua
Hive.Connected:Connect(function()
	Hive:Log('Ready in server', game.JobId)
end)
```

## Hive.Disconnected
### Fires when the connection has ended. Hive connects again by itself, unless `Hive:Stop()` was called

## Hive.MessageReceived (Message: string)
### Fires for every message from the app, with its text. For a command of your own `Hive:AddCommand` is easier
```lua
local function GoHome(Text)
	if Text == 'come home' then print('Going home') end
end

Hive.MessageReceived:Connect(GoHome)
```

## Hive:Connect(Host: string?)
### Hive.lua does this itself when it runs, so you rarely need it. It keeps the account connected and does not return while it does. Host is an address with a port; without one it is the port saved in your Hive.lua, or else `localhost:5242`. A connection to another PC needs "Allow external connections" in Account Control there. It is not encrypted, so only use it in a network you trust, or make the PCs one team (see "Several PCs as one team"), which is encrypted
### Your Hive.lua holds the key of this PC, and every client has to send it. The key is worked out from the web server password, but the password cannot be read from it. Without a password of at least 6 characters every client is refused. After you change the password, click "Get Hive.lua" again and replace the file. Web pages are always refused, whatever they send
### The file keeps itself up to date: each time it runs it asks the app on your PC for the newest script, never the internet. While the app is closed, the copy inside the file runs. Files saved before this existed cannot do it. Account Control says so when an account still uses one: replace that file once
```lua
task.spawn(function() Hive:Connect('192.168.1.20:5242') end)
```

## Hive:Stop()
### Disconnects this account for good: it does not connect again until Hive.lua runs again

## Hive:Send(Command: string, Payload: table?)
### Sends a command to the app, for what has no function of its own. The values in Payload must be plain (text, numbers, true or false), and the whole message may be 256 KB at most. It is an error while the account is not connected
```lua
Hive:Send('Log', { Content = 'Sent by hand', Kind = 'Warning' })
```

## Hive:Log(...: any)
### Writes a line in the Output tab, after the name of the account. Several values become one line with a space between them
```lua
Hive:Log('Gold:', 1500, 'in', game.PlaceId)
```
## Hive:Warn(...: any)
### The same as Hive:Log, as a warning: yellow in the Output tab, where you can filter for information, warnings and errors. In scripts you run under Scripts, Executor, `print` and `warn` do the same as these two


## Hive:Echo(Message: string)
### Sends a text to every connected account, the one that calls it too. They get it as a command (see AddCommand) and in `Hive.MessageReceived`
### Texts that start with `execute`, `hive:` or `ElementChanged:` are not passed on: no account can make the others run code, or pretend to be the app
```lua
Hive:AddCommand('meet', function(Where) print('Meeting at', Where) end)
Hive:Echo('meet the bridge')
```

## Hive:CreateButton(Name: string, Content: string, Size: table?, Margins: table?, Extra: table?)
### Puts a button in the Control tab with Content on it. Use OnButtonClick to do something when it is clicked
### Name has only letters and digits. No two controls can have the same one: a second with that name is ignored. Size is `{ width, height }`, each 0 to 2000, and Margins is `{ left, top, right, bottom }`, each -2000 to 2000. Extra is a table of more values to send along; you will hardly need it
### A text may have 10,000 characters and 200 lines, and the panel holds 200 controls. An account's controls go away when it connects again or leaves Account Control. All of this counts for the other controls below too
```lua
Hive:CreateButton('Sell', 'Sell everything', { 120, 30 }, { 5, 5, 5, 5 })
Hive:OnButtonClick('Sell', function() print('Selling') end)
```

## Hive:CreateTextBox(Name: string, Content: string, Size: table?, Margins: table?, Extra: table?)
### A box to type in, with Content in it at first
```lua
Hive:CreateTextBox('Target', 'Nobody', { 150, 24 })
```

## Hive:CreateNumeric(Name: string, Value: number, DecimalPlaces: number?, Increment: number?, Size: table?, Margins: table?)
### A box for a number. DecimalPlaces is how many digits it shows after the point (0 unless you say otherwise), Increment how much the arrow keys and the mouse wheel change it (1 unless you say otherwise)
```lua
Hive:CreateNumeric('Price', 2.5, 1, 0.5)
```

## Hive:CreateLabel(Name: string, Content: string, Size: table?, Margins: table?, Extra: table?)
### A text that the user cannot change. `Hive:SetText` gives it another one
```lua
Hive:CreateLabel('Info', 'Waiting for the round')
```

## Hive:NewLine()
### What you make after this starts a new row
```lua
for Row = 1, 3 do
	Hive:CreateLabel('Row' .. Row, 'This is row ' .. Row)
	Hive:NewLine() -- the next one goes below it
end
```

## Hive:WaitForMessage(Header: string, Message: string?, Payload: table?): string
### Waits for a message that begins with Header and returns the rest of it. With Message, that command is sent to the app first, with Payload. There is no time limit: when no such message comes, it waits for ever. Only with Message it returns nil when the account is not connected, or loses the connection before the answer
```lua
local Where = Hive:WaitForMessage('meet ')
```

## Hive:GetText(Name: string): string
### What a control holds right now, as text. It is empty when there is no control with that name, and nil when the connection is lost meanwhile
```lua
print('The target is', Hive:GetText('Target'))
```
## Hive:Screenshot(Options: table?): table?
### Takes a picture of the Roblox window of the account that calls it and returns it, for example to send to an AI that looks at pictures. Returns nil and the reason when it could not
### The result has `Data` (the picture as base64 text), `MediaType` (`image/jpeg` or `image/png`), `Width` and `Height`
### `MaxSize` is the longest side in pixels (1280 unless you change it, 64 to 3840): a larger window is scaled down, a smaller one is left as it is. `Format` is `'jpeg'` (the default) or `'png'` (exact, but several times larger). `Quality` is 1 to 100 for jpeg (80 by default)
### Only that one window is in the picture, never the rest of your screen, and an account can only take its own. The window does not have to be in front: other windows may cover it. A minimized one is opened behind your other windows for a moment and minimized again
### The account has to be launched from the account manager, so that it knows which window is whose. The call waits for the picture: usually well under a second, a few seconds for a minimized window, longer when many accounts ask at once, as they take turns. It fails when its turn has not come after 25 seconds, or when this account is already having one taken: wait a moment and ask again
### A large png can be several megabytes, which may be more than your executor or AI service takes in one go. Keep to jpeg, or a smaller `MaxSize`, if it fails
### Example
```lua
local Shot, Why = Hive:Screenshot({ MaxSize = 1024 })

if not Shot then return Hive:Log('No screenshot:', Why) end

-- Most AI services take the base64 text and the media type, or both in one address like this
local Address = 'data:' .. Shot.MediaType .. ';base64,' .. Shot.Data

-- request is your executor's own function for web requests. Fill in the address, headers and body your AI service asks for
local Question = { image = Address, question = 'What is happening in this game?' }
local Json = game:GetService('HttpService'):JSONEncode(Question)
local Answer = request({ Method = 'POST', Url = 'https://your-ai-service/...', Headers = { ['Content-Type'] = 'application/json' }, Body = Json })
```

## Hive:SetRelaunch(Seconds: number)
### How long this account may go without a sign of life before Auto Relaunch starts it again. It is a timeout, not a timer: an account that is connected gives a sign every second, and is never relaunched because of it
### Without it the "Relaunch delay" setting counts. It lasts until the account connects again or is relaunched, so call it in each session. Less than 1 is ignored, and with "Use the presence API" turned on it is not used
```lua
Hive:SetRelaunch(300) -- this game takes long to load
```

## Hive:SetAutoRelaunch(On: boolean)
### Turns this account's Auto Relaunch on or off
```lua
Hive:SetAutoRelaunch(false) -- done for today
```

## Hive:SetPlaceId(PlaceId: number)
### The place Auto Relaunch launches this account into

## Hive:SetJobId(JobId: string)
### The server of that place it is launched into
```lua
Hive:SetPlaceId(game.PlaceId)
Hive:SetJobId(game.JobId)
```

## Hive:AddCommand(Name: string, Function: function)
### Adds a command of your own. It comes from the Command box in the Control tab, or from an account that uses `Hive:Echo`. The function gets the text after the name, or the name itself when nothing comes after it. A name has one function: a second one takes the place of the first
```lua
Hive:AddCommand('speed', function(Text)
	Player.Character.Humanoid.WalkSpeed = tonumber(Text) or 16
end)
```

## Hive:RemoveCommand(Name: string)
### Takes a command away again

## Hive:OnButtonClick(Name: string, Function: function)
### Calls the function when the button with that name is clicked. A click goes to the accounts that are ticked in the list, so tick the ones that have to hear it
```lua
Hive:OnButtonClick('Sell', function() Hive:Log('Sold') end)
```

## Hive.ShutdownTime: number = 45
### How many seconds after Roblox's disconnect screen the game is closed, so that Auto Relaunch can start it again
```lua
Hive.ShutdownTime = 10
```

## Hive.ShutdownOnTeleportError: boolean = true
### With false, a teleport that fails does not close the game: the account stays where it is, and Hive connects again

## NoShutdown: boolean = true
### Set this global to keep the game open on every disconnect screen
```lua
getgenv().NoShutdown = true
```
# More controls for the panel

These have a name (letters and digits only), a text, and a value that the user and your script can both change. They sit in the
panel with the older ones, and go away with them. When several accounts run the same script, the first to make a control owns it:
only that account's script can change or remove it, but that account and every ticked one hear what the user does with it.

## Hive:CreateToggle(Name: string, Text: string, On: boolean?)
### A switch
```lua
Hive:CreateToggle('Farm', 'Farm gold', true)
Hive:OnChanged('Farm', function(On) _G.Farming = On end)
```

## Hive:CreateDropdown(Name: string, Text: string, Options: table, Selected: string?)
### A list to choose from, of at most 100 texts of 100 characters
```lua
Hive:CreateDropdown('Area', 'Area to farm', { 'Forest', 'Cave', 'Desert' }, 'Cave')
```

## Hive:CreateSlider(Name: string, Text: string, Minimum: number, Maximum: number, Value: number?, Step: number?)
### A slider for a number. Step is 1 unless you say otherwise
```lua
Hive:CreateSlider('Speed', 'Walk speed', 16, 100, 32)
Hive:OnChanged('Speed', function(Speed) Player.Character.Humanoid.WalkSpeed = Speed end)
```

## Hive:CreateProgress(Name: string, Text: string, Value: number?)
### A bar from 0 (empty) to 1 (full)
```lua
Hive:CreateProgress('Quest', 'Quest progress')
Hive:SetValue('Quest', 0.4)
```

## Hive:OnChanged(Name: string, Function: function)
### Calls the function with the new value when the user changes a control, also a text or number box (as text, use `tonumber`). It is not called when a script changes it. Dragging a slider or typing calls it a moment later, with the newest value

## Hive:GetValue(Name: string): (any, string)
### The value now: true or false for a toggle, a number for a slider or progress bar, otherwise text. nil and the reason when there is no such control

## Hive:SetValue(Name: string, Value: any)
### Changes the value, also what is in a text or number box. A number that does not fit becomes the nearest that does, and a text that is not in a list becomes its first. Texts are one line of at most 2000 characters

## Hive:SetText(Name: string, Text: string)
### Changes what a control says, also a button or label, or what is in a text or number box. It is one line of at most 200 characters. Call it as often as you like: only the newest is shown
```lua
Hive:CreateLabel('Status', 'Starting...')
Hive:SetText('Status', 'Farming in the Forest')
```

## Hive:SetOptions(Name: string, Options: table)
### Changes what a list has to choose from. What was chosen stays, if it is still there

## Hive:RemoveElement(Name: string)
### Takes one of this account's controls away, and ends what OnChanged and OnButtonClick do for it: use those again after you make one with the same name

# Accounts working together

Accounts can message each other, and one account can take another for itself (lock it), launch it, wait until it is
ready, and give it back. Account Control is the referee: it alone decides who holds an account, so two accounts can never
end up with the same one.

Nothing here works until you allow it. Select accounts in Account Control and, on the Control tab, tick:

* **Can use other accounts**: its scripts may lock, launch and close the shared accounts.
* **Other accounts can use it**: it is shared, so those accounts may lock, launch and close it.

Accounts with either box ticked can message each other. The **Teamwork** tab shows every account that takes part, who
holds it, what it is doing (launching, joining, ready), who is waiting in line, and a list of everything that happens.
There you can also free a lock or take a request out of the line by hand (right-click), and send the ticked accounts a
message. The rules below are set in the Settings tab.

## When a lock ends
### A lock is freed when
* its owner releases it,
* its time limit runs out (only if the owner asked for one with `Seconds`),
* the account was launched for its owner but did not connect in time and no tries are left ("Time to join after a launch", 120 seconds unless you change it),
* its owner has been disconnected, crashed or frozen for longer than "Keep locks while the owner is away" (60 seconds; a teleport or rejoin reconnects well within that),
* you free it by hand, untick one of the boxes, or remove the account.

### Whenever an account is freed, for any of those reasons, its Roblox is closed. That includes an account that was already in a game when it was locked
### Auto relaunch leaves these accounts alone: an account other accounts can use, or one that is locked, is never relaunched by Account Control. It is launched when a script asks for it
### Locks survive a restart of the app or of Account Control. When it starts again each owner has the "owner is away" time (at least half a minute) to connect again; if it does not, its accounts are freed

## Hive:Claim(Who: (string | table)?, Options: table?): string?
### Locks a free shared account for this account. Returns its name, or nil and the reason
### `Who` is a username, or a table of what to look for: `Username`, `Group`, `Alias`, `Description`, or `Match` (looks in all four). Names, groups and aliases must be the whole text, a description only has to contain it, capital letters do not matter. An account fits when one of the things you gave fits; add `All = true` to need every one
### `Online = false` only takes an account that is not in a game, `Online = true` only one that is. `Seconds = 600` frees it by itself after that long. `Wait` waits in line (see below)
```lua
local Any = Hive:Claim()
local Bob = Hive:Claim('Bob')
local Farmer, Why = Hive:Claim({ Group = 'Farmers', Online = false })
```

## Hive:Summon(Who: (string | table)?, PlaceId: number?, JobId: string?, Options: table?): string?
### Finds a free shared account the same way as Claim, locks it and launches it, in one step. Without a PlaceId it joins this account's own server. An account that is not in a game is taken first
### Summon returns the account's name once Roblox has started. `Hive.AccountConnected` fires when it is actually in the game, and `Hive:WaitUntilReady` waits until its script says it is set up
### `Retries = 2` (0 to 5, in `Who` or `Options`) tries the launch that many more times when it fails or the account never joins; each time `Hive.Relaunching` fires. Without it the number from the Settings tab is used. When no tries are left the account is freed and you get the reason (from Summon if the launch failed, from `Hive.LockLost` with "it never joined" if it never connected)
### `Follow = true` (in `Who` or `Options`) joins this account through its Roblox profile, like the Join button there, instead of by place and server. Use it for games that do not let players in the usual way. PlaceId and JobId are then not used
### Following depends on who can join this account (its privacy setting on Roblox; right-click the account, Account utilities, to change it). When its joins are off, or Roblox refuses for another reason, Roblox is not started, the account is freed (so if it was in a game already, that Roblox is closed), and Summon returns nil and the reason. With joins off the `Retries` are not used, as trying again would not help
```lua
local Follower, Why = Hive:Summon({ Username = 'Bob', Follow = true })

if not Follower then Hive:Log('Could not follow:', Why) end
```
```lua
local Helper, Why = Hive:Summon({ Description = 'gold farmer', Retries = 2 })

if Helper then
	if Hive:WaitUntilReady(Helper, 180) then
		Hive:SendTo(Helper, 'follow me')
	else
		Hive:Release(Helper) -- it never got ready: give it back (its Roblox is closed)
	end
end
```

## Waiting in line
### Add `Wait = true` to Claim or Summon and, when every account that fits is in use, the call waits in line instead of failing. The line is first come, first served: when an account is freed (and its Roblox closed), it goes to whoever has waited longest for an account like it. The call returns the account's name once it is locked (and for Summon, launched) for you
### `Wait = 30` gives up after 30 seconds. It still fails straight away when no shared account fits at all
### It works the same whether many accounts want one of a group or all want the same single account
### A script that is stopped while it waits leaves the line. An account that comes for it all the same is freed again, unless another script of this account uses it or asks for it
```lua
-- ten accounts can all run this; each gets a farmer as one comes free
local Farmer, Why = Hive:Claim({ Group = 'Farmers', Wait = true })

-- wait at most a minute for Bob, then launch him here
local Bob, Why = Hive:Summon('Bob', nil, nil, { Wait = 60 })
```

## Hive:LeaveQueue(Ticket: string?): number
### Stops waiting. Call it from another thread (a button, a timer): every waiting Claim and Summon of this account returns nil and 'You left the line.' With a ticket only that one leaves. A script that disconnects, crashes or freezes leaves the line by itself
```lua
task.delay(120, function() Hive:LeaveQueue() end) -- stop waiting after two minutes, whatever happens
```

## Hive:GetQueue(): table
### The line, oldest first. Each entry has `Position`, `Owner`, `For`, `Launch`, `Mine`, `Ticket` and `WaitedSeconds`

## Hive:Launch(Account: string, PlaceId: number?, JobId: string?, Retries: number?): boolean
### Launches an account this one holds. Without a PlaceId it joins this account's own server. If the launch fails (after its tries) the account stays yours, so you can try again; if Roblox starts but the account never connects and no tries are left, it is freed and `Hive.LockLost` fires with "it never joined"
### A script may only ask for so many launches a minute ("Launches per minute, per account", 6 unless you change it). Over that, Launch and Summon fail with the seconds to wait; a Summon with `Wait` waits for it in line instead

## Hive:SetReady(Ready: boolean? = true): boolean
### For the account that is being used: tells whoever holds it that its script is set up and ready to work. Call it once your script has loaded what it needs. `Hive:SetReady(false)` takes it back. It is cleared by itself when the account disconnects or is freed
```lua
-- in the farmer's script
Hive.Claimed:Connect(function(Owner) print('working for', Owner) end)

-- ... load the game, find the farm spot ...
Hive:SetReady()
```

## Hive:WaitUntilReady(Account: string, Seconds: number? = 120): boolean
### Waits until an account this one holds has called `Hive:SetReady()`. Returns true, or false and why not: it was taken away, it is not yours, or the time ran out

## Hive:Close(Account: string): boolean
### Closes the Roblox of an account this one holds. It stays locked

## Hive:Release(Account: string?): boolean
### Frees an account this one holds, or every one it holds when no name is given. Its Roblox is closed

### Launches that scripts ask for go one at a time, with the same pause between them as the app's own launches ("Wait between accounts" in Settings, Launching), so several accounts never start Roblox in the same second

## Hive:GetAccounts(): table
### Every account that takes part can read this list, the group, alias and description of each account included, so do not keep anything private in the alias or description of an account that takes part
### The accounts that work together. Each one has `Name`, `UserId`, `Group`, `Alias`, `Description`, `Online`, `Ready`, `Joining` (launched for its owner, not connected yet), `JobId`, `Pc` (the PC it is on when several work as one team, empty for one on the main PC), `Shared`, `CanUseOthers`, `LockedBy`, `HeldSeconds`, `SecondsLeft` (-1 without a time limit), `Mine`, `Free` and `Self`
```lua
for _, Each in ipairs(Hive:GetAccounts()) do
	if Each.Free and Each.Group == 'Farmers' then print(Each.Name, 'is free') end
end
```

## Hive:SendTo(Account: string, Message: string | table): boolean
### Sends a message to one account. Returns true, or false and the reason

## Hive:Broadcast(Message: string | table): number
### Sends a message to every other connected account that works with others. Returns how many got it

## Hive.AccountMessage: signal
### Fired with (From, Content) when another account sends this one a message. A message is only ever text or a table: it cannot make an account run a script unless your own script chooses to. A message typed into the Teamwork tab arrives with "Account Control" as From
```lua
Hive.AccountMessage:Connect(function(From, Content)
	print(From, 'says', Content)
end)
```

## Other signals
### For the account that is being used
* `Hive.Claimed` (By): another account locked this one
* `Hive.Released` (By, Reason): this account is free again (its Roblox is about to be closed)

### For the account that holds others
* `Hive.AccountConnected` (Account, JobId): an account this one holds is in a game and connected
* `Hive.AccountDisconnected` (Account): it went away
* `Hive.AccountReady` (Account, Ready): it called `Hive:SetReady`
* `Hive.Relaunching` (Account, Reason, RetriesLeft): its launch failed or it never joined, and it is being launched again
* `Hive.LockLost` (Account, Reason): it was taken away (time ran out, it never joined, freed by hand, no longer allowed)
* `Hive.Queued` (Position, For, Ticket): a Claim or Summon with Wait joined the line

## A whole example
### A leader that keeps three farmers working, replacing any that it loses
```lua
local Wanted, Mine = 3, {}

local function Hire()
	while true do
		local Farmer = Hive:Summon({ Group = 'Farmers', Wait = true, Retries = 2 })

		if not Farmer then task.wait(10) continue end -- nobody to hire, or left the line: try again in a while

		Mine[Farmer] = true -- from here on, losing it (see below) hires a replacement

		if Hive:WaitUntilReady(Farmer, 180) then
			Hive:SendTo(Farmer, 'farm')
			return
		end

		-- It never got ready. If it is still ours give it back and look for another; if it was taken away meanwhile,
		-- LockLost has already started a replacement.
		if not Mine[Farmer] then return end

		Mine[Farmer] = nil
		Hive:Release(Farmer)
	end
end

Hive.LockLost:Connect(function(Farmer)
	if Mine[Farmer] then
		Mine[Farmer] = nil
		task.spawn(Hire) -- get a replacement
	end
end)

for _ = 1, Wanted do task.spawn(Hire) end
```

## From outside Roblox (the web server)
### The same things are available to other programs through the web server, with its password (RAMAccount.lua has functions for them). Account Control must be running
* `GET /GetLocks` lists the accounts that work together and who holds each (needs "Allow GetAccounts").
* `GET /GetQueue` lists who is waiting in line and for what (needs "Allow GetAccounts"). Requests through the web server do not wait in line themselves.
* `GET /LockAccount?Owner=Name&Group=Farmers` locks a free shared account for `Owner` and returns its name (needs "Allow LaunchAccount", like everything below that acts on accounts). It takes `Account` (a username), `Group`, `Alias`, `Description`, `Match`, `All`, `Online` and `Seconds`, like Hive:Claim.
* `GET /LaunchAndLock?Owner=Name&Match=farmer&PlaceId=123&JobId=...` does the same and launches it (needs "Allow LaunchAccount"). `Retries` works as for Summon. Over the launches-per-minute limit it answers 429.
* `GET /UnlockAccount?Account=Name` frees an account whoever holds it; with `&Owner=Name` only when that account holds it (needs "Allow LaunchAccount": freeing closes that account's Roblox).

`Owner` must be an account with "Can use other accounts" ticked. A lock taken this way for an account that is not
connected is kept until it is unlocked, its time runs out, or that account connects and then goes away again.

# Commands that are always there

Type these in the Command box on the Control tab. They go to the accounts that are ticked. A script can use them too, as
`Hive.Commands.name(text)`:

```lua
while not (Hive and Hive.IsConnected) do task.wait(0.1) end

Hive.Commands.performance(15)
```

## execute SCRIPT
### Runs the script. `Player` in it is the account's own player, and `print` and `warn` write in the Output tab

## teleport PLACEID [JOBID]
### Teleports to a place, with a job id to that server of it

## rejoin
### Leaves and joins the same server again

## mute
### Turns the sound of the game off

## unmute
### Turns the sound back to how loud it was

## performance [FPS]
### Saves power while the Roblox window is not in front: the game is not drawn, the graphics are at their lowest, and it runs at 8 frames a second, or the number you give, where your script tool can set that
### With the window in front it is drawn, with the graphics it had, at 60 frames a second (also only where your script tool can set that). Once turned on it stays on until the game closes

# Several PCs as one team

Accounts on two or more PCs can work together as if they were all on one: they lock, launch and message each other, wait
in the same line, share values, channels and jobs, and have one leader. Your scripts need no change for it.

One PC is the **main PC** and keeps all of that, so choose one that stays on. The others **join** it.

1. On the main PC, open Account Control, Teamwork, **Several PCs**, and choose **Make main PC**. If Windows Firewall does not let the others in yet, click **Allow** there.
2. Click **Add a PC**. It shows a code that works once, for ten minutes.
3. On the other PC open the same window, choose **Join a team** and give it the code.
4. Both PCs show a number. If it is the same, click **Allow this PC** on the main PC. If it differs, somebody changed the code on its way: don't allow it.
5. On the PC that joined, click "Get Hive.lua" again and use that file there: an older one cannot take part.

The PCs have to be on the same home network. When they are not, install Tailscale on both and choose "Anywhere, with
Tailscale" on the main PC. PCs are never reached over the open internet.

## What is shared and what is not
### Shared: locks, the line, launches, messages, `Hive.Shared`, channels, questions, jobs, barriers, `Hive:Lock` and `Hive:Leader`
### Each PC's own: `Hive:Echo`, saved states, script settings, saved scripts, figures and their rules, panels, the Output tab, notifications, screenshots, and the scripts that run in the account manager. On a PC that joined, those last ones have shared values and jobs of their own, not the team's
### The Teamwork tab of the main PC shows the whole team, with the PC of each account, and its rules (launches per minute, tries, time to join) count for everyone. Requests about locks and the line through the web server have to go to the main PC
### An account that is on both PCs counts on the main PC only

## What the main PC can do on the others
### It can launch and close the accounts there that have "Other accounts can use it" ticked, and send messages to those that take part. It cannot run scripts there, and no cookie or password ever leaves a PC. Everything between the PCs is encrypted
### The main PC sees the name, group, alias, description and user id of the accounts that take part, as do all scripts in the team. Of the other accounts under Account Control it only sees the name

## When a PC is away
### If the connection ends, the accounts on the PC that joined reconnect by themselves, and until the main PC is back what they ask the team for fails with the reason. `Hive.LockLost` does not fire for that alone
### The main PC keeps the locks of the accounts there for "Keep locks while the owner is away", like those of an account that disconnected. An account there cannot be locked or launched meanwhile
### The panic stop stops the PC where you press it. A launch that another PC of the team has begun already still finishes there
### Remove a PC on the main PC, or choose "Leave the team" on the other one. Its key stops working at once, and it needs a new code to come back

# Shared memory

Values that all accounts working together can read, change and watch. Account Control keeps them, so two accounts that
change the same value never undo each other, and they are still there after a restart. An account needs "Can use other
accounts" or "Other accounts can use it" ticked, as for everything under "Accounts working together".

A value is text, a number, true or false, or a table of those (a list, or a table with only text keys). A Vector3,
an Instance or a function cannot be stored: keep its X, Y and Z, or its name. One value may take 64 KB (written as JSON), all of them
together 4 MB and 2000 keys. Every account that takes part can read and change all of it, so keep nothing secret in it.

## Hive.Shared:Set(Key: string, Value: any): boolean
### Stores a value. nil takes it away, and so does `Hive.Shared:Remove(Key)`. Returns true, or false and the reason
### Everything stored here survives a crash of the account manager. Should the disk refuse it, true comes with a second result that says so
```lua
Hive.Shared:Set('Boss', { Alive = true, JobId = game.JobId })
```

## Hive.Shared:Get(Key: string, Default: any?): any
### The value, or Default when there is none
```lua
local Boss = Hive.Shared:Get('Boss', {})
```

## Hive.Shared:GetAll(Beginning: string?): table
### Every value by its key, or those whose key starts with Beginning (without a * here)

## Hive.Shared:Add(Key: string, Amount: number? = 1): number
### Adds to a number in one step and returns the new number. Accounts that add at the same moment all count. A key without a value counts as 0, and a negative Amount takes away
```lua
local Total = Hive.Shared:Add('Gold', 500)
```

## Hive.Shared:Update(Key: string, Change: function): any
### Changes a value safely: Change gets the old value and returns the new one (nil leaves it as it is). When another account changes it at the same moment, Change is called again with the newer value, so it should only work the value out and not do anything else. Returns the value that is there now, or nil and the reason
```lua
Hive.Shared:Update('Areas', function(Areas)
	Areas = Areas or {}
	Areas[game.Players.LocalPlayer.Name] = 'Forest'
	return Areas
end)
```

## Hive.Shared:OnChange(Key: string, Callback: function): connection
### Calls Callback with (Value, Key, By) each time the value changes, also when this account changed it itself. Value is nil when it was taken away. A * at the end watches every key that starts like that. Changes within a twentieth of a second of each other are told once, with the newest value. Stop with `:Disconnect()`. An account can watch at most 100 keys, and one with a * counts as one; when it cannot watch it returns nil and the reason
### While both switches are off for the account it returns the connection and why nothing comes yet. Once one is turned on it tells what changed meanwhile, and goes on from there
### After a lost connection it goes on by itself, and tells you when the value of a whole key (not one with a *) changed meanwhile
```lua
Hive.Shared:OnChange('Boss', function(Boss, Key, By)
	if Boss and Boss.Alive then print(By, 'found the boss in', Boss.JobId) end
end)
```


# Questions, tables and channels

These need "Can use other accounts" or "Other accounts can use it" ticked too, on both sides.

`Hive:SendTo` and `Hive:Broadcast` also take a table instead of text. It arrives in `Hive.AccountMessage` as a table. What a
table may hold is the same as for the shared memory above, and so is its size: 64 KB. Text may be a little under 256 KB.

## Hive:Handle(Name: string, Function: function)
### Answers what other accounts ask for by this name. The function gets (From, Data), may take its time, and what it returns is the answer. nil instead of a function takes it away

## Hive:Ask(Account: string, Name: string, Data: any?, Seconds: number? = 15): any
### Asks another account and waits for its answer, for at most Seconds (600 at most). Returns the answer, or nil and why there is none: it is not connected, it does not answer to that name, its function had an error, it disconnected, or the time ran out. An account can wait for at most 100 answers at once
```lua
-- on Bob
Hive:Handle('Gold', function(From, Data) return { Gold = 1500, Area = 'Forest' } end)

-- on another account
local Answer, Why = Hive:Ask('Bob', 'Gold')

if Answer then print(Answer.Gold) else print('No answer:', Why) end
```

## Hive:Channel(Name: string): channel
### A channel is a name accounts can listen to, so a message only reaches those it is meant for. Capital letters (A to Z) in the name do not matter. A name may have 100 characters and no *
* `Channel:Send(Message)` sends text or a table to every other account that listens, and returns how many got it. The sender does not have to listen itself
* `Channel:OnMessage(Function)` listens: Function gets (From, Message). It returns a connection, or nil and the reason; `:Disconnect()` stops it. While both switches are off for the account it returns the connection and why nothing comes yet, and starts by itself when one is turned on. An account can listen to at most 50 channels. It goes on by itself after a lost connection
```lua
local Boss = Hive:Channel('Boss')

Boss:OnMessage(function(From, Message) print(From, 'saw it at', Message.Area) end)
Boss:Send({ Area = 'Cave' })
```


# Jobs

A list of work that accounts share out between them. Each job is with one account at a time. If that account crashes, freezes or
disconnects for longer than the time set in the Settings tab, or runs out of time, the job goes back to the front of its queue
(behind those with a higher Priority) for another account. Jobs are kept after a restart or a crash of the account manager (each
account then has at least half a minute to connect again); only when the PC loses power can the last second or so be missing. They
need "Can use other accounts" or "Other accounts can use it" ticked.

A job can be handed out again after an account did part of it, so check first what is already done when that matters.

There can be 10000 jobs (8 MB in all). What Data and Result may hold is the same as for the shared memory above. One account can
have 100 jobs at a time, and wait for one 20 times at once.

## Hive.Jobs:Add(Queue: string, Data: any?, Options: table?): string
### Adds a job and returns its id, or nil and the reason. Data is what the job needs to know: text, a number, true or false, or a table of those
* `Tries` how many times it may be handed out before it is given up on (3, at most 100)
* `Once` a name: while a job with that name is in the queue or being done, no second one is added: you get the id of the one that is there, which stays as it was. To change its Every or Priority, remove it first. For a script that adds its jobs every time it starts
* `Priority` a whole number from -1000 to 1000 (0). The highest is handed out first; those with the same one in the order they could be taken
* `In` how many seconds from now it can be taken (at most 30 days). The time also passes while the account manager is closed, and while it waits for the jobs in After. It is looked at every 2 seconds, as is Every
* `Every` it comes back this many seconds after it was done or given up on (at most 30 days), until it is removed. It keeps its id and has all its Tries again, but In and After count for the first time only. Use it with Once, or every start of the script adds another one
* `After` the id of a job that has to be done first, or a list of up to 50. When one of those is given up on or removed, so is this one. A job that is over already is not waited for, also when it was given up on, so check that Add gave you an id. Of one that repeats, the next time it is done counts; a time it is given up on does not
```lua
for _, Area in ipairs({ 'Forest', 'Cave', 'Desert' }) do
	Hive.Jobs:Add('Farm', { Area = Area }, { Once = Area })
end

-- The boss is back an hour after it was beaten, and matters more than the areas
Hive.Jobs:Add('Farm', { Area = 'Boss' }, { Once = 'Boss', Every = 3600, Priority = 10 })

-- One account gathers wood, and only then another one builds
local Wood = Hive.Jobs:Add('Gather', 'Wood')
if Wood then Hive.Jobs:Add('Build', 'House', { After = Wood }) end
```

## Hive.Jobs:Take(Queue: string, Options: table?): job
### Takes the next job, or returns nil when there is none. When something went wrong the reason is the second result
* `Wait` how many seconds to wait for a job when there is none (0, at most a day)
* `Seconds` how long this account may take before the job goes to another one (no limit, otherwise at most a day). Without it, a job that is never ended with Done or Fail stays with this account for as long as its script is connected

A job has `Id`, `Queue`, `Data`, `AddedBy`, `Turn` (1 the first time it is handed out, and one more each time after that, also when it repeats) and `Lost` (false, or why it is no longer this account's).
* `Job:Done(Result)` it is done. Result is optional and goes to the account that added it
* `Job:Fail(Reason)` this account could not do it. It goes back for another try
### Both return true, or false and the reason. When the connection is gone just then they return false, and are sent again by themselves once it is back
```lua
while true do
	local Job, Why = Hive.Jobs:Take('Farm', { Wait = 60 })

	if Job then
		local Success, Problem = pcall(Farm, Job.Data.Area)

		if Success then Job:Done() else Job:Fail(Problem) end
	elseif Why then
		task.wait(5) -- not connected right now
	end
end
```

## Hive.Jobs:Mine(): table
### The jobs this account still has, also from before its script started again, for example after a teleport. Call it once Hive is connected: otherwise the table is empty, and the second result is the reason. Without this they go back to the queue once the time in the Settings tab is over

## Hive.Jobs:Remove(Id: string): boolean
### Forgets a job, also one that repeats or is being done, and the jobs that wait for it. False when it was over already, or with the reason as the second result when something went wrong

## Hive.Jobs:Count(Queue: string): (number, number, string, number)
### How many jobs can be taken now, how many are being done, the reason when something went wrong, and how many cannot be taken yet (because of In, Every or After)

## Hive.Jobs:Clear(Queue: string): number
### Forgets the jobs of the queue that nobody has taken yet, and those that wait for them. One that repeats and is being done does not come back, unless it is added again with the same `Once` and `Every` meanwhile. Returns how many there were in this queue

## Hive.Jobs.Finished
### Fired with a table when a job this account added is over: `Id`, `Queue`, `Data`, `Ok`, and `By` and `Result`, or `Reason` when it was given up on. For one that repeats, each time. Not for one that was removed or cleared, but for those that waited for it. Only while this account is connected
```lua
Hive.Jobs.Finished:Connect(function(Job)
	print(Job.Data.Area, Job.Ok and 'done by ' .. Job.By or 'given up: ' .. Job.Reason)
end)
```


# Going on after a crash

Account Control can keep where a script was, so that it goes on from there after a crash, a rejoin or a restart of the PC. Each
account has its own, needs no tick boxes for it, and cannot see another account's. It goes when the account is removed from
Account Control or from the app. What can be saved is the same as for the shared memory; an account can save 20 things of
at most 64 KB, and 256 KB in all. A crash of the account manager does not take what was saved; only when the PC loses power can
the last second or so be lost.

## Hive:SaveState(Value: any, Name: string?): boolean
### Saves a value in place of the one before it. Name keeps several apart. Returns true, or false and the reason
### After true it is written down: a crash of Roblox or of the account manager does not take it

## Hive:GetState(Name: string?): any
### What was saved last, or nil. If there is a second result it could not be read right now, which is not the same as nothing saved

## Hive:ClearState(Name: string?): boolean
### Forgets it
```lua
local State, Problem = Hive:GetState()

while Problem do task.wait(5) State, Problem = Hive:GetState() end

State = State or { Step = 1 }

for Step = State.Step, #Steps do
	Hive:SaveState({ Step = Step })
	Steps[Step]()
end

Hive:ClearState()
```


# Telling you something

## Hive:Notify(Text: string, Options: table?): (boolean, string, table)
### Tells you something in your Discord channel and as a Windows notification, whichever you have set up in Settings. The script never sees the webhook. No tick boxes are needed; "Let scripts send notifications" in Account Control's settings turns it off for every script
* `Screenshot = true` adds a picture of this account's Roblox window (Discord only). The picture shows what is on the screen, so also names you hide in the app
### Returns true, or false and why it was not shown. The third result is a table with `Discord`, `Windows` and `Screenshot` (which of them it was) and, when a screenshot was asked for but not sent, `ScreenshotError` with the reason
### Every text that is not refused is also in the Output tab. An account can send 10 a minute and all accounts together 30; a text is cut at 500 characters. Nobody is pinged by an @ in it. Usernames you hide in the app are hidden in it too
### Windows shows none while the account manager is in front, and only about the first 250 characters. When several come within half a minute it shows the first, and then the newest with how many more there were; Discord gets them all
```lua
Hive:Notify('Found a Dragon Egg!', { Screenshot = true })
```


# Showing figures

What a script shows with these is in the Stats tab of Account Control: a row for each account, and a graph of a number over the
last hour, day or week, for one account or for all of them together, with how much it goes up in an hour. No tick boxes are needed.

Numbers are written down every ten minutes and kept for a week, also after a restart. "Export…" saves them as a file for a spreadsheet:
a row for each account and time, a column for each name. Text is not kept. There is room for 2,000 numbers over all accounts, such as
10 each for 200 accounts; more than that are only in the graph of the last hour. Keep names the same and put what changes in the value:
of an account that comes up with more than 300 names in a day, the rest are shown but not kept. Removing an account takes its numbers away too.

## Hive:SetStat(Name: string, Value: any)
### Shows a number, text, or true or false under a name. nil takes it away. Call it as often as you like: only changes are sent, at most twice a second. An account can show 30, and more are left out; the table has room for 30 different names over all accounts. A name is cut after 40 characters and a text after 100
```lua
while task.wait(1) do
	Hive:SetStat('Gold', Player.leaderstats.Gold.Value)
end
```

## Hive:SetStats(Values: table)
### Several at once
```lua
Hive:SetStats({ Gold = 1500, Area = 'Forest', Boss = true })
```


# Finding servers

## Hive:GetServers(Options: table?): (table, string)
### The public servers of a place that have room, emptiest first: a list of { JobId, Players, MaxPlayers, Ping }. nil and the reason when Roblox did not send them. The server the account is in is left out. No tick boxes are needed
### Options: PlaceId (this place unless you say otherwise), MinPlayers, MaxPlayers, FreeSlots (1), MaxPing, Limit (25, at most 100), and Fullest = true for the fullest first
### The app looks once for all accounts and keeps a list for 30 seconds, so many accounts can ask at once. It reads the first 300 servers, and looks at most 12 times a minute, of which 6 for one account. An account can have 20 requests waiting at once
### The options choose from those 300. In a popular game the 300 emptiest all have one or two players, so MinPlayers = 10 finds nothing there: add Fullest = true, which starts at the other end. When Roblox limits how often it may be asked, the answer can take two minutes
```lua
local Servers, Why = Hive:GetServers({ MaxPlayers = 5 })

if Servers and #Servers > 0 then
	local Pick = Servers[math.random(#Servers)] -- not always the first: other accounts have the same list
	Hive.Commands.teleport(game.PlaceId .. ' ' .. Pick.JobId)
end
```

# The date and time

## Hive:Time(When: (number | table)?): table
### The date and time by the clock of your PC: a table with Year, Month, Day, Hour (0 to 23), Minute, Second, MonthName ("December"), DayName ("Saturday") and Unix. Printed, it reads `2026-12-26 04:36:11`
### Unix is the Unix time: the seconds since 1 January 1970. It is the same number everywhere in the world, so use it to save a time, send it to another account, or see how long there is between two times
* `Hive:Time()` is now
* `Hive:Time({ Year = 2027, Month = 1, Day = 1 })` is that date. Bigger parts that you leave out are today's and smaller ones start at their lowest: `Hive:Time({ Hour = 18 })` is today at 18:00:00
* `Hive:Time(1798277771)` is the moment with that Unix time
* `Time:Add({ Days = 3 })` gives the time that much later, and with a minus the past: `{ Days = -3 }`. It takes Years, Months, Weeks, Days, Hours, Minutes and Seconds, also several at once. A month after 31 January is the last day of February
### The table is a picture of that moment: call Hive:Time again for the time now. A date that does not exist, such as 30 February, is an error. It goes from the year 1400 to 9999
```lua
local Now = Hive:Time()
Hive:Log('Today is', Now.DayName, Now.Day, Now.MonthName, Now.Year)

local Tomorrow = Now:Add({ Days = 1 })
local LastWeek = Now:Add({ Weeks = -1 })

local NewYear = Hive:Time({ Year = Now.Year + 1 })
Hive:Log('Hours until the new year:', math.floor((NewYear.Unix - Now.Unix) / 3600))
```


# Script errors

The errors of all accounts' scripts are red lines in the Output tab; tick Errors in its filter to see only those. The same error is
one line, with how often it happened. Click it to see on which accounts, when, and what called it: one that comes from every account is a mistake in the script, one from a single account has to do with that account.
Where an error has the account's own username in it, it says [account]. Errors of scripts you run under Scripts, Executor, of Auto Execute, of
Hive:Load and of the functions of buttons, other controls and commands get there by themselves, and so do those no script caught. Errors in the game's own scripts are left out. They are gone after the app is closed.

## Hive:ReportError(Error: string, Trace: string?)
### Adds an error your script caught itself. Up to 20 different ones a second for each account; the same one is counted
```lua
local Ok, Why = pcall(SellEverything)
if not Ok then Hive:ReportError('Selling: ' .. Why) end
```


# Rules

In the Stats tab, the button "Rules…" lets you say what should happen when a figure your scripts show with Hive:SetStat does something, without
writing code: it goes above or below a number, is a certain text, or has not gone up or changed for some minutes. The app can then tell you
(in the Output tab, in Discord when alerts are set up, and as a Windows notification while you are not looking at the app), launch the account again, close its Roblox, or run a saved script on it.

A rule acts once and then waits until it no longer applies. It looks at each account on its own, while that account is connected, and acts
at most once a minute for each (launching and closing: once every five minutes, and two rules never launch the same account within that time).
Minutes count from when the account connects, so again after each teleport.

Launching again goes to the Place ID in the Control tab, or without one to where the app last launched the account; one that another account
holds goes back to where that account launched it. When many accounts have to be launched again at once, they go one after the other. An
account that a rule closed stays closed, also with Auto Relaunch. The panic stop switches Account Control off, and the rules with it.

# Script settings

A script can list what can be set about it. You then set it in the Control tab under "Script settings" for every account,
for a group, or for one account (on your phone for every account or a group), and it is remembered. The most exact one counts: an
account's own value, then its group's, then the one for every account, then the script's default. No tick boxes are needed.

## Hive:Settings(Script: string, List: table): (table, string)
### List holds a table for each setting (1 to 50): Name and Default, and if you like Text (what the app calls it), Min, Max and Step for a number, and Options (texts) for a list to choose from. A Default of true or false makes a switch, a number a number box, and text a text box (at most 500 characters)
### Returns the settings: Settings:Get(Name) gives the value for this account, Settings:OnChange(Function) calls your function with (Name, Value) each time you change one in the app. When Account Control refuses the list they stay at their defaults, and a second result says why. When its answer takes too long they come later, and OnChange tells
### Scripts only read them. A value that no longer fits after you changed the list counts as not set
### Accounts that run different versions of a script each go by the list of their own version; the app shows the one listed last. Settings of up to 100 scripts are remembered: after that, those that nobody uses and you never changed make room
```lua
local Settings = Hive:Settings('Farm', {
	{ Name = 'Selling', Text = 'Sell automatically', Default = true },
	{ Name = 'SellAt', Text = 'Sell at', Default = 50000, Min = 0, Max = 1000000, Step = 1000 },
	{ Name = 'Area', Default = 'Cave', Options = { 'Cave', 'Forest' } },
})

while task.wait(1) do
	if Settings:Get('Selling') and Player.leaderstats.Gold.Value >= Settings:Get('SellAt') then Sell() end
end
```


# Saved scripts

Scripts you save under Scripts, Executor can be run by name on any account. Change one there, and every account gets the new version the
next time it loads it. They are .lua files in the "Roblox Scripts" folder next to the app. No tick boxes are needed, and any script
that runs on your accounts can read them, so keep no passwords in them. A script in Roblox cannot change them. One script can be
up to 1 MB.

## Hive:Load(Name: string, ...): (boolean, ...)
### Runs the saved script. What comes after the name reaches the script as its `...`. Returns true and what the script returned, or false and the reason: there is no such script, it has a mistake in it, or it ran into an error. What it prints shows in the Output tab, except while the account is not connected to Account Control
### It returns when the script ends, so start one that never ends with task.spawn. A script that only returns a table of functions can be shared by all your other scripts this way
```lua
-- In Auto Execute: always start the newest version
local Ok, Why = Hive:Load('Farm', 'Cave')
if not Ok then Hive:Log('Farm stopped: ' .. tostring(Why)) end

-- A script called Tools ends with: return { Sell = function() ... end }
local Loaded, Tools = Hive:Load('Tools')
if Loaded then Tools.Sell() end
```

## Hive:GetScripts(): (table, string)
### The names of the saved scripts, or nil and the reason


# Waiting for each other

## Hive:Barrier(Name: string, Count: number, Seconds: number?): (boolean, number | string)
### Waits until that many accounts, this one included, are waiting at the same name, and then lets all of them go on together. Returns true and this account's place (1 came first), or false and the reason. It gives up after 600 seconds unless you say otherwise (at most 3600)
### Needs "Can use other accounts" or "Other accounts can use it". An account that disconnects, or whose script is stopped while it waits, no longer counts
### An account counts once: when it starts waiting at a name where it waits already, the older call returns false. Everyone has to give the same number (1 to 200): a call with another number than that of the accounts waiting there returns false at once. The same name can be used again and again, in a loop for example. An account can wait at 20 names at once
```lua
local Together, Place = Hive:Barrier('BossRoom', 5)

if Together then
	if Place == 1 then OpenTheDoor() end
	FightTheBoss()
end
```


# One leader for a team

## Hive:Leader(Name: string): table
### Joins the accounts of which one leads. The first that joined leads; when it leaves, teleports, crashes, or is silent for about 15 seconds, the one that joined next takes over by itself. An account that comes back joins at the end of the line. Returns the team, or nil and the reason
### Needs "Can use other accounts" or "Other accounts can use it". While both are off it returns the team and why it does not take part yet, and does as soon as one is turned on. An account can join 20 teams. It joins again by itself after a lost connection
* `Team:IsLeader()` says whether this account leads now, `Team:GetLeader()` gives the leader's name, or nil
* `Team:OnChange(Function)` calls your function with (Leader, IsMe), at once when there is a leader and at each change. Leader is nil when there is none, also while this account is not connected. It returns a connection; `:Disconnect()` stops it
* `Team:Pass()` lets the next account lead. Returns true, or false and the reason
* `Team:Leave()` leaves, for every script of this account that uses the team
### Keep what the leader has to know in Hive.Shared, so that the next one can go on from there. Ask IsLeader again after every wait: another account may lead by then
```lua
local Team = Hive:Leader('Farm')

while task.wait(1) do
	if Team:IsLeader() then
		local Round = Hive.Shared:Add('Round')
		Hive:Channel('Farm'):Send({ Round = Round, Area = 'Cave' })
	end
end
```

# One at a time

## Hive:Lock(Name: string, Function: function, Options: table?): (boolean, ...)
### Runs the function while no other script, of this account or another, has the lock of that name. The others wait in line. Returns true and what the function returned, or false and the reason (also when the function ran into an error)
### Needs "Can use other accounts" or "Other accounts can use it". The lock comes free when the function ends, its script is stopped, or the account disconnects or is silent for about 15 seconds. An account can have or wait for 50 locks at once. A script that asks for a lock it has already gets false
### Options: Wait, how many seconds to wait (0 does not wait, at most a day; without it there is no limit), and Places, how many may have it at once (1, at most 200). Everyone has to give the same Places: a call with another number than that of those who have it or wait returns false at once
### The function gets a function that tells whether the lock is still held. Ask it before something that matters when the connection may have been lost meanwhile: the function goes on then, though another account can have the lock. These locks have nothing to do with the accounts you lock with Hive:Claim, so Hive.LockLost does not fire for them
```lua
Hive:Lock('Trader', function(StillMine)
	WalkToTrader()
	if StillMine() then Trade() end
end)

-- At most three accounts in the boss room, and do something else when it is full
local Went = Hive:Lock('BossRoom', FightTheBoss, { Places = 3, Wait = 0 })
```


# Talking to the account manager's own scripts

## Hive:TellManager(Message: any): (boolean, string)
### Sends text or a table to the scripts under "In this app" (Scripts tab) that listen with `OnMessage`. Returns true, or false and the reason, such as that none is listening. No tick boxes are needed
```lua
Hive:TellManager('Backpack full')
Hive:TellManager({ Event = 'Died', Boss = 'Dragon' })
```


# Scripts that run in the account manager
### "In this app", in the Scripts tab of Account Control, runs Lua inside the account manager itself, not in Roblox. Use it to launch accounts, wait for their clients to connect, and tell them what to do, in whatever order and with whatever waiting you need
### Scripts are plain Lua 5.2: `local`, `if`, `for`, `while`, functions, tables, `string`, `table`, `math`, `os.time`, `os.clock`, `os.date`, `pcall` and `print` all work
### The explorer on the left lists your scripts. Each is a `.lua` file in the Scripts folder next to the app, so files you put there show up too. Right-click one to run, rename, duplicate or delete it. Scripts save themselves: a moment after you stop typing, when you run them, open another one, or close the app
### The editor colours the words, starts a new line at the right depth, and writes the `end` of a block when you press Enter after `then`, `do` or `function(...)`
### As you type, the editor suggests what fits: the functions on this page, an account's values after a dot (`Account.`) and its functions after a colon (`Account:`), the filter names inside `GetAccounts({ ... })`, Lua's own functions, and names your script already uses. Tab takes the marked suggestion, the arrow keys pick another (Enter then takes it too), Escape closes the list. Enter on its own always starts a new line
### Several scripts can run at once, each under its own name (a green dot marks the ones that are running), and they keep running when you look at another page. They end when the app closes
### Stop ends a script at its next step, even inside `while true do`, and at once when it is inside `Wait` or one of the `WaitFor` functions
### Nothing here goes through the locks of "Accounts working together": these are your own scripts, so they may launch, close and message any account. Closing an account that another account holds, or that has auto relaunch ticked, may see it launched again by them

## What a script cannot do
### A script runs in a closed box. It only has the functions on this page and the Lua basics above, so it cannot read, write or delete files, start programs, load other code, use the network, or see your accounts' cookies and passwords. `io`, `require`, `dofile`, `load`, `debug`, `os.execute`, `os.remove`, `os.getenv`, coroutines and metatables do not exist in it
### Text patterns (`string.find`, `string.match`, `string.gsub`) give up with "pattern too complex" on patterns that would take very long, such as `a*b` against hundreds of `a`. `unpack` hands out at most 10000 values at once
### A script that runs away is contained too: endless recursion ends the script with an error, a script that takes more than 512 MB of memory is stopped, `string.rep` refuses results over a million characters, and printing faster than the window can show leaves lines out without slowing the app
### What a script can do is use your accounts through the app: launch them, close their Roblox, and (through `Execute`) send code to clients that are connected to Account Control. So a script from someone else deserves the same look before you run it as anything else that controls your accounts

## GetAccounts(Filter: (string | table)?): table
### Your accounts, in the order of the Accounts page. With nothing, all of them. With a name, the ones whose username, group or alias is that. With a table, the ones that fit everything in it:
* Username, Group, Alias: the whole text, upper or lower case does not matter. A number in front of a group that only orders it ("2 Farmers") may be left out
* Description: text the description contains
* Match: fits the username, group or alias, or is part of the description
* Connected, Ready, InAccountControl, SignedIn: `true` or `false`
* Username, Group, Alias, Description and Match also take a list, and then any of it fits: `Group = { "Farmers", "Miners" }`
* Exclude: leaves accounts out. It takes a name (a username, group or alias), an account, a table of filters, or a list of those
  * In a table of filters an account is left out when it fits **any one** of them: `Exclude = { Group = "Mains", Alias = "Done" }` leaves out the Mains group and every account called Done
  * In a list, each name or account is left out, and a table in the list is a whole filter that must **all** fit: `Exclude = { "bob", { Group = "Farmers", Alias = "Done" } }` leaves out bob and only those Farmers that are Done
  * Exclude works on its own too: `GetAccounts({ Exclude = "Mains" })` is every account except the Mains group
### Each account is a table with Username, DisplayName, Alias, Description, Group, UserId, SignedIn, InAccountControl, Connected (its client is connected to Account Control), Ready (it called `Hive:SetReady()`), JobId (the server it is in, while connected) and LockedBy. The table is a picture of that moment: call GetAccounts or GetAccount again for fresh values
### Every function below that takes an account also works written on the account: `Account:Launch(PlaceId)` is `Launch(Account, PlaceId)`
```lua
local Accounts = GetAccounts()
local Farmers = GetAccounts({ Group = "Farmers" })
local Waiting = GetAccounts({ Group = "Farmers", Connected = false })
local StillToDo = GetAccounts({ Group = { "Farmers", "Miners" }, Exclude = { Alias = "Golden Sword", Username = { "bob", "amy" } } })

for Index, Account in ipairs(Farmers) do
	print(Index, Account.Username, Account.Connected)
end
```

## GetAccount(Username: string): table?
### One account by its username, or nil

## Launch(Account: account, PlaceId: number, JobId: string?): (boolean, string?)
### Launches an account into a place, as the Join button does, and waits until Roblox has been started. An account is a username or an account from GetAccounts. Returns true, or false and the reason. An account whose Roblox is just being closed (it was freed a moment ago) is not launched. Launches go one at a time with your "Wait between accounts" setting between them, so a loop over many accounts paces itself
### A launch that worked only means Roblox was started. Use WaitForConnection to know the account really got in

## Close(Accounts: account | list): number
### Closes the Roblox that was launched for these accounts. Returns how many Roblox processes were closed, which can be more than one for an account

## WaitForConnection(Accounts: account | list, Seconds: number? = 120): (boolean, table?)
### Waits until the client of every one of these accounts is connected to Account Control. Returns true, or false and the usernames that did not connect in time. The accounts must be in Account Control and it must be switched on, and Hive.lua has to run in their clients. If Account Control is off, an account is not in it, or the list is empty, the script ends with an error that says so (wrap the call in `pcall` to carry on instead)

## WaitForReady(Accounts: account | list, Seconds: number? = 120): (boolean, table?)
### The same, but waits until each account's own script has called `Hive:SetReady()`

## WaitForDisconnect(Accounts: account | list, Seconds: number? = 120): (boolean, table?)
### Waits until none of these accounts is connected any more

## IsConnected(Accounts: account | list): boolean and IsReady(Accounts: account | list): boolean
### Whether all of them are, right now. An empty list gives false

## AddToAccountControl(Accounts: account | list): number
### Puts accounts in Account Control's list, so their clients can connect. Returns how many were not there yet

## Execute(Accounts: account | list, Code: string): number
### Sends code to run in the clients of these accounts, as Scripts, Executor does. Returns how many connected clients it was sent to

## Message(Accounts: account | list, Text: string): number
### Sends a message that arrives in their scripts as `Hive.AccountMessage`, from "Account Control". Returns how many connected clients got it

## SetAlias(Accounts: account | list, Alias: string): number
### Changes the alias of these accounts and saves it, as the Accounts page does. `""` clears it, 50 characters at most. The account tables you passed show the new `Alias` straight away. Returns how many accounts it was set on. `Account:SetAlias("Done")` works too

## OnMessage, OnConnect, OnDisconnect, OnReady(Function: function)
### Calls your function when something happens, instead of you having to look again and again:
* `OnMessage(function(Account, Message) ... end)`: an account's script used `Hive:TellManager(Message)`; Message is the text or table it sent
* `OnConnect(function(Account) ... end)`: its client connected to Account Control and its script is listening (after every join and teleport). Accounts that are connected already when your script starts are not told: look with `GetAccounts({ Connected = true })`
* `OnDisconnect(function(Account) ... end)`: its client is gone. That is also so at the start of every teleport, after which it connects again, and for every account when you stop Account Control
* `OnReady(function(Account) ... end)`: its script called `Hive:SetReady()`. Only accounts that have "Can use other accounts" or "Other accounts can use it" ticked can do that
### Your functions are called one at a time, while your script waits in `Wait` and after it has come to its end. What happens at another moment (during a Launch or a WaitForConnection, or while one of your functions is still busy) waits its turn, up to 5000 messages, of which 1000 (or about 1 MB) of one account. When there are more, `Hive:TellManager` returns false
### A script with such functions does not finish: it runs until you stop it, or it calls Stop. An error in one of them is printed, and the script goes on; an error in the script itself ends it, functions and all
### Each of these returns a function that ends it: `local Quit = OnConnect(...)`, and later `Quit()`
### A message holds whatever the account's script put in it, and any script in that client can send one. Check it before you act on it, and never pass it on to `Execute`

## Every(Seconds: number, Function: function)
### Calls your function every so many seconds (0.1 or more), for the first time after that long. Works like the ones above
```lua
OnMessage(function(Account, Message)
	print(Account.Username .. " says", Message)
end)

-- Launches an account again that is gone and is not back within a minute, as it is after a teleport
OnDisconnect(function(Account)
	if not WaitForConnection(Account, 60) then
		Launch(Account, 4483381587)
	end
end)

Every(60, function()
	print(#GetAccounts({ Connected = true }) .. " accounts are in")
end)
```

## Time(When: (number | table)?): table
### The date and time by the clock of your PC. It works like `Hive:Time`, which scripts in Roblox have: `Time()` is now, `Time({ Year = 2027, Month = 1, Day = 1 })` a date, `Time(1798277771)` a Unix time, and `:Add` goes to the future or the past
### It gives Year, Month, Day, Hour, Minute, Second, MonthName, DayName and Unix, the seconds since 1 January 1970. `os.date` and `os.time({ ... })` go by UTC here, not by the time of your PC
```lua
local Now = Time()
print(Now, Now.DayName, Now.Unix)

print("In three days:", Now:Add({ Days = 3 }))
print("Two hours ago:", Now:Add({ Hours = -2 }))

-- Waits until 18:00, today or else tomorrow
local Start = Time({ Hour = 18 })
if Start.Unix <= Now.Unix then Start = Start:Add({ Days = 1 }) end
Wait(Start.Unix - Now.Unix)
```

## Wait(Seconds: number): number and Stop()
### Wait pauses the script and returns how long it really was; without a number it is a very short pause (0.05 seconds). `wait` is the same function. Stop ends the script

## A whole example
```lua
local PlaceId = 4483381587
local Farmers = GetAccounts({ Group = "Farmers", SignedIn = true })

AddToAccountControl(Farmers)

for _, Account in ipairs(Farmers) do
	if not Account.Connected then
		local Launched, Why = Launch(Account, PlaceId)

		if not Launched then
			print(Account.Username .. " did not launch: " .. Why)
		end
	end
end

local Everyone, Missing = WaitForConnection(Farmers, 180)

if not Everyone then
	print("Never connected: " .. table.concat(Missing, ", "))

	Close(Missing)
end

-- Keep them in: every minute, launch whoever dropped out again
while true do
	Wait(60)

	for _, Account in ipairs(GetAccounts({ Group = "Farmers", Connected = false, SignedIn = true })) do
		print(Account.Username .. " dropped out, launching it again")

		Launch(Account, PlaceId)
	end
end
```
