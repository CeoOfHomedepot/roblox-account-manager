-- seed: crowd
-- A Take that was answered leaves nothing behind, however long it was allowed to wait
Ids = { w1 = 201 }

local running, plan, cancel = {}, task.delay, task.cancel

task.delay = function(seconds, ...)
	local thread = plan(seconds, ...)
	if seconds > 3000 then running[thread] = true end
	return thread
end
task.cancel = function(thread) running[thread] = nil return cancel(thread) end

local jobs = Client('w1').Nexus.Jobs

for i = 1, 50 do jobs:Add('Work', i) end

local done = 0
for i = 1, 50 do
	local job = jobs:Take('Work', { Wait = 3600 })
	if job and job:Done() then done = done + 1 end
end

local left = 0
for _ in pairs(running) do left = left + 1 end

check('every job was done', done == 50, done)
check('no timer is left of the takes that were answered', left == 0, left)
check('a take still ends by itself', jobs:Take('Work', { Wait = 1 }) == nil)
