<#
.SYNOPSIS
    Sets up and runs an exit relay on this PC, for trying the manager's routing on real Roblox traffic without
    any server.

.DESCRIPTION
    Roblox's game traffic is captured, sent to this relay over the loopback interface, and leaves for Roblox from
    this same PC. The game server sees the address it always sees, so nothing about the account or the connection
    changes; what is exercised is everything in between: capture, the relay, and putting the answers back.

    This script needs no administrator rights and changes nothing outside the secrets folder. It writes there
    (the folder is ignored by git): a master key, a token for user 1, the relay's configuration and the client's.
    Then it runs the relay in this window until Ctrl+C.

    The other half does need an elevated console, because it loads the WinDivert driver:

        dotnet run --project RAM.NetRouting.Cli -c Release -- route --process RobloxPlayerBeta --relay relay-secrets\local.json --force

.PARAMETER NoStart
    Only write the files; do not run the relay.
#>
[CmdletBinding()]
param(
    [string] $Secrets = (Join-Path $PSScriptRoot '..\..\relay-secrets'),
    [ValidateRange(1, 65535)] [int] $Port = 41820,
    [switch] $NoStart
)

$ErrorActionPreference = 'Stop'

$relay = Join-Path $PSScriptRoot '..\target\release\ram-relayd.exe'
$ranges = Join-Path $PSScriptRoot '..\deploy\roblox-ranges.txt'

if (-not (Test-Path $relay)) { throw "The relay has not been built. In the relay-server folder, run: cargo build --release" }

New-Item -ItemType Directory -Force $Secrets | Out-Null

$Secrets = (Resolve-Path $Secrets).Path
$masterKey = Join-Path $Secrets 'master.key'

if (-not (Test-Path $masterKey)) {
    & $relay genkey --out $masterKey | Out-Null

    if ($LASTEXITCODE -ne 0) { throw 'The master key could not be made.' }
}

$token = & $relay token --key-file $masterKey --user 1

if ($LASTEXITCODE -ne 0 -or -not $token) { throw 'The token could not be made.' }

# Written without a byte order mark: these are read by programs that expect plain text.
[IO.File]::WriteAllText((Join-Path $Secrets 'user1.token'), "$token`n")
[IO.File]::WriteAllText((Join-Path $Secrets 'roblox-ranges.txt'), [IO.File]::ReadAllText($ranges))

[IO.File]::WriteAllText((Join-Path $Secrets 'local-exit.toml'), @"
# An exit relay on this PC, reachable from this PC only. Written by relay-server/tools/local-test.ps1.
role = "exit"
id = 1
listen = "127.0.0.1:$Port"
master_key_file = "master.key"

[exit]
allow_file = "roblox-ranges.txt"
ports = "49152-65535"
"@)

[IO.File]::WriteAllText((Join-Path $Secrets 'local.json'), @"
{
  "token_file": "user1.token",
  "exit": 1,
  "paths": ["127.0.0.1:$Port"]
}
"@)

& $relay check --config (Join-Path $Secrets 'local-exit.toml')

if ($LASTEXITCODE -ne 0) { throw 'The relay configuration is not valid.' }

Write-Host ''
Write-Host "Files are in $Secrets"

if ($NoStart) { return }

Write-Host 'The relay runs in this window until Ctrl+C. Sessions are listed as they open and close.'
Write-Host 'In an elevated console, from the repository folder, start the routing:'
Write-Host '    dotnet run --project RAM.NetRouting.Cli -c Release -- route --process RobloxPlayerBeta --relay relay-secrets\local.json --force'
Write-Host ''

& $relay run --config (Join-Path $Secrets 'local-exit.toml')
