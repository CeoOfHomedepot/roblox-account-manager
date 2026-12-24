<#
Runs the Account Control tests against a Debug build of the app.

  .\run-tests.ps1                 every test
  .\run-tests.ps1 -Only queue     only tests whose file name contains "queue"
  .\run-tests.ps1 -Only test_04_queue -Exact   only the one with that name
  .\run-tests.ps1 -Part 1/4       the first of four parts of the tests, which can run on four PCs at once
  .\run-tests.ps1 -NoBuild        skip the build
  .\run-tests.ps1 -NoBuild -Slot 1 -Only queue   its own folder and ports, so it can run next to another run

Each test gets a fresh data folder under .run\app (made-up accounts, its own ports), so a real install and its accounts
are never touched. The app is a window: it shows up while a test runs. Needs Python 3.10+ with `pip install websockets pillow`.
#>
param([string]$Only = "", [switch]$Exact, [string]$Part = "", [switch]$NoBuild, [int]$Slot = 0)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path
$App = Join-Path $Here $(if ($Slot) { ".run\app$Slot" } else { ".run\app" })
$Exe = Join-Path $App "Roblox Account Manager.exe"
$LuaRunner = Join-Path $Here "LuaRunner\bin\Debug\net10.0\LuaRunner.exe"
$Port = 5299 + $Slot
$env:RAM_TEST_PORT = "$Port"
$env:RAM_TEST_WEB = "$(7999 - $Slot)"
$env:RAM_TEST_DIR = $App
# A second PC of a team, for tests that say "# second: member": another copy with its own folder and ports
$SecondApp = "$App-second"
$env:RAM_TEST_SECOND_PORT = "$(20299 + $Slot)"
$env:RAM_TEST_SECOND_DIR = $SecondApp
# The servers Nexus:GetServers finds come from this file (test_23 writes it), not from Roblox
$env:RAM_TEST_SERVERS = Join-Path $App "test_servers.json"
# Discord messages go to this file instead (removed: there is no webhook, as for a new user)
$env:RAM_TEST_DISCORD = Join-Path $App "test_discord.txt"
# Nexus:Screenshot in the test copy takes its windows from this file (test_13 writes it), never a real Roblox
$env:RAM_TEST_WINDOWS = Join-Path $App "test_windows.txt"
# Anti-AFK in the test copy only looks for this stand-in (test_10 makes one), never a real Roblox that is open on the PC
$env:RAM_TEST_ROBLOX_PROCESS = (python -c "import os, sys; print(os.path.splitext(os.path.basename(sys.executable))[0])").Trim()

Add-Type -AssemblyName UIAutomationClient

function Test-Port([int]$Port) {
    $Client = New-Object Net.Sockets.TcpClient
    try { $Client.Connect("127.0.0.1", $Port); return $true } catch { return $false } finally { $Client.Close() }
}

# The windows of one process. Not by looking through the whole desktop: that waits for every window that is busy or hangs, whose ever it is
Add-Type -Namespace Test -Name Windows -MemberDefinition @'
    private delegate bool Each(System.IntPtr Window, System.IntPtr Extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(Each Call, System.IntPtr Extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(System.IntPtr Window, out uint Id);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(System.IntPtr Window);
    public static System.IntPtr[] Of(uint Id) {
        var Found = new System.Collections.Generic.List<System.IntPtr>();
        EnumWindows((Window, Extra) => { uint Owner; GetWindowThreadProcessId(Window, out Owner); if (Owner == Id && IsWindowVisible(Window)) Found.Add(Window); return true; }, System.IntPtr.Zero);
        return Found.ToArray();
    }
'@

# Presses OK on the test copy's own message boxes (it warns about its plain test account file), found by its process id
function Close-TestDialogs([int]$Id) {
    $AE = [System.Windows.Automation.AutomationElement]
    $Ok = New-Object System.Windows.Automation.AndCondition((New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)), (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "OK")))
    foreach ($Window in [Test.Windows]::Of($Id)) {
        # A window can close while it is looked at: the next try, a moment later, sees what is left
        try { foreach ($Each in $AE::FromHandle($Window).FindAll([System.Windows.Automation.TreeScope]::Descendants, $Ok)) { $Each.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } } catch {}
    }
}

