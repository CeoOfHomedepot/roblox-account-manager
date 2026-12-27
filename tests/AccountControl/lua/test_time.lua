-- seed: team
-- Hive:Time through the real Hive.lua. DateTime is made up in roblox.lua, by the clock of this PC. test_57_time.py checks the same in the app's own scripts.
Ids = { alpha = 101 }

local hive = Client('alpha').Hive

local function is(label, time, shown) check(label, tostring(time) == shown, tostring(time)) end
local function refused(label, text, ...)
	local ok, why = pcall(...)
	check(label, not ok and tostring(why):find(text, 1, true) ~= nil, why)
end
local function add(steps, from) local time = from or hive:Time() return time:Add(steps) end

local now = hive:Time()
local there = os.date('*t', now.Unix)
check('now is now', math.abs(now.Unix - os.time()) <= 2, now)
check('by the clock of the PC', now.Year == there.year and now.Month == there.month and now.Day == there.day and now.Hour == there.hour and now.Minute == there.min and now.Second == there.sec, now)
check('with the names', now.DayName == os.date('%A', now.Unix) and now.MonthName == os.date('%B', now.Unix), now)
is('a date', hive:Time({ Year = 2027, Month = 2, Day = 3, Hour = 4, Minute = 5, Second = 6 }), '2027-02-03 04:05:06')
is('smaller parts start at their lowest', hive:Time({ Year = 2027 }), '2027-01-01 00:00:00')
is('bigger ones are those of now', hive:Time({ Hour = 18 }), os.date('%Y-%m-%d', now.Unix) .. ' 18:00:00')
is('its own Unix gives it back', hive:Time(now.Unix), tostring(now))
check('a fraction is left out', hive:Time(1798277771.9).Unix == 1798277771)
check('days have their names', hive:Time({ Year = 2024, Month = 2, Day = 29 }).DayName == 'Thursday' and hive:Time({ Year = 1969, Month = 7, Day = 20 }).DayName == 'Sunday')

local summer = hive:Time({ Year = 2027, Month = 7, Day = 1, Hour = 18 })
is('summer time', summer, '2027-07-01 18:00:00')
is('and a day later twice, as Roblox itself is an hour off then', summer:Add({ Days = 1 }):Add({ Days = 1 }), '2027-07-03 18:00:00')
check('it is the time the PC shows', os.date('*t', summer.Unix).hour == 18, os.date('*t', summer.Unix))
is('a far year', hive:Time({ Year = 9912, Month = 9, Day = 10, Hour = 11, Minute = 16, Second = 50 }), '9912-09-10 11:16:50')
is('a key that is nil does not count', hive:Time({ Year = 2027, Zone = nil }), '2027-01-01 00:00:00')

local last = hive:Time({ Year = 2028, Month = 1, Day = 31, Hour = 9, Minute = 8, Second = 7 })
is('a month after 31 January, leap year', add({ Months = 1 }, last), '2028-02-29 09:08:07')
is('and another year', add({ Years = -1, Months = 1 }, last), '2027-02-28 09:08:07')
is('months over a new year, back', add({ Months = -14 }, last), '2026-11-30 09:08:07')
is('months first, then days', add({ Months = 3, Days = 1 }, last), '2028-05-01 09:08:07')
is('long ago', add({ Years = -100 }, last), '1928-01-31 09:08:07')
is('several at once', add({ Weeks = 1, Days = -1, Hours = 1.5, Seconds = -7 }, last), '2028-02-06 10:38:00')
is('the time it came from stays', last, '2028-01-31 09:08:07')

local first, sameday, evenhours = hive:Time({ Year = 2027, Hour = 12 }), true, true
for day = 1, 365 do
	local later = first:Add({ Days = day })
	if later.Hour ~= 12 or later.DayName ~= os.date('%A', first.Unix + day * 86400) then sameday = false end
	if first:Add({ Hours = day * 24 }).Unix ~= first.Unix + day * 86400 then evenhours = false end
end
check('noon stays noon all year, and hours are always as long', sameday and evenhours, { sameday, evenhours })

refused('30 February', 'there is no 2027-2-30', hive.Time, hive, { Year = 2027, Month = 2, Day = 30 })
refused('hour 24', 'there is no', hive.Time, hive, { Hour = 24 })
refused('text for a year', 'whole number', hive.Time, hive, { Year = '2027' })
refused('Days where Day belongs', 'Hive:Time():Add({ Days = 1 })', hive.Time, hive, { Days = 3 })
refused('text', 'Time takes', hive.Time, hive, 'tomorrow')
refused('Day where Days belongs', "does not know 'Day'", add, { Day = 3 })
refused('half a day', 'whole number', add, { Days = 0.5 })
refused('a number alone', 'Add takes a table', add, 3)
refused('a dot for the colon', 'with a colon', now.Add, { Days = 3 })
refused('not a number', '1400 to 9999', hive.Time, hive, 0 / 0)
refused('milliseconds', '1400 to 9999', hive.Time, hive, 1798277771000)
refused('too many years', '1400 to 9999', add, { Years = 1e300 })
refused('too many days', '1400 to 9999', add, { Days = 1e12 })
refused('too long ago', '1400 to 9999', add, { Years = -1000 })
refused('hours beyond counting', '1400 to 9999', add, { Hours = 1e308, Minutes = -1e308 })
refused('the year 10000', '1400 to 9999', hive.Time, hive, { Year = 10000 })

-- Every half hour of a year is its own time again, but for the hour that comes twice: that is the later one
local wrong = {}
for step = 0, 365 * 48 - 1 do
	local unix = first.Unix + step * 1800
	local there = os.date('*t', unix)
	local got = hive:Time({ Year = there.year, Month = there.month, Day = there.day, Hour = there.hour, Minute = there.min, Second = there.sec }).Unix
	if got ~= unix and not (got == unix + 3600 and os.date('%c', got) == os.date('%c', unix)) then wrong[#wrong + 1] = unix end
end
check('every half hour of a year', #wrong == 0, wrong)

check('it can be sent and kept', hive.Encode(now) ~= nil and hive.Shared:Set('When', now) and hive.Shared:Get('When').Unix == now.Unix)
