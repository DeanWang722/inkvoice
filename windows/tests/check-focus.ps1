# check-focus.ps1 - static focus check on inkvoice windows\Program.cs (PS 5.1, no shell/build/window).
# P1 settings-blocked key silent (gate kept, no pull/prompt in OnKeyDown or its settings branch); P2 tray recall wired;
# P3 no forced TopMost anywhere (set-and-restore flash counts). //-comments stripped before matching. Exit 0 = all pass.
$ErrorActionPreference = 'Stop'
$srcPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Program.cs'
$lines = @([IO.File]::ReadAllText($srcPath) -split "`r?`n" | ForEach-Object { ($_ -split '//')[0] })
function Slice([string[]]$L, [string]$N) {
    $out = @()
    for ($i = 0; $i -lt $L.Count; $i++) {
        if ($L[$i] -match ('^\s*(private|internal|public)\s+[\w.<>\[\],]+\s+' + $N + '\s*\(')) {
            $d = 0
            for ($j = $i; $j -lt $L.Count; $j++) {
                $out += $L[$j]
                $d += ([regex]::Matches($L[$j], '\{')).Count - ([regex]::Matches($L[$j], '\}')).Count
                if ($j -gt $i -and $d -le 0) { return ($out -join "`n") }
            }
        }
    }
    return ''
}
$script:pass = 0; $script:fail = 0
function Check([bool]$ok, [string]$msg) {
    if ($ok) { $script:pass++; Write-Host ('[PASS] ' + $msg) }
    else { $script:fail++; Write-Host ('[FAIL] ' + $msg) }
}
$onKey = Slice $lines 'OnKeyDown'; $tray = Slice $lines 'BuildTray'
$bring = Slice $lines 'BringActiveModalToFront'; $dash = Slice $lines 'ShowDashboard'
$pull = [regex]::Match($onKey, 'BringActiveModalToFront|ShowDashboard|SetForegroundWindow|\.BringToFront|\.Activate|\.Show|TopMost\s*=|Balloon\s*\(|MessageBox')
Check ($onKey -ne '' -and $onKey -match 'rejection\s*=\s*"settings"') 'P1 OnKeyDown found + settings gate intact (rejection = "settings")'
Check (-not $pull.Success) ('P1 key path silent: OnKeyDown pulls no window (no bring-front/show/activate/TopMost/Balloon/MessageBox)' + $(if ($pull.Success) { ' [hit: ' + $pull.Value + ']' } else { '' }))
$m = [regex]::Match($onKey, 'rejection\s*==\s*"settings"[^{]*\{([^}]*)\}')
$b = if ($m.Success) { $m.Groups[1].Value } else { '' }
$bp = [regex]::Match($b, 'Hud(Result|Thinking|Listening|Quiet)\s*\(|Balloon\s*\(|MessageBox')
Check (-not $bp.Success) ('P1 settings branch clean: no HUD/balloon/message prompt (absent branch = clean)' + $(if ($bp.Success) { ' [hit: ' + $bp.Value + ']' } else { '' }))
Check ($tray -match '_tray\s*\.\s*Mouse\w+\s*\+=' -and $tray -match 'MouseButtons\s*\.\s*Left') 'P2 tray left-click recall wired (_tray Mouse* + MouseButtons.Left)'
Check (([regex]::Matches($tray, 'ShowDashboard\s*\(')).Count -ge 2) 'P2 BuildTray keeps >= 2 ShowDashboard() call sites (left click + menu item)'
Check ($dash -match 'BringActiveModalToFront\s*\(' -and $dash -match '\.Show\s*\(' -and $dash -match '\.Activate\s*\(') 'P2 ShowDashboard recalls open modal + shows/activates dashboard'
Check ($bring -match '\.Show\s*\(' -and $bring -match '\.Activate\s*\(' -and ($bring -match 'SetForegroundWindow\s*\(' -or $bring -match '\.BringToFront\s*\(')) 'P2 BringActiveModalToFront shows/activates/raises modal (SetForegroundWindow or BringToFront)'
$tm = [regex]::Match(($lines -join "`n"), 'TopMost\s*=\s*true')
Check (-not $tm.Success) ('P3 no forced TopMost anywhere in Program.cs' + $(if ($tm.Success) { ' [hit: ' + $tm.Value + ']' } else { '' }))
Write-Host ('[STAT] Program.cs lines scanned: ' + $lines.Count + '; assertions: ' + $script:pass + ' passed + ' + $script:fail + ' failed = ' + ($script:pass + $script:fail) + ' (P1x3 P2x4 P3x1)')
if ($script:fail -eq 0) { Write-Host 'FOCUS CHECK OK (static source scan only; no shell, no build, no window)'; exit 0 }
Write-Host ('FOCUS CHECK FAILED: ' + $script:fail + ' assertion(s) failed'); exit 1
