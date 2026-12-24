if Nexus then Nexus:Stop() end

if not game:IsLoaded() then
    task.delay(60, function()
        if NoShutdown then return end

        if not game:IsLoaded() then
            return game:Shutdown()
        end

        local Code = game:GetService'GuiService':GetErrorCode().Value

        if Code >= Enum.ConnectionError.DisconnectErrors.Value then
            return game:Shutdown()
        end
    end)
    
    game.Loaded:Wait()
end

local Nexus = {}
local Render
local WSConnect = syn and syn.websocket.connect or
    (Krnl and (function() repeat task.wait() until Krnl.WebSocket and Krnl.WebSocket.connect return Krnl.WebSocket.connect end)()) or
    WebSocket and WebSocket.connect

if not WSConnect then
    if messagebox then
        messagebox(('Nexus encountered an error while launching!\n\n%s'):format('Your exploit (' .. (identifyexecutor and identifyexecutor() or 'UNKNOWN') .. ') is not supported'), 'Roblox Account Manager', 0)
    end
    
    return
end

local TeleportService = game:GetService'TeleportService'
local InputService = game:GetService'UserInputService'
local HttpService = game:GetService'HttpService'
local RunService = game:GetService'RunService'
local GuiService = game:GetService'GuiService'
local Players = game:GetService'Players'
local LocalPlayer = Players.LocalPlayer if not LocalPlayer then repeat LocalPlayer = Players.LocalPlayer task.wait() until LocalPlayer end task.wait(0.5)

local UGS = UserSettings():GetService'UserGameSettings'
local OldVolume = UGS.MasterVolume

LocalPlayer.OnTeleport:Connect(function(State)
    if State == Enum.TeleportState.Started and Nexus.IsConnected then
        Nexus:Stop() -- Apparently doesn't disconnect websockets on teleport so this has to be here
    end
end)

local Signal = {} do
    Signal.__index = Signal

    function Signal.new()
        local self = setmetatable({ _BindableEvent = Instance.new'BindableEvent' }, Signal)
        
        return self
    end

    function Signal:Connect(Callback)
        assert(typeof(Callback) == 'function', 'function expected, got ' .. typeof(Callback))

        return self._BindableEvent.Event:Connect(Callback)
    end

    function Signal:Fire(...)
        self._BindableEvent:Fire(...)
    end

    function Signal:Wait()
        return self._BindableEvent.Event:Wait()
    end

    function Signal:Disconnect()
        if self._BindableEvent then
            self._BindableEvent:Destroy()
        end
    end
end

