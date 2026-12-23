-- seed: team
-- script: test_tellmanager_app.lua
-- Nexus:TellManager from the real Nexus.lua to a script in the app, and what that script answers
Ids = { gamma = 103, beta = 102 }

local C = Client('gamma')
local Nexus = C.Nexus
local got = {}

Nexus.AccountMessage:Connect(function(from, message) got[#got + 1] = tostring(message) end)

local function heard(text) return eventually(function() for _, each in ipairs(got) do if each == text then return true end end end, 5) end

check('what OnConnect sends straight away arrives', heard('welcome'), got)

local cycle = {}
cycle.Me = cycle

for label, each in pairs({
	['text'] = { 'hello', 'string hello' }, ['no text'] = { '', 'string ' }, ['a number'] = { 5, 'string 5' }, ['false'] = { false, 'string false' },
	['a table'] = { { A = { 1, 2 }, B = 'é' }, 'table 2 é' }, ['an empty table'] = { {}, 'table nil nil' }, ['long text'] = { ('x'):rep(100000), '100007' } }) do
	local ok, why = Nexus:TellManager(each[1])
	check(label, ok == true and why == nil and heard(each[2]), { ok, why, got[#got] })
end

local ok, why = Nexus:TellManager(nil)
check('nil is the text "nil", like print', ok == true and heard('string nil'), { ok, why })

for label, each in pairs({ ['a table in itself'] = cycle, ['a function in a table'] = { F = print }, ['a table over 64 KB'] = { T = ('x'):rep(70000) }, ['text over 256 KB'] = ('x'):rep(300000) }) do
	ok, why = Nexus:TellManager(each)
	check('refused with the reason: ' .. label, ok == false and type(why) == 'string', { ok, why })
end

check('an account without a tick box cannot say it is ready', Nexus:SetReady() == false)

local beta = Client('beta').Nexus
beta.AccountMessage:Connect(function(from, message) got[#got + 1] = tostring(message) end)
beta:SetReady()
check('OnReady', heard('ready, true'), got)
