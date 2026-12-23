<#
Tests for animated GIFs in themes and in the Picture widget (UI\Theming\GifReader.cs, UI\Theming\GifPlayer.cs).

  .\run-tests.ps1               every check: offline, with GIFs made by the test in a throw-away folder under %TEMP%. The app's own window is
                                made inside the test, off the screen, without its start-up work
  .\run-tests.ps1 -Compare d    instead: checks the reader against folder d, which holds x.gif files each with an x.raw beside it
                                (every frame in turn as RGBA, made by another program)
  .\run-tests.ps1 -Measure      instead: how much processor time a GIF behind the main window takes
  .\run-tests.ps1 -Picture f     every check, and saves a picture of the Appearance settings on a GIF background to that file
  .\run-tests.ps1 -NoBuild      skip the builds
#>
param([switch]$NoBuild, [string]$Compare = "", [switch]$Measure, [string]$Picture = "")

$ErrorActionPreference = "Stop"
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = (Resolve-Path (Join-Path $Here "..\..")).Path

if (-not $NoBuild) {
    foreach ($Project in @("RBX Alt Manager\RBX Alt Manager.csproj", "tests\Gifs\Runner\Runner.csproj")) {
        dotnet build (Join-Path $Repo $Project) -c Debug -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The build of $Project failed." }
    }
}

$Extra = @(if ($Compare) { "compare"; (Resolve-Path $Compare).Path } elseif ($Measure) { "measure" } elseif ($Picture) { "picture"; $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Picture) })
& (Join-Path $Here "Runner\bin\Debug\net10.0-windows\Runner.exe") (Join-Path $Repo "RBX Alt Manager\bin\Debug\net10.0-windows\win-x64") @Extra
exit $LASTEXITCODE
