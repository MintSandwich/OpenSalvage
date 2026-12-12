# GUI smoke test (Windows PowerShell 5.1): launches OpenSalvage on an image, waits for the lost-partition notice via UI Automation,
# prints the banner text, whether it fits, the scope combo items, checks crash.log, then closes the app. No mouse/keyboard input.
param(
    [string]$Image = (Join-Path $PSScriptRoot 'images\cleaned-fat32.img'),
    [string]$Exe = (Join-Path $PSScriptRoot '..\src\OpenSalvage\bin\Release\net10.0-windows\OpenSalvage.exe'),
    [int]$TimeoutSec = 30
)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
$Image = (Resolve-Path $Image).Path
$Exe = (Resolve-Path $Exe).Path
if (-not $env:DOTNET_ROOT) { $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet' }
$env:__COMPAT_LAYER = 'RunAsInvoker'
$crash = Join-Path $env:LOCALAPPDATA 'OpenSalvage\crash.log'
$crashBefore = if (Test-Path $crash) { (Get-Item $crash).Length } else { -1 }
$fail = 0
$p = Start-Process -FilePath $Exe -ArgumentList ('"' + $Image + '"') -PassThru
try {
    $win = $null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec -and -not $win) {
        Start-Sleep -Milliseconds 300
        $p.Refresh()
        if ($p.HasExited) { break }
        if ($p.MainWindowHandle -ne [IntPtr]::Zero) { $win = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle) }
    }
    if (-not $win) { Write-Output 'RESULT: FAIL no main window'; $fail++ }
    else {
        $textCond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
        $notice = $null
        while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec -and -not $notice) {
            Start-Sleep -Milliseconds 400
            foreach ($t in $win.FindAll([Windows.Automation.TreeScope]::Descendants, $textCond)) {
                $n = $t.Current.Name
                if ($n -match 'lost partition' -and $n -match 'unallocated|Found \d+') { $notice = $t; break }
            }
        }
        if (-not $notice) { Write-Output 'RESULT: FAIL lost-partition notice not shown'; $fail++ }
        else {
            $text = $notice.Current.Name
            $r = $notice.Current.BoundingRectangle
            Write-Output "BANNER TEXT: $text"
            Write-Output ("BANNER RECT: {0:N0} x {1:N0} at ({2:N0},{3:N0})" -f $r.Width, $r.Height, $r.X, $r.Y)
            $font = [System.Windows.Forms.Control]::DefaultFont
            $flags = [System.Windows.Forms.TextFormatFlags]::WordBreak -bor [System.Windows.Forms.TextFormatFlags]::NoPrefix
            # BoundingRectangle is in physical pixels; the process is DPI-unaware-safe enough for a coarse check (scale by dpi)
            $g = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero); $scale = $g.DpiX / 96.0; $g.Dispose()
            $need = [System.Windows.Forms.TextRenderer]::MeasureText($text, $font, (New-Object System.Drawing.Size([int]($r.Width / $scale), 100000)), $flags)
            $needH = $need.Height * $scale
            $fits = $r.Height + 2 -ge $needH
            Write-Output ("FITS: {0} (label height {1:N0}px, wrapped text needs {2:N0}px, dpi scale {3})" -f $fits, $r.Height, $needH, $scale)
            if (-not $fits) { $fail++ }
        }
        $combos = $win.FindAll([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ComboBox)))
        $idx = 0
        foreach ($c in $combos) {
            $idx++
            $items = @()
            try {
                $ec = $c.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
                $ec.Expand(); Start-Sleep -Milliseconds 300
                foreach ($li in $c.FindAll([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)))) { $items += $li.Current.Name }
                $ec.Collapse()
            } catch { $items += "(could not read: $($_.Exception.Message))" }
            Write-Output ("COMBO #{0} '{1}': {2}" -f $idx, $c.Current.Name, ($items -join ' | '))
            if ($items -match 'Lost|lost|Partition 1') { Write-Output "SCOPE COMBO has partition entry: True" }
        }
    }
}
finally {
    if (-not $p.HasExited) { [void]$p.CloseMainWindow(); if (-not $p.WaitForExit(5000)) { $p.Kill() } }
}
$crashAfter = if (Test-Path $crash) { (Get-Item $crash).Length } else { -1 }
if ($crashAfter -ne $crashBefore) { Write-Output "CRASH LOG: CHANGED ($crash)"; $fail++ } else { Write-Output "CRASH LOG: unchanged ($crash)" }
Write-Output ("RESULT: " + $(if ($fail -eq 0) { 'PASS' } else { "FAIL ($fail)" }))
exit $fail
