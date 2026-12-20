<#
Tests for Roblox's background ("tray") process handling (RBX Alt Manager\Classes\RobloxBackground.cs).

  .\run-tests.ps1                 every scenario
  .\run-tests.ps1 -Only 5,6       only those scenarios
  .\run-tests.ps1 -NoBuild        skip the builds
  .\run-tests.ps1 -Smoke          also start a copy of the Debug app once and check it adds its setting

Real Roblox is never touched: the scenarios use FakeRbx.exe stand-ins (and only ever close those), a throw-away
appStorage.json and logs folder under %TEMP%, and the registry key HKCU\Software\RAMBackgroundTest, which is deleted
afterwards. Stand-in windows open minimized and without taking the focus.
#>
param([string[]]$Only = @(), [switch]$NoBuild, [switch]$Smoke)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path
$AppBuild = Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64"

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\BackgroundClient\FakeRbx\FakeRbx.csproj", "tests\BackgroundClient\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Fake = Join-Path $Here "FakeRbx\bin\Debug\net10.0-windows\FakeRbx.exe"
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") $AppBuild $Fake @Only
$Failed = $LASTEXITCODE -ne 0

if ($Smoke) {
    # The app refuses to run from %TEMP%, so its copy goes next to the repo, and is deleted afterwards
    $Folder = Join-Path (Split-Path $Repo) "_bgtest"
    $App = Join-Path $Folder "app"
    if (Test-Path $Folder) { Remove-Item -Recurse -Force $Folder }
    New-Item -ItemType Directory -Force $App | Out-Null
    Copy-Item -Recurse (Join-Path $AppBuild "*") $App

    # Settings that keep the copy away from a Roblox that may be running: no multi-Roblox, no prompts, no updates,
    # no cookie refresh, its own ports, and no lock on Roblox's cookie file (no773fix.txt)
    Set-Content -Encoding ASCII (Join-Path $App "RAMSettings.ini") "[General]`r`nEnableMultiRbx=false`r`nHideRbxAlert=true`r`nAutoUpdate=false`r`nAutoCookieRefresh=false`r`n[AccountControl]`r`nNexusPort=5297`r`n[WebServer]`r`nWebServerPort=7997`r`n"
    Set-Content (Join-Path $App "no773fix.txt") ""

    $Process = Start-Process -FilePath (Join-Path $App "Roblox Account Manager.exe") -WorkingDirectory $App -WindowStyle Minimized -PassThru # minimized, to stay out of the way of a game being played
    try {
        Start-Sleep -Seconds 10
        $Ini = Get-Content (Join-Path $App "RAMSettings.ini") -Raw
        $General = ($Ini -split '(?m)^\[')[1]
        $Log = if (Test-Path (Join-Path $App "log.txt")) { Get-Content (Join-Path $App "log.txt") -Raw } else { "" }
        $Errors = ($Log -split "`n") | Where-Object { $_ -match "ERROR|WARN" -and $_ -match "background|RobloxBackground|appStorage|start-up entry" }

        if ($Process.HasExited) { Write-Host "FAIL smoke: the app exited (code $($Process.ExitCode))"; $Failed = $true }
        elseif ($General -notmatch "(?m)^StopRobloxBackground=true") { Write-Host "FAIL smoke: StopRobloxBackground=true is not under [General]"; $Failed = $true }
        elseif ($Errors) { Write-Host "FAIL smoke: log errors from the new code:`n$($Errors -join "`n")"; $Failed = $true }
        else { Write-Host "PASS smoke: the app started, [General] has StopRobloxBackground=true, no errors from the new code in its log" }
    }
    finally {
        if (-not $Process.HasExited) { Stop-Process -Id $Process.Id -Force }
        $Process.WaitForExit(10000) | Out-Null
        Start-Sleep -Milliseconds 500
        Remove-Item -Recurse -Force $Folder
    }
}

if ($Failed) { exit 1 }
