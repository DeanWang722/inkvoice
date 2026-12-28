#requires -Version 5.0
<#
.SYNOPSIS
    Offline PE and reflection smoke check for windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell. The check:
      * parses the PE headers and verifies AMD64 / PE32+ and the entry point
        (AddressOfEntryPoint 0 is normal for the csc-built IL-only image:
        the OS loader starts it through the CLR runtime header, and the
        managed entry point token in that header is verified instead);
      * loads windows\dist\InkVoice.exe and inspects it with reflection;
      * verifies Microphone.BuildWav(byte[]) with synthetic PCM bytes;
      * verifies repeated Microphone.Dispose() calls on an unopened instance;
      * never starts recording or accesses audio devices, credentials, or the network.

    Exit code is 0 only when all checks pass; any failure exits with 1.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw ("Assertion failed: " + $Message)
    }
}

function Read-PEUInt16 {
    param([byte[]]$Bytes, [int]$Offset, [string]$Field)
    if ($Offset -lt 0 -or ($Offset + 2) -gt $Bytes.Length) {
        throw ("PE parse error: field " + $Field + " is outside file bounds at offset " + $Offset + ".")
    }
    return [BitConverter]::ToUInt16($Bytes, $Offset)
}

function Read-PEUInt32 {
    param([byte[]]$Bytes, [int]$Offset, [string]$Field)
    if ($Offset -lt 0 -or ($Offset + 4) -gt $Bytes.Length) {
        throw ("PE parse error: field " + $Field + " is outside file bounds at offset " + $Offset + ".")
    }
    return [BitConverter]::ToUInt32($Bytes, $Offset)
}

function Assert-BytesEqual {
    param([byte[]]$Expected, [byte[]]$Actual, [string]$Label)
    if ($null -eq $Actual) {
        throw ("Assertion failed: " + $Label + " is null.")
    }
    if ($Expected.Length -ne $Actual.Length) {
        throw ("Assertion failed: " + $Label + " length expected " + $Expected.Length + ", got " + $Actual.Length + ".")
    }
    for ($i = 0; $i -lt $Expected.Length; $i++) {
        if ($Expected[$i] -ne $Actual[$i]) {
            throw ("Assertion failed: " + $Label + " differs at byte " + $i + " (expected 0x" + $Expected[$i].ToString('X2') + ", got 0x" + $Actual[$i].ToString('X2') + ").")
        }
    }
}

function Assert-Ascii {
    param([byte[]]$Bytes, [int]$Offset, [string]$Text, [string]$Label)
    $expected = [Text.Encoding]::ASCII.GetBytes($Text)
    if (($Offset + $expected.Length) -gt $Bytes.Length) {
        throw ("Assertion failed: " + $Label + " is too short for ASCII '" + $Text + "' at offset " + $Offset + ".")
    }
    for ($i = 0; $i -lt $expected.Length; $i++) {
        if ($Bytes[$Offset + $i] -ne $expected[$i]) {
            throw ("Assertion failed: " + $Label + " expected ASCII '" + $Text + "' at offset " + $Offset + ".")
        }
    }
}

function Assert-UInt16 {
    param([byte[]]$Bytes, [int]$Offset, [int]$Expected, [string]$Label)
    $actual = Read-PEUInt16 $Bytes $Offset $Label
    if ($actual -ne [uint16]$Expected) {
        throw ("Assertion failed: " + $Label + " expected " + $Expected + ", got " + $actual + ".")
    }
}

function Assert-UInt32 {
    param([byte[]]$Bytes, [int]$Offset, [int]$Expected, [string]$Label)
    $actual = Read-PEUInt32 $Bytes $Offset $Label
    if ($actual -ne [uint32]$Expected) {
        throw ("Assertion failed: " + $Label + " expected " + $Expected + ", got " + $actual + ".")
    }
}

