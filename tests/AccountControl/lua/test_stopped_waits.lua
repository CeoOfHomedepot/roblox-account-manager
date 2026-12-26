-- seed: team
-- launch: 1
-- A script that is stopped while it waits in line for an account, or at a barrier, leaves nothing behind
Ids = { alpha = 101, delta = 104 }

local alpha, delta = Client('alpha').Hive, Client('delta').Hive

check('alpha has the account', alpha:Claim('beta') == 'beta')

local waiting = task.spawn(function() delta:Claim('beta', { Wait = true }) end)
check('delta waits in line for it', eventually(function() return #delta:GetQueue() == 1 end, 3))
task.cancel(waiting)
check('stopped: it is out of the line', eventually(function() return #delta:GetQueue() == 0 end, 3))
check('and no request is left', next(delta.PendingRequests) == nil)

local barrier = task.spawn(function() delta:Barrier('Meet', 2) end)
task.wait(0.3)
check('it waits at a barrier', next(delta.PendingRequests) ~= nil)
task.cancel(barrier)
check('stopped there: no request is left either', eventually(function() return next(delta.PendingRequests) == nil end, 3))

local function holder()
	for _, each in ipairs((delta:GetAccounts())) do if each.Name == 'beta' then return each.LockedBy or '' end end
end

alpha:Release('beta')
task.wait(3) -- until then a claim waits in line for a moment
check('the account is free', holder() == '', holder())

local released, id = 0, nil
local send = delta.Send
function delta:Send(name, payload)
	if name == 'Hive.Release' then released = released + 1 end
	if name == 'Hive.Claim' then id = payload.Id end
	return send(self, name, payload)
end

-- It is granted in the moment the script is stopped: before anything noticed that
task.cancel(task.spawn(function() delta:Claim('beta') end))
check('an account that comes for a stopped script is freed again', eventually(function() return released == 1 end, 3) and task.wait(0.5) and eventually(function() return holder() == '' end, 3), released)

-- But not while the same script, started again, asks for it
task.wait(3)
released = 0
task.cancel(task.spawn(function() delta:Claim('beta') end))
check('started again, it gets it', eventually(function() return delta:Claim('beta') == 'beta' end, 5))
task.wait(1.5)
check('and keeps it', released == 0 and holder() == 'delta', released)

-- Nor when another script here has it
id = nil
task.cancel(task.spawn(function() delta:Claim('beta') end))
check('one that is in use here stays', eventually(function() return id and delta.PendingRequests[id] == nil end, 3) and released == 0 and holder() == 'delta', holder())

-- An answer that comes after the time limit of its request
local receive = delta.Commands['hive:reply']
local function late(claim)
	local came = {}
	delta:AddCommand('hive:reply', function(text) came[#came + 1] = text end)
	delta.RequestTimeout = 1
	local result = claim()
	task.wait(1.5)
	delta.RequestTimeout = 15
	delta:AddCommand('hive:reply', receive)
	released = 0
	for _, text in ipairs(came) do receive(text) end
	task.wait(1)
	return result
end

-- A script that only gave up may still use what comes late
delta:Release('beta')
task.wait(3)
check('it gives up', late(function() return delta:Claim('beta') end) == nil)
check('what comes later is not freed', released == 0 and holder() == 'delta', released)

-- It does: launched, so in use, also when a stopped script asked for it as well
check('it launches it', delta:Launch('beta', 5))
task.cancel(task.spawn(function() delta:Claim('beta') end))
task.wait(1.5)
check('one that was launched here stays', released == 0 and holder() == 'delta', released)

delta:Release('beta')
task.wait(3)
late(function() task.cancel(task.spawn(function() delta:Claim('beta') end)) end)
check('stopped, and answered after the time limit: freed again', released == 1, released)

-- And a job goes back to the others
local sent = 0
function delta:Send(name, payload)
	if name == 'Hive.Jobs.Cancel' then sent = sent + 1 end
	return send(self, name, payload)
end
delta.PendingRequests.stopped = false
receive('{"Id":"stopped","Ok":true,"Token":"none","Job":"x"}')
check('a late job of a stopped script is given back', sent == 1, sent)
