<#
Works the window of the test copy from outside, without needing it in front (UI Automation), for lib.window.
The copy is the one listening on -Port. -Do: open (a page by its name in the sidebar, usually NavControl), toggle and press
(what is called -With), id (tells whether what is called -With is still the same control), names (kind and text of everything on the page), keys (what a letter on the keyboard would press),
top (scrolls the list with that id up, then names),
stall (for -With seconds: the longest time in ms the window did not answer).
#>
param([int]$Port, [string]$Do, [string]$With = "")

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$Listening = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
$Id = if ($Listening) { $Listening[0].OwningProcess } else { [int]$env:RAM_TEST_PID } # Account Control can be stopped
# By its handle: looking through all windows of the desktop waits for every one that is busy, also those of other programs
$Main = foreach ($Try in 1..20) {
    $Handle = (Get-Process -Id $Id).MainWindowHandle
    if ($Handle -ne [IntPtr]::Zero) { $AE::FromHandle($Handle); break }
    Start-Sleep -Milliseconds 250
}

function By([string]$Property, $Is) { ,@($Main.FindAll("Descendants", (New-Object System.Windows.Automation.PropertyCondition($AE::$Property, $Is)))) }
# Everything on the page, asked for in one go: one by one takes half a minute when the list is long and the PC busy
function Names {
    $Ask = New-Object System.Windows.Automation.CacheRequest
    foreach ($Each in $AE::ControlTypeProperty, $AE::AutomationIdProperty, $AE::NameProperty) { $Ask.Add($Each) }
    $Ask.AutomationElementMode = "None"
    $Asking = $Ask.Activate()
    try { foreach ($Each in $Main.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)) { "$($Each.Cached.ControlType.ProgrammaticName)|$($Each.Cached.AutomationId)|$($Each.Cached.Name)" } }
    finally { $Asking.Dispose() }
}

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
        while ($Row -and $Row.Current.ControlType -notin [System.Windows.Automation.ControlType]::DataItem, [System.Windows.Automation.ControlType]::ListItem) { $Row = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($Row) }
        $Row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    "toggle" { (By NameProperty $With)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
    "press" { # not [0]: a tooltip that is open can have the same name
        (By NameProperty $With | ForEach-Object { $_ } | Where-Object { $_.GetSupportedPatterns() -contains [System.Windows.Automation.InvokePattern]::Pattern } | Select-Object -First 1).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    "id" { (By NameProperty $With)[0].GetRuntimeId() -join "." }
    "names" { Names }
    "maximize" { $Main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState("Maximized") } # room for every column
    "top" { # scrolls the list with this id to its first line, and says what the page shows then
        (By AutomationIdProperty $With)[0].GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1, 0)
        Start-Sleep -Milliseconds 500
        Names
    }
    "rules" { # opens the rules from the Stats tab and says what that window shows
        (By NameProperty "Rules$([char]0x2026)")[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 1
        Names
    }
    "drop" { # ticks a box in a dropdown (With: "what opens it|the box") and says what the page shows then. At once: a dropdown closes when another window comes in front
        $Opens, $Box = $With -split "\|"
        foreach ($Try in 1..10) {
            try {
                (By NameProperty $Opens)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                (By NameProperty $Box)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
                break
            } catch { if ($Try -eq 10) { "drop: $_" }; Start-Sleep -Milliseconds 400 }
        }
        Start-Sleep -Milliseconds 300
        Names
    }
    "keys" { foreach ($Each in $Main.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)) { if ($Each.Current.AccessKey) { "$($Each.Current.Name)=$($Each.Current.AccessKey)" } } }
    "stall" {
        Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll")] public static extern System.IntPtr SendMessageTimeout(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l, uint f, uint t, out System.IntPtr r);'
        $H = [IntPtr]$Main.Current.NativeWindowHandle; $Longest = 0; $End = (Get-Date).AddSeconds([double]$With); $R = [IntPtr]::Zero
        while ((Get-Date) -lt $End) { $T = [Diagnostics.Stopwatch]::StartNew(); [void][W.U]::SendMessageTimeout($H, 0, 0, 0, 0, 30000, [ref]$R); $Longest = [Math]::Max($Longest, $T.ElapsedMilliseconds); Start-Sleep -Milliseconds 10 }
        [int]$Longest
    }
}
