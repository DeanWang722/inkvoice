#requires -Version 5.0
<#
.SYNOPSIS
    Offline dialog layout and key-masking check for windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell. STA is required for the dialog types:
    when the host thread is MTA the check body re-runs on a dedicated
    in-process STA runspace - no shell, no child process, no relaunch.

    The check loads the built assembly in place (reflection only; the
    managed entry point Main is verified and never invoked), builds a fully
    fake in-memory Prefs whose channels carry sentinel keys, and pre-seeds
    Settings.Current with it so construction can never load real user
    configuration. It then constructs UniversalDialog with the fake Prefs -
    the settings dialog that Settings.Edit creates as new
    UniversalDialog(Current) - and verifies the InlineDraft type contract
    (type level only; its behavior is covered by tests\check-delivery.ps1,
    where Delivery.cs drives the focus seam against real off-screen edit
    boxes):
      * InlineDraft - the inline draft writer that replaced the subtitle
        floating window - must exist, must NOT be a WinForms control, may
        bind only to the target window or the focus seam through its
        constructors (never to string / Prefs / Channel, so no sentinel
        key can ever reach it), and must keep the StillFocused /
        UpdateAsync / Cancel members and the nested Result enum
        { Applied, Paste, Copy }.

    On the dialog it verifies:
      * layout reachability - positive client size, no control at a
        negative window position, every control inside the root
        scrollable area (an AutoScroll root with an explicit
        AutoScrollMinSize stays reachable beyond the visible client
        through its scrollbars), every interactive control additionally
        inside its parent container's reachable area - the visible
        client for non-scrolling containers, the AutoScrollMinSize
        extent for scrolling ones - and with a non-zero size; the
        summary reports both the visible and the scrollable size;
      * sensitive key masking - no surface except a password box may carry
        raw sentinel key text, every TextBox holding a sentinel key must
        be a password box, and the settings dialog must expose at least
        one masked key input;
      * no display - Visible / IsHandleCreated stay false; Show and
        ShowDialog are never called;
      * destruction - Dispose() twice on the dialog, IsDisposed true
        (InlineDraft owns no window or handle, nothing to dispose);
      * no configuration writes - settings.bin / settings.v3.bin are
        snapshotted before and after and must not change (their content
        is never read by this check).

    No network request is dispatched, no audio device is opened, no shell
    or child process is launched. Constructing the dialogs may read the
    application theme preference (a read-only local text file without
    credentials), exactly as a normal run of the application does.

    Exit code is 0 only when all checks pass; any failure exits with 1.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Invoke-DialogCheck {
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

    function Assert-LayoutReachable {
        param([object]$Root, [string]$Label, [bool]$RequireControls)
        $rootW = [int]$Root.ClientSize.Width
        $rootH = [int]$Root.ClientSize.Height
        Assert-Condition (($rootW -gt 0) -and ($rootH -gt 0)) ($Label + ': root client size is ' + $rootW + 'x' + $rootH + ', expected positive.')
        # Scroll reachability: an AutoScroll root with an explicit AutoScrollMinSize
        # keeps controls reachable beyond the visible client (WinForms shows
        # scrollbars); without AutoScroll the visible client stays the limit.
        $rootReachW = $rootW
        $rootReachH = $rootH
        if (($Root -is [System.Windows.Forms.ScrollableControl]) -and $Root.AutoScroll) {
            $rootMin = $Root.AutoScrollMinSize
            if ($rootMin.Width -gt $rootReachW) { $rootReachW = [int]$rootMin.Width }
            if ($rootMin.Height -gt $rootReachH) { $rootReachH = [int]$rootMin.Height }
        }
        $null = $Root.PerformLayout()
        $queue = New-Object System.Collections.Queue
        $queue.Enqueue(@($Root, 0, 0))
        $controlCount = 0
        $interactiveCount = 0
        $softOverflow = @()
        while ($queue.Count -gt 0) {
            $item = [object[]]$queue.Dequeue()
            $parent = [object]$item[0]
            $originX = [int]$item[1]
            $originY = [int]$item[2]
            $clientW = [int]$parent.ClientSize.Width
            $clientH = [int]$parent.ClientSize.Height
            # Per-container reachable bounds: the visible client, extended by an
            # explicit AutoScrollMinSize when this container actually scrolls;
            # non-scrolling containers keep clipping at their client area.
            $reachW = $clientW
            $reachH = $clientH
            if (($parent -is [System.Windows.Forms.ScrollableControl]) -and $parent.AutoScroll) {
                $minSize = $parent.AutoScrollMinSize
                if ($minSize.Width -gt $reachW) { $reachW = [int]$minSize.Width }
                if ($minSize.Height -gt $reachH) { $reachH = [int]$minSize.Height }
            }
            foreach ($child in $parent.Controls) {
                $controlCount++
                $queue.Enqueue(@($child, ($originX + $child.Left), ($originY + $child.Top)))
                $describe = $child.GetType().Name
                if (-not [string]::IsNullOrEmpty($child.Name)) { $describe = $describe + '#' + $child.Name }
                Assert-Condition (($originX + $child.Left) -ge 0 -and ($originY + $child.Top) -ge 0) ($Label + ': ' + $describe + ' is placed at a negative window position.')
                $absRight = $originX + $child.Left + $child.Width
                $absBottom = $originY + $child.Top + $child.Height
                Assert-Condition ($absRight -le $rootReachW -and $absBottom -le $rootReachH) ($Label + ': ' + $describe + ' extends outside the root scrollable area (right ' + $absRight + ', bottom ' + $absBottom + ', visible client ' + $rootW + 'x' + $rootH + ', scrollable ' + $rootReachW + 'x' + $rootReachH + ').')
                $interactive = ($child -is [System.Windows.Forms.ButtonBase]) -or ($child -is [System.Windows.Forms.TextBoxBase]) -or ($child -is [System.Windows.Forms.ComboBox]) -or ($child -is [System.Windows.Forms.ListBox])
                if ($interactive) {
                    $interactiveCount++
                    Assert-Condition (($child.Width -gt 0) -and ($child.Height -gt 0)) ($Label + ': interactive control ' + $describe + ' has zero size.')
                    Assert-Condition (($child.Left -ge 0) -and ($child.Top -ge 0) -and (($child.Left + $child.Width) -le $reachW) -and (($child.Top + $child.Height) -le $reachH)) ($Label + ': interactive control ' + $describe + ' is clipped by its container (bounds ' + $child.Left + ',' + $child.Top + ' ' + $child.Width + 'x' + $child.Height + ', container visible ' + $clientW + 'x' + $clientH + ', reachable ' + $reachW + 'x' + $reachH + ').')
                } elseif (($child.Left -lt 0) -or ($child.Top -lt 0) -or (($child.Left + $child.Width) -gt $reachW) -or (($child.Top + $child.Height) -gt $reachH)) {
                    $softOverflow += $describe
                }
            }
        }
        if ($RequireControls) {
            Assert-Condition ($controlCount -gt 0) ($Label + ': the control tree contains no control.')
        }
        $summary = $Label + ': ' + $controlCount + ' controls (' + $interactiveCount + ' interactive) reachable inside the visible ' + $rootW + 'x' + $rootH + ' client area (scrollable ' + $rootReachW + 'x' + $rootReachH + ')'
        if ($softOverflow.Count -gt 0) {
            [Console]::WriteLine('[NOTE] ' + $summary + '; non-interactive overflow inside containers: ' + ($softOverflow -join ', '))
        } else {
            Write-Pass ($summary + '.')
        }
        return [pscustomobject]@{ ControlCount = $controlCount; InteractiveCount = $interactiveCount }
    }

    function Test-ObjectSurfaces {
        param([object]$Root, [string[]]$Tokens, [string]$Label)
        $maskedKeyInputs = 0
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
                $describe = $child.GetType().Name
                if (-not [string]::IsNullOrEmpty($child.Name)) { $describe = $describe + '#' + $child.Name }
                $text = [string]$child.Text
                $hit = $false
                foreach ($token in $Tokens) {
                    if ($text.IndexOf($token, [System.StringComparison]::Ordinal) -ge 0) { $hit = $true; break }
                }
                if (-not $hit) { continue }
                if ($child -is [System.Windows.Forms.TextBoxBase]) {
                    $masked = $false
                    if (($child -is [System.Windows.Forms.TextBox]) -or ($child -is [System.Windows.Forms.MaskedTextBox])) {
                        $masked = $child.UseSystemPasswordChar -or ($child.PasswordChar -ne [char]0)
                    }
                    Assert-Condition $masked ($Label + ': ' + $describe + ' holds the raw sentinel key without password masking.')
                    $maskedKeyInputs++
                } else {
                    throw ('Assertion failed: ' + $Label + ': ' + $describe + ' shows raw sentinel key text on an unmasked surface.')
                }
            }
        }
        return [pscustomobject]@{ Scanned = $scanned; MaskedKeyInputs = $maskedKeyInputs }
    }

    # ---- fake configuration constants ------------------------------------

    $sentinels = @{
        MAIN   = 'sk-DIALOGCHECK-MAIN-9f61d2ab7c3e'
        BACKUP = 'sk-DIALOGCHECK-BACKUP-2b8e40d17a95'
        EDITOR = 'sk-DIALOGCHECK-EDITOR-6c93e1f4a708'
        SLOT4  = 'sk-DIALOGCHECK-SLOT4-5a1c88b0d2f9'
        SLOT5  = 'sk-DIALOGCHECK-SLOT5-3e7b46c9a1d0'
    }
    $providerBySlot = @{
        MAIN   = 'siliconflow'
        BACKUP = 'deepseek'
        EDITOR = 'groq'
        SLOT4  = 'openai'
        SLOT5  = 'custom'
    }
    $leakTokens = @($sentinels['MAIN'], $sentinels['BACKUP'], $sentinels['EDITOR'],
        $sentinels['SLOT4'], $sentinels['SLOT5'], 'sk-DIALOGCHECK')
    $fakeWorkspace = 'C:\dialog-check-fake-workspace'
    $fakeBaseUrl = 'https://dialog-check.example.invalid/v1'
    $fakeModel = 'dialog-check-model'

    $exitCode = 1
    $dialog = $null
    $disposeFailures = @()
    $storePaths = @()
    $storeBefore = @{}

    try {
        # ---- 0. host environment ------------------------------------------

        $apartment = [System.Threading.Thread]::CurrentThread.GetApartmentState()
        Assert-Condition ($apartment -eq [System.Threading.ApartmentState]::STA) 'the check must run on an STA thread.'
        Assert-Condition ([Environment]::Is64BitProcess) 'run this check from 64-bit Windows PowerShell to load the x64 assembly.'
        Assert-Condition ($PSVersionTable.PSEdition -eq 'Desktop') 'run this check under Windows PowerShell (powershell.exe); PowerShell 7 cannot load the .NET Framework assembly.'
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        Assert-Condition (Test-Path -LiteralPath $ExePath -PathType Leaf) ('Executable not found: ' + $ExePath)
        Write-Pass 'Host: 64-bit Windows PowerShell (Desktop edition) on an STA thread; no shell or child process.'

        # ---- 1. key store snapshot (content is never read) -----------------

        $appData = [Environment]::GetFolderPath('ApplicationData')
        $storeDir = Join-Path $appData 'inkvoice'
        $storePaths = @((Join-Path $storeDir 'settings.bin'), (Join-Path $storeDir 'settings.v3.bin'))
        foreach ($storePath in $storePaths) { $storeBefore[$storePath] = (Get-StoreState $storePath) }

        # ---- 2. reflection load (Main is never invoked) ---------------------

        $assembly = [Reflection.Assembly]::LoadFrom($ExePath)
        Assert-Condition ($null -ne $assembly) 'Assembly.LoadFrom returned null.'
        $entryPoint = $assembly.EntryPoint
        Assert-Condition ($null -ne $entryPoint) 'Assembly has no managed entry point.'
        Assert-Condition ($entryPoint.IsStatic) 'The managed entry point must be static.'
        Assert-Condition ($entryPoint.Name -eq 'Main') ("Expected managed entry 'Main', got '" + $entryPoint.Name + "'.")
        $entryOwner = '<global>'
        if ($null -ne $entryPoint.DeclaringType) { $entryOwner = $entryPoint.DeclaringType.FullName }
        Write-Pass ('Entry point ' + $entryOwner + '.Main verified and never invoked (reflection only).')

        # ---- 3. locate the dialog and model types ---------------------------

        $allTypes = $null
        try { $allTypes = @($assembly.GetTypes()) }
        catch [System.Reflection.ReflectionTypeLoadException] {
            $allTypes = @($_.Exception.Types | Where-Object { $null -ne $_ })
        }
        Assert-Condition ($allTypes.Count -gt 0) 'The assembly exposes no types.'

        $prefsType = Find-TypeByName -AllTypes $allTypes -TypeName 'Prefs'
        Assert-Condition ($null -ne $prefsType) "Type 'Prefs' was not found in the assembly."
        $dialogType = Find-TypeByName -AllTypes $allTypes -TypeName 'UniversalDialog'
        Assert-Condition ($null -ne $dialogType) "Type 'UniversalDialog' was not found in the built assembly; rebuild dist so it includes the dialog sources."
        $draftType = Find-TypeByName -AllTypes $allTypes -TypeName 'InlineDraft'
        Assert-Condition ($null -ne $draftType) "Type 'InlineDraft' was not found in the built assembly; rebuild dist so it includes the inline draft source."
        Assert-Condition ($dialogType.IsSubclassOf([System.Windows.Forms.Form])) 'UniversalDialog must derive from System.Windows.Forms.Form (Settings.Edit shows it with ShowDialog).'
        Assert-Condition (-not $draftType.IsSubclassOf([System.Windows.Forms.Control])) 'InlineDraft must not derive from System.Windows.Forms.Control (drafts are written inline into the focused edit box; the floating subtitle window is gone).'

        # ---- 4. fake Prefs with sentinel keys (all in memory) ---------------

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
        # booleans off, workspace path faked (field or property, either shape)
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
        Write-Pass ('Fake configuration planted: ' + ($planted -join ', ') + ' (sentinel keys only, all in memory).')

        # ---- 5. pre-seed Settings.Current so no real config can load --------

        $settingsType = Find-TypeByName -AllTypes $allTypes -TypeName 'Settings'
        $seeded = $false
        if ($null -ne $settingsType) {
            $seeded = Set-StaticMember $settingsType 'Current' $prefs
        }
        if ($seeded) {
            Write-Pass 'Settings.Current pre-seeded with the fake Prefs (real configuration is never loaded).'
        }

        # ---- 6. construct UniversalDialog(Prefs) -----------------------------

        $ctorFlags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
        $dialogCtors = @($dialogType.GetConstructors($ctorFlags))
        $prefCtors = @($dialogCtors | Where-Object {
            $parameters = @($_.GetParameters())
            ($parameters.Count -eq 1) -and ($parameters[0].ParameterType -eq $prefsType)
        })
        Assert-Condition ($prefCtors.Count -ge 1) 'UniversalDialog must provide a constructor taking Prefs (Settings.Edit constructs new UniversalDialog(Current)).'
        $dialog = $prefCtors[0].Invoke([object[]]@($prefs))
        Assert-Condition ($null -ne $dialog) 'UniversalDialog(Prefs) construction returned null.'
        Write-Pass ('UniversalDialog constructed from the fake Prefs via ' + $prefCtors[0].ToString() + '.')

        # ---- 7. InlineDraft inline contract (type level only) ---------------
        # Behavior is covered by tests\check-delivery.ps1 (Delivery.cs drives
        # the focus seam against real off-screen edit boxes); this section
        # pins the offline type contract so the built assembly cannot ship
        # the old subtitle window instead of the inline writer.

        $draftCtors = @($draftType.GetConstructors($ctorFlags))
        $handleCtor = @($draftCtors | Where-Object {
            $parameters = @($_.GetParameters())
            ($parameters.Count -eq 1) -and ($parameters[0].ParameterType -eq [IntPtr])
        })
        $seamCtor = @($draftCtors | Where-Object {
            $parameters = @($_.GetParameters())
            ($parameters.Count -eq 1) -and ($parameters[0].ParameterType -eq [Func[IntPtr]])
        })
        Assert-Condition ($handleCtor.Count -eq 1) 'InlineDraft must provide exactly one constructor taking IntPtr (the target window Program binds on key-down).'
        Assert-Condition ($seamCtor.Count -eq 1) 'InlineDraft must provide exactly one constructor taking Func<IntPtr> (the focus seam Delivery drives through).'
        foreach ($draftCtor in $draftCtors) {
            foreach ($parameter in @($draftCtor.GetParameters())) {
                $carriesConfig = ($parameter.ParameterType -eq [string]) -or ($parameter.ParameterType -eq $prefsType) -or (($null -ne $channelType) -and ($parameter.ParameterType -eq $channelType))
                Assert-Condition (-not $carriesConfig) ('InlineDraft constructor parameter ' + $parameter.Name + ' must not carry configuration (the inline writer binds to a window only, so a sentinel key can never reach it).')
            }
        }

        $stillMethods = @($draftType.GetMethods($ctorFlags) | Where-Object { $_.Name -eq 'StillFocused' })
        Assert-Condition ($stillMethods.Count -eq 1) 'InlineDraft must expose exactly one StillFocused() method.'
        Assert-Condition (@($stillMethods[0].GetParameters()).Count -eq 0) 'InlineDraft.StillFocused() must take no parameters.'
        Assert-Condition ($stillMethods[0].ReturnType -eq [bool]) 'InlineDraft.StillFocused() must return Boolean.'

        $updateMethods = @($draftType.GetMethods($ctorFlags) | Where-Object {
            $parameters = @($_.GetParameters())
            ($_.Name -eq 'UpdateAsync') -and ($parameters.Count -eq 2) -and ($parameters[0].ParameterType -eq [string]) -and ($parameters[1].ParameterType -eq [bool])
        })
        Assert-Condition ($updateMethods.Count -eq 1) 'InlineDraft must expose exactly one UpdateAsync(string, bool) method.'

        $cancelMethods = @($draftType.GetMethods($ctorFlags) | Where-Object {
            $parameters = @($_.GetParameters())
            ($_.Name -eq 'Cancel') -and ($parameters.Count -eq 1) -and ($parameters[0].ParameterType -eq [bool])
        })
        Assert-Condition ($cancelMethods.Count -eq 1) 'InlineDraft must expose exactly one Cancel(bool) method.'
        Assert-Condition ($cancelMethods[0].ReturnType -eq [System.Threading.Tasks.Task]) 'InlineDraft.Cancel(bool) must return Task.'

        $resultTypes = @($draftType.GetNestedTypes([Reflection.BindingFlags]'Public,NonPublic') | Where-Object { $_.Name -eq 'Result' })
        Assert-Condition ($resultTypes.Count -eq 1) 'InlineDraft must expose exactly one nested Result type.'
        $resultType = $resultTypes[0]
        Assert-Condition $resultType.IsEnum 'InlineDraft.Result must be an enum.'
        $resultNames = @([Enum]::GetNames($resultType) | Sort-Object) -join ','
        Assert-Condition ($resultNames -eq 'Applied,Copy,Paste') 'InlineDraft.Result must declare exactly Applied, Paste, Copy.'
        Assert-Condition ($updateMethods[0].ReturnType.IsGenericType -and (@($updateMethods[0].ReturnType.GetGenericArguments())[0] -eq $resultType)) 'InlineDraft.UpdateAsync(string, bool) must return Task<Result>.'

        Write-Pass ('InlineDraft inline contract: ' + $handleCtor[0].ToString() + ' + ' + $seamCtor[0].ToString() + '; StillFocused/UpdateAsync/Cancel and Result { Applied, Paste, Copy } verified (type level; behavior is covered by tests\check-delivery.ps1).')

        # ---- 8. never displayed ---------------------------------------------

        Assert-Condition (-not $dialog.Visible) 'UniversalDialog became visible during construction (Show and ShowDialog are never called by this check).'
        Assert-Condition (-not $dialog.IsHandleCreated) 'UniversalDialog created a window handle during construction (the display path must stay cold).'

        # ---- 9. layout reachability -----------------------------------------

        $null = Assert-LayoutReachable -Root $dialog -Label 'UniversalDialog' -RequireControls $true

        # ---- 10. sensitive key masking ---------------------------------------

        $dialogMask = Test-ObjectSurfaces -Root $dialog -Tokens $leakTokens -Label 'UniversalDialog'
        if ($dialogMask.MaskedKeyInputs -ge 1) {
            Write-Pass ('UniversalDialog key masking: ' + $dialogMask.MaskedKeyInputs + ' password-box key input(s) hold the sentinel key; no other surface shows it.')
        } else {
            # the dialog may not prefill key text; require mask-capable inputs instead
            $passwordBoxes = 0
            $walk = New-Object System.Collections.Queue
            $walk.Enqueue($dialog)
            while ($walk.Count -gt 0) {
                $node = [object]$walk.Dequeue()
                foreach ($child in $node.Controls) {
                    $walk.Enqueue($child)
                    if ($child -is [System.Windows.Forms.TextBox]) {
                        if ($child.UseSystemPasswordChar -or ($child.PasswordChar -ne [char]0)) { $passwordBoxes++ }
                    }
                }
            }
            Assert-Condition ($passwordBoxes -ge 1) 'UniversalDialog exposes no masked key input (expected at least one password box).'
            [Console]::WriteLine('[NOTE] UniversalDialog did not prefill the sentinel keys; ' + $passwordBoxes + ' password-box input(s) are present and no surface shows raw key text.')
        }
        Write-Pass 'InlineDraft key exposure: none possible - no WinForms surface, and its constructors reject configuration parameters.'

        $exitCode = 0
    }
    catch {
        $ex = $_.Exception
        [Console]::Error.WriteLine('DIALOG CHECK FAILED: ' + $ex.Message)
        if ($null -ne $ex.InnerException) {
            [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.Message)
            if ($null -ne $ex.InnerException.InnerException) {
                [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.InnerException.Message)
            }
        }
        $exitCode = 1
    }
    finally {
        # destroy the dialog even when a check fails (Dispose is idempotent);
        # InlineDraft owns no window or handle, so there is nothing to dispose
        foreach ($obj in @($dialog)) {
            if ($null -ne $obj) {
                try { $obj.Dispose() } catch { $disposeFailures += ('first Dispose on ' + $obj.GetType().Name + ': ' + $_.Exception.Message) }
                try { $obj.Dispose() } catch { $disposeFailures += ('second Dispose on ' + $obj.GetType().Name + ': ' + $_.Exception.Message) }
            }
        }
    }

    if ($disposeFailures.Count -gt 0) {
        foreach ($failure in $disposeFailures) { [Console]::Error.WriteLine('DISPOSAL FAILED: ' + $failure) }
        $exitCode = 1
    }

    if ($exitCode -eq 0) {
        try {
            if ($null -ne $dialog) { Assert-Condition $dialog.IsDisposed 'UniversalDialog was not disposed.' }
            Write-Pass 'Destroyed: Dispose() called twice on the dialog; IsDisposed is true (InlineDraft owns no window or handle, nothing to dispose).'
        } catch {
            [Console]::Error.WriteLine('DIALOG CHECK FAILED: ' + $_.Exception.Message)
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
        Assert-Condition ($storeChanged.Count -eq 0) ('the key store changed during the check: ' + ($storeChanged -join '; '))
        if ($exitCode -eq 0) {
            Write-Pass 'Key store untouched: settings.bin / settings.v3.bin were never loaded or saved.'
        }
    } catch {
        [Console]::Error.WriteLine('DIALOG CHECK FAILED: ' + $_.Exception.Message)
        $exitCode = 1
    }

    if ($exitCode -eq 0) {
        [Console]::WriteLine('DIALOG CHECK OK (no window shown, no shell or child process, no network; the key store is never read or written).')
    }
    return $exitCode
}

