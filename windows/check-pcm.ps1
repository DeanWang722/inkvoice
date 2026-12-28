#requires -Version 5.0
<#
.SYNOPSIS
    Offline PCM streaming-equivalence check for Microphone in windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell (Desktop edition) from the windows
    directory. The check:

      * loads windows\dist\InkVoice.exe and inspects it with reflection
        (loading the assembly does not run Main; only Microphone members are
        ever touched, and Assembly.EntryPoint is never invoked);
      * fabricates unopened Microphone instances and injects synthetic capture
        state through private fields, so the WinMM recording device is never
        opened and no recording is started;
      * synthesizes deterministic PCM16 signals at 16000 Hz mono, 48000 Hz
        mono, and 48000 Hz stereo, splits each into 30 ms chunks (the device
        buffer size) plus a short partial tail chunk whose dwBytesRecorded is
        one byte past the frame grid (exercising the blockAlign truncation in
        CopyRecorded);
      * feeds every chunk through the private CopyRecorded(WAVEHDR) pipeline
        with a collector installed via the public SetStreamSink(Action<byte[]>)
        and concatenates the streamed 16 kHz / mono / 16-bit PCM;
      * compares the streamed PCM byte-for-byte with the payload of the
        full-recording WAV built by the private static BuildCaptureWav (the
        resampling path Stop() returns): the concatenated stream must be a
        bit-exact prefix of the full WAV payload and may only miss the
        documented ceil tail sample (at most one output frame);
      * verifies that CopyRecorded stored exactly the frame-aligned device
        bytes in the internal capture buffer (the odd tail byte is dropped);
      * never starts recording, never opens an audio device, and never
        accesses credentials or the network.

    Scope note: at 16000 and 48000 Hz every output sample lands exactly on an
    input frame (the interpolation fraction is always 0), so fractional
    interpolation as produced by a 44100 Hz device is out of scope here.

    The full check takes a few seconds. Exit code is 0 only when all checks
    pass; any failure exits with 1.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw ("Assertion failed: " + $Message)
    }
}

function Test-BytesAscii {
    param([byte[]]$Bytes, [int]$Offset, [string]$Text)
    if (($Offset + $Text.Length) -gt $Bytes.Length) {
        return $false
    }
    for ($i = 0; $i -lt $Text.Length; $i++) {
        if ($Bytes[$Offset + $i] -ne [byte][char]$Text[$i]) {
            return $false
        }
    }
    return $true
}

function Assert-BytesEqual {
    # Compares the first $Count bytes; $Actual must be exactly $Count bytes
    # long. Base64 gives a fast full comparison; the byte loop only runs to
    # pinpoint the first difference for the failure message.
    param([byte[]]$Expected, [byte[]]$Actual, [int]$Count = -1, [string]$Label)
    if ($Count -lt 0) { $Count = $Expected.Length }
    if ($null -eq $Actual) {
        throw ("Assertion failed: " + $Label + " is null.")
    }
    if ($Actual.Length -ne $Count) {
        throw ("Assertion failed: " + $Label + " length expected " + $Count + ", got " + $Actual.Length + ".")
    }
    if ($Expected.Length -lt $Count) {
        throw ("Assertion failed: " + $Label + " expected buffer too short (" + $Expected.Length + " < " + $Count + ").")
    }
    $slice = $Expected
    if ($Expected.Length -ne $Count) {
        $slice = New-Object byte[] $Count
        [Array]::Copy($Expected, 0, $slice, 0, $Count)
    }
    if ([Convert]::ToBase64String($slice) -ne [Convert]::ToBase64String($Actual)) {
        for ($i = 0; $i -lt $Count; $i++) {
            if ($slice[$i] -ne $Actual[$i]) {
                throw ("Assertion failed: " + $Label + " differs at byte " + $i + " (expected 0x" + $slice[$i].ToString('X2') + ", got 0x" + $Actual[$i].ToString('X2') + ").")
            }
        }
        throw ("Assertion failed: " + $Label + " content mismatch.")
    }
}