function Assert-Wav {
    param([byte[]]$Pcm, [byte[]]$Wav, [string]$Label)
    if ($null -eq $Wav) {
        throw ("Assertion failed: " + $Label + " returned null.")
    }

    $dataLength = $Pcm.Length
    Assert-Condition ($Wav.Length -eq (44 + $dataLength)) ($Label + ": expected WAV length " + (44 + $dataLength) + ", got " + $Wav.Length + ".")

    Assert-Ascii $Wav 0 'RIFF' $Label
    Assert-UInt32 $Wav 4 (36 + $dataLength) ($Label + ' RIFF chunk size')
    Assert-Ascii $Wav 8 'WAVE' $Label
    Assert-Ascii $Wav 12 'fmt ' $Label
    Assert-UInt32 $Wav 16 16 ($Label + ' fmt chunk size')
    Assert-UInt16 $Wav 20 1 ($Label + ' wFormatTag (PCM)')
    Assert-UInt16 $Wav 22 1 ($Label + ' channel count')
    Assert-UInt32 $Wav 24 16000 ($Label + ' sample rate')
    Assert-UInt32 $Wav 28 32000 ($Label + ' byte rate')
    Assert-UInt16 $Wav 32 2 ($Label + ' block align')
    Assert-UInt16 $Wav 34 16 ($Label + ' bits per sample')
    Assert-Ascii $Wav 36 'data' $Label
    Assert-UInt32 $Wav 40 $dataLength ($Label + ' data chunk size')

    if ($dataLength -gt 0) {
        $payload = New-Object byte[] $dataLength
        [Array]::Copy($Wav, 44, $payload, 0, $dataLength)
        Assert-BytesEqual $Pcm $payload ($Label + ' PCM payload')
    }
}

$exitCode = 1

