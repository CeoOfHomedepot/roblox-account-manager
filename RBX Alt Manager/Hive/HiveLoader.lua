local RAM_HiveUpdates = true -- false when Account Control was there but its newest script could not be used

do -- Runs the newest Hive.lua, which Account Control on your PC hands over. Without it, the copy below runs
    -- Each script tool has its websockets in a place of its own
    local Connect = syn and syn.websocket and syn.websocket.connect

    if not Connect and Krnl then
        local Until = os.clock() + 10 -- it can put them there after the scripts have started

        while not Krnl.WebSocket and os.clock() < Until do task.wait(0.1) end

        Connect = Krnl.WebSocket and Krnl.WebSocket.connect
    end

    if not Connect and WebSocket then Connect = WebSocket.connect end

    local Socket, Answer
    local Done = Connect == nil
    local GaveUp = false

    if Connect then
        task.spawn(function()
            local Url = ('ws://%s/Hive?get=script&build=%s&key=%s'):format(RAM_HiveHost, RAM_HiveBuild, RAM_HiveKey)
            local Success, Opened = pcall(Connect, Url)

            if not Success or not Opened then Done = true return end
            if GaveUp then pcall(function() Opened:Close() end) return end

            Socket = Opened
            Socket.OnMessage:Connect(function(Message) Answer = Answer or Message Done = true end)
            Socket.OnClose:Connect(function() Done = true end)

            if not pcall(function() Socket:Send('script') end) then Done = true end
        end)
    end

    local Until = os.clock() + 8

    while not Done and os.clock() < Until do task.wait() end

    local TooSlow = not Done -- before the socket is closed, which counts as done too

    GaveUp = true

    if Socket then
        pcall(function() Socket:Close() end)

        local Header, Newest = 'hive:script ', nil

        if Answer and Answer:sub(1, #Header) == Header then
            local Line = Answer:find('\n', 1, true)
            local Success, Chunk = pcall(loadstring, Answer:sub(Line + 1), 'Hive.lua')

            if Success and Chunk then
                Newest = Chunk
                RAM_HiveBuild = Answer:sub(#Header + 1, Line - 1)
            end
        end

        if Newest then
            Answer = nil -- the script that runs now never returns, and its whole text would stay in memory with it

            return Newest(RAM_HiveHost, RAM_HiveKey, RAM_HiveBuild, true)
        end

        RAM_HiveUpdates = TooSlow or Answer == 'hive:same' -- too slow this once: the next join gets it
    end
end

