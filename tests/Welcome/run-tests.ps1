<#
Tests for the welcome that somebody new gets (Classes\Welcome.cs, UI\Controls\WelcomeView and WelcomeCard, UI\Pages\AccountsPage.Welcome.cs).

  .\run-tests.ps1               every check: offline, with made-up accounts in a throw-away folder under %TEMP%. The app's own window is made
                                inside the test, off the screen, without its start-up work. The search for the original account manager is
                                never run, so no real account file is looked for or read
  .\run-tests.ps1 -Pictures f   also saves a picture of every step, dark and light, in that folder
  .\run-tests.ps1 -NoBuild      skip the builds
#>
param([switch]$NoBuild, [string]$Pictures = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Welcome\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = if ($Pictures) { @($Pictures) } else { @() }
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
