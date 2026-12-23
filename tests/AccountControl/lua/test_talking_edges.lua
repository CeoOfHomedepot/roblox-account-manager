-- seed: crowd
-- Questions and channels where it gets tight: answers and messages that are too large, the channel limit, a call that is cut off
Ids = { w1 = 201, w2 = 202, w3 = 203 }

local C1, C2 = Client('w1'), Client('w2')
local w1, w2 = C1.Nexus, C2.Nexus
local drops = 0
w1.Disconnected:Connect(function() drops = drops + 1 end)
w2.Disconnected:Connect(function() drops = drops + 1 end)

-- values of every kind there and back
w2:Handle('Same', function(_, data) return data end)
for _, value in ipairs({ false, true, 0, -1.5, '', 'null', '2026-01-02T03:04:05Z', 'line\nbreak "quoted" \\ é €' }) do
	local got, why = w1:Ask('w2', 'Same', value)
	check('there and back: ' .. tostring(value):gsub('\n', ' '), got == value and why == nil, { tostring(got), why })
end
local got = w1:Ask('W2', 'Same', { List = { { 1 }, { 2, 3 } }, Date = '2026-01-02T03:04:05Z' })
check('a nested table there and back', got and got.List[2][2] == 3 and got.Date == '2026-01-02T03:04:05Z', got)
got = w1:Ask('w2', 'Same', ('\\'):rep(32000))
check('the largest text full of backslashes there and back', got == ('\\'):rep(32000))
local value, why = w1:Ask('w2', 'Same', ('x'):rep(70000))
check('too large to ask', value == nil and why and why:find('too large'), why)
value, why = w1:Ask(nil, 'Same')
check('asking nobody says what is missing', value == nil and why == 'Who to ask is needed.', why)

-- an answer that cannot be sent must not drop the connection, nor leave the asker waiting
w2:Handle('LongError', function() error(('x'):rep(300000)) end)
local before = _now()
value, why = w1:Ask('w2', 'LongError', nil, 5)
check('an error too long to send: the asker hears the start of it at once', value == nil and why and #why <= 1000 and _now() - before < 3, why)

-- a text too large for one message
w2:Channel('Big'):OnMessage(function() end)
local count
count, why = w1:Channel('Big'):Send(('x'):rep(300000))
check('a text too large for a channel is refused', count == 0 and why and why:find('too large'), { count, why })
local sent
sent, why = w1:SendTo('w2', ('x'):rep(300000))
check('and to one account', sent == false and why and why:find('too large'), why)
task.wait(0.3)
check('none of that dropped a connection', drops == 0, drops)
eventually(function() return w1.IsConnected and w2.IsConnected end, 20)

-- handlers: replaced, taken away, waiting, and asking back
w2:Handle('Same', function() return 'new' end)
check('a new function takes the place of the old one', w1:Ask('w2', 'Same') == 'new')
w2:Handle('Same', nil)
value, why = w1:Ask('w2', 'Same')
check('nil takes it away', value == nil and why == 'w2 does not answer to Same', why)
w1:Handle('Name', function() task.wait(0.1) return 'one' end)
w2:Handle('Back', function(from) return w2:Ask(from, 'Name') .. ' and two' end)
check('a handler may ask back', w1:Ask('w2', 'Back') == 'one and two')
w1:Handle('OnlyMe', function() return true end)

-- the channel limit, with two functions put on the same channel at the same moment
for i = 1, 49 do w2:Channel('c' .. i):OnMessage(function() end) end -- and Big
local first, second = {}, {}
local over = w2:Channel('Over')
task.spawn(function() first = { over:OnMessage(function() end) } first.Done = true end)
task.spawn(function() second = { over:OnMessage(function() end) } second.Done = true end)
eventually(function() return first.Done and second.Done end)
check('over the limit both hear it', first[1] == nil and second[1] == nil and tostring(first[2]):find('at most 50') and tostring(second[2]):find('at most 50'), { first[2], second[2] })

-- several functions on one channel, each with its own connection
local a, b = 0, 0
local ca = w1:Channel('Two'):OnMessage(function() a = a + 1 end)
local cb = w1:Channel('TWO'):OnMessage(function() b = b + 1 end)
w2:Channel('two'):Send(1)
eventually(function() return a == 1 and b == 1 end)
ca:Disconnect() ca:Disconnect()
check('one gone, the channel stays', w2:Channel('two'):Send(2) == 1 and eventually(function() return b == 2 end) and a == 1, { a, b })
cb:Disconnect()
check('both gone, nobody listens', w2:Channel('two'):Send(3) == 0)
cb = w1:Channel('Two'):OnMessage(function() b = b + 1 end)
check('and it can be listened to again', w2:Channel('two'):Send(4) == 1)

-- the asker goes away while it waits
w2:Handle('Slow', function() task.wait(1) return 1 end)
local cut
task.spawn(function() cut = { w1:Ask('w2', 'Slow', nil, 20) } cut.Done = true end)
task.wait(0.2)
C1.Socket:Close()
eventually(function() return cut and cut.Done end, 5)
check('the asker lost its connection: its question ends', cut and cut[1] == nil and cut[2] == 'Disconnected from Account Control', cut)
