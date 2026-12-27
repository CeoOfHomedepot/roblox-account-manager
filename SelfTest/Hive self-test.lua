-- Hive self-test: tries every Hive function on this account and says what works.
--
-- Save it under Scripts, Executor as "Hive self-test" (or put it in the "Roblox Scripts" folder), then run on one account:
--     Hive:Load('Hive self-test')
-- "Hive self-test starter" (for Scripts, In this app) launches the accounts and does everything by itself.
--
-- Options, as a table after the name:
--     Helper = 'Name'     a second account that is not in a game: it is launched, and locks, messages and the like are tried with it.
--                         It has to run this script with Part = 'helper' when it joins: the starter does that
--     Spare = 'Name'      a third one, only locked and freed again while it is not in a game, for waiting in line
--     Manager = true      the starter script is listening
--     Teleport = true     ends with a rejoin and a teleport. Something has to run this script again after them: the starter does
--     Relaunch = true     also tries SetPlaceId, SetJobId and SetAutoRelaunch. They replace this account's relaunch settings for good,
--                         and a script cannot read the old ones: look at them in the Control tab afterwards
--     Notify = false      sends no notification
--     Click = 60          waits that many seconds for you to click its button and its switch in the Control tab
--     Part = 'helper'     what the starter runs on the helper
--
-- The results are in the Output tab, and in HiveSelfTest.txt in the executor's workspace folder.
-- Written in what Luau and Lua 5.2 both know, as Hive.lua is, so that the tests of the app can run it as well.

local Options = ... or {}
local Me = game:GetService('Players').LocalPlayer.Name
local Global = getgenv()

if Global._HIVE_SELFTEST then return end -- it runs already

Global._HIVE_SELFTEST = true

local Hive = Global.Hive

---------------------------------------------------------------- the helper: answers what the account that tests asks for

if Options.Part == 'helper' then
	local HeldBy

	Hive.Claimed:Connect(function(By) HeldBy = By end)
	Hive.Released:Connect(function(By) Hive.Shared:Set('SelfTest.Released', tostring(By)) end)
	Hive.AccountMessage:Connect(function(From, Content)
		if type(Content) == 'table' and Content.SelfTest then Hive:SendTo(From, { SelfTestBack = Content.SelfTest }) end
	end)

	Hive:Channel('SelfTest'):OnMessage(function(From, Message)
		if type(Message) == 'table' then Hive:Channel('SelfTestBack'):Send({ Area = Message.Area, By = Me }) end
	end)

	Hive:Handle('Add', function(From, Data) return { Sum = Data.A + Data.B, From = From } end)
	Hive:Handle('Break', function() error('broken on purpose') end)
	Hive:Handle('Claim', function(From, Name) local Got, Why = Hive:Claim(Name) return { Got = Got, Why = Why } end)
	Hive:Handle('Release', function(From, Name) local Ok, Why = Hive:Release(Name) return { Ok = Ok, Why = Why } end)
	Hive:Handle('Barrier', function() task.spawn(function() Hive:Barrier('SelfTest two', 2, 30) end) return true end)
	Hive:Handle('Job', function()
		local Job, Why = Hive.Jobs:Take('SelfTest shared', { Wait = 10 })
		if not Job then return { Why = Why or 'there was no job' } end
		return { Ok = Job:Done({ Twice = Job.Data * 2 }) }
	end)
	Hive:Handle('Lock', function()
		task.spawn(function() Hive:Lock('SelfTest both', function() task.wait(3) end) end)
		task.wait(0.5)
		return true
	end)
	Hive:Handle('Lead', function() local Team, Why = Hive:Leader('SelfTest both') return { Joined = Team ~= nil, Why = Why } end)

	Hive:SetReady()
	Hive:Log('Self-test: ' .. Me .. ' helps')
	return
end

---------------------------------------------------------------- keeping score

local Saved = Hive:GetState('SelfTest')

if type(Saved) ~= 'table' or not Saved.Part or os.time() - (Saved.At or 0) > 600 then Saved = nil end

local Part = Saved and Saved.Part or 'first'
local Lines, Tried, Passed, Failed, Skipped = {}, {}, 0, 0, 0

if Saved then
	Lines, Tried, Passed, Failed, Skipped = Saved.Lines, {}, Saved.Passed, Saved.Failed, Saved.Skipped
	for _, Name in ipairs(Saved.Tried) do Tried[Name] = true end
	Options = Saved.Options
end

if #Lines == 0 then
	Lines[1] = ('Hive self-test on %s in place %s, %s'):format(Me, tostring(game.PlaceId), identifyexecutor and tostring((identifyexecutor())) or 'unknown executor')
end

local function Text(Value)
	if type(Value) == 'table' then return Hive.Encode(Value) or tostring(Value) end
	return tostring(Value)
end

