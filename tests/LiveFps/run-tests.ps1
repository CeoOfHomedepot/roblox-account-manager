<#
Tests for the live FPS limit (Classes\FrameThrottle.cs, and the part of Classes\PerformanceManager.cs that uses it).

  .\run-tests.ps1              every check: offline, in a throw-away folder under %TEMP%, on stand-ins only (this runner's own exe, which counts
                               frames and closes itself). No Roblox is started, looked for or touched
  .\run-tests.ps1 -Measure     only measures what limiting 20 stand-ins costs, and how close they come to the number asked for
  .\run-tests.ps1 -Picture f   also saves a picture of the Performance card to that file
  .\run-tests.ps1 -App <dir>   only: a Debug copy of the whole app (made there, not under %TEMP%) limits a stand-in named like Roblox and is closed in
                               every ordinary way. Refused while a Roblox is open. Another account manager that is running can close the stand-in
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [switch]$Measure, [string]$Picture = "", [string]$App = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\LiveFps\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

if ($App) {
    if (Get-Process RobloxPlayerBeta -ErrorAction SilentlyContinue) { throw "Roblox is open: close it first." }
    Copy-Item -Recurse (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") $App # must not be there yet
    $App = (Resolve-Path $App).Path
}

$Extra = @(if ($App) { "-app=$App" } elseif ($Measure) { "-measure" } elseif ($Picture) { $Picture })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
