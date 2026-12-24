<# For test_24: reads or uses the controls scripts made, on the Account Control page of the test copy. It needs no focus.
   -Do list: "type|name|left|top|value" of each; toggle, slide, type or pick: what the user would do to the nth of its kind. #>
param([string]$Do, [int]$At = 0, [string]$To = "")

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$Types = [System.Windows.Automation.ControlType]
$Tree = [System.Windows.Automation.TreeWalker]::ControlViewWalker
$Mine = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, [int]$env:RAM_TEST_PID)

function Get-Pattern($Of, $Kind) { $Of.GetCurrentPattern($Kind::Pattern) }

# The script's controls come after the title "Script controls", beside it on the page
$Title = $AE::RootElement.FindFirst("Descendants", (New-Object System.Windows.Automation.AndCondition($Mine, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "Script controls")))))
$Found = @()
for ($Each = $Tree.GetNextSibling($Title); $Each; $Each = $Tree.GetNextSibling($Each)) { $Found += $Each }

if ($Do -eq "list") {
    foreach ($Each in $Found) {
        $Now = $Each.Current
        $Value = ""
        if ($Now.ControlType -eq $Types::CheckBox) { $Value = (Get-Pattern $Each ([System.Windows.Automation.TogglePattern])).Current.ToggleState }
        elseif ($Now.ControlType -eq $Types::Slider -or $Now.ControlType -eq $Types::ProgressBar) { $Value = (Get-Pattern $Each ([System.Windows.Automation.RangeValuePattern])).Current.Value.ToString([cultureinfo]::InvariantCulture) }
        elseif ($Now.ControlType -eq $Types::Edit) { $Value = (Get-Pattern $Each ([System.Windows.Automation.ValuePattern])).Current.Value }
        "$($Now.ControlType.ProgrammaticName.Substring(12))|$($Now.Name)|$([int]$Now.BoundingRectangle.Left)|$([int]$Now.BoundingRectangle.Top)|$Value"
    }
}
else {
    $Kind = @{ toggle = $Types::CheckBox; slide = $Types::Slider; type = $Types::Edit; pick = $Types::ComboBox }[$Do]
    $It = @($Found | Where-Object { $_.Current.ControlType -eq $Kind })[$At]
    if ($Do -eq "toggle") { (Get-Pattern $It ([System.Windows.Automation.TogglePattern])).Toggle() }
    elseif ($Do -eq "slide") { (Get-Pattern $It ([System.Windows.Automation.RangeValuePattern])).SetValue([double]::Parse($To, [cultureinfo]::InvariantCulture)) }
    elseif ($Do -eq "type") { (Get-Pattern $It ([System.Windows.Automation.ValuePattern])).SetValue($To) }
    elseif ($Do -eq "pick") {
        (Get-Pattern $It ([System.Windows.Automation.ExpandCollapsePattern])).Expand()
        foreach ($Try in 1..25) { # the list opens in its own time
            # it closes by itself when another window comes to the front meanwhile
            $Opens = Get-Pattern $It ([System.Windows.Automation.ExpandCollapsePattern])
            if ($Opens.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Collapsed) { $Opens.Expand() }
            Start-Sleep -Milliseconds 200
            $Item = @($It.FindAll("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $Types::ListItem))))[[int]$To]
            if ($Item) { break }
        }
        (Get-Pattern $Item ([System.Windows.Automation.SelectionItemPattern])).Select()
        (Get-Pattern $It ([System.Windows.Automation.ExpandCollapsePattern])).Collapse()
    }
}
