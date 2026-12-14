<#
.SYNOPSIS
    Installs or updates ram-relayd on a Linux server, from this PC, over SSH.

.DESCRIPTION
    Copies the relay (built for Linux), its service file, the Roblox address list and install.sh to the server
    and runs install.sh there with sudo. Everything install.sh changes on the server is listed at its top.

    It needs: OpenSSH on this PC (ssh and scp, part of Windows 10 and 11), a login on the server that may use
    sudo, and the Linux build of the relay. Build that once with

        rustup target add x86_64-unknown-linux-musl
        cargo build --release --target x86_64-unknown-linux-musl

    or take the ram-relayd-linux-x64 artifact from the repository's CI run and pass it with -Binary.

    Every relay must have the same master key. Make it once on this PC, keep it in the relay-secrets folder
    (which git ignores), and pass it to every server:

        ram-relayd genkey --out ..\..\relay-secrets\master.key

.EXAMPLE
    .\deploy.ps1 -Server root@203.0.113.9 -Role exit -Id 1 -MasterKeyFile ..\..\relay-secrets\master.key

.EXAMPLE
    .\deploy.ps1 -Server root@198.51.100.4 -Role entry -Id 10 -Exit 1@203.0.113.9:41820 -MasterKeyFile ..\..\relay-secrets\master.key

.EXAMPLE
    .\deploy.ps1 -Server root@203.0.113.9
    Updates the relay on a server that is already set up. This restarts it, which ends the games running through it.
#>
[CmdletBinding()]
param(
    # Where to log in, as user@address.
    [Parameter(Mandatory)] [string] $Server,

    # For a first install: what the relay is, and its number (unique among your relays).
    [ValidateSet('entry', 'exit', 'both')] [string] $Role,
    [ValidateRange(1, 65535)] [int] $Id,

    # For an entry: its exits, each as <id>@<address>:<port>.
    [string[]] $Exit = @(),

    [ValidateRange(1, 65535)] [int] $Port = 41820,

    # The master key every relay shares. Without it a first install makes a new one on the server.
    [string] $MasterKeyFile,

    # The Linux build of ram-relayd.
    [string] $Binary = (Join-Path $PSScriptRoot '..\target\x86_64-unknown-linux-musl\release\ram-relayd'),

    [switch] $NoSysctl,
    [switch] $NoFirewall
)

$ErrorActionPreference = 'Stop'

foreach ($tool in 'ssh', 'scp') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool was not found. Install the OpenSSH client (Settings > System > Optional features)." }
}

if (-not (Test-Path $Binary)) { throw "The Linux build of the relay was not found at $Binary. See 'Get-Help .\deploy.ps1' for how to build it." }
if ($MasterKeyFile -and -not (Test-Path $MasterKeyFile)) { throw "Master key file not found: $MasterKeyFile" }
if ($Server -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9.:-]+$') { throw "-Server is written user@address, e.g. root@203.0.113.9" }

foreach ($entry in $Exit) {
    if ($entry -notmatch '^\d+@\d+\.\d+\.\d+\.\d+:\d+$') { throw "-Exit '$entry': expected <id>@<IPv4 address>:<port>, e.g. 1@203.0.113.9:41820" }
}

$files = @($Binary) + ('install.sh', 'ram-relay.service', 'roblox-ranges.txt', 'update-roblox-ranges.sh' | ForEach-Object { Join-Path $PSScriptRoot $_ })

Write-Host "==> Preparing a folder on $Server"

# Private to the login that makes it; the master key passes through it.
$remote = (& ssh $Server 'mktemp -d /tmp/ram-relay-install.XXXXXX').Trim()

if ($LASTEXITCODE -ne 0 -or $remote -notmatch '^/tmp/ram-relay-install\.[A-Za-z0-9]+$') { throw "Could not log in to $Server or make a folder there." }

try {
    Write-Host "==> Copying the relay and its files"
    & scp -q @files "${Server}:$remote/"

    if ($LASTEXITCODE -ne 0) { throw 'Copying failed.' }

    $arguments = @()

    if ($Role) { $arguments += "--role $Role" }
    if ($Id) { $arguments += "--id $Id" }
    if ($PSBoundParameters.ContainsKey('Port')) { $arguments += "--port $Port" }

    foreach ($entry in $Exit) { $arguments += "--exit $entry" }

    if ($MasterKeyFile) {
        & scp -q $MasterKeyFile "${Server}:$remote/master.key"

        if ($LASTEXITCODE -ne 0) { throw 'Copying the master key failed.' }

        $arguments += "--master-key-file $remote/master.key"
    }

    if ($NoSysctl) { $arguments += '--no-sysctl' }
    if ($NoFirewall) { $arguments += '--no-firewall' }

    Write-Host "==> Running install.sh on $Server (it may ask for the sudo password)"

    # -t: so that sudo can ask for a password.
    & ssh -t $Server "sudo bash $remote/install.sh $($arguments -join ' ')"

    if ($LASTEXITCODE -ne 0) { throw "install.sh failed on $Server; what it printed is above." }
}
finally {
    # The copy of the master key goes with the folder.
    & ssh $Server "rm -rf $remote" | Out-Null
}
