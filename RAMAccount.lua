--[[
	Controls Flam's Account Manager from a Roblox script, through its local web server. WEB-SERVER-API.md has the details.

	Turn the web server on first: Settings > Developer > Enable the web server, with a password of at least 6 characters.
	Some functions also need a switch there; the comments below name it.

		local Account, Settings = loadstring(readfile('RAMAccount.lua'))()

		Settings:SetPassword('your password')

		local Alt = Account.new('MyAlt')

		if Alt then Alt:SetAlias('Farmer 1') end

	Every function gives false when the account manager refuses or cannot be reached, otherwise its answer (text, unless the
	comment says something else).
]]

local HttpService = game:GetService('HttpService')

-- Each script tool has its function for web requests in a place of its own
local function FindRequest()
	for _, Library in ipairs({ syn or {}, { request = request }, http or {} }) do
		if Library.request then return Library.request end
	end

	return http_request
end

local Request = FindRequest()
local Settings = { Port = '7963', Password = '' }

-- Settings:SetPort(7963) and Settings:SetPassword('your password')
for _, Name in ipairs({ 'Port', 'Password' }) do
	Settings['Set' .. Name] = function(self, Value) self[Name] = Value end
end

-- Whole numbers are written in full: a long id must not turn into 1e+15
local function Text(Value)
	if type(Value) == 'number' and Value % 1 == 0 and math.abs(Value) < 2 ^ 53 then return ('%.0f'):format(Value) end

	return tostring(Value)
end

