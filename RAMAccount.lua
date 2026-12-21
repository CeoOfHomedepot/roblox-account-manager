-- DOCUMENTATION: https://ic3w0lf22.gitbook.io/roblox-account-manager/

local Account = {} Account.__index = Account

local WebserverSettings = {
    Port = '7963',
    Password = ''
}

function WebserverSettings:SetPort(Port) self.Port = Port end
function WebserverSettings:SetPassword(Password) self.Password = Password end

local HttpService = game:GetService'HttpService'
local Request = (syn and syn.request) or request or (http and http.request) or http_request

-- Every request except /Running needs the web server password; it goes in a header so it stays out of URLs and logs
local function Headers()
    return { ['X-RAM-Password'] = WebserverSettings.Password or '' }
end

local function GET(Method, Account, ...)
    local Arguments = {...}
    local Url = 'http://localhost:' .. WebserverSettings.Port .. '/' .. Method .. '?Account=' .. HttpService:UrlEncode(Account)

    for Index, Parameter in pairs(Arguments) do
        if typeof(Parameter) == 'boolean' then continue end
        
        Url = Url .. '&' .. Parameter
    end

    local Response = Request {
        Method = 'GET',
        Url = Url,
        Headers = Headers()
    }

    if Response.StatusCode ~= 200 then return false end

    return Response.Body
end

local function POST(Method, Account, Body, ...)
    local Arguments = {...}
    local Url = 'http://localhost:' .. WebserverSettings.Port .. '/' .. Method .. '?Account=' .. HttpService:UrlEncode(Account)

    for Index, Parameter in pairs(Arguments) do
        Url = Url .. '&' .. Parameter
    end

    local Response = Request {
        Method = 'POST',
        Url = Url,
        Body = Body,
        Headers = Headers()
    }

    if Response.StatusCode ~= 200 then return false end

    return Response.Body
end

function Account.new(Username, SkipValidation)
    local self = {} setmetatable(self, Account)

    local IsValid = SkipValidation or GET('GetCSRFToken', Username)

    if not IsValid or IsValid == 'Invalid Account' then return false end

    self.Username = Username

    return self
end

function Account:GetCSRFToken() return GET('GetCSRFToken', self.Username) end

function Account:BlockUser(Argument)
    if typeof(Argument) == 'string' then
        return GET('BlockUser', self.Username, 'UserId=' .. Argument)
    elseif typeof(Argument) == 'Instance' and Argument:IsA'Player' then
        return self:BlockUser(tostring(Argument.UserId))
    elseif typeof(Argument) == 'number' then
        return self:BlockUser(tostring(Argument))
    end
end
function Account:UnblockUser(Argument)
    if typeof(Argument) == 'string' then
        return GET('UnblockUser', self.Username, 'UserId=' .. Argument)
    elseif typeof(Argument) == 'Instance' and Argument:IsA'Player' then
        return self:UnblockUser(tostring(Argument.UserId))
    elseif typeof(Argument) == 'number' then
        return self:UnblockUser(tostring(Argument))
    end
end
function Account:GetBlockedList() return GET('GetBlockedList', self.Username) end
function Account:UnblockEveryone() return GET('UnblockEveryone', self.Username) end

function Account:GetAlias() return GET('GetAlias', self.Username) end
function Account:GetDescription() return GET('GetDescription', self.Username) end
function Account:SetAlias(Alias) return POST('SetAlias', self.Username, Alias) end
function Account:SetDescription(Description) return POST('SetDescription', self.Username, Description) end
function Account:AppendDescription(Description) return POST('AppendDescription', self.Username, Description) end

function Account:GetField(Field) return GET('GetField', self.Username, 'Field=' .. HttpService:UrlEncode(Field)) end
function Account:SetField(Field, Value) return GET('SetField', self.Username, 'Field=' .. HttpService:UrlEncode(Field), 'Value=' .. HttpService:UrlEncode(tostring(Value))) end
function Account:RemoveField(Field) return GET('RemoveField', self.Username, 'Field=' .. HttpService:UrlEncode(Field)) end

function Account:SetServer(PlaceId, JobId) return GET('SetServer', self.Username, 'PlaceId=' .. PlaceId, 'JobId=' .. JobId) end
function Account:SetRecommendedServer(PlaceId) return GET('SetRecommendedServer', self.Username, PlaceId and ('PlaceId=' .. PlaceId)) end

