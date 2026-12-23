-- seed: team Scripts=1
-- Nexus:Load and GetScripts through the real Nexus.lua. seed.py writes the saved scripts. gamma has no tick box on.
Ids = { alpha = 101, beta = 102, gamma = 103 }

local G = Client('gamma')
local gamma = G.Nexus

local names, why = gamma:GetScripts()
check('the saved scripts, without a tick box', names and #names == 8 and names[1] == 'Adds', names or why)

local got = { gamma:Load('Adds', 2, 3) }
check('what comes after the name reaches it, and what it returns comes back', got[1] == true and got[2] == 5 and got[3] == 'gamma', got)
check('capital letters do not matter, as in a folder', (gamma:Load('adds', 1, 1)))
local loaded, tools = gamma:Load('Tools')
check('a script can hand out functions, as in the guide', loaded and tools.Sell() == 'gamma sold', tools)
got = { gamma:Load('Breaks') }
check('an error comes back with its name and line', got[1] == false and tostring(got[2]):find('Breaks') and tostring(got[2]):find('2'), got)
got = { gamma:Load('Mistake') }
check('so does a mistake in it', got[1] == false and type(got[2]) == 'string', got)
for _, bad in ipairs({ 'Nothing', '', '..\\AccountData', '../Scripts/x', 'C:\\Windows\\win', 'CON', 'Adds.lua', 'Adds:x', 'Too Large' }) do
	got = { gamma:Load(bad) }
	check(bad .. ' is refused, without telling a folder', got[1] == false and not got[2]:find('Users'), got)
end

-- Scripts that wait, return a lot, fail late or never end
got = { gamma:Load('Waits', 'x') }
check('a script may wait and load others, and all it returns comes back, gaps too', got[1] == true and got[2] == 'x' and got[3] == nil and got[4] == 5 and got[5] == nil and got[6] == 'last', got)
got = { gamma:Load('Fails Late') }
check('an error after a wait is caught too', got[1] == false and tostring(got[2]):find('late'), got)
task.spawn(function() gamma:Load('Never Ends') end)
task.wait(0.5)
check('one that never ends does not hold up the others', (gamma:Load('Adds', 1, 1)))

-- Without a connection
G.Socket:Close()
eventually(function() return not gamma.IsConnected end)
local rounds = gamma.Rounds
check('a script that prints and warns goes on while there is no connection', eventually(function() return gamma.Rounds > rounds + 2 end, 1) and not gamma.IsConnected, gamma.Rounds - rounds)
gamma.Commands.execute("print(1) warn(2) Nexus.Sent = true")
check('so does one that the app sent just before', gamma.Sent and not gamma.IsConnected)
gamma:Stop()
got = { gamma:Load('Adds', 1, 1) }
check('without a connection it says so at once', got[1] == false and got[2]:find('not connected'), got)
names, why = gamma:GetScripts()
check('and so does the list', names == nil and type(why) == 'string', why)
