# check-web-live.ps1 - live InlineDraft check against a real Chrome page (PS 5.1, pure ASCII).
# Pure PowerShell + reflection into the BUILT dist (no C# probe program, no csc build):
# Chrome --app opens the local tests\live-editors.html#<variant> in a throw-away profile
# with --force-renderer-accessibility; the window is gated ONLY by the new Chrome pid and
# its initial title is verified exactly (IVTEST-<variant>-0-0); once the document is up,
# ONLY the in-document editor (AutomationId 'ed') is focused. SetFocus is asynchronous:
# after it the script waits until GetForegroundWindow equals the gated hwnd AND the
# focused element is that editor, then keeps a 250 ms settle margin before binding
# (binding immediately after SetFocus was observed to yield InitResult=focus).
# The editor is read uniformly via TextPattern.DocumentRange.GetText(-1) (Group hosts
# have no ValuePattern) and the bind is judged by the reflected InitResult, which must
# be ok_chrome (Chrome uses SendInput partial input; single-side Ctrl is lifted and
# restored per batch). Flow: two growing updates, a Cancel rollback (retract), a fresh
# bind with final=true (delivery). -HoldCtrl presses the LEFT Ctrl only while the gated
# window stays foreground with the editor focused, releases it after the two updates
# and ALWAYS in finally. Asserts InitResult=ok_chrome, growing input counts, zero
# hotkey count, the retraction (css-inline: the page appends -dom-empty/-dom-br/
# -dom-other to the title on every input event, so the retract must end at empty or
# a single br with grown input counts and UIA text of only the original prompt,
# empty, or a single newline), the finalization and no placeholder leak. No other
# window is ever read, focused, raised or closed. Exit 0 = all assertions passed.
param(
    [ValidateSet('input', 'textarea', 'ce-p', 'ce-br', 'div', 'role', 'hint-span', 'combo', 'empty', 'middle', 'css', 'css-inline')]
    [string]$Variant = 'input',
    [string]$ChromePath = '',
    [switch]$HoldCtrl,
    [switch]$Stream
)
$ErrorActionPreference = 'Stop'
$script:pass = 0; $script:fail = 0; $script:held = $false
function Check([bool]$ok, [string]$label) {
    if ($ok) { $script:pass++; Write-Host "[PASS] $label" } else { $script:fail++; Write-Host "[FAIL] $label" }
}

$dist = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\InkVoice.exe'
$page = Join-Path $PSScriptRoot 'live-editors.html'
foreach ($f in @($dist, $page)) { if (-not (Test-Path -LiteralPath $f)) { [Console]::Error.WriteLine("required file missing: $f"); exit 1 } }
$chromeExe = $ChromePath
if (-not $chromeExe) {
    foreach ($r in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:LOCALAPPDATA)) {
        if ($r -and (Test-Path -LiteralPath "$r\Google\Chrome\Application\chrome.exe")) { $chromeExe = "$r\Google\Chrome\Application\chrome.exe"; break }
    }
}
if (-not $chromeExe -or -not (Test-Path -LiteralPath $chromeExe)) { [Console]::Error.WriteLine('chrome.exe not found; pass -ChromePath'); exit 1 }

Add-Type -MemberDefinition '[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
[DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);' -Name Kb -Namespace Native
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$ua = [System.Windows.Automation.AutomationElement]
$ed = New-Object System.Windows.Automation.PropertyCondition($ua::AutomationIdProperty, 'ed')

# Reflection into the BUILT dist: internal InlineDraft only, never Program.Main.
$flags = [System.Reflection.BindingFlags]'NonPublic, Instance'
$type = [System.Reflection.Assembly]::LoadFrom($dist).GetType('InlineDraft')
if (-not $type) { [Console]::Error.WriteLine('dist has no InlineDraft type (rebuild dist first)'); exit 1 }
$ctor = $type.GetConstructor($flags, $null, [type[]]@([IntPtr]), $null)
$upd = $type.GetMethod('UpdateAsync', $flags)
$can = $type.GetMethod('Cancel', $flags)
$init = $type.GetProperty('InitResult', $flags)
$fTail = $type.GetField('tail', $flags)
if (-not $ctor -or -not $upd -or -not $can -or -not $init -or -not $fTail) { [Console]::Error.WriteLine('dist InlineDraft shape mismatch (rebuild dist first)'); exit 1 }

