-- Runs inside the app for lua/test_tellmanager.lua: says back what it got
OnMessage(function(Account, Message)
	local Got = type(Message) .. " " .. tostring(Message)

	if type(Message) == "table" then Got = "table " .. tostring(Message.A and Message.A[2]) .. " " .. tostring(Message.B) end

	Account:Message(#Got > 100 and #Got or Got)
end)
OnConnect(function(Account) Account:Message("welcome") end)
OnReady(function(Account) Account:Message("ready, " .. tostring(Account.Ready)) end)
