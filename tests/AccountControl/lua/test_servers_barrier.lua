-- seed: team
-- Nexus:Barrier and Nexus:GetServers through the real Nexus.lua
Ids = { alpha = 101, beta = 102 }

local alpha, beta = Client('alpha').Nexus, Client('beta').Nexus
local went, places = 0, {}

for round = 1, 20 do
	for i, who in ipairs({ alpha, beta }) do
		task.spawn(function()
			local ok, place = who:Barrier('Round', 2, 20)
			if ok then went = went + 1 places[place] = true end
		end)
	end
	eventually(function() return went == round * 2 end)
end
check('twenty rounds at the same name', went == 40 and places[1] and places[2], went)

local ok, why = alpha:Barrier('Alone', 2, 1)
check('alone: false and why', ok == false and type(why) == 'string', why)
local list, problem = alpha:GetServers({ PlaceId = 'x' })
check('GetServers with a wrong place id: nil and why, not the servers of this place', list == nil and type(problem) == 'string' and problem:find('PlaceId'), problem)

-- A script that is stopped while it waits
local stopped = task.spawn(function() alpha:Barrier('Stopped', 2, 20) end)
task.wait(0.5)
task.cancel(stopped)
task.wait(1.5)
ok, why = beta:Barrier('Stopped', 2, 1)
check('a script that was stopped while it waited is not counted', ok == false, why)

stopped = task.spawn(function() alpha:Barrier('Again', 2, 20) end)
task.wait(0.5)
task.cancel(stopped)
local again
task.spawn(function() again = alpha:Barrier('Again', 2, 20) end)
task.wait(1.5)
ok, why = beta:Barrier('Again', 2, 3)
check('but one that was started again meanwhile is', ok == true and eventually(function() return again end), why)

-- A script that is stopped while it waits: its timer runs on for up to an hour, and may not keep the script in memory
local delay, timer = task.delay, nil
task.delay = function(seconds, f, ...) if seconds > 3000 then timer = f end return delay(seconds, f, ...) end
stopped = task.spawn(function() alpha:Barrier('Timer', 2, 3600) end)
task.cancel(stopped)
task.delay = delay
local keeps = false
for i = 1, 20 do
	local name, value = debug.getupvalue(timer, i)
	if not name then break end
	keeps = keeps or value == stopped
end
check('a stopped script is not kept by its timer', not keeps)

-- and one that is not answered at all still gets its time limit
local began, answer = os.clock(), alpha:Request('Log', { Content = 'x' }, 1)
check('no answer: the time limit still ends the wait', answer.TimedOut and os.clock() - began < 3, answer)
