<#
Tests for the renewal of Roblox sign-in cookies (RBX Alt Manager\Classes\CookieRotation.cs).

  .\run-tests.ps1                 every scenario
  .\run-tests.ps1 -Only 2,8       only those scenarios
  .\run-tests.ps1 -NoBuild        skip the builds

Scenarios: 1 renewal through the pipeline, 2 redirects, 3 not accepted, 4 races and request reuse, 5 parsing
(TryReadSetCookie, IsOutdated, CookieIn), 6 new Account(cookie) and AddAccount, 7 ImportCookies, 8 Refresh,
9 backoff, 10 RefreshPass, 11 AcceptFromBrowser, 12 Check Health step 2. Lines starting NOTE report behaviour
that is not pass/fail.

Fully offline: every request goes to a fake handler inside the runner (a dead local proxy catches anything else), the
cookies are made-up strings, and the runner's current folder is a throw-away folder under %TEMP% (AddAccount saves an
AccountData.json of made-up accounts there), deleted afterwards. Takes about 90 seconds, nearly all in scenario 10
(the refresh pass waits 5 seconds after each account).
#>
param([string[]]$Only = @(), [switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path
$AppBuild = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\CookieRotation\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") $AppBuild @Only
if ($LASTEXITCODE -ne 0) { exit 1 }
