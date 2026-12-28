#requires -Version 5.0
<#
.SYNOPSIS
    Offline reflection checks for hotkey parsing and capture logic in
    windows\dist\InkVoice.exe.

.DESCRIPTION
    Loads the built assembly in-place (never calls Program.Main / Run) and:
      * invokes private static Program.ParseHotkeyLine on modifier
        combinations and invalid/fallback inputs;
      * invokes private static Program.LoadLegacyHotkey for legacy F8 (119);
      * creates a fresh Program instance for each capture case and invokes
        OnCaptureKeyDown(uint, Modifiers)/OnCaptureKeyUp directly for F8,
        Right Ctrl, Esc, a bare letter (A) and Ctrl+A, asserting the
        resulting private capture state.

    Never writes configuration, installs a keyboard hook, launches a shell or
    child process, or touches audio devices, credentials, or the network.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw ("Assertion failed: " + $Message)
    }
}

function Get-ProgramField {
    param([Type]$ProgramType, [string]$Name)
    $flags = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic
    $field = $ProgramType.GetField($Name, $flags)
    Assert-Condition ($null -ne $field) ("Program field '" + $Name + "' was not found.")
    return $field
}

function New-ProgramInstance {
    param([Type]$ProgramType)
    $instance = [Activator]::CreateInstance($ProgramType, $true)
    Assert-Condition ($null -ne $instance) "Failed to construct a Program instance."
    return $instance
}

