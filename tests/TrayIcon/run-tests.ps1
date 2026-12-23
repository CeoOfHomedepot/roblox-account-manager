<#
Tests for the icon next to the clock (UI\TrayIcon.cs), hiding and exiting (UI\MainWindow.xaml.cs) and opening the app twice (Classes\Program.cs).

  .\run-tests.ps1                 the offline checks: the menu, the list of Roblox windows, the "show your window" signal
  .\run-tests.ps1 -App            also starts a Debug copy of the app with made-up data (its window and menu show for a moment)
  .\run-tests.ps1 -App -In <dir>  the folder that copy goes in (default .run; not under %TEMP%, where the app refuses to run)
  .\run-tests.ps1 -NoBuild        skip the builds

-App is refused while a Roblox is open: the copy's own checks could see it.
#>
param([switch]$NoBuild, [switch]$App, [string]$In = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path
$Build = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\TrayIcon\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Copy = @()
if ($App) {
    if (Get-Process RobloxPlayerBeta -ErrorAction SilentlyContinue) { throw "Roblox is open: close it first, or leave out -App." }
    if (-not $In) { $In = Join-Path $Here ".run" }
    $Folder = Join-Path $In ("app-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    New-Item -ItemType Directory -Force $In | Out-Null
    Copy-Item -Recurse $Build $Folder
    $Copy = @($Folder)
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") $Build @Copy
$Result = $LASTEXITCODE
if ($App -and $Result -eq 0) { Remove-Item -Recurse -Force $Folder } # the copy made above; kept after a failure, for its log
exit $Result
