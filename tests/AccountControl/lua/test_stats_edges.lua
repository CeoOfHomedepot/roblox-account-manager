-- seed: team
-- Nexus:SetStat with names and texts that cannot be sent as they are: the other figures are shown all the same
Ids = { gamma = 103 }

local C = Client('gamma')
local gamma = C.Nexus
local http = C.game:GetService('HttpService')
local real = http.JSONEncode
local sent, seen = {}, {}
local send = C.Socket.Send

-- Roblox does not encode text that is not UTF-8
function http:JSONEncode(value)
	if type(value) == 'string' and (value:find('\255', 1, true) or value:find('[\192-\255]$')) then error("Can't convert to JSON") end
	return real(self, value)
end

function C.Socket:Send(text)
	local m = _decode(text)
	if m.Name == 'Stats' then
		sent[#sent + 1] = m.Payload.Stats
		for name, value in pairs(_decode(m.Payload.Stats)) do seen[name] = value end
	end
	return send(self, text)
end

gamma:SetStat('Broken', 'a\255b')
gamma:SetStat('Gold', 1)
task.wait(0.8)
gamma:SetStat('Gold', 2)
task.wait(0.8)
check('text that cannot be sent does not stop the others', seen.Gold == 2, sent)

gamma:SetStat('Long', 'x' .. ('\195\169'):rep(300))
task.wait(0.8)
check('a long text is cut between two characters', seen.Long and #seen.Long == 399, sent)

sent, seen = {}, {}
gamma:SetStat(('n'):rep(300000), 1)
for i = 1, 3000 do gamma:SetStat('gone' .. i .. ('x'):rep(80), i) gamma:SetStat('gone' .. i .. ('x'):rep(80), nil) end
gamma:SetStat('Gold', 3)
task.wait(0.8)

local longest = 0
for _, each in ipairs(sent) do longest = math.max(longest, #each) end
check('no message is larger than Account Control takes', #sent == 1 and longest <= 64 * 1024 and seen.Gold == 3, { #sent, longest })
check('it is still connected', gamma.IsConnected)