# Draft fixtures from ASCII escapes.
$D1 = -join [char[]]@(0x8349, 0x7A3F)                  # 2 chars
$D2 = -join [char[]]@(0x8349, 0x7A3F, 0x66F4, 0x65B0)  # 4 chars
$Df = -join [char[]]@(0x5B9A, 0x7A3F)                  # 2 chars

function Wait-Prepare($live) {
    $end = (Get-Date).AddSeconds(4)
    while (-not $fTail.GetValue($live).IsCompleted) {
        if ((Get-Date) -gt $end) { throw 'prepare did not finish' }
        Start-Sleep -Milliseconds 25
    }
}
function Invoke-Update($live, [string]$text, [bool]$final) {
    $t = $upd.Invoke($live, @($text, $final))
    if (-not $t.Wait(9000)) { throw 'update task timed out' }
    return "$($t.Result)"
}
function Init-Of($live) { return "$($init.GetValue($live))" }
function Read-Editor {
    $s = $tpat.DocumentRange.GetText(-1)
    if ($null -eq $s) { throw 'unreadable editor' }
    return $s
}
function Get-Counts {   # page title -> @(inputEvents, hotkeyEvents, leaked, domMark); retries brief glitches
    Start-Sleep -Milliseconds 250
    $end = (Get-Date).AddMilliseconds(800)
    while ($true) {
        $chrome.Refresh()
        if ($chrome.MainWindowTitle -match ('^IVTEST-' + $Variant + '-(\d+)-(\d+)(-leak)?(-dom-(empty|br|other))?$')) { return @([int]$Matches[1], [int]$Matches[2], ($Matches[3] -ne $null), [string]$Matches[5]) }
        if ((Get-Date) -gt $end) { return @(-1, -1, $false, '') }
        Start-Sleep -Milliseconds 50
    }
}

