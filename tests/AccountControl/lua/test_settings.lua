-- seed: team
-- Hive:Settings through the real Hive.lua
Ids = { alpha = 101, gamma = 103 }

local G = Client('gamma')
local gamma = G.Hive
local list = {
	{ Name = 'On', Default = true, Text = 'Sell' },
	{ Name = 'At', Default = 50, Min = 0, Max = 100, Step = 0.5 },
	{ Name = 'Area', Default = 'Cave', Options = { 'Cave', 'Forest' } },
	{ Name = 'Date', Default = '2026-01-01T00:00:00Z' },
}
local farm, why = gamma:Settings('Farm', list)
check('the defaults, without a tick box', why == nil and farm:Get('On') == true and farm:Get('At') == 50 and farm:Get('Area') == 'Cave' and farm:Get('Date') == '2026-01-01T00:00:00Z', why)
check('the same settings when it asks again', gamma:Settings('Farm', list) == farm)

local heard, seen = {}, {}
farm:OnChange(function() seen[#seen + 1] = tostring(farm:Get('On')) .. farm:Get('Area') .. farm:Get('Date') end)
farm:OnChange(function(name, value) heard[#heard + 1] = name .. '=' .. tostring(value) end)
gamma.Commands['hive:settings'](G.game:GetService('HttpService'):JSONEncode({ Script = 'Farm', Round = 1e9, Values = { On = false, At = 50, Area = 'Forest', Date = 'x' } }))
check('changes are told, one by one', eventually(function() return #heard == 3 end) and farm:Get('On') == false and farm:Get('Area') == 'Forest', heard)
gamma.Commands['hive:settings'](G.game:GetService('HttpService'):JSONEncode({ Script = 'Farm', Round = 5, Values = { On = true } }))
check('with the others of that moment taken over already', #seen == 3 and seen[1] == 'falseForestx' and seen[2] == seen[1] and seen[3] == seen[1], seen)
check('an older message changes nothing', farm:Get('On') == false)
G.Socket:Close()
check('after a reconnect they come again', eventually(function() return farm:Get('On') == true end, 20))

-- While the time limit is 0 nothing is sent, so the answer is always late: a real one was sometimes there first
local send = gamma.Send
function gamma:Send(command, payload)
	if self.RequestTimeout > 0 then return send(self, command, payload) end
end
gamma.RequestTimeout = 0
local late, slow = gamma:Settings('Late', { { Name = 'At', Default = 500, Max = 100 } })
check('an answer that takes too long', late:Get('At') == 500 and type(slow) == 'string', slow)
gamma.RequestTimeout = 15
check('is asked for again', eventually(function() return late:Get('At') == 100 end, 20), late:Get('At'))

for what, bad in pairs({ ['no default'] = { { Name = 'x' } }, ['a table as default'] = { { Name = 'x', Default = { 1 } } }, ['two of one name'] = { { Name = 'x', Default = 1 }, { Name = 'x', Default = 2 } }, ['a default that is no option'] = { { Name = 'x', Default = 'a', Options = { 'b' } } }, ['Min above Max'] = { { Name = 'x', Default = 1, Min = 5, Max = 2 } }, ['no settings'] = {}, ['no name'] = { { Default = 1 } }, ['a number instead of a table'] = { 5 } }) do
	local got, problem = gamma:Settings('Bad ' .. what, bad)
	check(what .. ' is refused, and says why', got and type(problem) == 'string', problem)
end
