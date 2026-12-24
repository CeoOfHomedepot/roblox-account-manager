# Nexus
## \<signal\> Nexus.Connected
### Fired when Nexus has successfully connected and communicated with the server

## \<signal\> Nexus.Disconnected
### Fired when Nexus has disconnected from the server

## \<signal\> Nexus.MessageReceived (\<string\> Message)
### Fired when the server has sent a message to the client
### Example
```lua
Nexus.MessageReceived:Connect(function(Message)
	if Message:sub(1, 3) == 'Hey' then
		print('Server said Hey!')
	end
end)

Nexus.MessageReceived:Connect(print)
```

## \<void\> Nexus:Connect(\<string\> [optional] Host = 'localhost:5242')
### Attempts to connect to the websocket server, this is done automatically when the script is executed
### The Host defaults to the port in the Nexus.lua that "Get Nexus.lua" saved. That file also holds this PC's Account Control key, which every client must send. The key is made from the web server password (Settings page, Web server) without being that password, so Account Control refuses everyone until a password of at least 6 characters is set, and you need to click "Get Nexus.lua" again whenever you change it. Connections from web pages are always refused
### That file updates itself: each time it runs, it gets the newest Nexus.lua from the account manager on your PC, never from the internet. When the account manager is closed or Account Control is stopped, the copy inside the file runs instead. Files saved before this version do not update themselves: the Account Control page says so when a connected account runs one. Click "Get Nexus.lua" once more and replace the old file.
### Example

## \<void\> Nexus:Stop()
### Disconnects from the websocket server
### Example

## \<void\> Nexus:Send(\<string\> Command, \<table\<string, string\>\> Payload)
### Send a command to the server
### Example
```lua
Nexus:Send('Log', { Content = 'Hello World!' }) -- This will print out 'Hello World!' to the output in the Account Control Panel
```

## \<void\> Nexus:Log(\<variant\> ...)
### Print out ... in the Output tab, after the name of the account
### Example
```lua
Nexus:Log('asd', workspace)
```
-\> Username: asd workspace

## \<void\> Nexus:Warn(\<variant\> ...)
### The same as Nexus:Log, as a warning: yellow in the Output tab, where you can filter for information, warnings and errors. In scripts you run under Scripts, Executor, `print` and `warn` do the same as these two


## \<void\> Nexus:Echo(\<string\> Message)
### Send a message to every client connected to the server. Only the one message is sent: join several values into one string yourself
### Messages that start with `execute` are not passed on: only Account Control itself can make accounts run scripts. Neither are those that start with `hive:` or `ElementChanged:`, which only it may send
### Example
```lua
Nexus:Echo('hello to all accounts!')
```

## \<void\> Nexus:Create\[Button, TextBox, Label\](\<string\> Name, \<string\> Content, [optional] \<table\> Size, [optional] \<table\> Margins, [optional] \<table\> ExtraPayload)
### Create an element of type into the control panel
### Name must be unique, you can not create an element that already exists with that name
### An account's elements are removed when it connects again (and when it leaves Account Control), so a script that makes them each time it starts does not pile up copies. The panel holds at most 200; past that new ones are ignored and the output says so
### A name here has only letters and digits. A text can be 10,000 characters and 200 lines long (the rest is left out), a size 0 to 2000, and a margin -2000 to 2000
### Example
```lua
Nexus:CreateButton('SendButton', 'Send', { 100, 20 }, { 10, 10, 10, 10 })
Nexus:CreateTextBox('Test', 'Hello', { 100, 20 }, { 10, 10, 10, 10 })
Nexus:CreateLabel('HeyLabel', 'Hello World!')
```

## \<void\> Nexus:CreateNumeric(\<string\> Name, \<number\> Value, [optional] \<number\> DecimalPlaces, [optional] \<number\> Increment, [optional] \<table\> Size, [optional] \<table\> Margins)
### Creates a NumericUpDown element in the control panel
### Example
```lua
Nexus:CreateNumeric('Num1', 25, 3, 5)
```

## \<void\> Nexus:NewLine()
### Creates a NewLine in the control panel elements
### Example
```lua
Nexus:NewLine()
```

## \<string\> Nexus:WaitForMessage(\<string\> Header, [optional] \<string\> Message, [optional] \<string\> Payload)
### Sends a message to the server then waits for the server to respond.
### Example
```lua
Nexus:CreateTextBox('Test', 'Hello', { 100, 20 }, { 10, 10, 10, 10 })
print(Nexus:WaitForMessage('ElementText:', 'GetText', { Name = 'Test' }))
```

## \<string\> Nexus:GetText(\<string\> Name)
### Gets the contents of an element
### Example
```lua
Nexus:CreateTextBox('Test', 'Hello', { 100, 20 }, { 10, 10, 10, 10 })
print(Nexus:GetText('Test'))
```
-> Hello

## \<table?\> Nexus:Screenshot(\<table\> [optional] Options)
### Takes a picture of the Roblox window of the account that calls it and returns it, for example to send to an AI that looks at pictures. Returns nil and the reason when it could not
### The result has `Data` (the picture as base64 text), `MediaType` (`image/jpeg` or `image/png`), `Width` and `Height`
### `MaxSize` is the longest side in pixels (1280 unless you change it, 64 to 3840): a larger window is scaled down, a smaller one is left as it is. `Format` is `'jpeg'` (the default) or `'png'` (exact, but several times larger). `Quality` is 1 to 100 for jpeg (80 by default)
### Only that one window is in the picture, never the rest of your screen, and an account can only take its own. The window does not have to be in front: other windows may cover it. A minimized one is opened behind your other windows for a moment and minimized again
### The account has to be launched from the account manager, so that it knows which window is whose. The call waits for the picture: usually well under a second, a few seconds for a minimized window, longer when many accounts ask at once, as they take turns. It fails when its turn has not come after 25 seconds, or when this account is already having one taken: wait a moment and ask again
### A large png can be several megabytes, which may be more than your executor or AI service takes in one go. Keep to jpeg, or a smaller `MaxSize`, if it fails
### Example
```lua
local Shot, Why = Nexus:Screenshot({ MaxSize = 1024 })

if not Shot then return Nexus:Log('No screenshot:', Why) end

-- Most AI services take the base64 text and the media type, or both in one address like this
local Address = 'data:' .. Shot.MediaType .. ';base64,' .. Shot.Data

-- request is your executor's own function for web requests. Fill in the address, headers and body your AI service asks for
local Answer = request({
	Url = 'https://your-ai-service/...',
	Method = 'POST',
	Headers = { ['Content-Type'] = 'application/json' },
	Body = game:GetService('HttpService'):JSONEncode({ image = Address, question = 'What is happening in this game?' })
})
```

