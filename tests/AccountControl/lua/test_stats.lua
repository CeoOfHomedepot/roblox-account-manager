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

-- Roblox cannot write text that is not UTF-8 as JSON
local http = C.game:GetService('HttpService')
local encode = http.JSONEncode
http.JSONEncode = function(self, v) if type(v) == 'string' and v:find('\255', 1, true) then error('Can\'t convert to JSON') end return encode(self, v) end
sent = {}
gamma:SetStat('Broken', 'a\255b')
task.wait(0.8)
gamma:SetStat('Gold', 1)
task.wait(0.8)
local all = {}
for _, each in ipairs(sent) do for k, v in pairs(_decode(each)) do all[k] = v end end
check('text that cannot be sent does not stop the others', all.Gold == 1 and all.Broken == 'a?b', sent)
http.JSONEncode = encode

sent = {}
gamma:SetStat(('n'):rep(70000), 1)
gamma:SetStat('After', 1)
task.wait(0.8)
check('a name far too long does not make the message too large', #sent == 1 and #sent[1] < 1000, #sent[1])

sent = {}
gamma:SetStat('Letters', ('a'):rep(399) .. '\195\169')
task.wait(0.8)
check('a long text is not cut within a letter', #sent == 1 and _decode(sent[1]).Letters == ('a'):rep(399), sent)

-- taken away while the message cannot leave
gamma:SetStat('Going', 1)
task.wait(0.8)
local told = {} -- looked at here: it is sent at the very moment of connecting
http.JSONEncode = function(self, v) if type(v) == 'table' and v.Name == 'Stats' then told[#told + 1] = v.Payload.Stats end return encode(self, v) end
gamma:SetStat('Going', nil)
local through = C.Socket.Send
C.Socket.Send = function(self, text) if text:find('"Stats"', 1, true) then error('the socket is closed') end return through(self, text) end
task.wait(0.7)
C.Socket:Close()
eventually(function() return #told > 1 end, 25)
task.wait(0.5)
listen(C.Socket)
check('what was taken away while nothing could be sent is still taken away', #told == 2 and told[2]:find('"Going":null', 1, true) and told[2]:find('"New":1', 1, true), told)
http.JSONEncode = encode

-- connecting again while a change waits: still one message each half second afterwards
for i = 1, 5 do gamma:SetStat('Gold', 100 + i) gamma.Connected:Fire() task.wait(0.07) end
sent = {}
for i = 1, 60 do gamma:SetStat('Gold', i) task.wait(0.05) end
check('at most two messages a second, also after reconnecting', #sent >= 3 and #sent <= 8, #sent)
