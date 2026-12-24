<#
Tests for the PC check (Classes\PcCheck), the account estimate (Classes\PcRoom), automatic tuning (Classes\AutoTune) and the
Performance page's tabs.

  .\run-tests.ps1               every check, on a made-up PC: nothing of this one is changed. Works in a throw-away folder under %TEMP%
  .\run-tests.ps1 -Pictures f   also saves pictures of the tabs in that folder
  .\run-tests.ps1 -Look         only shows what the PC check finds on this PC; changes nothing
  .\run-tests.ps1 -ThisPc       really fixes and undoes each setting on this PC and puts everything back; screens flicker. With -Admin (or -Admin alone)
                                it writes the page file setting it already has, which asks for an administrator
  Runner.exe <app dir> -live 4  the estimate, measuring and tuning on the Roblox games open now; does nothing unless exactly that many are open
  .\run-tests.ps1 -NoBuild      skip the builds
#>
param([switch]$NoBuild, [switch]$Look, [switch]$ThisPc, [switch]$Admin, [string]$Pictures = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\PcCheck\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = if ($Look) { @("-look") } elseif ($ThisPc) { @("-thispc") + $(if ($Admin) { @("-admin") }) } elseif ($Admin) { @("-admin") } elseif ($Pictures) { @($Pictures) } else { @() }
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
