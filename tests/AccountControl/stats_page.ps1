# What the Stats tab of the test copy shows, as JSON (for test_22b_stats_page.py). Works through UI Automation: the window need not be in front.
#   -Pick gamma    clicks that account's row      -Choose Gold    picks that number for the graph
param([string]$Pick, [string]$Choose, [string]$Span)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$AE = [System.Windows.Automation.AutomationElement]
$Type = [System.Windows.Automation.ControlType]
$App = Get-Process "Roblox Account Manager" | Where-Object { $_.Path -and $_.Path.StartsWith((Join-Path $env:RAM_TEST_DIR ""), "OrdinalIgnoreCase") }

function Find($In, $Property, $Value) { $In.FindFirst("Descendants", (New-Object System.Windows.Automation.PropertyCondition($Property, $Value))) }
function FindAll($In, $Kind) { @($In.FindAll("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $Kind)))) }
function Text($Id) { $Found = Find $Window $AE::AutomationIdProperty $Id; if ($Found) { $Found.Current.Name } }

$Window = $AE::FromHandle($App.MainWindowHandle)
$List = Find $Window $AE::AutomationIdProperty "StatsView"
$Box = Find $Window $AE::AutomationIdProperty "StatChoice"
$Select = [System.Windows.Automation.SelectionItemPattern]::Pattern

function Rows { FindAll $List $Type::DataItem }
function Cells($Row) { @(FindAll $Row $Type::Text | ForEach-Object { $_.Current.Name }) }

if ($Pick) { foreach ($Row in Rows) { if (@(Cells $Row)[0] -eq $Pick) { $Row.GetCurrentPattern($Select).Select() } } }

function Chosen { if ($Box) { @($Box.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() | ForEach-Object { $_.Current.Name })[0] } }

# The list closes by itself when another window comes in front: then once more
if ($Choose) { foreach ($Try in 1..6) {
    if ((Chosen) -eq $Choose) { break }
    $Open = $Box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $Open.Expand()
    Start-Sleep -Milliseconds 300
    foreach ($Item in FindAll $Box $Type::ListItem) { if ($Item.Current.Name -eq $Choose) { $Item.GetCurrentPattern($Select).Select() } }
    $Open.Collapse()
    Start-Sleep -Milliseconds 200
} }

# -Span "Last week": how far back the graph goes
if ($Span) { foreach ($Try in 1..6) {
    $Spans = Find $Window $AE::AutomationIdProperty "StatSpanChoice"
    $Now = @($Spans.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() | ForEach-Object { $_.Current.Name })[0]
    if ($Now -eq $Span) { break }
    $Open = $Spans.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $Open.Expand()
    Start-Sleep -Milliseconds 300
    foreach ($Item in FindAll $Spans $Type::ListItem) { if ($Item.Current.Name -eq $Span) { $Item.GetCurrentPattern($Select).Select() } }
    $Open.Collapse()
    Start-Sleep -Milliseconds 200
} }

if ($Pick -or $Choose -or $Span) { Start-Sleep -Milliseconds 300 }

$All = @(Rows)

@{
    Title = Text "GraphTitle"; Now = Text "GraphNow"; Chosen = Chosen
    Columns = @(FindAll $List $Type::HeaderItem | ForEach-Object { $_.Current.Name })
    Rows = @($All | ForEach-Object { , @(Cells $_) })
    Ids = @($All | ForEach-Object { $_.GetRuntimeId() -join "." }) # a row that is made again gets another one
    Selected = @($All | Where-Object { $_.GetCurrentPattern($Select).Current.IsSelected } | ForEach-Object { @(Cells $_)[0] })
} | ConvertTo-Json -Depth 4 -Compress
