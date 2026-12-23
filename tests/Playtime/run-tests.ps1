<#
Tests for playtime (Classes\Playtime.cs, the part of Classes\ClientMonitor.cs that counts it, UI\Dialogs\PlaytimeDialog).

  .\run-tests.ps1              every check: offline, with made-up accounts in a throw-away folder under %TEMP%. One check starts a stand-in
                               named RobloxPlayerBeta.exe for a few seconds; it is skipped while a real Roblox is open
  .\run-tests.ps1 -Picture f   also saves a picture of the Playtime window to that file
  .\run-tests.ps1 -Measure     only measures what looking at the open games costs
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [switch]$Measure, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Playtime\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Measure) { "-measure" } elseif ($Picture) { $Picture })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