## \<void\> Nexus:SetRelaunch(\<number\> Seconds)
### Sets how long the executing account may go without pinging Account Control before Auto Relaunch launches it again. It is a timeout, not a timer: an account that stays connected keeps pinging and is never relaunched by it
### Without it the "Relaunch delay" setting (Account Control's Settings tab) is used. It lasts until the account connects again or is relaunched, so call it each time your script starts. Values under 1 second are ignored. Not used while "Use the presence API" is on
### Example
```lua
Nexus:SetRelaunch(60 * 5) -- relaunch this account if it stops answering for 5 minutes
```

## \<void\> Nexus:SetAutoRelaunch(\<boolean\> Enabled)
### Sets Auto Relaunch for the executing account

## \<void\> Nexus:SetPlaceId(\<number\> PlaceId)
### Sets Auto Relaunch Target PlaceId for the executing account

## \<void\> Nexus:SetJobId(\<string\> JobId)
### Sets Auto Relaunch Target JobId for the executing account

## \<void\> Nexus:AddCommand(\<string\> CommandName, \<function\> Function)
### Adds a command, Function is called with the remaining message after CommandName

## \<void\> Nexus:RemoveCommand(\<string\> CommandName)
### Removes a command

## \<void\> Nexus:OnButtonClick(\<string\> Name, \<function\> Function)
### Adds a command, which is fired only when the associated button is pressed in the control panel
### Example
```lua
Nexus:CreateButton('SendButton', 'Send', { 100, 20 }, { 10, 10, 10, 10 })
Nexus:OnButtonClick('SendButton', function() print('SendButton was pressed!') end)
```

# More controls for the panel

These have a name (letters and digits only), a text, and a value that the user and your script can both change. They sit in the
panel with the older ones, and go away with them. When several accounts run the same script, the first to make a control owns it:
only that account's script can change or remove it, but that account and every ticked one hear what the user does with it.

## \<void\> Nexus:CreateToggle(\<string\> Name, \<string\> Text, [optional] \<bool\> On)
### A switch
```lua
Nexus:CreateToggle('Farm', 'Farm gold', true)
Nexus:OnChanged('Farm', function(On) _G.Farming = On end)
```

## \<void\> Nexus:CreateDropdown(\<string\> Name, \<string\> Text, \<table\> Options, [optional] \<string\> Selected)
### A list to choose from, of at most 100 texts of 100 characters
```lua
Nexus:CreateDropdown('Area', 'Area to farm', { 'Forest', 'Cave', 'Desert' }, 'Cave')
```

## \<void\> Nexus:CreateSlider(\<string\> Name, \<string\> Text, \<number\> Minimum, \<number\> Maximum, [optional] \<number\> Value, [optional] \<number\> Step)
### A slider for a number. Step is 1 unless you say otherwise
```lua
Nexus:CreateSlider('Speed', 'Walk speed', 16, 100, 32)
Nexus:OnChanged('Speed', function(Speed) Player.Character.Humanoid.WalkSpeed = Speed end)
```

## \<void\> Nexus:CreateProgress(\<string\> Name, \<string\> Text, [optional] \<number\> Value)
### A bar from 0 (empty) to 1 (full)
```lua
Nexus:CreateProgress('Quest', 'Quest progress')
Nexus:SetValue('Quest', 0.4)
```

## \<void\> Nexus:OnChanged(\<string\> Name, \<function\> Function)
### Calls the function with the new value when the user changes a control, also a text or number box (as text, use `tonumber`). It is not called when a script changes it. Dragging a slider or typing calls it a moment later, with the newest value

## \<value, string\> Nexus:GetValue(\<string\> Name)
### The value now: true or false for a toggle, a number for a slider or progress bar, otherwise text. nil and the reason when there is no such control

## \<void\> Nexus:SetValue(\<string\> Name, \<value\> Value)
### Changes the value, also what is in a text or number box. A number that does not fit becomes the nearest that does, and a text that is not in a list becomes its first. Texts are one line of at most 2000 characters

## \<void\> Nexus:SetText(\<string\> Name, \<string\> Text)
### Changes what a control says, also a button or label, or what is in a text or number box. It is one line of at most 200 characters. Call it as often as you like: only the newest is shown
```lua
Nexus:CreateLabel('Status', 'Starting...')
Nexus:SetText('Status', 'Farming in the Forest')
```

## \<void\> Nexus:SetOptions(\<string\> Name, \<table\> Options)
### Changes what a list has to choose from. What was chosen stays, if it is still there

## \<void\> Nexus:RemoveElement(\<string\> Name)
### Takes one of this account's controls away, and ends what OnChanged and OnButtonClick do for it: use those again after you make one with the same name

## \<int\> Nexus.ShutdownTime
### The amount of time Nexus waits when disconnected before shutting down the game

# Default Commands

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

## \<string?\> Nexus:Claim(\<string | table\> [optional] Who, \<table\> [optional] Options)
### Locks a free shared account for this account. Returns its name, or nil and the reason
### `Who` is a username, or a table of what to look for: `Username`, `Group`, `Alias`, `Description`, or `Match` (looks in all four). Names, groups and aliases must be the whole text, a description only has to contain it, capital letters do not matter. An account fits when one of the things you gave fits; add `All = true` to need every one
### `Online = false` only takes an account that is not in a game, `Online = true` only one that is. `Seconds = 600` frees it by itself after that long. `Wait` waits in line (see below)
```lua
local Any = Nexus:Claim()
local Bob = Nexus:Claim('Bob')
local Farmer, Why = Nexus:Claim({ Group = 'Farmers', Online = false })
```

