<#
Tests for the update log: how a release's notes are written from its commits (tools\release_notes.py), and how the window shows them.

  .\run-tests.ps1                    every check: offline, in a throw-away folder under %TEMP%, with the window off the screen
  .\run-tests.ps1 -NoBuild           skip the builds
  .\run-tests.ps1 -Pictures <folder> also save pictures of the window, dark and light
#>
param([switch]$NoBuild, [string]$Pictures = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\UpdateLog\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Failed = $false
python (Join-Path $Here "test_release_notes.py")
if ($LASTEXITCODE -ne 0) { $Failed = $true }

foreach ($Theme in "Dark", "Light") {
    & (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") $Theme $Pictures
    if ($LASTEXITCODE -ne 0) { $Failed = $true }
}
exit [int]$Failed
