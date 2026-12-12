# GUI test of M9 "Restore partition table" (Windows PowerShell 5.1, UI Automation only, no mouse/keyboard).
# Copies the image to tests\out\gui-restore.img, launches the app on the COPY (RunAsInvoker, never elevated), drives the dialog through
# UI Automation attached ONLY to the process this script started, then validates the resulting table.
param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\src\OpenSalvage\bin\Release\net10.0-windows\OpenSalvage.exe'),
    [string]$Image = (Join-Path $PSScriptRoot 'images\cleaned-fat32.img'),
    [int]$TimeoutSec = 40
)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -Namespace Native -Name Win -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string l); [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr h, ref System.Drawing.Point p);'
[void][Native.Win]::SetProcessDPIAware()   # UIA rectangles and ScreenToClient then use physical pixels, like the app
$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
$Exe = (Resolve-Path $Exe).Path
$Image = (Resolve-Path $Image).Path
$out = Join-Path $PSScriptRoot 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$img = Join-Path $out 'gui-restore.img'
$snap = Join-Path $out 'gui-restore-snapshot.img'
$bak = Join-Path $out 'gui-restore.osptbak'
Remove-Item $img, $snap, $bak, ($bak + '.txt') -ErrorAction SilentlyContinue
Copy-Item $Image $img
if (-not $env:DOTNET_ROOT) { $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet' }
$env:__COMPAT_LAYER = 'RunAsInvoker'
$fail = 0
function Bad($m) { Write-Output "FAIL: $m"; $script:fail++ }

function Find-Win($procId, [scriptblock]$pred, $sec = 15) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $sec) {
        $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
        try {   # UIA calls time out while the app is busy opening a modal dialog: just try again
            foreach ($w in $AE::RootElement.FindAll($TS::Children, $cond)) {
                $r = $null; try { $r = & $pred $w } catch { }
                if ($r) { return $r }
            }
        } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $null
}
function By-Id($root, $id) { $root.FindFirst($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id))) }
function By-Name($root, $name, $type) {
    $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)), (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
    $root.FindFirst($TS::Descendants, $c)
}
function Click($el) { [void][Native.Win]::PostMessage([IntPtr]$el.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) }  # BM_CLICK, non-blocking
function All-Text($root) {
    $t = @(); foreach ($e in $root.FindAll($TS::Descendants, [Windows.Automation.Condition]::TrueCondition)) { if ($e.Current.Name) { $t += $e.Current.Name } }
    $t -join ' | '
}