do -- Nexus
    local BTN_CLICK = 'ButtonClicked:'

    Nexus.Connected = Signal.new()
    Nexus.Disconnected = Signal.new()
    Nexus.MessageReceived = Signal.new()

    Nexus.Commands = {}
    Nexus.Connections = {}

    Nexus.ShutdownTime = 45
    Nexus.ShutdownOnTeleportError = true

    function Nexus:Send(Command, Payload)
        assert(self.Socket ~= nil, 'websocket is nil')
        assert(self.IsConnected, 'websocket not connected')
        assert(typeof(Command) == 'string', 'Command must be a string, got ' .. typeof(Command))

        if Payload then
            assert(typeof(Payload) == 'table', 'Payload must be a table, got ' .. typeof(Payload))
        end

        local Message = HttpService:JSONEncode {
            Name = Command,
            Payload = Payload
        }

        -- Account Control drops a connection that sends more than this in one message, and everything else on it with it
        assert(#Message <= 256 * 1024, 'the message is too large (at most 256 KB)')

        self.Socket:Send(Message)
    end

    function Nexus:SetAutoRelaunch(Enabled)
        self:Send('SetAutoRelaunch', { Content = Enabled and 'true' or 'false' })
    end
    
    function Nexus:SetPlaceId(PlaceId)
        self:Send('SetPlaceId', { Content = PlaceId })
    end
    
    function Nexus:SetJobId(JobId)
        self:Send('SetJobId', { Content = JobId })
    end

    function Nexus:Echo(Message)
        self:Send('Echo', { Content = Message })
    end

    function Nexus:Log(...)
        local T = {}

        for Index, Value in pairs{ ... } do
            table.insert(T, tostring(Value))
        end

        self:Send('Log', {
            Content = table.concat(T, ' ')
        })
    end

    -- The same as Log, as a warning: it has its own colour and can be filtered
    function Nexus:Warn(...)
        local T = {}

        for Index, Value in pairs{ ... } do
            table.insert(T, tostring(Value))
        end

        self:Send('Log', { Content = table.concat(T, ' '), Kind = 'Warning' })
    end

    -- Cut between two characters: a message that is too long would end this account's connection
    function Nexus.Shorten(Text, Most)
        if #Text <= Most then return Text end

        return (Text:sub(1, Most):gsub('[\192-\255][\128-\191]*$', ''))
    end

    do -- Errors, for the Errors list in the Output tab
        local Waiting, Count = {}, 0 -- by text, for at most a second: a loop can fail thousands of times in it

        local function SendErrors()
            if Nexus.Terminated then return end
            if not Nexus.IsConnected then return task.delay(1, SendErrors) end

            local Errors = Waiting

            Waiting, Count = {}, 0

            for Text, Error in pairs(Errors) do
                pcall(Nexus.Send, Nexus, 'Error', { Text = Text, Trace = Error.Trace, Count = Error.Count })
            end
        end

        -- Shows an error in the list, for scripts that catch their own: Nexus:ReportError(Why)
        function Nexus:ReportError(Error, Trace)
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

        -- An error that Nexus caught for a script. It can go through more than one script on its way, as with
        -- assert(Nexus:Load('Farm')), which may put something in front of it: it still happened once. A script that is started begins with StartsAnew.
        local Told = setmetatable({}, { __mode = 'k' }) -- the last one of each thread

        function Nexus.StartsAnew() Told[coroutine.running()] = nil end

        function Nexus:ScriptFailed(Error)
            local Thread, Text = coroutine.running(), tostring(Error)

            if Told[Thread] and Text:sub(-#Told[Thread]) == Told[Thread] then return end

            Told[Thread] = Text
            self:ReportError(Text)
        end

        -- What no script caught. An error in one of the game's own scripts comes with that script, and is not ours to show.
        pcall(function()
            local Connection

            Connection = game:GetService('ScriptContext').Error:Connect(function(Message, Trace, Script)
                if Nexus.Terminated then return Connection:Disconnect() end
                if Script == nil then Nexus:ReportError(Message, Trace) end
            end)
        end)
    end

    local Kinds = {} -- of the controls this script made, by name: what OnChanged has to make of the text it gets

    function Nexus:CreateElement(ElementType, Name, Content, Size, Margins, Table)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))
        assert(typeof(Content) == 'string', 'string expected on argument #2, got ' .. typeof(Content))

        assert(Name:find'%W' == nil, 'argument #1 cannot contain whitespace')

        if Size then assert(typeof(Size) == 'table' and #Size == 2, 'table with 2 arguments expected on argument #3, got ' .. typeof(Size)) end
        if Margins then assert(typeof(Margins) == 'table' and #Margins == 4, 'table with 4 arguments expected on argument #4, got ' .. typeof(Margins)) end
        
        local Payload = {
            Name = Name,
            Content = Content,
            Size = Size and table.concat(Size, ','),
            Margin = Margins and table.concat(Margins, ',')
        }

        if Table then
            for Index, Value in pairs(Table) do
                Payload[Index] = Value
            end
        end

        Kinds[Name] = ElementType

        self:Send(ElementType, Payload)
    end

    function Nexus:CreateButton(...)
        return self:CreateElement('CreateButton', ...)
    end

    function Nexus:CreateTextBox(...)
        return self:CreateElement('CreateTextBox', ...)
    end

    function Nexus:CreateNumeric(Name, Value, DecimalPlaces, Increment, Size, Margins)
        return self:CreateElement('CreateNumeric', Name, tostring(Value), Size, Margins, { DecimalPlaces = DecimalPlaces, Increment = Increment })
    end

    function Nexus:CreateLabel(...)
        return self:CreateElement('CreateLabel', ...)
    end

    function Nexus:NewLine(...)
        return self:Send('NewLine')
    end

    function Nexus:GetText(Name)
        return self:WaitForMessage('ElementText:', 'GetText', { Name = Name })
    end

    -- A control's name goes into messages and commands, so it is kept to letters and digits
    local function PanelName(Name)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))
        assert(Name ~= '' and Name:find'%W' == nil, 'argument #1 may only have letters and digits')

        return Name
    end

    local function CreateNew(Kind, Name, Payload)
        Payload.Kind, Payload.Name = Kind, PanelName(Name)
        Kinds[Name] = Kind

        Nexus:Send('Panel.Create', Payload)
    end

    -- A switch. Its value is true or false.
    function Nexus:CreateToggle(Name, Text, On)
        CreateNew('CreateToggle', Name, { Text = tostring(Text or Name), Value = tostring(On == true) })
    end

    -- A list to choose from. Its value is the chosen text, at first Selected or else the first option.
    function Nexus:CreateDropdown(Name, Text, Options, Selected)
        assert(typeof(Options) == 'table', 'table expected on argument #3, got ' .. typeof(Options))

        CreateNew('CreateDropdown', Name, { Text = tostring(Text or Name), Options = HttpService:JSONEncode(Options), Value = Selected ~= nil and tostring(Selected) or nil })
    end

    -- A slider for a number. Its value is that number.
    function Nexus:CreateSlider(Name, Text, Minimum, Maximum, Value, Step)
        CreateNew('CreateSlider', Name, { Text = tostring(Text or Name), Minimum = Minimum or 0, Maximum = Maximum or 100, Value = tostring(Value or Minimum or 0), Step = Step or 1 })
    end

    -- A bar from 0 (empty) to 1 (full)
    function Nexus:CreateProgress(Name, Text, Value)
        CreateNew('CreateProgress', Name, { Text = tostring(Text or Name), Value = tostring(Value or 0) })
    end

    -- Changes what a control of this account's script says, its value, or what a list has to choose from. Only the newest
    -- of many quick changes is shown.
    function Nexus:SetText(Name, Text)
        self:Send('Panel.Set', { Name = PanelName(Name), Text = tostring(Text) })
    end

    function Nexus:SetValue(Name, Value)
        self:Send('Panel.Set', { Name = PanelName(Name), Value = tostring(Value) })
    end

    function Nexus:SetOptions(Name, Options)
        self:Send('Panel.Set', { Name = PanelName(Name), Options = HttpService:JSONEncode(Options) })
    end

    -- What OnChanged and OnButtonClick do for it goes too, or a script that keeps making new ones would hold on to them all
    function Nexus:RemoveElement(Name)
        self:Send('Panel.Remove', { Name = PanelName(Name) })

        Kinds[Name] = nil
        self:RemoveCommand('ElementChanged:' .. Name)
        self:RemoveCommand('ButtonClicked:' .. Name)
    end

    -- The value a control has now: true or false for a toggle, a number for a slider or progress bar, otherwise text.
    -- nil and why not when there is none.
    function Nexus:GetValue(Name)
        local Answer = self:Request('Panel.Get', { Name = PanelName(Name) })

        return Answer.Value, Answer.Error
    end

    function Nexus:SetRelaunch(Seconds)
        self:Send('SetRelaunch', { Seconds = Seconds })
    end

    -- Whether the performance command stopped the game from being drawn (Off), and the screenshots being taken (it stays
    -- drawn meanwhile). Kept outside Nexus, as the game stays that way when this script is run again.
    Render = getgenv()._NEXUS_RENDER or { Off = false, Captures = {} }
    getgenv()._NEXUS_RENDER = Render

    -- The performance command stops the game from being drawn while its window is not in front. This has it drawn for a
    -- picture, and returns what ends that again.
    local function Drawn()
        local Capture = {}

        local function Finish()
            if not Render.Captures[Capture] then return end

            Render.Captures[Capture] = nil

            if Render.Off and next(Render.Captures) == nil then RunService:Set3dRenderingEnabled(false) end
        end

        Render.Captures[Capture] = true
        task.delay(50, Finish) -- in case the thread that called this is cancelled meanwhile

        if Render.Off then
            RunService:Set3dRenderingEnabled(true)
            task.wait(0.5)
        end

        return Finish
    end

    -- Tells the user something: in their Discord channel and as a Windows notification, whichever they have set up.
    -- Options may hold Screenshot = true (Discord only). Returns true, or false and why it was not shown. The last result is
    -- a table with Discord, Windows and Screenshot: which of them it was.
    function Nexus:Notify(Text, Options)
        Text = tostring(Text)

        -- Only the first 500 characters are shown, and a message of over 256 KB would end the connection. Not cut inside a character.
        if #Text > 4000 then Text = Text:sub(1, 4000):gsub('[\192-\255]?[\128-\191]*$', '') end

        local Picture = Options and Options.Screenshot == true
        local Finish = Picture and Drawn()
        local Answer = self:Request('Notify', { Text = Text, Screenshot = tostring(Picture) }, 45)

        if Finish then Finish() end

        return Answer.Ok, Answer.Error, { Discord = Answer.Discord == true, Windows = Answer.Windows == true, Screenshot = Answer.Screenshot == true, ScreenshotError = Answer.ScreenshotError }
    end

    -- Takes a picture of this account's own Roblox window. Returns { Data, MediaType, Width, Height }, where Data is the
    -- picture as base64 text, or nil and why not. Options may hold MaxSize (longest side, 1280 by default),
    -- Format ('jpeg' or 'png') and Quality (1 to 100, jpeg only).
    function Nexus:Screenshot(Options)
        Options = Options or {}

        assert(typeof(Options) == 'table', 'Options must be a table, got ' .. typeof(Options))

        local Finish = Drawn()
        local Answer = self:Request('Screenshot', { MaxSize = Options.MaxSize, Format = Options.Format, Quality = Options.Quality }, 45)

        Finish()

        if not Answer.Ok then return nil, Answer.Error end

        return { Data = Answer.Data, MediaType = Answer.MediaType, Width = Answer.Width, Height = Answer.Height }
    end

    -- Working with other accounts. An account needs "Can use other accounts" or "Other accounts can use it"
    -- turned on in Account Control; without it every call below fails with a message saying so.

    Nexus.AccountMessage = Signal.new()      -- (From, Content): another account sent this one a message
    Nexus.Claimed = Signal.new()             -- (By): another account locked this one for itself
    Nexus.Released = Signal.new()            -- (By, Reason): this account is free again
    Nexus.LockLost = Signal.new()            -- (Account, Reason): an account this one held was taken away
                                             --   (Reason 'it never joined': launched, but it did not connect in time)
    Nexus.AccountConnected = Signal.new()    -- (Account, JobId): an account this one holds is in a game and connected
    Nexus.AccountDisconnected = Signal.new() -- (Account): an account this one holds went away
    Nexus.Queued = Signal.new()              -- (Position, For, Ticket): a Claim or Summon with Wait joined the line
    Nexus.AccountReady = Signal.new()        -- (Account, Ready): an account this one holds called Nexus:SetReady
    Nexus.Relaunching = Signal.new()         -- (Account, Reason, RetriesLeft): a launch failed or the account never joined,
                                             --   and it is being launched again

    -- The accounts this one holds that have said they are ready (Nexus:SetReady). Kept up to date from the events.
    Nexus.ReadyAccounts = {}

    Nexus.RequestTimeout = 15

    local Pending, LastRequest = {}, 0 -- the scripts waiting for an answer, by request id

    -- Request ids start with something of this script's own, so an answer meant for an earlier run of it (before a
    -- teleport, say) can never be taken for the answer to one of this run's requests
    local Session = HttpService:GenerateGUID(false):sub(1, 8)

    Nexus.PendingRequests = Pending

    -- Sends a command and waits for Account Control's answer. Returns the answer (a table with Ok and maybe Error).
    function Nexus:Request(Command, Payload, Timeout)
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

                if Waiting then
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
    Nexus.Disconnected:Connect(function()
        for Id, Thread in pairs(table.clone(Pending)) do -- a copy: a script that goes on may ask for the next thing at once
            if Pending[Id] == Thread then
                Pending[Id] = nil

                -- pcall: a script that was stopped while it waited cannot be resumed, and that must not keep the others waiting
                pcall(task.spawn, Thread, { Ok = false, Error = 'Disconnected from Account Control' })
            end
        end
    end)

    -- After a reconnect Account Control has forgotten that this account said it was ready, so say it again
    Nexus.Connected:Connect(function()
        if Nexus.SaidReady then
            pcall(function() Nexus:Send('Hive.Ready', { Ready = 'true' }) end)
        end
    end)

    -- Sends a message to one account by name: text, or a table. The other account gets it from Nexus.AccountMessage.
    function Nexus:SendTo(Account, Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return false, Problem end

        Payload.To = Account

        local Answer = self:Request('Hive.Send', Payload)

        return Answer.Ok, Answer.Error
    end

    -- Sends a message to every other connected account that works with others. Returns how many got it.
    function Nexus:Broadcast(Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return 0, Problem end

        Payload.To = '*'

        local Answer = self:Request('Hive.Send', Payload)

        return Answer.Delivered or 0, Answer.Error
    end

    -- The accounts that work together: a list of { Name, UserId, Group, Alias, Description, Online, Ready, Joining,
    -- JobId, Shared, CanUseOthers, LockedBy, HeldSeconds, SecondsLeft (-1: no limit), Mine, Free, Self }.
    function Nexus:GetAccounts()
        local Answer = self:Request('Hive.Accounts')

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

    -- How long to wait for the answer: a request that may wait in line has no limit of its own (or the launch limit)
    local function Patience(Payload, Usual)
        return Payload.Wait and math.huge or Usual
    end

    -- How long a launch may take before this script stops waiting for the answer: each extra try adds its own time
    local function LaunchTime(Retries)
        return 180 + 120 * math.clamp(tonumber(Retries) or 0, 0, 5)
    end

    -- Locks a free shared account for this one and returns its name, or nil and why not.
    --   Nexus:Claim()                          any free shared account
    --   Nexus:Claim('Name')                    that account
    --   Nexus:Claim({ Group = 'Farmers' })     one whose group, alias or description fits; Match = 'text' looks in all
    --                                          of them and the username. It fits when one of the things asked for fits,
    --                                          or with All = true only when every one does.
    -- Online = false only takes one that is not in a game, true only one that is. Seconds frees it by itself after
    -- that long (claim it again by name to renew).
    --
    -- Wait = true: when every account that fits is in use, wait in line (first come, first served) until one is freed
    -- and locked for this account. The call does not return until then. Wait = 30 gives up after 30 seconds.
    -- Nexus.Queued fires when it joins the line; Nexus:LeaveQueue() from another thread makes it return nil.
    function Nexus:Claim(Who, Options)
        local Payload = Wanted(Who, Options)
        local Answer = self:Request('Hive.Claim', Payload, Patience(Payload))

        if Answer.Ok then return Answer.Account end

        return nil, Answer.Error
    end

    -- Finds a free shared account the same way as Claim, locks it and launches it into a place (this account's own
    -- place and server by default), in one step. One that is not in a game is taken first. Returns its name, or nil
    -- and why not; if it cannot be launched it is freed again. Nexus.AccountConnected fires once it is in the game.
    -- Options (or Who as a table) may hold Wait, as for Claim, and Retries: how many more times (0 to 5) the launch is
    -- tried when it fails or the account never joins. Without Retries the number set in Account Control is used.
    -- Follow = true joins this account through its profile instead, for games that cannot be joined by place and server
    -- (PlaceId and JobId are then not used). It fails with the reason when this account's joins are off.
    function Nexus:Summon(Who, PlaceId, JobId, Options)
        local Payload = Wanted(Who, Options)

        if not PlaceId then PlaceId, JobId = game.PlaceId, JobId or game.JobId end

        Payload.PlaceId, Payload.JobId = tostring(PlaceId), JobId

        local Answer = self:Request('Hive.Summon', Payload, Patience(Payload, LaunchTime(Payload.Retries)))

        if Answer.Ok then return Answer.Account end

        return nil, Answer.Error
    end

    -- Stops waiting in line: every waiting Claim and Summon of this account returns nil, 'You left the line.'
    -- With a ticket (from Nexus.Queued) only that one. Returns how many left.
    function Nexus:LeaveQueue(Ticket)
        local Answer = self:Request('Hive.Leave', { Ticket = Ticket })

        return Answer.Left or 0, Answer.Error
    end

    -- The line, oldest first: a list of { Position, Owner, For, Launch, Mine, Ticket, WaitedSeconds }.
    function Nexus:GetQueue()
        local Answer = self:Request('Hive.Queue')

        return Answer.Waiting or {}, Answer.Error
    end

    -- Frees an account this one holds, or all of them with no name. A freed account's Roblox is closed.
    function Nexus:Release(Account)
        local Answer = self:Request('Hive.Release', { Account = Account })

        if Account then self.ReadyAccounts[Account] = nil else table.clear(self.ReadyAccounts) end

        return Answer.Ok, Answer.Error
    end

    -- Launches an account this one holds into a place (this one's own place and server by default).
    -- Waits until Roblox has been started; Nexus.AccountConnected fires once it is in the game.
    -- Retries: how many more times (0 to 5) it is tried when it fails or the account never joins.
    function Nexus:Launch(Account, PlaceId, JobId, Retries)
        if not PlaceId then PlaceId, JobId = game.PlaceId, JobId or game.JobId end

        local Answer = self:Request('Hive.Launch', { Account = Account, PlaceId = tostring(PlaceId), JobId = JobId, Retries = Retries and tostring(Retries) or nil }, LaunchTime(Retries))

        return Answer.Ok, Answer.Error
    end

    -- For the account that is being used: tells whoever holds it that its script is set up and ready to work
    -- (or with false, that it is not any more). The holder gets Nexus.AccountReady, and Nexus:WaitUntilReady returns.
    function Nexus:SetReady(Ready)
        self.SaidReady = Ready ~= false -- remembered, so it can be said again after a reconnect

        local Answer = self:Request('Hive.Ready', { Ready = Ready == false and 'false' or 'true' })

        return Answer.Ok, Answer.Error
    end

    -- Waits until an account this one holds has said it is ready, for at most Seconds (120 by default).
    -- Returns true, or false and why not: it was taken away, it is not yours, or the time ran out.
    function Nexus:WaitUntilReady(Account, Seconds)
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

                if Each.Mine and Each.Ready then self.ReadyAccounts[Account] = true end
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
    function Nexus:Close(Account)
        local Answer = self:Request('Hive.Close', { Account = Account })

        return Answer.Ok, Answer.Error
    end

    function Nexus:WaitForMessage(Header, Message, Payload)
        if Message then
            task.defer(self.Send, self, Message, Payload)
        end

        local Message

        while true do
            Message = self.MessageReceived:Wait()

            if Message:sub(1, #Header) == Header then
                break
            end
        end

        return Message:sub(#Header + 1)
    end

    function Nexus:Connect(Host, Bypass)
        if not Bypass and self.IsConnected then return 'Ignoring connection request, Nexus is already connected' end

        while true do
            for Index, Connection in pairs(self.Connections) do
                Connection:Disconnect()
            end
        
            table.clear(self.Connections)

            if self.IsConnected then
                self.IsConnected = false
                self.Socket = nil
                self.Disconnected:Fire()
            end

            if self.Terminated then break end

            if not Host then
                Host = RAM_NexusHost or 'localhost:5242'
            end

            local Url = ('ws://%s/Nexus?name=%s&id=%s&jobId=%s'):format(Host, LocalPlayer.Name, LocalPlayer.UserId, game.JobId)

            -- This PC's Account Control key, written into the file by "Get Nexus.lua"; the manager refuses clients without it.
            -- It is made from the web server password, so it changes when that password does.
            if RAM_NexusKey then
                Url = Url .. '&key=' .. HttpService:UrlEncode(RAM_NexusKey)
            end

            -- Which Nexus.lua this is, also written into the file by "Get Nexus.lua": the app says so when it has a newer one
            if RAM_NexusBuild then
                Url = Url .. '&build=' .. HttpService:UrlEncode(RAM_NexusBuild)
            end

            if RAM_NexusUpdates then
                Url = Url .. '&updates=1'
            end

            local Success, Socket = pcall(WSConnect, Url)

            if not Success then task.wait(12) continue end

            local Opened = os.clock()

            self.Socket = Socket
            self.IsConnected = true

            table.insert(self.Connections, Socket.OnMessage:Connect(function(Message)
                self.MessageReceived:Fire(Message)
            end))

            table.insert(self.Connections, Socket.OnClose:Connect(function()
                self.IsConnected = false
                self.Disconnected:Fire()
            end))

            self.Connected:Fire()

            while self.IsConnected do
                local Success, Error = pcall(self.Send, self, 'ping')

                if not Success or self.Terminated then
                    break
                end

                task.wait(1)
            end

            -- A connection that ends straight away was refused (an old key, a changed password, an account that is not in
            -- Account Control). Trying again at once, over and over, would only hammer the manager.
            if not self.Terminated and os.clock() - Opened < 5 then task.wait(12) end
        end
    end

    function Nexus:Stop()
        if self.AntiAfkConnection then
            self.AntiAfkConnection:Disconnect()
            self.AntiAfkConnection = nil
        end

        self.IsConnected = false
        self.Terminated = true
        self.Disconnected:Fire()

        if self.Socket then
            pcall(function() self.Socket:Close() end)
        end
    end

    function Nexus:AddCommand(Name, Function)
        self.Commands[Name] = Function
    end

    function Nexus:RemoveCommand(Name)
        self.Commands[Name] = nil
    end

    function Nexus:OnButtonClick(Name, Function)
        self:AddCommand('ButtonClicked:' .. Name, Function)
    end

    -- Calls the function with the new value when the user changes a control (not when a script does)
    function Nexus:OnChanged(Name, Function)
        assert(typeof(Function) == 'function', 'function expected on argument #2, got ' .. typeof(Function))

        self:AddCommand('ElementChanged:' .. Name, function(Value)
            if Kinds[Name] == 'CreateToggle' then Value = Value == 'true' elseif Kinds[Name] == 'CreateSlider' then Value = tonumber(Value) end

            Function(Value)
        end)
    end

    Nexus.MessageReceived:Connect(function(Message)
        local S = Message:find(' ')

        -- A button can have spaces in its name. Other values of controls with spaces come as hive:changed
        if S and not (Message:sub(1, 14) == 'ButtonClicked:' and Nexus.Commands[Message]) then
            -- The name as sent first, then in lower case: built-in commands are lower case, a script's own may not be.
            local Command, Message = Message:sub(1, S - 1), Message:sub(S + 1)

            -- A click on "Farm x" is not one on "Farm": another account's script may have made that button
            if Command:sub(1, 14) == 'ButtonClicked:' then return end
            if not Nexus.Commands[Command] then Command = Command:lower() end

            if Nexus.Commands[Command] then
                local Success, Error = pcall(Nexus.Commands[Command], Message)

                if not Success and Error then
                    Nexus:ScriptFailed(Error)
                end
            end
        elseif Nexus.Commands[Message] then
            local Success, Error = pcall(Nexus.Commands[Message], Message)

            if not Success and Error then
                Nexus:ScriptFailed(Error)
            end
        end
    end)
end

do -- Default Commands
    -- The user changed a control with spaces in its name: without this, nobody could tell where the name ends
    Nexus:AddCommand('hive:changed', function(Message)
        local Changed = HttpService:JSONDecode(Message)
        local Command = Nexus.Commands['ElementChanged:' .. Changed.Name]

        if Command then Command(Changed.Value) end
    end)

    -- These (and hive:antiafk below) only ever come from Account Control itself; other accounts cannot send them
    local Pending = Nexus.PendingRequests

    Nexus:AddCommand('hive:reply', function(Message)
        local Answer = HttpService:JSONDecode(Message)
        local Thread = Answer.Id and Pending[Answer.Id]

        -- A lock for a script that was stopped, or gave up, while it waited for it: the next in line can have it (a job has a Turn too)
        if Answer.Turn and not Answer.Job and (not Thread or coroutine.status(Thread) == 'dead') then
            Pending[Answer.Id] = nil

            return Nexus:Send('Hive.Lock.Free', { Turn = Answer.Turn })
        end

        if Thread then
            Pending[Answer.Id] = nil

            -- A job for a script that was stopped while it waited for one: another account can do it
            if Answer.Token and coroutine.status(Thread) == 'dead' then return Nexus:Send('Hive.Jobs.Cancel', { Token = Answer.Token }) end

            pcall(task.spawn, Thread, Answer)
        end
    end)

    Nexus:AddCommand('hive:message', function(Message)
        local Sent = HttpService:JSONDecode(Message)

        Nexus.AccountMessage:Fire(Sent.From, Sent.Content)
    end)

    Nexus:AddCommand('hive:event', function(Message)
        local Event = HttpService:JSONDecode(Message)

        if Event.Event == 'Claimed' then Nexus.Claimed:Fire(Event.By)
        elseif Event.Event == 'Released' then
            Nexus.SaidReady = nil -- ready was for the account that held this one; the next one is told afresh
            Nexus.Released:Fire(Event.By, Event.Reason)
        elseif Event.Event == 'LockLost' then
            Nexus.ReadyAccounts[Event.Account] = nil
            Nexus.LockLost:Fire(Event.Account, Event.Reason)
        elseif Event.Event == 'AccountConnected' then Nexus.AccountConnected:Fire(Event.Account, Event.JobId)
        elseif Event.Event == 'AccountDisconnected' then
            Nexus.ReadyAccounts[Event.Account] = nil -- it says so again once its script is set up again
            Nexus.AccountDisconnected:Fire(Event.Account)
        elseif Event.Event == 'AccountReady' then
            Nexus.ReadyAccounts[Event.Account] = Event.Ready and true or nil
            Nexus.AccountReady:Fire(Event.Account, Event.Ready)
        elseif Event.Event == 'Relaunching' then Nexus.Relaunching:Fire(Event.Account, Event.Reason, Event.RetriesLeft)
        elseif Event.Event == 'Queued' then Nexus.Queued:Fire(Event.Position, Event.For, Event.Ticket) end
    end)

    -- Anti-AFK (Settings page in the manager): keeps this account from being kicked after 20 idle minutes, from inside the
    -- game, so its window never has to be touched. The manager only treats the account as covered once this answers.
    Nexus:AddCommand('hive:antiafk', function(Message)
        if Nexus.AntiAfkConnection then
            Nexus.AntiAfkConnection:Disconnect()
            Nexus.AntiAfkConnection = nil
        end

        local On = Message == 'on'

        if On then
            local VirtualUser = game:GetService'VirtualUser'

            Nexus.AntiAfkConnection = LocalPlayer.Idled:Connect(function()
                pcall(function()
                    VirtualUser:CaptureController()
                    VirtualUser:ClickButton2(Vector2.new())
                end)
            end)
        end

        Nexus:Send('AntiAfk', { Content = On and 'on' or 'off' })
    end)

    -- Makes a script from its text; what it prints and warns goes to the Output tab. Returns nil and why, when it has a mistake in it.
    local function Compile(Code, Name)
        local Function, Error = loadstring(Code, Name)

        if not Function then return nil, Error end

        local Env = getfenv(Function)

        Env.Player = LocalPlayer
        -- pcall: without a connection the line is lost, but the script goes on
        Env.print = function(...) pcall(Nexus.Log, Nexus, ...) end
        Env.warn = function(...) pcall(Nexus.Warn, Nexus, ...) end

        if newcclosure then Env.print, Env.warn = newcclosure(Env.print), newcclosure(Env.warn) end

        return Function
    end

    Nexus:AddCommand('execute', function(Message)
        local Function, Error = Compile(Message, '=Executor')

        if Function then
            Nexus.StartsAnew()

            local S, E = pcall(Function)

            if not S then
                Nexus:ScriptFailed(E)
            end
        else
            Nexus:ScriptFailed(Error)
        end
    end)

    -- Runs a script that is saved in the Executor tab, always its newest version, with whatever comes after the name as its ...
    -- Returns true and what the script returned, or false and why.
    function Nexus:Load(Name, ...)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))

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
    function Nexus:GetScripts()
        local Answer = self:Request('Script.List')

        return Answer.Scripts, Answer.Error
    end

    Nexus:AddCommand('teleport', function(Message)
        local S = Message:find(' ')
        local PlaceId, JobId = S and Message:sub(1, S - 1) or Message, S and Message:sub(S + 1)
        
        if JobId then
            TeleportService:TeleportToPlaceInstance(tonumber(PlaceId), JobId)
        else
            TeleportService:Teleport(tonumber(PlaceId))
        end
    end)

    Nexus:AddCommand('rejoin', function(Message)
        TeleportService:TeleportToPlaceInstance(game.PlaceId, game.JobId)
    end)

    Nexus:AddCommand('mute', function()
        if (UGS.MasterVolume - OldVolume) > 0.01 then
            OldVolume = UGS.MasterVolume
        end

        UGS.MasterVolume = 0
    end)

    Nexus:AddCommand('unmute', function()
        UGS.MasterVolume = OldVolume
    end)

    Nexus:AddCommand('performance', function(Message)
        if _PERF then return end
        
        _PERF = true
        _TARGETFPS = 8

        if Message and tonumber(Message) then
            _TARGETFPS = tonumber(Message)
        end

        local OldLevel = settings().Rendering.QualityLevel

        Render.Off = true -- Nexus:Screenshot turns it on for a moment
        if next(Render.Captures) == nil then RunService:Set3dRenderingEnabled(false) end
        settings().Rendering.QualityLevel = 1

        InputService.WindowFocused:Connect(function()
            Render.Off = false
            RunService:Set3dRenderingEnabled(true)
            settings().Rendering.QualityLevel = OldLevel
            setfpscap(60)
        end)

        InputService.WindowFocusReleased:Connect(function()
            OldLevel = settings().Rendering.QualityLevel

            Render.Off = true
            if next(Render.Captures) == nil then RunService:Set3dRenderingEnabled(false) end -- else Nexus:Screenshot does it when it is done
            settings().Rendering.QualityLevel = 1
            setfpscap(_TARGETFPS)
        end)

        setfpscap(_TARGETFPS)
    end)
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
    function Nexus.Encode(Value)
        local Problem = Unsendable(Value, 0, {})

        if Problem then return nil, Problem end

        local Success, Json = pcall(HttpService.JSONEncode, HttpService, Value)

        if not Success then return nil, tostring(Json) end
        if #Json > MaxValue then return nil, ('the value is too large (at most %d KB)'):format(MaxValue / 1024) end

        return Json
    end

    -- A message as it is sent: a table keeps being one, anything else becomes text
    function Nexus.Letter(Message)
        if typeof(Message) ~= 'table' then return { Content = tostring(Message) } end

        local Json, Problem = Nexus.Encode(Message)

        if not Json then return nil, Problem end

        return { Content = Json, Table = 'true' }
    end
end

do -- Shared memory: values that all accounts working together can read, change and watch
    local Shared = {}

    Nexus.Shared = Shared

    local Watching = {} -- by key (or 'Beginning*'): { Callbacks = { [Connection] = Function }, Version, Accepted }

    local function Ask(Command, Payload)
        return Nexus:Request('Hive.Shared.' .. Command, Payload)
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
            Json, Problem = Nexus.Encode(Value)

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
        assert(typeof(Function) == 'function', 'function expected, got ' .. typeof(Function))

        local Answer = Ask('Get', { Key = Key })

        for Try = 1, 25 do
            if not Answer.Ok then return nil, Answer.Error end

            local New = Function(Answer.Value)

            if New == nil then return Answer.Value end

            local Json, Problem = Nexus.Encode(New)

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
        assert(typeof(Key) == 'string', 'string expected on argument #1, got ' .. typeof(Key))
        assert(typeof(Callback) == 'function', 'function expected on argument #2, got ' .. typeof(Callback))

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

                pcall(Nexus.Send, Nexus, 'Hive.Shared.Unwatch', { Key = Key })
            end
        end

        if (not Watch.Accepted or Watch.Waiting) and Nexus.IsConnected then -- otherwise as soon as it is connected
            local Success, Error = Subscribe(Key, Watch)

            if not Success and Nexus.IsConnected then
                Connection:Disconnect()

                return nil, Error
            end

            Waiting = Error
        end

        return Connection, Waiting
    end

    Nexus:AddCommand('hive:shared', function(Message)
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

    Nexus.Connected:Connect(function()
        for Key, Watch in pairs(table.clone(Watching)) do
            task.spawn(Subscribe, Key, Watch)
        end
    end)
end

do -- Questions between accounts, and channels
    local Handlers = {}

    -- Answers what other accounts ask for by this name: the function gets (From, Data) and what it returns is the answer.
    -- One function per name; nil takes it away.
    function Nexus:Handle(Name, Function)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))
        assert(Function == nil or typeof(Function) == 'function', 'function expected on argument #2, got ' .. typeof(Function))

        Handlers[Name] = Function
    end

    -- Asks another account something and waits for its answer, for at most Seconds (15 by default, 600 at most).
    -- Returns the answer, or nil and why there is none. (An answer may be nil too: then there is no second result.)
    function Nexus:Ask(Account, Name, Data, Seconds)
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

    Nexus:AddCommand('hive:ask', function(Message)
        local Question = HttpService:JSONDecode(Message)
        local Handler = Handlers[Question.Name]

        local function Answer(Payload)
            Payload.Ticket = Question.Ticket

            if not pcall(Nexus.Send, Nexus, 'Hive.Answer', Payload) then -- a very long error, or one that is not text
                pcall(Nexus.Send, Nexus, 'Hive.Answer', { Ticket = Question.Ticket, Ok = 'false', Error = 'the answer could not be sent' })
            end
        end

        if not Handler then
            return Answer { Ok = 'false', Error = ('%s does not answer to %s'):format(LocalPlayer.Name, Question.Name) }
        end

        task.spawn(function() -- the function may take its time; other messages go on meanwhile
            local Success, Result = pcall(Handler, Question.From, Question.Data)

            if not Success then
                local Error = tostring(Result)

                return Answer { Ok = 'false', Error = Nexus.Shorten(Error, 1000) }
            end
            if Result == nil then return Answer { Ok = 'true' } end

            local Json, Problem = Nexus.Encode(Result)

            if not Json then return Answer { Ok = 'false', Error = 'the answer could not be sent: ' .. Problem } end

            Answer { Ok = 'true', Data = Json }
        end)
    end)

    local Channels = {} -- by name in lower case: { Channel, Callbacks = { [Connection] = Function } }

    -- A channel by its name: messages for whoever listens to it. Channel:Send(Message), Channel:OnMessage(Function).
    function Nexus:Channel(Name)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))

        local Key, Channel = Name:lower(), { Name = Name }

        -- Sends text or a table to every other account that listens. Returns how many got it (0 and why, when it failed).
        function Channel:Send(Message)
            local Payload, Problem = Nexus.Letter(Message)

            if not Payload then return 0, Problem end

            Payload.Channel = Name

            local Answer = Nexus:Request('Hive.Channel.Send', Payload)

            return Answer.Delivered or 0, Answer.Error
        end

        -- Calls the function with (From, Message) for each message. Returns a connection with Disconnect, or nil and why not.
        -- While the account may not work with others yet, a second result says so; it listens as soon as it may.
        function Channel:OnMessage(Callback)
            assert(typeof(Callback) == 'function', 'function expected on argument #1, got ' .. typeof(Callback))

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

                    pcall(Nexus.Send, Nexus, 'Hive.Channel.Leave', { Channel = Name })
                end
            end

            -- Also when another function listens already: joining twice does no harm, and that one may still be waiting to hear it cannot
            if Nexus.IsConnected then -- otherwise as soon as it is connected
                local Answer = Nexus:Request('Hive.Channel.Join', { Channel = Name })

                if not Answer.Ok and Nexus.IsConnected then
                    Connection:Disconnect()

                    return nil, Answer.Error
                end

                Waiting = Answer.Waiting
            end

            return Connection, Waiting
        end

        return Channel
    end

    Nexus:AddCommand('hive:channel', function(Message)
        local Sent = HttpService:JSONDecode(Message)
        local Listened = Channels[Sent.Channel:lower()]

        if not Listened then return end

        for _, Callback in pairs(table.clone(Listened.Callbacks)) do
            task.spawn(Callback, Sent.From, Sent.Content)
        end
    end)

    Nexus.Connected:Connect(function()
        for _, Listened in pairs(Channels) do
            pcall(Nexus.Send, Nexus, 'Hive.Channel.Join', { Channel = Listened.Name })
        end
    end)
