-- seed: team
-- The self-test itself (SelfTest folder), on made-up clients: what it says must be right before it is trusted in Roblox
Ids = { delta = 104 }
ExpectedErrors = 0

local C = Client('delta')
local file = _selftest
check('it was given', type(file) == 'string')
local f, why = C.loadstring(file, '=selftest')
check('it is Lua', f ~= nil, why)
if f then f({ Notify = false }) end
local result = C._NEXUS_SELFTEST_RESULT
check('it came to its end', result ~= nil)
for _, line in ipairs(result and result.Lines or {}) do print('        ' .. line) end
