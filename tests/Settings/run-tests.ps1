<#
Tests for what the Settings page, the account list's menus, the Performance settings window and the Playtime window show, and when.

  .\run-tests.ps1               every check: offline, with made-up accounts in a throw-away folder under %TEMP%. The app's own window is made
                                inside the test, off the screen, without its start-up work, and with a throw-away registry in place of this
                                user's, so "Run when Windows starts" is never touched
  .\run-tests.ps1 -Pictures f   also saves pictures of the pages, menus and windows in that folder
  .\run-tests.ps1 -NoBuild      skip the builds
#>
param([switch]$NoBuild, [string]$Pictures = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Settings\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Pictures) { $Pictures })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
