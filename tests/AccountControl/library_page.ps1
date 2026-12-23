<# For test_33: the Executor tab's saved scripts in the test copy, as the user would work them. It needs no focus.
   -Do box: the text in the box; type: puts -With there; fill: a comment that long; list: opens and closes the list; pick: a script by name;
   press: a button of the page; asked: what a message of the app says; answer: a button of that message; name: types in it;
   picked: what the list shows; shut: closes a message that a pick brought up; says: the line below the box; close: closes the window. #>
param([string]$Do, [string]$With = "")

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$Types = [System.Windows.Automation.ControlType]
[Console]::OutputEncoding = [Text.Encoding]::UTF8

function Is([string]$Property, $Value) { New-Object System.Windows.Automation.PropertyCondition($AE::$Property, $Value) }
function Get-Pattern($Of, $Kind) { $Of.GetCurrentPattern($Kind::Pattern) }
function Find($In, $What) { $In.FindFirst("Descendants", $What) }

Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern System.IntPtr FindWindowEx(System.IntPtr p, System.IntPtr a, string c, string t); [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p); [DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h); [DllImport("user32.dll")] public static extern int GetWindowTextLength(System.IntPtr h); [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n); [DllImport("user32.dll")] public static extern System.IntPtr GetWindow(System.IntPtr h, uint c); [DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);'

# The app's windows by handle: going through every window of the PC with UI Automation takes seconds when it is busy.
# A message is owned by the main window; the main window by none.
function Get-Handle([bool]$Message) {
    $Each = [IntPtr]::Zero; $Of = [uint32]0; $Class = New-Object Text.StringBuilder 200
    while (($Each = [W.U]::FindWindowEx([IntPtr]::Zero, $Each, [NullString]::Value, [NullString]::Value)) -ne [IntPtr]::Zero) {
        [void][W.U]::GetWindowThreadProcessId($Each, [ref]$Of)
        if ($Of -ne [int]$env:RAM_TEST_PID -or -not [W.U]::IsWindowVisible($Each) -or [W.U]::GetWindowTextLength($Each) -eq 0) { continue } # an open list has no title
        [void][W.U]::GetClassName($Each, $Class, 200)
        if ($Class.ToString().StartsWith("HwndWrapper") -and ([W.U]::GetWindow($Each, 4) -ne [IntPtr]::Zero) -eq $Message) { return $Each }
    }
}

function Get-Message {
    foreach ($Try in 1..15) {
        if ($Found = Get-Handle $true) { return $AE::FromHandle($Found) }
        Start-Sleep -Milliseconds 100
    }
}

# While a pick waits for its message to be answered, nothing can be asked of the window with UI Automation. So: the X of that message
if ($Do -eq "shut") {
    foreach ($Try in 1..200) {
        if ($Found = Get-Handle $true) { [void][W.U]::PostMessage($Found, 0x10, [IntPtr]::Zero, [IntPtr]::Zero); "shut"; return }
        Start-Sleep -Milliseconds 100
    }
    return
}

$Main = $AE::FromHandle((Get-Handle $false))

switch ($Do) {
    "box" { (Get-Pattern (Find $Main (Is AutomationIdProperty "ScriptBox")) ([System.Windows.Automation.ValuePattern])).Current.Value }
    "says" { (Find $Main (Is AutomationIdProperty "LibraryState")).Current.Name }
    "type" { (Get-Pattern (Find $Main (Is AutomationIdProperty "ScriptBox")) ([System.Windows.Automation.ValuePattern])).SetValue($With) }
    "fill" { (Get-Pattern (Find $Main (Is AutomationIdProperty "ScriptBox")) ([System.Windows.Automation.ValuePattern])).SetValue("--" + "a" * [int]$With) }
    "list" {
        $List = Get-Pattern (Find $Main (Is AutomationIdProperty "LibraryPicker")) ([System.Windows.Automation.ExpandCollapsePattern])
        $List.Expand(); Start-Sleep -Milliseconds 400; $List.Collapse()
    }
    "pick" {
        $Picker = Find $Main (Is AutomationIdProperty "LibraryPicker")
        foreach ($Try in 1..25) { # the list closes by itself when another window comes in front: then once more
            (Get-Pattern $Picker ([System.Windows.Automation.ExpandCollapsePattern])).Expand()
            Start-Sleep -Milliseconds 200
            $Item = $Picker.FindAll("Descendants", (Is ControlTypeProperty $Types::ListItem)) | Where-Object { $_.Current.Name -eq $With } | Select-Object -First 1
            if ($Item) { break }
        }
        (Get-Pattern $Item ([System.Windows.Automation.SelectionItemPattern])).Select()
        (Get-Pattern $Picker ([System.Windows.Automation.ExpandCollapsePattern])).Collapse()
    }
    "picked" { @((Get-Pattern (Find $Main (Is AutomationIdProperty "LibraryPicker")) ([System.Windows.Automation.SelectionPattern])).Current.GetSelection())[0].Current.Name }
    "press" { (Get-Pattern (Find $Main (New-Object System.Windows.Automation.AndCondition((Is NameProperty $With), (Is ControlTypeProperty $Types::Button)))) ([System.Windows.Automation.InvokePattern])).Invoke() }
    "asked" { $Message = Get-Message; if ($Message) { (@($Message.FindAll("Descendants", (Is ControlTypeProperty $Types::Text))) | ForEach-Object { $_.Current.Name }) -join " " } }
    "name" { (Get-Pattern (Find (Get-Message) (Is AutomationIdProperty "Line")) ([System.Windows.Automation.ValuePattern])).SetValue($With) }
    "answer" { (Get-Pattern (Find (Get-Message) (New-Object System.Windows.Automation.AndCondition((Is NameProperty $With), (Is ControlTypeProperty $Types::Button)))) ([System.Windows.Automation.InvokePattern])).Invoke() }
    "close" { (Get-Pattern $Main ([System.Windows.Automation.WindowPattern])).Close() }
}
