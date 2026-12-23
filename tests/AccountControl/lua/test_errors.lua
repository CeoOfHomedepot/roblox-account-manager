-- seed: team Scripts=1
-- Where errors come from in the real Nexus.lua, and how they are counted before they are sent
Ids = { alpha = 101 }

local A = Client('alpha')
local alpha, sent, logged = A.Nexus, {}, {}
local send = alpha.Send
function alpha:Send(command, payload)
	if command == 'Error' then sent[#sent + 1] = payload end
	if command == 'Log' then logged[#logged + 1] = (payload.Kind or 'Information') .. ' ' .. payload.Content end
	return send(self, command, payload)
end
local function got(part)
	return eventually(function() for _, e in ipairs(sent) do if e.Text:find(part, 1, true) then return e end end end, 3)
end

for i = 1, 500 do alpha:ReportError('the same') end
A.ScriptError:Fire('Farm:3: oops', 'the trace', nil)
A.ScriptError:Fire('Game:1: not ours', 'x', {})
alpha.Commands.execute('local x\nreturn x.y')
alpha.Commands.execute('return return')
alpha.Commands.execute('print(1, 2) warn("careful")')

check('500 of the same in one go are one message', (got('the same') or {}).Count == 500, sent)
check('what no script caught, with its trace', (got('Farm:3') or {}).Trace == 'the trace', sent)
check('an error of a script that was sent, with its line', got('Executor') ~= nil, sent)
check('and a mistake in one', #sent == 4, sent)
check('print is information, warn a warning', #logged == 2 and logged[1] == 'Information 1 2' and logged[2] == 'Warning careful', logged)
check("nothing of the game's own scripts", not eventually(function() for _, e in ipairs(sent) do if e.Text:find('not ours') then return true end end end, 0.2), sent)

sent = {}
for i = 1, 100 do alpha:ReportError('number ' .. i) end
alpha:ReportError(('é'):rep(400))
alpha:ReportError(nil)
task.wait(1.3)
check('at most 20 different ones a second', #sent == 20, #sent)
alpha:ReportError(('é'):rep(600))
local long = got('é')
check('a long one is cut', long and #long.Text >= 499 and #long.Text <= 500, long and #long.Text)

sent = {}
A.Socket:Close()
eventually(function() return not alpha.IsConnected end)
alpha:ReportError('while away')
check('while there is no connection it waits, and is sent afterwards', eventually(function() return #sent == 1 and alpha.IsConnected end, 20) and sent[1].Text == 'while away', sent)

sent = {}
alpha:AddCommand('ButtonClicked:Sell', function() error('click failed') end)
alpha:OnChanged('Speed', function() error('change failed') end)
alpha.MessageReceived:Fire('ButtonClicked:Sell')
alpha.MessageReceived:Fire('ElementChanged:Speed 5')
check('an error in what a button or another control does', (got('click failed') or {}).Count == 1 and (got('change failed') or {}).Count == 1, sent)

sent = {}
alpha.MessageReceived:Fire("execute assert(Nexus:Load('Breaks'))")
task.wait(1.5)
check('an error that goes on through another script happened once', #sent == 1 and sent[1].Count == 1, sent)
sent = {}
alpha.MessageReceived:Fire("execute for i = 1, 3 do Nexus:Load('Breaks') end")
task.wait(1.5)
check('and one that happens three times three times', #sent == 1 and sent[1].Count == 3, sent)

sent = {}
A.Socket:Close()
eventually(function() return not alpha.IsConnected end)
alpha.Commands.execute("error('at the end')")
check('a script that fails while there is no connection is told of later', eventually(function() return got('at the end') end, 20) and #sent == 1, sent)