-- Asks for /Method with these values. With a Body it is sent as POST
local function Ask(Method, Values, Body)
	if not Request then error('RAMAccount needs an HTTP request function', 0) end

	local Parts = {}

	for Name, Value in pairs(Values or {}) do
		Parts[#Parts + 1] = Name .. '=' .. HttpService:UrlEncode(Text(Value))
	end

	local Address = 'http://localhost:' .. Text(Settings.Port) .. '/' .. Method

	if #Parts > 0 then Address = Address .. '?' .. table.concat(Parts, '&') end

	local Options = { Url = Address, Method = Body and 'POST' or 'GET', Headers = { ['X-RAM-Password'] = Text(Settings.Password) } }

	if Body then
		Options.Body = Text(Body)
		Options.Headers['Content-Type'] = 'text/plain; charset=utf-8'
	end

	local Worked, Reply = pcall(Request, Options)

	if not Worked or type(Reply) ~= 'table' or Reply.StatusCode ~= 200 then return false end

	return Reply.Body or ''
end

local function AskForTable(Method, Values)
	local Reply = Ask(Method, Values)

	return Reply and HttpService:JSONDecode(Reply)
end

-- A user id from a number, a text or a Player
local function IdOf(Who)
	if Who == nil or type(Who) == 'number' or type(Who) == 'string' then return Who end

	return Who.UserId
end

-- With a colon the account itself would be taken for the group's name
local function NeedsDot(Group, Name)
	if type(Group) == 'table' then error('Use a dot: Account.' .. Name .. '(Group)', 3) end
end

local Account = {}
Account.__index = Account

-- An account by its username. False when it is not in the account manager or is signed out; SkipValidation does not ask
function Account.new(Name, SkipValidation)
	local Made = setmetatable({ Username = Name }, Account)

	return (SkipValidation or Made:GetCSRFToken()) and Made or false
end

-- A request about this account
local function AskFor(Self, Method, Values, Body)
	Values = Values or {}
	Values.Account = Self.Username

	return Ask(Method, Values, Body)
end

--- What is asked with nothing but the account, as in Alt:GetAlias()

for _, Method in ipairs({
	'GetCSRFToken',
	'GetCookie',       -- needs Allow GetCookie; anyone who has the cookie can take over the account
	'GetAlias',
	'GetDescription',
	'GetBlockedList',  -- as JSON text
	'UnblockEveryone', -- carries on in the background
}) do
	Account[Method] = function(self) return AskFor(self, Method) end
end

--- Accounts

-- Needs Allow account modification methods. Adds the account of this cookie, or renews its sign-in
function Account:ImportCookie(Cookie) return Ask('ImportCookie', nil, Cookie) end

-- Needs Allow GetAccounts. A table of usernames, of one group or of all
function Account.GetAccounts(Group)
	NeedsDot(Group, 'GetAccounts')

	local Reply = Ask('GetAccounts', { Group = Group })

	if not Reply then return false end

	local Names = {}

	for Name in Reply:gmatch('[^,]+') do Names[#Names + 1] = Name end

	return Names
end

-- Needs Allow GetAccounts, and Allow GetCookie for the cookies. A table of accounts with all their details
function Account.GetAccountsJson(Group, IncludeCookies)
	NeedsDot(Group, 'GetAccountsJson')

	return AskForTable('GetAccountsJson', { Group = Group, IncludeCookies = IncludeCookies and 'true' or nil })
end

--- Alias, description and fields. Changing them needs Allow account modification methods

function Account:SetAlias(Alias) return AskFor(self, 'SetAlias', nil, Alias or '') end -- 50 characters at most
function Account:SetDescription(Description) return AskFor(self, 'SetDescription', nil, Description or '') end -- 5000 characters at most
function Account:AppendDescription(Description) return AskFor(self, 'AppendDescription', nil, Description or '') end

function Account:GetField(Field) return AskFor(self, 'GetField', { Field = Field }) end -- empty text when there is no such field
function Account:SetField(Field, Value) return AskFor(self, 'SetField', { Field = Field, Value = Value }) end
function Account:RemoveField(Field) return AskFor(self, 'RemoveField', { Field = Field }) end

--- Blocking. Who is a user id or a Player

function Account:BlockUser(Who) return AskFor(self, 'BlockUser', { UserId = IdOf(Who) }) end
function Account:UnblockUser(Who) return AskFor(self, 'UnblockUser', { UserId = IdOf(Who) }) end

--- Launching and servers

-- Needs Allow LaunchAccount. Answers once Roblox was started. With FollowUser, PlaceId is the user id to follow; with JoinVip,
-- JobId is a private server's access code
function Account:LaunchAccount(PlaceId, JobId, FollowUser, JoinVip)
	local Values = { PlaceId = PlaceId, JobId = JobId }

	if FollowUser then Values.FollowUser = 'true' end
	if JoinVip then Values.JoinVIP = 'true' end

	return AskFor(self, 'LaunchAccount', Values)
end

-- Needs Allow LaunchAccount. Joins the game this user is in, if their privacy settings allow it
function Account:FollowUser(Username) return AskFor(self, 'FollowUser', { Username = Username }) end

-- These ask Roblox to put the account in a server; they do not start Roblox. Without a PlaceId the second one uses the place on
-- the account manager's Servers page
function Account:SetServer(PlaceId, JobId) return AskFor(self, 'SetServer', { PlaceId = PlaceId, JobId = JobId }) end
function Account:SetRecommendedServer(PlaceId) return AskFor(self, 'SetRecommendedServer', { PlaceId = PlaceId }) end

--- Avatar

-- Needs Allow account modification methods. Takes a table or JSON text. The answer does not say whether Roblox accepted it
function Account:SetAvatar(Avatar)
	return AskFor(self, 'SetAvatar', nil, type(Avatar) == 'table' and HttpService:JSONEncode(Avatar) or Avatar or '')
end

--- Accounts working together. Account Control must be running, and this account needs "Can use other accounts" there

local Filters = { 'Group', 'Alias', 'Description', 'Match', 'All', 'Online', 'Seconds', 'Retries' }

-- Who: a username, a table with any of Account (or Username) and the filters above, or nothing for any free account
local function AskToLock(Self, Method, Who, Values)
	Values.Owner = Self.Username

	if type(Who) == 'table' then
		Values.Account = rawget(Who, 'Account') or rawget(Who, 'Username')

		for _, Name in ipairs(Filters) do Values[Name] = rawget(Who, Name) end
	else
		Values.Account = Who
	end

	return Ask(Method, Values)
end

-- Need Allow LaunchAccount. Both give the username of the account that is now locked for this one; LaunchAndLock also launches it
-- and answers before that is done
function Account:LockAccount(Who) return AskToLock(self, 'LockAccount', Who, {}) end
function Account:LaunchAndLock(Who, PlaceId, JobId) return AskToLock(self, 'LaunchAndLock', Who, { PlaceId = PlaceId, JobId = JobId }) end

-- Need Allow LaunchAccount, and close that account's Roblox. The first only when this account holds it, the second whoever does
function Account:UnlockAccount(Name)
	if not self.Username or self.Username == '' then return false end -- without an owner it would be freed whoever holds it

	return Ask('UnlockAccount', { Account = Name, Owner = self.Username })
end

function Account.ForceUnlock(Name) return Ask('UnlockAccount', { Account = Name }) end

-- Need Allow GetAccounts, and work without Account Control running. A table of the accounts and who holds each, and of who waits
function Account.GetLocks() return AskForTable('GetLocks') end
function Account.GetQueue() return AskForTable('GetQueue') end

return Account, Settings
