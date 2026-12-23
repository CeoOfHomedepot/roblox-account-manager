-- seed: team
-- Listening while the account may not work with others yet, and controls with spaces in their name, through the real Nexus.lua
Ids = { gamma = 103, alpha = 101 }

local gamma = Client('gamma').Nexus

local watch, why = gamma.Shared:OnChange('Boss', function() end)
check('OnChange gives a connection, and says what it waits for', watch and watch.Disconnect and why and why:find('not allowed'), why)
local again, still = gamma.Shared:OnChange('Boss', function() end)
check('a second one on the same key says so too', again and still and still:find('not allowed'), still)
again:Disconnect()
local listening, reason = gamma:Channel('news'):OnMessage(function() end)
check('so does a channel', listening and listening.Disconnect and reason and reason:find('not allowed'), reason)
watch:Disconnect() listening:Disconnect()

local clicked, short, value, other = 0, 0, nil, nil
gamma:OnButtonClick('My Button', function() clicked = clicked + 1 end)
gamma:OnButtonClick('My', function() short = short + 1 end)
gamma.MessageReceived:Fire('ButtonClicked:My Button')
check('a click on a button with a space in its name', clicked == 1 and short == 0)
gamma.MessageReceived:Fire('ButtonClicked:My')
check('and on one without', clicked == 1 and short == 1)
gamma:OnChanged('My Box', function(v) value = v end)
gamma:OnChanged('My', function(v) other = v end)
gamma.MessageReceived:Fire('hive:changed {"Name":"My Box","Value":"a b"}')
check('its new value, with spaces too', value == 'a b' and other == nil, value)
gamma.MessageReceived:Fire('ElementChanged:My c d')
check('and that of one without', value == 'a b' and other == 'c d', other)
gamma.MessageReceived:Fire('ElementChanged:My Box')
check('a value that makes it look like the other one is still its own', value == 'a b' and other == 'Box', { value, other })
