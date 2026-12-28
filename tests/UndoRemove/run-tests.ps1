<#
Tests for undoing the removal of accounts (AccountManager.Removal.cs, UI\Controls\UndoBar).

  .\run-tests.ps1              every check: offline, with made-up accounts in a throw-away folder under %TEMP%. The app's own window is made
                               inside the test, off the screen, without its start-up work
  .\run-tests.ps1 -Picture f   also saves a picture of the window with the bar to that file
  .\run-tests.ps1 -NoBuild     skip the builds

Faults.cs has the ways a save can go wrong (read-only, locked, damaged and missing files, many threads, the app killed while saving).
AppPassword.cs has the optional app password; $env:RAM_TEST_ONLY_PASSWORD = "1" runs only that, "kills" only the kills while it changes.
PasswordScreens.cs presses the real buttons in Settings: only with "screens", not in the full run.
OldFiles.cs has account files of older versions: locked with a password, and without encryption.
The number of kills is 25; $env:RAM_TEST_KILLS sets another.
#>
param([switch]$NoBuild, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\UndoRemove\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Picture) { $Picture })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