function Get-ModifierValue {
    # Enum members are public static literal fields even when the enum type
    # itself is private, so resolve flags by name instead of hard-coding bits.
    param([Type]$EnumType, [string]$Name)
    $field = $EnumType.GetField($Name, [Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::Public)
    Assert-Condition ($null -ne $field) ("Modifiers member '" + $Name + "' was not found on " + $EnumType.FullName + ".")
    return $field.GetValue($null)
}

function Get-HotkeyInfo {
    param([object]$BoxedHotkey)
    Assert-Condition ($null -ne $BoxedHotkey) "Hotkey result was null."
    $hotkeyType = $BoxedHotkey.GetType()
    Assert-Condition ($hotkeyType.Name -eq 'Hotkey') ("Expected Hotkey, got " + $hotkeyType.FullName + ".")
    $flags = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::Public -bor [Reflection.BindingFlags]::NonPublic
    $vkField = $hotkeyType.GetField('Vk', $flags)
    $ctrlField = $hotkeyType.GetField('Ctrl', $flags)
    $altField = $hotkeyType.GetField('Alt', $flags)
    $shiftField = $hotkeyType.GetField('Shift', $flags)
    Assert-Condition ($null -ne $vkField -and $null -ne $ctrlField -and $null -ne $altField -and $null -ne $shiftField) "Hotkey fields were not found."
    return [pscustomobject]@{
        Vk = [uint32]($vkField.GetValue($BoxedHotkey))
        Ctrl = [bool]($ctrlField.GetValue($BoxedHotkey))
        Alt = [bool]($altField.GetValue($BoxedHotkey))
        Shift = [bool]($shiftField.GetValue($BoxedHotkey))
    }
}

function Assert-Hotkey {
    param(
        [object]$Actual,
        [uint32]$Vk,
        [bool]$Ctrl,
        [bool]$Alt,
        [bool]$Shift,
        [string]$Label
    )
    $h = Get-HotkeyInfo -BoxedHotkey $Actual
    Assert-Condition ($h.Vk -eq $Vk) ("Assertion failed: " + $Label + " Vk expected " + $Vk + ", got " + $h.Vk + ".")
    Assert-Condition ($h.Ctrl -eq $Ctrl) ("Assertion failed: " + $Label + " Ctrl expected " + $Ctrl + ", got " + $h.Ctrl + ".")
    Assert-Condition ($h.Alt -eq $Alt) ("Assertion failed: " + $Label + " Alt expected " + $Alt + ", got " + $h.Alt + ".")
    Assert-Condition ($h.Shift -eq $Shift) ("Assertion failed: " + $Label + " Shift expected " + $Shift + ", got " + $h.Shift + ".")
}

function Get-CaptureSnapshot {
    param([hashtable]$Fields, [object]$Instance)
    return [pscustomobject]@{
        Closing = [bool]($Fields['_capClosing'].GetValue($Instance))
        Confirmed = [bool]($Fields['_capConfirmed'].GetValue($Instance))
        Vk = [uint32]($Fields['_capVk'].GetValue($Instance))
        Armed = [bool]($Fields['_capArmed'].GetValue($Instance))
        Ctrl = [bool]($Fields['_capCtrl'].GetValue($Instance))
        Alt = [bool]($Fields['_capAlt'].GetValue($Instance))
        Shift = [bool]($Fields['_capShift'].GetValue($Instance))
        Hint = $Fields['_capHint'].GetValue($Instance)
        Chosen = $Fields['_capChosen'].GetValue($Instance)
        Hook = $Fields['_hook'].GetValue($Instance)
    }
}

$exitCode = 1

try {
    $exePath = Join-Path (Join-Path $PSScriptRoot 'dist') 'InkVoice.exe'
    Assert-Condition (Test-Path -LiteralPath $exePath -PathType Leaf) ("Executable not found: " + $exePath)
    Assert-Condition ([Environment]::Is64BitProcess) "Run this check from 64-bit PowerShell to load the x64 assembly."

    $assembly = [Reflection.Assembly]::LoadFrom($exePath)
    Assert-Condition ($null -ne $assembly) "Assembly.LoadFrom returned null."

    $programType = $assembly.GetType('Program', $false, $false)
    Assert-Condition ($null -ne $programType) "Type 'Program' was not found in the assembly."

    $staticNonPublic = [Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic
    $instanceNonPublic = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic

    # --- Private static Program.ParseHotkeyLine(string) ---
    $parseMethods = @($programType.GetMethods($staticNonPublic) | Where-Object { $_.Name -eq 'ParseHotkeyLine' })
    Assert-Condition ($parseMethods.Count -eq 1) ("Expected exactly one Program.ParseHotkeyLine, found " + $parseMethods.Count + ".")
    $parseMethod = $parseMethods[0]
    $parseParams = $parseMethod.GetParameters()
    Assert-Condition ($parseMethod.IsStatic -and $parseParams.Length -eq 1 -and $parseParams[0].ParameterType.FullName -eq 'System.String') "Unexpected ParseHotkeyLine signature."
    Assert-Condition ($parseMethod.ReturnType.Name -eq 'Hotkey') ("Unexpected ParseHotkeyLine return type: " + $parseMethod.ReturnType.FullName + ".")

    # Default fallback is Right Ctrl (0xA3 = 163) with no modifiers.
    $parseCases = @(
        @{ Body = '65:1'; Vk = 65; Ctrl = $true; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine Ctrl+A (65:1)' },
        @{ Body = '66:2'; Vk = 66; Ctrl = $false; Alt = $true; Shift = $false; Label = 'ParseHotkeyLine Alt+B (66:2)' },
        @{ Body = '67:4'; Vk = 67; Ctrl = $false; Alt = $false; Shift = $true; Label = 'ParseHotkeyLine Shift+C (67:4)' },
        @{ Body = '68:7'; Vk = 68; Ctrl = $true; Alt = $true; Shift = $true; Label = 'ParseHotkeyLine Ctrl+Alt+Shift+D (68:7)' },
        @{ Body = '70:5'; Vk = 70; Ctrl = $true; Alt = $false; Shift = $true; Label = 'ParseHotkeyLine Ctrl+Shift+F (70:5)' },
        @{ Body = ' 70 : 5 '; Vk = 70; Ctrl = $true; Alt = $false; Shift = $true; Label = 'ParseHotkeyLine whitespace-trimmed (70:5)' },
        @{ Body = '119:0'; Vk = 119; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine F8 (119:0)' },
        @{ Body = '163:0'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine Right Ctrl (163:0)' },
        @{ Body = '8:0'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'Reject bare Backspace' },
        @{ Body = '255:0'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'Reject bare VK 255' },
        @{ Body = '65:0'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'Reject bare A' },
        @{ Body = '115:2'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'Reject Alt+F4' },
        @{ Body = '162:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'Reject Ctrl+Left Ctrl' },
        @{ Body = '65:8'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine mods out of range (65:8)' },
        @{ Body = '65:-1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine negative mods (65:-1)' },
        @{ Body = '27:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine Esc rejected (27:1)' },
        @{ Body = '91:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine Left Win rejected (91:1)' },
        @{ Body = '92:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine Right Win rejected (92:1)' },
        @{ Body = '16:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine neutral Shift rejected (16:1)' },
        @{ Body = '65'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine missing colon (65)' },
        @{ Body = 'x:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine non-numeric VK (x:1)' },
        @{ Body = '7:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine VK below range (7:1)' },
        @{ Body = '256:1'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'ParseHotkeyLine VK above range (256:1)' }
    )

    foreach ($tc in $parseCases) {
        $result = $parseMethod.Invoke($null, [object[]]@([string]$tc.Body))
        Assert-Hotkey $result ([uint32]$tc.Vk) ([bool]$tc.Ctrl) ([bool]$tc.Alt) ([bool]$tc.Shift) ([string]$tc.Label)
    }
    Write-Host ("[PASS] Program.ParseHotkeyLine: " + $parseCases.Count + " cases (Ctrl/Alt/Shift combos, valid keys, invalid fallbacks)")

    # --- Private static Program.LoadLegacyHotkey(string) ---
    $legacyMethods = @($programType.GetMethods($staticNonPublic) | Where-Object { $_.Name -eq 'LoadLegacyHotkey' })
    Assert-Condition ($legacyMethods.Count -eq 1) ("Expected exactly one Program.LoadLegacyHotkey, found " + $legacyMethods.Count + ".")
    $legacyMethod = $legacyMethods[0]
    $legacyParams = $legacyMethod.GetParameters()
    Assert-Condition ($legacyMethod.IsStatic -and $legacyParams.Length -eq 1 -and $legacyParams[0].ParameterType.FullName -eq 'System.String') "Unexpected LoadLegacyHotkey signature."
    Assert-Condition ($legacyMethod.ReturnType.Name -eq 'Hotkey') ("Unexpected LoadLegacyHotkey return type: " + $legacyMethod.ReturnType.FullName + ".")

    $legacyCases = @(
        @{ Body = '119'; Vk = 119; Ctrl = $false; Alt = $false; Shift = $false; Label = 'LoadLegacyHotkey legacy F8 (119)' },
        @{ Body = ' 119 '; Vk = 119; Ctrl = $false; Alt = $false; Shift = $false; Label = 'LoadLegacyHotkey legacy F8 trimmed (119)' },
        @{ Body = '65'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'LoadLegacyHotkey non-whitelist fallback (65)' },
        @{ Body = '0'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'LoadLegacyHotkey zero fallback (0)' },
        @{ Body = 'abc'; Vk = 163; Ctrl = $false; Alt = $false; Shift = $false; Label = 'LoadLegacyHotkey malformed fallback (abc)' }
    )

    foreach ($tc in $legacyCases) {
        $result = $legacyMethod.Invoke($null, [object[]]@([string]$tc.Body))
        Assert-Hotkey $result ([uint32]$tc.Vk) ([bool]$tc.Ctrl) ([bool]$tc.Alt) ([bool]$tc.Shift) ([string]$tc.Label)
    }
    Write-Host ("[PASS] Program.LoadLegacyHotkey: " + $legacyCases.Count + " cases (legacy F8 = 119 accepted, fallbacks)")

    # --- Private instance OnCaptureKeyDown(uint, Modifiers) / OnCaptureKeyUp(uint) ---
    # Program.cs: private void OnCaptureKeyDown(uint vk, Modifiers modifiers);
    # Modifiers is Program's private nested [Flags] enum.
    $downMethods = @($programType.GetMethods($instanceNonPublic) | Where-Object { $_.Name -eq 'OnCaptureKeyDown' })
    Assert-Condition ($downMethods.Count -eq 1) ("Expected exactly one Program.OnCaptureKeyDown, found " + $downMethods.Count + ".")
    $downMethod = $downMethods[0]
    $downParams = $downMethod.GetParameters()
    Assert-Condition ((-not $downMethod.IsStatic) -and $downParams.Length -eq 2 -and $downParams[0].ParameterType.FullName -eq 'System.UInt32') "Unexpected OnCaptureKeyDown signature."
    $modifiersType = $downParams[1].ParameterType
    Assert-Condition ($modifiersType.IsEnum -and $modifiersType.Name -eq 'Modifiers' -and $modifiersType.DeclaringType -eq $programType) ("Unexpected OnCaptureKeyDown modifiers parameter: " + $modifiersType.FullName + ".")
    $modsNone = Get-ModifierValue -EnumType $modifiersType -Name 'None'
    $modsLCtrl = Get-ModifierValue -EnumType $modifiersType -Name 'LCtrl'
    $modsRCtrl = Get-ModifierValue -EnumType $modifiersType -Name 'RCtrl'

    $upMethods = @($programType.GetMethods($instanceNonPublic) | Where-Object { $_.Name -eq 'OnCaptureKeyUp' })
    Assert-Condition ($upMethods.Count -eq 1) ("Expected exactly one Program.OnCaptureKeyUp, found " + $upMethods.Count + ".")
    $upMethod = $upMethods[0]
    $upParams = $upMethod.GetParameters()
    Assert-Condition ((-not $upMethod.IsStatic) -and $upParams.Length -eq 1 -and $upParams[0].ParameterType.FullName -eq 'System.UInt32') "Unexpected OnCaptureKeyUp signature."

    $capFields = @{}
    foreach ($name in @('_capClosing', '_capConfirmed', '_capVk', '_capArmed', '_capCtrl', '_capAlt', '_capShift', '_capHint', '_capChosen', '_hook')) {
        $capFields[$name] = Get-ProgramField -ProgramType $programType -Name $name
    }

    # Case 1: F8 (0x77 = 119), fresh Program instance.
    $pF8 = New-ProgramInstance $programType
    $downMethod.Invoke($pF8, [object[]]@([uint32]119, $modsNone)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pF8
    Assert-Condition ((-not $s.Closing) -and (-not $s.Confirmed) -and ($s.Vk -eq 119) -and $s.Armed) "F8 key down: expected armed candidate VK 119 before release."
    $upMethod.Invoke($pF8, [object[]]@([uint32]119)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pF8
    Assert-Condition ($s.Closing -and $s.Confirmed) "F8 key up: expected confirmed capture dialog closure."
    Assert-Condition ($null -eq $s.Hook) "F8 capture test must not install a keyboard hook."
    Assert-Hotkey $s.Chosen 119 $false $false $false 'OnCaptureKeyDown/Up F8'

    # Case 2: Right Ctrl (0xA3 = 163) solo; the live hook reports the
    # pressed key's own RCtrl bit, so pass RCtrl as modifiers.
    # Fresh Program instance.
    $pRCtrl = New-ProgramInstance $programType
    $downMethod.Invoke($pRCtrl, [object[]]@([uint32]163, $modsRCtrl)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pRCtrl
    Assert-Condition ((-not $s.Closing) -and (-not $s.Confirmed) -and ($s.Vk -eq 163) -and $s.Armed -and ($null -eq $s.Hint)) "Right Ctrl key down: expected armed solo modifier candidate VK 163."
    Assert-Condition ((-not $s.Ctrl) -and (-not $s.Alt) -and (-not $s.Shift)) "Right Ctrl key down: solo modifier candidate must not consume its own family."
    $upMethod.Invoke($pRCtrl, [object[]]@([uint32]163)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pRCtrl
    Assert-Condition ($s.Closing -and $s.Confirmed) "Right Ctrl key up: expected confirmed capture dialog closure."
    Assert-Condition ($null -eq $s.Hook) "Right Ctrl capture test must not install a keyboard hook."
    Assert-Hotkey $s.Chosen 163 $false $false $false 'OnCaptureKeyDown/Up Right Ctrl'

    # Case 3: Esc (0x1B = 27), fresh Program instance.
    $pEsc = New-ProgramInstance $programType
    $downMethod.Invoke($pEsc, [object[]]@([uint32]27, $modsNone)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pEsc
    Assert-Condition ($s.Closing -and (-not $s.Confirmed) -and ($s.Vk -eq 0) -and (-not $s.Armed)) "Esc key down: expected cancel with no candidate."
    $upMethod.Invoke($pEsc, [object[]]@([uint32]27)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pEsc
    Assert-Condition ($s.Closing -and (-not $s.Confirmed) -and ($s.Vk -eq 0)) "Esc key up: expected cancel to persist without confirmation."
    Assert-Condition ($null -eq $s.Hook) "Esc capture test must not install a keyboard hook."
    # Hotkey is a struct (Program.cs): a fresh instance's _capChosen is a
    # zeroed Hotkey (Vk=0, no modifiers), not null, so compare fields.
    Assert-Hotkey $s.Chosen 0 $false $false $false 'OnCaptureKeyDown/Up Esc leaves no chosen hotkey'

    # Case 4: bare letter A (0x41 = 65), fresh Program instance.
    $pLetter = New-ProgramInstance $programType
    $downMethod.Invoke($pLetter, [object[]]@([uint32]65, $modsNone)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pLetter
    Assert-Condition ((-not $s.Closing) -and (-not $s.Confirmed) -and ($s.Vk -eq 65) -and (-not $s.Armed)) "Bare letter key down: expected rejected candidate VK 65."
    Assert-Condition (-not [string]::IsNullOrEmpty($s.Hint)) "Bare letter key down: expected a rejection hint."
    Assert-Condition ($s.Hint -like '*Ctrl/Alt/Shift*') ("Bare letter key down: unexpected hint '" + $s.Hint + "'.")
    $upMethod.Invoke($pLetter, [object[]]@([uint32]65)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pLetter
    Assert-Condition ((-not $s.Closing) -and (-not $s.Confirmed) -and ($s.Vk -eq 0) -and (-not $s.Armed)) "Bare letter key up: expected candidate cleared without confirmation."
    Assert-Condition ($null -eq $s.Hook) "Bare letter capture test must not install a keyboard hook."
    Assert-Hotkey $s.Chosen 0 $false $false $false 'OnCaptureKeyDown/Up bare letter leaves no chosen hotkey'

    # Case 5: Ctrl+A (0x41 = 65) with LCtrl held, fresh Program instance.
    # Exercises the Modifiers parameter end-to-end: armed on key down with a
    # Ctrl-only snapshot, confirmed as Hotkey{65, Ctrl} on key up.
    $pCtrlA = New-ProgramInstance $programType
    $downMethod.Invoke($pCtrlA, [object[]]@([uint32]65, $modsLCtrl)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pCtrlA
    Assert-Condition ((-not $s.Closing) -and (-not $s.Confirmed) -and ($s.Vk -eq 65) -and $s.Armed -and ($null -eq $s.Hint)) "Ctrl+A key down: expected armed candidate VK 65."
    Assert-Condition ($s.Ctrl -and (-not $s.Alt) -and (-not $s.Shift)) "Ctrl+A key down: expected a Ctrl-only modifier snapshot."
    $upMethod.Invoke($pCtrlA, [object[]]@([uint32]65)) | Out-Null
    $s = Get-CaptureSnapshot $capFields $pCtrlA
    Assert-Condition ($s.Closing -and $s.Confirmed) "Ctrl+A key up: expected confirmed capture dialog closure."
    Assert-Condition ($null -eq $s.Hook) "Ctrl+A capture test must not install a keyboard hook."
    Assert-Hotkey $s.Chosen 65 $true $false $false 'OnCaptureKeyDown/Up Ctrl+A'

    Write-Host "[PASS] Program capture (fresh instance per case): F8, Right Ctrl, Esc, bare letter A, Ctrl+A"
    Write-Host "HOTKEY CHECK OK (reflection only; no config writes, no hooks installed, no shell)."
    $exitCode = 0
}
catch {
    $ex = $_.Exception
    [Console]::Error.WriteLine("HOTKEY CHECK FAILED: " + $ex.Message)
    if ($null -ne $ex.InnerException) {
        [Console]::Error.WriteLine("CAUSE: " + $ex.InnerException.Message)
        if ($null -ne $ex.InnerException.InnerException) {
            [Console]::Error.WriteLine("CAUSE: " + $ex.InnerException.InnerException.Message)
        }
    }
    $exitCode = 1
}

exit $exitCode
