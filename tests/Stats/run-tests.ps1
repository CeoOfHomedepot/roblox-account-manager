<#
Tests for the Stats tab of Account Control (Nexus\Stats.cs, UI\Pages\ControlPage.Stats.cs, UI\Controls\StatGraph.cs): odd figures from
scripts must not freeze or cover the window, and hidden usernames stay hidden. What goes over the wire is in tests\AccountControl.

  .\run-tests.ps1               every check: offline, in a throw-away folder under %TEMP%, with the page in a window off the screen
  .\run-tests.ps1 -Picture d    every check, and saves pictures of the page to folder d
  .\run-tests.ps1 -NoBuild      skip the builds
#>
param([switch]$NoBuild, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Stats\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Picture) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Picture) })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
