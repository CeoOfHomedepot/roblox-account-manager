-- Hive: connects this account to Account Control in Flam's Account Manager. The guide is behind "Documentation" there.
-- Written in what Luau and Lua 5.2 both know, so that the tests of the app can run it too.

if Hive then pcall(function() Hive:Stop() end) end -- of an earlier run in this game: only one may be connected

local GuiService = game:GetService('GuiService')

local function ShownError() return GuiService:GetErrorCode().Value end

local function CloseIfStuck()
    local IsPlaying = game:IsLoaded() and ShownError() < Enum.ConnectionError.DisconnectErrors.Value

    if not IsPlaying and not NoShutdown then game:Shutdown() end
end

-- A minute on the loading screen, or on an error: closed, so that Auto Relaunch can start it again
if not game:IsLoaded() then task.delay(60, CloseIfStuck) game.Loaded:Wait() end

-- What a script gets when an argument is not what it has to be, such as 'string expected on argument #1, got nil'
local function Expect(Kind, Value, Place)
    local Given = typeof(Value)

    if Given ~= Kind then error(Kind .. ' expected' .. (Place and ' on argument #' .. Place or '') .. ', got ' .. Given, 0) end
end

local function MustBe(Kind, Value, What)
    local Given = typeof(Value)

    if Given ~= Kind then error(('%s must be a %s, got %s'):format(What, Kind, Given), 0) end
end

-- Something scripts can listen to. Roblox's own event is behind it: each listener runs in a thread of its own, so it may
-- wait, and an error in one does not stop the others.
local Listenable = { __index = {
    Connect = function(self, Function)
        Expect('function', Function)

        return self.Bindable.Event:Connect(Function)
    end,

    Wait = function(self) return self.Bindable.Event:Wait() end,

    Fire = function(self, ...) self.Bindable:Fire(...) end,

    Disconnect = function(self) self.Bindable:Destroy() end, -- for good
} }

local function NewSignal() return setmetatable({ Bindable = Instance.new('BindableEvent') }, Listenable) end

-- Each script tool has its websockets in a place of its own
local OpenSocket = syn and syn.websocket and syn.websocket.connect

if not OpenSocket and Krnl then
    local Until = os.clock() + 10 -- it can put them there after the scripts have started

    while not Krnl.WebSocket and os.clock() < Until do task.wait(0.1) end

    OpenSocket = Krnl.WebSocket and Krnl.WebSocket.connect
end

if not OpenSocket and WebSocket then OpenSocket = WebSocket.connect end

if not OpenSocket then
    local Tool = identifyexecutor and identifyexecutor()
    local ShowBox = messagebox or function() end

    ShowBox(('Hive cannot run here: %s has no websockets, and without them it cannot reach Account Control.'):format(tostring(Tool or 'an unknown script tool')), "Flam's Account Manager", 0)

    return
end

local HttpService = game:GetService('HttpService')
local Players = game:GetService('Players')
local RunService = game:GetService('RunService')
local TeleportService = game:GetService('TeleportService')
local UserInputService = game:GetService('UserInputService')

local Hive = {
    Connected = NewSignal(),       -- (): connected to Account Control
    Disconnected = NewSignal(),    -- (): that connection ended, or Stop was called
    MessageReceived = NewSignal(), -- (Message): each message from Account Control, as text

    Commands = {},    -- the function of each command, by its name
    Connections = {}, -- what listens to the websocket there is now

    ShutdownTime = 45,              -- seconds from Roblox's disconnect screen until the game is closed
    ShutdownOnTeleportError = true, -- also when only a teleport failed
}

local Render, Unwanted, WhenStopped -- made further down

local function Draw(On) RunService:Set3dRenderingEnabled(On) end

while not Players.LocalPlayer do task.wait(0.1) end

task.wait(0.5)

local LocalPlayer = Players.LocalPlayer
local GameSettings = UserSettings():GetService('UserGameSettings')
local Volume = GameSettings.MasterVolume -- what unmute goes back to

local Listening = {} -- to the game itself: taken off when this script is run again, or each run would stay in memory
local LastHost        -- what Connect was last called with
local Resumes         -- a teleport disconnected Hive: when that teleport fails, it connects again

-- A teleport does not close the websocket by itself: the account would seem to be in both servers
Listening[1] = LocalPlayer.OnTeleport:Connect(function(Now)
    local States = Enum.TeleportState

    if Now == States.Failed and Resumes then
        Hive.Terminated, Resumes = nil, nil
        Hive:Connect(LastHost) -- it stays in this game
    elseif Now == States.Started and Hive.IsConnected then
        Hive:Stop()
        Resumes = true
    end
end)