## \<string?\> Nexus:Summon(\<string | table\> [optional] Who, \<number\> [optional] PlaceId, \<string\> [optional] JobId, \<table\> [optional] Options)
### Finds a free shared account the same way as Claim, locks it and launches it, in one step. Without a PlaceId it joins this account's own server. An account that is not in a game is taken first
### Summon returns the account's name once Roblox has started. `Nexus.AccountConnected` fires when it is actually in the game, and `Nexus:WaitUntilReady` waits until its script says it is set up
### `Retries = 2` (0 to 5, in `Who` or `Options`) tries the launch that many more times when it fails or the account never joins; each time `Nexus.Relaunching` fires. Without it the number from the Settings tab is used. When no tries are left the account is freed and you get the reason (from Summon if the launch failed, from `Nexus.LockLost` with "it never joined" if it never connected)
### `Follow = true` (in `Who` or `Options`) joins this account through its Roblox profile, like the Join button there, instead of by place and server. Use it for games that do not let players in the usual way. PlaceId and JobId are then not used
### Following depends on who can join this account (its privacy setting on Roblox; right-click the account, Account utilities, to change it). When its joins are off, or Roblox refuses for another reason, Roblox is not started, the account is freed (so if it was in a game already, that Roblox is closed), and Summon returns nil and the reason. With joins off the `Retries` are not used, as trying again would not help
```lua
local Follower, Why = Nexus:Summon({ Username = 'Bob', Follow = true })

if not Follower then Nexus:Log('Could not follow:', Why) end
```
```lua
local Helper, Why = Nexus:Summon({ Description = 'gold farmer', Retries = 2 })

if Helper then
	if Nexus:WaitUntilReady(Helper, 180) then
		Nexus:SendTo(Helper, 'follow me')
	else
		Nexus:Release(Helper) -- it never got ready: give it back (its Roblox is closed)
	end
end
```

## Waiting in line
### Add `Wait = true` to Claim or Summon and, when every account that fits is in use, the call waits in line instead of failing. The line is first come, first served: when an account is freed (and its Roblox closed), it goes to whoever has waited longest for an account like it. The call returns the account's name once it is locked (and for Summon, launched) for you
### `Wait = 30` gives up after 30 seconds. It still fails straight away when no shared account fits at all
### It works the same whether many accounts want one of a group or all want the same single account
```lua
-- ten accounts can all run this; each gets a farmer as one comes free
local Farmer, Why = Nexus:Claim({ Group = 'Farmers', Wait = true })

-- wait at most a minute for Bob, then launch him here
local Bob, Why = Nexus:Summon('Bob', nil, nil, { Wait = 60 })
```

## \<number\> Nexus:LeaveQueue(\<string\> [optional] Ticket)
### Stops waiting. Call it from another thread (a button, a timer): every waiting Claim and Summon of this account returns nil and 'You left the line.' With a ticket only that one leaves. A script that disconnects, crashes or freezes leaves the line by itself
```lua
task.delay(120, function() Nexus:LeaveQueue() end) -- stop waiting after two minutes, whatever happens
```

## \<table\> Nexus:GetQueue()
### The line, oldest first. Each entry has `Position`, `Owner`, `For`, `Launch`, `Mine`, `Ticket` and `WaitedSeconds`

## \<bool\> Nexus:Launch(\<string\> Account, \<number\> [optional] PlaceId, \<string\> [optional] JobId, \<number\> [optional] Retries)
### Launches an account this one holds. Without a PlaceId it joins this account's own server. If the launch fails (after its tries) the account stays yours, so you can try again; if Roblox starts but the account never connects and no tries are left, it is freed and `Nexus.LockLost` fires with "it never joined"
### A script may only ask for so many launches a minute ("Launches per minute, per account", 6 unless you change it). Over that, Launch and Summon fail with the seconds to wait; a Summon with `Wait` waits for it in line instead

## \<bool\> Nexus:SetReady(\<bool\> [optional] Ready = true)
### For the account that is being used: tells whoever holds it that its script is set up and ready to work. Call it once your script has loaded what it needs. `Nexus:SetReady(false)` takes it back. It is cleared by itself when the account disconnects or is freed
```lua
-- in the farmer's script
Nexus.Claimed:Connect(function(Owner) print('working for', Owner) end)

-- ... load the game, find the farm spot ...
Nexus:SetReady()
```

## \<bool\> Nexus:WaitUntilReady(\<string\> Account, \<number\> [optional] Seconds = 120)
### Waits until an account this one holds has called `Nexus:SetReady()`. Returns true, or false and why not: it was taken away, it is not yours, or the time ran out

## \<bool\> Nexus:Close(\<string\> Account)
### Closes the Roblox of an account this one holds. It stays locked

## \<bool\> Nexus:Release(\<string\> [optional] Account)
### Frees an account this one holds, or every one it holds when no name is given. Its Roblox is closed

### Launches that scripts ask for go one at a time, with the same pause between them as the app's own launches ("Launch delay" on the Settings page), so several accounts never start Roblox in the same second

## \<table\> Nexus:GetAccounts()
### Every account that takes part can read this list, the group, alias and description of each account included, so do not keep anything private in the alias or description of an account that takes part
### The accounts that work together. Each one has `Name`, `UserId`, `Group`, `Alias`, `Description`, `Online`, `Ready`, `Joining` (launched for its owner, not connected yet), `JobId`, `Pc` (the PC it is on when several work as one team, empty for one on the main PC), `Shared`, `CanUseOthers`, `LockedBy`, `HeldSeconds`, `SecondsLeft` (-1 without a time limit), `Mine`, `Free` and `Self`
```lua
for _, Each in ipairs(Nexus:GetAccounts()) do
	if Each.Free and Each.Group == 'Farmers' then print(Each.Name, 'is free') end
end
```

## \<bool\> Nexus:SendTo(\<string\> Account, \<string or table\> Message)
### Sends a message to one account. Returns true, or false and the reason

## \<number\> Nexus:Broadcast(\<string or table\> Message)
### Sends a message to every other connected account that works with others. Returns how many got it

## \<signal\> Nexus.AccountMessage
### Fired with (From, Content) when another account sends this one a message. A message is only ever text or a table: it cannot make an account run a script unless your own script chooses to. A message typed into the Teamwork tab arrives with "Account Control" as From
```lua
Nexus.AccountMessage:Connect(function(From, Content)
	print(From, 'says', Content)
end)
```

