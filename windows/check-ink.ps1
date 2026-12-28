$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$out = Join-Path ([IO.Path]::GetTempPath()) ('ink-model-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out | Out-Null
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'dist\InkVoice.exe')))
function Test-Pulses([int]$period) {
    # Exercise the normal capture callback with synthetic PCM and no open device.
    $mt = $asm.GetType('Microphone',$true)
    $mic = [Activator]::CreateInstance($mt,$true)
    $flags = [Reflection.BindingFlags]'Instance,NonPublic'
    $stream = [IO.MemoryStream]::new()
    $mt.GetField('_data',$flags).SetValue($mic,$stream)
    # Microphone.cs 现由 OpenDevice()（Start() 内调用）按协商格式把采集参数初始
    # 化为实例字段（旧版是编译期常量），且 Level/Rhythm/Accent 以 StateRecording
    # 门控；未开设备时 _maxDataBytes/_bufferSize/_blockAlign 均为 0，CopyRecorded
    # 在入口即返回、分析全为零。这里按首选格式 16kHz/单声道/16-bit（30ms 缓冲
    # =960 字节）补齐与真实 Start() 等价的字段初始化（_state=1 即 StateRecording），
    # 让合成 PCM 走与真实采集完全相同的 CopyRecorded/AnalyzeBlock 路径；断言不变。
    $sim = [ordered]@{
        '_copyScratch'      = [byte[]]::new(960)
        '_actualSampleRate' = 16000
        '_actualChannels'   = 1
        '_blockAlign'       = 2
        '_bytesPerSecond'   = 32000
        '_bufferSize'       = 960
        '_maxDataBytes'     = [long]32000 * 300
        '_state'            = 1
    }
    foreach ($field in $sim.Keys) { $mt.GetField($field,$flags).SetValue($mic,$sim[$field]) }
    $copy = $mt.GetMethod('CopyRecorded',$flags)
    $ht = $mt.GetNestedType('WAVEHDR','NonPublic')
    $header = [Activator]::CreateInstance($ht)
    $buffer = [Runtime.InteropServices.Marshal]::AllocHGlobal(960)
    try {
        $header.lpData = $buffer
        $header.dwBytesRecorded = 960
        $pulse = [byte[]]::new(960)
        for ($i=1; $i -lt 960; $i+=2) { $pulse[$i] = 32 }
        $zero = [byte[]]::new(960)
        $peak = 0
        $rate = 0
        for ($i=0; $i -lt 60; $i++) {
            $block = $zero
            if ($i % $period -lt 2) { $block = $pulse }
            [Runtime.InteropServices.Marshal]::Copy($block,0,$buffer,960)
            [void]$copy.Invoke($mic,@($header))
            if ($mic.Accent -gt $peak) { $peak = $mic.Accent }
            if ($i -gt 20 -and $mic.Rhythm -gt $rate) { $rate = $mic.Rhythm }
        }
        if ($stream.Length -ne 57600 -or $peak -le 0) { throw 'PCM analysis failed' }
        return $rate
    } finally {
        [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer)
        $mic.Dispose()
        $stream.Dispose()
    }
}
$slow = Test-Pulses 16
$medium = Test-Pulses 11
$fast = Test-Pulses 6
"Rhythm: slow=$slow medium=$medium fast=$fast"
if ($fast -le $medium -or $medium -le $slow) { throw 'rhythm did not follow pulse rate' }
$type = $asm.GetType('InkWave',$true)
$model = [Activator]::CreateInstance($type,$true)
$bmp = [Drawing.Bitmap]::new(420,150)
$g = [Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.PixelOffsetMode = 'Half'
$durations = [Collections.Generic.List[double]]::new()
function Render([float]$level,[float]$rate,[float]$accent,[bool]$dark) {
    $g.Clear([Drawing.Color]::Transparent)
    $t = [Diagnostics.Stopwatch]::StartNew()
    $model.Draw($g,[single]1,$level,$rate,$accent,$dark)
    $durations.Add($t.Elapsed.TotalMilliseconds)
}
function Preview([string]$name,[int]$duration,[float]$level,[float]$rate,[float]$accent,[bool]$dark) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        Render $level $rate $accent $dark
        [Threading.Thread]::Sleep(14)
    } while ($watch.ElapsedMilliseconds -lt $duration)
    $bmp.Save("$out\$name.png",[Drawing.Imaging.ImageFormat]::Png)
}
try {
    $model.Begin()
    Preview gather 135 0.4 0.4 0 $false
    Preview quiet 400 0 0 0 $false
    Preview soft 300 0.25 0.9 0.1 $false
    Preview strong 350 0.82 0.25 0.7 $false
    Preview dark 220 0.79 0.65 0.25 $true
    $model.Scatter()
    Preview release 185 0 0 0 $true
    Preview suspended 550 0 0 0 $true
    $model.Begin()
    Preview return 350 0.52 0.75 0.3 $true
    $model.Scatter()
    $model.Fade()
    Preview fast 150 0 0 0 $true
    if ($model.Finished) { throw 'fast recognition cut off scatter' }
    Preview gone 1050 0 0 0 $true
    if (!$model.Finished) { throw 'fade never finished' }
    $sorted = $durations | Sort-Object
    "Draw samples: $($durations.Count); p95 ms: $($sorted[[int](0.95 * $sorted.Count)])"
    $out
} finally {
    $g.Dispose()
    $bmp.Dispose()
    $model.Dispose()
}
