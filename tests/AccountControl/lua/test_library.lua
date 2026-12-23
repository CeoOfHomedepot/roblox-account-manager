-- seed: team Scripts=1
-- Nexus:Load and GetScripts through the real Nexus.lua. seed.py writes the saved scripts. gamma has no tick box on.
Ids = { alpha = 101, beta = 102, gamma = 103 }

local gamma = Client('gamma').Nexus

local names, why = gamma:GetScripts()
check('the saved scripts, without a tick box', names and #names == 4 and names[1] == 'Adds', names or why)

local got = { gamma:Load('Adds', 2, 3) }
check('what comes after the name reaches it, and what it returns comes back', got[1] == true and got[2] == 5 and got[3] == 'gamma', got)
check('capital letters do not matter, as in a folder', (gamma:Load('adds', 1, 1)))
got = { gamma:Load('Breaks') }
check('an error comes back with its name and line', got[1] == false and tostring(got[2]):find('Breaks') and tostring(got[2]):find('2'), got)
got = { gamma:Load('Mistake') }
check('so does a mistake in it', got[1] == false and type(got[2]) == 'string', got)
for _, bad in ipairs({ 'Nothing', '', '..\\AccountData', '../Scripts/x', 'C:\\Windows\\win', 'CON', 'Adds.lua', 'Adds:x', 'Too Large' }) do
	got = { gamma:Load(bad) }
	check(bad .. ' is refused, without telling a folder', got[1] == false and not got[2]:find('Users'), got)
end
