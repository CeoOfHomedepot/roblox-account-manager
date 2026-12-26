<#
Tests for the renewal of Roblox sign-in cookies (RBX Alt Manager\Classes\CookieRotation.cs).

  .\run-tests.ps1                 every scenario
  .\run-tests.ps1 -Only 2,8       only those scenarios
  .\run-tests.ps1 -NoBuild        skip the builds

Scenarios: 1 renewal through the pipeline, 2 redirects, 3 not accepted, 4 races and request reuse, 5 parsing
(TryReadSetCookie, IsOutdated, CookieIn), 6 Account.FromCookie and AddByCookie, 7 ImportCookies, 8 Refresh,
9 backoff, 10 RefreshPass, 11 AcceptFromBrowser, 12 Check Health step 2,
13 who can join an account in games (JoinPrivacy.cs; here because it needs the same fake Roblox). Lines starting NOTE report behaviour
that is not pass/fail.

Fully offline: every request goes to a fake handler inside the runner (a dead local proxy catches anything else), the
cookies are made-up strings, and the runner's current folder is a throw-away folder under %TEMP% (AddByCookie saves an
AccountData.json of made-up accounts there), deleted afterwards. Scenario 10 waits a lot (the refresh pass waits 5 seconds
after each account), so its parts (10, 10c, 10d, 10f) run side by side with the rest, each in its own process and folder.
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

$Runner = Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe"
$Groups = @(@("1", "2", "3", "4", "5", "6", "7", "8", "9", "11", "12", "13"), @("10"), @("10c"), @("10d"), @("10f"))

if ($Only.Count -gt 0) {
    $Wanted = @($Only | ForEach-Object { if ($_ -eq "10") { "10", "10c", "10d", "10f" } else { $_ } })
    $Unknown = @($Wanted | Where-Object { ($Groups | ForEach-Object { $_ }) -notcontains $_ })
    if ($Unknown.Count -gt 0) { throw "No such scenario: $Unknown" }
    $Groups = @($Groups | ForEach-Object { , @($_ | Where-Object { $Wanted -contains $_ }) } | Where-Object { $_.Count -gt 0 })
}

$Runs = foreach ($Group in $Groups) {
    $Out = [IO.Path]::GetTempFileName()
    $Run = Start-Process $Runner -ArgumentList (@("`"$AppBuild`"") + $Group) -RedirectStandardOutput $Out -NoNewWindow -PassThru
    $null = $Run.Handle # keeps the exit code readable
    [pscustomobject]@{ Run = $Run; Out = $Out; Name = $Group -join "," }
}

$Passed = 0; $Failed = 0
foreach ($Each in $Runs) {
    $Each.Run.WaitForExit()
    $Text = Get-Content $Each.Out -Encoding utf8
    Remove-Item $Each.Out
    $Text
    $Sum = $Text | Select-String '^(\d+) passed, (\d+) failed' | Select-Object -Last 1
    if ($Sum) { $Passed += [int]$Sum.Matches[0].Groups[1].Value; $Failed += [int]$Sum.Matches[0].Groups[2].Value }
    if (-not $Sum -or $Sum.Line -like "0 passed, 0 failed*" -or ($Each.Run.ExitCode -ne 0 -and $Sum.Matches[0].Groups[2].Value -eq "0")) { $Failed++; "FAILED: the run of scenario $($Each.Name) ended early or checked nothing" }
}

"`nALL: $Passed passed, $Failed failed"
if ($Failed -gt 0) { exit 1 }
