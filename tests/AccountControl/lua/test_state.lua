-- seed: team
-- phases: 2
-- Nexus:SaveState and GetState through the real Nexus.lua, also over a restart of the app
Ids = { alpha = 101, gamma = 103 }

local C = Client('gamma')
local gamma, alpha = C.Nexus, Client('alpha').Nexus
local first = gamma:GetState('phase') == nil

if first then
	check('nothing saved: nil and no error', select('#', gamma:GetState()) == 2 and gamma:GetState() == nil and select(2, gamma:GetState()) == nil)
	check('saves without any tick box', gamma:SaveState({ Step = 4, Done = { 'a', 'b' } }))
	check('reads it back', gamma:GetState().Step == 4 and gamma:GetState().Done[2] == 'b')
	check('another account has its own', alpha:GetState() == nil and alpha:SaveState('mine') and gamma:GetState().Step == 4)
	check('names keep them apart', gamma:SaveState(5, 'other') and gamma:GetState('other') == 5 and gamma:GetState().Step == 4)
	check('nil clears', gamma:SaveState(nil, 'other') and gamma:GetState('other') == nil)
	check('false is kept', gamma:SaveState(false, 'flag') and gamma:GetState('flag') == false)
	local ok, why = gamma:SaveState({ print })
	check('what cannot be saved says so', ok == false and why:find('cannot be sent'), why)
	check('nor a name with a line break', gamma:SaveState(1, 'a\nb') == false)
	for i = 1, 18 do gamma:SaveState(i, 'n' .. i) end
	ok, why = gamma:SaveState(1, 'one more')
	check('at most 20', ok == false and why:find('at most 20'), why)
	check('one that is there can still change', gamma:SaveState(99, 'n1') and gamma:GetState('n1') == 99)
	gamma:ClearState('n1')
	gamma:SaveState(true, 'phase')
	for i = 1, 300 do gamma:SaveState({ Step = i }) end
	task.wait(1.6)
else
	check('after a restart it is all there', gamma:GetState().Step == 300 and gamma:GetState('n2') == 2 and alpha:GetState() == 'mine', gamma:GetState())
	check('and what was cleared is not', gamma:GetState('n1') == nil)
end
