<#
Tests for the controls scripts make in Account Control (Nexus\Panel.cs), as the page shows them: what counts as the user's own
change, what happens to the others when one is taken away, and number boxes on a PC that writes 2,5. What goes over the
connection is tested in tests\AccountControl (test_panel.lua, test_24_panel_edges.py).

  .\run-tests.ps1              every check: offline, in a throw-away folder under %TEMP%, with the page in a window off the screen
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\PanelControls\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Failed = $false
foreach ($Language in "en-US", "de-DE") {
    Write-Host "== $Language"
    & (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") $Language
    if ($LASTEXITCODE -ne 0) { $Failed = $true }
}
exit [int]$Failed