## Other signals
### For the account that is being used
* `Nexus.Claimed` (By): another account locked this one
* `Nexus.Released` (By, Reason): this account is free again (its Roblox is about to be closed)

### For the account that holds others
* `Nexus.AccountConnected` (Account, JobId): an account this one holds is in a game and connected
* `Nexus.AccountDisconnected` (Account): it went away
* `Nexus.AccountReady` (Account, Ready): it called `Nexus:SetReady`
* `Nexus.Relaunching` (Account, Reason, RetriesLeft): its launch failed or it never joined, and it is being launched again
* `Nexus.LockLost` (Account, Reason): it was taken away (time ran out, it never joined, freed by hand, no longer allowed)
* `Nexus.Queued` (Position, For, Ticket): a Claim or Summon with Wait joined the line

## A whole example
### A leader that keeps three farmers working, replacing any that it loses
```lua
local Wanted, Mine = 3, {}

local function Hire()
	while true do
		local Farmer = Nexus:Summon({ Group = 'Farmers', Wait = true, Retries = 2 })

		if not Farmer then task.wait(10) continue end -- nobody to hire, or left the line: try again in a while

		Mine[Farmer] = true -- from here on, losing it (see below) hires a replacement

		if Nexus:WaitUntilReady(Farmer, 180) then
			Nexus:SendTo(Farmer, 'farm')
			return
		end

		-- It never got ready. If it is still ours give it back and look for another; if it was taken away meanwhile,
		-- LockLost has already started a replacement.
		if not Mine[Farmer] then return end

		Mine[Farmer] = nil
		Nexus:Release(Farmer)
	end
end

Nexus.LockLost:Connect(function(Farmer)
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
* `GET /LockAccount?Owner=Name&Group=Farmers` locks a free shared account for `Owner` and returns its name (needs "Allow LaunchAccount", like everything below that acts on accounts). It takes `Account` (a username), `Group`, `Alias`, `Description`, `Match`, `All`, `Online` and `Seconds`, like Nexus:Claim.
* `GET /LaunchAndLock?Owner=Name&Match=farmer&PlaceId=123&JobId=...` does the same and launches it (needs "Allow LaunchAccount"). `Retries` works as for Summon. Over the launches-per-minute limit it answers 429.
* `GET /UnlockAccount?Account=Name` frees an account whoever holds it; with `&Owner=Name` only when that account holds it (needs "Allow LaunchAccount": freeing closes that account's Roblox).

`Owner` must be an account with "Can use other accounts" ticked. A lock taken this way for an account that is not
connected is kept until it is unlocked, its time runs out, or that account connects and then goes away again.

## To call a command function in your autoexecute, use `Nexus.Commands.<whatever_function_you_want_to_call>()` without the <>
### Example autoexecute script:
```lua
repeat task.wait() until game:IsLoaded() and Nexus

if not Nexus.IsConnected then Nexus.Connected:Wait() end

Nexus.Commands.performance()

-- Anything else you want here
```

## Execute \<Script\>
### Executes a script on the checked clients

## Teleport \<PlaceId\> \<JobId\>
### Teleports the client to the given PlaceId & JobId if provided

## Rejoin
### Makes the client rejoin the same server

## Mute
### Mute the client's game

## Unmute
### Unmute the client's game

## Performance \<Target FPS\>
### Enables performance mode for the client reducing CPU usage by 70-95%. Sets the FPS cap to 8 (or Target FPS) if FPS unlocker is enabled, the graphics level to 1 and disables rendering when the roblox window is not in focus.


# Several PCs as one team

Accounts on two or more PCs can work together as if they were all on one: they lock, launch and message each other, wait
in the same line, share values, channels and jobs, and have one leader. Your scripts need no change for it.

One PC is the **main PC** and keeps all of that, so choose one that stays on. The others **join** it.

1. On the main PC, open Account Control, Teamwork, **Several PCs**, and choose **Make main PC**. If Windows Firewall does not let the others in yet, click **Allow** there.
2. Click **Add a PC**. It shows a code that works once, for ten minutes.
3. On the other PC open the same window, choose **Join a team** and give it the code.
4. Both PCs show a number. If it is the same, click **Allow this PC** on the main PC. If it differs, somebody changed the code on its way: don't allow it.
5. On the PC that joined, click "Get Nexus.lua" again and use that file there: an older one cannot take part.

The PCs have to be on the same home network. When they are not, install Tailscale on both and choose "Anywhere, with
Tailscale" on the main PC. PCs are never reached over the open internet.

## What is shared and what is not
### Shared: locks, the line, launches, messages, `Nexus.Shared`, channels, questions, jobs, barriers, `Nexus:Lock` and `Nexus:Leader`
### Each PC's own: `Nexus:Echo`, saved states, script settings, saved scripts, figures and their rules, panels, the Output tab, notifications, screenshots, and the scripts that run in the account manager. On a PC that joined, those last ones have shared values and jobs of their own, not the team's
### The Teamwork tab of the main PC shows the whole team, with the PC of each account, and its rules (launches per minute, tries, time to join) count for everyone. Requests about locks and the line through the web server have to go to the main PC
### An account that is on both PCs counts on the main PC only

## What the main PC can do on the others
### It can launch and close the accounts there that have "Other accounts can use it" ticked, and send messages to those that take part. It cannot run scripts there, and no cookie or password ever leaves a PC. Everything between the PCs is encrypted
### The main PC sees the name, group, alias, description and user id of the accounts that take part, as do all scripts in the team. Of the other accounts under Account Control it only sees the name

## When a PC is away
### If the connection ends, the accounts on the PC that joined reconnect by themselves, and until the main PC is back what they ask the team for fails with the reason. `Nexus.LockLost` does not fire for that alone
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

## \<bool\> Nexus.Shared:Set(\<string\> Key, \<value\> Value)
### Stores a value. nil takes it away, and so does `Nexus.Shared:Remove(Key)`. Returns true, or false and the reason
### Everything stored here survives a crash of the account manager. Should the disk refuse it, true comes with a second result that says so
```lua
Nexus.Shared:Set('Boss', { Alive = true, JobId = game.JobId })
```

## \<value\> Nexus.Shared:Get(\<string\> Key, \<value\> [optional] Default)
### The value, or Default when there is none
```lua
local Boss = Nexus.Shared:Get('Boss', {})
```

## \<table\> Nexus.Shared:GetAll(\<string\> [optional] Beginning)
### Every value by its key, or those whose key starts with Beginning (without a * here)

## \<number\> Nexus.Shared:Add(\<string\> Key, \<number\> [optional] Amount = 1)
### Adds to a number in one step and returns the new number. Accounts that add at the same moment all count. A key without a value counts as 0, and a negative Amount takes away
```lua
local Total = Nexus.Shared:Add('Gold', 500)
```

## \<value\> Nexus.Shared:Update(\<string\> Key, \<function\> Change)
### Changes a value safely: Change gets the old value and returns the new one (nil leaves it as it is). When another account changes it at the same moment, Change is called again with the newer value, so it should only work the value out and not do anything else. Returns the value that is there now, or nil and the reason
```lua
Nexus.Shared:Update('Areas', function(Areas)
	Areas = Areas or {}
	Areas[game.Players.LocalPlayer.Name] = 'Forest'
	return Areas
end)
```

## \<connection\> Nexus.Shared:OnChange(\<string\> Key, \<function\> Callback)
### Calls Callback with (Value, Key, By) each time the value changes, also when this account changed it itself. Value is nil when it was taken away. A * at the end watches every key that starts like that. Changes within a twentieth of a second of each other are told once, with the newest value. Stop with `:Disconnect()`. An account can watch at most 100 keys, and one with a * counts as one; when it cannot watch it returns nil and the reason
### While both switches are off for the account it returns the connection and why nothing comes yet. Once one is turned on it tells what changed meanwhile, and goes on from there
### After a lost connection it goes on by itself, and tells you when the value of a whole key (not one with a *) changed meanwhile
```lua
Nexus.Shared:OnChange('Boss', function(Boss, Key, By)
	if Boss and Boss.Alive then print(By, 'found the boss in', Boss.JobId) end
end)
```


# Questions, tables and channels

These need "Can use other accounts" or "Other accounts can use it" ticked too, on both sides.

`Nexus:SendTo` and `Nexus:Broadcast` also take a table instead of text. It arrives in `Nexus.AccountMessage` as a table. What a
table may hold is the same as for the shared memory above, and so is its size: 64 KB. Text may be a little under 256 KB.

## \<void\> Nexus:Handle(\<string\> Name, \<function\> Function)
### Answers what other accounts ask for by this name. The function gets (From, Data), may take its time, and what it returns is the answer. nil instead of a function takes it away

## \<value\> Nexus:Ask(\<string\> Account, \<string\> Name, \<value\> [optional] Data, \<number\> [optional] Seconds = 15)
### Asks another account and waits for its answer, for at most Seconds (600 at most). Returns the answer, or nil and why there is none: it is not connected, it does not answer to that name, its function had an error, it disconnected, or the time ran out. An account can wait for at most 100 answers at once
```lua
-- on Bob
Nexus:Handle('Gold', function(From, Data) return { Gold = 1500, Area = 'Forest' } end)

