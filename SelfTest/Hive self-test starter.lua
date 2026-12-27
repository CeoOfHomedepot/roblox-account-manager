-- Hive self-test starter, for Account Control: Scripts, In this app.
-- Launches accounts of one group, runs "Hive self-test" (saved under Scripts, Executor) on the first of them, and shows the result.
-- It also tries the functions that scripts in this tab have.
--
-- The accounts have to be in Account Control with both teamwork boxes ticked, and must not be in a game.
-- Afterwards the first account has the test's Place ID and Job ID in the Control tab, and Auto relaunch off: put yours back.

local Group = "My group"     -- where to take the accounts from
local Exclude = {}           -- accounts of it to leave alone, such as { "bob", "amy" }
local PlaceId = 914010731    -- the game to test in (Ro-Ghoul)
local Second = true          -- also launch a second account, for everything accounts do together

local Passed, Failed = 0, 0

local function Check(Name, Ok, Got)
	if Ok then Passed = Passed + 1 print("ok     " .. Name)
	else Failed = Failed + 1 print("FAIL   " .. Name .. "   got: " .. tostring(Got)) end
	return Ok
end

local Free = GetAccounts({ Group = Group, InAccountControl = true, Connected = false, SignedIn = true, Exclude = Exclude })

print(#Free .. " accounts of " .. Group .. " can be used")

if #Free == 0 then return end

local Main, Helper, Spare = Free[1], Second and Free[2], Second and Free[3]

print("Tests on " .. Main.Username .. (Helper and ", helped by " .. Helper.Username or "") .. (Spare and ", locks " .. Spare.Username or ""))

Check("GetAccount", GetAccount(Main.Username).UserId == Main.UserId)
Check("GetAccounts with Exclude", #GetAccounts({ Group = Group, Exclude = Main.Username }) == #GetAccounts({ Group = Group }) - 1)
Check("AddToAccountControl, one that is in it", AddToAccountControl(Main) == 0)
Check("SetAlias, to what it is", SetAlias(Main, Main.Alias or "") == 1)
Check("Time", math.abs(Time().Unix - os.time()) <= 2 and tostring(Time({ Year = 2027, Month = 1, Day = 31 }):Add({ Months = 1 })) == "2027-02-28 00:00:00", Time())
Check("IsConnected and IsReady before the launch", not IsConnected(Main) and not IsReady(Main))

local Settings = "{ Manager = true, Teleport = true, Relaunch = true, Click = 90"
	.. (Helper and ", Helper = '" .. Helper.Username .. "'" or "") .. (Spare and ", Spare = '" .. Spare.Username .. "'" or "") .. " }"
local Joins, Over = 0, false

-- After every join, so also after the rejoin and the teleport at the end of the test
OnConnect(function(Account)
	if Over then return end

	if Account.Username == Main.Username then
		Wait(5)

		if Over or not IsConnected(Account) then return end -- it is on its way to another server

		Joins = Joins + 1
		Check("Execute, join " .. Joins, Execute(Account, "Hive:Load('Hive self-test', " .. Settings .. ")") == 1)
	elseif Helper and Account.Username == Helper.Username then
		Wait(3)
		Execute(Account, "Hive:Load('Hive self-test', { Part = 'helper' })")
	end
end)

local Readied, Left, Ticks = false, false, 0

OnReady(function(Account) Readied = true end)
OnDisconnect(function(Account) Left = true end)
Every(1, function()
	Ticks = Ticks + 1

	if Ticks < 1800 then return end

	print("FAIL   the test was not over after half an hour. What it did so far is in the Output tab")
	Close(Main)
	if Helper then Close(Helper) end
	Stop()
end)

OnMessage(function(Account, Message)
	if type(Message) ~= "table" or Account.Username ~= Main.Username then return end

	if Message.SelfTest == "ping" then
		Check("Message", Account:Message("self-test pong " .. (Message.Number + 1)) == 1)
	elseif Message.SelfTest == "over" then
		Over = true
		Check("OnReady", Readied) Check("OnDisconnect", Left) Check("Every", Ticks > 3, Ticks) Check("IsConnected", IsConnected(Main))
		Check("Close", Close(Main) >= 1)
		Check("WaitForDisconnect", WaitForDisconnect(Main, 60))
		if Helper and IsConnected(Helper) then Close(Helper) end
		print("In Roblox: " .. tostring(Message.Passed) .. " ok, " .. tostring(Message.Failed) .. " failed, " .. tostring(Message.Skipped) .. " skipped")
		print("Here: " .. Passed .. " ok, " .. Failed .. " failed")
		Stop()
	end
end)

local Launched, Why = Launch(Main, PlaceId)

if not Check("Launch", Launched, Why) then Stop() end
if not Check("WaitForConnection", WaitForConnection(Main, 180)) then Stop() end
