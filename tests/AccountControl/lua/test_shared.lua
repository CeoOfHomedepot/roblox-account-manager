-- seed: crowd
-- Nexus.Shared through the real Nexus.lua
Ids = { w1 = 201, w2 = 202, w3 = 203, w4 = 204 }

local w1, w2, w3 = Client('w1').Nexus, Client('w2').Nexus, Client('w3').Nexus

check('a value that is not there gives the default', w1.Shared:Get('Boss', 'none') == 'none')
check('set', w1.Shared:Set('Boss', { Alive = true, At = { 1, 2.5, -3 }, Name = 'Ünï "x"\n' }))
local boss = w2.Shared:Get('Boss')
check('another account reads it whole', boss and boss.Alive == true and boss.At[2] == 2.5 and boss.At[3] == -3 and boss.Name == 'Ünï "x"\n', boss)
check('false is a value too', w1.Shared:Set('Flag', false) and w2.Shared:Get('Flag', 'default') == false)

local done = 0
for _, each in ipairs({ w1, w2, w3 }) do
	for _ = 1, 40 do task.spawn(function() each.Shared:Add('Gold', 5) done = done + 1 end) end
end
eventually(function() return done == 120 end)
check('120 adds at once from three accounts all count', w1.Shared:Get('Gold') == 600, w1.Shared:Get('Gold'))
check('add returns the new number, and takes 1 by itself', w1.Shared:Add('Gold') == 601)
local none, why = w1.Shared:Add('Boss', 1)
check('adding to something else says so', none == nil and why:find('does not hold a number'), why)

done = 0
for _, each in ipairs({ w1, w2, w3 }) do
	for i = 1, 5 do task.spawn(function()
		local got, problem = each.Shared:Update('List', function(old) old = old or {} old[#old + 1] = i return old end)
		if not got then print(problem) end
		done = done + 1
	end) end
end
eventually(function() return done == 15 end, 20)
check('15 updates at once lose nothing', #w1.Shared:Get('List', {}) == 15, w1.Shared:Get('List'))

local heard, wide = {}, {}
local watch = w2.Shared:OnChange('Boss', function(value, key, by) heard[#heard + 1] = { value, key, by } end)
w3.Shared:OnChange('Bo*', function(value, key) wide[#wide + 1] = key end)
w1.Shared:Set('Boss', 'dead')
eventually(function() return heard[1] and wide[1] end)
check('a change is heard, with the key and who did it', #heard == 1 and heard[1][1] == 'dead' and heard[1][2] == 'Boss' and heard[1][3] == 'w1', heard)
w1.Shared:Set('Bones', 1) w1.Shared:Set('Gold', 1)
task.wait(0.3)
check('a * hears every key that starts with it, and only those', #wide == 2, wide)
for i = 1, 200 do task.spawn(function() w1.Shared:Set('Boss', i) end) end
eventually(function() return heard[#heard][1] == 200 end)
check('200 quick changes: the last one is heard, without 200 messages', heard[#heard][1] == 200 and #heard < 100, #heard)
w1.Shared:Remove('Boss')
eventually(function() return heard[#heard][1] == nil end)
check('taking it away is heard as nil', heard[#heard][1] == nil and w2.Shared:Get('Boss') == nil)

-- the connection drops, the value changes meanwhile
w2.Socket:Close()
eventually(function() return not w2.IsConnected end)
w1.Shared:Set('Boss', 'back')
local before = #heard
eventually(function() return #heard > before end, 25)
check('a change missed while disconnected is told on reconnecting', heard[#heard][1] == 'back', heard[#heard])
watch:Disconnect()
task.wait(0.2)
before = #heard
w1.Shared:Set('Boss', 'x')
task.wait(0.3)
check('nothing after Disconnect', #heard == before)

local star, calls, one, two = 0, 0
w2.Shared:OnChange('Not*', function() star = star + 1 end)
w1.Shared:Remove('Nothing here')
task.wait(0.3)
check('taking away what is not there is not told', star == 0, star)
one = w2.Shared:OnChange('Once', function() calls = calls + 1 two:Disconnect() end)
two = w2.Shared:OnChange('Once', function() calls = calls + 1 one:Disconnect() end)
w1.Shared:Set('Once', 1)
task.wait(0.3)
check('a callback that another one just disconnected is not called', calls == 1, calls)

done = 0
local lost = 0
for i = 1, 40 do task.spawn(function()
	if not ({ w1, w2, w3 })[i % 3 + 1].Shared:Update('Crowd', function(old) old = old or {} old[#old + 1] = i return old end) then lost = lost + 1 end
	done = done + 1
end) end
eventually(function() return done == 40 end, 30)
check('40 updates at once all get through', done == 40 and lost == 0 and #w1.Shared:Get('Crowd', {}) == 40, { done, lost })

for i = 1, 97 do w3.Shared:OnChange('Many' .. i, print) end
w3.Shared:OnChange('Many98', print) w3.Shared:OnChange('Many99', print)
local refused = {}
for i = 1, 2 do task.spawn(function() local got, problem = w3.Shared:OnChange('One more', print) refused[i] = not got and problem end) end
eventually(function() return refused[1] and refused[2] end, 2)
check('two that watch the same key at once are both told when it is refused', refused[1] and refused[2], refused)

for label, bad in pairs({ ['a function'] = print, ['a mixed table'] = { 1, x = 2 }, ['a list with a gap'] = { [1] = 1, [2] = 2, [4] = 4 }, ['not a number'] = 0 / 0, ['too much'] = ('x'):rep(70000) }) do
	local ok, problem = w1.Shared:Set('Bad', bad)
	check(label .. ' is refused with a reason: ' .. tostring(problem), ok == false and type(problem) == 'string')
end
local loop = {} loop.self = loop
check('so is a table that holds itself', w1.Shared:Set('Bad', loop) == false)
check('none of them was stored', w1.Shared:Get('Bad') == nil)

local all = w1.Shared:GetAll()
check('GetAll has every value', all.Gold == 1 and all.Boss == 'x' and all.Flag == false, all)
check('GetAll of a beginning', next(w1.Shared:GetAll('Nothing')) == nil and w1.Shared:GetAll('Bo').Bones == 1)
