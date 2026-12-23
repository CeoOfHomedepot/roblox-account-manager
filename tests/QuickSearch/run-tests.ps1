<#
Tests for quick search (UI\Dialogs\QuickSearch) and the keyboard shortcuts (UI\MainWindow, UI\Pages\AccountsPage.Shortcuts.cs).

  .\run-tests.ps1              every check: offline, with made-up accounts in a throw-away folder under %TEMP%. The app's own window is made
                               inside the test, off the screen, without its start-up work. The Settings page is opened with a throw-away
                               registry in place of this user's, so "Run when Windows starts" is never touched
  .\run-tests.ps1 -Picture f   also saves a picture of the search box to that file
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\QuickSearch\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = if ($Picture) { @($Picture) } else { @() }
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