end

do -- Jobs: work that accounts share out between them
    local Jobs = {}

    Nexus.Jobs = Jobs

    -- (Info): a job this account added is over. Info: Id, Queue, Data, Ok, By and Result, or Reason when it was given up on
    Jobs.Finished = Signal.new()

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

        local Answer = Nexus:Request('Hive.Jobs.' .. Command, Payload)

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
            Json, Problem = Nexus.Encode(Result)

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
            Json, Problem = Nexus.Encode(Data)

            if not Json then return nil, Problem end
        end

        Options = Options or {}

        local After = Options.After

        if type(After) == 'table' then
            local Fine, Ids = pcall(table.concat, After, ',') -- not when one of them is nil, because it could not be added

            if not Fine then return nil, 'After must be what Nexus.Jobs:Add returned, or a list of those.' end

            After = Ids
        end

        local Answer = Nexus:Request('Hive.Jobs.Add', {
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
        local Answer = Nexus:Request('Hive.Jobs.Take', { Queue = Queue, Wait = Wait, Seconds = Options.Seconds, Token = Token }, Wait + 15)

        if Answer.Job then return Made(Answer) end
        if Answer.TimedOut then pcall(Nexus.Send, Nexus, 'Hive.Jobs.Cancel', { Token = Token }) end

        return nil, Answer.Error
    end

    -- The jobs this account still has from before its script started again (a teleport, a rejoin)
    function Jobs:Mine()
        local Answer, List = Nexus:Request('Hive.Jobs.Mine'), {}

        for _, About in ipairs(Answer.Jobs or {}) do List[#List + 1] = Made(About) end

        return List, Answer.Error
    end

    -- Forgets a job by its id, whoever has it, and those that wait for it. False when it was over already.
    function Jobs:Remove(Id)
        local Answer = Nexus:Request('Hive.Jobs.Remove', { Job = Id })

        return Answer.Removed == true, Answer.Error
    end

    -- How many jobs can be taken now, how many are being done, what went wrong, and how many cannot be taken yet
    function Jobs:Count(Queue)
        local Answer = Nexus:Request('Hive.Jobs.Count', { Queue = Queue })

        return Answer.Waiting or 0, Answer.Taken or 0, Answer.Error, Answer.Later or 0
    end

    -- Forgets the jobs of the queue that nobody has taken yet. Returns how many.
    function Jobs:Clear(Queue)
        local Answer = Nexus:Request('Hive.Jobs.Clear', { Queue = Queue })

        return Answer.Count or 0, Answer.Error
    end

    Nexus:AddCommand('hive:job', function(Message)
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
    Nexus.Connected:Connect(function()
        for Id, Mine in pairs(table.clone(Held)) do
            task.spawn(function()
                local Unsent = Mine.Unsent

                if Unsent then
                    if Tell(Mine, Unsent.Command, Unsent.Payload) then Mine.Unheard = Unsent.Command end

                    return
                end

                local Answer = Nexus:Request('Hive.Jobs.Keep', { Job = Id, Turn = Mine.Turn })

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
    function Nexus:SaveState(Value, Name)
        if Value == nil then return self:ClearState(Name) end

        local Json, Problem = self.Encode(Value)

        if not Json then return false, Problem end

        local Answer = self:Request('State.Save', { Name = Name, Value = Json })

        return Answer.Ok, Answer.Error
    end

    -- What was saved last, or nil. A second result means it could not be read, not that there is nothing.
    function Nexus:GetState(Name)
        local Answer = self:Request('State.Get', { Name = Name })

        return Answer.Value, Answer.Error
    end

    function Nexus:ClearState(Name)
        local Answer = self:Request('State.Clear', { Name = Name })

        return Answer.Ok, Answer.Error
    end
end

do -- Stats: figures this account's script shows in the Stats tab
    local MostStats = 30 -- as many as Account Control shows of one account
    local Shown, Amount, Changed, Planned = {}, 0, {}, false
    local Sent = {} -- the names Account Control has
    local Nothing = {} -- in Changed: this one was taken away

    -- The first Most bytes, without half a letter at the end
    local function Cut(Text, Most)
        if #Text <= Most then return Text end

        while Most > 0 and Text:byte(Most + 1) >= 128 and Text:byte(Most + 1) < 192 do Most = Most - 1 end

        return Text:sub(1, Most)
    end

    local function Json(Value)
        local Success, Text = pcall(HttpService.JSONEncode, HttpService, Value)

        if Success then return Text end

        Success, Text = pcall(HttpService.JSONEncode, HttpService, (tostring(Value):gsub('[\128-\255]', '?'))) -- text that is not UTF-8

        return Success and Text or nil
    end

    local function Tell()
        if not Nexus.IsConnected or next(Changed) == nil then return end -- all of them are sent on connecting

        -- Written out here: a value that was taken away is null, which a table cannot hold
        local All, Parts, Size, Failed = Changed, {}, 0, false

        Changed = {}

        local function SendParts()
            if #Parts > 0 and not pcall(Nexus.Send, Nexus, 'Stats', { Stats = '{' .. table.concat(Parts, ',') .. '}' }) then Failed = true end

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
    function Nexus:SetStat(Name, Value)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))

        if typeof(Value) == 'number' and (Value ~= Value or Value == math.huge or Value == -math.huge) then Value = tostring(Value) end
        if Value ~= nil and typeof(Value) ~= 'number' and typeof(Value) ~= 'boolean' then Value = Cut(tostring(Value), 400) end

        Name = Cut(Name, 160)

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
    function Nexus:SetStats(Values)
        for Name, Value in pairs(Values) do self:SetStat(Name, Value) end
    end

    Nexus.Connected:Connect(function()
        for Name, Value in pairs(Shown) do Changed[Name] = Value end

        Tell()
    end)
end

do -- Finding servers, and waiting for each other
    -- The public servers of a place with room in them, emptiest first: a list of { JobId, Players, MaxPlayers, Ping }, or nil
    -- and why not. Options, all of them optional: PlaceId (this place), MinPlayers, MaxPlayers, FreeSlots (1), MaxPing,
    -- Limit (25, at most 100), Fullest (true: fullest first). The server this account is in is left out.
    function Nexus:GetServers(Options)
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
    function Nexus:Barrier(Name, Count, Seconds)
        Seconds = math.clamp(tonumber(Seconds) or 600, 1, 3600)

        local Payload, Thread, Done = { Name = Name, Count = Count, Seconds = Seconds }, coroutine.running(), false

        -- A script that is stopped while it waits must not be counted on: the others would go on without it
        task.delay(0.5, function()
            while not Done do
                if coroutine.status(Thread) == 'dead' then
                    pcall(self.Send, self, 'Hive.Barrier.Leave', { Name = Name, Waiting = Payload.Id })
                    return
                end

                task.wait(0.5)
            end
        end)

        local Answer = self:Request('Hive.Barrier', Payload, Seconds + 10) -- Account Control gives up first

        Done = true

        if Answer.Ok then return true, Answer.Place end

        return false, Answer.Error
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
    function Nexus:Leader(Name)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))

        local Team = Teams[Name]

        if not Team then
            Team = { Name = Name, Term = 0, Callbacks = {} }
            Teams[Name] = Team

            -- Whether this account leads now. Never while it is not connected: another one leads by then.
            function Team:IsLeader()
                return Nexus.IsConnected == true and self.Leader == LocalPlayer.Name
            end

            -- The name of the account that leads, or nil while there is none
            function Team:GetLeader()
                return self.Leader
            end

            -- Calls the function with (Leader, IsMe) now, if there is a leader, and each time another one leads. Leader is nil
            -- when there is none, such as when the connection is lost. Returns a connection with Disconnect.
            function Team:OnChange(Callback)
                assert(typeof(Callback) == 'function', 'function expected on argument #1, got ' .. typeof(Callback))

                local Connection = {}

                self.Callbacks[Connection] = Callback

                function Connection.Disconnect() Team.Callbacks[Connection] = nil end

                if self.Leader then task.spawn(Callback, self.Leader, self.Leader == LocalPlayer.Name) end

                return Connection
            end

            -- Lets another account lead; this one goes to the end of the line. Returns true, or false and why not.
            function Team:Pass()
                local Answer = Nexus:Request('Hive.Leader.Pass', { Name = Name })

                return Answer.Ok, Answer.Error
            end

            -- Leaves: this account does not lead any more, and never takes over
            function Team:Leave()
                if Teams[Name] ~= self then return end

                Teams[Name] = nil

                LeaderIs(self, nil)
                pcall(Nexus.Send, Nexus, 'Hive.Leader.Leave', { Name = Name })
            end
        end

        if not Nexus.IsConnected then return Team end -- it joins as soon as it is connected

        local Answer = Nexus:Request('Hive.Leader.Join', { Name = Name })

        if not Answer.Ok and Nexus.IsConnected then
            Team:Leave()

            return nil, Answer.Error
        end

        return Team, Answer.Waiting
    end

    Nexus:AddCommand('hive:leader', function(Message)
        local Change = HttpService:JSONDecode(Message)
        local Team = Teams[Change.Name]

        if Team then LeaderIs(Team, Change.Leader, Change.Term) end
    end)

    -- Runs the function while no other script has the lock of that name, and waits for its turn first. Returns true and what
    -- the function returned, or false and why: it did not come free in time, or the function ran into an error.
    -- Options: Wait (seconds; 0 does not wait, without it there is no limit) and Places (how many may at once, 1).
    -- The function gets a function that says whether the lock is still held: it is lost with the connection.
    function Nexus:Lock(Name, Function, Options)
        assert(typeof(Name) == 'string', 'string expected on argument #1, got ' .. typeof(Name))
        assert(typeof(Function) == 'function', 'function expected on argument #2, got ' .. typeof(Function))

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
        task.delay(0.5, function()
            while not Turn.Done do
                if coroutine.status(Turn.Thread) == 'dead' then
                    if Turn.Ticket then return Free() end

                    self.PendingRequests[Payload.Id] = nil -- no answer comes any more
                    pcall(self.Send, self, 'Hive.Lock.Leave', { Name = Name, Waiting = Payload.Id })
                    return
                end

                task.wait(0.5)
            end
        end)

        local Answer = self:Request('Hive.Lock', Payload, Seconds and Seconds + 10 or math.huge) -- Account Control gives up first

        if not Answer.Ok then
            Turn.Done = true

            return false, Answer.Error
        end

        Turn.Ticket = Answer.Turn
        Turns[Turn.Ticket] = Turn

        local Results = table.pack(pcall(Function, function() return Turns[Turn.Ticket] == Turn end))

        Turn.Done = true

        Free()

        if not Results[1] then return false, tostring(Results[2]) end

        return table.unpack(Results, 1, Results.n)
    end

    -- Account Control took the lock away: this account was silent for too long, or may not work with others any more
    Nexus:AddCommand('hive:turnover', function(Ticket) Turns[Ticket] = nil end)

    Nexus.Disconnected:Connect(function()
        for Ticket in pairs(table.clone(Turns)) do Turns[Ticket] = nil end

        for _, Team in pairs(table.clone(Teams)) do
            Team.Term = 0 -- a restarted Account Control counts from the beginning

            LeaderIs(Team, nil)
        end
    end)

    Nexus.Connected:Connect(function()
        for Name in pairs(table.clone(Teams)) do
            task.spawn(Nexus.Request, Nexus, 'Hive.Leader.Join', { Name = Name })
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
        local Answer = Nexus:Request('Settings.Open', { Script = Settings.Name, List = Settings.List })

        if Answer.Ok then Take(Settings, Answer.Values, Answer.Round) end
        if Answer.TimedOut then task.spawn(Open, Settings) end -- Roblox may only have been busy: without its values it would stay at the defaults

        return Answer
    end

    -- Lists what can be set about a script: { { Name = 'SellAt', Default = 50000, Text = 'Sell at', Min = 0, Max = 1e6, Step = 1000 }, ... }
    -- A Default of true or false makes a switch, a number a number box, text a text box, and with Options a list to choose from.
    -- Returns the settings. Until Account Control has answered, or when it refuses (a second result says why), they are the defaults.
    function Nexus:Settings(Script, List)
        assert(typeof(Script) == 'string', 'string expected on argument #1, got ' .. typeof(Script))
        assert(typeof(List) == 'table', 'table expected on argument #2, got ' .. typeof(List))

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
                assert(typeof(Callback) == 'function', 'function expected on argument #1, got ' .. typeof(Callback))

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

        if not Nexus.IsConnected then return Settings end -- asked for as soon as it is connected

        return Settings, Open(Settings).Error
    end

    Nexus:AddCommand('hive:settings', function(Message)
        local Change = HttpService:JSONDecode(Message)

        if Opened[Change.Script] then Take(Opened[Change.Script], Change.Values, Change.Round) end
    end)

    Nexus.Connected:Connect(function()
        for _, Settings in pairs(table.clone(Opened)) do
            Settings.Round = 0 -- a restarted Account Control counts from the beginning

            task.spawn(Open, Settings)
        end
    end)
end

do -- Talking to the scripts that run in the account manager
    -- Sends text or a table to the scripts in the Scripts tab that listen with OnMessage. Returns true, or false and why not.
    function Nexus:TellManager(Message)
        local Payload, Problem = self.Letter(Message)

        if not Payload then return false, Problem end

        local Answer = self:Request('TellManager', Payload)

        return Answer.Ok, Answer.Error
    end
end

do -- Connections
    GuiService.ErrorMessageChanged:Connect(function()
        if NoShutdown then return end

        local Code = GuiService:GetErrorCode().Value

        if Code >= Enum.ConnectionError.DisconnectErrors.Value then
            if not Nexus.ShutdownOnTeleportError and Code > Enum.ConnectionError.PlacelaunchOtherError.Value then
                return
            end
            
            task.delay(Nexus.ShutdownTime, game.Shutdown, game)
        end
    end)
end

local GEnv = getgenv()
GEnv.Nexus = Nexus
GEnv.performance = Nexus.Commands.performance -- fix the sirmeme error so that people stop being annoying saying "omg performance() doesnt work" (https://youtu.be/vVfg9ym2MNs?t=389)

if not Nexus_Version then
    Nexus:Connect()
end