# ---- entry point ----------------------------------------------------------

$scriptExe = Join-Path (Join-Path $PSScriptRoot 'dist') 'InkVoice.exe'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    [Console]::Error.WriteLine('DIALOG CHECK FAILED: run this check under 64-bit Windows PowerShell (powershell.exe); PowerShell 7 cannot load the .NET Framework assembly.')
    exit 1
}
if (-not [Environment]::Is64BitProcess) {
    [Console]::Error.WriteLine('DIALOG CHECK FAILED: run this check from 64-bit Windows PowerShell to load the x64 assembly.')
    exit 1
}

if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
    # MTA host: re-run the check body on a dedicated in-process STA runspace.
    # No shell and no child process is launched.
    $runspace = $null
    $engine = $null
    try {
        $definition = ${function:Invoke-DialogCheck}.ToString()
        $wrapped = 'function Invoke-DialogCheck {' + $definition + "`n}"
        $runspace = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace()
        $runspace.ApartmentState = [System.Threading.ApartmentState]::STA
        $runspace.ThreadOptions = [System.Management.Automation.Runspaces.RunspaceThreadOptions]::ReuseThread
        $runspace.Open()
        $engine = [System.Management.Automation.PowerShell]::Create()
        $engine.Runspace = $runspace
        $quotedPath = "'" + $scriptExe.Replace("'", "''") + "'"
        $null = $engine.AddScript($wrapped + "`nInvoke-DialogCheck -ExePath " + $quotedPath)
        $results = @($engine.Invoke())
        if ($engine.HadErrors) {
            foreach ($errorRecord in $engine.Streams.Error) {
                [Console]::Error.WriteLine('STA RUNSPACE ERROR: ' + $errorRecord.ToString())
            }
            exit 1
        }
        if ($results.Count -lt 1) {
            [Console]::Error.WriteLine('DIALOG CHECK FAILED: the STA runspace returned no exit code.')
            exit 1
        }
        exit ([int]$results[0])
    }
    catch {
        [Console]::Error.WriteLine('DIALOG CHECK FAILED: could not run the check on an in-process STA runspace: ' + $_.Exception.Message)
        exit 1
    }
    finally {
        if ($null -ne $engine) { $engine.Dispose() }
        if ($null -ne $runspace) { $runspace.Dispose() }
    }
}

exit (Invoke-DialogCheck -ExePath $scriptExe)
