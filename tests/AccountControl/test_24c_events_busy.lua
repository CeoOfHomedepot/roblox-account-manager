-- A script that is busy for a while and later fails, run inside the app by test_24c_events_busy.py
OnMessage(function(Account, Message) if Message ~= "m" then print("heard", Message) end end)
OnDisconnect(function(Account) print("out", Account.Username) end)
os.clock()
print("PHASE waiting")
local began = os.clock()
while os.clock() - began < 9 do end
print("PHASE woke")
Wait(3)
print("PHASE failing")
local x = nil + 1