function Assert-Wav16kMonoHeader {
    # Validates the 44-byte WAV header Microphone always emits (16 kHz, mono,
    # 16-bit PCM) and returns the data chunk size in bytes.
    param([byte[]]$Wav, [string]$Label)
    Assert-Condition ($null -ne $Wav) ($Label + " is null.")
    Assert-Condition ($Wav.Length -ge 44) ($Label + " is shorter than a 44-byte WAV header (" + $Wav.Length + " bytes).")
    Assert-Condition (Test-BytesAscii $Wav 0 'RIFF') ($Label + ": missing 'RIFF'.")
    Assert-Condition (Test-BytesAscii $Wav 8 'WAVE') ($Label + ": missing 'WAVE'.")
    Assert-Condition (Test-BytesAscii $Wav 12 'fmt ') ($Label + ": missing 'fmt '.")
    Assert-Condition (Test-BytesAscii $Wav 36 'data') ($Label + ": missing 'data'.")
    Assert-Condition ([BitConverter]::ToUInt32($Wav, 4) -eq ($Wav.Length - 8)) ($Label + ": RIFF size field does not match file length.")
    Assert-Condition ([BitConverter]::ToUInt32($Wav, 16) -eq 16) ($Label + ": fmt chunk size is not 16.")
    Assert-Condition ([BitConverter]::ToUInt16($Wav, 20) -eq 1) ($Label + ": wFormatTag is not PCM (1).")
    Assert-Condition ([BitConverter]::ToUInt16($Wav, 22) -eq 1) ($Label + ": channel count is not 1.")
    Assert-Condition ([BitConverter]::ToUInt32($Wav, 24) -eq 16000) ($Label + ": sample rate is not 16000.")
    Assert-Condition ([BitConverter]::ToUInt32($Wav, 28) -eq 32000) ($Label + ": byte rate is not 32000.")
    Assert-Condition ([BitConverter]::ToUInt16($Wav, 32) -eq 2) ($Label + ": block align is not 2.")
    Assert-Condition ([BitConverter]::ToUInt16($Wav, 34) -eq 16) ($Label + ": bits per sample is not 16.")
    $dataSize = [BitConverter]::ToInt32($Wav, 40)
    Assert-Condition (($dataSize -eq ($Wav.Length - 44)) -and ($dataSize -ge 0) -and (($dataSize % 2) -eq 0)) ($Label + ": data chunk size " + $dataSize + " does not match the payload or is not PCM16-aligned.")
    return [int]$dataSize
}

function New-SynthPcm {
    # Deterministic multi-tone PCM16 signal. The frequencies sit off the
    # 16 kHz output grid, and the left/right pair is inharmonic for the
    # stereo case so the (left + right) / 2 downmix stays non-trivial.
    param([int]$Rate, [int]$Channels, [int]$Frames)
    $pcm = New-Object byte[] ($Frames * $Channels * 2)
    $index = 0
    for ($frame = 0; $frame -lt $Frames; $frame++) {
        $t = [double]$frame / [double]$Rate
        $left = [int][Math]::Round(11000.0 * ((0.55 * [Math]::Sin(2.0 * [Math]::PI * 197.0 * $t)) + (0.30 * [Math]::Sin(2.0 * [Math]::PI * 509.0 * $t)) + (0.15 * [Math]::Sin(2.0 * [Math]::PI * 1021.0 * $t))))
        $right = 0
        if ($Channels -eq 2) {
            $right = [int][Math]::Round(9000.0 * ((0.60 * [Math]::Sin(2.0 * [Math]::PI * 233.0 * $t)) + (0.40 * [Math]::Sin(2.0 * [Math]::PI * 743.0 * $t))))
        }
        $pcm[$index] = [byte]($left -band 0xFF); $index++
        $pcm[$index] = [byte](($left -shr 8) -band 0xFF); $index++
        if ($Channels -eq 2) {
            $pcm[$index] = [byte]($right -band 0xFF); $index++
            $pcm[$index] = [byte](($right -shr 8) -band 0xFF); $index++
        }
    }
    return ,$pcm
}

