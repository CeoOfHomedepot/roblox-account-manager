<#
Tests for phone control (Classes\PhoneControl.cs, PhoneServer.cs, PhoneApi.cs, QrCode.cs).

  .\run-tests.ps1              every check (nothing is launched or closed, made-up accounts, in a throw-away folder under %TEMP%;
                               the server is only reached through this PC's own loopback address)
  .\run-tests.ps1 -NoBuild     skip the builds
#>
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\PhoneControl\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

# Three parts that don't depend on each other, side by side
$Runner = Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe"
$App = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"
$Jobs = 1..3 | ForEach-Object { Start-Job -ArgumentList $Runner, $App, $_ { param($Runner, $App, $Part) & $Runner $App $Part 2>&1 | ForEach-Object { "$_" }; "exit $LASTEXITCODE" } }
$null = $Jobs | Wait-Job -Timeout 180
$Lines = $Jobs | Receive-Job
$Jobs | Remove-Job -Force

$Passed = 0; $Failed = 0; $Good = 0
foreach ($Line in $Lines) {
    if ($Line -match '^(\d+) passed, (\d+) failed$') { $Passed += [int]$Matches[1]; $Failed += [int]$Matches[2] }
    elseif ($Line -eq 'exit 0') { $Good++ }
    else { $Line }
}

"$Passed passed, $Failed failed"
if ($Good -ne 3) { "FAILED: a part of the tests did not finish or had failures"; exit 1 }
exit 0
