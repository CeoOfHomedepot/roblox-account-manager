-- seed: team
-- Nexus:SetStat through the real Nexus.lua: how often and what it sends
Ids = { gamma = 103 }

local C = Client('gamma')
local gamma = C.Nexus
local sent = {}
local real = C.Socket.Send
local function listen(socket) local send = socket.Send function socket:Send(text) local m = _decode(text) if m.Name == 'Stats' then sent[#sent + 1] = m.Payload.Stats end return send(self, text) end end
listen(C.Socket)

for i = 1, 500 do gamma:SetStat('Gold', i) end
gamma:SetStats({ Area = 'Fo"rest', Boss = false })
task.wait(0.8)
check('500 changes are one message, with the last value', #sent == 1 and _decode(sent[1]).Gold == 500 and _decode(sent[1]).Area == 'Fo"rest' and _decode(sent[1]).Boss == false, sent)
gamma:SetStat('Gold', 500)
task.wait(0.8)
check('the same value again sends nothing', #sent == 1, sent)
gamma:SetStat('Area', nil)
gamma:SetStat('Bad', 0 / 0)
task.wait(0.8)
check('nil takes it away, and what is not a number is shown as text', #sent == 2 and sent[2]:find('"Area":null', 1, true) and type(_decode(sent[2]).Bad) == 'string', sent)

sent = {}
C.Socket:Close()
eventually(function() return not gamma.IsConnected end)
eventually(function() return gamma.IsConnected end, 25)
listen(C.Socket)
gamma:SetStat('New', 1)
task.wait(0.8)
check('it goes on after a reconnect', #sent >= 1 and _decode(sent[#sent]).New == 1, sent)

-- Connecting again while a change waits to be sent starts no second timer
local delay, waiting = C.task.delay, 0
C.task.delay = function(seconds, f) if seconds ~= 0.5 then return delay(seconds, f) end waiting = waiting + 1 return delay(seconds, function() waiting = waiting - 1 f() end) end
for i = 1, 5 do gamma:SetStat('Room', 10 + i) gamma.Connected:Fire() task.wait(0.05) end
gamma:SetStat('Room', 20)
check('one timer waits, however often it connected again', waiting == 1, waiting)
C.task.delay = delay

-- A script that names its figures after what it finds: only 30 are kept and sent, also when it connects again
local http = C.game:GetService('HttpService')
sent = {}
for i = 1, 5000 do gamma:SetStat('Mob ' .. i, i) end
task.wait(0.8)
local names = 0
for _ in pairs(_decode(sent[1])) do names = names + 1 end
check('no more than 30 names are sent', #sent == 1 and names <= 30, names)

sent = {}
for i = 1, 30 do gamma:SetStat('Mob ' .. i, nil) end
for i = 1, 5000 do gamma:SetStat('Gone ' .. i, i) gamma:SetStat('Gone ' .. i, nil) end
gamma:SetStat('Room', 1)
task.wait(0.8)
check('what came and went before it was sent is not sent, and what goes makes room first', #sent == 1 and not sent[1]:find('Gone', 1, true) and sent[1]:find('"Room":1}', 1, true), sent[1] and #sent[1])

sent = {}
gamma:SetStat(('n'):rep(300000), ('v'):rep(300000))
gamma:SetStat('Room', 2)
task.wait(0.8)
check('a huge name and text do not make the message too large', #sent == 1 and #sent[1] < 1000 and _decode(sent[1]).Room == 2, #sent)

-- Roblox refuses text that is not UTF-8
local encode = http.JSONEncode
http.JSONEncode = function(self, value) if value == 'broken' then error("Can't convert to JSON") end return encode(self, value) end
sent = {}
gamma:SetStat('Broken', 'broken')
gamma:SetStat('Room', 3)
task.wait(0.8)
gamma:SetStat('Room', 4)
task.wait(0.8)
check('text that cannot be sent does not hold up the others', #sent == 2 and _decode(sent[2]).Room == 4, sent)
http.JSONEncode = encode