function Set-MicField {
    param($Mic, $Ctx, [string]$Name, $Value)
    $field = $Ctx.MicType.GetField($Name, [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic)
    if ($null -eq $field) {
        throw ("Assertion failed: Microphone private field '" + $Name + "' was not found.")
    }
    $field.SetValue($Mic, $Value)
}

function Get-MicField {
    param($Mic, $Ctx, [string]$Name)
    $field = $Ctx.MicType.GetField($Name, [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic)
    if ($null -eq $field) {
        throw ("Assertion failed: Microphone private field '" + $Name + "' was not found.")
    }
    return $field.GetValue($Mic)
}

function Invoke-FeedChunk {
    # Hands one synthetic device chunk to CopyRecorded through a fabricated
    # WAVEHDR whose lpData points at the pinned managed buffer.
    param($Mic, $Ctx, [byte[]]$Chunk, [int]$BytesRecorded)
    $pin = [System.Runtime.InteropServices.GCHandle]::Alloc($Chunk, [System.Runtime.InteropServices.GCHandleType]::Pinned)
    try {
        $header = [Activator]::CreateInstance($Ctx.HdrType)
        $Ctx.HdrLpData.SetValue($header, $pin.AddrOfPinnedObject())
        $Ctx.HdrBufferLength.SetValue($header, [uint32]$Chunk.Length)
        $Ctx.HdrBytesRecorded.SetValue($header, [uint32]$BytesRecorded)
        $invokeArgs = [Array]::CreateInstance([object], 1)
        $invokeArgs[0] = $header
        $Ctx.CopyRecorded.Invoke($Mic, $invokeArgs) | Out-Null
    }
    finally {
        $pin.Free()
    }
}

function Invoke-StreamCase {
    param($Ctx, [string]$Label, [int]$Rate, [int]$Channels, [int]$FullChunks, [int]$TailFrames)

    $blockAlign = $Channels * 2
    $chunkFrames = [int]($Rate * 30 / 1000)
    $chunkBytes = $chunkFrames * $blockAlign
    $totalFrames = $FullChunks * $chunkFrames + $TailFrames
    Assert-Condition ($chunkFrames -gt 1) ($Label + ": 30 ms chunk is too small at " + $Rate + " Hz.")
    Assert-Condition (($TailFrames -gt 0) -and ($TailFrames -lt $chunkFrames)) ($Label + ": tail chunk geometry is invalid.")

    # Deterministic device-rate PCM: FullChunks whole 30 ms chunks plus a
    # partial tail whose length is off the frame grid by one byte.
    $pcm = New-SynthPcm -Rate $Rate -Channels $Channels -Frames $totalFrames

    # Full-recording reference: the WAV Stop() would return for this PCM
    # (BuildCaptureWav resamples the whole capture buffer in one pass).
    $bcwArgs = [Array]::CreateInstance([object], 4)
    # $pcm comes back from a function pipeline wrapped in a PSObject; raw
    # MethodInfo.Invoke does not unwrap it, so hand it the BaseObject cast
    # back to byte[] (direct .NET calls in PowerShell unwrap on their own).
    $bcwArgs[0] = [byte[]]$pcm.PSObject.BaseObject
    $bcwArgs[1] = [int]$pcm.Length
    $bcwArgs[2] = [int]$Rate
    $bcwArgs[3] = [int]$Channels
    $wav = [byte[]]$Ctx.BuildCaptureWav.Invoke($null, $bcwArgs)
    $dataSize = Assert-Wav16kMonoHeader -Wav $wav -Label ($Label + " reference WAV")
    $payload = New-Object byte[] $dataSize
    [Array]::Copy($wav, 44, $payload, 0, $dataSize)
    $fullFrames = [int]($dataSize / 2)

    # Fabricated unopened instance: the private capture state mirrors what
    # Start() would set up, minus the WinMM device, handle, events, and the
    # pump thread. CopyRecorded never consults _state, and no WinMM import
    # is on its path.
    $mic = [Activator]::CreateInstance($Ctx.MicType)
    Set-MicField $mic $Ctx '_data' (New-Object System.IO.MemoryStream)
    Set-MicField $mic $Ctx '_totalBytes' ([long]0)
    Set-MicField $mic $Ctx '_maxDataBytes' ([long]$Rate * $blockAlign * 300)
    Set-MicField $mic $Ctx '_bufferSize' ([int]$chunkBytes)
    Set-MicField $mic $Ctx '_copyScratch' (New-Object byte[] $chunkBytes)
    Set-MicField $mic $Ctx '_actualSampleRate' ([int]$Rate)
    Set-MicField $mic $Ctx '_actualChannels' ([int]$Channels)
    Set-MicField $mic $Ctx '_blockAlign' ([int]$blockAlign)
    Set-MicField $mic $Ctx '_bytesPerSecond' ([int]($Rate * $blockAlign))
    Set-MicField $mic $Ctx '_streamInFrames' ([long]0)
    Set-MicField $mic $Ctx '_streamOutFrames' ([long]0)
    Set-MicField $mic $Ctx '_streamLastSample' ([int]0)
    Set-MicField $mic $Ctx '_streamBuf' $null
    Set-MicField $mic $Ctx '_envRms' ([float]0.0)
    Set-MicField $mic $Ctx '_lastOnsetMs' ([int]-1)
    Set-MicField $mic $Ctx '_onsetMeanMs' ([float]0.0)
    Set-MicField $mic $Ctx '_onsetChain' ([int]0)

    # Stream sink: a plain List[byte[]].Add bound as Action<byte[]>. No
    # PowerShell code runs inside the callback (StreamChunkLocked swallows
    # sink exceptions, so the collector must not be able to throw).
    $chunkList = [System.Collections.Generic.List[byte[]]]::new()
    $sink = [System.Delegate]::CreateDelegate([Action[byte[]]], $chunkList, $Ctx.ListAddMethod)
    Assert-Condition ($null -ne $sink) ($Label + ": failed to create the stream sink delegate.")
    $oneArg = [Array]::CreateInstance([object], 1)
    $oneArg[0] = $sink
    $Ctx.SetStreamSink.Invoke($mic, $oneArg) | Out-Null

    # Feed the chunks in order, the way the FIFO drain loop would.
    $fedChunks = 0
    $offset = 0
    for ($chunkIndex = 0; $chunkIndex -lt $FullChunks; $chunkIndex++) {
        [byte[]]$chunk = New-Object byte[] $chunkBytes
        [Array]::Copy($pcm, $offset, $chunk, 0, $chunkBytes)
        $offset += $chunkBytes
        Invoke-FeedChunk -Mic $mic -Ctx $Ctx -Chunk $chunk -BytesRecorded $chunkBytes
        $fedChunks++
    }
    $tailBytes = $TailFrames * $blockAlign
    [byte[]]$tail = New-Object byte[] ($tailBytes + 1)
    [Array]::Copy($pcm, $offset, $tail, 0, $tailBytes)
    $tail[$tailBytes] = 0x5A
    Invoke-FeedChunk -Mic $mic -Ctx $Ctx -Chunk $tail -BytesRecorded ($tailBytes + 1)
    $fedChunks++

    # Detach with null once the session is over, per the SetStreamSink
    # contract (attach before Start, detach after Stop returns).
    $oneArg[0] = $null
    $Ctx.SetStreamSink.Invoke($mic, $oneArg) | Out-Null

    # Assemble the streamed PCM.
    $streamLen = 0
    foreach ($chunkItem in $chunkList) { $streamLen += $chunkItem.Length }
    [byte[]]$stream = New-Object byte[] $streamLen
    $position = 0
    foreach ($chunkItem in $chunkList) {
        [Array]::Copy($chunkItem, 0, $stream, $position, $chunkItem.Length)
        $position += $chunkItem.Length
    }

    # Verify the stream against the full WAV payload. Every chunk here has at
    # least two frames, so each feed must produce at least one output sample
    # (the FIFO defers at most the right-neighbor frame to the next chunk).
    Assert-Condition ($chunkList.Count -eq $fedChunks) ($Label + ": sink received " + $chunkList.Count + " chunks, expected " + $fedChunks + ".")
    foreach ($chunkItem in $chunkList) {
        Assert-Condition (($chunkItem.Length -gt 0) -and (($chunkItem.Length % 2) -eq 0)) ($Label + ": sink chunk with invalid PCM16 length " + $chunkItem.Length + ".")
    }
    Assert-Condition (($streamLen % 2) -eq 0) ($Label + ": streamed byte count " + $streamLen + " is not PCM16-aligned.")
    $streamFrames = [int]($streamLen / 2)
    $expectedFullFrames = [int][Math]::Ceiling(([double]$totalFrames) * 16000.0 / [double]$Rate)
    $expectedStreamFrames = [int][Math]::Ceiling(([double]($totalFrames - 1)) * 16000.0 / [double]$Rate)
    Assert-Condition ($fullFrames -eq $expectedFullFrames) ($Label + ": reference WAV has " + $fullFrames + " samples, expected " + $expectedFullFrames + ".")
    Assert-Condition ($streamFrames -eq $expectedStreamFrames) ($Label + ": streamed " + $streamFrames + " samples, expected " + $expectedStreamFrames + ".")
    $tailMissing = $fullFrames - $streamFrames
    Assert-Condition (($tailMissing -ge 0) -and ($tailMissing -le 1)) ($Label + ": stream misses " + $tailMissing + " samples; the documented ceil tail is at most 1.")
    Assert-BytesEqual -Expected $payload -Actual $stream -Count $streamLen -Label ($Label + ": streamed PCM vs full WAV payload prefix")

    # CopyRecorded must have stored exactly the frame-aligned device bytes
    # (the odd trailing byte of the tail chunk is dropped).
    $storedBytes = [long](Get-MicField $mic $Ctx '_totalBytes')
    Assert-Condition ($storedBytes -eq $pcm.Length) ($Label + ": capture counter holds " + $storedBytes + " bytes, expected " + $pcm.Length + ".")
    $captureStream = Get-MicField $mic $Ctx '_data'
    Assert-Condition ($null -ne $captureStream) ($Label + ": capture MemoryStream field is null.")
    Assert-Condition ($captureStream.Length -eq $pcm.Length) ($Label + ": capture MemoryStream holds " + $captureStream.Length + " bytes, expected " + $pcm.Length + ".")
    $storedPcm = $captureStream.ToArray()
    Assert-BytesEqual -Expected $pcm -Actual $storedPcm -Label ($Label + ": CopyRecorded stored device PCM")

    # Clean up through the public API (safe on an unopened instance).
    $Ctx.Dispose.Invoke($mic, [Array]::CreateInstance([object], 0)) | Out-Null

    return @{
        Label = $Label
        FedChunks = $fedChunks
        StreamFrames = $streamFrames
        FullFrames = $fullFrames
        TailMissing = $tailMissing
    }
}

$exitCode = 1

try {
    $exePath = Join-Path (Join-Path $PSScriptRoot 'dist') 'InkVoice.exe'
    Assert-Condition (Test-Path -LiteralPath $exePath -PathType Leaf) ("Executable not found: " + $exePath)
    Assert-Condition ([Environment]::Is64BitProcess) "Run this check from 64-bit PowerShell to load the x64 assembly."

    # Loading the assembly does not run Main; nothing else from the assembly
    # is activated besides the Microphone members listed below.
    $assembly = [Reflection.Assembly]::LoadFrom($exePath)
    Assert-Condition ($null -ne $assembly) "Assembly.LoadFrom returned null."

    $micType = $assembly.GetType('Microphone', $false, $false)
    Assert-Condition ($null -ne $micType) "Type 'Microphone' was not found in the assembly."
    Assert-Condition ($micType.IsPublic) "Type 'Microphone' is not public."
    Assert-Condition ($null -ne $micType.GetInterface('System.IDisposable')) "Microphone does not implement System.IDisposable."

    $instanceNonPublic = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic
    $staticNonPublic = [Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic
    $publicInstance = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::Public
    $anyInstance = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::Public -bor [Reflection.BindingFlags]::NonPublic

    # --- Public streaming hook: SetStreamSink(Action<byte[]>) ---
    $setStreamSink = $micType.GetMethod('SetStreamSink', $publicInstance)
    Assert-Condition ($null -ne $setStreamSink) "Microphone.SetStreamSink was not found."
    $sinkParams = $setStreamSink.GetParameters()
    # Compare Type objects directly: on .NET Framework the FullName of a
    # constructed generic type embeds assembly-qualified argument names,
    # so a FullName string match is runtime-dependent.
    Assert-Condition (($sinkParams.Length -eq 1) -and ($sinkParams[0].ParameterType -eq [System.Action[byte[]]])) "Microphone.SetStreamSink must have signature void SetStreamSink(Action<byte[]>)."

    # --- Private per-chunk pipeline: CopyRecorded(WAVEHDR) ---
    $copyRecorded = $micType.GetMethod('CopyRecorded', $instanceNonPublic)
    Assert-Condition ($null -ne $copyRecorded) "Microphone.CopyRecorded was not found."
    $hdrType = $micType.GetNestedType('WAVEHDR', [Reflection.BindingFlags]::NonPublic)
    Assert-Condition ($null -ne $hdrType) "Microphone+WAVEHDR nested type was not found."
    Assert-Condition ($hdrType.IsValueType) "Microphone+WAVEHDR must be a value type."
    $copyParams = $copyRecorded.GetParameters()
    Assert-Condition (($copyParams.Length -eq 1) -and ($copyParams[0].ParameterType -eq $hdrType)) "Microphone.CopyRecorded must take a single WAVEHDR parameter."

    $hdrLpData = $hdrType.GetField('lpData', $anyInstance)
    $hdrBufferLength = $hdrType.GetField('dwBufferLength', $anyInstance)
    $hdrBytesRecorded = $hdrType.GetField('dwBytesRecorded', $anyInstance)
    Assert-Condition ($null -ne $hdrLpData) "WAVEHDR.lpData was not found."
    Assert-Condition ($null -ne $hdrBufferLength) "WAVEHDR.dwBufferLength was not found."
    Assert-Condition ($null -ne $hdrBytesRecorded) "WAVEHDR.dwBytesRecorded was not found."
    Assert-Condition ($hdrLpData.FieldType -eq [IntPtr]) "WAVEHDR.lpData must be an IntPtr field."
    Assert-Condition (($hdrBufferLength.FieldType -eq [System.UInt32]) -and ($hdrBytesRecorded.FieldType -eq [System.UInt32])) "WAVEHDR length fields must be UInt32."

    # --- Private full-recording resampler: BuildCaptureWav(byte[], int, int, int) ---
    $buildCaptureWav = $micType.GetMethod('BuildCaptureWav', $staticNonPublic)
    Assert-Condition ($null -ne $buildCaptureWav) "Microphone.BuildCaptureWav was not found."
    Assert-Condition ($buildCaptureWav.IsStatic) "Microphone.BuildCaptureWav must be static."
    Assert-Condition ($buildCaptureWav.ReturnType -eq [System.Byte[]]) "Microphone.BuildCaptureWav must return byte[]."
    $bcwParams = $buildCaptureWav.GetParameters()
    $bcwSignatureOk = ($bcwParams.Length -eq 4) -and ($bcwParams[0].ParameterType -eq [System.Byte[]]) -and ($bcwParams[1].ParameterType -eq [System.Int32]) -and ($bcwParams[2].ParameterType -eq [System.Int32]) -and ($bcwParams[3].ParameterType -eq [System.Int32])
    Assert-Condition $bcwSignatureOk "Microphone.BuildCaptureWav must have signature static byte[](byte[], int, int, int)."

    # --- Private capture state fields consulted by CopyRecorded ---
    foreach ($fieldName in @('_data', '_totalBytes', '_maxDataBytes', '_bufferSize', '_copyScratch', '_actualSampleRate', '_actualChannels', '_blockAlign', '_bytesPerSecond', '_streamInFrames', '_streamOutFrames', '_streamLastSample', '_streamBuf', '_envRms', '_lastOnsetMs', '_onsetMeanMs', '_onsetChain')) {
        Assert-Condition ($null -ne $micType.GetField($fieldName, $instanceNonPublic)) ("Microphone private field '" + $fieldName + "' was not found.")
    }

    # --- Public cleanup for the fabricated instances ---
    $disposeMethods = @($micType.GetMethods($publicInstance) | Where-Object { $_.Name -eq 'Dispose' -and $_.GetParameters().Length -eq 0 })
    Assert-Condition ($disposeMethods.Count -eq 1) ("Expected one public parameterless Microphone.Dispose(), found " + $disposeMethods.Count + ".")

    # --- Sink callback target: List<byte[]>.Add bound as Action<byte[]> ---
    $listType = [System.Collections.Generic.List[byte[]]]
    $listAddMethod = $listType.GetMethod('Add')
    Assert-Condition ($null -ne $listAddMethod) "List<byte[]>.Add was not found."

    $ctx = @{
        MicType = $micType
        CopyRecorded = $copyRecorded
        BuildCaptureWav = $buildCaptureWav
        SetStreamSink = $setStreamSink
        Dispose = $disposeMethods[0]
        HdrType = $hdrType
        HdrLpData = $hdrLpData
        HdrBufferLength = $hdrBufferLength
        HdrBytesRecorded = $hdrBytesRecorded
        ListAddMethod = $listAddMethod
    }

    Write-Host ("Dist assembly: " + $exePath)

    # Case geometry: 50 x 30 ms full chunks plus a partial tail chunk with an
    # odd trailing byte. 16000 Hz exercises the native passthrough path (and
    # the cross-chunk _streamLastSample interpolation), 48000 Hz the 3:1
    # resample, and 48000 Hz stereo additionally the (left + right) / 2
    # downmix. All three must stay bit-exact against BuildCaptureWav.
    $results = @()
    $results += Invoke-StreamCase -Ctx $ctx -Label '16000 Hz mono (native passthrough)' -Rate 16000 -Channels 1 -FullChunks 50 -TailFrames 7
    $results += Invoke-StreamCase -Ctx $ctx -Label '48000 Hz mono (3:1 resample)' -Rate 48000 -Channels 1 -FullChunks 50 -TailFrames 1001
    $results += Invoke-StreamCase -Ctx $ctx -Label '48000 Hz stereo (resample + downmix)' -Rate 48000 -Channels 2 -FullChunks 50 -TailFrames 1001

    foreach ($result in $results) {
        Write-Host ("[PASS] " + $result.Label + ": " + $result.FedChunks + " chunks fed, " + $result.StreamFrames + "/" + $result.FullFrames + " samples streamed as a bit-exact prefix of the full WAV (ceil tail " + $result.TailMissing + " sample)")
    }
    Write-Host "[PASS] Microphone.SetStreamSink(Action<byte[]>): attach, per-chunk 16 kHz streaming through CopyRecorded, and null detach"
    Write-Host "CHECK OK (no audio device, credentials, or network accessed)."
    $exitCode = 0
}
catch {
    $ex = $_.Exception
    [Console]::Error.WriteLine("CHECK FAILED: " + $ex.Message)
    if ($null -ne $ex.InnerException) {
        [Console]::Error.WriteLine("CAUSE: " + $ex.InnerException.Message)
        if ($null -ne $ex.InnerException.InnerException) {
            [Console]::Error.WriteLine("CAUSE: " + $ex.InnerException.InnerException.Message)
        }
    }
    $exitCode = 1
}

exit $exitCode
