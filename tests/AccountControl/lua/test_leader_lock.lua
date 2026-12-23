-- seed: team
-- Nexus:Leader and Nexus:Lock through the real Nexus.lua
Ids = { alpha = 101, beta = 102 }

local A, B = Client('alpha'), Client('beta')
local alpha, beta = A.Nexus, B.Nexus

local one, two = alpha:Leader('Farm'), beta:Leader('Farm')
check('the first that joined leads, and both know', one:IsLeader() and not two:IsLeader() and two:GetLeader() == 'alpha', two:GetLeader())
check('asking again gives the same team', alpha:Leader('Farm') == one)

local heard = {}
local connection = two:OnChange(function(leader, mine) heard[#heard + 1] = tostring(leader) .. ':' .. tostring(mine) end)
check('OnChange tells who leads at once', eventually(function() return heard[1] == 'alpha:false' end), heard)

local ok, why = two:Pass()
check('only the leader can pass it on', ok == false and type(why) == 'string', why)
check('the leader passes it on', one:Pass() == true and eventually(function() return two:IsLeader() and not one:IsLeader() end))
check('and OnChange says so', heard[2] == 'beta:true', heard)
connection:Disconnect()
two:Leave()
check('when the leader leaves the other leads', eventually(function() return one:IsLeader() end) and not two:IsLeader() and two:GetLeader() == nil)
check('after Disconnect nothing is told', #heard == 2, heard)

-- One of the functions that hear it leaves the team: the others may not hear the old leader after that
local last = {}
two = beta:Leader('Gone')
for i = 1, 3 do two:OnChange(function(leader) last[i] = tostring(leader) if i == 2 and leader == 'alpha' then two:Leave() end end) end
alpha:Leader('Gone')
two:Pass()
check('leaving from within OnChange: all hear last that nobody leads', eventually(function() return last[2] == 'nil' end) and last[1] == 'nil' and last[3] == 'nil', last)

two = beta:Leader('Farm')
check('it can join again', two and two:GetLeader() == 'alpha')
A.Socket:Close()
check('the connection of the leader ends: it does not think it leads', eventually(function() return not one:IsLeader() end))
check('and the other takes over', eventually(function() return two:IsLeader() end))
check('back again it joins by itself, behind the other', eventually(function() return alpha.IsConnected and one:GetLeader() == 'beta' end, 20) and not one:IsLeader(), one:GetLeader())

-- Locks
local inside, most, runs = 0, 0, 0
local function work() inside = inside + 1 most = math.max(most, inside) task.wait(0.02) inside = inside - 1 runs = runs + 1 end
for i = 1, 20 do task.spawn(function() (i % 2 == 0 and alpha or beta):Lock('Trader', work) end) end
check('twenty scripts, one at a time', eventually(function() return runs == 20 end, 15) and most == 1, { runs, most })

most, runs = 0, 0
for i = 1, 20 do task.spawn(function() (i % 2 == 0 and alpha or beta):Lock('Room', work, { Places = 3 }) end) end
check('or three at a time', eventually(function() return runs == 20 end, 15) and most == 3, { runs, most })

local got = { alpha:Lock('R', function(held) return 'x', nil, held() end) }
check('what the function returned comes back', got[1] == true and got[2] == 'x' and got[3] == nil and got[4] == true, got)
ok, why = alpha:Lock('R', function() error('oops') end)
check('an error comes back, and the lock is free again', ok == false and why:find('oops') and beta:Lock('R', function() end, { Wait = 0 }) == true, why)
local nested
alpha:Lock('R', function() nested = { alpha:Lock('R', function() end) } end)
check('the same lock within itself is refused, not waited for', nested and nested[1] == false, nested)

local holding
local holder = task.spawn(function() alpha:Lock('S', function() holding = true task.wait(60) end) end)
eventually(function() return holding end)
ok, why = beta:Lock('S', function() end, { Wait = 0 })
check('Wait = 0 does not wait', ok == false and type(why) == 'string', why)
ok, why = beta:Lock('S', function() end, { Places = 2 })
check('another number of places is refused', ok == false and why:find('1 place') ~= nil, why)
ok, why = beta:Lock('S', function() end, { Wait = 1 })
check('it gives up in time', ok == false, why)
check('less than no time to wait is like 0', beta:Lock('U', function() end, { Wait = -30 }) == true)
local waiter = task.spawn(function() beta:Lock('S', function() check('a stopped script never gets its turn', false) end) end)
task.wait(0.1)
task.cancel(waiter)
check('nothing of a script that was stopped is kept', eventually(function() return next(beta.PendingRequests) == nil end, 3))
task.cancel(holder)
check('scripts that were stopped let go', beta:Lock('S', function() return true end, { Wait = 10 }) == true)

local lost
task.spawn(function() alpha:Lock('T', function(held) A.Socket:Close() task.wait(0.5) lost = held() == false end) end)
check('the lock is lost with the connection, and the function can tell', beta:Lock('T', function() end, { Wait = 10 }) == true and eventually(function() return lost end))
