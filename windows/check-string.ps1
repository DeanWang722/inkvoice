#requires -Version 5.0
<#
.SYNOPSIS
    VoiceHud visual animation check for windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell. Loads the built assembly in-place
    (never runs Program.Main), creates a VoiceHud and drives one simulated
    dictation session through the public API while a test-owned WinForms
    timer (never the hud's private animation timer) samples the offscreen
    _frame bitmap -- the only reflected field:
      * Listening(IntPtr, Func<float>) at level 0: mute, ink aggregates
        for roughly the first 310ms and then only micro-moves;
      * level 0.35: vibrating string, many distinct wave frames in ~1.2s;
      * level 0 again: damped back to a quiet frame;
      * Thinking(): traveling wave, many distinct frames in ~0.8s;
      * Result(quiet success text, $false): the hud stays visible first
        and must be hidden after about 1 second.
    Pixels with alpha <= 1 count as transparent and are ignored; ink may
    touch the frame edges (flying ink is allowed). Frame png evidence is
    written to a temp folder whose path is printed on exit. No
    private-state, label-text, constant-frame or hash-equality
    assertions; no recording, no recognition request, no shell, no
    network.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$out = Join-Path $env:TEMP ('opencode\ptt-frames-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out | Out-Null
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'dist\InkVoice.exe')))
$type = $asm.GetType('VoiceHud')
$hud = [Activator]::CreateInstance($type,$true)
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$frame = $type.GetField('_frame',$flags)
if ($null -eq $frame) { throw 'VoiceHud._frame was not found' }
$quietOk = -join @([char]0x5DF2,[char]0x8F93,[char]0x5165,[char]0x3002)   # quiet success caption
$script:level = 0.0
$script:failed = $null
$script:thinkingAt = -1
$script:resultAt = -1
$script:silentSaved = $false
$seen = [Collections.Generic.HashSet[string]]::new()
$seenThink = [Collections.Generic.HashSet[string]]::new()
$sha = [Security.Cryptography.SHA256]::Create()
$probe = [Windows.Forms.Timer]::new()
$guard = [Windows.Forms.Timer]::new()
function Test-TransparentFrame($image) {
    # Flying ink may touch the frame edge; only coverage is asserted.
    $ink = 0
    for ($x = 0; $x -lt $image.Width; $x++) {
        for ($y = 0; $y -lt $image.Height; $y++) {
            if ($image.GetPixel($x,$y).A -gt 1) { $ink++ }   # alpha <= 1: transparent, ignored
        }
    }
    if ($ink -lt 30 -or $ink -gt 0.38 * $image.Width * $image.Height) { throw "unexpected coverage $ink" }
}
function Get-WaveHash($image) {
    # Hash only the middle of the wave region, excluding any text.
    $rect = [Drawing.Rectangle]::new([int]($image.Width*0.22),0,[int]($image.Width*0.22),$image.Height)
    $slice = $image.Clone($rect,$image.PixelFormat)
    $buf = [IO.MemoryStream]::new()
    try {
        $slice.Save($buf,[Drawing.Imaging.ImageFormat]::Bmp)
        return [Convert]::ToBase64String($sha.ComputeHash($buf.ToArray()))
    } finally { $buf.Dispose(); $slice.Dispose() }
}
try {
    $hud.Listening([IntPtr]::Zero,[Func[single]]{ [single]$script:level })
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $probe.Interval = 15
    $probe.Add_Tick({
        try {
            $ms = $watch.ElapsedMilliseconds
            $bmp = $frame.GetValue($hud)
            if ($null -eq $bmp) { throw 'no offscreen frame' }
            if ($ms -lt 400) {
                # Mute: level 0, ink aggregates for ~310ms and then micro-moves.
                if (-not $script:silentSaved) {
                    $script:silentSaved = $true
                    $bmp.Save("$out\silent.png",[Drawing.Imaging.ImageFormat]::Png)
                    Test-TransparentFrame $bmp
                }
            } elseif ($ms -lt 700) {
                # Let the level take effect before vibration hashing starts.
                $script:level = 0.35
            } elseif ($ms -lt 1900) {
                # Vibration: level 0.35, the string redraws with every frame.
                if ($seen.Add((Get-WaveHash $bmp)) -and $seen.Count -in 1,8,15) {
                    $bmp.Save("$out\wave$($seen.Count).png",[Drawing.Imaging.ImageFormat]::Png)
                }
            } elseif ($ms -lt 2500) {
                $script:level = 0.0
            } elseif ($script:thinkingAt -lt 0) {
                # Damped back to a quiet frame, then Thinking().
                if ($seen.Count -lt 25) { throw "Only $($seen.Count) different string frames" }
                $bmp.Save("$out\settled.png",[Drawing.Imaging.ImageFormat]::Png)
                Test-TransparentFrame $bmp
                $script:thinkingAt = $ms
                $hud.Thinking()
            } elseif ($ms -lt ($script:thinkingAt + 800)) {
                # Thinking: the traveling wave keeps redrawing.
                $seenThink.Add((Get-WaveHash $bmp)) | Out-Null
            } elseif ($script:resultAt -lt 0) {
                # Quiet success: visible first, hidden after about 1 second.
                $bmp.Save("$out\thinking.png",[Drawing.Imaging.ImageFormat]::Png)
                Test-TransparentFrame $bmp
                if ($seenThink.Count -lt 10) { throw "Only $($seenThink.Count) thinking frames" }
                if (-not $hud.Visible) { throw 'hud was not visible before the result' }
                $script:resultAt = $ms
                $hud.Result($quietOk,$false)
                if (-not $hud.Visible) { throw 'success result hid the hud immediately' }
            } elseif ($ms -lt ($script:resultAt + 1300)) {
                # Fade-out grace window: no intermediate visibility checks.
            } elseif ($hud.Visible) {
                throw 'hud still visible 1.3s after the success result'
            } else {
                [Windows.Forms.Application]::ExitThread()
            }
        } catch { $script:failed = $_; [Windows.Forms.Application]::ExitThread() }
    })
    $guard.Interval = 12000
    $guard.Add_Tick({ $script:failed = 'timeout'; [Windows.Forms.Application]::ExitThread() })
    $probe.Start()
    $guard.Start()
    [Windows.Forms.Application]::Run()
    Write-Output $out
    if ($script:failed) { throw $script:failed }
    Write-Output "Distinct string frames in 1.2s: $($seen.Count)"
    Write-Output "Distinct thinking frames in 0.8s: $($seenThink.Count)"
    Write-Output 'Result success was visible first and hidden after about 1s'
} finally { $probe.Dispose(); $guard.Dispose(); $hud.Dispose(); $sha.Dispose() }