do -- Hive
    local MaxMessage = 256 * 1024 -- Account Control ends a connection that sends more at once

    -- Sends a command to Account Control. The payload is a table of plain values: text, numbers, true or false.
    function Hive:Send(Name, Values)
        local Socket = self.Socket

        if not Socket then error('websocket is nil', 0) end
        if not self.IsConnected then error('websocket not connected', 0) end

        MustBe('string', Name, 'Command')

        if Values ~= nil then MustBe('table', Values, 'Payload') end

        local Text = HttpService:JSONEncode({ Name = Name, Payload = Values })

        if #Text > MaxMessage then error('the message is too large (at most 256 KB)', 0) end

        Socket:Send(Text)
    end

    -- These only pass on what they are given. SetPlaceId and SetJobId: where this account's own Auto Relaunch launches it.
    -- Echo: a text for every connected account, this one too
    for _, Name in ipairs({ 'SetPlaceId', 'SetJobId', 'Echo' }) do
        Hive[Name] = function(self, Value) self:Send(Name, { Content = Value }) end
    end

    -- Whether its Auto Relaunch is on
    function Hive:SetAutoRelaunch(On) self:Send('SetAutoRelaunch', { Content = tostring(On and true or false) }) end

    -- The values as one line, in the order they were given. A nil is left out
    local function Line(...)
        local Values, Texts = table.pack(...), {}

        for Index = 1, Values.n do
            if Values[Index] ~= nil then Texts[#Texts + 1] = tostring(Values[Index]) end
        end

        return table.concat(Texts, ' ')
    end

    -- A line in the Output tab
    function Hive:Log(...) self:Send('Log', { Content = Line(...) }) end

    function Hive:Warn(...) self:Send('Log', { Content = Line(...), Kind = 'Warning' }) end

    -- Cut between two characters: a message that is too long would end this account's connection
    function Hive.Shorten(Text, Most)
        if #Text <= Most then return Text end

        while Most > 0 and Text:byte(Most + 1) >= 128 and Text:byte(Most + 1) < 192 do Most = Most - 1 end

        return Text:sub(1, Most)
    end

    do -- Errors, for the Errors list in the Output tab
        local Waiting, Count = {}, 0 -- by text, for at most a second: a loop can fail thousands of times in it

        local function SendErrors()
            if Hive.Terminated then
                Waiting, Count = {}, 0 -- it may connect again later
                return
            end

            if not Hive.IsConnected then return task.delay(1, SendErrors) end

            local Errors = Waiting

            Waiting, Count = {}, 0

            for Text, Error in pairs(Errors) do
                pcall(Hive.Send, Hive, 'Error', { Text = Text, Trace = Error.Trace, Count = Error.Count })
            end
        end

        -- Shows an error in the list, for scripts that catch their own: Hive:ReportError(Why)
        function Hive:ReportError(Error, Trace)
            local Text = self.Shorten(tostring(Error), 500)
            local Known = Waiting[Text]

            if Known then
                Known.Count = Known.Count + 1
            elseif Count < 20 then
                Waiting[Text] = { Count = 1, Trace = Trace and self.Shorten(tostring(Trace), 2000) or nil }
                Count = Count + 1

                if Count == 1 then task.delay(1, SendErrors) end
            end
        end

        -- An error that Hive caught for a script. It can go through more than one script on its way, as with
        -- assert(Hive:Load('Farm')), which may put something in front of it: it still happened once. A script that is started begins with StartsAnew.
        local Told = setmetatable({}, { __mode = 'k' }) -- the last one of each thread

        function Hive.StartsAnew() Told[coroutine.running()] = nil end

        function Hive:ScriptFailed(Error)
            local Thread, Text = coroutine.running(), tostring(Error)

            if Told[Thread] and Text:sub(-#Told[Thread]) == Told[Thread] then return end

            Told[Thread] = Text
            self:ReportError(Text)
        end

        -- What no script caught. An error in one of the game's own scripts comes with that script, and is not ours to show.
        pcall(function()
            Listening[#Listening + 1] = game:GetService('ScriptContext').Error:Connect(function(Message, Trace, Script)
                if Script == nil and not Hive.Terminated then Hive:ReportError(Message, Trace) end
            end)
        end)
    end

    local Kinds = {} -- of the controls this script made, by name: what OnChanged has to make of the text it gets

    -- The size or margins of a control as Account Control reads them, '120,30'
    local function Joined(List, Count, Place)
        if List == nil then return nil end

        if typeof(List) ~= 'table' or #List ~= Count then
            error(('table with %d arguments expected on argument #%d, got %s'):format(Count, Place, typeof(List)), 0)
        end

        return table.concat(List, ',')
    end

    -- Makes one of the older controls. What is in Extra goes along as it is.
    function Hive:CreateElement(Kind, Name, Text, Size, Margins, Extra)
        Expect('string', Name, 1)
        Expect('string', Text, 2)

        if Name:find('%W') then error('argument #1 cannot contain whitespace', 0) end

        local Control = { Size = Joined(Size, 2, 3), Margin = Joined(Margins, 4, 4), Content = Text, Name = Name }

        if Extra then
            for Key, Value in pairs(Extra) do Control[Key] = Value end
        end

        Kinds[Name] = Kind
        self:Send(Kind, Control)
    end

    for _, Kind in ipairs({ 'CreateButton', 'CreateTextBox', 'CreateLabel' }) do
        Hive[Kind] = function(self, ...) self:CreateElement(Kind, ...) end
    end

    -- Older versions of the app make nothing when one of the two is missing, so both are always sent
    function Hive:CreateNumeric(Name, Number, Digits, Step, Size, Margins)
        self:CreateElement('CreateNumeric', Name, tostring(Number), Size, Margins, { Increment = Step or 1, DecimalPlaces = Digits or 0 })
    end

    -- What is made after this starts a new row
    function Hive:NewLine() self:Send('NewLine') end

    -- What a control holds, as text; empty when there is none. The answer does not say of which control it is, so ask for one at a time
    function Hive:GetText(Name) return self:WaitForMessage('ElementText:', 'GetText', { Name = Name }) end

    -- A control's name goes into messages and commands, so it is kept to letters and digits
    local function PanelName(Name)
        Expect('string', Name, 1)
        assert(Name ~= '' and Name:find'%W' == nil, 'argument #1 may only have letters and digits')

        return Name
    end

    local function CreateNew(Kind, Name, Payload)
        Payload.Kind, Payload.Name = Kind, PanelName(Name)
        Kinds[Name] = Kind

        Hive:Send('Panel.Create', Payload)
    end

    -- A switch. Its value is true or false.
    function Hive:CreateToggle(Name, Text, On)
        CreateNew('CreateToggle', Name, { Text = tostring(Text or Name), Value = tostring(On == true) })
    end

    -- A list to choose from. Its value is the chosen text, at first Selected or else the first option.
    function Hive:CreateDropdown(Name, Text, Options, Selected)
        Expect('table', Options, 3)

        CreateNew('CreateDropdown', Name, { Text = tostring(Text or Name), Options = HttpService:JSONEncode(Options), Value = Selected ~= nil and tostring(Selected) or nil })
    end

    -- A slider for a number. Its value is that number.
    function Hive:CreateSlider(Name, Text, Minimum, Maximum, Value, Step)
        CreateNew('CreateSlider', Name, { Text = tostring(Text or Name), Minimum = Minimum or 0, Maximum = Maximum or 100, Value = tostring(Value or Minimum or 0), Step = Step or 1 })
    end

    -- A bar from 0 (empty) to 1 (full)
    function Hive:CreateProgress(Name, Text, Value)
        CreateNew('CreateProgress', Name, { Text = tostring(Text or Name), Value = tostring(Value or 0) })
    end

    -- Changes what a control of this account's script says, its value, or what a list has to choose from. Only the newest
    -- of many quick changes is shown.
    function Hive:SetText(Name, Text)
        self:Send('Panel.Set', { Name = PanelName(Name), Text = tostring(Text) })
    end

    function Hive:SetValue(Name, Value)
        self:Send('Panel.Set', { Name = PanelName(Name), Value = tostring(Value) })
    end

    function Hive:SetOptions(Name, Options)
        self:Send('Panel.Set', { Name = PanelName(Name), Options = HttpService:JSONEncode(Options) })
    end

    -- What OnChanged and OnButtonClick do for it goes too, or a script that keeps making new ones would hold on to them all
    function Hive:RemoveElement(Name)
        self:Send('Panel.Remove', { Name = PanelName(Name) })

        Kinds[Name] = nil
        self:RemoveCommand('ElementChanged:' .. Name)
        self:RemoveCommand('ButtonClicked:' .. Name)
    end

    -- The value a control has now: true or false for a toggle, a number for a slider or progress bar, otherwise text.
    -- nil and why not when there is none.
    function Hive:GetValue(Name)
        local Answer = self:Request('Panel.Get', { Name = PanelName(Name) })

        return Answer.Value, Answer.Error
    end

    -- How long this account may go without a sign of life before Auto Relaunch starts it again
    function Hive:SetRelaunch(Seconds) self:Send('SetRelaunch', { Seconds = Seconds }) end

    -- Whether the performance command stopped the game from being drawn (Off), and the screenshots being taken (it stays
    -- drawn meanwhile). Kept outside Hive, as the game stays that way when this script is run again.
    Render = getgenv()._HIVE_RENDER or { Off = false, Captures = {} }
    getgenv()._HIVE_RENDER = Render

    -- The performance command stops the game from being drawn while its window is not in front. This has it drawn for a
    -- picture, and returns what ends that again.
    local function Drawn()
        local Capture = {}

        local function Finish()
            if not Render.Captures[Capture] then return end

            Render.Captures[Capture] = nil

            if Render.Off and next(Render.Captures) == nil then Draw(false) end
        end

        Render.Captures[Capture] = true
        task.delay(50, Finish) -- in case the thread that called this is cancelled meanwhile

        if Render.Off then
            Draw(true)
            task.wait(0.5)
        end

        return Finish
    end

    -- Tells the user something: in their Discord channel and as a Windows notification, whichever they have set up.
    -- Options may hold Screenshot = true (Discord only). Returns true, or false and why it was not shown. The last result is
    -- a table with Discord, Windows and Screenshot: which of them it was.
    function Hive:Notify(Text, Options)
        Text = Hive.Shorten(tostring(Text), 4000) -- only the first 500 characters are shown

        local Picture = Options and Options.Screenshot == true
        local Finish = Picture and Drawn()
        local Answer = self:Request('Notify', { Text = Text, Screenshot = tostring(Picture) }, 45)

        if Finish then Finish() end

        return Answer.Ok, Answer.Error, { Discord = Answer.Discord == true, Windows = Answer.Windows == true, Screenshot = Answer.Screenshot == true, ScreenshotError = Answer.ScreenshotError }
    end

    -- Takes a picture of this account's own Roblox window. Returns { Data, MediaType, Width, Height }, where Data is the
    -- picture as base64 text, or nil and why not. Options may hold MaxSize (longest side, 1280 by default),
    -- Format ('jpeg' or 'png') and Quality (1 to 100, jpeg only).
    function Hive:Screenshot(Options)
        Options = Options or {}

        MustBe('table', Options, 'Options')

        local Finish = Drawn()
        local Answer = self:Request('Screenshot', { MaxSize = Options.MaxSize, Format = Options.Format, Quality = Options.Quality }, 45)

        Finish()

        if not Answer.Ok then return nil, Answer.Error end

        return { Data = Answer.Data, MediaType = Answer.MediaType, Width = Answer.Width, Height = Answer.Height }
    end

    -- Working with other accounts. An account needs "Can use other accounts" or "Other accounts can use it"
    -- turned on in Account Control; without it every call below fails with a message saying so.

    Hive.AccountMessage = NewSignal()      -- (From, Content): another account sent this one a message
    Hive.Claimed = NewSignal()             -- (By): another account locked this one for itself
    Hive.Released = NewSignal()            -- (By, Reason): this account is free again
    Hive.LockLost = NewSignal()            -- (Account, Reason): an account this one held was taken away
                                             --   (Reason 'it never joined': launched, but it did not connect in time)
    Hive.AccountConnected = NewSignal()    -- (Account, JobId): an account this one holds is in a game and connected
    Hive.AccountDisconnected = NewSignal() -- (Account): an account this one holds went away
    Hive.Queued = NewSignal()              -- (Position, For, Ticket): a Claim or Summon with Wait joined the line
    Hive.AccountReady = NewSignal()        -- (Account, Ready): an account this one holds called Hive:SetReady
    Hive.Relaunching = NewSignal()         -- (Account, Reason, RetriesLeft): a launch failed or the account never joined,
                                             --   and it is being launched again

    -- The accounts this one holds that have said they are ready (Hive:SetReady). Kept up to date from the events.
    Hive.ReadyAccounts = {}

    Hive.RequestTimeout = 15

    local Began = os.clock()
    local Held = {} -- the accounts this one holds and a script here uses, by name in lower case
    -- The scripts waiting for an answer, by request id. False: the script was stopped, but its answer can still come
    local Pending, LastRequest = {}, 0

    -- Request ids start with something of this script's own, so an answer meant for an earlier run of it (before a
    -- teleport, say) can never be taken for the answer to one of this run's requests
    local Session = HttpService:GenerateGUID(false):sub(1, 8)

    Hive.PendingRequests = Pending

    -- Sends a command and waits for Account Control's answer. Returns the answer (a table with Ok and maybe Error).
    function Hive:Request(Command, Payload, Timeout)
        Payload = Payload or {}

        -- Account Control reads every value as text. A table (or anything else that is not plain) would make it drop the
        -- whole request without a word, so say so here instead of waiting for an answer that never comes.
        for Key, Value in pairs(Payload) do
            local Kind = typeof(Value)

            if Kind ~= 'string' and Kind ~= 'number' and Kind ~= 'boolean' then
                return { Ok = false, Error = ('%s must be text or a number, got %s'):format(tostring(Key), Kind) }
            end
        end

        LastRequest = LastRequest + 1

        local Id, Thread = Session .. '-' .. LastRequest, coroutine.running()

        -- What the team is asked is marked: on a PC that is part of another PC's team, only these may be answered from there
        if Command:sub(1, 5) == 'Hive.' then Id = 'T' .. Id end

        Payload.Id = Id

        Pending[Id] = Thread

        local Sent, Error = pcall(self.Send, self, Command, Payload)

        if not Sent then
            Pending[Id] = nil

            return { Ok = false, Error = tostring(Error) }
        end

        Timeout = Timeout or self.RequestTimeout

        local Timer

        if Timeout ~= math.huge then -- math.huge: a request that waits in line is answered whenever its turn comes
            Timer = task.delay(Timeout, function()
                -- Not Thread itself: when the waiting script is stopped this timer stays, for up to an hour at a Barrier, and
                -- would keep everything that script had in memory with it
                local Waiting = Pending[Id]

                if Waiting and coroutine.status(Waiting) == 'dead' then
                    Pending[Id] = false
                elseif Waiting then
                    Pending[Id] = nil

                    pcall(task.spawn, Waiting, { Ok = false, TimedOut = true, Error = 'Account Control did not answer in time' })
                end
            end)
        end

        local Answer = coroutine.yield()

        -- Answered in time: the timer would otherwise stay, with this thread, for as long as the time limit (up to 10 minutes)
        if Timer and not (Answer and Answer.TimedOut) then pcall(task.cancel, Timer) end

        return Answer
    end

    -- Whatever is still waiting for an answer when the connection drops will never get one: Account Control takes a
    -- disconnected account out of the line. So every waiting script gets nil and this reason instead of hanging.
    Hive.Disconnected:Connect(function()
        for Id, Thread in pairs(table.clone(Pending)) do -- a copy: a script that goes on may ask for the next thing at once
            if Pending[Id] == Thread then
                Pending[Id] = nil

                -- pcall: a script that was stopped while it waited cannot be resumed, and that must not keep the others waiting
                if Thread then pcall(task.spawn, Thread, { Ok = false, Error = 'Disconnected from Account Control' }) end
            end
        end
    end)

    -- After a reconnect Account Control has forgotten that this account said it was ready, so say it again
    Hive.Connected:Connect(function()
        if Hive.SaidReady then
            pcall(function() Hive:Send('Hive.Ready', { Ready = 'true' }) end)
        end
    end)

    -- Sends a message to one account by name: text, or a table. The other account gets it from Hive.AccountMessage.
    function Hive:SendTo(Account, Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return false, Problem end

        Payload.To = Account

        local Answer = self:Request('Hive.Send', Payload)

        return Answer.Ok, Answer.Error
    end

    -- Sends a message to every other connected account that works with others. Returns how many got it.
    function Hive:Broadcast(Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return 0, Problem end

        Payload.To = '*'

        local Answer = self:Request('Hive.Send', Payload)

        return Answer.Delivered or 0, Answer.Error
    end

    -- The accounts that work together: a list of { Name, UserId, Group, Alias, Description, Online, Ready, Joining,
    -- JobId, Shared, CanUseOthers, LockedBy, HeldSeconds, SecondsLeft (-1: no limit), Mine, Free, Self }.
    function Hive:GetAccounts()
        local Answer = self:Request('Hive.Accounts')

        for _, Each in ipairs(Answer.Accounts or {}) do
            if not Each.Mine then
                Held[Each.Name:lower()] = nil
            elseif (tonumber(Each.HeldSeconds) or 0) > os.clock() - Began then
                Held[Each.Name:lower()] = true -- since before a teleport
            end
        end

        return Answer.Accounts or {}, Answer.Error
    end

    -- What to look for, as the payload of a request. Who is a username, or a table with any of Username, Group,
    -- Alias, Description, Match (any of those four), All, Online, Seconds, Wait and Retries.
    local function Wanted(Who, Options)
        if typeof(Who) == 'table' then Who, Options = nil, Who end

        Options = Options or {}

        return {
            Account = Who or Options.Username,
            Group = Options.Group,
            Alias = Options.Alias,
            Description = Options.Description,
            Match = Options.Match,
            All = Options.All and 'true' or nil,
            Online = Options.Online ~= nil and tostring(Options.Online) or nil,
            Seconds = Options.Seconds and tostring(Options.Seconds) or nil,
            Wait = Options.Wait and (Options.Wait == math.huge and 'true' or tostring(Options.Wait)) or nil,
            Retries = Options.Retries and tostring(Options.Retries) or nil,
            Follow = Options.Follow and 'true' or nil
        }
    end

    -- How long a launch may take before this script stops waiting for the answer: each extra try adds its own time
    local function LaunchTime(Retries)
        return 180 + 120 * math.clamp(tonumber(Retries) or 0, 0, 5)
    end

    -- An account can come for a script that was stopped while it waited: it is freed again, which closes its Roblox. So not
    -- when another script here has it, or asks for it: claiming it again only renews what this account holds.
    local Asked = {} -- the names that Claim and Summon ask for right now, by payload

    function Unwanted(Account)
        local Name = Account:lower()

        local function IsAsked()
            for _, Each in pairs(Asked) do if Each == Name then return true end end
        end

        task.spawn(function()
            local Deadline = os.clock() + 600

            while not Hive.Terminated and os.clock() < Deadline do
                if not IsAsked() and (Held[Name] or pcall(Hive.Send, Hive, 'Hive.Release', { Account = Account })) then return end

                task.wait(0.5) -- also when it could not be sent: the lock outlives a short disconnect
            end
        end)
    end

    Hive.LockLost:Connect(function(Account) Held[Account:lower()] = nil end)
    Hive.Connected:Connect(function() if next(Held) then Hive:GetAccounts() end end) -- a lock that ended meanwhile was not told

    -- Calls the function when the script that waits here is stopped meanwhile: nobody would take the answer. Returns what ends the watch.
    function WhenStopped(Function)
        local Thread, Done = coroutine.running(), false

        task.delay(0.5, function()
            while not Done do
                if coroutine.status(Thread) == 'dead' then return Function() end

                task.wait(0.5)
            end
        end)

        return function() Done = true end
    end

    -- A Claim or Summon, which may wait in line: a script that was stopped leaves the line, or its account would be locked for nobody
    local function InLine(Command, Payload, Usual)
        local Finish = WhenStopped(function()
            Asked[Payload] = nil

            if not Pending[Payload.Id] then return end -- answered already

            Pending[Payload.Id] = false
            pcall(Hive.Send, Hive, 'Hive.Leave', { Ticket = Payload.Id })
        end)

        Asked[Payload] = Payload.Account and tostring(Payload.Account):lower()

        local Answer = Hive:Request(Command, Payload, Payload.Wait and math.huge or Usual) -- in line there is no limit

        Finish()

        if Answer.Ok and Answer.Account then Held[Answer.Account:lower()] = true end

        Asked[Payload] = nil

        return Answer
    end

    -- Locks a free shared account for this one and returns its name, or nil and why not.
    --   Hive:Claim()                          any free shared account
    --   Hive:Claim('Name')                    that account
    --   Hive:Claim({ Group = 'Farmers' })     one whose group, alias or description fits; Match = 'text' looks in all
    --                                          of them and the username. It fits when one of the things asked for fits,
    --                                          or with All = true only when every one does.
    -- Online = false only takes one that is not in a game, true only one that is. Seconds frees it by itself after
    -- that long (claim it again by name to renew).
    --
    -- Wait = true: when every account that fits is in use, wait in line (first come, first served) until one is freed
    -- and locked for this account. The call does not return until then. Wait = 30 gives up after 30 seconds.
    -- Hive.Queued fires when it joins the line; Hive:LeaveQueue() from another thread makes it return nil.
    function Hive:Claim(Who, Options)
        local Payload = Wanted(Who, Options)
        local Answer = InLine('Hive.Claim', Payload)

        if Answer.Ok then return Answer.Account end

        return nil, Answer.Error
    end

    -- Finds a free shared account the same way as Claim, locks it and launches it into a place (this account's own
    -- place and server by default), in one step. One that is not in a game is taken first. Returns its name, or nil
    -- and why not; if it cannot be launched it is freed again. Hive.AccountConnected fires once it is in the game.
    -- Options (or Who as a table) may hold Wait, as for Claim, and Retries: how many more times (0 to 5) the launch is
    -- tried when it fails or the account never joins. Without Retries the number set in Account Control is used.
    -- Follow = true joins this account through its profile instead, for games that cannot be joined by place and server
    -- (PlaceId and JobId are then not used). It fails with the reason when this account's joins are off.
    function Hive:Summon(Who, PlaceId, JobId, Options)
        local Payload = Wanted(Who, Options)

        if not PlaceId then PlaceId, JobId = game.PlaceId, JobId or game.JobId end

        Payload.PlaceId, Payload.JobId = tostring(PlaceId), JobId

        local Answer = InLine('Hive.Summon', Payload, LaunchTime(Payload.Retries))

        if Answer.Ok then return Answer.Account end

        return nil, Answer.Error
    end

    -- Stops waiting in line: every waiting Claim and Summon of this account returns nil, 'You left the line.'
    -- With a ticket (from Hive.Queued) only that one. Returns how many left.
    function Hive:LeaveQueue(Ticket)
        local Answer = self:Request('Hive.Leave', { Ticket = Ticket })

        return Answer.Left or 0, Answer.Error
    end

    -- The line, oldest first: a list of { Position, Owner, For, Launch, Mine, Ticket, WaitedSeconds }.
    function Hive:GetQueue()
        local Answer = self:Request('Hive.Queue')

        return Answer.Waiting or {}, Answer.Error
    end

    -- Frees an account this one holds, or all of them with no name. A freed account's Roblox is closed.
    function Hive:Release(Account)
        local Answer = self:Request('Hive.Release', { Account = Account })

        if Account then self.ReadyAccounts[Account] = nil else table.clear(self.ReadyAccounts) end

        if Answer.Ok then
            for Name in pairs(table.clone(Held)) do
                if not Account or Name == tostring(Account):lower() then Held[Name] = nil end
            end
        end

        return Answer.Ok, Answer.Error
    end

    -- Launches an account this one holds into a place (this one's own place and server by default).
    -- Waits until Roblox has been started; Hive.AccountConnected fires once it is in the game.
    -- Retries: how many more times (0 to 5) it is tried when it fails or the account never joins.
    function Hive:Launch(Account, PlaceId, JobId, Retries)
        if not PlaceId then PlaceId, JobId = game.PlaceId, JobId or game.JobId end

        local Answer = self:Request('Hive.Launch', { Account = Account, PlaceId = tostring(PlaceId), JobId = JobId, Retries = Retries and tostring(Retries) or nil }, LaunchTime(Retries))

        if Answer.Ok then Held[tostring(Account):lower()] = true end

        return Answer.Ok, Answer.Error
    end

    -- For the account that is being used: tells whoever holds it that its script is set up and ready to work
    -- (or with false, that it is not any more). The holder gets Hive.AccountReady, and Hive:WaitUntilReady returns.
    function Hive:SetReady(Ready)
        self.SaidReady = Ready ~= false -- remembered, so it can be said again after a reconnect

        local Answer = self:Request('Hive.Ready', { Ready = Ready == false and 'false' or 'true' })

        return Answer.Ok, Answer.Error
    end

    -- Waits until an account this one holds has said it is ready, for at most Seconds (120 by default).
    -- Returns true, or false and why not: it was taken away, it is not yours, or the time ran out.
    function Hive:WaitUntilReady(Account, Seconds)
        local Deadline = os.clock() + (Seconds or 120)
        local Lost

        local Watching = self.LockLost:Connect(function(Name, Reason)
            if Name == Account then Lost = Reason or 'it was taken away' end
        end)

        -- It may have said so before this script started listening, so ask once
        local Accounts, Error = self:GetAccounts()
        local Mine = false

        for _, Each in ipairs(Accounts) do
            if Each.Name == Account then
                Mine = Each.Mine

                -- Also when it is not: it can have gone away while this account was not connected
                if Each.Mine then self.ReadyAccounts[Account] = Each.Ready and true or nil end
            end
        end

        if not Mine then
            Watching:Disconnect()

            return false, Error or ('You do not hold ' .. tostring(Account))
        end

        while not self.ReadyAccounts[Account] and not Lost and os.clock() < Deadline do
            task.wait(0.25)
        end

        Watching:Disconnect()

        if self.ReadyAccounts[Account] then return true end

        return false, Lost or (tostring(Account) .. ' did not say it was ready in time')
    end

    -- Closes the Roblox of an account this one holds. It stays locked until it is released.
    function Hive:Close(Account)
        local Answer = self:Request('Hive.Close', { Account = Account })

        return Answer.Ok, Answer.Error
    end

    -- Waits for a message that starts with Header, however long that takes, and returns what comes after it. With Message
    -- that command is sent first.
    function Hive:WaitForMessage(Header, Command, Payload)
        local Waiting = coroutine.running()
        local Listening, Ending

        local function Leave()
            Waiting = nil
            Listening:Disconnect()

            if Ending then Ending:Disconnect() end
        end

        -- The script goes on with this, unless it was stopped meanwhile
        local function GoOn(Rest)
            local Thread = Waiting

            Leave()

            if Thread then pcall(task.spawn, Thread, Rest) end
        end

        Listening = self.MessageReceived:Connect(function(Text)
            if Waiting and coroutine.status(Waiting) == 'dead' then Leave() end -- the script was stopped while it waited

            if Waiting and Text:sub(1, #Header) == Header then GoOn(Text:sub(#Header + 1)) end
        end)

        if not Command then return coroutine.yield() end

        -- An answer only comes on the connection that asked: when that ends the script goes on with nil
        Ending = self.Disconnected:Connect(function() GoOn(nil) end)

        -- Once this thread waits, or a quick answer would be missed
        task.defer(function()
            local Sent, Problem = pcall(self.Send, self, Command, Payload)

            if Sent or not Waiting then return end

            GoOn(nil) -- no answer can come: it would wait for ever
            error(Problem, 0)
        end)

        return coroutine.yield()
    end

    local Run = 0        -- goes up with each Connect and Stop, which end what an earlier Connect was doing
    local EndConnection  -- ends the connection there is now, nil without one

    -- One connection, from beginning to end. Returns how many seconds it lasted, 0 when there was none.
    local function Hold(Url, IsWanted)
        local Opened, Socket = pcall(OpenSocket, Url)

        if not Opened or not Socket then return 0 end

        if not IsWanted() then -- stopped while it was connecting
            pcall(function() Socket:Close() end)

            return 0
        end

        local Since, Lasted = os.clock(), nil

        -- Can be told more than once: closing the socket can say that it closed
        local function End(Close, Forget)
            if Lasted then return end

            Lasted = os.clock() - Since
            EndConnection = nil

            for _, Listening in ipairs(Hive.Connections) do pcall(function() Listening:Disconnect() end) end

            table.clear(Hive.Connections)

            Hive.IsConnected = false

            if Forget then Hive.Socket = nil end

            Hive.Disconnected:Fire()

            if Close then pcall(function() Socket:Close() end) end
        end

        EndConnection = End
        Hive.Socket = Socket
        Hive.Connections = {
            Socket.OnMessage:Connect(function(Message) Hive.MessageReceived:Fire(Message) end),
            Socket.OnClose:Connect(function() End() end)
        }
        Hive.IsConnected = true
        Hive.Connected:Fire()

        -- The first one tells Account Control that this script listens. When they stop it takes the account for frozen.
        while not Lasted do
            if pcall(Hive.Send, Hive, 'ping') then task.wait(1) else End(true, true) end -- it closed without a word
        end

        return Lasted
    end

    -- Connects to Account Control, and again whenever the connection ends. Only returns once Stop is called, or this is called again.
    function Hive:Connect(Address, Anew)
        if not Anew and self.IsConnected then
            return 'Ignoring connection request, Hive is already connected'
        elseif self.Terminated then
            return
        end

        LastHost = Address
        Run = Run + 1

        local Mine = Run
        local Url = ('ws://%s/Hive?name=%s&id=%s&jobId=%s'):format(Address or RAM_HiveHost or 'localhost:5242', LocalPlayer.Name, tostring(LocalPlayer.UserId), game.JobId)

        if RAM_HiveKey then Url = Url .. '&key=' .. HttpService:UrlEncode(RAM_HiveKey) end
        if RAM_HiveBuild then Url = Url .. '&build=' .. HttpService:UrlEncode(RAM_HiveBuild) end
        if RAM_HiveUpdates then Url = Url .. '&updates=1' end

        if EndConnection then EndConnection(true) end

        local function IsWanted() return Mine == Run and not self.Terminated end

        while IsWanted() do
            -- Over in a moment: Account Control is away or refused it (an old key, or the account is not in the list)
            if Hold(Url, IsWanted) < 5 and IsWanted() then task.wait(12) end
        end
    end

    -- Disconnects, and does not connect again
    function Hive:Stop()
        Run = Run + 1
        self.Terminated, Resumes = true, nil

        if self.AntiAfkConnection then
            self.AntiAfkConnection:Disconnect()
            self.AntiAfkConnection = nil
        end

        if EndConnection then return EndConnection(true) end

        self.IsConnected = false
        self.Disconnected:Fire() -- a script may still wait for an answer
    end

    -- The function that runs when a command with this name comes in. It gets the text after the name.
    function Hive:AddCommand(Name, Run) self.Commands[Name] = Run end

    function Hive:RemoveCommand(Name) self.Commands[Name] = nil end

    -- Calls the function when the user clicks that button
    function Hive:OnButtonClick(Name, Function) self:AddCommand('ButtonClicked:' .. Name, Function) end

    -- Calls the function with the new value when the user changes a control (not when a script does)
    function Hive:OnChanged(Name, Callback)
        Expect('function', Callback, 2)

        self:AddCommand('ElementChanged:' .. Name, function(Text)
            local Kind = Kinds[Name]

            if Kind == 'CreateToggle' then Callback(Text == 'true')
            elseif Kind == 'CreateSlider' then Callback(tonumber(Text))
            else Callback(Text) end
        end)
    end

    local Click = 'ButtonClicked:'

    -- The command a message is for, and what it gets. A message of one word: the command gets its own name
    local function CommandOf(Text)
        local Space = Text:sub(1, #Click) ~= Click and Text:find(' ', 1, true) -- the name of a button may have spaces, and is never cut

        if not Space then return Hive.Commands[Text], Text end

        local Name = Text:sub(1, Space - 1)

        return Hive.Commands[Name] or Hive.Commands[Name:lower()], Text:sub(Space + 1)
    end

    local function Obey(Text)
        local Command, Rest = CommandOf(Text)

        if not Command then return end

        Hive.StartsAnew()

        local Worked, Problem = pcall(Command, Rest)

        if not Worked then Hive:ScriptFailed(Problem) end
    end

    Hive.MessageReceived:Connect(Obey)
end

do -- The commands that are always there
    -- The user changed a control with spaces in its name: without this, nobody could tell where the name ends
    Hive:AddCommand('hive:changed', function(Message)
        local Changed = HttpService:JSONDecode(Message)
        local Command = Hive.Commands['ElementChanged:' .. Changed.Name]

        if Command then Command(Changed.Value) end
    end)

    -- These (and hive:antiafk below) only ever come from Account Control itself; other accounts cannot send them
    local Pending = Hive.PendingRequests

    Hive:AddCommand('hive:reply', function(Message)
        local Answer = HttpService:JSONDecode(Message)

        if not Answer.Id then return end

        local Thread = Pending[Answer.Id]
        local Stopped = Thread == false or Thread and coroutine.status(Thread) == 'dead'

        Pending[Answer.Id] = nil

        -- A lock for a script that was stopped, or gave up, while it waited for it: the next in line can have it (a job has a Turn too)
        if Answer.Turn and not Answer.Job and (Stopped or not Thread) then
            return Hive:Send('Hive.Lock.Free', { Turn = Answer.Turn })
        end

        -- An account from Claim or Summon only when the script was stopped: one that gave up may still use it
        if Stopped and Answer.Ok and Answer.Account then return Unwanted(Answer.Account) end

        -- A job for a script that was stopped while it waited for one: another account can do it
        if Stopped and Answer.Token then return Hive:Send('Hive.Jobs.Cancel', { Token = Answer.Token }) end

        if Thread then pcall(task.spawn, Thread, Answer) end
    end)

    Hive:AddCommand('hive:message', function(Message)
        local Sent = HttpService:JSONDecode(Message)

        Hive.AccountMessage:Fire(Sent.From, Sent.Content)
    end)

    Hive:AddCommand('hive:event', function(Message)
        local Event = HttpService:JSONDecode(Message)

        if Event.Event == 'Claimed' then Hive.Claimed:Fire(Event.By)
        elseif Event.Event == 'Released' then
            Hive.SaidReady = nil -- ready was for the account that held this one; the next one is told afresh
            Hive.Released:Fire(Event.By, Event.Reason)
        elseif Event.Event == 'LockLost' then
            Hive.ReadyAccounts[Event.Account] = nil
            Hive.LockLost:Fire(Event.Account, Event.Reason)
        elseif Event.Event == 'AccountConnected' then Hive.AccountConnected:Fire(Event.Account, Event.JobId)
        elseif Event.Event == 'AccountDisconnected' then
            Hive.ReadyAccounts[Event.Account] = nil -- it says so again once its script is set up again
            Hive.AccountDisconnected:Fire(Event.Account)
        elseif Event.Event == 'AccountReady' then
            Hive.ReadyAccounts[Event.Account] = Event.Ready and true or nil
            Hive.AccountReady:Fire(Event.Account, Event.Ready)
        elseif Event.Event == 'Relaunching' then Hive.Relaunching:Fire(Event.Account, Event.Reason, Event.RetriesLeft)
        elseif Event.Event == 'Queued' then Hive.Queued:Fire(Event.Position, Event.For, Event.Ticket) end
    end)

    -- Anti-AFK (Settings page in the manager): keeps this account from being kicked after 20 idle minutes, from inside the
    -- game, so its window never has to be touched. The manager only treats the account as covered once this answers.
    Hive:AddCommand('hive:antiafk', function(Message)
        if Hive.AntiAfkConnection then
            Hive.AntiAfkConnection:Disconnect()
            Hive.AntiAfkConnection = nil
        end

        local On = Message == 'on'

        if On then
            local VirtualUser = game:GetService'VirtualUser'

            Hive.AntiAfkConnection = LocalPlayer.Idled:Connect(function()
                pcall(function()
                    VirtualUser:CaptureController()
                    VirtualUser:ClickButton2(Vector2.new())
                end)
            end)
        end

        Hive:Send('AntiAfk', { Content = On and 'on' or 'off' })
    end)

    -- What print and warn are for the scripts that run here. Without a connection the line is lost and the script goes on
    local function Printing(Name)
        local function Print(...) pcall(Hive[Name], Hive, ...) end

        return newcclosure and newcclosure(Print) or Print
    end

    local Print, Warn = Printing('Log'), Printing('Warn')

    -- The code as a function, or nil and what is wrong with it
    local function Compile(Code, Name)
        local Function, Error = loadstring(Code, Name)

        if not Function then return nil, Error end

        local Environment = getfenv(Function)

        Environment.Player, Environment.print, Environment.warn = LocalPlayer, Print, Warn

        return Function
    end

    Hive:AddCommand('execute', function(Code)
        Hive.StartsAnew()

        local Script, Problem = Compile(Code, '=Executor') -- the tab it was typed in: errors then say that and the line
        local Worked = false

        if Script then Worked, Problem = pcall(Script) end

        if not Worked then Hive:ScriptFailed(Problem) end
    end)

    -- Runs a script that is saved in the Executor tab, always its newest version, with whatever comes after the name as its ...
    -- Returns true and what the script returned, or false and why.
    function Hive:Load(Name, ...)
        Expect('string', Name, 1)

        local Answer = self:Request('Script.Get', { Name = Name })

        if not Answer.Ok then return false, Answer.Error end

        local Function, Error = Compile(Answer.Code, '=' .. Name) -- errors then say its name and the line

        self.StartsAnew()

        if not Function then
            self:ScriptFailed(Error)

            return false, Error
        end

        local Results = table.pack(pcall(Function, ...))

        if not Results[1] then self:ScriptFailed(Results[2]) end

        return table.unpack(Results, 1, Results.n)
    end

    -- The names of the scripts that are saved in the Executor tab, or nil and why not
    function Hive:GetScripts()
        local Answer = self:Request('Script.List')

        return Answer.Scripts, Answer.Error
    end

    local Commands = Hive.Commands

    function Commands.teleport(Where)
        local Place, Server = tostring(Where):match('^%s*(%d+)%s*(.-)%s*$')

        if not Place then error('teleport needs a place id, and after it a job id if you want', 0) end

        Place = tonumber(Place)

        if Server ~= '' then TeleportService:TeleportToPlaceInstance(Place, Server) else TeleportService:Teleport(Place) end
    end

    function Commands.rejoin() TeleportService:TeleportToPlaceInstance(game.PlaceId, game.JobId) end

    function Commands.mute()
        local Now = GameSettings.MasterVolume

        if Now > 0.01 then Volume = Now end -- not when it is muted already

        GameSettings.MasterVolume = 0
    end

    function Commands.unmute() GameSettings.MasterVolume = Volume end

    local function SaveWhileAway()
        -- Not every script tool can do these two; the rest works without them
        local HasSettings, Rendering = pcall(function() return settings().Rendering end)
        local Quality, IsSaving

        local function SetQuality(Level)
            if HasSettings and Rendering and Level then pcall(function() Rendering.QualityLevel = Level end) end
        end

        local function SetCap(Fps)
            if setfpscap then pcall(setfpscap, Fps) end
        end

        local function Save()
            if HasSettings and Rendering and not IsSaving then pcall(function() Quality = Rendering.QualityLevel end) end

            IsSaving, Render.Off = true, true

            -- While a screenshot is being taken the game stays drawn: the last one to finish turns it off
            if next(Render.Captures) == nil then Draw(false) end

            SetQuality(1)
            SetCap(_TARGETFPS)
        end

        UserInputService.WindowFocusReleased:Connect(Save)

        UserInputService.WindowFocused:Connect(function()
            IsSaving, Render.Off = false, false

            Draw(true)
            SetQuality(Quality)
            SetCap(60)
        end)

        Save()
    end

    -- Saves processor and graphics card while the window is not in front. _PERF and _TARGETFPS are plain globals: scripts look at them.
    function Commands.performance(Fps)
        if not _PERF then
            _PERF, _TARGETFPS = true, tonumber(Fps) or 8

            SaveWhileAway()
        end
    end
end

do -- Values: what goes to Account Control and other accounts is sent as JSON text
    local MaxValue = 64 * 1024

    -- Why a value cannot be sent, or nil. JSON turns what it does not know into nothing without a word, so say it here.
    local function Unsendable(Value, Depth, Above)
        local Kind = typeof(Value)

        if Kind == 'string' or Kind == 'boolean' then return nil end

        if Kind == 'number' then
            if Value ~= Value or Value == math.huge or Value == -math.huge then return 'a number that is not finite cannot be sent' end

            return nil
        end

        if Kind ~= 'table' then return ('a %s cannot be sent, only text, numbers, true/false and tables of those'):format(Kind) end
        if Above[Value] then return 'a table that holds itself cannot be sent' end
        if Depth >= 30 then return 'the table is nested too deep' end

        Above[Value] = true

        local Length, Keys = #Value, 0

        for Key, Each in pairs(Value) do
            Keys = Keys + 1

            if Length > 0 then
                if typeof(Key) ~= 'number' or Key % 1 ~= 0 or Key < 1 or Key > Length then return 'a table must be a list or have only text keys, not both' end
            elseif typeof(Key) ~= 'string' then
                return 'a table must be a list without gaps or have only text keys'
            end

            local Problem = Unsendable(Each, Depth + 1, Above)

            if Problem then return Problem end
        end

        if Length > 0 and Keys ~= Length then return 'a list may not have gaps' end

        Above[Value] = nil

        return nil
    end

    -- The value as JSON text, or nil and why not
    function Hive.Encode(Value)
        local Problem = Unsendable(Value, 0, {})

        if Problem then return nil, Problem end

        local Success, Json = pcall(HttpService.JSONEncode, HttpService, Value)

        if not Success then return nil, tostring(Json) end
        if #Json > MaxValue then return nil, ('the value is too large (at most %d KB)'):format(MaxValue / 1024) end

        return Json
    end

    -- A message as it is sent: a table keeps being one, anything else becomes text
    function Hive.Letter(Message)
        if typeof(Message) ~= 'table' then return { Content = tostring(Message) } end

        local Json, Problem = Hive.Encode(Message)

        if not Json then return nil, Problem end

        return { Content = Json, Table = 'true' }
    end
end

do -- Shared memory: values that all accounts working together can read, change and watch
    local Shared = {}

    Hive.Shared = Shared

    local Watching = {} -- by key (or 'Beginning*'): { Callbacks = { [Connection] = Function }, Version, Accepted }

    local function Ask(Command, Payload)
        return Hive:Request('Hive.Shared.' .. Command, Payload)
    end

    -- The value of a key, or Default when there is none. The second result is why it could not be read.
    function Shared:Get(Key, Default)
        local Answer = Ask('Get', { Key = Key })

        if Answer.Ok and Answer.Value ~= nil then return Answer.Value end

        return Default, Answer.Error
    end

    -- Every value (or those whose key starts with Beginning), as a table by key
    function Shared:GetAll(Beginning)
        local Answer = Ask('All', { Key = Beginning })

        return Answer.Values or {}, Answer.Error
    end

    -- Sets a value: text, a number, true/false or a table of those. nil takes it away. Returns true, or false and why not.
    function Shared:Set(Key, Value)
        local Json, Problem

        if Value ~= nil then
            Json, Problem = Hive.Encode(Value)

            if not Json then return false, Problem end
        end

        local Answer = Ask('Set', { Key = Key, Value = Json })

        return Answer.Ok, Answer.Error
    end

    function Shared:Remove(Key)
        return self:Set(Key, nil)
    end

    -- Adds to a number (1 when left out; a key without a value counts as 0) and returns the new number.
    -- It is done in one step by Account Control, so accounts adding at the same time all count.
    function Shared:Add(Key, Amount)
        local Answer = Ask('Add', { Key = Key, Amount = Amount or 1 })

        if Answer.Ok then return Answer.Value, Answer.Error end

        return nil, Answer.Error
    end

    -- Changes a value with a function that gets the old one and returns the new one (nil: leave it as it is). When another
    -- account changes it meanwhile the function is called again with the newer value, so nothing is ever overwritten unseen.
    function Shared:Update(Key, Function)
        Expect('function', Function)

        local Answer = Ask('Get', { Key = Key })

        for Try = 1, 25 do
            if not Answer.Ok then return nil, Answer.Error end

            local New = Function(Answer.Value)

            if New == nil then return Answer.Value end

            local Json, Problem = Hive.Encode(New)

            if not Json then return nil, Problem end

            Answer = Ask('Set', { Key = Key, Value = Json, IfVersion = Answer.Version })

            if Answer.Ok then return Answer.Value, Answer.Error end

            if not Answer.Conflict then return nil, Answer.Error end

            task.wait(math.random() * 0.05 * math.min(Try, 6)) -- the others are at it too: not all again at the same instant

            Answer = Ask('Get', { Key = Key }) -- after the wait: the value that came with the refusal is old by now, and would be refused again
        end

        return nil, 'other accounts kept changing it'
    end

    local function Tell(Watch, Value, Key, By)
        for Connection, Callback in pairs(table.clone(Watch.Callbacks)) do
            if Watch.Callbacks[Connection] then task.spawn(Callback, Value, Key, By) end -- unless one before it disconnected it
        end
    end

    local function Subscribe(Key, Watch)
        local Answer = Ask('Watch', { Key = Key, Version = Watch.Version, CanWait = 'true' })

        Watch.Accepted = Answer.Ok
        Watch.Waiting = Answer.Waiting

        if not Answer.Ok then return false, Answer.Error end
        if Answer.Waiting then return true, Answer.Waiting end -- both switches are off: it is told once one is on

        -- It changed while this account was not connected
        if Watch.Version and Answer.Version ~= Watch.Version and Key:sub(-1) ~= '*' then
            Watch.Version = Answer.Version

            Tell(Watch, Answer.Value, Key, Answer.By)
        end

        Watch.Version = Answer.Version

        return true
    end

    -- Calls the function with (Value, Key, By) each time the value changes. 'Boss*' watches every key that starts with Boss.
    -- Changes that come within a twentieth of a second of each other are told once, with the newest value.
    -- Returns a connection with Disconnect, or nil and why not. While the account may not work with others yet, a second
    -- result says so; it listens as soon as it may.
    function Shared:OnChange(Key, Callback)
        Expect('string', Key, 1)
        Expect('function', Callback, 2)

        local Watch = Watching[Key]

        if not Watch then
            Watch = { Callbacks = {} }
            Watching[Key] = Watch
        end

        local Connection, Waiting = {}, nil

        Watch.Callbacks[Connection] = Callback

        function Connection:Disconnect()
            if not Watch.Callbacks[Connection] then return end

            Watch.Callbacks[Connection] = nil

            if next(Watch.Callbacks) == nil and Watching[Key] == Watch then
                Watching[Key] = nil

                pcall(Hive.Send, Hive, 'Hive.Shared.Unwatch', { Key = Key })
            end
        end

        if (not Watch.Accepted or Watch.Waiting) and Hive.IsConnected then -- otherwise as soon as it is connected
            local Success, Error = Subscribe(Key, Watch)

            if not Success and Hive.IsConnected then
                Connection:Disconnect()

                return nil, Error
            end

            Waiting = Error
        end

        return Connection, Waiting
    end

    Hive:AddCommand('hive:shared', function(Message)
        local Change = HttpService:JSONDecode(Message)

        for Key, Watch in pairs(table.clone(Watching)) do
            if Key == Change.Key then
                if Watch.Version ~= Change.Version then
                    Watch.Version = Change.Version

                    Tell(Watch, Change.Value, Change.Key, Change.By)
                end
            elseif Key:sub(-1) == '*' and Change.Key:sub(1, #Key - 1) == Key:sub(1, -2) then
                Tell(Watch, Change.Value, Change.Key, Change.By)
            end
        end
    end)

    Hive.Connected:Connect(function()
        for Key, Watch in pairs(table.clone(Watching)) do
            task.spawn(Subscribe, Key, Watch)
        end
    end)
end

do -- Questions between accounts, and channels
    local Handlers = {}

    -- Answers what other accounts ask for by this name: the function gets (From, Data) and what it returns is the answer.
    -- One function per name; nil takes it away.
    function Hive:Handle(Name, Function)
        Expect('string', Name, 1)

        if Function ~= nil then Expect('function', Function, 2) end

        Handlers[Name] = Function
    end

    -- Asks another account something and waits for its answer, for at most Seconds (15 by default, 600 at most).
    -- Returns the answer, or nil and why there is none. (An answer may be nil too: then there is no second result.)
    function Hive:Ask(Account, Name, Data, Seconds)
        local Json, Problem

        if Data ~= nil then
            Json, Problem = self.Encode(Data)

            if not Json then return nil, Problem end
        end

        Seconds = math.clamp(tonumber(Seconds) or 15, 0.1, 600)

        local Answer = self:Request('Hive.Ask', { To = Account, Name = Name, Data = Json, Seconds = Seconds }, Seconds)

        if Answer.Ok then return Answer.Data end
        if Answer.TimedOut then return nil, tostring(Account) .. ' did not answer in time' end

        return nil, Answer.Error
    end

    Hive:AddCommand('hive:ask', function(Message)
        local Question = HttpService:JSONDecode(Message)
        local Handler = Handlers[Question.Name]

        local function Answer(Payload)
            Payload.Ticket = Question.Ticket

            if not pcall(Hive.Send, Hive, 'Hive.Answer', Payload) then -- a very long error, or one that is not text
                pcall(Hive.Send, Hive, 'Hive.Answer', { Ticket = Question.Ticket, Ok = 'false', Error = 'the answer could not be sent' })
            end
        end

        if not Handler then
            return Answer { Ok = 'false', Error = ('%s does not answer to %s'):format(LocalPlayer.Name, Question.Name) }
        end

        task.spawn(function() -- the function may take its time; other messages go on meanwhile
            local Success, Result = pcall(Handler, Question.From, Question.Data)

            if not Success then
                local Error = tostring(Result)

                return Answer { Ok = 'false', Error = Hive.Shorten(Error, 1000) }
            end
            if Result == nil then return Answer { Ok = 'true' } end

            local Json, Problem = Hive.Encode(Result)

            if not Json then return Answer { Ok = 'false', Error = 'the answer could not be sent: ' .. Problem } end

            Answer { Ok = 'true', Data = Json }
        end)
    end)

    local Channels = {} -- by name in lower case: { Channel, Callbacks = { [Connection] = Function } }

    -- A channel by its name: messages for whoever listens to it. Channel:Send(Message), Channel:OnMessage(Function).
    function Hive:Channel(Name)
        Expect('string', Name, 1)

        local Key, Channel = Name:lower(), { Name = Name }

        -- Sends text or a table to every other account that listens. Returns how many got it (0 and why, when it failed).
        function Channel:Send(Message)
            local Payload, Problem = Hive.Letter(Message)

            if not Payload then return 0, Problem end

            Payload.Channel = Name

            local Answer = Hive:Request('Hive.Channel.Send', Payload)

            return Answer.Delivered or 0, Answer.Error
        end

        -- Calls the function with (From, Message) for each message. Returns a connection with Disconnect, or nil and why not.
        -- While the account may not work with others yet, a second result says so; it listens as soon as it may.
        function Channel:OnMessage(Callback)
            Expect('function', Callback, 1)

            local Listened = Channels[Key]

            if not Listened then
                Listened = { Name = Name, Callbacks = {} }
                Channels[Key] = Listened
            end

            local Connection, Waiting = {}, nil

            Listened.Callbacks[Connection] = Callback

            function Connection:Disconnect()
                if not Listened.Callbacks[Connection] then return end

                Listened.Callbacks[Connection] = nil

                if next(Listened.Callbacks) == nil and Channels[Key] == Listened then
                    Channels[Key] = nil

                    pcall(Hive.Send, Hive, 'Hive.Channel.Leave', { Channel = Name })
                end
            end

            -- Also when another function listens already: joining twice does no harm, and that one may still be waiting to hear it cannot
            if Hive.IsConnected then -- otherwise as soon as it is connected
                local Answer = Hive:Request('Hive.Channel.Join', { Channel = Name })

                if not Answer.Ok and Hive.IsConnected then
                    Connection:Disconnect()

                    return nil, Answer.Error
                end

                Waiting = Answer.Waiting
            end

            return Connection, Waiting
        end

        return Channel
    end

    Hive:AddCommand('hive:channel', function(Message)
        local Sent = HttpService:JSONDecode(Message)
        local Listened = Channels[Sent.Channel:lower()]

        if not Listened then return end

        for _, Callback in pairs(table.clone(Listened.Callbacks)) do
            task.spawn(Callback, Sent.From, Sent.Content)
        end
    end)

    Hive.Connected:Connect(function()
        for _, Listened in pairs(Channels) do
            pcall(Hive.Send, Hive, 'Hive.Channel.Join', { Channel = Listened.Name })
        end
    end)
end

do -- Jobs: work that accounts share out between them
    local Jobs = {}

    Hive.Jobs = Jobs

    -- (Info): a job this account added is over. Info: Id, Queue, Data, Ok, By and Result, or Reason when it was given up on
    Jobs.Finished = NewSignal()

    local Held = {} -- the jobs this account has, by id
    local Takes = 0

    local Job = {}
    Job.__index = Job

    local function Made(About)
        local Before = Held[About.Job]

        if Before and Before.Turn == About.Turn then return Before end

        local New = setmetatable({ Id = About.Job, Turn = About.Turn, Queue = About.Queue, Data = About.Data, AddedBy = About.AddedBy, Lost = false }, Job)

        Held[New.Id] = New

        return New
    end

    local function Tell(self, Command, Payload)
        -- Without an answer (the connection dropped) it is sent again after the reconnect, or the job would stay with this account for good
        local Unsent = { Command = Command, Payload = Payload }

        self.Unsent = Unsent

        local Answer = Hive:Request('Hive.Jobs.' .. Command, Payload)

        if Answer.Id and self.Unsent == Unsent then self.Unsent = nil end
        if Answer.Lost and self.Finished then return true end -- it was sent twice at once, and the other one was first
        if Answer.Ok then self.Finished = true end
        if Answer.Lost then self.Lost = Answer.Error end
        if (Answer.Ok or Answer.Lost) and Held[self.Id] == self then Held[self.Id] = nil end

        return Answer.Ok, Answer.Error
    end

    local function Finish(self, Command, Payload)
        if self.Finished then
            local Unheard = self.Unheard == Command

            self.Unheard = nil

            if Unheard then return true end -- sent again by itself meanwhile

            return false, 'this job was finished already'
        end

        if self.Lost then return false, self.Lost end

        Payload.Job, Payload.Turn = self.Id, self.Turn

        return Tell(self, Command, Payload)
    end

    -- The job is done. Result (text, a number, true/false or a table) goes to the account that added it.
    function Job:Done(Result)
        local Json, Problem

        if Result ~= nil then
            Json, Problem = Hive.Encode(Result)

            if not Json then return false, Problem end
        end

        return Finish(self, 'Done', { Result = Json })
    end

    -- This account cannot do it: it goes back for another try, or is given up on when that was the last one
    function Job:Fail(Reason)
        return Finish(self, 'Fail', { Reason = Reason ~= nil and tostring(Reason) or nil })
    end

    -- Adds a job. Options: Tries (how often it may be handed out, 3 by default), Once (a name: while a job with that name is
    -- in this queue no second one is added), Priority (the highest is handed out first, 0 by default), In (seconds until it can be
    -- taken), Every (it comes back that many seconds after it is over), After (the id of a job that has to be done first, or a
    -- list of them). Returns its id, or nil and why not.
    function Jobs:Add(Queue, Data, Options)
        local Json, Problem

        if Data ~= nil then
            Json, Problem = Hive.Encode(Data)

            if not Json then return nil, Problem end
        end

        Options = Options or {}

        local After = Options.After

        if type(After) == 'table' then
            local Fine, Ids = pcall(table.concat, After, ',') -- not when one of them is nil, because it could not be added

            if not Fine then return nil, 'After must be what Hive.Jobs:Add returned, or a list of those.' end

            After = Ids
        end

        local Answer = Hive:Request('Hive.Jobs.Add', {
            Queue = Queue, Data = Json, Tries = Options.Tries, Once = Options.Once,
            Priority = Options.Priority, In = Options.In, Every = Options.Every, After = After
        })

        return Answer.Job, Answer.Error
    end

    -- Takes the next job, or returns nil when there is none. Options: Wait (seconds to wait for one), Seconds (how long this
    -- account may take before the job goes to another one). The second result says why, when something went wrong.
    function Jobs:Take(Queue, Options)
        Options = Options or {}
        Takes = Takes + 1

        local Token = tostring(Takes)
        local Wait = math.clamp(tonumber(Options.Wait) or 0, 0, 86400)
        local Answer = Hive:Request('Hive.Jobs.Take', { Queue = Queue, Wait = Wait, Seconds = Options.Seconds, Token = Token }, Wait + 15)

        if Answer.Job then return Made(Answer) end
        if Answer.TimedOut then pcall(Hive.Send, Hive, 'Hive.Jobs.Cancel', { Token = Token }) end

        return nil, Answer.Error
    end

    -- The jobs this account still has from before its script started again (a teleport, a rejoin)
    function Jobs:Mine()
        local Answer, List = Hive:Request('Hive.Jobs.Mine'), {}

        for _, About in ipairs(Answer.Jobs or {}) do List[#List + 1] = Made(About) end

        return List, Answer.Error
    end

    -- Forgets a job by its id, whoever has it, and those that wait for it. False when it was over already.
    function Jobs:Remove(Id)
        local Answer = Hive:Request('Hive.Jobs.Remove', { Job = Id })

        return Answer.Removed == true, Answer.Error
    end

    -- How many jobs can be taken now, how many are being done, what went wrong, and how many cannot be taken yet
    function Jobs:Count(Queue)
        local Answer = Hive:Request('Hive.Jobs.Count', { Queue = Queue })

        return Answer.Waiting or 0, Answer.Taken or 0, Answer.Error, Answer.Later or 0
    end

    -- Forgets the jobs of the queue that nobody has taken yet. Returns how many.
    function Jobs:Clear(Queue)
        local Answer = Hive:Request('Hive.Jobs.Clear', { Queue = Queue })

        return Answer.Count or 0, Answer.Error
    end

    Hive:AddCommand('hive:job', function(Message)
        local News = HttpService:JSONDecode(Message)

        if News.Finished then
            News.Id, News.Job, News.Turn, News.Finished = News.Job, nil, nil, nil

            return Jobs.Finished:Fire(News)
        end

        local Mine = Held[News.Lost]

        if Mine and Mine.Turn == News.Turn then
            Mine.Lost = News.Reason
            Held[News.Lost] = nil
        end
    end)

    -- After a lost connection: this account is still at work on what it had, or finished it meanwhile
    Hive.Connected:Connect(function()
        for Id, Mine in pairs(table.clone(Held)) do
            task.spawn(function()
                local Unsent = Mine.Unsent

                if Unsent then
                    if Tell(Mine, Unsent.Command, Unsent.Payload) then Mine.Unheard = Unsent.Command end

                    return
                end

                local Answer = Hive:Request('Hive.Jobs.Keep', { Job = Id, Turn = Mine.Turn })

                if Answer.Lost then
                    Mine.Lost = Answer.Error

                    if Held[Id] == Mine then Held[Id] = nil end
                end
            end)
        end
    end)
end

do -- State: where this account's script was, kept by Account Control so it can go on after a crash or a rejoin
    -- Saves a value: text, a number, true/false or a table of those. Name keeps several apart. Returns true, or false and why not.
    function Hive:SaveState(Value, Name)
        if Value == nil then return self:ClearState(Name) end

        local Json, Problem = self.Encode(Value)

        if not Json then return false, Problem end

        local Answer = self:Request('State.Save', { Name = Name, Value = Json })

        return Answer.Ok, Answer.Error
    end

    -- What was saved last, or nil. A second result means it could not be read, not that there is nothing.
    function Hive:GetState(Name)
        local Answer = self:Request('State.Get', { Name = Name })

        return Answer.Value, Answer.Error
    end

    function Hive:ClearState(Name)
        local Answer = self:Request('State.Clear', { Name = Name })

        return Answer.Ok, Answer.Error
    end
end

do -- Stats: figures this account's script shows in the Stats tab
    local MostStats = 30 -- as many as Account Control shows of one account
    local Shown, Amount, Changed, Planned = {}, 0, {}, false
    local Sent = {} -- the names Account Control has
    local Nothing = {} -- in Changed: this one was taken away

    local function Json(Value)
        local Success, Text = pcall(HttpService.JSONEncode, HttpService, Value)

        if Success then return Text end

        Success, Text = pcall(HttpService.JSONEncode, HttpService, (tostring(Value):gsub('[\128-\255]', '?'))) -- text that is not UTF-8

        return Success and Text or nil
    end

    local function Tell()
        if not Hive.IsConnected or next(Changed) == nil then return end -- all of them are sent on connecting

        -- Written out here: a value that was taken away is null, which a table cannot hold
        local All, Parts, Size, Failed = Changed, {}, 0, false

        Changed = {}

        local function SendParts()
            if #Parts > 0 and not pcall(Hive.Send, Hive, 'Stats', { Stats = '{' .. table.concat(Parts, ',') .. '}' }) then Failed = true end

            Parts, Size = {}, 0
        end

        -- Those that go come first, to make room
        for _, Going in ipairs({ true, false }) do
            for Name, Value in pairs(All) do
                if (Value == Nothing) == Going then
                    local Key, Text = Json(Name), Going and 'null' or Json(Value)

                    if Key and Text then -- one that cannot be sent at all does not hold up the others
                        local Part = Key .. ':' .. Text

                        if Size + #Part > 60000 then SendParts() end -- Account Control takes 64 KB at once

                        Parts[#Parts + 1] = Part
                        Size = Size + #Part + 1
                    end
                end
            end
        end

        SendParts()

        if not Failed then
            for Name, Value in pairs(All) do Sent[Name] = Value ~= Nothing or nil end

            return
        end

        -- The connection is ending: what changed is kept for the next one
        for Name, Value in pairs(All) do
            if Changed[Name] == nil then Changed[Name] = Value end
        end
    end

    -- Shows a figure under a name: a number, text or true/false. nil takes it away. It may be called as often as you like:
    -- what changed is sent at most twice a second.
    function Hive:SetStat(Name, Value)
        Expect('string', Name, 1)

        if typeof(Value) == 'number' and (Value ~= Value or Value == math.huge or Value == -math.huge) then Value = tostring(Value) end
        if Value ~= nil and typeof(Value) ~= 'number' and typeof(Value) ~= 'boolean' then Value = Hive.Shorten(tostring(Value), 400) end

        Name = Hive.Shorten(Name, 160)

        if Shown[Name] == Value then return end

        if Shown[Name] == nil then
            if Amount >= MostStats then return end

            Amount = Amount + 1
        elseif Value == nil then
            Amount = Amount - 1
        end

        Shown[Name] = Value

        if Value ~= nil then Changed[Name] = Value
        else Changed[Name] = Sent[Name] and Nothing or nil end -- one that came and went before it was sent leaves nothing behind

        if Planned then return end

        Planned = true

        task.delay(0.5, function()
            Planned = false

            Tell()
        end)
    end

    -- Several at once: { Gold = 5, Area = 'Forest' }
    function Hive:SetStats(Values)
        for Name, Value in pairs(Values) do self:SetStat(Name, Value) end
    end

    Hive.Connected:Connect(function()
        for Name, Value in pairs(Shown) do Changed[Name] = Value end

        Tell()
    end)
end

do -- Finding servers, and waiting for each other
    -- The public servers of a place with room in them, emptiest first: a list of { JobId, Players, MaxPlayers, Ping }, or nil
    -- and why not. Options, all of them optional: PlaceId (this place), MinPlayers, MaxPlayers, FreeSlots (1), MaxPing,
    -- Limit (25, at most 100), Fullest (true: fullest first). The server this account is in is left out.
    function Hive:GetServers(Options)
        Options = Options or {}

        local PlaceId = Options.PlaceId

        if PlaceId == nil then PlaceId = game.PlaceId end

        local Answer = self:Request('GetServers', {
            PlaceId = tonumber(PlaceId) and ('%d'):format(tonumber(PlaceId)) or tostring(PlaceId), -- not a number: the answer says so
            MinPlayers = Options.MinPlayers,
            MaxPlayers = Options.MaxPlayers,
            FreeSlots = Options.FreeSlots,
            MaxPing = Options.MaxPing,
            Limit = Options.Limit,
            Fullest = Options.Fullest and 'true' or nil,
            Not = game.JobId,
        }, 150) -- Roblox may have the app wait a minute before it answers

        if Answer.Ok then return Answer.Servers end

        return nil, Answer.Error
    end

    -- Waits until that many accounts, this one included, are waiting at the same name; then all of them go on together.
    -- Returns true and this account's place (1 came first), or false and why. Gives up after so many seconds (600, at most 3600).
    function Hive:Barrier(Name, Count, Seconds)
        Seconds = math.clamp(tonumber(Seconds) or 600, 1, 3600)

        local Payload = { Name = Name, Count = Count, Seconds = Seconds }

        -- A script that is stopped while it waits must not be counted on: the others would go on without it
        local Finish = WhenStopped(function()
            self.PendingRequests[Payload.Id] = nil -- no answer comes any more
            pcall(self.Send, self, 'Hive.Barrier.Leave', { Name = Name, Waiting = Payload.Id })
        end)

        local Answer = self:Request('Hive.Barrier', Payload, Seconds + 10) -- Account Control gives up first

        Finish()

        if Answer.Ok then return true, Answer.Place end

        return false, Answer.Error
    end
end

do -- The date and time, by the clock and time zone of this PC. Scripts under "In this app" have the same: AppScripts.Time.cs
    local Months = { 'January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December' }
    local DayNames = { 'Thursday', 'Friday', 'Saturday', 'Sunday', 'Monday', 'Tuesday', 'Wednesday' } -- 1 January 1970 was a Thursday
    local Parts, Steps = { 'Year', 'Month', 'Day', 'Hour', 'Minute', 'Second' }, { 'Years', 'Months', 'Weeks', 'Days', 'Hours', 'Minutes', 'Seconds' }
    local Most = { Hour = 23, Minute = 59, Second = 59 }
    local SecondsOfDay = 24 * 60 * 60

    -- Roblox's own functions refuse what is outside these years
    local function InRange(Function, ...)
        local Fine, Result = pcall(Function, ...)

        if not Fine then error('Time only goes from the year 1400 to 9999.', 0) end

        return Result
    end

    local function FromUnix(Unix)
        if not (Unix >= -17987443200 and Unix <= 253402300799) then error('Time only goes from the year 1400 to 9999.', 0) end

        return DateTime.fromUnixTimestamp(Unix)
    end

    local function LocalOf(Unix) return InRange(function() return FromUnix(Unix):ToLocalTime() end) end

    local function UtcOf(Shown)
        return InRange(DateTime.fromUniversalTime, Shown.Year, Shown.Month, Shown.Day, Shown.Hour, Shown.Minute, Shown.Second).UnixTimestamp
    end

    -- What the clock of this PC shows, as seconds since 1970. Not with DateTime.fromLocalTime: that is an hour off in summer
    -- (devforum.roblox.com/t/3548279). A time that is skipped when the clocks go forward counts as the one after it.
    local function UnixOf(Shown)
        local AsUtc = UtcOf(Shown)

        local function Try(Near) -- with how far the clock is from UTC around then
            Near = math.clamp(Near, -17987443200, 253402300799)

            return AsUtc - (UtcOf(LocalOf(Near)) - Near)
        end

        local function Fits(Unix)
            local There = LocalOf(Unix)

            return There.Day == Shown.Day and There.Hour == Shown.Hour and There.Minute == Shown.Minute
        end

        local Before, After = Try(AsUtc - SecondsOfDay), Try(AsUtc + SecondsOfDay)
        local Late, Early = math.max(Before, After), math.min(Before, After)

        return (Late == Early or Fits(Late) or not Fits(Early)) and Late or Early
    end

    local function DaysIn(Year, Month)
        if Month == 2 then return Year % 4 == 0 and (Year % 100 ~= 0 or Year % 400 == 0) and 29 or 28 end

        return (Month == 4 or Month == 6 or Month == 9 or Month == 11) and 30 or 31
    end

    local function CheckNames(Given, Known, What)
        for Name in pairs(Given) do
            if not table.find(Known, Name) then
                local Hint = What == 'Time' and table.find(Steps, Name) and (' To go to the future or the past: Hive:Time():Add({ %s = 1 }).'):format(Name) or ''

                error(("%s does not know '%s'. It knows: %s.%s"):format(What, tostring(Name), table.concat(Known, ', '), Hint), 0)
            end
        end
    end

    local Moment = { __index = {} }

    function Moment.__tostring(self)
        local Shown = LocalOf(self.Unix)

        return ('%04d-%02d-%02d %02d:%02d:%02d'):format(Shown.Year, Shown.Month, Shown.Day, Shown.Hour, Shown.Minute, Shown.Second)
    end

    local function At(Unix)
        local Shown = LocalOf(Unix)
        local Days = math.floor(InRange(DateTime.fromUniversalTime, Shown.Year, Shown.Month, Shown.Day).UnixTimestamp / SecondsOfDay)

        return setmetatable({
            Year = Shown.Year, Month = Shown.Month, Day = Shown.Day,
            Hour = Shown.Hour, Minute = Shown.Minute, Second = Shown.Second,
            MonthName = Months[Shown.Month], DayName = DayNames[Days % 7 + 1],
            Unix = Unix,
        }, Moment)
    end

    -- Another time, that much later, or earlier for what is below 0: Add({ Days = 3, Hours = -2 }). Years to Days go by the
    -- calendar and keep the time of day, also over a change of the clocks. A day that the month does not have becomes its last one.
    function Moment.__index.Add(self, By)
        if typeof(self) ~= 'table' or typeof(self.Unix) ~= 'number' then error('Add is written on a time, with a colon: Hive:Time():Add({ Days = 3 }).', 0) end
        if typeof(By) ~= 'table' then error('Add takes a table such as { Days = 3 }, or { Days = -3 } for the past.', 0) end

        CheckNames(By, Steps, 'Add')

        local function Step(Name, Whole)
            local Value = By[Name]

            if Value == nil then return 0 end
            if typeof(Value) ~= 'number' or Value - Value ~= 0 then error(('Add: %s must be a number.'):format(Name), 0) end
            if Whole and Value % 1 ~= 0 then error(('Add: %s must be a whole number.'):format(Name), 0) end

            return Value
        end

        local ByMonths, ByDays = Step('Years', true) * 12 + Step('Months', true), Step('Weeks', true) * 7 + Step('Days', true)
        local Seconds = math.floor(Step('Hours') * 3600 + Step('Minutes') * 60 + Step('Seconds') + 0.5)
        local Unix = math.floor(self.Unix)

        -- Only then: an hour that comes twice, when the clocks go back, would otherwise turn into the other one
        if ByMonths ~= 0 or ByDays ~= 0 then
            local Now = LocalOf(Unix)
            local Month = Now.Year * 12 + Now.Month - 1 + ByMonths
            local Year = math.floor(Month / 12)

            Month = Month - Year * 12 + 1

            -- The days are counted in UTC, where each has 24 hours
            local Date = InRange(DateTime.fromUniversalTime, Year, Month, math.min(Now.Day, DaysIn(Year, Month)))

            Date = FromUnix(Date.UnixTimestamp + ByDays * SecondsOfDay):ToUniversalTime()
            Unix = UnixOf({ Year = Date.Year, Month = Date.Month, Day = Date.Day, Hour = Now.Hour, Minute = Now.Minute, Second = Now.Second })
        end

        return At(Unix + Seconds)
    end

    -- Hive:Time()                                    now
    -- Hive:Time(1798277771)                          the moment that many seconds after 1 January 1970 (UTC)
    -- Hive:Time({ Year = 2027, Month = 1, Day = 1 }) that date. What is left out before the first part given is today's, what
    --                                                is left out after it is its lowest: Hive:Time({ Hour = 18 }) is today at 18:00:00
    -- A table with those parts, MonthName, DayName and Unix (the seconds since 1970), and :Add for the future and the past.
    function Hive:Time(When)
        if When == nil then return At(DateTime.now().UnixTimestamp) end
        if typeof(When) == 'number' then return At(math.floor(When)) end
        if typeof(When) ~= 'table' then error('Time takes nothing, the seconds since 1970, or a table such as { Year = 2027, Month = 1, Day = 1 }.', 0) end

        CheckNames(When, Parts, 'Time')

        local Now, Values, Given = LocalOf(DateTime.now().UnixTimestamp), {}, false

        for Index, Name in ipairs(Parts) do
            local Value = When[Name]

            Values[Name] = Now[Name]

            if Value ~= nil then
                if typeof(Value) ~= 'number' or Value % 1 ~= 0 then error(('Time: %s must be a whole number.'):format(Name), 0) end

                Values[Name], Given = Value, true
            elseif Given then
                Values[Name] = Index <= 3 and 1 or 0
            end
        end

        if Values.Year < 1400 or Values.Year > 9999 then error('Time only goes from the year 1400 to 9999.', 0) end

        local Exists = Values.Month >= 1 and Values.Month <= 12 and Values.Day >= 1 and Values.Day <= DaysIn(Values.Year, Values.Month)

        for Name, Highest in pairs(Most) do Exists = Exists and Values[Name] >= 0 and Values[Name] <= Highest end

        if not Exists then
            error(('Time: there is no %s-%s-%s %s:%s:%s.'):format(tostring(Values.Year), tostring(Values.Month), tostring(Values.Day), tostring(Values.Hour), tostring(Values.Minute), tostring(Values.Second)), 0)
        end

        return At(UnixOf(Values))
    end
end

do -- Leaders and locks
    local Teams, Turns = {}, {} -- by name; by the ticket Account Control gave out

    local function LeaderIs(Team, Leader, Term)
        if Term then
            if Term <= Team.Term then return end -- a newer one came before it

            Team.Term = Term
        end

        if Team.Leader == Leader then return end

        Team.Leader = Leader

        for _, Callback in pairs(table.clone(Team.Callbacks)) do
            if Team.Leader ~= Leader then return end -- one of them left the team: the others have heard that already

            task.spawn(Callback, Leader, Leader == LocalPlayer.Name)
        end
    end

    -- Joins the accounts of which one leads. When the leader leaves, crashes or freezes, the one that joined next takes over.
    -- Returns the team, or nil and why not. While the account may not work with others yet, a second result says so.
    function Hive:Leader(Name)
        Expect('string', Name, 1)

        local Team = Teams[Name]

        if not Team then
            Team = { Name = Name, Term = 0, Callbacks = {} }
            Teams[Name] = Team

            -- Whether this account leads now. Never while it is not connected: another one leads by then.
            function Team:IsLeader()
                return Hive.IsConnected == true and self.Leader == LocalPlayer.Name
            end

            -- The name of the account that leads, or nil while there is none
            function Team:GetLeader()
                return self.Leader
            end

            -- Calls the function with (Leader, IsMe) now, if there is a leader, and each time another one leads. Leader is nil
            -- when there is none, such as when the connection is lost. Returns a connection with Disconnect.
            function Team:OnChange(Callback)
                Expect('function', Callback, 1)

                local Connection = {}

                self.Callbacks[Connection] = Callback

                function Connection.Disconnect() Team.Callbacks[Connection] = nil end

                if self.Leader then task.spawn(Callback, self.Leader, self.Leader == LocalPlayer.Name) end

                return Connection
            end

            -- Lets another account lead; this one goes to the end of the line. Returns true, or false and why not.
            function Team:Pass()
                local Answer = Hive:Request('Hive.Leader.Pass', { Name = Name })

                return Answer.Ok, Answer.Error
            end

            -- Leaves: this account does not lead any more, and never takes over
            function Team:Leave()
                if Teams[Name] ~= self then return end

                Teams[Name] = nil

                LeaderIs(self, nil)
                pcall(Hive.Send, Hive, 'Hive.Leader.Leave', { Name = Name })
            end
        end

        if not Hive.IsConnected then return Team end -- it joins as soon as it is connected

        local Answer = Hive:Request('Hive.Leader.Join', { Name = Name })

        if not Answer.Ok and Hive.IsConnected then
            Team:Leave()

            return nil, Answer.Error
        end

        return Team, Answer.Waiting
    end

    Hive:AddCommand('hive:leader', function(Message)
        local Change = HttpService:JSONDecode(Message)
        local Team = Teams[Change.Name]

        if Team then LeaderIs(Team, Change.Leader, Change.Term) end
    end)

    -- Runs the function while no other script has the lock of that name, and waits for its turn first. Returns true and what
    -- the function returned, or false and why: it did not come free in time, or the function ran into an error.
    -- Options: Wait (seconds; 0 does not wait, without it there is no limit) and Places (how many may at once, 1).
    -- The function gets a function that says whether the lock is still held: it is lost with the connection.
    function Hive:Lock(Name, Function, Options)
        Expect('string', Name, 1)
        Expect('function', Function, 2)

        Options = Options or {}

        local Seconds = tonumber(Options.Wait)

        if Seconds then Seconds = math.clamp(Seconds, 0, 86400) end

        local Turn = { Name = Name, Thread = coroutine.running() }
        local Payload = { Name = Name, Places = Options.Places or 1, Seconds = Seconds }

        for _, Other in pairs(Turns) do
            if Other.Thread == Turn.Thread and Other.Name == Name then return false, 'This script has that lock already' end
        end

        local function Free()
            if not Turn.Ticket or Turns[Turn.Ticket] ~= Turn then return end

            Turns[Turn.Ticket] = nil

            pcall(self.Send, self, 'Hive.Lock.Free', { Turn = Turn.Ticket })
        end

        -- A script that is stopped while it waits or has the lock must not keep the others waiting
        local Finish = WhenStopped(function()
            if Turn.Ticket then return Free() end

            self.PendingRequests[Payload.Id] = nil -- no answer comes any more
            pcall(self.Send, self, 'Hive.Lock.Leave', { Name = Name, Waiting = Payload.Id })
        end)

        local Answer = self:Request('Hive.Lock', Payload, Seconds and Seconds + 10 or math.huge) -- Account Control gives up first

        if not Answer.Ok then
            Finish()

            return false, Answer.Error
        end

        Turn.Ticket = Answer.Turn
        Turns[Turn.Ticket] = Turn

        local Results = table.pack(pcall(Function, function() return Turns[Turn.Ticket] == Turn end))

        Finish()
        Free()

        if not Results[1] then return false, tostring(Results[2]) end

        return table.unpack(Results, 1, Results.n)
    end

    -- Account Control took the lock away: this account was silent for too long, or may not work with others any more
    Hive:AddCommand('hive:turnover', function(Ticket) Turns[Ticket] = nil end)

    Hive.Disconnected:Connect(function()
        for Ticket in pairs(table.clone(Turns)) do Turns[Ticket] = nil end

        for _, Team in pairs(table.clone(Teams)) do
            Team.Term = 0 -- a restarted Account Control counts from the beginning

            LeaderIs(Team, nil)
        end
    end)

    Hive.Connected:Connect(function()
        for Name in pairs(table.clone(Teams)) do
            task.spawn(Hive.Request, Hive, 'Hive.Leader.Join', { Name = Name })
        end
    end)
end

do -- Settings: what the user sets about a script in the Control tab
    local Opened = {} -- by the script's name

    -- Takes over the values Account Control sent, and tells what changed
    local function Take(Settings, Values, Round)
        if Round <= Settings.Round then return end -- newer ones came before it

        Settings.Round = Round

        local Changed = {}

        for Name, Value in pairs(Values) do
            if Settings.Values[Name] ~= Value then
                Settings.Values[Name] = Value
                Changed[Name] = Value
            end
        end

        for Name, Value in pairs(Changed) do -- once all are taken over: the function may look at another one too
            for _, Callback in pairs(table.clone(Settings.Callbacks)) do task.spawn(Callback, Name, Value) end
        end
    end

    local function Open(Settings)
        local Mine = (Settings.Opens or 0) + 1

        Settings.Opens = Mine

        local Answer = Hive:Request('Settings.Open', { Script = Settings.Name, List = Settings.List })

        if Answer.Ok then Take(Settings, Answer.Values, Answer.Round) end
        if Answer.TimedOut and Settings.Opens == Mine then task.spawn(Open, Settings) end -- Roblox may only have been busy: without its values it would stay at the defaults

        return Answer
    end

    -- Lists what can be set about a script: { { Name = 'SellAt', Default = 50000, Text = 'Sell at', Min = 0, Max = 1e6, Step = 1000 }, ... }
    -- A Default of true or false makes a switch, a number a number box, text a text box, and with Options a list to choose from.
    -- Returns the settings. Until Account Control has answered, or when it refuses (a second result says why), they are the defaults.
    function Hive:Settings(Script, List)
        Expect('string', Script, 1)
        Expect('table', List, 2)

        local Json, Problem = self.Encode(List)

        assert(Json, Problem)

        local Settings = Opened[Script]

        if not Settings then
            Settings = { Name = Script, Values = {}, Callbacks = {}, Round = 0 }

            -- What it is set to for this account
            function Settings:Get(Name)
                return self.Values[Name]
            end

            -- Calls the function with (Name, Value) each time the user changes one. Returns a connection with Disconnect.
            function Settings:OnChange(Callback)
                Expect('function', Callback, 1)

                local Connection = {}

                self.Callbacks[Connection] = Callback

                function Connection.Disconnect() Settings.Callbacks[Connection] = nil end

                return Connection
            end

            Opened[Script] = Settings
        end

        Settings.List = Json

        for _, Each in ipairs(List) do
            -- Anything else is refused by Account Control, which says why
            if typeof(Each) == 'table' and typeof(Each.Name) == 'string' and Settings.Values[Each.Name] == nil then Settings.Values[Each.Name] = Each.Default end
        end

        if not Hive.IsConnected then return Settings end -- asked for as soon as it is connected

        return Settings, Open(Settings).Error
    end

    Hive:AddCommand('hive:settings', function(Message)
        local Change = HttpService:JSONDecode(Message)

        if Opened[Change.Script] then Take(Opened[Change.Script], Change.Values, Change.Round) end
    end)

    Hive.Connected:Connect(function()
        for _, Settings in pairs(table.clone(Opened)) do
            Settings.Round = 0 -- a restarted Account Control counts from the beginning

            task.spawn(Open, Settings)
        end
    end)
end

do -- Talking to the scripts that run in the account manager
    -- Sends text or a table to the scripts in the Scripts tab that listen with OnMessage. Returns true, or false and why not.
    function Hive:TellManager(Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return false, Problem end

        local Answer = self:Request('TellManager', Payload)

        return Answer.Ok, Answer.Error
    end
end

-- Roblox's disconnect screen stays until somebody closes the game, and only then can it be launched again
Listening[#Listening + 1] = GuiService.ErrorMessageChanged:Connect(function()
    local Code, Errors = ShownError(), Enum.ConnectionError
    local OnlyTeleport = Code > Errors.PlacelaunchOtherError.Value -- the game goes on after those

    local function IsWanted() return not NoShutdown and not (OnlyTeleport and Hive.ShutdownOnTeleportError == false) end

    if Code >= Errors.DisconnectErrors.Value and IsWanted() then
        task.wait(Hive.ShutdownTime)

        if IsWanted() then game:Shutdown() end -- a script may have turned it off meanwhile
    end
end)

local Global = getgenv()

-- Another copy may have started next to this one (the file is there twice, say): only one may be connected, or they would
-- take the connection from each other for ever. The one that came first goes.
pcall(function() -- another script may have put anything there
    if Global.Hive ~= Hive and not Global.Hive.Terminated then Global.Hive:Stop() end
end)

for _, Each in ipairs(Global._HIVE_LISTENING or {}) do pcall(function() Each:Disconnect() end) end

Global._HIVE_LISTENING = Listening

-- Before it connects: other scripts wait for the first, and the second is typed by itself
Global.Hive, Global.performance = Hive, Hive.Commands.performance

if not Hive_Version then Hive:Connect() end -- goes on until Stop. With Hive_Version set, that script connects it itself
