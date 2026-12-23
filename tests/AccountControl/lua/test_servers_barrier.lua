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
check('GetServers with a wrong place id takes this place, and gives a list or a reason', type(list) == 'table' or type(problem) == 'string', problem)