-- on another account
local Answer, Why = Nexus:Ask('Bob', 'Gold')

if Answer then print(Answer.Gold) else print('No answer:', Why) end
```

## \<channel\> Nexus:Channel(\<string\> Name)
### A channel is a name accounts can listen to, so a message only reaches those it is meant for. Capital letters (A to Z) in the name do not matter. A name may have 100 characters and no *
* `Channel:Send(Message)` sends text or a table to every other account that listens, and returns how many got it. The sender does not have to listen itself
* `Channel:OnMessage(Function)` listens: Function gets (From, Message). It returns a connection, or nil and the reason; `:Disconnect()` stops it. While both switches are off for the account it returns the connection and why nothing comes yet, and starts by itself when one is turned on. An account can listen to at most 50 channels. It goes on by itself after a lost connection
```lua
local Boss = Nexus:Channel('Boss')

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

## \<string\> Nexus.Jobs:Add(\<string\> Queue, \<value\> [optional] Data, \<table\> [optional] Options)
### Adds a job and returns its id, or nil and the reason. Data is what the job needs to know: text, a number, true or false, or a table of those
* `Tries` how many times it may be handed out before it is given up on (3, at most 100)
* `Once` a name: while a job with that name is in the queue or being done, no second one is added: you get the id of the one that is there, which stays as it was. To change its Every or Priority, remove it first. For a script that adds its jobs every time it starts
* `Priority` a whole number from -1000 to 1000 (0). The highest is handed out first; those with the same one in the order they could be taken
* `In` how many seconds from now it can be taken (at most 30 days). The time also passes while the account manager is closed, and while it waits for the jobs in After. It is looked at every 2 seconds, as is Every
* `Every` it comes back this many seconds after it was done or given up on (at most 30 days), until it is removed. It keeps its id and has all its Tries again, but In and After count for the first time only. Use it with Once, or every start of the script adds another one
* `After` the id of a job that has to be done first, or a list of up to 50. When one of those is given up on or removed, so is this one. A job that is over already is not waited for, also when it was given up on, so check that Add gave you an id. Of one that repeats, the next time it is done counts; a time it is given up on does not
```lua
for _, Area in ipairs({ 'Forest', 'Cave', 'Desert' }) do
	Nexus.Jobs:Add('Farm', { Area = Area }, { Once = Area })
end

-- The boss is back an hour after it was beaten, and matters more than the areas
Nexus.Jobs:Add('Farm', { Area = 'Boss' }, { Once = 'Boss', Every = 3600, Priority = 10 })

-- One account gathers wood, and only then another one builds
local Wood = Nexus.Jobs:Add('Gather', 'Wood')
if Wood then Nexus.Jobs:Add('Build', 'House', { After = Wood }) end
```

## \<job\> Nexus.Jobs:Take(\<string\> Queue, \<table\> [optional] Options)
### Takes the next job, or returns nil when there is none. When something went wrong the reason is the second result
* `Wait` how many seconds to wait for a job when there is none (0, at most a day)
* `Seconds` how long this account may take before the job goes to another one (no limit, otherwise at most a day). Without it, a job that is never ended with Done or Fail stays with this account for as long as its script is connected

