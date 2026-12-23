<#
Tests for Windows notifications (UI\Notifier.cs) and what sends them.

  .\run-tests.ps1              every check (offline, made-up accounts, in a throw-away folder under %TEMP%). A message box shows for a moment,
                               and a copy of cmd.exe named like Roblox runs briefly; that part is skipped while a Roblox is open
  .\run-tests.ps1 -Show        also adds an icon next to the clock for a moment and really shows one notification
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [switch]$Show)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Notifications\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = if ($Show) { @("-show") } else { @() }
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
