-- seed: team
-- The start of a saved Nexus.lua gets the newest script from the app; the copy in the file is for when that does not work

Ids = { alpha = 101, beta = 102, gamma = 103, delta = 104 }
local function file(host, key, build)
	return ("local RAM_NexusHost = '%s'\nlocal RAM_NexusKey = '%s'\nlocal RAM_NexusBuild = '%s'\n"):format(host, key, build) .. _loader ..
		"Copy = { Host = RAM_NexusHost, Build = RAM_NexusBuild, Updates = RAM_NexusUpdates }\nNexus = { IsConnected = true }\ngetgenv().Nexus = Nexus"
end

local here = '127.0.0.1:' .. _port

local alpha = Client('alpha', nil, file(here, _key, 'old'))
check('an old file runs the script of the app, not its own copy', alpha.Copy == nil and type(alpha.Nexus.GetAccounts) == 'function', alpha.Copy)
local accounts = alpha.Nexus:GetAccounts()
check('and it is connected and answered', type(accounts) == 'table' and #accounts > 0, accounts)

-- what the app would write into the file now: taken from the address the newest script connected with
local build = alpha.LastUrl:match('build=(%x+)')
check('it says which script it runs, and that it updates itself', build ~= nil and alpha.LastUrl:find('updates=1', 1, true) ~= nil, alpha.LastUrl)

local beta = Client('beta', nil, file(here, _key, build))
check('a file that is the newest already runs its own copy', beta.Copy ~= nil and beta.Copy.Updates == true, beta.Copy)

local delta = Client('delta', nil, file(here, ('0'):rep(64), 'old'))
check('a wrong key gets no script: its own copy runs, and does not say it updates', delta.Copy ~= nil and delta.Copy.Updates == false and delta.Copy.Build == 'old', delta.Copy)

local start = _now()
local alone = Client('gamma', nil, file('127.0.0.1:1', _key, 'old'))
check('the app is not running: its own copy runs', alone.Copy ~= nil and alone.Copy.Updates == true, alone.Copy)
check('without a long wait', _now() - start < 9, _now() - start)
