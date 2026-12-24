<#
Runs every test suite and says whether this code may be released. The Tests workflow runs it (.github\workflows\tests.yml),
and release.yml publishes nothing unless it passes.

  .\run-all.ps1                               every suite
  .\run-all.ps1 -Only Backups,Schedules       only these
  .\run-all.ps1 -Skip AccountControl          all but these
  .\run-all.ps1 -Skip AccountControl -Part 1/3   the first third of those; with -Only AccountControl: of its test files
  .\run-all.ps1 -NoBuild                      skip the builds
  .\run-all.ps1 -List                         name the suites and stop

A new folder under tests\ with a run-tests.ps1 is picked up by itself. A suite passes when it ends with exit code 0 and says
that it checked something: one that ends early without a word counts as failed.

A suite that fails is run once more, because some depend on which window is in front. One that passes the second time does not
hold up a release, but is listed as "passed on the second try". What each one printed is kept in tests\.results for a day.

Two runs side by side on one PC: build first, give both -NoBuild, and keep every suite that starts or looks for Roblox in the
same one (BackgroundClient, ClientAlerts, LiveFps, Notifications, PcCheck, Playtime, QuickSearch, RobloxVersions, TrayIcon).

Close Roblox first when running this on a PC of your own: some checks are left out while it is open. Windows show up as it runs.
#>
param([string[]]$Only = @(), [string[]]$Skip = @(), [string]$Part = "", [switch]$NoBuild, [switch]$List)

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..")).Path
$Results = Join-Path $Here (".results\{0:yyyyMMdd-HHmmss}-{1}" -f (Get-Date), $PID)
$OnGitHub = $env:GITHUB_ACTIONS -eq "true"

