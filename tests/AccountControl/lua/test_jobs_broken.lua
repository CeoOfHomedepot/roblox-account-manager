-- seed: crowd LockGraceSeconds=20
-- Jobs that end while the connection is down, or whose script is gone before they arrive
Ids = { w1 = 201, w2 = 202, w3 = 203 }

local w1, C2, w3 = Client('w1').Nexus, Client('w2'), Client('w3').Nexus
local w2 = C2.Nexus
local over = {}

w1.Jobs.Finished:Connect(function(info) over[info.Data] = info end)

for _, each in ipairs({ 'done', 'fail', 'again' }) do w1.Jobs:Add('Farm', each) end

local first, second, third = w2.Jobs:Take('Farm'), w2.Jobs:Take('Farm'), w2.Jobs:Take('Farm')

task.wait(5) -- a connection that ends sooner is only tried again after 12 seconds
C2.Socket:Close()
eventually(function() return not w2.IsConnected end)

local ok, why = first:Done({ Gold = 7 })
check('no connection: Done says so', ok == false and type(why) == 'string' and not first.Lost, why)
second:Fail('broke')
third:Fail('first thought')
third:Done('second thought')

eventually(function() return w2.IsConnected end, 25)
eventually(function() return over.done and over.again end)
check('it is told after the reconnect, with its result', over.done and over.done.Ok and over.done.Result.Gold == 7, over)
check('the last word counts', over.again and over.again.Ok and over.again.Result == 'second thought', over)
check('a script that tries it again hears that it worked', first:Done() == true and select(2, first:Done()) == 'this job was finished already')

local next = w3.Jobs:Take('Farm', { Wait = 5 })
check('and the failed one goes to another account', next and next.Id == second.Id and next.Turn == 2, next and next.Data)
if next then next:Done() end
check('nothing is left behind', w1.Jobs:Count('Farm') == 0 and select(2, w1.Jobs:Count('Farm')) == 0, { w1.Jobs:Count('Farm') })

-- a script is stopped while it waits for a job
local waiting = coroutine.create(function() w2.Jobs:Take('Stopped', { Wait = 60 }) end)
task.spawn(waiting)
task.wait(0.3)
task.cancel(waiting)
w1.Jobs:Add('Stopped', 'x', { Tries = 1 })
local got = w3.Jobs:Take('Stopped', { Wait = 5 })
check('a job for a script that was stopped goes to the next one, and costs no try', got and got.Data == 'x', got and got.Data)
