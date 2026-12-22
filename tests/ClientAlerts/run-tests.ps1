<#
Tests for the Discord alerts, hotkeys and "Keep the PC awake" (Classes\ClientAlerts.cs, Hotkeys.cs, ClientMonitor.cs).

  .\run-tests.ps1              every check (offline; no Roblox is started or closed, and the panic stop is never run)
  .\run-tests.ps1 -NoBuild     skip the builds
  .\run-tests.ps1 -RealLogs    also read this PC's own Roblox logs and count false "disconnected" alerts (only counts are shown)
#>
param([switch]$NoBuild, [switch]$RealLogs)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\ClientAlerts\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = if ($RealLogs) { @("-reallogs") } else { @() }
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