# "powershell -File" passes "a,b" on as one text
$Only = @($Only | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Skip = @($Skip | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

# Minutes a suite may take before it is stopped (10 unless it is listed here). Less than tests.yml gives the whole job, so
# that this script is still there to say which one it was
$Limits = @{ AccountControl = 40 }

$Suites = @()

foreach ($Folder in Get-ChildItem $Here -Directory | Sort-Object Name) {
    $Script = Join-Path $Folder.FullName "run-tests.ps1"

    if (Test-Path $Script) { $Suites += [pscustomobject]@{ Name = $Folder.Name; Kind = "PowerShell"; File = $Script } }
}

# Python tests that no run-tests.ps1 starts
$Suites += [pscustomobject]@{ Name = "DiscordUpdate"; Kind = "Python"; File = Join-Path $Here "DiscordUpdate\test_discord_update.py" }
$Suites += [pscustomobject]@{ Name = "PhonePage"; Kind = "Python"; File = Join-Path $Here "PhoneControl\test_page.py" }

$Unknown = @(@($Only) + @($Skip) | Where-Object { @($Suites.Name) -notcontains $_ })
if ($Unknown.Count -gt 0) { throw "No such suite: $($Unknown -join ', '). There are: $(@($Suites.Name) -join ', ')" }

if ($Only.Count -gt 0) { $Suites = @($Suites | Where-Object { $Only -contains $_.Name }) }
$Suites = @($Suites | Where-Object { $Skip -notcontains $_.Name })

$ControlPart = @() # what Account Control is told about the part

if ($Part) {
    if ($Part -notmatch '^([1-9]\d?)/([1-9]\d?)$' -or [int]$Matches[1] -gt [int]$Matches[2]) { throw "-Part must look like 1/3." }

    if ($Suites.Count -eq 1 -and $Suites[0].Name -eq "AccountControl") { $ControlPart = @("-Part", $Part) }
    else {
        $This = [int]$Matches[1]; $Of = [int]$Matches[2]
        $Suites = @(for ($At = $This - 1; $At -lt $Suites.Count; $At += $Of) { $Suites[$At] })
    }
}

if ($List) { $Suites.Name; exit 0 }
if ($Suites.Count -eq 0) { throw "There is nothing left to run." }

Get-ChildItem (Join-Path $Here ".results") -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^\d{8}-\d{6}-\d+$' -and $_.LastWriteTime -lt (Get-Date).AddDays(-1) } | Remove-Item -Recurse -Force
New-Item -ItemType Directory -Force $Results | Out-Null

if (-not $NoBuild) {
    # The app first: the runners are built against its output
    $Projects = @("RBX Alt Manager\RBX Alt Manager.csproj")

    foreach ($Suite in $Suites | Where-Object { $_.Kind -eq "PowerShell" }) {
        $Projects += @(Get-ChildItem (Split-Path $Suite.File) -Recurse -Filter "*.csproj" | ForEach-Object { $_.FullName.Substring($Repo.Length + 1) })
    }

    foreach ($Project in $Projects) {
        Write-Host "Building $Project"
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { Write-Host "FAILED: $Project does not build"; exit 1 }
    }
}

# Runs one suite in a process of its own and returns how it went. Nothing it does can end or confuse this script.
function Invoke-Suite($Suite, [string]$Log, [string[]]$Extra = @()) {
    if ($Suite.Kind -eq "Python") { $Program = "python"; $Arguments = @("`"$($Suite.File)`"") }
    else {
        $Program = (Get-Process -Id $PID).Path # the same PowerShell as this one
        $Arguments = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", "`"$($Suite.File)`"", "-NoBuild") + $Extra
    }

    $Minutes = if ($Limits.ContainsKey($Suite.Name)) { $Limits[$Suite.Name] } else { 10 }
    $Clock = [Diagnostics.Stopwatch]::StartNew()
    $Run = Start-Process $Program -ArgumentList $Arguments -WorkingDirectory (Split-Path $Suite.File) -RedirectStandardOutput $Log -RedirectStandardError "$Log.err" -NoNewWindow -PassThru
    $null = $Run.Handle # keeps the exit code readable

    $Ended = $Run.WaitForExit($Minutes * 60000)

    if (-not $Ended) {
        # With what it started. Through cmd, because what taskkill says about a process that is already going would end this script
        cmd /c "taskkill /T /F /PID $($Run.Id) >nul 2>&1"
        $Run.WaitForExit(10000) | Out-Null
    }

    $Lines = @(Get-Content $Log -Encoding UTF8 -ErrorAction SilentlyContinue) + @(Get-Content "$Log.err" -Encoding UTF8 -ErrorAction SilentlyContinue)
    $Lines | Set-Content $Log -Encoding UTF8
    Remove-Item "$Log.err" -ErrorAction SilentlyContinue

    $Passed = 0; $Failed = 0

    foreach ($Line in $Lines) {
        # Also "Dark: 26 passed, 0 failed", but not "ALL: ...", which is the sum of lines before it
        if ($Line -match '^\s*(?:(?!ALL:)\w+: )?(\d+) passed, (\d+) failed') { $Passed += [int]$Matches[1]; $Failed += [int]$Matches[2] }
        elseif ($Line -match '^Ran (\d+) tests? in') { $Passed += [int]$Matches[1] }
    }

    $Problem = if (-not $Ended) { "stopped after $Minutes minutes" }
        elseif ($Run.ExitCode -ne 0) { if ($Failed -gt 0) { "$Failed failed" } else { "ended with exit code $($Run.ExitCode)" } }
        elseif ($Failed -gt 0) { "$Failed failed" }
        elseif ($Passed -eq 0) { "checked nothing" }
        else { "" }

    return [pscustomobject]@{ Ok = $Problem -eq ""; Problem = $Problem; Passed = $Passed; Lines = $Lines; Seconds = [int]$Clock.Elapsed.TotalSeconds }
}

# Account Control takes long, so only the test files that failed are run again. Many at once are a real problem, not bad luck.
function Invoke-Again($Suite, $First, [string]$Log) {
    $Names = @()

    foreach ($Line in $First.Lines) { if ($Suite.Name -eq "AccountControl" -and $Line -match '^FAILED: (test_.+)$') { $Names = @($Matches[1] -split ",\s*") } }

    if ($Suite.Name -ne "AccountControl") { return Invoke-Suite $Suite $Log }
    if ($Names.Count -eq 0 -or $Names.Count -gt 6) { return $null }

    foreach ($Name in $Names) {
        $Again = Invoke-Suite $Suite ($Log -replace '\.txt$', "-$Name.txt") @("-Only", $Name, "-Exact")
        if (-not $Again.Ok) { return $Again }
    }

    return $Again
}

$Rows = @()

foreach ($Suite in $Suites) {
    if ($OnGitHub) { Write-Host "::group::$($Suite.Name)" } else { Write-Host ""; Write-Host "== $($Suite.Name)" }

    $Log = Join-Path $Results "$($Suite.Name).txt"
    $First = Invoke-Suite $Suite $Log @(if ($Suite.Name -eq "AccountControl") { $ControlPart })
    $Last = $First
    $Result = "passed"

    if (-not $First.Ok) {
        $First.Lines | Out-Host
        Write-Host "$($Suite.Name): $($First.Problem). Running it once more."

        $Again = Invoke-Again $Suite $First (Join-Path $Results "$($Suite.Name)-again.txt")
        if ($Again) { $Last = $Again }

        if ($Last.Ok) { $Result = "passed on the second try (first: $($First.Problem))" }
        else { if ($Again) { $Last.Lines | Out-Host }; $Result = "FAILED: $($Last.Problem)" }
    }

    $Left = @($First.Lines | Where-Object { $_ -match '^\s*SKIPPED' }) # what a suite left out, such as while Roblox is open
    $Left | Out-Host

    if ($OnGitHub) {
        Write-Host "::endgroup::"
        if (-not $Last.Ok) { Write-Host "::error title=$($Suite.Name)::$Result" } elseif (-not $First.Ok) { Write-Host "::warning title=$($Suite.Name)::$Result" }
    }

    $Rows += [pscustomobject]@{ Suite = $Suite.Name; Result = $Result; Checks = $First.Passed; "Left out" = $Left.Count; Seconds = $First.Seconds; Ok = $Last.Ok }
    Write-Host "$($Suite.Name): $Result, $($First.Passed) checks passed in $($First.Seconds) s"
}

$Bad = @($Rows | Where-Object { -not $_.Ok })
$Checks = ($Rows | Measure-Object Checks -Sum).Sum

Write-Host ""
$Rows | Format-Table Suite, Result, Checks, "Left out", Seconds -AutoSize | Out-String -Width 200 | Write-Host

if ($env:GITHUB_STEP_SUMMARY) {
    $Table = @("| Suite | Result | Checks passed | Left out | Seconds |", "|---|---|---|---|---|")
    $Table += $Rows | ForEach-Object { "| $($_.Suite) | $($_.Result) | $($_.Checks) | $($_.'Left out') | $($_.Seconds) |" }
    $Table | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($Bad.Count -gt 0) { Write-Host "FAILED: $(@($Bad.Suite) -join ', '). This must not be released."; exit 1 }

Write-Host "All $($Rows.Count) suites passed ($Checks checks)."
exit 0
