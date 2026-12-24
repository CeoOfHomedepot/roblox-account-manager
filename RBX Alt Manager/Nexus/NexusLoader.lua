local RAM_NexusUpdates = true -- false when Account Control was there but its newest script could not be used

do -- Runs the newest Nexus.lua, which Account Control on your PC hands over. Without it, the copy below runs
    local Connect = syn and syn.websocket.connect or
        (Krnl and (function() repeat task.wait() until Krnl.WebSocket and Krnl.WebSocket.connect return Krnl.WebSocket.connect end)()) or
        WebSocket and WebSocket.connect

    local Socket, Answer
    local Done = Connect == nil
    local GaveUp = false

    if Connect then
        task.spawn(function()
            local Url = ('ws://%s/Nexus?get=script&build=%s&key=%s'):format(RAM_NexusHost, RAM_NexusBuild, RAM_NexusKey)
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

        local Header, Newest = 'nexus:script ', nil

        if Answer and Answer:sub(1, #Header) == Header then
            local Line = Answer:find('\n', 1, true)
            local Success, Chunk = pcall(loadstring, Answer:sub(Line + 1), 'Nexus.lua')

            if Success and Chunk then
                Newest = Chunk
                RAM_NexusBuild = Answer:sub(#Header + 1, Line - 1)
            end
        end

        if Newest then return Newest(RAM_NexusHost, RAM_NexusKey, RAM_NexusBuild, true) end

        RAM_NexusUpdates = TooSlow or Answer == 'nexus:same' -- too slow this once: the next join gets it
    end
end