function Start-Second([string]$Launch) {
    # The same as the first one, but for where it is
    $Was = $App, $Exe, $Port, $env:RAM_TEST_PORT, $env:RAM_TEST_SWITCH, $env:RAM_TEST_PID
    $script:App = $SecondApp; $script:Exe = Join-Path $SecondApp "Roblox Account Manager.exe"; $script:Port = [int]$env:RAM_TEST_SECOND_PORT
    $env:RAM_TEST_PORT = "$Port"; $env:RAM_TEST_SWITCH = Join-Path $SecondApp "test_switch.txt"
    try { return Start-TestApp $Launch "" }
    finally { $script:App, $script:Exe, $script:Port, $env:RAM_TEST_PORT, $env:RAM_TEST_SWITCH, $env:RAM_TEST_PID = $Was }
}

function Start-TestApp([string]$Launch, [string]$Tab) {
    if ($Launch) { $env:RAM_TEST_FAKE_LAUNCH = $Launch } else { Remove-Item Env:RAM_TEST_FAKE_LAUNCH -ErrorAction SilentlyContinue }
    $Show = if ($Tab) { @{ ArgumentList = "-page Control -tab `"$Tab`"" } } else { @{} }
    if ($SignedIn) { $env:RAM_TEST_SIGNED_IN = "1" }
    $Process = Start-Process -FilePath $Exe -WorkingDirectory $App -PassThru @Show
    $env:RAM_TEST_PID = "$($Process.Id)" # for tests that look at the window
    Remove-Item Env:RAM_TEST_FAKE_LAUNCH -ErrorAction SilentlyContinue
    Remove-Item Env:RAM_TEST_SIGNED_IN -ErrorAction SilentlyContinue
    foreach ($Try in 1..40) {
        Start-Sleep -Milliseconds 700
        Close-TestDialogs $Process.Id
        if (Test-Port $Port) { return $Process }
        if ($Process.HasExited) { break }
    }
    if (-not $Process.HasExited) { Stop-Process -Id $Process.Id -Force }
    throw "The test copy of the app did not start listening on port $Port."
}

if (Test-Port $Port) { throw "Port $Port is already in use: another test run (or app) is listening there." }

if (-not $NoBuild) {
    dotnet build (Join-Path $Repo "RBX Alt Manager\RBX Alt Manager.csproj") -c Debug -v q -nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The build failed." }
    dotnet build (Join-Path $Here "LuaRunner\LuaRunner.csproj") -c Debug -v q -nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The build of LuaRunner failed." }
}

if (Test-Path $App) { Remove-Item -Recurse -Force $App }
New-Item -ItemType Directory -Force (Split-Path $App) | Out-Null
Copy-Item -Recurse (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") $App

$Failed = @()
$Tests = @(Get-ChildItem $Here -Filter "test_*.py") + @(Get-ChildItem (Join-Path $Here "lua") -Filter "test_*.lua") | Where-Object { if ($Exact) { $_.BaseName -eq $Only } else { $_.Name -like "*$Only*" } } | Sort-Object Name

if ($Part) {
    if ($Part -notmatch '^([1-9]\d?)/([1-9]\d?)$' -or [int]$Matches[1] -gt [int]$Matches[2]) { throw "-Part must look like 1/4." }
    $This = [int]$Matches[1]; $Of = [int]$Matches[2]
    $Tests = @(for ($At = $This - 1; $At -lt $Tests.Count; $At += $Of) { $Tests[$At] })
}

foreach ($Test in $Tests) {
    # The first lines of a test say what it needs:  # seed: team JoinTimeoutSeconds=6   # launch: 1   # phases: 2   # page: Stats   # script: some.lua   # minute: 3000
    $Head = Get-Content $Test.FullName -TotalCount 12
    if ($Test.Extension -eq ".lua") { $Head = $Head -replace '^-- ', '# ' }
    $Seed = (($Head | Select-String '^# seed:\s*(.+)$').Matches.Groups[1].Value).Trim() -split '\s+'
    $LaunchLine = $Head | Select-String '^# launch:\s*(\S+)'
    $Launch = if ($LaunchLine) { $LaunchLine.Matches.Groups[1].Value } else { "" }
    $TabLine = $Head | Select-String '^# page:\s*(.+)$' # opens Account Control on that tab
    $Tab = if ($TabLine) { $TabLine.Matches.Groups[1].Value.Trim() } else { "" }
    $MinuteLine = $Head | Select-String '^# minute:\s*(\d+)' # how many ms a minute of the Stats tab's rules takes
    if ($MinuteLine) { $env:RAM_TEST_MINUTE = $MinuteLine.Matches.Groups[1].Value } else { Remove-Item Env:RAM_TEST_MINUTE -ErrorAction SilentlyContinue }
    $SignedIn = [bool]($Head | Select-String '^# signed-in') # accounts count as signed in
    $PhaseLine = $Head | Select-String '^# phases:\s*(\d+)'
    $Phases = if ($PhaseLine) { [int]$PhaseLine.Matches.Groups[1].Value } else { 1 }
    $ScriptLine = $Head | Select-String '^# script:\s*(\S+)'

    Write-Host ""
    Write-Host "== $($Test.BaseName)"

    $Ok = $true

    # A test copy that does not start fails its own test, not all the ones after it
    try {
        python (Join-Path $Here "seed.py") $App @Seed
        if ($LASTEXITCODE -ne 0) { throw "Could not write the test data." }

        $SecondLine = $Head | Select-String '^# second:\s*(.+)$'
        if ($SecondLine) {
            if (Test-Path $SecondApp) { Remove-Item -Recurse -Force $SecondApp }
            Copy-Item -Recurse (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") $SecondApp
            $Own = $env:RAM_TEST_PORT, $env:RAM_TEST_WEB
            $env:RAM_TEST_PORT = $env:RAM_TEST_SECOND_PORT; $env:RAM_TEST_WEB = "$(30299 + $Slot)"
            python (Join-Path $Here "seed.py") $SecondApp @($SecondLine.Matches.Groups[1].Value.Trim() -split '\s+')
            $env:RAM_TEST_PORT, $env:RAM_TEST_WEB = $Own
            if ($LASTEXITCODE -ne 0) { throw "Could not write the test data of the second copy." }
        }

        # A script for the app's own Scripts feature, run as soon as the test copy is up. What it prints lands next to it (.out)
        $RunScript = Join-Path $App "test_script.lua"
        Remove-Item "$RunScript*" -ErrorAction SilentlyContinue
        $env:RAM_TEST_SWITCH = Join-Path $App "test_switch.txt" # see switch() in lib.py
        Remove-Item $env:RAM_TEST_SWITCH -ErrorAction SilentlyContinue
        if ($ScriptLine) {
            Copy-Item (Join-Path $Here $ScriptLine.Matches.Groups[1].Value) $RunScript
            $env:RAM_TEST_SCRIPT = $RunScript
        } else { Remove-Item Env:RAM_TEST_SCRIPT -ErrorAction SilentlyContinue }

        foreach ($Phase in 1..$Phases) {
            # A phase after the first starts the app again on the same data: that is how the restart tests restart it
            $Process = Start-TestApp $Launch $Tab
            $Second = $null
            try {
                if ($SecondLine) { $Second = Start-Second $Launch }
                $env:RAM_TEST_PHASE = "$Phase"
                if ($Test.Extension -eq ".lua") {
                    $Key = python -c "import sys; sys.path.insert(0, r'$Here'); from lib import KEY; print(KEY)"
                    & $LuaRunner (Join-Path $Repo "RBX Alt Manager\Nexus\Nexus.lua") (Join-Path $Here "lua\roblox.lua") $Test.FullName $Port $Key
                }
                else { python $Test.FullName }
                if ($LASTEXITCODE -ne 0) { $Ok = $false }
            }
            finally {
                if ($Second -and -not $Second.HasExited) { Stop-Process -Id $Second.Id -Force; $Second.WaitForExit(5000) | Out-Null }
                if (-not $Process.HasExited) { Stop-Process -Id $Process.Id -Force }
                $Process.WaitForExit(5000) | Out-Null
                foreach ($Try in 1..20) { if (-not (Test-Port $Port)) { break }; Start-Sleep -Milliseconds 250 }
            }
            if (-not $Ok) { break }
        }
    }
    catch { Write-Host "  FAIL  could not be run: $($_.Exception.Message)"; $Ok = $false }

    if (-not $Ok) { $Failed += $Test.BaseName }
}

Write-Host ""
if ($Failed.Count -gt 0) { Write-Host "FAILED: $($Failed -join ', ')"; exit 1 }
Write-Host "All $($Tests.Count) test files passed."
