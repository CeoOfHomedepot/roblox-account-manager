-- The odd corners of OnMessage, OnConnect, OnDisconnect, OnReady and Every, run inside the app by test_24b_events_edges.py
local kept = {}
local bursts = 0

OnMessage(function(Account, Message)
	if type(Message) == "table" then
		if Message.Burst then
			bursts = bursts + 1
			if bursts == Message.Burst then print("burst", bursts) end
		elseif Message.Bad == "date" then print(os.date("%Y", 1e18))
		elseif Message.Bad == "format" then print(string.format("%d", 1e300), string.format("%.500f", 1))
		elseif Message.Bad == "char" then print(string.char(-5), string.char(1e12))
		elseif Message.Bad == "deep" then
			local function down(n) return 1 + down(n + 1) end
			down(1)
		elseif Message.Bad == "own table" then error({ Code = 5 })
		elseif Message.Bad == "nothing" then error()
		else
			local parts = {}
			for key, value in pairs(Message) do parts[#parts + 1] = tostring(key) .. "=" .. tostring(value) end
			table.sort(parts)
			print("table", table.concat(parts, " "))
		end
	elseif Message == "once" then
		-- set inside another one, and gone after its first call
		local Quit
		Quit = OnMessage(function(_, Text) print("nested", Text) Quit() end)
	elseif Message == "two" then
		print("two done")
	elseif Message == "grow" then
		kept[#kept + 1] = string.rep("x", 1000000)
	else
		print(type(Message), Message)
	end
end)

-- Functions of the app and of Lua itself, not written in the script
OnReady(print)
local beats = 0
local Quit = Every(0.3, tostring)
Every(0.3, function() beats = beats + 1 end)

-- Loops for ever in the middle of the main script's Wait would hold it: a short one must not
OnConnect(function(Account) for i = 1, 20000 do beats = beats + 0 end print("in", Account.Username, Account.Connected) end)
OnDisconnect(function(Account) print("out", Account.Username) end)

print("PHASE waiting")
Wait(3)
Quit()
print("beats", beats >= 7 and beats <= 10, beats)
print("PHASE end")
