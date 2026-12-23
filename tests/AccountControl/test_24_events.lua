-- OnMessage, OnConnect, OnDisconnect, OnReady and Every, run inside the app by test_24_events.py
local ticks, inHandler, overlaps = 0, false, 0
local seen = 0

local function alone(work)
	return function(...)
		if inHandler then overlaps = overlaps + 1 end
		inHandler = true
		work(...)
		inHandler = false
	end
end

OnConnect(alone(function(Account) print("connect", Account.Username, Account.Connected) end))
OnDisconnect(alone(function(Account) print("disconnect", Account.Username) end))
OnReady(alone(function(Account) print("ready", Account.Username) end))

OnMessage(alone(function(Account, Message)
	if type(Message) == "table" then
		if Message.Many then
			seen = seen + 1
			if Message.Many == 500 then print("many", seen) end
		else
			print("table", Account.Username, Message.Event, Message.List[2], Message.Deep.On, Message.Big)
		end
	elseif Message == "fail" then
		inHandler = false
		error("on purpose")
	elseif Message == "endless" then
		print("endless begins")
		while true do end
	elseif Message == "slow" then
		Wait(1)
		print("slow done")
	else
		print("text", Account.Username, Message)
	end
end))

local Quit
Quit = Every(0.2, function()
	ticks = ticks + 1
	if ticks == 5 then Quit() print("ticks", ticks) end
end)

print("bad", pcall(Every, 0, print), pcall(OnMessage), pcall(Every, 5))
print("PHASE waiting")
local before = os.time()
Wait(4)
print("waited", os.time() - before)
print("PHASE end")
Every(0.5, function() if overlaps > 0 then print("overlap", overlaps) end end)
