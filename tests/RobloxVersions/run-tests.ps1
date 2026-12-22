<#
Tests for the Roblox version list (Classes\RobloxVersions.cs).

  .\run-tests.ps1              every check (offline, made-up versions in a throw-away folder and registry key, never the real Roblox)
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\RobloxVersions\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64")
exit $LASTEXITCODE
