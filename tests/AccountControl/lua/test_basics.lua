-- seed: team
-- What every script may count on in the real Hive.lua: its events, sending, controls, commands, connecting and stopping
Ids = { alpha = 101, gamma = 103, beta = 102 }

local A = Client('alpha')
local hive, sent = A.Hive, {}
local send = hive.Send
function hive:Send(command, payload)
	if command ~= 'ping' then sent[#sent + 1] = { Name = command, Payload = payload or {} } end
	return send(self, command, payload)
end
local function last() return sent[#sent] end
local function refused(label, text, f, ...)
	local ok, why = pcall(f, ...)
	check(label, not ok and tostring(why):find(text, 1, true) ~= nil, why)
end

-- Sending
refused('a command must be text', 'Command must be a string, got number', send, hive, 5)
refused('a payload must be a table', 'Payload must be a table, got string', send, hive, 'x', 'y')
refused('too much at once is refused here, not by losing the connection', 'the message is too large (at most 256 KB)', send, hive, 'Log', { Content = ('x'):rep(256 * 1024) })
check('and the connection is still there', hive.IsConnected and hive:GetText('nothing') == '')

-- Log: in the order given, whatever is nil
hive:Log('a', nil, 3, true, nil)
check('Log joins its values and leaves out a nil', last().Name == 'Log' and last().Payload.Content == 'a 3 true' and last().Payload.Kind == nil, last())
hive:Warn(nil, 'b')
check('Warn does the same as a warning', last().Payload.Content == 'b' and last().Payload.Kind == 'Warning', last())
hive:Log()
check('Log of nothing is an empty line', last().Payload.Content == '', last())
hive:SetAutoRelaunch(nil)
check('SetAutoRelaunch sends text', last().Payload.Content == 'false', last())

-- Controls
refused('a name must be text', 'string expected on argument #1, got nil', hive.CreateLabel, hive)
refused('so must the content', 'string expected on argument #2, got number', hive.CreateLabel, hive, 'a', 5)
refused('a name has letters and digits', 'argument #1 cannot contain whitespace', hive.CreateLabel, hive, 'a b', 'x')
refused('a size has two', 'table with 2 arguments expected on argument #3, got table', hive.CreateLabel, hive, 'a', 'x', { 1 })
refused('margins have four', 'table with 4 arguments expected on argument #4, got number', hive.CreateLabel, hive, 'a', 'x', { 1, 2 }, 7)
hive:CreateButton('Go', 'Go!', { 80, 30 }, { 1, 2, 3, 4 }, { Content = 'Stop!', More = 1 })
check('a button is sent with its size, and what is in the table wins', last().Name == 'CreateButton' and last().Payload.Size == '80,30' and last().Payload.Margin == '1,2,3,4' and last().Payload.Content == 'Stop!' and last().Payload.More == 1, last())
check('and it is there', hive:GetText('Go') == 'Stop!')
hive:CreateNumeric('Count', 25)
check('a number box without decimals and step is made', tonumber(hive:GetText('Count')) == 25)
hive:CreateNumeric('Much', 1e20)
check('so is one with a large number', eventually(function() return tonumber(hive:GetText('Much')) == 1e20 end, 2), hive:GetText('Much'))

-- Events
local signal = hive.MessageReceived
refused('only a function can listen', 'function expected, got string', signal.Connect, signal, 'x')
local heard = 0
local listening = signal:Connect(function(message) if message == 'one' then heard = heard + 1 end end)
signal:Fire('one') listening:Disconnect() signal:Fire('one')
check('a listener that is taken off hears no more', heard == 1, heard)
local waited
task.spawn(function() waited = signal:Wait() end)
signal:Fire('two')
check('Wait returns what was fired', waited == 'two', waited)

-- Waiting for a message
local before = #sent
local text = hive:WaitForMessage('back ', 'Echo', { Content = 'back again and again' })
check('WaitForMessage sends first, and gives what comes after the header', text == 'again and again' and #sent == before + 1, text)
local one, two
task.spawn(function() one = hive:WaitForMessage('number ') end)
signal:Fire('letter a') signal:Fire('number 1') signal:Fire('number 2')
check('without a message it only waits, and is done after the first', one == '1', one)

local taken = 0
local connect = signal.Connect
function signal:Connect(f)
	local connection = connect(self, f)
	return { Disconnect = function() taken = taken + 1 connection:Disconnect() end }
end
local stopped = task.spawn(function() hive:WaitForMessage('never ') end)
task.cancel(stopped)
signal:Fire('anything')
signal.Connect = nil
check('a script that is stopped while it waits leaves no listener', taken == 1, taken)

-- Commands
local got = {}
hive:AddCommand('Mine', function(argument) got[#got + 1] = argument end)
signal:Fire('Mine a  b') signal:Fire('Mine ') signal:Fire('Mine')
check('a command gets what comes after it, or its own name', #got == 3 and got[1] == 'a  b' and got[2] == '' and got[3] == 'Mine', got)
signal:Fire('MINE x') signal:Fire('mine x')
check('it is known as it is written', #got == 3, got)
hive:AddCommand('lower', function(argument) got[#got + 1] = argument end)
signal:Fire('LOWER x') signal:Fire('LOWER')
check('one in lower case also in capitals, when something comes after it', #got == 4 and got[4] == 'x', got)
hive:OnButtonClick('Farm', function() got[#got + 1] = 'click' end)
signal:Fire('ButtonClicked:Farm x')
check('a click on Farm x is none on Farm', #got == 4, got)
hive:RemoveCommand('Mine')
signal:Fire('Mine a')
check('a command that is removed is gone', #got == 4, got)
hive:AddCommand('slow', function() task.wait(0.3) got[#got + 1] = 'slow' end)
signal:Fire('slow x') signal:Fire('lower y')
check('a command that waits does not hold up the next', got[#got] == 'y' and eventually(function() return got[#got] == 'slow' end, 2), got)
hive.Commands.execute('Hive.Who = Player.Name')
check('a script that is sent knows its player', hive.Who == 'alpha', hive.Who)

-- One connection, one Disconnected
local connected, disconnected = 0, 0
hive.Connected:Connect(function() connected = connected + 1 end)
hive.Disconnected:Connect(function() disconnected = disconnected + 1 end)
check('Connect says so when it is connected', hive:Connect() == 'Ignoring connection request, Hive is already connected')
local answer = 'waits'
task.spawn(function() answer = hive:WaitForMessage('never ', 'GetText', { Name = 'x' }) end)
task.wait(0.1)
A.Socket:Close()
eventually(function() return connected == 1 end, 8)
check('an answer that cannot come any more is not waited for', answer == nil, answer)
task.wait(0.5)
check('a connection that ends: one Disconnected, and it is back', connected == 1 and disconnected == 1 and hive.IsConnected and #hive.Connections == 2, { connected, disconnected })
local real = hive.Socket.Send
hive.Socket.Send = function() error('gone') end
eventually(function() return disconnected == 2 end, 3)
check('a ping that fails counts as closed too', disconnected == 2 and hive.IsConnected == false and hive.Socket == nil, disconnected)
refused('without a websocket', 'websocket is nil', send, hive, 'Log')
eventually(function() return connected == 2 end, 8)
check('and it connects again', connected == 2 and hive.IsConnected)

task.spawn(function() hive:Connect(nil, true) end)
eventually(function() return connected == 3 end, 3)
task.wait(1.5)
check('Connect with Bypass takes the place of the connection there was', connected == 3 and disconnected == 3 and hive.IsConnected, { connected, disconnected })

hive:Stop()
task.wait(1.5)
check('Stop: one Disconnected as well, and it stays away', disconnected == 4 and connected == 3 and hive.IsConnected == false and hive.Terminated == true, { connected, disconnected })
refused('then nothing can be sent', 'websocket not connected', send, hive, 'Log')
local asked = 'waits'
ExpectedErrors = 1
task.spawn(function() asked = hive:GetText('Go') end)
task.wait(0.1)
check('what cannot be asked is not waited for', asked == nil, asked)
hive:Stop()
check('Stop can be called twice, and lets go of whoever waits since', disconnected == 5, disconnected)
check('Connect after it does nothing', hive:Connect() == nil and connected == 3)

hive.Disconnected:Disconnect()
hive.Disconnected:Fire()
check('a signal that is ended is silent', disconnected == 5, disconnected)

-- What a script with Hive_Version set gets: it connects itself, or stops before that
local quiet = Client('gamma', nil, 'Hive_Version = 1 ' .. _source .. ' Late = Hive getgenv().Hive = { IsConnected = true }').Late
local ended = 0
quiet.Disconnected:Connect(function() ended = ended + 1 end)
refused('nothing is sent before it connects', 'websocket is nil', quiet.Send, quiet, 'Log')
quiet:Stop()
check('Stop before the first connection', ended == 1 and quiet.IsConnected == false and quiet.Terminated and quiet:Connect() == nil, ended)
quiet.Terminated = nil
task.spawn(function() quiet:Connect() end)
check('and with that taken back it can connect after all', eventually(function() return quiet.IsConnected end, 3))

-- The script is run again in the same game
local again = Client('beta', nil, _source)
local first = again.Hive
local chunk = load(_source, 'Hive.lua', 't', again)
task.spawn(chunk)
check('run again, it stops the one before', eventually(function() return again.Hive ~= first and again.Hive.IsConnected end, 5) and first.Terminated and not first.IsConnected)

-- Two copies that start side by side, as with the file there twice
again.Hive:Stop()
again.Hive = nil
local connect, opened = again.WebSocket.connect, 0
again.WebSocket = { connect = function(url) opened = opened + 1 return connect(url) end }
task.spawn(load(_source, 'Hive.lua', 't', again))
task.spawn(load(_source, 'Hive (1).lua', 't', again))
eventually(function() return again.Hive and again.Hive.IsConnected end, 5)
task.wait(3)
check('two copies side by side do not take the connection from each other', opened <= 2 and again.Hive.IsConnected, opened)
