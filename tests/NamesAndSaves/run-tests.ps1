<#
Tests for "Hide usernames" everywhere (Classes\HiddenNames.cs) and the warning about what could not be saved (Classes\SaveProblems.cs, UI\Controls\SaveBar).
Also importing an alias or description that is too long to save.

  .\run-tests.ps1              every check: offline, with made-up accounts in a throw-away folder under %TEMP%. The app's own window is made
                               inside the test, off the screen, without its start-up work. Its Settings page is never opened
  .\run-tests.ps1 -Picture f   also saves a picture of the window with the warning to that file
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\NamesAndSaves\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Picture) { $Picture })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