-- The cookie goes in the request body, so it stays out of URLs and logs (needs "Allow account modification methods")
function Account:ImportCookie(Token) return POST('ImportCookie', '', Token) end
function Account:GetCookie() return GET('GetCookie', self.Username) end
function Account:LaunchAccount(PlaceId, JobId, FollowUser, JoinVip) -- if you want to follow someone, PlaceId must be their user id
    return GET('LaunchAccount', self.Username, 'PlaceId=' .. PlaceId, JobId and ('JobId=' .. JobId), FollowUser and 'FollowUser=true', JoinVip and 'JoinVIP=true')
end

-- Joins the game a user is in, by their username (needs "Allow LaunchAccount")
function Account:FollowUser(Username) return GET('FollowUser', self.Username, 'Username=' .. HttpService:UrlEncode(Username)) end

-- Wears an avatar: a table (or JSON text) like the one the account manager saves (needs "Allow account modification methods")
function Account:SetAvatar(Avatar)
    return POST('SetAvatar', self.Username, typeof(Avatar) == 'table' and HttpService:JSONEncode(Avatar) or Avatar)
end

-- The usernames of every account, or of one group's (needs "Allow GetAccounts")
function Account.GetAccounts(Group)
    local Body = GET('GetAccounts', '', Group and ('Group=' .. HttpService:UrlEncode(Group)))

    if not Body then return false end

    local Names = {}

    for Name in string.gmatch(Body, '[^,]+') do table.insert(Names, Name) end

    return Names
end

-- Every account (or one group's) as a table: Username, UserID, Alias, Description, Group, LastUsed, Fields and, with
-- IncludeCookies and "Allow GetCookie" on, Cookie (needs "Allow GetAccounts")
function Account.GetAccountsJson(Group, IncludeCookies)
    local Body = GET('GetAccountsJson', '', Group and ('Group=' .. HttpService:UrlEncode(Group)), IncludeCookies and 'IncludeCookies=true')

    return Body and HttpService:JSONDecode(Body)
end

-- Accounts working together through Account Control (it must be running, and the accounts need "Can use other
-- accounts" / "Other accounts can use it" turned on there). These go through the web server, so unlike Nexus:Claim they
-- never wait in line: they answer straight away. Each returns false when the web server refuses.

-- Who is a username, or a table with any of Account, Group, Alias, Description, Match, All, Online, Seconds and Retries
local function Wanted(Who)
    if typeof(Who) ~= 'table' then return Who and tostring(Who) or '', {} end

    local Name, Parameters = '', {}

    for Key, Value in pairs(Who) do
        if Key == 'Account' or Key == 'Username' then
            Name = tostring(Value)
        else
            table.insert(Parameters, Key .. '=' .. HttpService:UrlEncode(tostring(Value)))
        end
    end

    return Name, Parameters
end

-- The accounts that work together and who holds each: a list of tables (Name, Online, Ready, LockedBy, Free, ...)
function Account.GetLocks()
    local Body = GET('GetLocks', '')

    return Body and HttpService:JSONDecode(Body)
end

-- Who is waiting in line for an account, oldest first
function Account.GetQueue()
    local Body = GET('GetQueue', '')

    return Body and HttpService:JSONDecode(Body)
end

-- Locks a free shared account for this account and returns its name
function Account:LockAccount(Who)
    local Name, Parameters = Wanted(Who)

    return GET('LockAccount', Name, 'Owner=' .. HttpService:UrlEncode(self.Username), table.unpack(Parameters))
end

-- Locks a free shared account for this account, launches it into the place and returns its name
function Account:LaunchAndLock(Who, PlaceId, JobId)
    local Name, Parameters = Wanted(Who)

    return GET('LaunchAndLock', Name, 'Owner=' .. HttpService:UrlEncode(self.Username), 'PlaceId=' .. tostring(PlaceId), JobId and ('JobId=' .. HttpService:UrlEncode(tostring(JobId))), table.unpack(Parameters))
end

-- Frees an account this account holds (its Roblox is closed). Account.ForceUnlock frees it whoever holds it.
function Account:UnlockAccount(Name)
    return GET('UnlockAccount', Name, 'Owner=' .. HttpService:UrlEncode(self.Username))
end

function Account.ForceUnlock(Name)
    return GET('UnlockAccount', Name)
end

return Account, WebserverSettings