$p = Start-Process -FilePath $Exe -ArgumentList ('"' + $img + '"') -PassThru
$procId = $p.Id
Write-Output "Started OpenSalvage PID $procId on $img"
try {
    $main = Find-Win $procId { param($w) if ($w.Current.Name -like 'OpenSalvage*') { $w } } 20
    if (-not $main) { Bad 'no main window'; throw 'stop' }
    # 1. lost-partition notice + banner button
    $btn = $null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec -and -not $btn) {
        Start-Sleep -Milliseconds 400
        $b = By-Id $main 'BannerButton'
        if ($b -and -not $b.Current.IsOffscreen -and $b.Current.Name -like 'Restore partition table*' -and $b.Current.IsEnabled) { $btn = $b }
    }
    if (-not $btn) { Bad 'banner button "Restore partition table..." not shown'; throw 'stop' }
    Write-Output 'OK: banner shows lost-partition notice with button "Restore partition table..."'
    # 2. open dialog
    Click $btn
    $dlg = Find-Win $procId { param($w) if (By-Id $w 'BackupPath') { $w } } 15
    if (-not $dlg) { Bad 'restore dialog did not open'; throw 'stop' }
    Write-Output "OK: dialog '$($dlg.Current.Name)' opened"
    # 3. partition listed and checked
    $list = By-Id $dlg 'PartitionList'
    $items = @($list.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))))
    Write-Output "PARTITIONS LISTED: $($items.Count)"
    if ($items.Count -ne 1) { Bad "expected 1 partition, got $($items.Count)" }
    else {
        Write-Output "  item: $($items[0].Current.Name)"
        $state = $null
        try { $state = $items[0].GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } catch { }
        if ($state -eq 'On') { Write-Output 'OK: partition is checked' } else { Bad "partition not checked (toggle state: $state)" }
        if ($items[0].Current.Name -notmatch 'FAT32|CLEANTEST') { Write-Output "NOTE: item name has no file system text (subitems may be separate): $($items[0].Current.Name)" }
    }
    $gpt = By-Id $dlg 'StyleGpt'
    $gs = $gpt.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    if ($gs) { Write-Output 'OK: GPT selected' } else { Bad 'GPT not selected' }
    Write-Output ("SUMMARY: " + (By-Id $dlg 'SummaryText').Current.Name)
    $ok = By-Id $dlg 'RestoreButton'
    if ($ok.Current.IsEnabled) { Bad 'Restore button enabled before the required checkbox' } else { Write-Output 'OK: Restore disabled until the checkbox is ticked' }
    # 4. backup path, checkbox, Restore
    (By-Id $dlg 'BackupPath').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($bak)
    $chk = By-Id $dlg 'ConfirmCopied'
    $chk.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Start-Sleep -Milliseconds 500
    $ok = By-Id $dlg 'RestoreButton'
    if (-not $ok.Current.IsEnabled) { Bad ("Restore button still disabled. Problem: '" + (By-Id $dlg 'ProblemText').Current.Name + "' Backup: '" + (By-Id $dlg 'BackupMessage').Current.Name + "'"); throw 'stop' }
    Click $ok
    # 5. confirmation -> Yes
    $conf = Find-Win $procId { param($w) $y = By-Id $w '6'; if ($y) { $y } } 10
    if (-not $conf) { Bad 'no confirmation (Yes button)'; throw 'stop' }
    Write-Output 'OK: confirmation shown, answering Yes'
    Click $conf
    # 6. result message
    $res = Find-Win $procId { param($w) $mb = $w.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty,'#32770'))); foreach ($m in $mb) { if ((All-Text $m) -match 'partition table was restored|could not be restored') { return $m } } } 25
    if (-not $res) { Bad "no result message"; throw "stop" }
    $txt = All-Text $res
    Write-Output "RESULT MESSAGE: $txt"
    if ($txt -notmatch 'was restored') { Bad 'result message does not say restored' }
    if ($txt -notmatch 'click Cancel') { Bad 'result message lacks the "click Cancel" hint' }
    if ($txt -notmatch [regex]::Escape($bak)) { Bad 'result message lacks the backup path' }
    $okb = By-Id $res '2'
    if ($okb) { Click $okb } else { Bad 'no OK button on result message' }
    Start-Sleep -Milliseconds 1500
    # 7. banner / log
    $main = Find-Win $procId { param($w) if ($w.Current.Name -like 'OpenSalvage*') { $w } } 5
    $banner = All-Text $main
    if ($banner -match 'Partition table restored') { Write-Output 'OK: banner says the partition table was restored' } else { Bad "banner does not say restored: $banner" }
    if (Test-Path $bak) { Write-Output "OK: backup file exists ($((Get-Item $bak).Length) bytes)" } else { Bad 'backup file missing' }
    if (Test-Path ($bak + '.txt')) { Write-Output 'OK: description file exists next to the backup' } else { Bad 'description file missing' }
    Copy-Item $img $snap   # the restored state, validated after the app is closed

    # 9. Tools > Undo a partition-table restore... on the same image (file dialog by AutomationId / control type only)
    $tools = By-Name $main 'Tools' ([Windows.Automation.ControlType]::MenuItem)
    if (-not $tools) { Bad 'Tools menu not found'; throw 'stop' }
    $tools.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 600
    $undoItem = $null
    foreach ($mi in $AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [Windows.Automation.ControlType]::MenuItem)))) {
        if ($mi.Current.ProcessId -eq $procId -and $mi.Current.Name -like 'Undo a partition-table restore*') { $undoItem = $mi; break }
    }
    if (-not $undoItem) { Bad 'menu item "Undo a partition-table restore" not found'; throw 'stop' }
    if (-not $undoItem.Current.IsEnabled) { Bad 'Undo menu item is disabled'; throw 'stop' }
    # The drop-down may not be laid out yet: an empty rectangle (Infinity/NaN) means "not on screen yet", so wait for it.
    $rc = $undoItem.Current.BoundingRectangle
    for ($try = 0; ($rc.IsEmpty -or [double]::IsNaN($rc.X) -or $rc.Width -le 0) -and $try -lt 25; $try++) {
        Start-Sleep -Milliseconds 200
        try { $tools.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand() } catch { }
        $rc = $undoItem.Current.BoundingRectangle
    }
    if ($rc.IsEmpty -or [double]::IsNaN($rc.X) -or $rc.Width -le 0) { Bad 'Undo menu item never appeared on screen (Tools menu did not open)'; throw 'stop' }
    # InvokePattern would block every further UI Automation call to the app while the modal file dialog is open, so the item
    # is clicked with window messages (mouse move, button down, button up) posted to the drop-down window that owns it.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $anc = $walker.GetParent($undoItem); $hw = [IntPtr]::Zero
    while ($anc -and $hw -eq [IntPtr]::Zero) { $hw = [IntPtr]$anc.Current.NativeWindowHandle; if ($hw -eq [IntPtr]::Zero) { $anc = $walker.GetParent($anc) } }
    if ($hw -eq [IntPtr]::Zero) { Bad 'no window handle for the Tools drop-down'; throw 'stop' }
    $rc = $undoItem.Current.BoundingRectangle
    if ($rc.IsEmpty -or [double]::IsNaN($rc.X)) { Bad 'Undo menu item lost its position on screen'; throw 'stop' }
    $pt = New-Object System.Drawing.Point([int]($rc.X + $rc.Width / 2), [int]($rc.Y + $rc.Height / 2))
    [void][Native.Win]::ScreenToClient($hw, [ref]$pt)
    $lp = [IntPtr](($pt.Y -shl 16) -bor ($pt.X -band 0xFFFF))
    [void][Native.Win]::PostMessage($hw, 0x0200, [IntPtr]::Zero, $lp)   # WM_MOUSEMOVE
    Start-Sleep -Milliseconds 200
    [void][Native.Win]::PostMessage($hw, 0x0201, [IntPtr]1, $lp)        # WM_LBUTTONDOWN
    [void][Native.Win]::PostMessage($hw, 0x0202, [IntPtr]::Zero, $lp)   # WM_LBUTTONUP
    $fd = Find-Win $procId { param($w) $e = By-Id $w '1148'; if ($e) { $w } } 15
    if (-not $fd) {
        try { foreach ($w in $AE::RootElement.FindAll($TS::Children, (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)))) {
            Write-Output ('  top-level: class=' + $w.Current.ClassName + ' name=' + $w.Current.Name)
            foreach ($e in $w.FindAll($TS::Descendants, [Windows.Automation.Condition]::TrueCondition)) { if ($e.Current.AutomationId -match '^\d+$') { Write-Output ('    id=' + $e.Current.AutomationId + ' type=' + $e.Current.ControlType.ProgrammaticName + ' name=' + $e.Current.Name) } }
        } } catch { Write-Output "  (diagnostic dump failed: $_)" }
        Bad 'file dialog did not open'; throw 'stop' }
    Write-Output 'OK: file dialog opened'
    # the file-name box is a native Edit (id 1148, innermost of ComboBoxEx32/ComboBox/Edit) without a UIA value pattern: WM_SETTEXT
    $edit = $fd.FindFirst($TS::Descendants, (New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::AutomationIdProperty, '1148')), (New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty, 'Edit')))))
    if (-not $edit -or $edit.Current.NativeWindowHandle -eq 0) { Bad 'no file-name edit (id 1148) in the file dialog'; throw 'stop' }
    [void][Native.Win]::SendMessage([IntPtr]$edit.Current.NativeWindowHandle, 0x000C, [IntPtr]::Zero, $bak)   # WM_SETTEXT
    Start-Sleep -Milliseconds 300
    $openBtn = $fd.FindFirst($TS::Descendants, (New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::AutomationIdProperty, '1')), (New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty, 'Button')))))   # id 1 = IDOK (a list item can also have id 1)
    if (-not $openBtn) { Bad 'no Open button (id 1) in the file dialog'; throw 'stop' }
    Click $openBtn
    $conf = Find-Win $procId { param($w) $mb = $w.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty,'#32770'))); foreach ($m in $mb) { if (((All-Text $m) -match 'Put the original sectors back') -and (By-Id $m '6')) { return $m } } } 20
    if (-not $conf) {
        try { foreach ($w in $AE::RootElement.FindAll($TS::Children, (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)))) { Write-Output ('  window: ' + $w.Current.ClassName + ' | ' + (All-Text $w)) } } catch { }
        Bad 'no undo confirmation'; throw 'stop' }
    Write-Output "UNDO CONFIRMATION: $(All-Text $conf)"
    Click (By-Id $conf '6')
    $ures = Find-Win $procId { param($w) $mb = $w.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty,'#32770'))); foreach ($m in $mb) { if ((All-Text $m) -match 'original sectors were put back|could not|Nothing was written') { return $m } } } 25
    if (-not $ures) { Bad 'no undo result message'; throw 'stop' }
    $utxt = All-Text $ures
    Write-Output "UNDO RESULT: $utxt"
    if ($utxt -notmatch 'original sectors were put back') { Bad 'undo result does not say the sectors were put back' }
    $okb = By-Id $ures '2'
    if ($okb) { Click $okb } else { Bad 'no OK button on undo result' }
    Start-Sleep -Milliseconds 1500
    $main = Find-Win $procId { param($w) if ($w.Current.Name -like 'OpenSalvage*') { $w } } 5
    if ((All-Text $main) -match 'restore undone|original partition sectors') { Write-Output 'OK: banner says the restore was undone' } else { Bad 'banner does not say undone' }
}
catch { if ("$_" -ne 'stop') { Bad "exception: $_" } }
finally {
    # close ONLY the process this script started
    $p.Refresh()
    if (-not $p.HasExited) { [void]$p.CloseMainWindow(); if (-not $p.WaitForExit(8000)) { Stop-Process -Id $procId -Force } }
}
# 8. validate the restored table (snapshot taken before the undo) with the independent validator
$val = Join-Path $PSScriptRoot 'tools\validate-table.cs'
$dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
if (Test-Path $val) {
    $o = & $dotnet run $val -- $snap --expect-gpt --expect-count 1 2>&1
    $o | ForEach-Object { Write-Output "  validate: $_" }
    if ($LASTEXITCODE -ne 0) { Bad "validate-table exit code $LASTEXITCODE" } else { Write-Output 'OK: validate-table accepted the GPT' }
} else { Bad 'validate-table.cs not found' }
# 10. after the undo the image must be byte-identical to the original
$h0 = (Get-FileHash $Image -Algorithm SHA256).Hash; $h1 = (Get-FileHash $img -Algorithm SHA256).Hash
if ($h0 -eq $h1) { Write-Output "OK: image SHA-256 after the GUI undo equals the original ($h1)" } else { Bad "image differs from the original after undo ($h1 vs $h0)" }
Write-Output ("RESULT: " + $(if ($fail -eq 0) { 'PASS' } else { "FAIL ($fail)" }))
exit $fail
