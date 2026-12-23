-- seed: team
-- The newer controls through the real Nexus.lua: made, changed, read back, removed, and whose they are
Ids = { gamma = 103, delta = 104 }

local gamma, delta = Client('gamma').Nexus, Client('delta').Nexus

gamma:CreateToggle('Farm', 'Farm gold', true)
check('a toggle has a true or false', gamma:GetValue('Farm') == true)
gamma:SetValue('Farm', false)
check('set and read at once: the new value', gamma:GetValue('Farm') == false)

gamma:CreateDropdown('Area', 'Area', { 'Forest', 'Cave' }, 'Cave')
check('a dropdown starts at what was chosen', gamma:GetValue('Area') == 'Cave')
gamma:SetValue('Area', 'Nowhere')
check('something not in the list: the first', gamma:GetValue('Area') == 'Forest')
gamma:SetValue('Area', 'Cave')
gamma:SetOptions('Area', { 'Desert', 'Cave' })
check('new options keep the choice', gamma:GetValue('Area') == 'Cave')
gamma:SetOptions('Area', { 'Desert' })
check('unless it is gone', gamma:GetValue('Area') == 'Desert')

gamma:CreateSlider('Speed', 'Speed', 0, 1, 0.33, 0.1)
check('a slider is on a step', gamma:GetValue('Speed') == 0.3, gamma:GetValue('Speed'))
gamma:SetValue('Speed', 99)
check('and in its range', gamma:GetValue('Speed') == 1)
gamma:CreateProgress('Quest', 'Quest')
for i = 1, 300 do gamma:SetValue('Quest', i / 300) end
check('300 changes: the last counts', gamma:GetValue('Quest') == 1)

gamma:CreateLabel('Status', 'one')
gamma:SetText('Status', 'two')
check('a label can be changed', gamma:GetValue('Status') == 'two')
delta:SetText('Status', 'mine')
delta:RemoveElement('Status')
check('but not by another account', delta:GetValue('Status') == 'two')

for i = 1, 20 do gamma:RemoveElement('Farm') gamma:CreateToggle('Farm', 'Again', i % 2 == 0) end
check('removed and made again, in that order', gamma:GetValue('Farm') == true)
gamma:RemoveElement('Farm')
local value, why = gamma:GetValue('Farm')
check('removed: nil and why', value == nil and type(why) == 'string', why)

local ok = pcall(gamma.CreateToggle, gamma, 'Two words', 'x')
check('a name with a space is an error', not ok)
gamma:CreateSlider('Wrong', 'Wrong', 5, 5)
check('a slider without a range is not made', gamma:GetValue('Wrong') == nil)

-- What the user does arrives as a message; here it is given to the client directly
local got = {}
gamma:OnChanged('Speed', function(v) got[1] = v end)
gamma:CreateToggle('Farm', 'Farm')
gamma:OnChanged('Farm', function(v) got[2] = v end)
gamma.MessageReceived:Fire('ElementChanged:Speed 0.5')
gamma.MessageReceived:Fire('ElementChanged:Farm true')
check('OnChanged gives a number and a true', eventually(function() return got[1] == 0.5 and got[2] == true end), got)