local function Say(Line)
	Lines[#Lines + 1] = Line
	pcall(Hive.Log, Hive, Line)
end

-- Hive, but it remembers what was used
local function Watched(Real, Before)
	return setmetatable({}, {
		__index = function(_, Name)
			local Value = Real[Name]
			Tried[Before .. Name] = true
			if type(Value) ~= 'function' then return Value end
			return function(Self, ...) return Value(Real, ...) end
		end,
	})
end

local N, Shared, Jobs = Watched(Hive, ''), Watched(Hive.Shared, 'Shared.'), Watched(Hive.Jobs, 'Jobs.')

-- Runs one test: it returns whether it worked, and what it got. It may not take longer than Seconds.
local function Test(Name, Function, Seconds)
	local Done, Ok, Got = false, false, nil

	task.spawn(function()
		local Ran, First, Second = pcall(Function)
		if Done then return end
		if Ran then Ok, Got = First, Second else Ok, Got = false, 'error: ' .. tostring(First) end
		Done = true
	end)

	local Stop = os.clock() + (Seconds or 25)
	while not Done and os.clock() < Stop do task.wait(0.05) end
	if not Done then Done, Ok, Got = true, false, 'no end after ' .. (Seconds or 25) .. ' s' end

	if Ok then
		Passed = Passed + 1
		Say('ok     ' .. Name)
	else
		Failed = Failed + 1
		Say('FAIL   ' .. Name .. '   got: ' .. Text(Got):sub(1, 300))
	end

	return Ok
end

local function Skip(Name, Why)
	Skipped = Skipped + 1
	Say('skip   ' .. Name .. '   ' .. Why)
end

local function Until(Function, Seconds)
	local Stop = os.clock() + (Seconds or 5)
	repeat
		local Got = Function()
		if Got then return Got end
		task.wait(0.05)
	until os.clock() > Stop
	return false
end

local function Remember(Next)
	local Names = {}
	for Name in pairs(Tried) do Names[#Names + 1] = Name end
	return Hive:SaveState({ Part = Next, At = os.time(), Lines = Lines, Tried = Names, Passed = Passed, Failed = Failed, Skipped = Skipped, Options = Options }, 'SelfTest')
end

---------------------------------------------------------------- one account by itself

local function Connection()
	Test('IsConnected', function() return N.IsConnected == true end)
	Test('Connect, while it is connected already', function() local Said = N:Connect() return type(Said) == 'string', Said end)
	Test('Log and Warn', function() N:Log('Self-test: a line', 1, true) N:Warn('Self-test: a warning') return true end)
	Test('Send', function() N:Send('Log', { Content = 'Self-test: sent with Send' }) return true end)

	Test('MessageReceived and Echo', function()
		local Got
		local Listening = N.MessageReceived:Connect(function(Message) if Message == 'selftestecho one two' then Got = Message end end)
		N:Echo('selftestecho one two')
		Until(function() return Got end)
		Listening:Disconnect()
		return Got ~= nil, Got
	end)

	Test('WaitForMessage', function()
		local Got = N:WaitForMessage('selftestwait ', 'Echo', { Content = 'selftestwait hello' })
		return Got == 'hello', Got
	end)

	Test('AddCommand and RemoveCommand', function()
		local Got, Times = nil, 0
		N:AddCommand('selftestcommand', function(Message) Got, Times = Message, Times + 1 end)
		N:Echo('selftestcommand a b')
		Until(function() return Got end)
		N:RemoveCommand('selftestcommand')
		N:Echo('selftestcommand c')
		task.wait(0.7)
		return Got == 'a b' and Times == 1, { tostring(Got), Times }
	end)

	Test('Echo cannot make accounts run a script', function()
		Global._HIVE_SELFTEST_BAD = nil
		N:Echo('execute getgenv()._HIVE_SELFTEST_BAD = true')
		return not Until(function() return Global._HIVE_SELFTEST_BAD end, 1)
	end)

	Test('Request, a value that cannot be sent', function()
		local Answer = N:Request('Panel.Get', { Name = {} })
		return Answer.Ok == false and type(Answer.Error) == 'string', Answer.Error
	end)

	Test('Encode, Letter and Shorten', function()
		local Json = Hive.Encode({ A = 1 })
		local Letter = Hive.Letter({ A = 1 })
		Tried.Encode, Tried.Letter, Tried.Shorten = true, true, true
		return Json == '{"A":1}' and Letter.Table == 'true' and Hive.Shorten('hello', 2) == 'he', { tostring(Json), Letter }
	end)
end

local function Panel()
	local function Value(Name, Wanted)
		return function()
			local Got, Why = N:GetValue(Name)
			return Got == Wanted, Why or { tostring(Got), type(Got) }
		end
	end

	Test('CreateLabel, CreateButton, CreateTextBox, CreateNumeric, NewLine', function()
		N:CreateLabel('SelfTestLabel', 'Hive self-test')
		N:NewLine()
		N:CreateButton('SelfTestButton', 'Self-test button', { 140, 30 }, { 10, 10, 10, 10 })
		N:CreateTextBox('SelfTestBox', 'Hello', { 100, 20 }, { 10, 10, 10, 10 })
		N:CreateNumeric('SelfTestNumber', 25, 1, 5)
		N:NewLine()
		local Label, Why = N:GetValue('SelfTestLabel')
		return Why == nil, Why
	end)

	Test('CreateElement', function() N:CreateElement('CreateLabel', 'SelfTestElement', 'Made with CreateElement') local _, Why = N:GetValue('SelfTestElement') return Why == nil, Why end)
	Test('GetText', function() local Got = N:GetText('SelfTestBox') return Got == 'Hello', Got end)
	Test('GetText of a number box', function() local Got = N:GetText('SelfTestNumber') return tonumber(Got) == 25, Got end)
	Test('SetText', function() N:SetText('SelfTestBox', 'Changed') local Got = N:GetText('SelfTestBox') return Got == 'Changed', Got end)

	N:CreateToggle('SelfTestToggle', 'Self-test switch', true)
	N:CreateDropdown('SelfTestList', 'Self-test list', { 'Forest', 'Cave' }, 'Cave')
	N:CreateSlider('SelfTestSlider', 'Self-test slider', 16, 100, 32)
	N:CreateProgress('SelfTestBar', 'Self-test bar', 0.25)

	Test('CreateToggle and GetValue', Value('SelfTestToggle', true))
	Test('CreateDropdown', Value('SelfTestList', 'Cave'))
	Test('CreateSlider', Value('SelfTestSlider', 32))
	Test('CreateProgress', Value('SelfTestBar', 0.25))
	Test('SetValue of a switch', function() N:SetValue('SelfTestToggle', false) return Value('SelfTestToggle', false)() end)
	Test('SetValue of a slider, higher than it goes', function() N:SetValue('SelfTestSlider', 500) return Value('SelfTestSlider', 100)() end)
	Test('SetValue of a bar', function() N:SetValue('SelfTestBar', 0.75) return Value('SelfTestBar', 0.75)() end)
	Test('SetOptions', function() N:SetOptions('SelfTestList', { 'Desert', 'Sea' }) return Value('SelfTestList', 'Desert')() end)

	-- What Account Control sends when the user does something, sent here by the script itself
	Test('OnChanged gets a switch as true or false', function()
		local Got
		N:OnChanged('SelfTestToggle', function(On) Got = On end)
		Hive.MessageReceived:Fire('ElementChanged:SelfTestToggle true')
		task.wait(0.1)
		return Got == true, Got
	end)

	Test('OnButtonClick', function()
		local Got = false
		N:OnButtonClick('SelfTestButton', function() Got = true end)
		N:Echo('ButtonClicked:SelfTestButton')
		return Until(function() return Got end), 'it was not called'
	end)

	if Options.Click then
		local Clicked, Switched
		Hive:OnButtonClick('SelfTestButton', function() Clicked = true end)
		Hive:OnChanged('SelfTestToggle', function(On) Switched = On end)
		Hive:SetText('SelfTestLabel', 'Click the button and the switch now')
		Say('wait   click the button and the switch in the Control tab')
		Until(function() return Clicked and Switched ~= nil end, Options.Click)
		Test('a real click on the button', function() return Clicked == true, 'it was not clicked' end)
		Test('a real click on the switch', function() return Switched == true, tostring(Switched) end)
	end

	Test('RemoveElement', function()
		for _, Name in ipairs({ 'Label', 'Button', 'Box', 'Number', 'Element', 'Toggle', 'List', 'Slider', 'Bar' }) do N:RemoveElement('SelfTest' .. Name) end
		local Got, Why = N:GetValue('SelfTestToggle')
		return Got == nil and type(Why) == 'string', tostring(Got)
	end)
end

local function Keeping()
	Test('SaveState and GetState', function()
		local Ok, Why = N:SaveState({ Step = 3, Name = 'é' }, 'SelfTestOther')
		local Got = N:GetState('SelfTestOther')
		return Ok and Got and Got.Step == 3 and Got.Name == 'é', Why or Got
	end)
	Test('ClearState', function() local Ok = N:ClearState('SelfTestOther') local Got, Why = N:GetState('SelfTestOther') return Ok and Got == nil and Why == nil, Why or Got end)

	Test('Settings', function()
		local Set, Why = N:Settings('Hive self-test', { { Name = 'Selling', Default = true }, { Name = 'SellAt', Default = 500, Min = 0, Max = 1000, Step = 100 }, { Name = 'Area', Default = 'Cave', Options = { 'Cave', 'Forest' } } })
		local Listening = Set:OnChange(function() end)
		Listening:Disconnect()
		return Why == nil and Set:Get('Selling') == true and Set:Get('SellAt') == 500 and Set:Get('Area') == 'Cave', Why or Set.Values
	end)

	Test('SetStat and SetStats', function() N:SetStat('Self-test', 1) N:SetStats({ ['Self-test text'] = 'works', ['Self-test yes'] = true }) task.wait(1.2) N:SetStat('Self-test', 2) return true end)
	Test('ReportError', function() N:ReportError('Self-test: an error on purpose', 'where it came from') return true end)
	Test('ScriptFailed and StartsAnew', function() Hive.StartsAnew() Tried.StartsAnew = true N:ScriptFailed('Self-test: a script error on purpose') return true end)
	Test('SetRelaunch', function() N:SetRelaunch(300) return true end)

	if not Options.Relaunch then return Skip('SetAutoRelaunch, SetPlaceId, SetJobId', 'Relaunch is not turned on') end

	Test('SetAutoRelaunch, SetPlaceId, SetJobId', function()
		N:SetPlaceId(game.PlaceId) N:SetJobId(game.JobId) N:SetAutoRelaunch(true)
		task.wait(2)
		N:SetAutoRelaunch(false)
		return true
	end)
end

local function Looking()
	Test('Screenshot, jpeg', function()
		local Shot, Why = N:Screenshot({ MaxSize = 320 })
		return Shot and #Shot.Data > 500 and Shot.MediaType == 'image/jpeg' and math.max(Shot.Width, Shot.Height) <= 320, Why or (Shot and { Shot.MediaType, Shot.Width, Shot.Height, #Shot.Data })
	end, 60)
	Test('Screenshot, png', function() local Shot, Why = N:Screenshot({ MaxSize = 128, Format = 'png' }) return Shot and Shot.MediaType == 'image/png', Why end, 60)

	if Options.Notify == false then Skip('Notify', 'turned off')
	else
		Test('Notify', function()
			local Ok, Why, Where = N:Notify('This is a test of Hive:Notify by the Hive self-test')
			if Ok then Say('       it went to: ' .. Text(Where)) end
			return Ok == true, Why
		end, 60)
	end

	Test('GetServers', function()
		local Servers, Why = N:GetServers({ Limit = 5 })
		if not Servers then return false, Why end
		return #Servers <= 5 and (#Servers == 0 or type(Servers[1].JobId) == 'string'), Servers
	end, 160)

	Test('Time, now and from its parts', function()
		local Now = N:Time()
		local Same = N:Time({ Year = Now.Year, Month = Now.Month, Day = Now.Day, Hour = Now.Hour, Minute = Now.Minute, Second = Now.Second })
		return math.abs(Now.Unix - os.time()) <= 2 and tostring(Same) == tostring(Now) and Now.Hour == os.date('*t', Now.Unix).hour and Now.DayName == os.date('%A', Now.Unix), { Now, Same }
	end)
	Test('Time, future and past', function()
		local Day = N:Time({ Year = 2027, Month = 1, Day = 31, Hour = 9 })
		local Later, Earlier = Day:Add({ Months = 1 }), Day:Add({ Years = -60, Days = -31 })
		return tostring(Later) == '2027-02-28 09:00:00' and tostring(Earlier) == '1966-12-31 09:00:00' and Day:Add({ Hours = -1.5 }).Unix == Day.Unix - 5400, { tostring(Later), tostring(Earlier) }
	end)
	Test('Time, in summer', function() -- Roblox's own DateTime.fromLocalTime is an hour off then
		local Day = N:Time({ Year = 2027, Month = 7, Day = 1, Hour = 18 })
		local Next = Day:Add({ Days = 1 })
		return tostring(Day) == '2027-07-01 18:00:00' and os.date('*t', Day.Unix).hour == 18 and tostring(Next) == '2027-07-02 18:00:00', { tostring(Day), os.date('*t', Day.Unix).hour, tostring(Next) }
	end)
	Test('Time, a date that is not there', function() local Ok, Why = pcall(N.Time, N, { Year = 2027, Month = 2, Day = 30 }) return not Ok and type(Why) == 'string', Why end)
	Test('GetScripts', function() local Names, Why = N:GetScripts() return type(Names) == 'table', Why end)
	Test('Load of a script that is not there', function() local Ok, Why = N:Load('Hive self-test, not there') return Ok == false and type(Why) == 'string', Why end)
end

local function Memory()
	for Key in pairs(Hive.Shared:GetAll('SelfTest.') or {}) do Hive.Shared:Remove(Key) end -- of a run that was cut short

	Test('Shared:Set and Get', function() local Ok, Why = Shared:Set('SelfTest.Boss', { Alive = true, Places = { 1, 2 } }) local Got = Shared:Get('SelfTest.Boss') return Ok and Got.Alive and Got.Places[2] == 2, Why or Got end)
	Test('Shared:Get, the default', function() local Got = Shared:Get('SelfTest.Nothing', 'none') return Got == 'none', Got end)
	Test('Shared:Add', function() Shared:Remove('SelfTest.Gold') Shared:Add('SelfTest.Gold', 5) local Got, Why = Shared:Add('SelfTest.Gold') return Got == 6, Why or Got end)
	Test('Shared:Update', function() local Got, Why = Shared:Update('SelfTest.Gold', function(Old) return Old * 2 end) return Got == 12, Why or Got end)
	Test('Shared:GetAll', function() local All, Why = Shared:GetAll('SelfTest.') return All['SelfTest.Gold'] == 12 and All['SelfTest.Boss'] ~= nil, Why or All end)
	Test('Shared:OnChange, one key and all that begin with', function()
		local One, Any
		local First, Why = Shared:OnChange('SelfTest.Gold', function(Value, Key, By) if By == Me then One = Value end end)
		local Second = Shared:OnChange('SelfTest.*', function(Value, Key) if Key == 'SelfTest.Gold' then Any = Value end end)
		if not First or not Second then return false, Why end
		Shared:Set('SelfTest.Gold', 99)
		Until(function() return One and Any end)
		First:Disconnect() Second:Disconnect()
		return One == 99 and Any == 99, { tostring(One), tostring(Any) }
	end)
	Test('Shared refuses what cannot be kept', function() local Ok, Why = Shared:Set('SelfTest.Bad', { F = print }) return Ok == false and type(Why) == 'string', Why end)
	Test('Shared:Remove', function() Shared:Remove('SelfTest.Gold') Shared:Remove('SelfTest.Boss') local Left = Shared:GetAll('SelfTest.') return next(Left) == nil, Left end)
end

local function Work()
	Jobs:Clear('SelfTest')

	Test('Jobs:Add, Count and Once', function()
		local First, Why = Jobs:Add('SelfTest', { Area = 'Cave' }, { Once = 'Cave' })
		local Second = Jobs:Add('SelfTest', { Area = 'Cave' }, { Once = 'Cave' })
		local Waiting = Jobs:Count('SelfTest')
		return First and First == Second and Waiting == 1, Why or { tostring(First), tostring(Second), Waiting }
	end)

	Test('Jobs: Priority, In and After', function()
		local High = Jobs:Add('SelfTest', 'high', { Priority = 5 })
		Jobs:Add('SelfTest', 'later', { In = 3600 })
		Jobs:Add('SelfTest', 'after', { After = High })
		local Waiting, Taken, Why, Later = Jobs:Count('SelfTest')
		local Job = Jobs:Take('SelfTest')
		return Waiting == 2 and Later == 2 and Job and Job.Data == 'high' and Job:Done(), Why or { Waiting, Taken, Later, Job and Job.Data or 'no job' }
	end)

	Test('Jobs:Take, Fail, Done and Finished', function()
		local Over
		local Listening = Jobs.Finished:Connect(function(Info) if Info.Queue == 'SelfTest' and type(Info.Data) == 'table' then Over = Info end end)
		local Job, Why = Jobs:Take('SelfTest')
		if not Job then return false, Why or 'no job' end
		if type(Job.Data) ~= 'table' or not Job:Fail('on purpose') then return false, { 'fail', Job.Data } end
		Job = Jobs:Take('SelfTest')
		if not Job or Job.Turn ~= 2 then return false, { 'second time', Job and Job.Turn or 'none' } end
		local Mine = Jobs:Mine()
		if #Mine ~= 1 or Mine[1] ~= Job then return false, { 'mine', #Mine } end
		local Ok, Problem = Job:Done({ Gold = 7 })
		Until(function() return Over end)
		Listening:Disconnect()
		return Ok and Over and Over.Ok and Over.By == Me and Over.Result.Gold == 7, Problem or Over or 'Finished did not fire'
	end)

	Test('Jobs: Every', function()
		local Id = Jobs:Add('SelfTest repeats', 'again', { Every = 1 })
		local Job = Jobs:Take('SelfTest repeats')
		if not Job or not Job:Done() then return false, 'the first time' end
		Job = Jobs:Take('SelfTest repeats', { Wait = 10 })
		local Again = Job and Job.Id == Id
		if Job then Job:Done() end
		return Jobs:Remove(Id) and Again, 'it did not come back'
	end)

	Test('Jobs:Take waits', function()
		task.delay(1, function() Hive.Jobs:Add('SelfTest wait', 'here') end)
		local Job, Why = Jobs:Take('SelfTest wait', { Wait = 10, Seconds = 60 })
		return Job and Job.Data == 'here' and Job:Done(), Why
	end)

	Test('Jobs:Clear', function() Jobs:Clear('SelfTest') local Waiting, Taken, Why, Later = Jobs:Count('SelfTest') return Waiting == 0 and Taken == 0 and Later == 0, Why or { Waiting, Taken, Later } end)
end

local function Turns()
	Test('Lock', function()
		local Ok, Got, Held = N:Lock('SelfTest', function(StillMine)
			local Again = Hive:Lock('SelfTest', function() end)
			return 'result', StillMine() and Again == false
		end)
		return Ok and Got == 'result' and Held, { tostring(Ok), tostring(Got), tostring(Held) }
	end)

	Test('Lock: one after the other, and Wait = 0', function()
		local Order = {}
		task.spawn(function() Hive:Lock('SelfTest line', function() task.wait(1) Order[#Order + 1] = 'first' end) end)
		task.wait(0.4)
		local Now = Hive:Lock('SelfTest line', function() end, { Wait = 0 })
		Hive:Lock('SelfTest line', function() Order[#Order + 1] = 'second' end)
		return Now == false and table.concat(Order, ' ') == 'first second', { tostring(Now), Order }
	end)

	Test('Lock: an error in the function', function() local Ok, Why = Hive:Lock('SelfTest', function() error('on purpose') end) return Ok == false and tostring(Why):find('on purpose') ~= nil, Why end)

	Test('Leader', function()
		local Told
		local Team, Why = N:Leader('SelfTest alone')
		if not Team then return false, Why end
		Until(function() return Team:IsLeader() end)
		Team:OnChange(function(Name, IsMe) Told = Told or { Name, IsMe } end) -- the first: leaving tells once more
		task.wait(0.1)
		local Was, Name, Passed = Team:IsLeader(), Team:GetLeader(), Team:Pass()
		Team:Leave()
		return Was and Name == Me and Told and Told[1] == Me and Told[2] == true and Passed == false and not Team:IsLeader(), Why or { tostring(Was), tostring(Name), tostring(Passed) }
	end)

	Test('Barrier', function()
		local Ok, Place = N:Barrier('SelfTest one', 1, 5)
		local Alone, Why = N:Barrier('SelfTest nobody', 2, 1)
		return Ok and Place == 1 and Alone == false and type(Why) == 'string', { tostring(Ok), tostring(Place), tostring(Alone), tostring(Why) }
	end)
end

local function Manager()
	if not Options.Manager then
		Test('TellManager says why when nobody listens', function() local Ok, Why = N:TellManager('self-test') return Ok == true or type(Why) == 'string', Why end)
		return
	end

	Test('TellManager, and the answer as AccountMessage', function()
		local Got
		local Listening = N.AccountMessage:Connect(function(From, Content) if From == 'Account Control' and Content == 'self-test pong 5' then Got = true end end)
		local Ok, Why = N:TellManager({ SelfTest = 'ping', Number = 4 })
		Until(function() return Got end, 10)
		Listening:Disconnect()
		return Ok and Got, Why or 'no answer'
	end)
end

local function CommandsTest()
	Test('command execute', function() Hive.Commands.execute('getgenv()._HIVE_SELFTEST_RAN = Player.Name') Tried.Commands = true return Global._HIVE_SELFTEST_RAN == Me, tostring(Global._HIVE_SELFTEST_RAN) end)
	Test('commands mute and unmute', function()
		local Sound = UserSettings():GetService('UserGameSettings')
		local Before = Sound.MasterVolume
		Hive.Commands.mute()
		local Muted = Sound.MasterVolume
		Hive.Commands.unmute()
		task.wait(0.1)
		return Muted == 0 and math.abs(Sound.MasterVolume - Before) < 0.02, { Before, Muted, Sound.MasterVolume }
	end)
	Test('Anti-AFK on and off', function()
		Hive.MessageReceived:Fire('hive:antiafk on')
		task.wait(0.2)
		local On = Hive.AntiAfkConnection ~= nil
		Hive.MessageReceived:Fire('hive:antiafk off')
		task.wait(0.2)
		return On and Hive.AntiAfkConnection == nil, tostring(On)
	end)
end

local function Again()
	Test('the connection is lost and comes back: Disconnected, Connected, and what was listened to', function()
		local Gone, Back, Value = false, false, nil
		local A = N.Disconnected:Connect(function() Gone = true end)
		local B = N.Connected:Connect(function() Back = true end)
		local Listening = Hive.Shared:OnChange('SelfTest.Again', function(Now) Value = Now end)
		Hive.Socket:Close()
		Until(function() return Gone end, 10)
		Until(function() return Back and Hive.IsConnected end, 30)
		task.wait(1.5)
		Hive.Shared:Set('SelfTest.Again', 5)
		Until(function() return Value == 5 end)
		A:Disconnect() B:Disconnect()
		if Listening then Listening:Disconnect() end
		Hive.Shared:Set('SelfTest.Again', nil)
		return Gone and Back and Value == 5, { Gone, Back, tostring(Value) }
	end, 60)

	Test('Stop, and Connect after it', function()
		N:Stop()
		task.wait(2)
		local Off = not Hive.IsConnected
		Hive.Terminated = nil
		task.defer(function() Hive:Connect() end) -- does not return while it is connected
		local Again = Until(function() return Hive.IsConnected end, 30)
		task.wait(1)
		return Again and Off, tostring(Off)
	end, 60)
end

---------------------------------------------------------------- with other accounts

local function Alone()
	Test('GetAccounts', function()
		local List, Why = N:GetAccounts()
		for _, Each in ipairs(List) do if Each.Self then return Each.Name == Me and Each.Online and Each.JobId == game.JobId, Each end end
		return false, Why or 'this account is not in it'
	end)
	Test('GetQueue and LeaveQueue, nothing in line', function() local Line, Why = N:GetQueue() local Left = N:LeaveQueue() return Why == nil and #Line == 0 and Left == 0, Why or { #Line, Left } end)
	Test('SetReady', function() local Ok, Why = N:SetReady() Hive:SetReady(false) return Ok, Why end)
	Test('SendTo an account that is not there', function() local Ok, Why = N:SendTo('nobody at all', 'x') return Ok == false and type(Why) == 'string', Why end)
	Test('Ask itself is refused', function() local Got, Why = N:Ask(Me, 'Add') return Got == nil and type(Why) == 'string', Why end)
	Test('Claim an account that does not exist', function() local Got, Why = N:Claim('nobody at all') return Got == nil and type(Why) == 'string', Why end)
	Test('Launch, Close and Release of an account it does not hold', function()
		local A, B, C = N:Launch('nobody at all', game.PlaceId), N:Close('nobody at all'), N:Release('nobody at all')
		return A == false and B == false and C == false, { tostring(A), tostring(B), tostring(C) }
	end)
end

local function Together()
	local Helper, Spare = Options.Helper, Options.Spare

	if not Helper then
		for _, Name in ipairs({ 'Summon', 'WaitUntilReady', 'Handle', 'Broadcast', 'Channel' }) do Skip(Name, 'needs a second account (Helper)') end
		return
	end

	local Events = {}

	for _, Name in ipairs({ 'AccountConnected', 'AccountDisconnected', 'AccountReady', 'LockLost', 'Queued', 'Relaunching' }) do
		N[Name]:Connect(function(...) Events[Name] = { ... } end)
	end

	local Got = Test('Summon', function() local Name, Why = N:Summon(Helper, game.PlaceId, nil, { Retries = 0 }) return Name == Helper, Why or Name end, 240)

	if not Got then return Skip('everything with a second account', 'it was not launched') end

	local Ready = Test('AccountConnected, and WaitUntilReady', function()
		local Ok, Why = N:WaitUntilReady(Helper, 240)
		return Ok and Events.AccountConnected and Events.AccountConnected[1] == Helper, Why or 'AccountConnected did not fire'
	end, 250)

	if Ready then
		Test('AccountReady and ReadyAccounts', function() return Events.AccountReady and Events.AccountReady[1] == Helper and N.ReadyAccounts[Helper] == true, Events.AccountReady end)
		Test('SendTo a table, and one back', function()
			local Back
			local Listening = Hive.AccountMessage:Connect(function(From, Content) if From == Helper and type(Content) == 'table' then Back = Content.SelfTestBack end end)
			local Ok, Why = N:SendTo(Helper, { SelfTest = 'one' })
			Until(function() return Back == 'one' end)
			local Count = N:Broadcast({ SelfTest = 'all' })
			Until(function() return Back == 'all' end)
			Listening:Disconnect()
			return Ok and Count >= 1 and Back == 'all', Why or { Count, tostring(Back) }
		end)
		Test('Ask and Handle', function() local Answer, Why = N:Ask(Helper, 'Add', { A = 2, B = 3 }) return Answer and Answer.Sum == 5 and Answer.From == Me, Why or Answer end)
		Test('Handle, answering an error and an unknown name', function()
			local A, Why = N:Ask(Helper, 'Break')
			local B, Unknown = N:Ask(Helper, 'No such thing')
			N:Handle('Nothing', function() end) N:Handle('Nothing', nil)
			return A == nil and tostring(Why):find('broken on purpose') ~= nil and B == nil and type(Unknown) == 'string', { tostring(Why), tostring(Unknown) }
		end)
		Test('Channel', function()
			local Back
			local Listening, Why = N:Channel('SelfTestBack'):OnMessage(function(From, Message) Back = Message end)
			local Count = N:Channel('SelfTest'):Send({ Area = 'Cave' })
			Until(function() return Back end)
			if Listening then Listening:Disconnect() end
			return Count == 1 and Back and Back.Area == 'Cave' and Back.By == Helper, Why or { Count, Back or 'nothing back' }
		end)
		Test('a job done by the other account', function()
			local Over
			local Listening = Hive.Jobs.Finished:Connect(function(Info) if Info.Queue == 'SelfTest shared' then Over = Info end end)
			Hive.Jobs:Add('SelfTest shared', 21)
			local Answer, Why = Hive:Ask(Helper, 'Job', nil, 20)
			Until(function() return Over end)
			Listening:Disconnect()
			return Over and Over.By == Helper and Over.Result.Twice == 42, Why or Answer
		end)
		Test('Barrier with two accounts', function() Hive:Ask(Helper, 'Barrier') local Ok, Place = Hive:Barrier('SelfTest two', 2, 20) return Ok and (Place == 1 or Place == 2), Place end, 30)
		Test('Lock held by the other account', function()
			Hive:Ask(Helper, 'Lock')
			local Now = Hive:Lock('SelfTest both', function() end, { Wait = 0 })
			local Later, Why = Hive:Lock('SelfTest both', function() end, { Wait = 10 })
			return Now == false and Later == true, Why or tostring(Now)
		end)
		Test('Leader: passing it on', function()
			local Team = Hive:Leader('SelfTest both')
			Until(function() return Team:IsLeader() end)
			Hive:Ask(Helper, 'Lead')
			local Ok, Why = Team:Pass()
			local Other = Until(function() return Team:GetLeader() == Helper end)
			Team:Leave()
			return Ok and Other, Why or tostring(Team:GetLeader())
		end)

		if Spare then
			Test('Claim with Seconds, and LockLost when they are over', function()
				local Name, Why = N:Claim(Spare, { Online = false, Seconds = 3 })
				if Name ~= Spare then return false, Why end
				Until(function() return Events.LockLost end, 15)
				return Events.LockLost and Events.LockLost[1] == Spare, 'LockLost did not fire'
			end)
			Test('waiting in line: Queued, GetQueue, LeaveQueue, and getting it once it is freed', function()
				local Answer, Why = Hive:Ask(Helper, 'Claim', Spare)
				if not Answer or Answer.Got ~= Spare then return false, Why or Answer end
				local Left, Reason = nil, nil
				task.spawn(function() Left, Reason = Hive:Claim(Spare, { Wait = true }) Reason = Reason or 'no reason' end)
				Until(function() return Events.Queued end)
				local Line = N:GetQueue()
				local Count = N:LeaveQueue()
				Until(function() return Reason end)
				if not (Events.Queued and #Line == 1 and Line[1].Mine and Count == 1 and Left == nil) then return false, { 'leaving', #Line, Count, tostring(Reason) } end
				task.delay(1, function() Hive:Ask(Helper, 'Release', Spare) end)
				local Name, Problem = Hive:Claim(Spare, { Wait = 20 })
				local Freed = Hive:Release(Spare)
				return Name == Spare and Freed, Problem or tostring(Freed)
			end, 60)
		else Skip('waiting in line', 'needs a third account (Spare)') end

		Test('Close, and AccountDisconnected', function()
			local Ok, Why = N:Close(Helper)
			Until(function() return Events.AccountDisconnected end, 30)
			return Ok and Events.AccountDisconnected and Events.AccountDisconnected[1] == Helper, Why or 'AccountDisconnected did not fire'
		end, 60)
		task.wait(3)
		Events.AccountConnected = nil
		Test('Launch an account it holds', function()
			local Ok, Why = N:Launch(Helper, game.PlaceId)
			if not Ok then return false, Why end
			Until(function() return Events.AccountConnected end, 150)
			return Events.AccountConnected ~= nil, 'it did not connect again'
		end, 330)
		task.wait(5)
	end

	Test('Release', function() local Ok, Why = N:Release(Helper) return Ok, Why end, 30)

	if Ready then
		-- Its Roblox is closed the moment it is freed, so it may be gone before it can say so
		local Heard = Until(function() return Hive.Shared:Get('SelfTest.Released') end, 5)

		if Heard then Test('the helper heard Released', function() return Heard == Me, tostring(Heard) end)
		else Skip('Released', 'the helper was closed before it could tell') end

		Hive.Shared:Set('SelfTest.Released', nil)
	end

	if not Events.Relaunching then Skip('Relaunching', 'only fires when a launch fails') end
end

---------------------------------------------------------------- the end

local function End()
	Hive:ClearState('SelfTest')
	Hive:SetStats({ ['Self-test'] = 'done' })

	-- What Hive has that no test above used. Written down by itself, so a new function without a test shows up here.
	local Missing = {}
	local Inside = { Commands = 1, Connections = 1, PendingRequests = 1, Socket = 1, Jobs = 1, Shared = 1 }

	local function Look(Table, Before)
		for Name, Value in pairs(Table) do
			if (type(Value) == 'function' or type(Value) == 'table') and not Inside[Name] and not Tried[Before .. Name] and type(Name) == 'string' then Missing[#Missing + 1] = Before .. Name end
		end
	end

	if Options.Helper then Tried.Claimed = true Tried.Released = true end -- these fire on the helper

	Look(Hive, '') Look(Hive.Shared, 'Shared.') Look(Hive.Jobs, 'Jobs.')
	table.sort(Missing)

	if #Missing > 0 then Say('not tried: ' .. table.concat(Missing, ', ')) end

	Say(('Self-test over: %d ok, %d failed, %d skipped'):format(Passed, Failed, Skipped))

	if writefile then pcall(writefile, 'HiveSelfTest.txt', table.concat(Lines, '\n')) end

	for Try = 1, Options.Manager and 10 or 0 do
		local Called, Heard = pcall(Hive.TellManager, Hive, { SelfTest = 'over', Passed = Passed, Failed = Failed, Skipped = Skipped })

		if Called and Heard then break end

		task.wait(3)
	end

	Global._HIVE_SELFTEST = nil
	Global._HIVE_SELFTEST_RESULT = { Passed = Passed, Failed = Failed, Skipped = Skipped, Lines = Lines }
end

if Part == 'first' then
	Hive:SetStat('Self-test', 'running')

	for _, Each in ipairs({ Connection, Panel, Keeping, Looking, Memory, Work, Turns, Manager, CommandsTest, Alone, Together, Again }) do
		local Ok, Why = pcall(Each)

		if not Ok then Test('a part of the test stopped', function() return false, tostring(Why) end) end
	end

	if not Options.Teleport then
		Skip('commands rejoin, teleport and performance', 'Teleport is not turned on')
		return End()
	end

	-- A job it holds has to be there still after the rejoin
	Hive.Jobs:Clear('SelfTest rejoin')
	Hive.Jobs:Add('SelfTest rejoin', 'kept')
	Hive.Jobs:Take('SelfTest rejoin')
	Remember('rejoined')
	Hive.Commands.rejoin()
	task.wait(60)
	Test('command rejoin', function() return false, 'still in the same game after a minute' end)
	return End()
elseif Part == 'rejoined' then
	Test('command rejoin, and GetState after it', function() return true end)
	Test('Jobs:Mine after a rejoin', function()
		local Mine, Why = Jobs:Mine()
		for _, Job in ipairs(Mine) do if Job.Data == 'kept' then return Job:Done() end end
		return false, Why or { 'jobs', #Mine }
	end)
	Remember('teleported')
	Hive.Commands.teleport(tostring(game.PlaceId))
	task.wait(60)
	Test('command teleport', function() return false, 'still in the same game after a minute' end)
	return End()
else
	Test('command teleport', function() return true end)
	Test('command performance', function()
		Hive.Commands.performance('15')
		task.wait(0.5)
		local Shot, Why = Hive:Screenshot({ MaxSize = 128 })
		return Shot ~= nil, Why
	end, 60)
	return End()
end
