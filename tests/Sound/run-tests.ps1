<#
Tests for muting and unmuting in the Windows volume mixer (Classes\ProcessAudio.cs), and for telling which client is being used and letting
go of one (Classes\PerformanceManager.cs). On stand-ins only: this runner's own exe, which plays silence. No Roblox is started, looked for or touched.
The sound checks are skipped, and say so, on a PC without a sound output.

  .\run-tests.ps1            every check
  .\run-tests.ps1 -NoBuild   skip the builds
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Sound\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64")
exit $LASTEXITCODE
