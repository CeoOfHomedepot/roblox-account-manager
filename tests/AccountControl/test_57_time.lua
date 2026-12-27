-- Run inside the app by test_57_time.py. Each print is one line the test reads.
local Now = Time()

print("now", Now.Unix, Now.Year, Now.Month, Now.Day, Now.Hour, Now.Minute, Now.Second, Now.MonthName, Now.DayName)
print("shown", tostring(Now), Now)
print("today", Time({ Hour = 18 }).Unix, Time({ Minute = 5 }).Unix, Time({ Day = 1 }).Unix, Time({ Month = 2 }).Unix, Time({ Year = 2027 }).Unix, Time({ Year = 2027, Day = 5 }).Unix)
print("unix", Time(1798277771), Time(1798277771.9).Unix, Time(0).Unix, Time(-86400 * 365).Unix)
print("names", Time({ Year = 2024, Month = 2, Day = 29 }).DayName, Time({ Year = 1969, Month = 7, Day = 20 }).DayName, Time({ Year = 1969, Month = 7, Day = 20 }).MonthName)

-- Every day of a year at half past two, which some clocks skip or have twice, and at noon
local Night, Noon, Nights, Noons, Hours = Time({ Year = 2027, Hour = 2, Minute = 30 }), Time({ Year = 2027, Hour = 12 }), {}, {}, true

for Day = 0, 364 do
	Nights[#Nights + 1], Noons[#Noons + 1] = Night:Add({ Days = Day }).Unix, Noon:Add({ Days = Day }).Unix
end

for Hour = 1, 365 * 24 do
	local Next = Night:Add({ Hours = Hour })

	if Next.Unix ~= Night.Unix + Hour * 3600 or Next:Add({ Hours = -Hour, Days = 0 }).Unix ~= Night.Unix then Hours = false end
end

print("nights", table.concat(Nights, ","))
print("noons", table.concat(Noons, ","))
print("hours", Hours)

local End = Time({ Year = 2028, Month = 1, Day = 31, Hour = 9, Minute = 8, Second = 7 })

print("months", End:Add({ Months = 1 }), End:Add({ Years = -1, Months = 1 }), End:Add({ Months = -14 }), End:Add({ Months = 3, Days = 1 }), End:Add({ Years = -100 }))
print("mixed", End:Add({ Weeks = 1, Days = -1, Hours = 1.5, Seconds = -7 }), End:Add({}), End)
print("before-midnight", Time({ Year = 2027, Month = 6, Day = 1 }):Add({ Seconds = -1 }))
print("far", Time({ Year = 9912, Month = 9, Day = 10, Hour = 11, Minute = 16, Second = 50 }))
print("nil-key", Time({ Year = 2027, Zone = nil }), Time({ Year = 2027 }):Add({ Days = 1, Zone = nil }))
local Changed = Time(0)
Changed.Unix = 1798277771
print("changed", Changed, Time(1798277771))
print("kept", Time({ Hour = 18, Minute = 30 }):Add({ Days = 400 }).Hour)

for Name, Work in pairs({
	["no-date"] = function() Time({ Year = 2027, Month = 2, Day = 30 }) end,
	["no-hour"] = function() Time({ Hour = 24 }) end,
	["no-half"] = function() Time({ Year = 2027.5 }) end,
	["no-text"] = function() Time({ Year = "2027" }) end,
	["plural"] = function() Time({ Days = 3 }) end,
	["singular"] = function() Time():Add({ Day = 3 }) end,
	["list"] = function() Time({ 2027, 1, 1 }) end,
	["string"] = function() Time("tomorrow") end,
	["dot"] = function() Time().Add({ Days = 3 }) end,
	["number"] = function() Time():Add(3) end,
	["half-day"] = function() Time():Add({ Days = 0.5 }) end,
	["nan"] = function() Time(0 / 0) end,
	["endless"] = function() Time(math.huge) end,
	["endless-step"] = function() Time():Add({ Hours = math.huge }) end,
	["milliseconds"] = function() Time(1798277771000) end,
	["far"] = function() Time():Add({ Years = 1e300 }) end,
	["far-days"] = function() Time():Add({ Days = 1e12 }) end,
	["far-back"] = function() Time():Add({ Years = -1000 }) end,
	["far-both"] = function() Time():Add({ Hours = 1e308, Minutes = -1e308 }) end,
	["through-1399"] = function() Time(3082717017):Add({ Years = -680, Days = 6370 }) end,
	["no-unix"] = function() local Now = Time() Now.Unix = "x" tostring(Now) end,
	["year"] = function() Time({ Year = 10000 }) end,
	["huge"] = function() Time({ Year = 2027, Month = 1e300 }) end,
}) do
	print("bad " .. Name, pcall(Work))
end

print("PHASE over")