A job has `Id`, `Queue`, `Data`, `AddedBy`, `Turn` (1 the first time it is handed out, and one more each time after that, also when it repeats) and `Lost` (false, or why it is no longer this account's).
* `Job:Done(Result)` it is done. Result is optional and goes to the account that added it
* `Job:Fail(Reason)` this account could not do it. It goes back for another try
### Both return true, or false and the reason. When the connection is gone just then they return false, and are sent again by themselves once it is back
```lua
while true do
	local Job, Why = Nexus.Jobs:Take('Farm', { Wait = 60 })

	if Job then
		local Success, Problem = pcall(Farm, Job.Data.Area)

		if Success then Job:Done() else Job:Fail(Problem) end
	elseif Why then
		task.wait(5) -- not connected right now
	end
end
```

## \<table\> Nexus.Jobs:Mine()
### The jobs this account still has, also from before its script started again, for example after a teleport. Call it once Nexus is connected: otherwise the table is empty, and the second result is the reason. Without this they go back to the queue once the time in the Settings tab is over

## \<bool\> Nexus.Jobs:Remove(\<string\> Id)
### Forgets a job, also one that repeats or is being done, and the jobs that wait for it. False when it was over already, or with the reason as the second result when something went wrong

## \<number\>, \<number\>, \<string\>, \<number\> Nexus.Jobs:Count(\<string\> Queue)
### How many jobs can be taken now, how many are being done, the reason when something went wrong, and how many cannot be taken yet (because of In, Every or After)

## \<number\> Nexus.Jobs:Clear(\<string\> Queue)
### Forgets the jobs of the queue that nobody has taken yet, and those that wait for them. One that repeats and is being done does not come back, unless it is added again with the same `Once` and `Every` meanwhile. Returns how many there were in this queue

## Nexus.Jobs.Finished
### Fired with a table when a job this account added is over: `Id`, `Queue`, `Data`, `Ok`, and `By` and `Result`, or `Reason` when it was given up on. For one that repeats, each time. Not for one that was removed or cleared, but for those that waited for it. Only while this account is connected
```lua
Nexus.Jobs.Finished:Connect(function(Job)
	print(Job.Data.Area, Job.Ok and 'done by ' .. Job.By or 'given up: ' .. Job.Reason)
end)
```


# Going on after a crash

Account Control can keep where a script was, so that it goes on from there after a crash, a rejoin or a restart of the PC. Each
account has its own, needs no tick boxes for it, and cannot see another account's. It goes when the account is removed from
Account Control or from the app. What can be saved is the same as for the shared memory; an account can save 20 things of
at most 64 KB, and 256 KB in all. A crash of the account manager does not take what was saved; only when the PC loses power can
the last second or so be lost.

## \<bool\> Nexus:SaveState(\<value\> Value, \<string\> [optional] Name)
### Saves a value in place of the one before it. Name keeps several apart. Returns true, or false and the reason
### After true it is written down: a crash of Roblox or of the account manager does not take it

## \<value\> Nexus:GetState(\<string\> [optional] Name)
### What was saved last, or nil. If there is a second result it could not be read right now, which is not the same as nothing saved

## \<bool\> Nexus:ClearState(\<string\> [optional] Name)
### Forgets it
```lua
local State, Problem = Nexus:GetState()

while Problem do task.wait(5) State, Problem = Nexus:GetState() end

State = State or { Step = 1 }

for Step = State.Step, #Steps do
	Nexus:SaveState({ Step = Step })
	Steps[Step]()
end

Nexus:ClearState()
```


# Telling you something

## \<bool\>, \<string\>, \<table\> Nexus:Notify(\<string\> Text, \<table\> [optional] Options)
### Tells you something in your Discord channel and as a Windows notification, whichever you have set up in Settings. The script never sees the webhook. No tick boxes are needed; "Let scripts send notifications" in Account Control's settings turns it off for every script
* `Screenshot = true` adds a picture of this account's Roblox window (Discord only). The picture shows what is on the screen, so also names you hide in the app
### Returns true, or false and why it was not shown. The third result is a table with `Discord`, `Windows` and `Screenshot` (which of them it was) and, when a screenshot was asked for but not sent, `ScreenshotError` with the reason
### Every text that is not refused is also in the Output tab. An account can send 10 a minute and all accounts together 30; a text is cut at 500 characters. Nobody is pinged by an @ in it. Usernames you hide in the app are hidden in it too
### Windows shows none while the account manager is in front, and only about the first 250 characters. When several come within half a minute it shows the first, and then the newest with how many more there were; Discord gets them all
```lua
Nexus:Notify('Found a Dragon Egg!', { Screenshot = true })
```


# Showing figures

What a script shows with these is in the Stats tab of Account Control: a row for each account, and a graph of a number over the
last hour, day or week, for one account or for all of them together, with how much it goes up in an hour. No tick boxes are needed.

Numbers are written down every ten minutes and kept for a week, also after a restart. "Export…" saves them as a file for a spreadsheet:
a row for each account and time, a column for each name. Text is not kept. There is room for 2,000 numbers over all accounts, such as
10 each for 200 accounts; more than that are only in the graph of the last hour. Keep names the same and put what changes in the value:
of an account that comes up with more than 300 names in a day, the rest are shown but not kept. Removing an account takes its numbers away too.

## \<void\> Nexus:SetStat(\<string\> Name, \<value\> Value)
### Shows a number, text, or true or false under a name. nil takes it away. Call it as often as you like: only changes are sent, at most twice a second. An account can show 30, and more are left out; the table has room for 30 different names over all accounts. A name is cut after 40 characters and a text after 100
```lua
while task.wait(1) do
	Nexus:SetStat('Gold', Player.leaderstats.Gold.Value)
end
```

## \<void\> Nexus:SetStats(\<table\> Values)
### Several at once
```lua
Nexus:SetStats({ Gold = 1500, Area = 'Forest', Boss = true })
```


# Finding servers

## \<table, string\> Nexus:GetServers([optional] \<table\> Options)
### The public servers of a place that have room, emptiest first: a list of { JobId, Players, MaxPlayers, Ping }. nil and the reason when Roblox did not send them. The server the account is in is left out. No tick boxes are needed
### Options: PlaceId (this place unless you say otherwise), MinPlayers, MaxPlayers, FreeSlots (1), MaxPing, Limit (25, at most 100), and Fullest = true for the fullest first
### The app looks once for all accounts and keeps a list for 30 seconds, so many accounts can ask at once. It reads the first 300 servers, and looks at most 12 times a minute, of which 6 for one account. An account can have 20 requests waiting at once
### The options choose from those 300. In a popular game the 300 emptiest all have one or two players, so MinPlayers = 10 finds nothing there: add Fullest = true, which starts at the other end. When Roblox limits how often it may be asked, the answer can take two minutes
```lua
local Servers, Why = Nexus:GetServers({ MaxPlayers = 5 })

if Servers and #Servers > 0 then
	local Pick = Servers[math.random(#Servers)] -- not always the first: other accounts have the same list
	game:GetService('TeleportService'):TeleportToPlaceInstance(game.PlaceId, Pick.JobId)
end
```

# Script errors

The errors of all accounts' scripts are red lines in the Output tab; tick Errors in its filter to see only those. The same error is
one line, with how often it happened. Click it to see on which accounts, when, and what called it: one that comes from every account is a mistake in the script, one from a single account has to do with that account.
Where an error has the account's own username in it, it says [account]. Errors of scripts you run under Scripts, Executor, of Auto Execute, of
Nexus:Load and of the functions of buttons, other controls and commands get there by themselves, and so do those no script caught. Errors in the game's own scripts are left out. They are gone after the app is closed.

## \<void\> Nexus:ReportError(\<string\> Error, [optional] \<string\> Trace)
### Adds an error your script caught itself. Up to 20 different ones a second for each account; the same one is counted
```lua
local Ok, Why = pcall(SellEverything)
if not Ok then Nexus:ReportError('Selling: ' .. Why) end
```


# Rules

In the Stats tab, the button "Rules…" lets you say what should happen when a figure your scripts show with Nexus:SetStat does something, without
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

## \<table, string\> Nexus:Settings(\<string\> Script, \<table\> List)
### List holds a table for each setting (1 to 50): Name and Default, and if you like Text (what the app calls it), Min, Max and Step for a number, and Options (texts) for a list to choose from. A Default of true or false makes a switch, a number a number box, and text a text box (at most 500 characters)
### Returns the settings: Settings:Get(Name) gives the value for this account, Settings:OnChange(Function) calls your function with (Name, Value) each time you change one in the app. When Account Control refuses the list they stay at their defaults, and a second result says why. When its answer takes too long they come later, and OnChange tells
### Scripts only read them. A value that no longer fits after you changed the list counts as not set
### Accounts that run different versions of a script each go by the list of their own version; the app shows the one listed last. Settings of up to 100 scripts are remembered: after that, those that nobody uses and you never changed make room
```lua
local Settings = Nexus:Settings('Farm', {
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

## \<bool, ...\> Nexus:Load(\<string\> Name, [optional] ...)
### Runs the saved script. What comes after the name reaches the script as its `...`. Returns true and what the script returned, or false and the reason: there is no such script, it has a mistake in it, or it ran into an error. What it prints shows in the Output tab, except while the account is not connected to Account Control
### It returns when the script ends, so start one that never ends with task.spawn. A script that only returns a table of functions can be shared by all your other scripts this way
```lua
-- In Auto Execute: always start the newest version
local Ok, Why = Nexus:Load('Farm', 'Cave')
if not Ok then Nexus:Log('Farm stopped: ' .. tostring(Why)) end

-- A script called Tools ends with: return { Sell = function() ... end }
local Loaded, Tools = Nexus:Load('Tools')
if Loaded then Tools.Sell() end
```

## \<table, string\> Nexus:GetScripts()
### The names of the saved scripts, or nil and the reason


# Waiting for each other

## \<bool, number or string\> Nexus:Barrier(\<string\> Name, \<number\> Count, [optional] \<number\> Seconds)
### Waits until that many accounts, this one included, are waiting at the same name, and then lets all of them go on together. Returns true and this account's place (1 came first), or false and the reason. It gives up after 600 seconds unless you say otherwise (at most 3600)
### Needs "Can use other accounts" or "Other accounts can use it". An account that disconnects, or whose script is stopped while it waits, no longer counts
### An account counts once: when it starts waiting at a name where it waits already, the older call returns false. Everyone has to give the same number (1 to 200): a call with another number than that of the accounts waiting there returns false at once. The same name can be used again and again, in a loop for example. An account can wait at 20 names at once
```lua
local Together, Place = Nexus:Barrier('BossRoom', 5)

if Together then
	if Place == 1 then OpenTheDoor() end
	FightTheBoss()
end
```


# One leader for a team

## \<table\> Nexus:Leader(\<string\> Name)
### Joins the accounts of which one leads. The first that joined leads; when it leaves, teleports, crashes, or is silent for about 15 seconds, the one that joined next takes over by itself. An account that comes back joins at the end of the line. Returns the team, or nil and the reason
### Needs "Can use other accounts" or "Other accounts can use it". While both are off it returns the team and why it does not take part yet, and does as soon as one is turned on. An account can join 20 teams. It joins again by itself after a lost connection
* `Team:IsLeader()` says whether this account leads now, `Team:GetLeader()` gives the leader's name, or nil
* `Team:OnChange(Function)` calls your function with (Leader, IsMe), at once when there is a leader and at each change. Leader is nil when there is none, also while this account is not connected. It returns a connection; `:Disconnect()` stops it
* `Team:Pass()` lets the next account lead. Returns true, or false and the reason
* `Team:Leave()` leaves, for every script of this account that uses the team
### Keep what the leader has to know in Nexus.Shared, so that the next one can go on from there. Ask IsLeader again after every wait: another account may lead by then
```lua
local Team = Nexus:Leader('Farm')

while task.wait(1) do
	if Team:IsLeader() then
		local Round = Nexus.Shared:Add('Round')
		Nexus:Channel('Farm'):Send({ Round = Round, Area = 'Cave' })
	end
end
```

# One at a time

## \<bool, ...\> Nexus:Lock(\<string\> Name, \<function\> Function, [optional] \<table\> Options)
### Runs the function while no other script, of this account or another, has the lock of that name. The others wait in line. Returns true and what the function returned, or false and the reason (also when the function ran into an error)
### Needs "Can use other accounts" or "Other accounts can use it". The lock comes free when the function ends, its script is stopped, or the account disconnects or is silent for about 15 seconds. An account can have or wait for 50 locks at once. A script that asks for a lock it has already gets false
### Options: Wait, how many seconds to wait (0 does not wait, at most a day; without it there is no limit), and Places, how many may have it at once (1, at most 200). Everyone has to give the same Places: a call with another number than that of those who have it or wait returns false at once
### The function gets a function that tells whether the lock is still held. Ask it before something that matters when the connection may have been lost meanwhile: the function goes on then, though another account can have the lock. These locks have nothing to do with the accounts you lock with Nexus:Claim, so Nexus.LockLost does not fire for them
```lua
Nexus:Lock('Trader', function(StillMine)
	WalkToTrader()
	if StillMine() then Trade() end
end)

-- At most three accounts in the boss room, and do something else when it is full
local Went = Nexus:Lock('BossRoom', FightTheBoss, { Places = 3, Wait = 0 })
```


# Talking to the account manager's own scripts

## \<bool, string\> Nexus:TellManager(\<value\> Message)
### Sends text or a table to the scripts under "In this app" (Scripts tab) that listen with `OnMessage`. Returns true, or false and the reason, such as that none is listening. No tick boxes are needed
```lua
Nexus:TellManager('Backpack full')
Nexus:TellManager({ Event = 'Died', Boss = 'Dragon' })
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

## \<table\> GetAccounts(\<string | table\> [optional] Filter)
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
### Each account is a table with Username, DisplayName, Alias, Description, Group, UserId, SignedIn, InAccountControl, Connected (its client is connected to Account Control), Ready (it called `Nexus:SetReady()`), JobId (the server it is in, while connected) and LockedBy. The table is a picture of that moment: call GetAccounts or GetAccount again for fresh values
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

## \<table?\> GetAccount(\<string\> Username)
### One account by its username, or nil

## \<bool, string?\> Launch(\<account\> Account, \<number\> PlaceId, \<string\> [optional] JobId)
### Launches an account into a place, as the Join button does, and waits until Roblox has been started. An account is a username or an account from GetAccounts. Returns true, or false and the reason. An account whose Roblox is just being closed (it was freed a moment ago) is not launched. Launches go one at a time with your "Launch delay" setting between them, so a loop over many accounts paces itself
### A launch that worked only means Roblox was started. Use WaitForConnection to know the account really got in

## \<number\> Close(\<account | list\> Accounts)
### Closes the Roblox that was launched for these accounts. Returns how many Roblox processes were closed, which can be more than one for an account

## \<bool, table?\> WaitForConnection(\<account | list\> Accounts, \<number\> [optional] Seconds = 120)
### Waits until the client of every one of these accounts is connected to Account Control. Returns true, or false and the usernames that did not connect in time. The accounts must be in Account Control and it must be switched on, and Nexus.lua has to run in their clients. If Account Control is off, an account is not in it, or the list is empty, the script ends with an error that says so (wrap the call in `pcall` to carry on instead)

## \<bool, table?\> WaitForReady(\<account | list\> Accounts, \<number\> [optional] Seconds = 120)
### The same, but waits until each account's own script has called `Nexus:SetReady()`

## \<bool, table?\> WaitForDisconnect(\<account | list\> Accounts, \<number\> [optional] Seconds = 120)
### Waits until none of these accounts is connected any more

## \<bool\> IsConnected(\<account | list\> Accounts) and \<bool\> IsReady(\<account | list\> Accounts)
### Whether all of them are, right now. An empty list gives false

## \<number\> AddToAccountControl(\<account | list\> Accounts)
### Puts accounts in Account Control's list, so their clients can connect. Returns how many were not there yet

## \<number\> Execute(\<account | list\> Accounts, \<string\> Code)
### Sends code to run in the clients of these accounts, as Scripts, Executor does. Returns how many connected clients it was sent to

## \<number\> Message(\<account | list\> Accounts, \<string\> Text)
### Sends a message that arrives in their scripts as `Nexus.AccountMessage`, from "Account Control". Returns how many connected clients got it

## \<number\> SetAlias(\<account | list\> Accounts, \<string\> Alias)
### Changes the alias of these accounts and saves it, as the Accounts page does. `""` clears it, 50 characters at most. The account tables you passed show the new `Alias` straight away. Returns how many accounts it was set on. `Account:SetAlias("Done")` works too

## OnMessage, OnConnect, OnDisconnect, OnReady(\<function\> Function)
### Calls your function when something happens, instead of you having to look again and again:
* `OnMessage(function(Account, Message) ... end)`: an account's script used `Nexus:TellManager(Message)`; Message is the text or table it sent
* `OnConnect(function(Account) ... end)`: its client connected to Account Control and its script is listening (after every join and teleport). Accounts that are connected already when your script starts are not told: look with `GetAccounts({ Connected = true })`
* `OnDisconnect(function(Account) ... end)`: its client is gone. That is also so at the start of every teleport, after which it connects again, and for every account when you stop Account Control
* `OnReady(function(Account) ... end)`: its script called `Nexus:SetReady()`. Only accounts that have "Can use other accounts" or "Other accounts can use it" ticked can do that
### Your functions are called one at a time, while your script waits in `Wait` and after it has come to its end. What happens at another moment (during a Launch or a WaitForConnection, or while one of your functions is still busy) waits its turn, up to 5000 messages, of which 1000 (or about 1 MB) of one account. When there are more, `Nexus:TellManager` returns false
### A script with such functions does not finish: it runs until you stop it, or it calls Stop. An error in one of them is printed, and the script goes on; an error in the script itself ends it, functions and all
### Each of these returns a function that ends it: `local Quit = OnConnect(...)`, and later `Quit()`
### A message holds whatever the account's script put in it, and any script in that client can send one. Check it before you act on it, and never pass it on to `Execute`

## Every(\<number\> Seconds, \<function\> Function)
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

## \<number\> Wait(\<number\> Seconds) and \<void\> Stop()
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
