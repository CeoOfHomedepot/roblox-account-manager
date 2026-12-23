-- A script that trusts what it is sent too much, run inside the app by test_24_events_hostile.py
local kept = {}

OnDisconnect(function(Account) print("disconnect", Account.Username) end)

local Quit = OnMessage(print) -- a function of the app itself

OnMessage(function(Account, Message)
	if type(Message) ~= "table" then return end

	if Message.Quiet then Quit() print("quiet")
	elseif Message.When then print("date", os.date("*t", Message.When).year)
	elseif Message.Find then print("found", pcall(string[Message.How], "some text", Message.Find, Message.With))
	elseif Message.Plain then print("plain", string.find("a" .. Message.Plain, Message.Plain, 1, true))
	elseif Message.Fail then error("bad message: " .. string.rep("\n", Message.Fail))
	elseif Message.Slow then print("slow") Wait(Message.Slow)
	elseif Message.Say then print("say", Account.Username, Message.Say)
	elseif Message.Keep then kept[#kept + 1] = Message.Keep
	end
end)

print("PHASE ready")