$profile = Join-Path ([IO.Path]::GetTempPath()) ('inkvoice-weblive-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($profile)
$chrome = $null
try {
    $uri = ([Uri]$page).AbsoluteUri + '#' + $Variant
    $chrome = Start-Process -FilePath $chromeExe -WorkingDirectory ([IO.Path]::GetTempPath()) -PassThru -ArgumentList @(
        ('--app=' + $uri), ('"--user-data-dir=' + $profile + '"'), '--no-first-run', '--no-default-browser-check',
        '--disable-extensions', '--force-renderer-accessibility', '--window-size=980,720',
        '--disable-backgrounding-occluded-windows', '--disable-features=CalculateNativeWinOcclusion')

    # Gate: accept the window ONLY by new pid + exact fresh title.
    $end = (Get-Date).AddSeconds(25); $hwnd = [IntPtr]::Zero
    do {
        Start-Sleep -Milliseconds 150; $chrome.Refresh()
        if ($chrome.HasExited) { throw 'chrome exited before the test window appeared' }
        $hwnd = $chrome.MainWindowHandle
    } until (($hwnd -ne [IntPtr]::Zero -and $chrome.MainWindowTitle -eq "IVTEST-$Variant-0-0") -or ((Get-Date) -gt $end))
    $fresh = ($hwnd -ne [IntPtr]::Zero) -and ($chrome.MainWindowTitle -eq "IVTEST-$Variant-0-0")
    Check $fresh "gate: new pid + exact initial title IVTEST-$Variant-0-0"
    if (-not $fresh) { exit 2 }
    if ([Native.Kb]::GetForegroundWindow() -ne $hwnd) {
        $null = (New-Object -ComObject WScript.Shell).AppActivate($chrome.Id)
    }

    # Wait for the document, then find ONLY the in-document editor by AutomationId.
    $editor = $null; $end = (Get-Date).AddSeconds(20)
    do {
        try { $editor = $ua::FromHandle($hwnd).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $ed) } catch { }
        if (-not $editor) { Start-Sleep -Milliseconds 150 }
    } until ($editor -or ((Get-Date) -gt $end))
    Check (!!$editor) 'gate: editor found in the self-created window by AutomationId=ed'; if (-not $editor) { exit 2 }

    # SetFocus is asynchronous: wait until the gated window IS the foreground window and
    # the focused element IS the editor, then keep a 250 ms settle margin before binding.
    $editor.SetFocus(); $end = (Get-Date).AddSeconds(10); $front = $false
    do {
        try {
            $front = ([Native.Kb]::GetForegroundWindow() -eq $hwnd) -and [System.Windows.Automation.Automation]::Compare($editor,$ua::FocusedElement)
        } catch { $front = $false }
        if (-not $front) { Start-Sleep -Milliseconds 50 }
    } until ($front -or ((Get-Date) -gt $end))
    Check $front 'gate: foreground is the gated window and the focused element is the editor'; if (-not $front) { exit 2 }
    Start-Sleep -Milliseconds 250   # observed: binding right after SetFocus yields InitResult=focus
    $tpat = $null
    $null = $editor.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$tpat)
    Check (!!$tpat) 'editor exposes a live TextPattern document read channel'; if (-not $tpat) { exit 2 }
    $original = Read-Editor
    $body = if ($Variant -in 'empty','css','css-inline') { '' } else { $original }
    $pos = if ($Variant -eq 'middle') { 2 } else { $body.Length }

    # Session 1: two growing updates, then retract (Cancel rollback).
    $live = $ctor.Invoke(@($hwnd))
    Wait-Prepare $live
    $kind = Init-Of $live
    Write-Host "[BIND] InitResult=$kind"
    if ($kind -eq 'pending') { Check $false 'dist InlineDraft predates InitResult wiring (rebuild dist first)' }
    Check ($kind -eq 'ok_chrome') 'InitResult is ok_chrome'
    if ($kind -ne 'ok_chrome') { exit 1 }
    if ($HoldCtrl) {
        # Press the LEFT Ctrl only while the gated window stays foreground with the editor focused.
        try {
            $ok = ([Native.Kb]::GetForegroundWindow() -eq $hwnd) -and [System.Windows.Automation.Automation]::Compare($editor,$ua::FocusedElement)
        } catch { $ok = $false }
        if ([Native.Kb]::GetAsyncKeyState(17) -lt 0) { throw 'Ctrl already held' }
        if ($ok) { [Native.Kb]::keybd_event(0xA2, 0, 0, [UIntPtr]::Zero); $script:held = $true; Write-Host '[HOLD] left Ctrl held until after the two updates' }
        else { Check $false 'HoldCtrl skipped: focus left the gated window before pressing'; exit 2 }
    }
    $r1 = Invoke-Update $live $D1 $false; $c1 = Get-Counts; $n1 = Read-Editor
    if ($HoldCtrl) { Check ([Native.Kb]::GetAsyncKeyState(162) -lt 0) 'Ctrl restored after first update' }
    $r2 = Invoke-Update $live $D2 $false; $c2 = Get-Counts; $n2 = Read-Editor
    if ($HoldCtrl) { Check ([Native.Kb]::GetAsyncKeyState(162) -lt 0) 'Ctrl restored after second update' }
    Check ($c2[0] - $c1[0] -eq $D2.Length - $D1.Length) 'append only the new characters'
    if ($Stream) {
        $snapshot = $D2
        foreach ($i in 1..25) {
            $snapshot += $D1
            if ($i % 6 -eq 0) { $snapshot = $snapshot.Substring(0, $snapshot.Length - 5) + $Df }
            $actual = Invoke-Update $live $snapshot $false
            $expected = $body.Insert($pos,$snapshot)
            if ($actual -ne 'Applied' -or (Read-Editor) -cne $expected) {
                Start-Sleep -Milliseconds 100
                $verified = (Read-Editor) -ceq $expected
                if ($actual -eq 'Applied' -and $verified) { continue }
                Write-Host "[FAIL] stream step=$i result=$actual match=$verified error=$($type.GetProperty('InitError',$flags).GetValue($live))"
                exit 1
            }
        }
        Check ($true) '25 consecutive snapshots including 4 corrections'
    }
    if ($script:held) { [Native.Kb]::keybd_event(0xA2, 0, 2, [UIntPtr]::Zero); $script:held = $false }
    $preCancel = Get-Counts
    $preText = Read-Editor
    $t = $can.Invoke($live, @($true)); if (-not $t.Wait(9000)) { throw 'cancel task timed out' }
    $c3 = Get-Counts; $n3 = Read-Editor
    Write-Host "[RESULT] $r1 $r2 error=$($type.GetProperty('InitError',$flags).GetValue($live)) events=$($c1[0]),$($c2[0]),$($c3[0])"
    if ($Variant -eq 'css-inline') {
        $markB = "$($preCancel[3])"; $markA = "$($c3[3])"
        $nlO = ([regex]::Matches($original, '[\r\n]')).Count; $nlB = ([regex]::Matches($preText, '[\r\n]')).Count; $nlA = ([regex]::Matches($n3, '[\r\n]')).Count
        Write-Host ("[RETRACT-css-inline] initial len={0} nl={1} mark={2} events={3} -> final len={4} nl={5} mark={6} events={7} (bind original len={8} nl={9})" -f $preText.Length, $nlB, $markB, $preCancel[0], $n3.Length, $nlA, $markA, $c3[0], $original.Length, $nlO)
    }

    # Session 2: fresh bind, then finalize (final=true).
    $live2 = $ctor.Invoke(@($hwnd))
    Wait-Prepare $live2
    Check ((Invoke-Update $live2 $D2 $false) -eq 'Applied') 'fresh session draft'
    $beforeFinal = Get-Counts
    $rf = Invoke-Update $live2 $Df $true; $c4 = Get-Counts; $nf = Read-Editor

    if ($kind -eq 'ok_chrome') {
        Check ($r1 -eq 'Applied' -and $r2 -eq 'Applied') 'two growing updates return Applied'
        Check ($n1 -ceq $body.Insert($pos,$D1) -and $n2 -ceq $body.Insert($pos,$D2)) 'exact draft and surrounding text'
        Check ($c1[0] -gt 0 -and $c2[0] -gt $c1[0] -and $c3[0] -gt $c2[0]) 'input count grows across the updates'
        if ($Variant -eq 'css-inline') {
            Check ($markB -eq 'other') 'retract pre-state: title dom mark saw the live draft text (other)'
            Check ($markA -in @('empty','br')) "retract: title dom mark proves DOM strictly empty or single br only (mark=$markA)"
            Check ($n3 -ceq $original -or $n3 -ceq '' -or $n3 -ceq "`r`n" -or $n3 -ceq "`n" -or $n3 -ceq "`r") 'retract: UIA reads only the original prompt, empty, or a single newline'
        } else {
            Check ($n3 -ceq $original) 'retract: Cancel rollback restores the original document text'
        }
        Check ($rf -eq 'Applied') 'finalize (final=true) returns Applied'
        Check ($preCancel[0] -ge $c2[0] -and $c3[0] -gt $preCancel[0] -and !$type.GetProperty('InitError',$flags).GetValue($live)) 'rollback verified with a new input event'
        Check ($nf -ceq $body.Insert($pos,$Df) -and $c4[0] -gt $beforeFinal[0] -and $beforeFinal[0] -gt $c3[0]) 'exact final replacement and input events'
    }
    Check ($c1[1] -eq 0 -and $c2[1] -eq 0 -and $c3[1] -eq 0 -and $c4[1] -eq 0) 'hotkey count stays zero (no synthetic hotkeys)'
    Check (-not ($c1[2] -or $c2[2] -or $c3[2] -or $c4[2])) 'no placeholder text leaked into the editor'

    Write-Host "[STAT] variant=$Variant InitResult=$kind hold=$HoldCtrl assertions: $script:pass passed + $script:fail failed"
    if ($script:fail -eq 0) { Write-Host 'WEB LIVE CHECK OK (reflection: two updates + retract + final)'; exit 0 }
    Write-Host "WEB LIVE CHECK FAILED: $script:fail assertion(s) failed"; exit 1
} finally {
    # Release a still-held LEFT Ctrl FIRST (never leave the keyboard stuck), then close ONLY
    # the self-created Chrome window/process and delete the throw-away profile. No other
    # window is ever touched.
    try { if ($script:held) { [Native.Kb]::keybd_event(0xA2, 0, 2, [UIntPtr]::Zero); $script:held = $false } } catch { }
    try {
        if ($chrome -and -not $chrome.HasExited) {
            $null = $chrome.CloseMainWindow()
            if (-not $chrome.WaitForExit(3000)) { Stop-Process -Id $chrome.Id -ErrorAction SilentlyContinue; $null = $chrome.WaitForExit(2000) }
        }
    } catch { }
    Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction SilentlyContinue
}
