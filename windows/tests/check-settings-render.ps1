#requires -Version 5.0
<#
.SYNOPSIS
    Off-screen general-settings render + settings-open push-key rejection
    check for windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell. STA is required for the dialog types:
    when the host thread is MTA the check body re-runs on a dedicated
    in-process STA runspace - no shell, no child process, no relaunch.

    The check loads the built assembly in place (reflection only; the
    managed entry point Main is verified and never invoked), builds a fully
    fake in-memory Prefs whose channels carry sentinel keys on an
    unroutable .invalid base URL, and pre-seeds Settings.Current with it so
    construction can never load real user configuration. It then:

      * constructs UniversalDialog(Prefs) - the general settings window
        that Settings.Edit creates as new UniversalDialog(Current) - and
        verifies its caption names the general settings window (the
        caption comparison text is built from Unicode code points so this
        script stays pure ASCII and encoding-independent);
      * parks it off-screen at (-32000,-32000) and shows it there (the
        parking recipe of tests\Picker.cs): the window is never on the
        user's desktop - asserted against every Screen.AllScreens monitor
        rectangle - and no pixel is ever copied from the desktop (the PNG
        comes from Control.DrawToBitmap, a WM_PRINT paint into the
        bitmap, not a screen capture);
      * renders the window to %TEMP%\inkvoice-general-settings-
        <guid>.png and validates the artifact: PNG signature, a real file
        size, dimensions equal to the dialog, and a non-blank surface
        (at least 8 distinct sampled colors);
      * walks the control tree and asserts no surface except a masked
        password box may carry raw sentinel key text;
      * creates a FRESH Program instance per key case (Run and Main are
        never invoked, so no tray, no hook, no microphone, no UI exist),
        verifies the private state starts idle, and sets the exact state
        Program.EditSettings holds while Settings.Edit is open
        (_settingsOpen = true). Two regressions, each pressed with the
        live hook's own-key modifier bit and target window IntPtr.Zero
        (never an own window, and private ModsMatch is pre-verified true,
        so the settings gate is the ONLY rejection that can fire):
          1. PRIMARY (matches the machine binding): a virtual Hotkey
             { Vk = 162 (left Ctrl), no modifiers } is constructed purely
             in memory and written over the instance's _hot - the real
             user hotkey store is never read - then OnKeyDown(162,
             Modifiers.LCtrl) must NOT activate a session and must NOT
             record;
          2. secondary: _hot stays DefaultHotkey Right Ctrl (0xA3), then
             OnKeyDown(163, Modifiers.RCtrl) must NOT activate and must
             NOT record.
        After every key-down: _holding true (the press was tracked) but
        _active false, _session null, _pending null, _sessionId 0 (no
        session was ever allocated - recording can only start through a
        session), _mic null (only Run constructs it), _hook null; the
        matching OnKeyUp releases the hold cleanly.

    Program._diagQueued is raised above the app's own 32-entry flood guard
    before the key calls, so the synthetic rejection diagnostics never
    reach diag.log; it is restored afterwards.

    No network request is dispatched (the rejection path precedes the
    settings snapshot / live connection / microphone work; the fake base
    URLs use the reserved .invalid TLD anyway), no audio device is opened,
    no shell or child process is launched, no desktop capture happens.
    %APPDATA%\inkvoice\settings.bin and settings.v3.bin plus
    %LOCALAPPDATA%\inkvoice\hotkey.txt and diag.log are snapshotted
    before and after and must not change; none of them is ever opened by
    this check (hotkey.txt is bypassed entirely - the left-Ctrl hotkey is
    a constructed in-memory virtual, not the stored binding).

    Exit code is 0 only when all checks pass; any failure exits with 1.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Invoke-SettingsRenderCheck {
    param([string]$ExePath)

    Set-StrictMode -Version 2.0
    $ErrorActionPreference = 'Stop'

    # ---- helpers ---------------------------------------------------------

    function Assert-Condition {
        param([bool]$Condition, [string]$Message)
        if (-not $Condition) {
            throw ('Assertion failed: ' + $Message)
        }
    }

    function Write-Pass {
        param([string]$Message)
        [Console]::WriteLine('[PASS] ' + $Message)
    }

    function Find-TypeByName {
        param([object[]]$AllTypes, [string]$TypeName)
        $hits = @($AllTypes | Where-Object { $_.Name -eq $TypeName })
        if ($hits.Count -eq 0) { return $null }
        if ($hits.Count -eq 1) { return $hits[0] }
        $topLevel = @($hits | Where-Object { -not $_.IsNested })
        if ($topLevel.Count -eq 1) { return $topLevel[0] }
        $names = (@($hits | ForEach-Object { $_.FullName }) -join ', ')
        throw ('Assertion failed: multiple types are named ' + $TypeName + ': ' + $names + '.')
    }

    function New-EmptyInstance {
        param([Type]$TargetType)
        try { return [Activator]::CreateInstance($TargetType) } catch { }
        try {
            return [Activator]::CreateInstance($TargetType,
                [Reflection.BindingFlags]'Instance,NonPublic', $null, [object[]]@(), $null)
        } catch { }
        throw ('Assertion failed: ' + $TargetType.FullName + ' has no usable parameterless constructor.')
    }

    function Set-PublicMember {
        param([object]$Instance, [string]$MemberName, [object]$Value)
        $flags = [Reflection.BindingFlags]'Instance,Public'
        $type = $Instance.GetType()
        $field = $type.GetField($MemberName, $flags)
        if ($null -ne $field) { $field.SetValue($Instance, $Value); return $true }
        $prop = $type.GetProperty($MemberName, $flags)
        if ($null -ne $prop -and $prop.CanWrite -and $prop.GetIndexParameters().Length -eq 0) {
            $prop.SetValue($Instance, $Value, $null)
            return $true
        }
        return $false
    }

    function Set-StaticMember {
        param([Type]$TargetType, [string]$MemberName, [object]$Value)
        $flags = [Reflection.BindingFlags]'Static,Public'
        $field = $TargetType.GetField($MemberName, $flags)
        if ($null -ne $field) { $field.SetValue($null, $Value); return $true }
        $prop = $TargetType.GetProperty($MemberName, $flags)
        if ($null -ne $prop -and $prop.CanWrite -and $prop.GetIndexParameters().Length -eq 0) {
            $prop.SetValue($null, $Value, $null)
            return $true
        }
        return $false
    }

    function Get-StoreState {
        param([string]$Path)
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return 'absent' }
        try {
            $item = Get-Item -LiteralPath $Path
            return ('present|' + $item.Length + '|' + $item.LastWriteTimeUtc.Ticks)
        } catch {
            return 'unknown'
        }
    }

    function Test-ParameterMappable {
        param([Type]$ParamType, [Type]$PrefsType, [Type]$ChannelType, [object]$FakeChannel, [object]$OwnerForm)
        if ($ParamType -eq $PrefsType) { return $true }
        if ($null -ne $FakeChannel -and $null -ne $ChannelType -and $ParamType -eq $ChannelType) { return $true }
        if ($ParamType -eq [string]) { return $true }
        if ($ParamType -eq [bool]) { return $true }
        if ($ParamType.IsValueType) { return $true }
        if ($ParamType -eq [object]) { return $true }
        if ($null -ne $OwnerForm -and $ParamType.IsInstanceOfType($OwnerForm)) { return $true }
        return $false
    }

    function Get-ParameterValue {
        param([Type]$ParamType, [Type]$PrefsType, [Type]$ChannelType,
            [object]$FakePrefs, [object]$FakeChannel, [object]$OwnerForm, [string]$FakeWorkspace)
        if ($ParamType -eq $PrefsType) { return $FakePrefs }
        if ($null -ne $FakeChannel -and $null -ne $ChannelType -and $ParamType -eq $ChannelType) { return $FakeChannel }
        if ($ParamType -eq [string]) { return $FakeWorkspace }
        if ($ParamType -eq [bool]) { return $false }
        if ($ParamType.IsValueType) { return [Activator]::CreateInstance($ParamType) }
        if ($ParamType -eq [object]) { return $FakePrefs }
        return $OwnerForm
    }

    function New-InstanceWithFakes {
        param([Type]$TargetType, [Type]$PrefsType, [Type]$ChannelType,
            [object]$FakePrefs, [object]$FakeChannel, [object]$OwnerForm, [string]$FakeWorkspace)
        $flags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
        $ctors = @($TargetType.GetConstructors($flags))
        Assert-Condition ($ctors.Count -gt 0) ($TargetType.FullName + ' has no instance constructor.')
        $scored = @()
        foreach ($ctor in $ctors) {
            $parameters = @($ctor.GetParameters())
            $score = 3
            $hasPrefs = $false
            $hasChannel = $false
            foreach ($parameter in $parameters) {
                if ($parameter.ParameterType -eq $PrefsType) { $hasPrefs = $true }
                if ($null -ne $FakeChannel -and $null -ne $ChannelType -and $parameter.ParameterType -eq $ChannelType) { $hasChannel = $true }
            }
            if ($hasPrefs) { $score = 0 }
            elseif ($hasChannel) { $score = 1 }
            elseif ($parameters.Count -eq 0) { $score = 2 }
            $scored += [pscustomobject]@{ Ctor = $ctor; Score = ($score * 100 + $parameters.Count) }
        }
        $ordered = @($scored | Sort-Object -Property Score)
        $attempted = @()
        foreach ($entry in $ordered) {
            $parameters = @($entry.Ctor.GetParameters())
            $mappable = $true
            foreach ($parameter in $parameters) {
                if (-not (Test-ParameterMappable -ParamType $parameter.ParameterType -PrefsType $PrefsType -ChannelType $ChannelType -FakeChannel $FakeChannel -OwnerForm $OwnerForm)) {
                    $mappable = $false
                    break
                }
            }
            if (-not $mappable) { continue }
            $values = @()
            foreach ($parameter in $parameters) {
                $values += (Get-ParameterValue -ParamType $parameter.ParameterType -PrefsType $PrefsType -ChannelType $ChannelType -FakePrefs $FakePrefs -FakeChannel $FakeChannel -OwnerForm $OwnerForm -FakeWorkspace $FakeWorkspace)
            }
            $attempted += $entry.Ctor.ToString()
            $instance = $null
            try { $instance = $entry.Ctor.Invoke([object[]]$values) } catch { continue }
            if ($null -ne $instance) {
                return [pscustomobject]@{ Instance = $instance; Signature = $entry.Ctor.ToString() }
            }
        }
        if ($attempted.Count -eq 0) { $attempted = @('no constructor with mappable parameters') }
        throw ('Assertion failed: no usable constructor for ' + $TargetType.FullName + ' with fake values; tried: ' + ($attempted -join ' | '))
    }

    function Test-SentinelSurfaces {
        # No surface except a masked password box may carry raw sentinel
        # key text; also counts every password box for the nothing-prefilled
        # fallback branch.
        param([object]$Root, [string[]]$Tokens, [string]$Label)
        $maskedKeyInputs = 0
        $passwordBoxes = 0
        $scanned = 0
        $rootText = [string]$Root.Text
        foreach ($token in $Tokens) {
            Assert-Condition ($rootText.IndexOf($token, [System.StringComparison]::Ordinal) -lt 0) ($Label + ': the root caption carries raw sentinel key text.')
        }
        $queue = New-Object System.Collections.Queue
        $queue.Enqueue($Root)
        while ($queue.Count -gt 0) {
            $parent = [object]$queue.Dequeue()
            foreach ($child in $parent.Controls) {
                $scanned++
                $queue.Enqueue($child)
                $text = [string]$child.Text
                $hit = $false
                foreach ($token in $Tokens) {
                    if ($text.IndexOf($token, [System.StringComparison]::Ordinal) -ge 0) { $hit = $true; break }
                }
                if ($child -is [System.Windows.Forms.TextBox]) {
                    if ($child.UseSystemPasswordChar -or ($child.PasswordChar -ne [char]0)) { $passwordBoxes++ }
                }
                if (-not $hit) { continue }
                if ($child -is [System.Windows.Forms.TextBoxBase]) {
                    $masked = $false
                    if (($child -is [System.Windows.Forms.TextBox]) -or ($child -is [System.Windows.Forms.MaskedTextBox])) {
                        $masked = $child.UseSystemPasswordChar -or ($child.PasswordChar -ne [char]0)
                    }
                    Assert-Condition $masked ($Label + ': ' + $child.GetType().Name + ' holds the raw sentinel key without password masking.')
                    $maskedKeyInputs++
                } else {
                    throw ('Assertion failed: ' + $Label + ': ' + $child.GetType().Name + ' shows raw sentinel key text on an unmasked surface.')
                }
            }
        }
        return [pscustomobject]@{ Scanned = $scanned; MaskedKeyInputs = $maskedKeyInputs; PasswordBoxes = $passwordBoxes }
    }

    function Get-ProgramField {
        param([Type]$ProgramType, [string]$Name)
        $flags = [Reflection.BindingFlags]'Instance,NonPublic'
        $field = $ProgramType.GetField($Name, $flags)
        Assert-Condition ($null -ne $field) ("Program field '" + $Name + "' was not found.")
        return $field
    }

    function Get-ModifierValue {
        # Enum members are public static literal fields even when the enum
        # type itself is private, so resolve flags by name instead of
        # hard-coding bits.
        param([Type]$EnumType, [string]$Name)
        $field = $EnumType.GetField($Name, [Reflection.BindingFlags]'Static,Public')
        Assert-Condition ($null -ne $field) ("Modifiers member '" + $Name + "' was not found on " + $EnumType.FullName + ".")
        return $field.GetValue($null)
    }

    # ---- fake configuration constants (all in memory, never real) -------

    $sentinels = @{
        MAIN   = 'sk-SETTINGSRENDER-MAIN-4d21a9c7e80b'
        BACKUP = 'sk-SETTINGSRENDER-BACKUP-8f53b2d14c96'
        EDITOR = 'sk-SETTINGSRENDER-EDITOR-27c9f0a3d5e1'
        SLOT4  = 'sk-SETTINGSRENDER-SLOT4-9a6e8c2f7b40'
        SLOT5  = 'sk-SETTINGSRENDER-SLOT5-5d1b47e0c8a2'
    }
    $providerBySlot = @{
        MAIN   = 'siliconflow'
        BACKUP = 'deepseek'
        EDITOR = 'groq'
        SLOT4  = 'openai'
        SLOT5  = 'custom'
    }
    $leakTokens = @($sentinels['MAIN'], $sentinels['BACKUP'], $sentinels['EDITOR'],
        $sentinels['SLOT4'], $sentinels['SLOT5'], 'sk-SETTINGSRENDER')
    $fakeWorkspace = 'C:\settings-render-fake-workspace'
    $fakeBaseUrl = 'https://settings-render.example.invalid/v1'
    $fakeModel = 'settings-render-model'

    # ---- state -----------------------------------------------------------

    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $exitCode = 1
    $dialog = $null
    $disposeFailures = @()
    $storePaths = @()
    $storeBefore = @{}
    $diagQueuedField = $null
    $controlCount = 0
    $interactiveCount = 0
    $distinct = 0
    $pngPath = $null
    $pngItem = $null
    $allTypes = $null
    $prefsType = $null
    $dialogType = $null
    $settingsType = $null
    $programType = $null
    $prefs = $null
    $channelType = $null
    $mainChannel = $null

    try {
        # ---- 0. host environment ------------------------------------------

        $apartment = [System.Threading.Thread]::CurrentThread.GetApartmentState()
        Assert-Condition ($apartment -eq [System.Threading.ApartmentState]::STA) 'the check must run on an STA thread.'
        Assert-Condition ([Environment]::Is64BitProcess) 'run this check from 64-bit Windows PowerShell to load the x64 assembly.'
        Assert-Condition ($PSVersionTable.PSEdition -eq 'Desktop') 'run this check under Windows PowerShell (powershell.exe); PowerShell 7 cannot load the .NET Framework assembly.'
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        # visual styles must be on before the first control is created
        [System.Windows.Forms.Application]::EnableVisualStyles()
        Assert-Condition (Test-Path -LiteralPath $ExePath -PathType Leaf) ('Executable not found: ' + $ExePath)
        Write-Pass 'Host: 64-bit Windows PowerShell (Desktop edition) on an STA thread; no shell or child process.'

        # ---- 1. store snapshot (content is never read, never written) -----

        $roamingDir = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'inkvoice'
        $localDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'inkvoice'
        $storePaths = @(
            (Join-Path $roamingDir 'settings.bin'),
            (Join-Path $roamingDir 'settings.v3.bin'),
            (Join-Path $localDir 'hotkey.txt'),
            (Join-Path $localDir 'diag.log')
        )
        foreach ($storePath in $storePaths) { $storeBefore[$storePath] = (Get-StoreState $storePath) }

        # ---- 2. reflection load (Main is never invoked) -------------------

        $assembly = [Reflection.Assembly]::LoadFrom($ExePath)
        # Test either palette without invoking the property setter that saves it.
        if ($env:INKVOICE_TEST_THEME -in @('light', 'dark')) {
            $themeField = $assembly.GetType('Visuals', $true).GetField('dark', 'Static,NonPublic')
            $themeField.SetValue($null, ($env:INKVOICE_TEST_THEME -eq 'dark'))
        }
        Assert-Condition ($null -ne $assembly) 'Assembly.LoadFrom returned null.'
        $entryPoint = $assembly.EntryPoint
        Assert-Condition ($null -ne $entryPoint) 'Assembly has no managed entry point.'
        Assert-Condition ($entryPoint.IsStatic) 'The managed entry point must be static.'
        Assert-Condition ($entryPoint.Name -eq 'Main') ("Expected managed entry 'Main', got '" + $entryPoint.Name + "'.")
        $entryOwner = '<global>'
        if ($null -ne $entryPoint.DeclaringType) { $entryOwner = $entryPoint.DeclaringType.FullName }
        Write-Pass ('Entry point ' + $entryOwner + '.Main verified and never invoked (reflection only).')

        # ---- 3. locate the dialog / prefs / settings / program types ------

        try { $allTypes = @($assembly.GetTypes()) }
        catch [System.Reflection.ReflectionTypeLoadException] {
            $allTypes = @($_.Exception.Types | Where-Object { $null -ne $_ })
        }
        Assert-Condition ($allTypes.Count -gt 0) 'The assembly exposes no types.'

        $prefsType = Find-TypeByName -AllTypes $allTypes -TypeName 'Prefs'
        Assert-Condition ($null -ne $prefsType) "Type 'Prefs' was not found in the assembly."
        $dialogType = Find-TypeByName -AllTypes $allTypes -TypeName 'UniversalDialog'
        Assert-Condition ($null -ne $dialogType) "Type 'UniversalDialog' was not found in the built assembly; rebuild dist so it includes the dialog sources."
        $settingsType = Find-TypeByName -AllTypes $allTypes -TypeName 'Settings'
        Assert-Condition ($null -ne $settingsType) "Type 'Settings' was not found in the assembly."
        $programType = Find-TypeByName -AllTypes $allTypes -TypeName 'Program'
        Assert-Condition ($null -ne $programType) "Type 'Program' was not found in the assembly."
        Assert-Condition ($dialogType.IsSubclassOf([System.Windows.Forms.Form])) 'UniversalDialog must derive from System.Windows.Forms.Form (Settings.Edit shows it with ShowDialog).'
        Write-Pass 'Types located: Prefs, UniversalDialog (Form), Settings, Program.'

        # ---- 4. fake Prefs with sentinel keys (all in memory) -------------

        $publicInstance = [Reflection.BindingFlags]'Instance,Public'
        $channelMembers = @()
        foreach ($field in @($prefsType.GetFields($publicInstance))) {
            if ($field.FieldType.IsClass -and $field.FieldType.Name -eq 'Channel') {
                $channelMembers += [pscustomobject]@{ Name = $field.Name; Type = $field.FieldType }
            }
        }
        foreach ($prop in @($prefsType.GetProperties($publicInstance))) {
            if ($prop.PropertyType.IsClass -and $prop.PropertyType.Name -eq 'Channel' -and $prop.CanWrite -and $prop.GetIndexParameters().Length -eq 0) {
                $channelMembers += [pscustomobject]@{ Name = $prop.Name; Type = $prop.PropertyType }
            }
        }

        $prefs = New-EmptyInstance $prefsType
        $planted = @()
        $mainChannel = $null
        $channelType = $null
        $extraSlots = @('SLOT4', 'SLOT5')
        $extraIndex = 0
        if ($channelMembers.Count -gt 0) {
            $channelType = $channelMembers[0].Type
            foreach ($member in $channelMembers) {
                $lower = $member.Name.ToLowerInvariant()
                $slot = $null
                if ($lower.Contains('main') -or $lower.Contains('primary')) { $slot = 'MAIN' }
                elseif ($lower.Contains('backup')) { $slot = 'BACKUP' }
                elseif ($lower.Contains('editor') -or $lower.Contains('correct')) { $slot = 'EDITOR' }
                else { $slot = $extraSlots[$extraIndex % 2]; $extraIndex++ }
                $channel = New-EmptyInstance $channelType
                Set-PublicMember $channel 'Id' $providerBySlot[$slot] | Out-Null
                Set-PublicMember $channel 'Key' $sentinels[$slot] | Out-Null
                Set-PublicMember $channel 'BaseUrl' $fakeBaseUrl | Out-Null
                Set-PublicMember $channel 'Model' $fakeModel | Out-Null
                Set-PublicMember $prefs $member.Name $channel | Out-Null
                if ($slot -eq 'MAIN') { $mainChannel = $channel }
                if ($null -eq $mainChannel) { $mainChannel = $channel }
                $planted += ($member.Name + '=' + $providerBySlot[$slot])
            }
        } else {
            # legacy shape: key strings directly on Prefs (v1 Sf/Ds/Bl style)
            $keySlots = @('MAIN', 'BACKUP', 'EDITOR')
            $keyIndex = 0
            foreach ($field in @($prefsType.GetFields($publicInstance))) {
                if ($field.FieldType -ne [string]) { continue }
                $lower = $field.Name.ToLowerInvariant()
                if ($lower.Contains('key') -or $lower -eq 'sf' -or $lower -eq 'ds' -or $lower -eq 'bl') {
                    $slot = $keySlots[$keyIndex % 3]
                    $keyIndex++
                    Set-PublicMember $prefs $field.Name $sentinels[$slot] | Out-Null
                    $planted += ($field.Name + '=' + $slot)
                }
            }
            foreach ($prop in @($prefsType.GetProperties($publicInstance))) {
                if ($prop.PropertyType -ne [string] -or -not $prop.CanWrite -or $prop.GetIndexParameters().Length -ne 0) { continue }
                $lower = $prop.Name.ToLowerInvariant()
                if ($lower.Contains('key') -or $lower -eq 'sf' -or $lower -eq 'ds' -or $lower -eq 'bl') {
                    $slot = $keySlots[$keyIndex % 3]
                    $keyIndex++
                    Set-PublicMember $prefs $prop.Name $sentinels[$slot] | Out-Null
                    $planted += ($prop.Name + '=' + $slot)
                }
            }
        }
        # booleans off (Live/Polish and friends), workspace path faked
        foreach ($field in @($prefsType.GetFields($publicInstance))) {
            if ($field.FieldType -eq [bool]) { Set-PublicMember $prefs $field.Name $false | Out-Null }
            if ($field.FieldType -eq [string] -and $field.Name.ToLowerInvariant().Contains('workspace')) { Set-PublicMember $prefs $field.Name $fakeWorkspace | Out-Null }
        }
        foreach ($prop in @($prefsType.GetProperties($publicInstance))) {
            if ($prop.CanWrite -and $prop.GetIndexParameters().Length -eq 0) {
                if ($prop.PropertyType -eq [bool]) { Set-PublicMember $prefs $prop.Name $false | Out-Null }
                if ($prop.PropertyType -eq [string] -and $prop.Name.ToLowerInvariant().Contains('workspace')) { Set-PublicMember $prefs $prop.Name $fakeWorkspace | Out-Null }
            }
        }
        Assert-Condition ($planted.Count -ge 1) 'the fake Prefs could not be planted with a sentinel key (no Channel member and no legacy key member found on Prefs).'
        Write-Pass ('Fake configuration planted: ' + ($planted -join ', ') + ' (sentinel keys, .invalid base URL, all in memory).')

        # ---- 5. pre-seed Settings.Current so no real config can load ------

        $seeded = Set-StaticMember $settingsType 'Current' $prefs
        Assert-Condition $seeded 'Settings.Current could not be pre-seeded with the fake Prefs.'
        Write-Pass 'Settings.Current pre-seeded with the fake Prefs (real configuration is never loaded).'

        # ---- 6. construct UniversalDialog(Prefs) --------------------------

        $ctorFlags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
        $dialogCtors = @($dialogType.GetConstructors($ctorFlags))
        Assert-Condition ($dialogCtors.Count -gt 0) 'UniversalDialog has no instance constructor.'
        $prefCtors = @($dialogCtors | Where-Object {
            $parameters = @($_.GetParameters())
            ($parameters.Count -eq 1) -and ($parameters[0].ParameterType -eq $prefsType)
        })
        if ($prefCtors.Count -ge 1) {
            $dialog = $prefCtors[0].Invoke([object[]]@($prefs))
        } else {
            # fallback: best mappable constructor with fake values
            $built = New-InstanceWithFakes -TargetType $dialogType -PrefsType $prefsType -ChannelType $channelType -FakePrefs $prefs -FakeChannel $mainChannel -OwnerForm $null -FakeWorkspace $fakeWorkspace
            $dialog = $built.Instance
        }
        Assert-Condition ($null -ne $dialog) 'UniversalDialog(Prefs) construction returned null.'
        $generalSettingsName = -join @([char]0x901A, [char]0x7528, [char]0x8BBE, [char]0x7F6E)
        Assert-Condition (([string]$dialog.Text).IndexOf($generalSettingsName, [System.StringComparison]::Ordinal) -ge 0) ('the dialog caption is not the general settings window: "' + [string]$dialog.Text + '".')
        Assert-Condition (-not $dialog.Visible) 'the dialog must not be visible before the off-screen parking.'
        Write-Pass ('UniversalDialog constructed from the fake Prefs; caption names the general settings window.')

        # ---- 7. off-screen parking + show (tests\Picker.cs recipe) ------
        # The window is shown but parked far outside every monitor, so it
        # never appears on the user's desktop.

        $parkX = -32000
        $parkY = -32000
        $dialog.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
        $dialog.Location = [System.Drawing.Point]::new($parkX, $parkY)
        $dialog.Show()
        for ($settle = 0; $settle -lt 6; $settle++) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 40
        }
        Assert-Condition $dialog.Visible 'the general settings dialog must stay shown at the off-screen parking spot.'
        Assert-Condition $dialog.ShowInTaskbar 'Settings must remain accessible from the taskbar.'
        $iconStream = $assembly.GetManifestResourceStream('InkVoice.ico')
        Assert-Condition ($null -ne $iconStream) 'The managed icon must be present even when the executable runs from a network share.'
        $appIcon = [System.Drawing.Icon]::new($iconStream, [System.Windows.Forms.SystemInformation]::IconSize)
        $expectedIcon = $actualIcon = $null
        try {
            $expectedIcon = $appIcon.ToBitmap()
            $actualIcon = $dialog.Icon.ToBitmap()
            Assert-Condition ($expectedIcon.Size -eq $actualIcon.Size) 'Settings icon dimensions differ from the executable.'
            for ($ix = 0; $ix -lt $expectedIcon.Width; $ix++) {
                for ($iy = 0; $iy -lt $expectedIcon.Height; $iy++) {
                    if ($actualIcon.GetPixel($ix,$iy).ToArgb() -ne $expectedIcon.GetPixel($ix,$iy).ToArgb()) {
                        throw 'Settings icon differs from the executable.'
                    }
                }
            }
            # Ask the window for ICON_SMALL and ICON_BIG just as the shell does.
            $proc = $dialogType.GetMethod('WndProc', [Reflection.BindingFlags]'Instance,NonPublic')
            foreach ($size in 0,1) {
                $msg = [System.Windows.Forms.Message]::Create($dialog.Handle, 0x7f, [IntPtr]$size, [IntPtr]::Zero)
                $argsIcon = [object[]]@($msg)
                $null = $proc.Invoke($dialog, $argsIcon)
                Assert-Condition ($argsIcon[0].Result -ne [IntPtr]::Zero) "Missing native WM_GETICON response: $size."
                if ($size -eq 1) {
                    Assert-Condition ($argsIcon[0].Result -eq $dialog.Icon.Handle) 'Native taskbar icon differs from the settings icon.'
                }
            }
            Write-Pass 'Taskbar window provides both native icons and matches the embedded icon.'
        } finally {
            if ($actualIcon) { $actualIcon.Dispose() }
            if ($expectedIcon) { $expectedIcon.Dispose() }
            if ($appIcon) { $appIcon.Dispose() }
            $iconStream.Dispose()
        }
        Assert-Condition ([int]$dialog.Location.X -le -30000) 'the dialog did not keep the off-screen parking X coordinate.'
        $bounds = $dialog.Bounds
        $monitors = @([System.Windows.Forms.Screen]::AllScreens)
        foreach ($screen in $monitors) {
            Assert-Condition (-not $bounds.IntersectsWith($screen.Bounds)) ('the dialog bounds intersect monitor ' + $screen.Bounds.ToString() + '; the window must never appear on the desktop.')
        }
        Write-Pass ('Dialog shown off-screen at (' + $parkX + ',' + $parkY + '), bounds ' + [int]$bounds.Width + 'x' + [int]$bounds.Height + ' px; intersects none of ' + $monitors.Count + ' monitor(s).')

        # ---- 8. control tree census --------------------------------------

        $walk = New-Object System.Collections.Queue
        $walk.Enqueue($dialog)
        while ($walk.Count -gt 0) {
            $node = [object]$walk.Dequeue()
            foreach ($child in $node.Controls) {
                $controlCount++
                $walk.Enqueue($child)
                if (($child -is [System.Windows.Forms.ButtonBase]) -or ($child -is [System.Windows.Forms.TextBoxBase]) -or ($child -is [System.Windows.Forms.ComboBox]) -or ($child -is [System.Windows.Forms.ListBox])) {
                    $interactiveCount++
                }
            }
        }
        Assert-Condition ($controlCount -gt 0) 'the dialog control tree is empty.'
        Write-Pass ('Control tree: ' + $controlCount + ' controls, ' + $interactiveCount + ' interactive.')

        # ---- 9. off-screen render to a PNG in TEMP -----------------------
        # DrawToBitmap paints through WM_PRINT into the bitmap; no pixel is
        # ever copied from the desktop.

        $pngPath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(),
            'inkvoice-general-settings-' + [System.Guid]::NewGuid().ToString('N') + '.png')
        $bmp = [System.Drawing.Bitmap]::new([int]$dialog.Width, [int]$dialog.Height)
        try {
            $target = [System.Drawing.Rectangle]::new(0, 0, [int]$dialog.Width, [int]$dialog.Height)
            $dialog.DrawToBitmap($bmp, $target)
            $bmp.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally { $bmp.Dispose() }
        Assert-Condition (Test-Path -LiteralPath $pngPath -PathType Leaf) 'the PNG was not written to TEMP.'
        $pngItem = Get-Item -LiteralPath $pngPath
        Assert-Condition ($pngItem.Length -ge 2048) ('the PNG is suspiciously small: ' + $pngItem.Length + ' bytes.')
        $readStream = [System.IO.File]::OpenRead($pngPath)
        try {
            $magic = [byte[]]::new(8)
            $filled = 0
            while ($filled -lt 8) {
                $read = $readStream.Read($magic, $filled, 8 - $filled)
                if ($read -le 0) { break }
                $filled += $read
            }
        }
        finally { $readStream.Dispose() }
        Assert-Condition (($filled -eq 8) -and ($magic[0] -eq 0x89) -and ($magic[1] -eq 0x50) -and ($magic[2] -eq 0x4E) -and ($magic[3] -eq 0x47) -and ($magic[4] -eq 0x0D) -and ($magic[5] -eq 0x0A) -and ($magic[6] -eq 0x1A) -and ($magic[7] -eq 0x0A)) 'the file does not start with the PNG signature.'
        $loaded = [System.Drawing.Bitmap]::new($pngPath)
        try {
            Assert-Condition (($loaded.Width -eq [int]$dialog.Width) -and ($loaded.Height -eq [int]$dialog.Height)) ('PNG dimensions ' + $loaded.Width + 'x' + $loaded.Height + ' do not match the dialog ' + [int]$dialog.Width + 'x' + [int]$dialog.Height + '.')
            $seen = [System.Collections.Generic.HashSet[int]]::new()
            $stepX = [Math]::Max(1, [int][Math]::Ceiling($loaded.Width / 140.0))
            $stepY = [Math]::Max(1, [int][Math]::Ceiling($loaded.Height / 140.0))
            for ($y = 0; $y -lt $loaded.Height; $y += $stepY) {
                for ($x = 0; $x -lt $loaded.Width; $x += $stepX) {
                    [void]$seen.Add($loaded.GetPixel($x, $y).ToArgb())
                }
            }
            $distinct = $seen.Count
            Assert-Condition ($distinct -ge 8) ('the off-screen render looks blank: only ' + $distinct + ' distinct sampled colors.')
        }
        finally { $loaded.Dispose() }
        Write-Pass ('Off-screen render: ' + $pngPath + ' (' + $pngItem.Length + ' bytes, ' + [int]$dialog.Width + 'x' + [int]$dialog.Height + ' px, ' + $distinct + ' distinct sampled colors; WM_PRINT paint, no desktop capture).')

        # ---- 10. sentinel masking scan -----------------------------------

        $mask = Test-SentinelSurfaces -Root $dialog -Tokens $leakTokens -Label 'UniversalDialog'
        if ($mask.MaskedKeyInputs -ge 1) {
            Write-Pass ('Key masking: ' + $mask.MaskedKeyInputs + ' password-box input(s) hold the sentinel key; no other surface shows it (' + $mask.Scanned + ' controls scanned).')
        } else {
            Assert-Condition ($mask.PasswordBoxes -ge 1) 'the dialog exposes no masked key input (expected at least one password box).'
            Write-Pass ('Key masking: nothing prefilled; ' + $mask.PasswordBoxes + ' password-box input(s) present, no raw sentinel key text on any surface (' + $mask.Scanned + ' controls scanned).')
        }

        # ---- 11. Program key plumbing (fresh instance per case) ----------

        $instanceNonPublic = [Reflection.BindingFlags]'Instance,NonPublic'
        $staticNonPublic = [Reflection.BindingFlags]'Static,NonPublic'

        # Resolve the target without activating it or entering a modal message loop.
        $activeDialog = $assembly.GetType('Settings', $true).GetProperty('ActiveDialog')
        $resolveModal = $programType.GetMethod('GetActiveModal', $instanceNonPublic)
        $trayOwner = [Activator]::CreateInstance($programType, $true)
        $child = [System.Windows.Forms.Form]::new()
        try {
            $activeDialog.SetValue($null, $dialog, $null)
            $child.StartPosition = 'Manual'
            $child.Location = $dialog.Location
            $child.Show($dialog)
            Assert-Condition ($resolveModal.Invoke($trayOwner, $null) -eq $child) 'Tray did not resolve the visible child.'
            $child.Close()
            Assert-Condition ($resolveModal.Invoke($trayOwner, $null) -eq $dialog) 'Tray did not resolve the settings window.'
            Write-Pass 'Tray target follows the visible child, then returns to settings.'
        } finally {
            $child.Dispose()
            $activeDialog.SetValue($null, $null, $null)
        }

        $onKeyDownMethods = @($programType.GetMethods($instanceNonPublic) | Where-Object { $_.Name -eq 'OnKeyDown' })
        Assert-Condition ($onKeyDownMethods.Count -eq 1) ('Expected exactly one Program.OnKeyDown, found ' + $onKeyDownMethods.Count + '.')
        $onKeyDown = $onKeyDownMethods[0]
        $downParams = @($onKeyDown.GetParameters())
        Assert-Condition ((-not $onKeyDown.IsStatic) -and ($downParams.Count -eq 4) -and ($downParams[0].ParameterType -eq [uint32]) -and ($downParams[1].ParameterType -eq [int]) -and ($downParams[2].ParameterType -eq [IntPtr])) 'Unexpected Program.OnKeyDown signature (expected uint vk, int tick, IntPtr targetWnd, Modifiers modifiers).'
        $modifiersType = $downParams[3].ParameterType
        Assert-Condition ($modifiersType.IsEnum -and ($modifiersType.Name -eq 'Modifiers') -and ($modifiersType.DeclaringType -eq $programType)) ('Unexpected OnKeyDown modifiers parameter: ' + $modifiersType.FullName + '.')

        $onKeyUpMethods = @($programType.GetMethods($instanceNonPublic) | Where-Object { $_.Name -eq 'OnKeyUp' })
        Assert-Condition ($onKeyUpMethods.Count -eq 1) ('Expected exactly one Program.OnKeyUp, found ' + $onKeyUpMethods.Count + '.')
        $onKeyUp = $onKeyUpMethods[0]
        $upParams = @($onKeyUp.GetParameters())
        Assert-Condition ((-not $onKeyUp.IsStatic) -and ($upParams.Count -eq 2) -and ($upParams[0].ParameterType -eq [uint32]) -and ($upParams[1].ParameterType -eq [int])) 'Unexpected Program.OnKeyUp signature (expected uint vk, int tick).'

        $modsMatchMethods = @($programType.GetMethods($instanceNonPublic) | Where-Object { $_.Name -eq 'ModsMatch' })
        Assert-Condition ($modsMatchMethods.Count -eq 1) ('Expected exactly one Program.ModsMatch, found ' + $modsMatchMethods.Count + '.')
        $modsMatch = $modsMatchMethods[0]
        $matchParams = @($modsMatch.GetParameters())
        Assert-Condition ((-not $modsMatch.IsStatic) -and ($matchParams.Count -eq 1) -and ($matchParams[0].ParameterType -eq $modifiersType) -and ($modsMatch.ReturnType -eq [bool])) 'Unexpected Program.ModsMatch signature (expected Modifiers -> bool).'

        # the live hook reports the pressed key's own family bit (check-hotkey
        # precedent), so each solo press is simulated with its own bit set.
        $modsLCtrl = Get-ModifierValue -EnumType $modifiersType -Name 'LCtrl'
        $modsRCtrl = Get-ModifierValue -EnumType $modifiersType -Name 'RCtrl'

        $programFields = @{}
        foreach ($name in @('_hot', '_holding', '_active', '_settingsOpen', '_statsOpen', '_capturing', '_session', '_pending', '_mic', '_hook', '_sessionId')) {
            $programFields[$name] = Get-ProgramField -ProgramType $programType -Name $name
        }
        $diagQueuedField = $programType.GetField('_diagQueued', $staticNonPublic)
        Assert-Condition ($null -ne $diagQueuedField) "Program field '_diagQueued' was not found."

        $hotkeyType = $programFields['_hot'].FieldType
        Assert-Condition ($hotkeyType.Name -eq 'Hotkey') ('The _hot field type is ' + $hotkeyType.FullName + ', expected the private Hotkey struct.')
        $hotVkField = $hotkeyType.GetField('Vk', [Reflection.BindingFlags]'Instance,Public')
        $hotCtrlField = $hotkeyType.GetField('Ctrl', [Reflection.BindingFlags]'Instance,Public')
        $hotAltField = $hotkeyType.GetField('Alt', [Reflection.BindingFlags]'Instance,Public')
        $hotShiftField = $hotkeyType.GetField('Shift', [Reflection.BindingFlags]'Instance,Public')
        Assert-Condition ($null -ne $hotVkField -and $null -ne $hotCtrlField -and $null -ne $hotAltField -and $null -ne $hotShiftField) 'Hotkey fields (Vk/Ctrl/Alt/Shift) were not found.'

        # Silence the app's own diagnostic flood guard for the synthetic
        # presses: above 32 queued entries Diag() drops entries without
        # writing, so the rejection diagnostics never reach diag.log.
        $diagQueuedField.SetValue($null, 4096)

        function Invoke-RejectionCycle {
            # One push-key press/release against a fresh Program instance
            # with settings open: must be rejected, must not activate a
            # session, must not record.
            param([object]$Instance, [uint32]$Vk, [object]$SelfMods, [string]$Label,
                [Reflection.MethodInfo]$Down, [Reflection.MethodInfo]$Up,
                [Reflection.MethodInfo]$Match, [hashtable]$Fields)
            # idle preconditions: everything except the settings gate must
            # allow a start, so the settings gate is the only possible
            # rejection once ModsMatch is pre-verified below.
            Assert-Condition (-not [bool]$Fields['_capturing'].GetValue($Instance)) ($Label + ': precondition _capturing must be false.')
            Assert-Condition (-not [bool]$Fields['_holding'].GetValue($Instance)) ($Label + ': precondition _holding must be false.')
            Assert-Condition (-not [bool]$Fields['_active'].GetValue($Instance)) ($Label + ': precondition _active must be false.')
            Assert-Condition (-not [bool]$Fields['_settingsOpen'].GetValue($Instance)) ($Label + ': precondition _settingsOpen must be false.')
            Assert-Condition (-not [bool]$Fields['_statsOpen'].GetValue($Instance)) ($Label + ': precondition _statsOpen must be false.')
            Assert-Condition ($null -eq $Fields['_session'].GetValue($Instance)) ($Label + ': precondition _session must be null.')
            Assert-Condition ($null -eq $Fields['_pending'].GetValue($Instance)) ($Label + ': precondition _pending must be null.')
            Assert-Condition (([long]($Fields['_sessionId'].GetValue($Instance))) -eq 0) ($Label + ': precondition _sessionId must be 0.')
            Assert-Condition ($null -eq $Fields['_mic'].GetValue($Instance)) ($Label + ': precondition _mic must be null.')
            Assert-Condition ($null -eq $Fields['_hook'].GetValue($Instance)) ($Label + ': precondition _hook must be null.')
            # modifiers pre-check: ModsMatch masks the hotkey's own key bit,
            # so the solo press must be accepted - the settings gate is then
            # the ONLY rejection that can fire.
            Assert-Condition ([bool]($Match.Invoke($Instance, [object[]]@($SelfMods)))) ($Label + ': ModsMatch must accept the solo press; the settings gate must be the only possible rejection.')
            # the exact state EditSettings holds while Settings.Edit runs
            $Fields['_settingsOpen'].SetValue($Instance, $true)
            $tick = [Environment]::TickCount
            $Down.Invoke($Instance, [object[]]@($Vk, [int]$tick, [IntPtr]::Zero, $SelfMods))
            Assert-Condition ([bool]($Fields['_holding'].GetValue($Instance))) ($Label + ': the key-down was not tracked as held (OnKeyDown must have consumed the press).')
            Assert-Condition (-not [bool]$Fields['_active'].GetValue($Instance)) ($Label + ': key-down while settings open must NOT activate a dictation session.')
            Assert-Condition ($null -eq $Fields['_session'].GetValue($Instance)) ($Label + ': no session object may exist after the rejected key-down.')
            Assert-Condition ($null -eq $Fields['_pending'].GetValue($Instance)) ($Label + ': no pending session may exist after the rejected key-down.')
            Assert-Condition (([long]($Fields['_sessionId'].GetValue($Instance))) -eq 0) ($Label + ': no session id may be allocated after the rejected key-down (no recording can start).')
            Assert-Condition ($null -eq $Fields['_mic'].GetValue($Instance)) ($Label + ': the microphone object must stay null (no audio device can open).')
            Assert-Condition ($null -eq $Fields['_hook'].GetValue($Instance)) ($Label + ': no keyboard hook may be installed.')
            Assert-Condition ([bool]($Fields['_settingsOpen'].GetValue($Instance))) ($Label + ': the settings-open flag must survive the rejected key-down.')
            $Up.Invoke($Instance, [object[]]@($Vk, [int]($tick + 500)))
            Assert-Condition (-not [bool]$Fields['_holding'].GetValue($Instance)) ($Label + ': key-up must release the held state cleanly.')
            Assert-Condition (-not [bool]$Fields['_active'].GetValue($Instance)) ($Label + ': key-up must not activate anything.')
            Assert-Condition ($null -eq $Fields['_mic'].GetValue($Instance)) ($Label + ': the microphone must still be null after key-up.')
        }

        # ---- 12. PRIMARY regression: virtual left-Ctrl hotkey (Vk 162) --
        # Simulate a left Ctrl binding; the stored hotkey
        # config is NEVER read: a virtual Hotkey { Vk = 162, no modifiers }
        # is constructed purely in memory (reflection over a boxed copy of
        # the default) and written over the fresh instance's _hot.

        $pLeft = [Activator]::CreateInstance($programType, $true)
        Assert-Condition ($null -ne $pLeft) 'Failed to construct a fresh Program instance for the left-Ctrl case.'
        $virtualHot = $programFields['_hot'].GetValue($pLeft)
        $hotVkField.SetValue($virtualHot, [uint32]162)
        $hotCtrlField.SetValue($virtualHot, $false)
        $hotAltField.SetValue($virtualHot, $false)
        $hotShiftField.SetValue($virtualHot, $false)
        $programFields['_hot'].SetValue($pLeft, $virtualHot)
        $leftBack = $programFields['_hot'].GetValue($pLeft)
        Assert-Condition (([uint32]($hotVkField.GetValue($leftBack))) -eq 162) 'The virtual left-Ctrl hotkey (Vk 162) did not land in _hot.'
        Assert-Condition (((-not [bool]($hotCtrlField.GetValue($leftBack))) -and (-not [bool]($hotAltField.GetValue($leftBack))) -and (-not [bool]($hotShiftField.GetValue($leftBack))))) 'The virtual left-Ctrl hotkey must carry no Ctrl/Alt/Shift modifiers.'
        Invoke-RejectionCycle -Instance $pLeft -Vk 162 -SelfMods $modsLCtrl -Label 'left Ctrl (virtual in-memory Hotkey Vk 162, settings open)' -Down $onKeyDown -Up $onKeyUp -Match $modsMatch -Fields $programFields
        Write-Pass 'PRIMARY regression: left Ctrl (virtual in-memory Hotkey Vk 162, hotkey store never read) pressed with settings open: rejected before any session, microphone or hook; hold released on key-up.'

        # ---- 13. secondary regression: default Right Ctrl (Vk 163) -------

        $pRight = [Activator]::CreateInstance($programType, $true)
        Assert-Condition ($null -ne $pRight) 'Failed to construct a fresh Program instance for the right-Ctrl case.'
        $rightHot = $programFields['_hot'].GetValue($pRight)
        $defaultVk = [uint32]($hotVkField.GetValue($rightHot))
        Assert-Condition ($defaultVk -eq 163) ('A fresh Program instance must default its hotkey to Right Ctrl (0xA3), saw Vk ' + $defaultVk + '.')
        Invoke-RejectionCycle -Instance $pRight -Vk 163 -SelfMods $modsRCtrl -Label 'right Ctrl (default hotkey Vk 163, settings open)' -Down $onKeyDown -Up $onKeyUp -Match $modsMatch -Fields $programFields
        Write-Pass 'SECONDARY regression: right Ctrl (default hotkey Vk 163) pressed with settings open: rejected before any session, microphone or hook; hold released on key-up.'

        # ---- 14. summary --------------------------------------------------

        [Console]::WriteLine('[STATS] dialog ' + [int]$dialog.Width + 'x' + [int]$dialog.Height + ' px, ' + $controlCount + ' controls (' + $interactiveCount + ' interactive); PNG ' + $pngItem.Length + ' bytes, ' + $distinct + ' distinct sampled colors, path ' + $pngPath + '; key regressions 2/2 rejected with 0 sessions, 0 microphone objects, 0 hooks; elapsed ' + $clock.ElapsedMilliseconds + ' ms.')
        $exitCode = 0
    }
    catch {
        $ex = $_.Exception
        [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: ' + $ex.Message)
        if ($null -ne $ex.InnerException) {
            [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.Message)
            if ($null -ne $ex.InnerException.InnerException) {
                [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.InnerException.Message)
            }
        }
        $exitCode = 1
    }
    finally {
        # restore the diagnostic flood guard first, then destroy the dialog
        try { if ($null -ne $diagQueuedField) { $diagQueuedField.SetValue($null, 0) } } catch { }
        if ($null -ne $dialog) {
            try { $dialog.Close() } catch { }
            try { $dialog.Dispose() } catch { $disposeFailures += ('Dispose on UniversalDialog: ' + $_.Exception.Message) }
        }
    }

    if ($disposeFailures.Count -gt 0) {
        foreach ($failure in $disposeFailures) { [Console]::Error.WriteLine('DISPOSAL FAILED: ' + $failure) }
        $exitCode = 1
    }

    if ($exitCode -eq 0) {
        try {
            Assert-Condition $dialog.IsDisposed 'UniversalDialog was not disposed.'
            Write-Pass 'Dialog closed and disposed after the render.'
        } catch {
            [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: ' + $_.Exception.Message)
            $exitCode = 1
        }
    }

    try {
        $storeChanged = @()
        foreach ($storePath in $storePaths) {
            $after = Get-StoreState $storePath
            if ($after -ne $storeBefore[$storePath]) {
                $storeChanged += ($storePath + ' (' + $storeBefore[$storePath] + ' -> ' + $after + ')')
            }
        }
        Assert-Condition ($storeChanged.Count -eq 0) ('a real store changed during the check: ' + ($storeChanged -join '; '))
        if ($exitCode -eq 0) {
            Write-Pass 'Stores untouched: settings.bin / settings.v3.bin / hotkey.txt / diag.log never opened, never written (the left-Ctrl hotkey is a constructed virtual, not the stored binding).'
        }
    } catch {
        [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: ' + $_.Exception.Message)
        $exitCode = 1
    }

    if ($exitCode -eq 0) {
        [Console]::WriteLine('SETTINGS RENDER CHECK OK (off-screen show + WM_PRINT render only; no desktop capture, no network, no audio device, no shell or child process; real configuration never loaded or written).')
    }
    return $exitCode
}

# ---- entry point ----------------------------------------------------------

$scriptExe = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\InkVoice.exe'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: run this check under 64-bit Windows PowerShell (powershell.exe); PowerShell 7 cannot load the .NET Framework assembly.')
    exit 1
}
if (-not [Environment]::Is64BitProcess) {
    [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: run this check from 64-bit Windows PowerShell to load the x64 assembly.')
    exit 1
}

if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
    # MTA host: re-run the check body on a dedicated in-process STA runspace.
    # No shell and no child process is launched.
    $runspace = $null
    $engine = $null
    try {
        $definition = ${function:Invoke-SettingsRenderCheck}.ToString()
        $wrapped = 'function Invoke-SettingsRenderCheck {' + $definition + "`n}"
        $runspace = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace()
        $runspace.ApartmentState = [System.Threading.ApartmentState]::STA
        $runspace.ThreadOptions = [System.Management.Automation.Runspaces.RunspaceThreadOptions]::ReuseThread
        $runspace.Open()
        $engine = [System.Management.Automation.PowerShell]::Create()
        $engine.Runspace = $runspace
        $quotedPath = "'" + $scriptExe.Replace("'", "''") + "'"
        $null = $engine.AddScript($wrapped + "`nInvoke-SettingsRenderCheck -ExePath " + $quotedPath)
        $results = @($engine.Invoke())
        if ($engine.HadErrors) {
            foreach ($errorRecord in $engine.Streams.Error) {
                [Console]::Error.WriteLine('STA RUNSPACE ERROR: ' + $errorRecord.ToString())
            }
            exit 1
        }
        if ($results.Count -lt 1) {
            [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: the STA runspace returned no exit code.')
            exit 1
        }
        exit ([int]$results[0])
    }
    catch {
        [Console]::Error.WriteLine('SETTINGS RENDER CHECK FAILED: could not run the check on an in-process STA runspace: ' + $_.Exception.Message)
        exit 1
    }
    finally {
        if ($null -ne $engine) { $engine.Dispose() }
        if ($null -ne $runspace) { $runspace.Dispose() }
    }
}

exit (Invoke-SettingsRenderCheck -ExePath $scriptExe)
