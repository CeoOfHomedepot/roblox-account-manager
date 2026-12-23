-- seed: crowd
-- Nexus.Jobs through the real Nexus.lua
Ids = { w1 = 201, w2 = 202, w3 = 203 }

local w1, C2, w3 = Client('w1').Nexus, Client('w2'), Client('w3').Nexus
local w2 = C2.Nexus

local over = {}
w1.Jobs.Finished:Connect(function(info) over[#over + 1] = info end)

check('no job: nil and no error', select('#', w2.Jobs:Take('Boss')) == 2 and w2.Jobs:Take('Boss') == nil and select(2, w2.Jobs:Take('Boss')) == nil)

local id = w1.Jobs:Add('Boss', { Name = 'Dragon' })
local job = w2.Jobs:Take('Boss')
check('a job arrives with its data', job and job.Id == id and job.Data.Name == 'Dragon' and job.AddedBy == 'w1', job and job.Data)
check('it is not handed out twice', w3.Jobs:Take('Boss') == nil)
check('counted as taken', select(2, w3.Jobs:Count('Boss')) == 1)
check('done', job:Done({ Gold = 7 }))
eventually(function() return over[1] end)
check('the one that added it hears the result', over[1] and over[1].Ok and over[1].By == 'w2' and over[1].Result.Gold == 7 and over[1].Id == id, over)
local ok, why = job:Done()
check('done twice says so', ok == false and why:find('finished already'), why)

check('Once adds a single job', w1.Jobs:Add('Daily', 1, { Once = 'a' }) == w3.Jobs:Add('Daily', 2, { Once = 'a' }) and w1.Jobs:Count('Daily') == 1)
check('clear', w1.Jobs:Clear('Daily') == 1 and w1.Jobs:Count('Daily') == 0)

-- everyone works through a list together
local seen, twice, workers = {}, 0, 0
for i = 1, 90 do w1.Jobs:Add('Work', i) end
for _, each in ipairs({ w1, w2, w3 }) do
	task.spawn(function()
		while true do
			local mine = each.Jobs:Take('Work')
			if not mine then break end
			if seen[mine.Data] then twice = twice + 1 end
			seen[mine.Data] = true
			mine:Done()
		end
		workers = workers + 1
	end)
end
eventually(function() return workers == 3 end, 20)
check('90 jobs over three accounts: each done exactly once', #seen == 90 and twice == 0, { #seen, twice })

local got
task.spawn(function() got = w3.Jobs:Take('Late', { Wait = 20 }) end)
task.wait(0.3)
w1.Jobs:Add('Late', 'now')
eventually(function() return got end)
check('a waiting Take gets a job the moment it is added', got and got.Data == 'now')
got:Done()

local start = os.clock()
check('waiting ends when the time is over', w3.Jobs:Take('Never', { Wait = 1 }) == nil and os.clock() - start < 5)

over = {}
w1.Jobs:Add('Hard', 'x', { Tries = 2 })
w2.Jobs:Take('Hard'):Fail('too strong')
w3.Jobs:Take('Hard'):Fail('still too strong')
eventually(function() return over[1] end)
check('given up on after its tries', over[1] and not over[1].Ok and over[1].Reason == 'still too strong' and w1.Jobs:Take('Hard') == nil, over)

w1.Jobs:Add('Slow', 'x')
local slow = w2.Jobs:Take('Slow', { Seconds = 1 })
local again = w3.Jobs:Take('Slow', { Wait = 10 })
check('out of time: another account gets it', again and again.Id == slow.Id)
eventually(function() return slow.Lost end)
check('the first one knows it lost it', type(slow.Lost) == 'string' and slow:Done() == false, slow.Lost)
check('the second can finish it', again:Done())

-- the connection drops for a moment
w1.Jobs:Add('Keep', 'x')
local kept = w2.Jobs:Take('Keep')
C2.Socket:Close()
eventually(function() return not w2.IsConnected end)
eventually(function() return w2.IsConnected end, 25)
task.wait(0.5)
check('a job survives a short disconnect', not kept.Lost and w3.Jobs:Take('Keep') == nil and kept:Done(), kept.Lost)

-- the options that decide when a job can be taken
local gather = w1.Jobs:Add('Smart', 'gather')
w1.Jobs:Add('Smart', 'build', { After = gather })
w1.Jobs:Add('Smart', 'both', { After = { gather }, Priority = 5 })
w1.Jobs:Add('Smart', 'tomorrow', { In = 86400 })
local ready, taken, _, later = w1.Jobs:Count('Smart')
check('those that wait are counted on their own', ready == 1 and taken == 0 and later == 3, ready .. ' ' .. taken .. ' ' .. tostring(later))
local step = w2.Jobs:Take('Smart')
check('only the first can be taken', step.Data == 'gather' and w3.Jobs:Take('Smart') == nil)
step:Done()
local next = w3.Jobs:Take('Smart')
check('then the others, the highest priority first', next and next.Data == 'both' and next:Done() and w3.Jobs:Take('Smart'):Done())
local round = w1.Jobs:Add('Rounds', 'boss', { Once = 'boss', Every = 1 })
check('one that repeats comes back', w2.Jobs:Take('Rounds', { Wait = 10 }):Done() and w3.Jobs:Take('Rounds', { Wait = 10 }):Done())
check('until it is removed', w1.Jobs:Remove(round) == true and w1.Jobs:Remove(round) == false and w2.Jobs:Take('Rounds', { Wait = 3 }) == nil)
check('After that is no job is refused in words', select('#', w1.Jobs:Add('Smart', 1, { After = 'x' })) == 2 and select(2, w1.Jobs:Add('Smart', 1, { After = 'x' })) ~= nil)
local bad, reason = w1.Jobs:Add('Smart', 1, { After = { gather, false } })
check('also when it is in a list', bad == nil and type(reason) == 'string', reason)

-- a teleport: the script starts anew
w1.Jobs:Add('Far', 'y')
w2.Jobs:Take('Far')
w2:Stop()
local new = Client('w2').Nexus
local mine = new.Jobs:Mine()
check('a new script finds the job it had', #mine == 1 and mine[1].Data == 'y' and mine[1]:Done(), #mine)
