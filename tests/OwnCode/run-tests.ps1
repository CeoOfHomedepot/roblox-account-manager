<#
Tests for the settings file, Roblox's data classes, grouped lookups, the small helpers, finding a client's log, the local web server and RAMAccount.lua,
the saved form of accounts, the first settings, recent games, account settings on Roblox and the launch link
(Classes\IniFile.cs, Avatar.cs, Server.cs, GameClass.cs, Batch.cs, Presence.cs, Tools.cs, ProcessReader.cs, Questions.cs, ShuffledServers.cs, RobloxLogs.cs, WatchedClient.cs, LocalWebServer.cs, AccountManager.WebApi.cs, Account.cs, Account.Launch.cs, AccountManager.cs, AccountManager.Storage.cs).

  .\run-tests.ps1              every check (offline, with made-up answers from Roblox, in a throw-away folder under %TEMP%; no Roblox is needed or touched)
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\OwnCode\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Runner = Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe"
$App = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"

# The launches wait as real ones do, for nearly two minutes: they run next to everything else
$Launching = Start-Process $Runner -ArgumentList "`"$App`"", "Launching" -NoNewWindow -PassThru
$null = $Launching.Handle # or there is no exit code later
& $Runner $App "-Launching"
$Failed = $LASTEXITCODE -ne 0
$Launching.WaitForExit()

if ($Failed -or $Launching.ExitCode -ne 0) { exit 1 }
