<#
Works the window of the test copy from outside, without needing it in front (UI Automation), for lib.window.
The copy is the one listening on -Port. -Do: open (a page by its name in the sidebar, usually NavControl), toggle and press
(what is called -With), names (kind and text of everything on the page), keys (what a letter on the keyboard would press),
stall (for -With seconds: the longest time in ms the window did not answer).
#>
param([int]$Port, [string]$Do, [string]$With = "")

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$Id = (Get-NetTCPConnection -LocalPort $Port -State Listen)[0].OwningProcess
$Mine = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, [int]$Id)
$Windows = @($AE::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $Mine))
$Main = $Windows | Where-Object { $_.FindFirst("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, "NavControl"))) } | Select-Object -First 1

function By([string]$Property, $Is) { ,@($Main.FindAll("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::$Property, $Is)))) }

switch ($Do) {
    "open" { (By AutomationIdProperty $With)[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
    { $_ -in "select", "tick" } { # the row of the accounts list that holds this text, or its box
        $List = (By AutomationIdProperty "AccountsView")[0]
        $Has = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $With)
        $Row = $List.FindAll("Children", [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.FindFirst("Descendants", $Has) } | Select-Object -First 1
        if ($Do -eq "select") { $Row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
        else { $Row.FindFirst("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox))).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
    }
    "pick" { # the row that holds this text, of any list
        $Row = (By NameProperty $With)[0]
        while ($Row -and $Row.Current.ControlType -ne [System.Windows.Automation.ControlType]::DataItem) { $Row = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($Row) }
        $Row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    "toggle" { (By NameProperty $With)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
    "press" { (By NameProperty $With)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
    "names" { foreach ($Each in $Main.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)) { "$($Each.Current.ControlType.ProgrammaticName)|$($Each.Current.AutomationId)|$($Each.Current.Name)" } }
    "keys" { foreach ($Each in $Main.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)) { if ($Each.Current.AccessKey) { "$($Each.Current.Name)=$($Each.Current.AccessKey)" } } }
    "stall" {
        Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll")] public static extern System.IntPtr SendMessageTimeout(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l, uint f, uint t, out System.IntPtr r);'
        $H = [IntPtr]$Main.Current.NativeWindowHandle; $Longest = 0; $End = (Get-Date).AddSeconds([double]$With); $R = [IntPtr]::Zero
        while ((Get-Date) -lt $End) { $T = [Diagnostics.Stopwatch]::StartNew(); [void][W.U]::SendMessageTimeout($H, 0, 0, 0, 0, 30000, [ref]$R); $Longest = [Math]::Max($Longest, $T.ElapsedMilliseconds); Start-Sleep -Milliseconds 10 }
        [int]$Longest
    }
}
