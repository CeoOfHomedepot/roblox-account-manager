-- seed: crowd
-- Nexus:Ask, Nexus:Handle, tables in messages and channels, through the real Nexus.lua
Ids = { w1 = 201, w2 = 202, w3 = 203 }

local w1, C2, w3 = Client('w1').Nexus, Client('w2'), Client('w3').Nexus
local w2 = C2.Nexus

w2:Handle('Double', function(from, data) return { From = from, Value = data.Value * 2 } end)
w2:Handle('Slow', function() task.wait(0.6) return 'done' end)
w2:Handle('Nothing', function() end)
w2:Handle('Broken', function() error('no tools') end)
w2:Handle('Huge', function() error(('\195\169'):rep(150000)) end)
w2:Handle('Odd', function() return print end)

local got = w1:Ask('w2', 'Double', { Value = 21 })
check('an answer comes back, and the handler knows who asked', got and got.Value == 42 and got.From == 'w1', got)
local value, why = w1:Ask('w2', 'Nothing')
check('nil is an answer', value == nil and why == nil, why)
value, why = w1:Ask('w2', 'Unknown')
check('no handler says so', value == nil and why == 'w2 does not answer to Unknown', why)
value, why = w1:Ask('w2', 'Broken')
check('an error in the handler is passed on', value == nil and why:find('no tools'), why)
value, why = w1:Ask('w2', 'Huge')
check('a huge error is cut and does not end the connection', value == nil and why and #why > 900 and #why <= 1000 and w2.IsConnected, why and #why)
value, why = w1:Ask('w2', 'Odd')
check('an answer that cannot be sent says so', value == nil and why:find('could not be sent'), why)
value, why = w1:Ask('w2', 'Slow', nil, 0.2)
check('the time limit works', value == nil and why == 'w2 did not answer in time', why)
check('an answer that comes later is not mistaken for another', w1:Ask('w2', 'Double', { Value = 1 }).Value == 2 and w1:Ask('w2', 'Slow') == 'done')
value, why = w1:Ask('f1', 'x')
check('an account that is not there', value == nil and why:find('not connected'), why)
value, why = w1:Ask('w1', 'x')
check('nor itself', why == 'An account cannot ask itself.', why)

local right, all = 0, 0
for i = 1, 60 do task.spawn(function() local r = w3:Ask('w2', 'Double', { Value = i }) if r and r.Value == i * 2 then right = right + 1 end all = all + 1 end) end
eventually(function() return all == 60 end)
check('60 questions at once each get their own answer', right == 60, right)

local timers, delay, cancel = {}, task.delay, task.cancel
task.delay = function(seconds, f) local timer timer = delay(seconds, function() timers[timer] = nil f() end) timers[timer] = true return timer end
task.cancel = function(timer) timers[timer] = nil cancel(timer) end
for i = 1, 20 do w1:Ask('w2', 'Double', { Value = i }, 600) end
check('an answered question leaves no timer behind', next(timers) == nil)
value, why = w1:Ask('w2', 'Slow', nil, 0.2)
check('and the time limit still works', why == 'w2 did not answer in time' and next(timers) == nil, why)
task.delay, task.cancel = delay, cancel

local letters = {}
w2.AccountMessage:Connect(function(from, content) letters[#letters + 1] = { from, content } end)
w1:SendTo('w2', { Go = 'north', List = { 1, 2 } })
w1:SendTo('w2', '{"plain":"text"}')
w1:SendTo('w2', 7)
eventually(function() return #letters == 3 end)
check('a table arrives as a table, text stays text', letters[1][2].Go == 'north' and letters[1][2].List[2] == 2 and letters[2][2] == '{"plain":"text"}' and letters[3][2] == '7', letters)
local count = w1:Broadcast({ Hi = true })
check('a table to everyone', count == 2, count)

local two, three = {}, {}
local listen = w2:Channel('Boss'):OnMessage(function(from, message) two[#two + 1] = { from, message } end)
w3:Channel('boss'):OnMessage(function(from, message) three[#three + 1] = { from, message } end)
check('a channel reaches who listens, capital letters do not matter', w1:Channel('Boss'):Send({ Hp = 5 }) == 2)
check('not the sender itself', w3:Channel('BOSS'):Send('hey') == 1)
check('a channel nobody listens to', w1:Channel('Empty'):Send('x') == 0)
eventually(function() return #two == 2 and #three == 1 end)
check('each got theirs', #two == 2 and #three == 1 and two[1][2].Hp == 5 and two[2][1] == 'w3' and two[2][2] == 'hey', { two, three })

local kept, joined = {}, {}
for i = 1, 50 do kept[i] = w1:Channel('Full' .. i):OnMessage(function() end) end
for i = 1, 2 do task.spawn(function() joined[i] = { w1:Channel('More'):OnMessage(function() end) } end) end
eventually(function() return joined[1] and joined[2] end)
check('one channel too many: whoever listens to it hears so, also the second at the same moment', joined[1][1] == nil and joined[2][1] == nil and joined[2][2]:find('at most 50'), joined[2][2])
kept[1]:Disconnect()
check('and once there is room it works', w1:Channel('More'):OnMessage(function() end) and w3:Channel('More'):Send('x') == 1)

task.spawn(function() value, why = w1:Ask('w2', 'Slow', nil, 20) end)
task.wait(0.2)
C2.Socket:Close()
eventually(function() return why and why:find('disconnected') end)
check('asked, then it disconnected: the answer says so at once', why == 'w2 disconnected before it answered.', why)
eventually(function() return not w2.IsConnected end)
eventually(function() return w2.IsConnected end, 25)
task.wait(0.3)
check('after a reconnect the channel still works', w1:Channel('Boss'):Send('again') == 2)
listen:Disconnect()
task.wait(0.2)
check('and not after Disconnect', w1:Channel('Boss'):Send('again') == 1)
