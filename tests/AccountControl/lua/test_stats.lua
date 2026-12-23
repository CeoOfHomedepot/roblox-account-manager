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
