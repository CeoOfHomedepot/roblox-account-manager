-- OnMessage under load, run inside the app by test_24b_events_load.py
local calls, kept = 0, {}

OnConnect(print)

for index = 1, 10 do
	OnMessage(function(Account, Message)
		if Message == "count" then
			calls = calls + 1
			if calls == 20000 then print("counted") end
		elseif Message == "keep" and index == 1 then
			kept[#kept + 1] = string.rep("x", 900000)
		end
	end)
end

print("up")
