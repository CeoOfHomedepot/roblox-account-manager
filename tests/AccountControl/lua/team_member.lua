-- The real Nexus.lua on a PC that is part of another PC's team (test_42_team_real.py runs it there)
Ids = { sue = 502 }

local S = Client('sue')
local sue, news, lost = S.Nexus, {}, 0

sue.Shared:OnChange('Gold', function(value) news[#news + 1] = value end)
sue.LockLost:Connect(function() lost = lost + 1 end)

local function list() local all = {} for _, e in ipairs(sue:GetAccounts() or {}) do all[e.Name] = e end return all end

local all = eventually(function() local a = list() return a.alpha and a end, 10) or {}
check('it sees the accounts of both PCs', all.alpha and all.may and all.sue.Self and all.sue.Pc ~= '' and all.alpha.Pc == '', all)
check('a value set there reaches a script that watches it', sue.Shared:Set('Hello', 'x') and eventually(function() return news[#news] == 1 end, 10), news)
check('two PCs meet at a barrier', sue:Barrier('door', 2, 20))
check('a lock of the team', sue:Lock('chest', function() end) ~= false)

-- the main PC is started again now
sue.Shared:Set('Now', 'restart')
check('what is asked while it is away fails with the reason', eventually(function()
	local a, why = sue:GetAccounts()
	return why and (why:find('not connected') or why:find('lost') or why:find('onnect')) and why
end, 15))
check('it is back by itself', eventually(function() return list().alpha end, 25))
check('and the script still hears of values, without doing anything', eventually(function() return news[#news] == 2 end, 15), news)
check('no lock was called lost', lost == 0, lost)
