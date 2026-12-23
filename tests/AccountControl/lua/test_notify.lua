-- seed: team
-- Nexus:Notify through the real Nexus.lua. The test copy writes what Discord would get to a file (checked by test_20).
Ids = { gamma = 103, beta = 102 }

local gamma, beta = Client('gamma').Nexus, Client('beta').Nexus

local ok, why, how = gamma:Notify('Found a *rare* item @everyone\nsecond line')
check('sent, without any tick box', ok == true and how.Discord and not how.Screenshot, { why or '', how })
ok, why, how = gamma:Notify('with a picture', { Screenshot = true })
check('no window to take a picture of: the text is sent, and it says why there is none', ok and how.Discord and not how.Screenshot and type(how.ScreenshotError) == 'string', how)
check('no text', gamma:Notify('   ') == false)
for i = 1, 8 do gamma:Notify('n' .. i) end
ok, why = gamma:Notify('one too many')
check('at most 10 a minute', ok == false and why:find('Try again in'), why)
check('another account still can', beta:Notify('hi') == true)
ok, why = beta:Notify(('long text é '):rep(40000))
check('a text of any length is cut, and the connection stays', ok == true and beta.IsConnected, why)