try {
    $exePath = Join-Path (Join-Path $PSScriptRoot 'dist') 'InkVoice.exe'
    Assert-Condition (Test-Path -LiteralPath $exePath -PathType Leaf) ("Executable not found: " + $exePath)

    [byte[]]$peBytes = [IO.File]::ReadAllBytes($exePath)
    Assert-Condition ($peBytes.Length -ge 0x40) ("File is too small to contain a DOS header: " + $peBytes.Length + " bytes.")

    # --- DOS header and PE signature ---
    Assert-Condition ($peBytes[0] -eq 0x4D -and $peBytes[1] -eq 0x5A) "Missing MZ DOS signature."
    $lfanew = Read-PEUInt32 $peBytes 0x3C 'e_lfanew'
    $peHeader = [uint64]$lfanew
    Assert-Condition ($peHeader -ge 0x40 -and ($peHeader + 24) -le ([uint64]($peBytes.Length))) ("Invalid PE header offset: 0x" + $lfanew.ToString('X8') + ".")
    $peOffset = [int]$peHeader

    Assert-Condition ($peBytes[$peOffset] -eq 0x50 -and $peBytes[$peOffset + 1] -eq 0x45 -and $peBytes[$peOffset + 2] -eq 0 -and $peBytes[$peOffset + 3] -eq 0) "Missing PE signature."

    # --- COFF header ---
    $machine = Read-PEUInt16 $peBytes ($peOffset + 4) 'COFF.Machine'
    $numberOfSections = Read-PEUInt16 $peBytes ($peOffset + 6) 'COFF.NumberOfSections'
    $sizeOfOptionalHeader = Read-PEUInt16 $peBytes ($peOffset + 20) 'COFF.SizeOfOptionalHeader'
    $characteristics = Read-PEUInt16 $peBytes ($peOffset + 22) 'COFF.Characteristics'

    Assert-Condition ($machine -eq 0x8664) ("Expected AMD64 (x64) machine 0x8664, got 0x" + $machine.ToString('X4') + ".")
    Assert-Condition ((($characteristics -band 0x0002) -ne 0) -and (($characteristics -band 0x2000) -eq 0)) ("Expected PE executable (not DLL), Characteristics=0x" + $characteristics.ToString('X4') + ".")

    # --- Optional header (PE32+) ---
    $optionalOffset = $peOffset + 24
    $optionalSize = [int]$sizeOfOptionalHeader
    Assert-Condition ($optionalSize -ge 232 -and ($optionalOffset + $optionalSize) -le $peBytes.Length) ("Invalid optional header size: " + $optionalSize + ".")

    $optionalMagic = Read-PEUInt16 $peBytes $optionalOffset 'OptionalHeader.Magic'
    Assert-Condition ($optionalMagic -eq 0x020B) ("Expected PE32+ magic 0x020B, got 0x" + $optionalMagic.ToString('X4') + ".")

    $addressOfEntryPoint = Read-PEUInt32 $peBytes ($optionalOffset + 16) 'OptionalHeader.AddressOfEntryPoint'
    $sizeOfImage = Read-PEUInt32 $peBytes ($optionalOffset + 56) 'OptionalHeader.SizeOfImage'
    $numberOfRvaAndSizes = Read-PEUInt32 $peBytes ($optionalOffset + 108) 'OptionalHeader.NumberOfRvaAndSizes'

    # csc /target:winexe /platform:x64 emits an IL-only PE whose
    # AddressOfEntryPoint can be 0 (no native startup stub): the OS loader
    # starts IL-only images through the CLR runtime header, and the managed
    # entry point token verified below is the authoritative entry point
    # (verified against the built exe: it starts and exits 0). Accept 0 here;
    # any nonzero RVA must still lie inside the image. The IL-only flag is
    # asserted below, which keeps the zero-entry acceptance tied to a CLR
    # header that actually carries a managed entry point.
    Assert-Condition ($addressOfEntryPoint -eq 0 -or $addressOfEntryPoint -lt $sizeOfImage) ("Invalid native AddressOfEntryPoint 0x" + $addressOfEntryPoint.ToString('X8') + " (SizeOfImage=0x" + $sizeOfImage.ToString('X8') + ").")
    Assert-Condition ($numberOfRvaAndSizes -ge 15) ("CLR runtime data directory is missing (NumberOfRvaAndSizes=" + $numberOfRvaAndSizes + ").")

    # --- CLR runtime header (data directory index 14) ---
    $comRva = Read-PEUInt32 $peBytes ($optionalOffset + 224) 'DataDirectory[14].VirtualAddress'
    $comSize = Read-PEUInt32 $peBytes ($optionalOffset + 228) 'DataDirectory[14].Size'
    Assert-Condition ($comRva -ne 0 -and $comSize -ge 24) ("Missing or truncated CLR runtime header (RVA=0x" + $comRva.ToString('X8') + ", Size=" + $comSize + ").")

    $sectionTableOffset = $optionalOffset + $optionalSize
    $sectionCount = [int]$numberOfSections
    Assert-Condition ($sectionCount -gt 0) "PE has no section headers."

    $comFileOffset = -1
    for ($i = 0; $i -lt $sectionCount; $i++) {
        $sectionOffset = $sectionTableOffset + ($i * 40)
        if (($sectionOffset + 40) -gt $peBytes.Length) {
            throw ("PE parse error: section header " + $i + " is outside file bounds.")
        }

        [uint64]$virtualSize = Read-PEUInt32 $peBytes ($sectionOffset + 8) 'Section.VirtualSize'
        [uint64]$virtualAddress = Read-PEUInt32 $peBytes ($sectionOffset + 12) 'Section.VirtualAddress'
        [uint64]$sizeOfRawData = Read-PEUInt32 $peBytes ($sectionOffset + 16) 'Section.SizeOfRawData'
        [uint64]$pointerToRawData = Read-PEUInt32 $peBytes ($sectionOffset + 20) 'Section.PointerToRawData'

        $sectionSpan = $virtualSize
        if ($sizeOfRawData -gt $sectionSpan) {
            $sectionSpan = $sizeOfRawData
        }

        $rva64 = [uint64]$comRva
        if (($rva64 -ge $virtualAddress) -and ($rva64 -lt ($virtualAddress + $sectionSpan))) {
            $delta = $rva64 - $virtualAddress
            if (($delta + 24) -gt $sizeOfRawData) {
                throw ("PE parse error: CLR runtime header at RVA 0x" + $comRva.ToString('X8') + " is not backed by raw section data.")
            }
            $candidate = $pointerToRawData + $delta
            if (($candidate + 24) -gt ([uint64]($peBytes.Length))) {
                throw "PE parse error: CLR runtime header file offset is outside file bounds."
            }
            $comFileOffset = [int]$candidate
            break
        }
    }
    Assert-Condition ($comFileOffset -ge 0) ("CLR runtime header RVA 0x" + $comRva.ToString('X8') + " does not map to any section.")

    $corHeaderSize = Read-PEUInt32 $peBytes $comFileOffset 'IMAGE_COR20_HEADER.cb'
    $corFlags = Read-PEUInt32 $peBytes ($comFileOffset + 16) 'IMAGE_COR20_HEADER.Flags'
    $entryPointToken = Read-PEUInt32 $peBytes ($comFileOffset + 20) 'IMAGE_COR20_HEADER.EntryPointToken'

    Assert-Condition ($corHeaderSize -ge 24) ("CLR runtime header is too small: cb=" + $corHeaderSize + ".")
    # IL-only is required unconditionally; it is also what makes a zero native
    # AddressOfEntryPoint sound above.
    Assert-Condition (($corFlags -band 0x00000001) -ne 0) ("CLR header is not IL-only (Flags=0x" + $corFlags.ToString('X8') + ").")
    Assert-Condition ($entryPointToken -ne 0) "CLR EntryPointToken is zero."
    $entryTable = [uint32](($entryPointToken -shr 24) -band 0xFF)
    $entryRid = [uint32]($entryPointToken -band 0x00FFFFFF)
    Assert-Condition ($entryTable -eq 0x06 -and $entryRid -ne 0) ("CLR EntryPointToken 0x" + $entryPointToken.ToString('X8') + " is not a MethodDef token.")

    # --- Load the executable into this process (does not run Main) ---
    Assert-Condition ([Environment]::Is64BitProcess) "Run this check from 64-bit PowerShell to load the x64 assembly."
    $assembly = [Reflection.Assembly]::LoadFrom($exePath)
    Assert-Condition ($null -ne $assembly) "Assembly.LoadFrom returned null."

    # --- Verify the managed entry point against the CLR header ---
    $managedEntry = $assembly.EntryPoint
    Assert-Condition ($null -ne $managedEntry) "Assembly has no managed entry point."
    $managedToken = [uint32]($managedEntry.MetadataToken)
    Assert-Condition ($managedToken -eq $entryPointToken) ("CLR EntryPointToken 0x" + $entryPointToken.ToString('X8') + " does not match Assembly.EntryPoint token 0x" + $managedToken.ToString('X8') + ".")
    Assert-Condition ($managedEntry.Name -eq 'Main') ("Expected managed entry method 'Main', got '" + $managedEntry.Name + "'.")
    Assert-Condition ($managedEntry.IsStatic) "Managed entry method must be static."

    $entryParams = $managedEntry.GetParameters()
    $entryParamOk = ($entryParams.Length -eq 0)
    if ($entryParams.Length -eq 1) {
        $entryParamOk = ($entryParams[0].ParameterType.FullName -eq 'System.String[]')
    }
    Assert-Condition $entryParamOk "Managed entry 'Main' has unexpected parameters."

    $entryReturnName = $managedEntry.ReturnType.FullName
    Assert-Condition ($entryReturnName -eq 'System.Void' -or $entryReturnName -eq 'System.Int32') ("Managed entry 'Main' has unexpected return type '" + $entryReturnName + "'.")

    $entryOwner = '<global>'
    if ($null -ne $managedEntry.DeclaringType) {
        $entryOwner = $managedEntry.DeclaringType.FullName
    }

    $nativeEntryLabel = "native entry RVA 0x" + $addressOfEntryPoint.ToString('X8')
    if ($addressOfEntryPoint -eq 0) {
        $nativeEntryLabel = "IL-only managed entry (native AddressOfEntryPoint 0x00000000)"
    }
    Write-Host ("[PASS] PE architecture: AMD64 (x64), PE32+, " + $nativeEntryLabel)
    Write-Host ("[PASS] Managed entry: 0x" + $entryPointToken.ToString('X8') + " " + $entryOwner + "." + $managedEntry.Name + " (Assembly.EntryPoint)")

    # --- Reflection checks on Microphone ---
    $micType = $assembly.GetType('Microphone', $false, $false)
    Assert-Condition ($null -ne $micType) "Type 'Microphone' was not found in the assembly."
    Assert-Condition ($micType.IsPublic) "Type 'Microphone' is not public."
    Assert-Condition ($null -ne $micType.GetInterface('System.IDisposable')) "Microphone does not implement System.IDisposable."

    $staticFlags = [Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::Public
    $buildWavMethods = @($micType.GetMethods($staticFlags) | Where-Object { $_.Name -eq 'BuildWav' })
    Assert-Condition ($buildWavMethods.Count -eq 1) ("Expected exactly one Microphone.BuildWav method, found " + $buildWavMethods.Count + ".")

    $buildWav = $buildWavMethods[0]
    $buildWavParams = $buildWav.GetParameters()
    $buildWavSignatureOk = $buildWav.IsStatic -and ($buildWav.ReturnType.FullName -eq 'System.Byte[]') -and ($buildWavParams.Length -eq 1) -and ($buildWavParams[0].ParameterType.FullName -eq 'System.Byte[]')
    Assert-Condition $buildWavSignatureOk "Microphone.BuildWav must have signature static byte[] BuildWav(byte[])."

    # Synthetic PCM only; BuildWav is a pure in-memory header/byte transform.
    [byte[]]$emptyPcm = @()
    [byte[]]$singlePcm = @(0xA5)
    [byte[]]$rampPcm = [byte[]](0..255)
    $rampSnapshot = New-Object byte[] $rampPcm.Length
    [Array]::Copy($rampPcm, 0, $rampSnapshot, 0, $rampPcm.Length)

    $invokeArgs = [Array]::CreateInstance([object], 1)

    $invokeArgs[0] = $emptyPcm
    $emptyWav = $buildWav.Invoke($null, $invokeArgs)
    Assert-Wav $emptyPcm $emptyWav 'BuildWav(empty)'

    $invokeArgs[0] = $singlePcm
    $singleWav = $buildWav.Invoke($null, $invokeArgs)
    Assert-Wav $singlePcm $singleWav 'BuildWav(1 byte)'

    $invokeArgs[0] = $rampPcm
    $rampWav = $buildWav.Invoke($null, $invokeArgs)
    Assert-Wav $rampPcm $rampWav 'BuildWav(256 bytes)'
    Assert-BytesEqual $rampSnapshot $rampPcm 'BuildWav input must not be modified'

    Write-Host "[PASS] Microphone.BuildWav(byte[]): empty, 1-byte, and 256-byte synthetic PCM payloads"

    # --- Repeated Dispose on an unopened instance (never calls Start/Stop) ---
    $publicInstanceFlags = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::Public
    $disposeMethods = @($micType.GetMethods($publicInstanceFlags) | Where-Object { $_.Name -eq 'Dispose' -and $_.GetParameters().Length -eq 0 })
    Assert-Condition ($disposeMethods.Count -eq 1) ("Expected one public parameterless Microphone.Dispose(), found " + $disposeMethods.Count + ".")

    $disposeMethod = $disposeMethods[0]
    $mic = [Activator]::CreateInstance($micType)
    Assert-Condition ($null -ne $mic) "Failed to construct an unopened Microphone instance."

    $noArgs = [Array]::CreateInstance([object], 0)
    $disposeMethod.Invoke($mic, $noArgs) | Out-Null
    $disposeMethod.Invoke($mic, $noArgs) | Out-Null
    $disposeMethod.Invoke($mic, $noArgs) | Out-Null

    Write-Host "[PASS] Microphone.Dispose(): repeated 3 times without exception on an unopened instance"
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
