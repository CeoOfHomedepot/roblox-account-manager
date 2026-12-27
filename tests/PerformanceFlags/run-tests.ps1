<#
Tests for the FastFlags Performance Mode writes for a launch (RBX Alt Manager\Classes\ClientFlags.cs), and for the FPS cap and
graphics quality it writes into Roblox's own settings (RobloxGraphicsSettings.cs). Also for an account's preset across unticking it,
its window after the Background preset, and a finished Roblox installer that stays open (RobloxInstaller.cs), with small stand-in windows.

  .\run-tests.ps1            build and run
  .\run-tests.ps1 -NoBuild   skip the builds

Works on made-up Roblox version folders and settings under %TEMP%, deleted afterwards. Never touches Roblox or the user's data.
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path
$AppBuild = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\PerformanceFlags\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") $AppBuild
if ($LASTEXITCODE -ne 0) { exit 1 }
