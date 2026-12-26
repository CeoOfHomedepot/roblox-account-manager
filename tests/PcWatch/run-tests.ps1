<#
Tests for the PC watch (Classes\PcWatch.cs): the alert our server sends when this PC stops responding.

  .\run-tests.ps1              every check, in a throw-away folder under %TEMP%. Nothing leaves this PC: a stand-in server on
                               127.0.0.1 answers in our server's place. Takes about half a minute
  .\run-tests.ps1 -Live        instead: one real round against our real server (makes a device, watches it for 80 seconds, erases it;
                               the webhook is made up, so no Discord channel is involved)
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild, [switch]$Live)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\PcWatch\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @(if ($Live) { "-live" })
exit $LASTEXITCODE
