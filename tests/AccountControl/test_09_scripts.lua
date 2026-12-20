-- Run inside the app by test_09_scripts.py. Each print is one line the test reads.
local function Names(List)
	local Out = {}

	for _, Each in ipairs(List) do Out[#Out + 1] = type(Each) == "table" and Each.Username or Each end

	return table.concat(Out, ",")
end

print("all", Names(GetAccounts()))
print("group", Names(GetAccounts({ Group = "Farmers" })))
print("group-case", Names(GetAccounts{ Group = "farmers", Description = "GOLD" }))
print("name", Names(GetAccounts("Bee")), Names(GetAccounts("Mains")))
print("match", Names(GetAccounts({ Match = "wood" })))
print("control", Names(GetAccounts({ InAccountControl = false })))
print("none", #GetAccounts({ Group = "Nobody" }))
print("ex-name", Names(GetAccounts({ Exclude = "Mains" })))
print("ex-group", Names(GetAccounts({ Group = "Farmers", Exclude = { Alias = "bee" } })))
print("ex-any", Names(GetAccounts({ Exclude = { Group = "Mains", Alias = "Eps" } })))
print("ex-list", Names(GetAccounts({ Exclude = { "zeta", { Group = "Farmers", Alias = "Bee" } } })))
print("ex-account", Names(GetAccounts({ Group = "Farmers", Exclude = GetAccount("gamma") })))
print("ex-listvals", Names(GetAccounts({ Group = { "Mains", "Loose" }, Exclude = { Username = { "alpha", GetAccount("zeta") } } })))
print("ex-desc", Names(GetAccounts({ Description = { "gold", "wood" } })))
print("ex-flag", Names(GetAccounts({ Exclude = { InAccountControl = true } })))
print("ex-mixed", pcall(GetAccounts, { Exclude = { "a", Group = "b" } }))
print("ex-nested", pcall(GetAccounts, { Exclude = { Exclude = "x" } }))
print("ex-bad", pcall(GetAccounts, { Exclude = { Grup = "x" } }))
print("ex-emptylist", pcall(GetAccounts, { Group = {} }))
print("badfilter", pcall(GetAccounts, { Grup = "x" }))
print("badtype", pcall(GetAccounts, 5))
print("one", GetAccount("ALPHA").Username, tostring(GetAccount("nobody")), tostring(GetAccount("beta")), GetAccount("beta").Alias, GetAccount("beta").UserId)
print("env", type(io), type(require), type(dofile), type(load), type(coroutine), type(os.execute), type(os.time))
print("env2", type(setmetatable), type(getmetatable), type(xpcall), type(string.dump), type(collectgarbage), type(os.exit), type(os.getenv), type(os.remove), type(debug), type(loadstring), type(dynamic), type(json))

local Sorted = { 5, 3, 9, 1, 7, 2, 8 }
table.sort(Sorted)
local Backwards = { "b", "d", "a", "c" }
table.sort(Backwards, function(A, B) return A > B end)
print("sort", table.concat(Sorted, ""), table.concat(Backwards, ""), pcall(table.sort, { 1, "x" }))
print("gsub", ("hello world"):gsub("o", "0"), ("a1b22c"):gsub("%d+", function(N) return "<" .. N .. ">" end), (("k=v, x=y"):gsub("(%w+)=(%w+)", function(K, V) return V .. "=" .. K end)), ("abc"):upper())
local Broken = { 4, 3, 2, 1, 8, 7, 6, 5 }
local Calls = 0
print("sort-fail", pcall(table.sort, Broken, function(A, B) Calls = Calls + 1 if Calls == 6 then error("no") end return A < B end), table.concat(Broken, ""))
print("unpack", select("#", unpack({ 1, 2, 3 })), select("#", table.unpack({ 1, 2 })), pcall(unpack, {}, 1, 100000000))
print("gsub-edge", (("aaa"):gsub("^a", function() return "X" end)), (("aaa"):gsub("a", function() return "X" end, 2)), pcall(string.gsub, "a", "a", function() return {} end))
print("rep", ("ab"):rep(3), pcall(string.rep, "x", 100000000))
print("empty", IsConnected({}), pcall(WaitForConnection, {}, 1))


print("launch", Launch("beta", 7))
print("launch-method", GetAccount("gamma"):Launch(8, "job-x"))
print("launch-nobody", pcall(Launch, "nobody", 7))
print("launch-noplace", pcall(Launch, "beta"))
print("launch-badplace", pcall(Launch, "beta", 1.5))

print("loose", pcall(WaitForConnection, "zeta", 1))
print("added", AddToAccountControl({ "zeta", "alpha" }), GetAccount("zeta").InAccountControl)

print("before", IsConnected("alpha"), IsConnected({ "alpha", "beta" }))

local Delta = GetAccount("delta")
print("alias", SetAlias(Delta, "Golden Sword"), Delta.Alias, GetAccount("delta").Alias, Names(GetAccounts({ Alias = "golden sword" })))
print("alias-method", GetAccount("epsilon"):SetAlias("Done"), GetAccount("epsilon").Alias)
local Two = { GetAccount("delta"), GetAccount("epsilon") }
print("alias-list", SetAlias(Two, ""), Two[1].Alias == "", Two[2].Alias == "", GetAccount("delta").Alias == "", #GetAccounts({ Alias = "Done" }))
print("alias-long", pcall(SetAlias, "delta", string.rep("x", 51)))
print("alias-nobody", pcall(SetAlias, "nobody", "x"))
print("alias-notext", pcall(SetAlias, "delta"))

local Clock = os.clock()
local Got, Missing = WaitForConnection({ "alpha", "beta" }, 1)

print("short", Got, Names(Missing or {}))
print("waited", Wait(0.3) >= 0.25)
print("PHASE connect")

local Both, Late = WaitForConnection({ "alpha", GetAccount("beta") }, 30)

print("long", Both, Late, GetAccount("alpha").Connected, GetAccount("alpha"):IsConnected(), GetAccount("alpha").JobId)
print("connected-filter", Names(GetAccounts({ Connected = true })))
print("message", Message({ "alpha", "gamma" }, "hello from a script"))
print("execute", Execute(GetAccounts({ Connected = true }), "print('hi')"))
print("PHASE ready")
print("ready", WaitForReady("alpha", 20), IsReady("alpha"), IsReady("beta"))
print("PHASE leave")
print("gone", WaitForDisconnect("alpha", 20), IsConnected("alpha"))
print("error-caught", pcall(function() error("boom") end))
print("PHASE loop")

-- Stop has to end this, although it never calls anything of the app's, swallows every error, and loops inside a function
-- that table.sort calls
while true do
	pcall(function()
		table.sort({ 3, 2, 1 }, function(A, B)
			while true do end
		end)
	end)
end
