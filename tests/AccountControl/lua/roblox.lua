-- Just enough of Roblox for Hive.lua: a scheduler, signals, a few services. Then it runs the test.

local unpack = table.unpack
local _now, _next, _connect, _send, _close, _encode, _decode = _now, _next, _connect, _send, _close, _encode, _decode

local later, due = {}, 0 -- waiting threads: { when, order, thread, values }

local cancelled, status = setmetatable({}, { __mode = 'k' }), coroutine.status

coroutine.status = function(thread) return cancelled[thread] and 'dead' or status(thread) end

local function resume(thread, ...)
	if type(thread) == 'function' then thread = coroutine.create(thread) end
	if coroutine.status(thread) == 'dead' then error('cannot resume dead coroutine', 2) end

	local ok, problem = coroutine.resume(thread, ...)

	if not ok then
		Errors[#Errors + 1] = tostring(problem)
		print('        script error: ' .. tostring(problem))
	end

	return thread
end

Errors = {}

local function plan(seconds, thread, ...)
	due = due + 1
	later[#later + 1] = { _now() + seconds, due, thread, { ... } }
	return thread
end

task = {
	spawn = resume,
	defer = function(f, ...) return plan(0, type(f) == 'function' and coroutine.create(f) or f, ...) end,
	delay = function(seconds, f, ...) return plan(seconds or 0, type(f) == 'function' and coroutine.create(f) or f, ...) end,
	wait = function(seconds)
		local start = _now()
		if seconds == 12 then seconds = 1 end -- how long Hive.lua leaves the app alone after a connection that failed: no test has that much time
		plan(seconds or 0, coroutine.running())
		coroutine.yield()
		return _now() - start
	end,
	cancel = function(thread)
		cancelled[thread] = true
		for i = #later, 1, -1 do if later[i][3] == thread then table.remove(later, i) end end
	end,
}

table.clone = function(t) local c = {} for k, v in pairs(t) do c[k] = v end return c end
table.clear = function(t) local ks = {} for k in pairs(t) do ks[#ks + 1] = k end for _, k in ipairs(ks) do t[k] = nil end end
table.find = function(t, v) for i, each in ipairs(t) do if each == v then return i end end end
math.clamp = function(v, a, b) return math.max(a, math.min(b, v)) end
math.round = function(v) return math.floor(v + 0.5) end
typeof = type
os.clock = _now

local function moment(unix)
	if not (unix >= -17987443200 and unix <= 253402300799) then error('out of range') end
	return { UnixTimestamp = unix, ToLocalTime = function() return _shown(unix, true) end, ToUniversalTime = function() return _shown(unix, false) end }
end

local function dated(islocal)
	return function(year, month, day, hour, minute, second) return moment(_unix(year or 1970, month or 1, day or 1, hour or 0, minute or 0, second or 0, islocal)) end
end

DateTime = { now = function() return moment(_utcnow()) end, fromUnixTimestamp = moment, fromLocalTime = dated(true), fromUniversalTime = dated(false) }

-- The interpreter's own shows UTC, Roblox's the time of the PC
local date = os.date
os.date = function(format, unix)
	unix = math.floor(unix or _utcnow())
	if format:sub(1, 1) == '!' then return date(format, unix) end
	local there = _shown(unix, true)
	return date(format, _unix(there.Year, there.Month, there.Day, there.Hour, there.Minute, there.Second, false))
end

local sockets = {}

local function signal()
	local made, listeners, waiting = {}, {}, {}

	function made:Connect(f)
		local connection = { Connected = true }
		listeners[#listeners + 1] = { connection, f }
		function connection:Disconnect()
			self.Connected = false
			for i, each in ipairs(listeners) do if each[1] == connection then table.remove(listeners, i) break end end
		end
		return connection
	end

	function made:Wait()
		waiting[#waiting + 1] = coroutine.running()
		return coroutine.yield()
	end

	function made:Fire(...)
		local now, before = waiting, table.clone(listeners)
		waiting = {}
		for _, each in ipairs(before) do if each[1].Connected then resume(each[2], ...) end end
		for _, each in ipairs(now) do resume(each, ...) end
	end

	function made:Clear() listeners, waiting = {}, {} end

	return made
end

-- One Roblox client with its own globals and its own copy of Hive.lua. Returns its globals.
function Client(name, job, source)
	local env = setmetatable({}, { __index = _G })
	local player = { Name = name, UserId = Ids[name], OnTeleport = signal(), Idled = signal() }
	local settings = { MasterVolume = 1, Rendering = { QualityLevel = 7 } }
	-- What the script did to its game, for a test to look at. A test may change Error, the code Roblox shows
	local did = { Drawn = true, Caps = {}, Teleports = {}, Shutdowns = 0, Error = { Value = 0 }, Settings = settings, Player = player }
	local services = {
		HttpService = {
			JSONEncode = function(_, v) return _encode(v) end,
			JSONDecode = function(_, s) return _decode(s) end,
			GenerateGUID = function() return ('%08x'):format(math.random(0, 0x7ffffff)) .. ('%08x'):format(math.random(0, 0x7ffffff)) end,
			UrlEncode = function(_, s) return s end,
		},
		Players = { LocalPlayer = player },
		RunService = { Set3dRenderingEnabled = function(_, on) did.Drawn = on end },
		UserInputService = { WindowFocused = signal(), WindowFocusReleased = signal() },
		GuiService = { ErrorMessageChanged = signal(), GetErrorCode = function() return did.Error end },
		TeleportService = {
			Teleport = function(_, place) table.insert(did.Teleports, { place }) end,
			TeleportToPlaceInstance = function(_, place, id) table.insert(did.Teleports, { place, id }) end,
		},
		ScriptContext = { Error = signal() },
		VirtualUser = {},
	}

	env.game = { PlaceId = 1818, JobId = job or ('job-' .. name), IsLoaded = function() return true end, GetService = function(_, s) return services[s] end, Shutdown = function() did.Shutdowns = did.Shutdowns + 1 end }
	did.Services, env.Did = services, did
	env.settings = function() return settings end
	env.setfpscap = function(fps) table.insert(did.Caps, fps) end
	env.ScriptError = services.ScriptContext.Error -- a test fires it: (Message, Trace, Script)
	env.UserSettings = function() return { GetService = function() return settings end } end
	env.Enum = { TeleportState = { Started = 1, Failed = 3 }, ConnectionError = { DisconnectErrors = { Value = 256 }, PlacelaunchOtherError = { Value = 600 } } }
	env.Instance = { new = function()
		local event = signal()
		return { Event = event, Fire = function(_, ...) event:Fire(...) end, Destroy = function() event:Clear() end }
	end }
	env.getgenv = function() return env end
	env.RAM_HiveHost = '127.0.0.1:' .. _port
	env.RAM_HiveKey = _key
	env.WebSocket = { connect = function(url)
		env.LastUrl = url
		local id = _connect(url)
		local socket = { OnMessage = signal(), OnClose = signal() }
		function socket:Send(text) _send(id, text) end
		function socket:Close() _close(id) end
		sockets[id] = socket
		env.Socket = socket
		return socket
	end }

	-- Each script gets globals of its own that fall back on the client's, as in Roblox
	local envs = {}
	env.loadstring = function(code, chunkname)
		local own = setmetatable({}, { __index = env })
		local f, why = load(code, chunkname, 't', own)
		if f then envs[f] = own end
		return f, why
	end
	env.getfenv = function(f) return envs[f] end

	local chunk, problem = load(source or _source, 'Hive.lua', 't', env)

	assert(chunk, problem)
	resume(chunk)

	local tries = 0

	while not (env.Hive and env.Hive.IsConnected) do
		task.wait(0.05)
		tries = tries + 1
		assert(tries < 200, name .. ' did not connect')
	end

	return env
end

local passed, failed = 0, 0

local function show(value)
	if type(value) == 'table' then return _encode(value) end
	return tostring(value)
end

function check(label, ok, got)
	if ok then passed = passed + 1 print('  ok    ' .. label)
	else failed = failed + 1 print('  FAIL  ' .. label .. '\n        got: ' .. show(got)) end
	return ok
end

-- Waits until the function gives something true. Returns that, or nil when it never did.
function eventually(f, seconds)
	local stop = _now() + (seconds or 5)
	repeat
		local got = f()
		if got then return got end
		task.wait(0.03)
	until _now() > stop
end

local ended = false

resume(function()
	local ok, problem = pcall(load(_test, 'test'))
	if not ok then check('the test ran to its end', false, problem) end
	ended = true
end)

local stop = _now() + 100

while not ended do
	local soonest, at = nil, nil

	for i, each in ipairs(later) do
		if not soonest or each[1] < soonest[1] or (each[1] == soonest[1] and each[2] < soonest[2]) then soonest, at = each, i end
	end

	if soonest and soonest[1] <= _now() then
		table.remove(later, at)
		if coroutine.status(soonest[3]) == 'suspended' then resume(soonest[3], unpack(soonest[4])) end
	end

	local event = _next(soonest and math.max(0, soonest[1] - _now()) or 0.1)

	if event then
		local socket = sockets[event[1]]
		if event[2] == 'message' then socket.OnMessage:Fire(event[3]) else socket.OnClose:Fire() end
	end

	if _now() > stop then check('the test ended in time', false) break end
end

check('no script ran into an error', #Errors == (ExpectedErrors or 0), Errors)
print(('  %d passed, %d failed'):format(passed, failed))

return failed == 0 and 0 or 1
