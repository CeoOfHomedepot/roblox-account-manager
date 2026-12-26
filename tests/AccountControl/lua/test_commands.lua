-- seed: team
-- What the built-in commands and the disconnect screen of the real Hive.lua do to the game, which roblox.lua makes up
Ids = { alpha = 101, beta = 102, gamma = 103 }

local A = Client('alpha')
local hive, did = A.Hive, A.Did
local function come(message) hive.MessageReceived:Fire(message) end

come('teleport 123 some-job')
come('teleport 456')
come('teleport 789   ')
come('rejoin')
local to = did.Teleports
check('teleport to a server', to[1] and to[1][1] == 123 and to[1][2] == 'some-job', to)
check('without a job id, or with a blank one, to any', #to == 4 and to[2][1] == 456 and #to[2] == 1 and to[3][1] == 789 and #to[3] == 1, to)
check('rejoin goes to the same one', to[4][1] == 1818 and to[4][2] == 'job-alpha', to)
come('teleport nowhere')
check('one without a place is an error, not a teleport', #to == 4)

local sound = did.Settings
come('mute')
check('mute', sound.MasterVolume == 0)
come('mute') come('unmute')
check('muted twice, it still goes back', sound.MasterVolume == 1, sound.MasterVolume)
sound.MasterVolume = 1.5
come('mute') come('unmute')
check('and to a volume that was turned up since', sound.MasterVolume == 1.5, sound.MasterVolume)
sound.MasterVolume = 0.3
come('mute') come('unmute')
check('and to one that was turned down', sound.MasterVolume == 0.3, sound.MasterVolume)

local window, caps = did.Services.UserInputService, did.Caps
check('performance is a function by itself too', A.performance == hive.Commands.performance)
come('performance')
check('performance: at once not drawn, the lowest quality and 8 FPS', did.Drawn == false and sound.Rendering.QualityLevel == 1 and caps[#caps] == 8 and A._PERF == true and A._TARGETFPS == 8, caps)
window.WindowFocused:Fire()
check('in front: drawn, as it was, 60 FPS', did.Drawn and sound.Rendering.QualityLevel == 7 and caps[#caps] == 60, caps)
sound.Rendering.QualityLevel = 5
A._TARGETFPS = 12
window.WindowFocusReleased:Fire()
check('behind again, with what the script set meanwhile', not did.Drawn and sound.Rendering.QualityLevel == 1 and caps[#caps] == 12, caps)
window.WindowFocusReleased:Fire()
window.WindowFocused:Fire()
check('and in front with the quality chosen since', sound.Rendering.QualityLevel == 5, sound.Rendering.QualityLevel)
local before = #caps
A.performance(30)
check('only the first call counts', #caps == before and did.Drawn)

-- A screenshot has the game drawn, and performance waits for it
local render = A._HIVE_RENDER
render.Captures.one = true
window.WindowFocusReleased:Fire()
check('while a picture is taken it stays drawn', did.Drawn and render.Off == true)
window.WindowFocused:Fire()
render.Captures.one = nil

-- A script tool without the two extra functions
local B = Client('beta')
B.setfpscap, B.settings = nil, nil
B.performance(20)
check('without setfpscap and settings it does the rest', B.Did.Drawn == false and B._TARGETFPS == 20)
B.Did.Services.UserInputService.WindowFocused:Fire()
check('and undoes it', B.Did.Drawn)

-- The disconnect screen
local screen = did.Services.GuiService.ErrorMessageChanged
hive.ShutdownTime = 0.1
local function shown(code) did.Error.Value = code did.Shutdowns = 0 screen:Fire() task.wait(0.4) return did.Shutdowns end
check('no error, no shutdown', shown(0) == 0)
check('disconnected: the game is closed', shown(277) == 1, did.Shutdowns)
check('a failed teleport too', shown(770) == 1, did.Shutdowns)
hive.ShutdownOnTeleportError = false
check('unless that is turned off', shown(770) == 0 and shown(277) == 1, did.Shutdowns)
hive.ShutdownTime = 0.3
did.Error.Value, did.Shutdowns = 277, 0
screen:Fire()
A.NoShutdown = true
task.wait(0.6)
check('it can still be turned off while the time runs', did.Shutdowns == 0, did.Shutdowns)
hive.ShutdownTime = 0.1
check('or everything is', shown(277) == 0, did.Shutdowns)

-- A teleport
did.Player.OnTeleport:Fire(2)
check('another state of a teleport changes nothing', hive.IsConnected)
did.Player.OnTeleport:Fire(1)
check('a teleport ends the connection by itself', not hive.IsConnected and hive.Terminated)
did.Player.OnTeleport:Fire(3)
check('one that fails brings it back', eventually(function() return hive.IsConnected and not hive.Terminated end, 3))
did.Player.OnTeleport:Fire(1)
hive:Stop()
did.Player.OnTeleport:Fire(3)
task.wait(0.3)
check('but not when a script stopped it as well', hive.Terminated and not hive.IsConnected)

-- Run again in the same game: only the newest one's settings count
A.NoShutdown = nil
hive.ShutdownOnTeleportError = true
task.spawn(load(_source, 'Hive.lua', 't', A))
eventually(function() return A.Hive ~= hive and A.Hive.IsConnected end, 5)
A.Hive.ShutdownTime, A.Hive.ShutdownOnTeleportError = 0.1, false
check('the copy before it does not close the game any more', shown(770) == 0 and shown(277) == 1, did.Shutdowns)
