#requires -Version 5.0
<#
.SYNOPSIS
    Offline key-binding behaviour check for windows\dist\InkVoice.exe.

.DESCRIPTION
    Run in 64-bit Windows PowerShell. STA is required for the dialog types:
    when the host thread is MTA the check body re-runs on a dedicated
    in-process STA runspace - no shell, no child process, no relaunch.

    The check loads the built assembly in place (reflection only; the
    managed entry point Main is verified and never invoked), builds a
    fully fake in-memory Prefs whose Main/Backup/Editor channels carry
    sentinel keys, and pre-seeds Settings.Current with it so nothing in
    the check can load real user configuration. It then constructs
    UniversalDialog with the fake Prefs - the settings dialog that
    Settings.Edit creates as new UniversalDialog(Current) - and drives it
    purely through reflection on its private slot fields. Show and
    ShowDialog are never called; the dialog stays invisible and
    handle-free at every step:

      * prefill - every slot carries its fake channel (platform combo
        index, key, address, model), Result starts null, the main combo
        offers no closed entry and the backup/editor combos carry the
        closed entry (read from the assembly at runtime) as their last
        item;
      * the model field of every slot is an editable dropdown: a ComboBox
        in editable DropDown style carrying preset entries, with the
        current platform's default model among the pickable entries;
        typing a custom model id is accepted and leaves the slot key
        untouched (only a platform change to a platform the slot has
        never carried, or a manual address edit, clears the key);
      * switching the main platform (combo index change) to a platform
        the slot has never carried clears the main key and refreshes
        the preset address and model; switching back to the planted
        platform restores the remembered key, preset address and the
        manually typed model, and re-entering the never-carried target
        lands on its cleared presets again - the backup and editor
        slots stay byte-for-byte unchanged throughout;
      * a manual edit of the main address clears the re-planted main key
        and leaves the other slots untouched;
      * closing the backup slot through the trailing closed entry blanks
        only the backup group;
      * the save path (private OnOkClick invoked by reflection, no
        button.PerformClick, no window) validates the fake values, sets
        DialogResult.OK and assembles Result: Main carries the switched
        platform with the re-filled key, Backup is null (closed),
        Editor keeps its sentinel key, and the source fake Prefs is
        never mutated;
      * the assembled Result is round-tripped fully offline through
        Prefs.Save / Prefs.Load at a throwaway path under the user's
        temp directory, protected with a fabricated in-memory entropy
        (the real store paths and the real DPAPI entropy are never
        used): the reload restores every channel and flag, a load with
        a mismatched entropy yields nothing, the saved file never
        carries a sentinel key in plaintext, and a second
        UniversalDialog constructed from the reloaded Prefs prefills
        all three slots with the round-tripped values - a simulated
        reopen after a restart;
      * on the reopened dialog the per-platform memory survives the
        restart: switching the main slot back to the now-inactive
        planted platform restores its remembered key and the manually
        typed model; on the same platform a fresh address must not
        carry the old key, while returning to the remembered address
        restores it; and no edit path writes back into the Prefs the
        dialog was constructed with - no save path runs, so Result
        stays null and a full public-member dump of the source Prefs
        is unchanged (cancel-safe);
      * the closed backup slot reselects its former platform on the
        reopened dialog and the remembered channel comes back; three
        slots set to the same platform keep their keys isolated - a
        fresh visit on a slot starts with an empty key instead of
        another slot's remembered one, and every slot re-remembers its
        own key across a switch cycle; and a manually cleared main key
        stays cleared across a switch cycle - switching back never
        resurrects an older remembered key;
      * a combo filled without any focus loss survives a platform
        round-trip: the main address is edited programmatically (a
        Text set raises TextChanged but never Leave, so the slot stays
        in the unsettled state), a fresh key and a custom model are
        typed in, and switching the platform away to a never-carried
        platform and back restores exactly that address, key and model
        - the key edit settles the unsettled combo onto the typed
        address, so nothing typed without a blur is ever lost;
      * a 260-entry combination memory carrying two updated duplicates
        (the same platform + exact address re-entered with new values
        at the recent end) is round-tripped through Prefs.Save /
        Prefs.Load at the same throwaway temp path behind the same
        fake entropy and must come back as exactly the most recent 255
        entries: the three oldest unique combos are dropped by the
        cap, the updated duplicates win with their new key and model
        and sit at the tail, the kept order is unchanged, no combo
        appears twice, and the rewritten file still carries no
        sentinel key in plaintext;
      * a third dialog built from the pristine fake Prefs backfills every
        group's model row through the private ApplyModelList (the
        pure-local apply step the /models fetch hands its results to -
        invoked directly, so no request is ever dispatched), selects one
        backfilled entry per group, and the save path plus a temp-path
        DPAPI round-trip behind the reused fake entropy return every
        group's sentinel key together with its selected model;
      * a fourth dialog covers blank model rows at the save path: the
        model rows of a fresh main platform and a fresh editor platform
        are actively cleared right before the save and the Result must
        still carry each slot's preset default - the transcription
        preset for the main route, the chat preset for the editor -
        while the fixed DeepSeek dictation model on the backup stays
        unchanged; a custom main route with a valid loopback address and
        a fake key but a blank model (custom carries no preset model to
        default to) is refused with no Result, no DialogResult and a
        validation warning on the status line.

    The capability-check and floating-window buttons are never triggered,
    so no network request is dispatched and no audio device is opened.
    Destruction is verified with Dispose() twice and IsDisposed on both
    the original and the reopened dialog, and the throwaway round-trip
    file (plus its .tmp sibling) is removed again in the cleanup path.
    The key store files settings.bin / settings.v3.bin are snapshotted
    before and after and must not change (their content is never read by
    this check). Constructing the dialog may read the application theme
    preference (a read-only local text file without credentials),
    exactly as a normal run of the application does.

    Exit code is 0 only when all checks pass; any failure exits with 1.
#>
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Invoke-KeysCheck {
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

    # Locate the single public instance member of Prefs whose type is
    # Channel and whose lowercased name contains the given token.
    function Find-ChannelMember {
        param([Type]$PrefsType, [string]$Token)
        $publicInstance = [Reflection.BindingFlags]'Instance,Public'
        $hits = @()
        foreach ($field in @($PrefsType.GetFields($publicInstance))) {
            if ($field.FieldType.IsClass -and $field.FieldType.Name -eq 'Channel' -and $field.Name.ToLowerInvariant().Contains($Token)) {
                $hits += [pscustomobject]@{ Name = $field.Name; Type = $field.FieldType; Field = $field; Prop = $null }
            }
        }
        foreach ($prop in @($PrefsType.GetProperties($publicInstance))) {
            if ($prop.PropertyType.IsClass -and $prop.PropertyType.Name -eq 'Channel' -and $prop.CanRead -and $prop.Name.ToLowerInvariant().Contains($Token)) {
                $hits += [pscustomobject]@{ Name = $prop.Name; Type = $prop.PropertyType; Field = $null; Prop = $prop }
            }
        }
        foreach ($hit in $hits) { if ($hit.Name -eq $Token) { return $hit } }
        if ($hits.Count -ne 1) { return $null }
        return $hits[0]
    }

    # Locate the single public instance member of Prefs whose type equals
    # ExpectedType and whose lowercased name contains the given token.
    function Find-ScalarMember {
        param([Type]$PrefsType, [string]$Token, [Type]$ExpectedType)
        $publicInstance = [Reflection.BindingFlags]'Instance,Public'
        $hits = @()
        foreach ($field in @($PrefsType.GetFields($publicInstance))) {
            if ($field.FieldType -eq $ExpectedType -and $field.Name.ToLowerInvariant().Contains($Token)) {
                $hits += [pscustomobject]@{ Name = $field.Name; Field = $field; Prop = $null }
            }
        }
        foreach ($prop in @($PrefsType.GetProperties($publicInstance))) {
            if ($prop.PropertyType -eq $ExpectedType -and $prop.CanWrite -and $prop.GetIndexParameters().Length -eq 0 -and $prop.Name.ToLowerInvariant().Contains($Token)) {
                $hits += [pscustomobject]@{ Name = $prop.Name; Field = $null; Prop = $prop }
            }
        }
        if ($hits.Count -ne 1) { return $null }
        return $hits[0]
    }

    function Get-MemberValue {
        param($Member, [object]$Instance)
        if ($null -ne $Member.Field) { return $Member.Field.GetValue($Instance) }
        return $Member.Prop.GetValue($Instance, $null)
    }

    # Render a Prefs-like object graph (channels plus any remembered-state
    # dictionaries or lists) into one deterministic string: every public
    # instance field and property is dumped by content, recursively and
    # depth-limited. Used to prove the edit paths never write back into
    # the Prefs a dialog was constructed with (cancel safety).
    function Get-PrefsSnapshot {
        param([object]$Instance)
        return (Convert-MemberValueToText -Value $Instance -Depth 5)
    }

    function Convert-MemberValueToText {
        param([object]$Value, [int]$Depth)
        if ($null -eq $Value) { return 'null' }
        $type = $Value.GetType()
        if ($type -eq [string]) { return ('[string]' + $Value) }
        if ($type.IsPrimitive -or $type.IsEnum) { return ('[' + $type.Name + ']' + [string]$Value) }
        if ($Depth -le 0) { return ('<' + $type.FullName + '>') }
        if ($Value -is [System.Collections.IDictionary]) {
            try {
                $entryTexts = @()
                foreach ($entry in $Value) {
                    $entryTexts += ([string]$entry.Key + '=' + (Convert-MemberValueToText -Value $entry.Value -Depth ($Depth - 1)))
                }
                return ('{' + $type.Name + ':' + ((@($entryTexts | Sort-Object)) -join ',') + '}')
            } catch {
                return ('<' + $type.FullName + ':unenumerable>')
            }
        }
        if ($Value -is [System.Collections.IEnumerable]) {
            try {
                $elementTexts = @()
                foreach ($element in $Value) {
                    $elementTexts += (Convert-MemberValueToText -Value $element -Depth ($Depth - 1))
                }
                return ('[' + $type.Name + ':' + ($elementTexts -join ',') + ']')
            } catch {
                return ('<' + $type.FullName + ':unenumerable>')
            }
        }
        $publicInstance = [Reflection.BindingFlags]'Instance,Public'
        $parts = @()
        foreach ($field in @($type.GetFields($publicInstance))) {
            try {
                $parts += ($field.Name + '=' + (Convert-MemberValueToText -Value $field.GetValue($Value) -Depth ($Depth - 1)))
            } catch {
                $parts += ($field.Name + '=<unreadable>')
            }
        }
        foreach ($prop in @($type.GetProperties($publicInstance))) {
            if ($prop.GetIndexParameters().Length -ne 0) { continue }
            if (-not $prop.CanRead) { continue }
            try {
                $parts += ($prop.Name + '=' + (Convert-MemberValueToText -Value $prop.GetValue($Value, $null) -Depth ($Depth - 1)))
            } catch {
                $parts += ($prop.Name + '=<unreadable>')
            }
        }
        if ($parts.Count -eq 0) { return ('<' + $type.FullName + ':' + [string]$Value + '>') }
        return ($type.Name + '{' + ((@($parts | Sort-Object)) -join ';') + '}')
    }

    function New-ChannelInstance {
        param([Type]$ChannelType, [string]$Id, [string]$Key, [string]$BaseUrl, [string]$Model)
        $channel = New-EmptyInstance $ChannelType
        Assert-Condition (Set-PublicMember $channel 'Id' $Id) 'Channel.Id member was not found in the assembly.'
        Assert-Condition (Set-PublicMember $channel 'Key' $Key) 'Channel.Key member was not found in the assembly.'
        Assert-Condition (Set-PublicMember $channel 'BaseUrl' $BaseUrl) 'Channel.BaseUrl member was not found in the assembly.'
        Assert-Condition (Set-PublicMember $channel 'Model' $Model) 'Channel.Model member was not found in the assembly.'
        return $channel
    }

    # Resolve one private slot field on the dialog (exact slotXxx name
    # first, then a contains-scan over fields whose type exposes a
    # public Combo field) and pull its Combo/Key/Url/Model controls.
    function Find-SlotBundle {
        param([object]$Dialog, [Type]$DialogType, [string]$Token, [string]$Label)
        $flags = [Reflection.BindingFlags]'Instance,NonPublic'
        $exactName = 'slot' + $Token.Substring(0, 1).ToUpperInvariant() + $Token.Substring(1)
        $field = $DialogType.GetField($exactName, $flags)
        if ($null -eq $field) {
            $publicInstance = [Reflection.BindingFlags]'Instance,Public'
            $candidates = @()
            foreach ($candidate in @($DialogType.GetFields($flags))) {
                if (-not $candidate.Name.ToLowerInvariant().Contains($Token)) { continue }
                if ($null -eq $candidate.FieldType.GetField('Combo', $publicInstance)) { continue }
                $candidates += $candidate
            }
            Assert-Condition ($candidates.Count -eq 1) ($Label + ': expected exactly one private slot field matching ''' + $Token + ''', found ' + $candidates.Count + '.')
            $field = $candidates[0]
        }
        $slot = $field.GetValue($Dialog)
        Assert-Condition ($null -ne $slot) ($Label + ': slot field ' + $field.Name + ' is null after construction.')
        $publicFlags = [Reflection.BindingFlags]'Instance,Public'
        $slotType = $field.FieldType
        $comboField = $slotType.GetField('Combo', $publicFlags)
        $keyField = $slotType.GetField('Key', $publicFlags)
        $urlField = $slotType.GetField('Url', $publicFlags)
        $modelField = $slotType.GetField('Model', $publicFlags)
        Assert-Condition ($null -ne $comboField -and $null -ne $keyField -and $null -ne $urlField -and $null -ne $modelField) ($Label + ': the Slot type does not expose Combo/Key/Url/Model.')
        $combo = $comboField.GetValue($slot)
        $keyBox = $keyField.GetValue($slot)
        $urlBox = $urlField.GetValue($slot)
        $modelBox = $modelField.GetValue($slot)
        Assert-Condition ($null -ne $combo -and $null -ne $keyBox -and $null -ne $urlBox -and $null -ne $modelBox) ($Label + ': slot ' + $field.Name + ' does not carry its Combo/Key/Url/Model controls.')
        return [pscustomobject]@{
            FieldName = $field.Name
            Combo = $combo
            Key = $keyBox
            Url = $urlBox
            Model = $modelBox
        }
    }

    function Get-SlotState {
        param($Bundle)
        return ('idx=' + [int]$Bundle.Combo.SelectedIndex +
            '|key=[' + [string]$Bundle.Key.Text +
            ']|url=[' + [string]$Bundle.Url.Text +
            ']|model=[' + [string]$Bundle.Model.Text + ']')
    }

    function Get-ComboItemText {
        param([object]$Combo, [int]$Index)
        $items = [System.Collections.IList]$Combo.Items
        Assert-Condition (($Index -ge 0) -and ($Index -lt $items.Count)) ('combo item index ' + $Index + ' is out of range (count ' + $items.Count + ').')
        $raw = $items[$Index]
        return [string]$raw
    }

    function Get-ComboItemTexts {
        param([object]$Combo)
        $items = [System.Collections.IList]$Combo.Items
        return [string[]]@($items | ForEach-Object { [string]$_ })
    }

    function Assert-ColdDisplay {
        param([object]$Dialog, [string]$When)
        Assert-Condition (-not $Dialog.Visible) ('UniversalDialog became visible ' + $When + ' (Show and ShowDialog are never called by this check).')
        Assert-Condition (-not $Dialog.IsHandleCreated) ('UniversalDialog created a window handle ' + $When + ' (the display path must stay cold).')
    }

    # A saved round-trip file must never expose a sentinel key in
    # plaintext (DPAPI-protected at rest); scans the raw cipher bytes
    # for the shared sentinel prefix.
    function Assert-NoSentinelPlaintext {
        param([byte[]]$Bytes, [string]$Label)
        Assert-Condition ($Bytes.Length -gt 0) ($Label + ' is empty.')
        $needle = [System.Text.Encoding]::ASCII.GetBytes('sk-KEYCHECK')
        for ($scanIndex = 0; $scanIndex -le ($Bytes.Length - $needle.Length); $scanIndex++) {
            $scanMatched = $true
            for ($needleIndex = 0; $needleIndex -lt $needle.Length; $needleIndex++) {
                if ($Bytes[$scanIndex + $needleIndex] -ne $needle[$needleIndex]) { $scanMatched = $false; break }
            }
            if ($scanMatched) {
                Assert-Condition $false ($Label + ' carries a sentinel key in plaintext; the saved store must be DPAPI-protected.')
            }
        }
    }

    # ---- fake configuration constants ------------------------------------

    $sentinelMain = 'sk-KEYCHECK-MAIN-4f9a2c7e81d3'
    $sentinelBackup = 'sk-KEYCHECK-BACKUP-9b3e58d017c4'
    $sentinelEditor = 'sk-KEYCHECK-EDITOR-6c1a94e2b7f8'
    $sentinelRefill = 'sk-KEYCHECK-REFILL-3d8b16f0a5e2'
    $sentinelFinal = 'sk-KEYCHECK-FINAL-7e2d94c1b6a3'
    $fakeWorkspace = 'keys-check-fake-workspace'
    $fakeCustomUrl = 'https://keys-check.example.invalid/v1'
    $fakeCustomModel = 'keys-check-fake-model-5d2e81c4'
    $fakeAltUrl = 'https://keys-check-alt.example.invalid/v1'
    $sentinelBlurless = 'sk-KEYCHECK-BLURLESS-8a4f27e0c3b1'
    $fakeBlurlessUrl = 'https://keys-check-blurless.example.invalid/v1'
    $fakeBlurlessModel = 'keys-check-blurless-model-2f7c91d4'

    $exitCode = 1
    $dialog = $null
    $dialog2 = $null
    $dialog3 = $null
    $dialog4 = $null
    $tempPath = $null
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

        # ---- 3. locate the model and dialog types --------------------------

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
        Assert-Condition ($dialogType.IsSubclassOf([System.Windows.Forms.Form])) 'UniversalDialog must derive from System.Windows.Forms.Form (Settings.Edit shows it with ShowDialog).'
        $settingsType = Find-TypeByName -AllTypes $allTypes -TypeName 'Settings'

        # ---- 4. the three channel slots on Prefs ---------------------------

        $mainMember = Find-ChannelMember $prefsType 'main'
        Assert-Condition ($null -ne $mainMember) 'Prefs no longer exposes a Main Channel slot; update check-keys.ps1.'
        $backupMember = Find-ChannelMember $prefsType 'backup'
        Assert-Condition ($null -ne $backupMember) 'Prefs no longer exposes a Backup Channel slot; update check-keys.ps1.'
        $editorMember = Find-ChannelMember $prefsType 'editor'
        Assert-Condition ($null -ne $editorMember) 'Prefs no longer exposes an Editor Channel slot; update check-keys.ps1.'
        $channelType = $mainMember.Type

        # ---- 5. provider tables read from the assembly ---------------------

        $providerIdsField = $prefsType.GetField('ProviderIds')
        Assert-Condition ($null -ne $providerIdsField) 'Prefs.ProviderIds was not found in the assembly.'
        $providerIds = [string[]]$providerIdsField.GetValue($null)
        Assert-Condition ($providerIds.Length -ge 6) ('Prefs.ProviderIds carries only ' + $providerIds.Length + ' entries; the built assembly is stale.')
        $closedIndex = $providerIds.Length

        $defaultUrlMethod = $prefsType.GetMethod('DefaultBaseUrl', [Reflection.BindingFlags]'Static,Public')
        Assert-Condition ($null -ne $defaultUrlMethod) 'Prefs.DefaultBaseUrl was not found in the assembly.'
        $defaultModelMethod = $prefsType.GetMethod('DefaultModel', [Reflection.BindingFlags]'Static,Public')
        Assert-Condition ($null -ne $defaultModelMethod) 'Prefs.DefaultModel was not found in the assembly.'

        $idxSiliconflow = -1
        $idxDeepseek = -1
        $idxGroq = -1
        $idxBailian = -1
        for ($i = 0; $i -lt $providerIds.Length; $i++) {
            if ($providerIds[$i] -ceq 'siliconflow') { $idxSiliconflow = $i }
            if ($providerIds[$i] -ceq 'deepseek') { $idxDeepseek = $i }
            if ($providerIds[$i] -ceq 'groq') { $idxGroq = $i }
            if ($providerIds[$i] -ceq 'bailian') { $idxBailian = $i }
        }
        Assert-Condition ($idxSiliconflow -ge 0) "Prefs.ProviderIds does not contain 'siliconflow'."
        Assert-Condition ($idxDeepseek -ge 0) "Prefs.ProviderIds does not contain 'deepseek'."
        Assert-Condition ($idxGroq -ge 0) "Prefs.ProviderIds does not contain 'groq'."
        Assert-Condition ($idxBailian -ge 0) "Prefs.ProviderIds does not contain 'bailian'."
        Assert-Condition ($idxBailian -ne $idxSiliconflow) 'the switch target must differ from the planted main platform.'

        $plantedMainUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('siliconflow'))
        $plantedMainModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('siliconflow'))
        $plantedBackupUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('deepseek'))
        $plantedBackupModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('deepseek'))
        $plantedEditorUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('groq'))
        $plantedEditorModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('groq'))
        $bailianUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('bailian'))
        $bailianModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('bailian'))

        # ---- 6. fake Prefs with sentinel keys (all in memory) --------------

        $prefs = New-EmptyInstance $prefsType
        $mainChannel = New-ChannelInstance $channelType 'siliconflow' $sentinelMain $plantedMainUrl $plantedMainModel
        $backupChannel = New-ChannelInstance $channelType 'deepseek' $sentinelBackup $plantedBackupUrl $plantedBackupModel
        $editorChannel = New-ChannelInstance $channelType 'groq' $sentinelEditor $plantedEditorUrl $plantedEditorModel
        Assert-Condition (Set-PublicMember $prefs $mainMember.Name $mainChannel) 'the Main channel slot on Prefs is not writable.'
        Assert-Condition (Set-PublicMember $prefs $backupMember.Name $backupChannel) 'the Backup channel slot on Prefs is not writable.'
        Assert-Condition (Set-PublicMember $prefs $editorMember.Name $editorChannel) 'the Editor channel slot on Prefs is not writable.'

        $workspaceMember = Find-ScalarMember $prefsType 'workspace' ([string])
        Assert-Condition ($null -ne $workspaceMember) 'Prefs.Workspace was not found in the assembly.'
        Assert-Condition (Set-PublicMember $prefs $workspaceMember.Name $fakeWorkspace) 'the workspace member on Prefs is not writable.'
        $liveMember = Find-ScalarMember $prefsType 'live' ([bool])
        Assert-Condition ($null -ne $liveMember) 'Prefs.Live was not found in the assembly.'
        Assert-Condition (Set-PublicMember $prefs $liveMember.Name $false) 'the Live member on Prefs is not writable.'
        $polishMember = Find-ScalarMember $prefsType 'polish' ([bool])
        Assert-Condition ($null -ne $polishMember) 'Prefs.Polish was not found in the assembly.'
        Assert-Condition (Set-PublicMember $prefs $polishMember.Name $false) 'the Polish member on Prefs is not writable.'
        Write-Pass 'Fake configuration planted: Main=siliconflow, Backup=deepseek, Editor=groq (sentinel keys only, all in memory).'

        # ---- 7. pre-seed Settings.Current so no real config can load -------

        $seeded = $false
        if ($null -ne $settingsType) {
            $seeded = Set-StaticMember $settingsType 'Current' $prefs
        }
        if ($seeded) {
            Write-Pass 'Settings.Current pre-seeded with the fake Prefs (real configuration is never loaded).'
        } else {
            [Console]::WriteLine('[NOTE] Settings.Current could not be pre-seeded; the dialog works on the Prefs argument only.')
        }

        # ---- 8. construct UniversalDialog(Prefs) ---------------------------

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

        # ---- 9. slots, closed entry, and prefill --------------------------

        $bundleMain = Find-SlotBundle -Dialog $dialog -DialogType $dialogType -Token 'main' -Label 'Main slot'
        $bundleBackup = Find-SlotBundle -Dialog $dialog -DialogType $dialogType -Token 'backup' -Label 'Backup slot'
        $bundleEditor = Find-SlotBundle -Dialog $dialog -DialogType $dialogType -Token 'editor' -Label 'Editor slot'

        $closedTextField = $dialogType.GetField('ClosedText', [Reflection.BindingFlags]'Static,NonPublic')
        Assert-Condition ($null -ne $closedTextField) 'UniversalDialog no longer declares the closed-entry constant ClosedText; update check-keys.ps1.'
        $closedText = [string]$closedTextField.GetValue($null)

        Assert-Condition ($bundleMain.Combo.Items.Count -eq $closedIndex) ('the main combo offers a closed entry (items ' + $bundleMain.Combo.Items.Count + ', expected ' + $closedIndex + ' platforms only).')
        Assert-Condition ($bundleBackup.Combo.Items.Count -eq ($closedIndex + 1)) ('the backup combo is missing its closed entry (items ' + $bundleBackup.Combo.Items.Count + ').')
        Assert-Condition ($bundleEditor.Combo.Items.Count -eq ($closedIndex + 1)) ('the editor combo is missing its closed entry (items ' + $bundleEditor.Combo.Items.Count + ').')
        $backupClosedText = Get-ComboItemText -Combo $bundleBackup.Combo -Index $closedIndex
        Assert-Condition ($backupClosedText -ceq $closedText) ('the backup closed entry reads "' + $backupClosedText + '" instead of the ClosedText constant.')
        $editorClosedText = Get-ComboItemText -Combo $bundleEditor.Combo -Index $closedIndex
        Assert-Condition ($editorClosedText -ceq $closedText) ('the editor closed entry reads "' + $editorClosedText + '" instead of the ClosedText constant.')

        Assert-Condition ($bundleMain.Combo.SelectedIndex -eq $idxSiliconflow) ('prefill: main combo index expected ' + $idxSiliconflow + ', got ' + $bundleMain.Combo.SelectedIndex + '.')
        Assert-Condition ([string]$bundleMain.Key.Text -ceq $sentinelMain) 'prefill: the main key box must carry the planted sentinel key.'
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $plantedMainUrl) ('prefill: main address expected the planted preset, got "' + [string]$bundleMain.Url.Text + '".')
        Assert-Condition ([string]$bundleMain.Model.Text -ceq $plantedMainModel) 'prefill: main model expected the planted preset.'
        Assert-Condition ($bundleBackup.Combo.SelectedIndex -eq $idxDeepseek) ('prefill: backup combo index expected ' + $idxDeepseek + ', got ' + $bundleBackup.Combo.SelectedIndex + '.')
        Assert-Condition ([string]$bundleBackup.Key.Text -ceq $sentinelBackup) 'prefill: the backup key box must carry the planted sentinel key.'
        Assert-Condition ([string]$bundleBackup.Url.Text -ceq $plantedBackupUrl) 'prefill: backup address expected the planted preset.'
        Assert-Condition ([string]$bundleBackup.Model.Text -ceq $plantedBackupModel) 'prefill: backup model expected the planted preset.'
        Assert-Condition ($bundleEditor.Combo.SelectedIndex -eq $idxGroq) ('prefill: editor combo index expected ' + $idxGroq + ', got ' + $bundleEditor.Combo.SelectedIndex + '.')
        Assert-Condition ([string]$bundleEditor.Key.Text -ceq $sentinelEditor) 'prefill: the editor key box must carry the planted sentinel key.'
        Assert-Condition ([string]$bundleEditor.Url.Text -ceq $plantedEditorUrl) 'prefill: editor address expected the planted preset.'
        Assert-Condition ([string]$bundleEditor.Model.Text -ceq $plantedEditorModel) 'prefill: editor model expected the planted preset.'
        Assert-Condition ($null -eq $dialog.Result) 'Result must stay null until the save path runs.'
        Assert-Condition ($dialog.DialogResult -eq [System.Windows.Forms.DialogResult]::None) 'DialogResult must start as None.'
        Assert-ColdDisplay -Dialog $dialog -When 'after construction'
        Write-Pass 'Prefill: all three slots carry their fake channels; Result is null and the dialog is invisible with no handle.'

        # ---- 9b. the model field is an editable dropdown -------------------

        $modelSlotTable = @(
            [pscustomobject]@{ Label = 'main';   Bundle = $bundleMain }
            [pscustomobject]@{ Label = 'backup'; Bundle = $bundleBackup }
            [pscustomobject]@{ Label = 'editor'; Bundle = $bundleEditor }
        )
        foreach ($modelSlot in $modelSlotTable) {
            $modelControl = $modelSlot.Bundle.Model
            Assert-Condition ($modelControl -is [System.Windows.Forms.ComboBox]) ('the ' + $modelSlot.Label + ' model control must be an editable dropdown (a ComboBox), not a plain text box.')
            Assert-Condition ($modelControl.DropDownStyle -eq [System.Windows.Forms.ComboBoxStyle]::DropDown) ('the ' + $modelSlot.Label + ' model dropdown must stay editable (DropDownStyle = DropDown; DropDownList would block custom model ids).')
            Assert-Condition ((@(Get-ComboItemTexts -Combo $modelControl)).Count -ge 1) ('the ' + $modelSlot.Label + ' model dropdown offers no preset entries to pick from.')
        }
        Assert-Condition ((Get-ComboItemTexts -Combo $bundleMain.Model) -ccontains $plantedMainModel) ('the main model dropdown must offer the current platform preset model "' + $plantedMainModel + '" as a pickable entry.')

        $stateBackupAfterPrefill = Get-SlotState $bundleBackup
        $stateEditorAfterPrefill = Get-SlotState $bundleEditor
        $bundleMain.Model.Text = $fakeCustomModel
        Assert-Condition ([string]$bundleMain.Model.Text -ceq $fakeCustomModel) 'the main model dropdown did not accept the manually typed custom model id.'
        Assert-Condition ([string]$bundleMain.Key.Text -ceq $sentinelMain) ('a manual model edit must keep the slot key (got "' + [string]$bundleMain.Key.Text + '").')
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $plantedMainUrl) 'a manual model edit must leave the slot address untouched.'
        Assert-Condition ((Get-SlotState $bundleBackup) -ceq $stateBackupAfterPrefill) ('the backup slot changed during the main model edit: before [' + $stateBackupAfterPrefill + '] after [' + (Get-SlotState $bundleBackup) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorAfterPrefill) ('the editor slot changed during the main model edit: before [' + $stateEditorAfterPrefill + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after the manual model edit'
        Write-Pass 'Model dropdown: every slot carries an editable model ComboBox with preset entries; a typed custom model id is accepted and the main key survives the edit.'

        # ---- 10. switching the main platform clears the main key ----------

        $stateBackupBefore = Get-SlotState $bundleBackup
        $stateEditorBefore = Get-SlotState $bundleEditor
        $bundleMain.Combo.SelectedIndex = $idxBailian
        Assert-Condition ($bundleMain.Combo.SelectedIndex -eq $idxBailian) 'the main combo did not accept the platform switch.'
        Assert-Condition ([string]$bundleMain.Key.Text -ceq '') ('switching the main platform must clear the main key (got "' + [string]$bundleMain.Key.Text + '").')
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $bailianUrl) ('switching the main platform must refresh the preset address (expected "' + $bailianUrl + '", got "' + [string]$bundleMain.Url.Text + '").')
        Assert-Condition ([string]$bundleMain.Model.Text -ceq $bailianModel) ('switching the main platform must refresh the preset model (expected "' + $bailianModel + '", got "' + [string]$bundleMain.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundleBackup) -ceq $stateBackupBefore) ('the backup slot changed during the main platform switch: before [' + $stateBackupBefore + '] after [' + (Get-SlotState $bundleBackup) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorBefore) ('the editor slot changed during the main platform switch: before [' + $stateEditorBefore + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after the platform switch'
        Write-Pass 'Platform switch: the main key is cleared and the preset address/model are refreshed; Backup and Editor are unchanged.'

        # ---- 10b. switching back restores the remembered main slot --------

        $bundleMain.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundleMain.Combo.SelectedIndex -eq $idxSiliconflow) 'the main combo did not accept switching back to the planted platform.'
        Assert-Condition ([string]$bundleMain.Key.Text -ceq $sentinelMain) ('switching the main platform back must restore its remembered key (got "' + [string]$bundleMain.Key.Text + '").')
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $plantedMainUrl) ('switching the main platform back must restore its remembered address (expected "' + $plantedMainUrl + '", got "' + [string]$bundleMain.Url.Text + '").')
        Assert-Condition ([string]$bundleMain.Model.Text -ceq $fakeCustomModel) ('switching the main platform back must restore the manually typed model (expected "' + $fakeCustomModel + '", got "' + [string]$bundleMain.Model.Text + '").')
        Assert-Condition ((Get-ComboItemTexts -Combo $bundleMain.Model) -ccontains $plantedMainModel) 'the main model dropdown must offer the planted platform preset again after switching back.'
        Assert-Condition ((Get-SlotState $bundleBackup) -ceq $stateBackupBefore) ('the backup slot changed while the main platform switched back: before [' + $stateBackupBefore + '] after [' + (Get-SlotState $bundleBackup) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorBefore) ('the editor slot changed while the main platform switched back: before [' + $stateEditorBefore + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after switching the main platform back'
        Write-Pass 'Switch back: the main slot restores its remembered key, preset address and manually typed model; Backup and Editor are unchanged.'

        # ---- 10c. switching away again re-enters the cleared target --------

        $bundleMain.Combo.SelectedIndex = $idxBailian
        Assert-Condition ($bundleMain.Combo.SelectedIndex -eq $idxBailian) 'the main combo did not accept re-entering the switch target.'
        Assert-Condition ([string]$bundleMain.Key.Text -ceq '') ('re-entering the never-configured switch target must leave the key empty (got "' + [string]$bundleMain.Key.Text + '").')
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $bailianUrl) ('re-entering the switch target must keep its preset address (expected "' + $bailianUrl + '", got "' + [string]$bundleMain.Url.Text + '").')
        Assert-Condition ([string]$bundleMain.Model.Text -ceq $bailianModel) ('re-entering the switch target must keep its preset model (expected "' + $bailianModel + '", got "' + [string]$bundleMain.Model.Text + '").')
        Assert-Condition ((Get-ComboItemTexts -Combo $bundleMain.Model) -ccontains $bailianModel) 'the main model dropdown must offer the switch-target preset again.'
        Assert-Condition ((Get-SlotState $bundleBackup) -ceq $stateBackupBefore) ('the backup slot changed while the main platform re-entered the switch target: before [' + $stateBackupBefore + '] after [' + (Get-SlotState $bundleBackup) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorBefore) ('the editor slot changed while the main platform re-entered the switch target: before [' + $stateEditorBefore + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after re-entering the switch target'
        Write-Pass 'Switch away again: the never-configured target is re-entered with an empty key and its presets, so the classic address-edit and save steps continue from the same state.'

        # ---- 11. a manual address edit clears the key ----------------------

        $bundleMain.Key.Text = $sentinelRefill
        Assert-Condition ([string]$bundleMain.Key.Text -ceq $sentinelRefill) 're-planting the main key failed.'
        $bundleMain.Url.Text = $fakeCustomUrl
        Assert-Condition ([string]$bundleMain.Key.Text -ceq '') ('a manual address edit must clear the slot key (got "' + [string]$bundleMain.Key.Text + '").')
        Assert-Condition ([string]$bundleMain.Url.Text -ceq $fakeCustomUrl) 'the main address did not accept the manual edit.'
        Assert-Condition ((Get-SlotState $bundleBackup) -ceq $stateBackupBefore) ('the backup slot changed during the main address edit: before [' + $stateBackupBefore + '] after [' + (Get-SlotState $bundleBackup) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorBefore) ('the editor slot changed during the main address edit: before [' + $stateEditorBefore + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after the address edit'
        Write-Pass 'Address edit: the re-planted main key is cleared again; Backup and Editor are still unchanged.'

        # ---- 12. closing the backup slot -----------------------------------

        $stateMainBeforeClose = Get-SlotState $bundleMain
        $bundleBackup.Combo.SelectedIndex = $closedIndex
        Assert-Condition ($bundleBackup.Combo.SelectedIndex -eq $closedIndex) 'the backup combo did not accept the closed entry.'
        Assert-Condition ([string]$bundleBackup.Key.Text -ceq '') 'closing the backup must clear its key box.'
        Assert-Condition ([string]$bundleBackup.Url.Text -ceq '') 'closing the backup must clear its address box.'
        Assert-Condition ([string]$bundleBackup.Model.Text -ceq '') 'closing the backup must clear its model box.'
        Assert-Condition ((Get-SlotState $bundleMain) -ceq $stateMainBeforeClose) ('the main slot changed while the backup was closed: before [' + $stateMainBeforeClose + '] after [' + (Get-SlotState $bundleMain) + '].')
        Assert-Condition ((Get-SlotState $bundleEditor) -ceq $stateEditorBefore) ('the editor slot changed while the backup was closed: before [' + $stateEditorBefore + '] after [' + (Get-SlotState $bundleEditor) + '].')
        Assert-ColdDisplay -Dialog $dialog -When 'after closing the backup'
        Write-Pass 'Backup closed: only the backup group is blank; Main and Editor are untouched.'

        # ---- 13. save path (private OnOkClick, no PerformClick, no Show) ---

        $okHandler = $dialogType.GetMethod('OnOkClick', $ctorFlags)
        Assert-Condition ($null -ne $okHandler) 'UniversalDialog no longer declares the private save handler OnOkClick; update check-keys.ps1.'
        $statusField = $dialogType.GetField('labelStatus', [Reflection.BindingFlags]'Instance,NonPublic')

        $bundleMain.Key.Text = $sentinelFinal
        Assert-Condition ([string]$bundleMain.Key.Text -ceq $sentinelFinal) 're-filling the main key for the save path failed.'
        $null = $okHandler.Invoke($dialog, [object[]]@($dialog, [EventArgs]::Empty))

        $validationNote = ''
        if ($null -ne $statusField) {
            $statusLabel = $statusField.GetValue($dialog)
            if ($null -ne $statusLabel) { $validationNote = [string]$statusLabel.Text }
        }
        $result = $dialog.Result
        Assert-Condition ($null -ne $result) ('the save path did not assemble a Result (OnOkClick returned early; validation status: "' + $validationNote + '").')
        Assert-Condition ($dialog.DialogResult -eq [System.Windows.Forms.DialogResult]::OK) 'the save path did not set DialogResult.OK.'

        $resultMain = Get-MemberValue $mainMember $result
        $resultBackup = Get-MemberValue $backupMember $result
        $resultEditor = Get-MemberValue $editorMember $result
        Assert-Condition ($null -ne $resultMain) 'Result.Main is null.'
        Assert-Condition ($null -eq $resultBackup) 'closing the backup slot must yield a null backup channel in the assembled Result.'
        Assert-Condition ($null -ne $resultEditor) 'Result.Editor is null.'

        Assert-Condition ([string]$resultMain.Id -ceq 'bailian') ('Result.Main.Id expected bailian after the platform switch, got "' + [string]$resultMain.Id + '".')
        Assert-Condition ([string]$resultMain.Key -ceq $sentinelFinal) ('Result.Main.Key expected the re-filled sentinel, got "' + [string]$resultMain.Key + '".')
        Assert-Condition ([string]$resultMain.BaseUrl -ceq $fakeCustomUrl) ('Result.Main.BaseUrl expected the manually edited address, got "' + [string]$resultMain.BaseUrl + '".')
        Assert-Condition ([string]$resultMain.Model -ceq $bailianModel) ('Result.Main.Model expected the bailian preset, got "' + [string]$resultMain.Model + '".')
        Assert-Condition ([string]$resultEditor.Id -ceq 'groq') ('Result.Editor.Id expected groq, got "' + [string]$resultEditor.Id + '".')
        Assert-Condition ([string]$resultEditor.Key -ceq $sentinelEditor) ('Result.Editor.Key expected its untouched sentinel, got "' + [string]$resultEditor.Key + '".')
        Assert-Condition ([string]$resultEditor.BaseUrl -ceq $plantedEditorUrl) ('Result.Editor.BaseUrl expected the planted preset, got "' + [string]$resultEditor.BaseUrl + '".')
        Assert-Condition ([string]$resultEditor.Model -ceq $plantedEditorModel) ('Result.Editor.Model expected the planted preset, got "' + [string]$resultEditor.Model + '".')
        $resultWorkspace = Get-MemberValue $workspaceMember $result
        Assert-Condition ([string]$resultWorkspace -ceq $fakeWorkspace) ('Result.Workspace expected the fake workspace, got "' + [string]$resultWorkspace + '".')
        Assert-Condition (-not [bool](Get-MemberValue $liveMember $result)) 'Result.Live must stay false.'
        Assert-Condition (-not [bool](Get-MemberValue $polishMember $result)) 'Result.Polish must stay false.'
        if ($null -ne $statusField) {
            Assert-Condition ($validationNote -ceq '') ('the save path left a validation warning on the status line: "' + $validationNote + '".')
        }

        # the dialog must never write back into the Prefs it was given.
        $sourceMain = Get-MemberValue $mainMember $prefs
        $sourceBackup = Get-MemberValue $backupMember $prefs
        $sourceEditor = Get-MemberValue $editorMember $prefs
        Assert-Condition ($null -ne $sourceMain) 'the source fake Prefs lost its Main channel.'
        Assert-Condition ([string]$sourceMain.Id -ceq 'siliconflow') ('the source fake Prefs was mutated: Main.Id is "' + [string]$sourceMain.Id + '" instead of siliconflow.')
        Assert-Condition ([string]$sourceMain.Key -ceq $sentinelMain) 'the source fake Prefs was mutated: Main.Key changed.'
        Assert-Condition ($null -ne $sourceBackup) 'the source fake Prefs lost its Backup channel.'
        Assert-Condition ([string]$sourceBackup.Key -ceq $sentinelBackup) 'the source fake Prefs was mutated: Backup.Key changed.'
        Assert-Condition ($null -ne $sourceEditor) 'the source fake Prefs lost its Editor channel.'
        Assert-Condition ([string]$sourceEditor.Key -ceq $sentinelEditor) 'the source fake Prefs was mutated: Editor.Key changed.'
        Assert-ColdDisplay -Dialog $dialog -When 'after the save path'
        Write-Pass 'Save path: DialogResult.OK with no validation warning; Result.Main=bailian with the re-filled key, Result.Backup=null (closed), Result.Editor keeps its sentinel; the source Prefs was never mutated.'

        # ---- 14. temp-path round-trip: fake entropy, reload, reopen --------

        $prefsStaticMethods = @($prefsType.GetMethods([Reflection.BindingFlags]'Static,Public'))
        $saveMethodHits = @($prefsStaticMethods | Where-Object {
            $parameters = @($_.GetParameters())
            ($_.Name -ceq 'Save') -and
            ($parameters.Count -eq 3) -and
            ($parameters[0].ParameterType -eq $prefsType) -and
            ($parameters[1].ParameterType -eq [string]) -and
            ($parameters[2].ParameterType -eq [byte[]])
        })
        Assert-Condition ($saveMethodHits.Count -eq 1) 'Prefs must expose exactly one static Save(Prefs, string, byte[]) method.'
        $loadMethodHits = @($prefsStaticMethods | Where-Object {
            $parameters = @($_.GetParameters())
            ($_.Name -ceq 'Load') -and
            ($parameters.Count -eq 2) -and
            ($parameters[0].ParameterType -eq [string]) -and
            ($parameters[1].ParameterType -eq [byte[]])
        })
        Assert-Condition ($loadMethodHits.Count -eq 1) 'Prefs must expose exactly one static Load(string, byte[]) method.'

        # a fabricated entropy: never the real DPAPI entropy of the store.
        $fakeEntropy = [byte[]][Guid]::NewGuid().ToByteArray()
        $mismatchedEntropy = [byte[]]$fakeEntropy.Clone()
        $mismatchedEntropy[0] = [byte]($mismatchedEntropy[0] -bxor 0x5A)
        Assert-Condition ($mismatchedEntropy[0] -ne $fakeEntropy[0]) 'the mismatched fake entropy must differ from the round-trip entropy.'

        # a throwaway path under the user's temp directory, never the store.
        $tempDir = [System.IO.Path]::GetTempPath()
        $dirTrimChars = [char[]]@([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
        Assert-Condition (($tempDir.TrimEnd($dirTrimChars)) -ne ($storeDir.TrimEnd($dirTrimChars))) ('the round-trip temp directory must differ from the key store directory (' + $tempDir + ' vs ' + $storeDir + ').')
        $tempPath = [System.IO.Path]::Combine($tempDir, ('inkvoice-keys-check-' + [Guid]::NewGuid().ToString('N') + '.bin'))
        Assert-Condition (($tempPath -ne $storePaths[0]) -and ($tempPath -ne $storePaths[1])) 'the round-trip file must never target the real key store.'

        $null = $saveMethodHits[0].Invoke($null, [object[]]@($result, $tempPath, $fakeEntropy))
        Assert-Condition (Test-Path -LiteralPath $tempPath -PathType Leaf) 'Prefs.Save did not create the throwaway round-trip file in the temp directory.'

        # at rest the file must stay protected: no sentinel key in plaintext.
        $cipherBytes = [System.IO.File]::ReadAllBytes($tempPath)
        Assert-Condition ($cipherBytes.Length -gt 0) 'the round-trip file is empty.'
        $sentinelNeedle = [System.Text.Encoding]::ASCII.GetBytes('sk-KEYCHECK')
        $containsSentinel = $false
        for ($scanIndex = 0; $scanIndex -le ($cipherBytes.Length - $sentinelNeedle.Length); $scanIndex++) {
            $scanMatched = $true
            for ($needleIndex = 0; $needleIndex -lt $sentinelNeedle.Length; $needleIndex++) {
                if ($cipherBytes[$scanIndex + $needleIndex] -ne $sentinelNeedle[$needleIndex]) { $scanMatched = $false; break }
            }
            if ($scanMatched) { $containsSentinel = $true; break }
        }
        Assert-Condition (-not $containsSentinel) 'the round-trip file carries a sentinel key in plaintext; the saved store must be DPAPI-protected.'

        $reloaded = $loadMethodHits[0].Invoke($null, [object[]]@($tempPath, $fakeEntropy))
        Assert-Condition ($null -ne $reloaded) 'Prefs.Load returned null for the file Prefs.Save just wrote with the same fake entropy.'
        $reloadedMain = Get-MemberValue $mainMember $reloaded
        $reloadedBackup = Get-MemberValue $backupMember $reloaded
        $reloadedEditor = Get-MemberValue $editorMember $reloaded
        Assert-Condition ($null -ne $reloadedMain) 'the reloaded Prefs lost its Main channel.'
        Assert-Condition ($null -eq $reloadedBackup) 'the reloaded Prefs must keep the closed Backup channel null.'
        Assert-Condition ($null -ne $reloadedEditor) 'the reloaded Prefs lost its Editor channel.'
        Assert-Condition ([string]$reloadedMain.Id -ceq 'bailian') ('round-trip: Main.Id expected bailian, got "' + [string]$reloadedMain.Id + '".')
        Assert-Condition ([string]$reloadedMain.Key -ceq $sentinelFinal) ('round-trip: Main.Key expected the re-filled sentinel, got "' + [string]$reloadedMain.Key + '".')
        Assert-Condition ([string]$reloadedMain.BaseUrl -ceq $fakeCustomUrl) ('round-trip: Main.BaseUrl expected the manually edited address, got "' + [string]$reloadedMain.BaseUrl + '".')
        Assert-Condition ([string]$reloadedMain.Model -ceq $bailianModel) ('round-trip: Main.Model expected the bailian preset, got "' + [string]$reloadedMain.Model + '".')
        Assert-Condition ([string]$reloadedEditor.Id -ceq 'groq') ('round-trip: Editor.Id expected groq, got "' + [string]$reloadedEditor.Id + '".')
        Assert-Condition ([string]$reloadedEditor.Key -ceq $sentinelEditor) ('round-trip: Editor.Key expected its sentinel, got "' + [string]$reloadedEditor.Key + '".')
        Assert-Condition ([string]$reloadedEditor.BaseUrl -ceq $plantedEditorUrl) ('round-trip: Editor.BaseUrl expected the planted preset, got "' + [string]$reloadedEditor.BaseUrl + '".')
        Assert-Condition ([string]$reloadedEditor.Model -ceq $plantedEditorModel) ('round-trip: Editor.Model expected the planted preset, got "' + [string]$reloadedEditor.Model + '".')
        Assert-Condition ([string](Get-MemberValue $workspaceMember $reloaded) -ceq $fakeWorkspace) 'round-trip: Workspace expected the fake workspace.'
        Assert-Condition (-not [bool](Get-MemberValue $liveMember $reloaded)) 'round-trip: Live must stay false.'
        Assert-Condition (-not [bool](Get-MemberValue $polishMember $reloaded)) 'round-trip: Polish must stay false.'

        $mismatchedReload = $loadMethodHits[0].Invoke($null, [object[]]@($tempPath, $mismatchedEntropy))
        Assert-Condition ($null -eq $mismatchedReload) 'Prefs.Load must yield null when the entropy does not match the one protecting the file (the fake entropy must genuinely participate in the protection).'

        # cancel-safety baseline: a full public-member dump of the reloaded
        # Prefs; the reopened dialog must never write back into it.
        $reloadBaseline = Get-PrefsSnapshot -Instance $reloaded

        # reopen: a fresh UniversalDialog built from the reloaded Prefs.
        $dialog2 = $prefCtors[0].Invoke([object[]]@($reloaded))
        Assert-Condition ($null -ne $dialog2) 'UniversalDialog(Prefs) construction from the reloaded Prefs returned null.'
        $bundle2Main = Find-SlotBundle -Dialog $dialog2 -DialogType $dialogType -Token 'main' -Label 'Reopened main slot'
        $bundle2Backup = Find-SlotBundle -Dialog $dialog2 -DialogType $dialogType -Token 'backup' -Label 'Reopened backup slot'
        $bundle2Editor = Find-SlotBundle -Dialog $dialog2 -DialogType $dialogType -Token 'editor' -Label 'Reopened editor slot'
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxBailian) ('reopen: main combo index expected the round-tripped platform (' + $idxBailian + '), got ' + $bundle2Main.Combo.SelectedIndex + '.')
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelFinal) 'reopen: the main key box must carry the round-tripped key.'
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeCustomUrl) 'reopen: the main address must carry the round-tripped address.'
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $bailianModel) 'reopen: the main model must carry the round-tripped model.'
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $closedIndex) 'reopen: the backup combo must sit on the closed entry (the saved backup channel was null).'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq '') 'reopen: the closed backup key box must be empty.'
        Assert-Condition ([string]$bundle2Backup.Url.Text -ceq '') 'reopen: the closed backup address box must be empty.'
        Assert-Condition ([string]$bundle2Backup.Model.Text -ceq '') 'reopen: the closed backup model box must be empty.'
        Assert-Condition ($bundle2Editor.Combo.SelectedIndex -eq $idxGroq) 'reopen: the editor combo index expected the round-tripped platform.'
        Assert-Condition ([string]$bundle2Editor.Key.Text -ceq $sentinelEditor) 'reopen: the editor key box must carry the round-tripped key.'
        Assert-Condition ([string]$bundle2Editor.Url.Text -ceq $plantedEditorUrl) 'reopen: the editor address must carry the round-tripped address.'
        Assert-Condition ([string]$bundle2Editor.Model.Text -ceq $plantedEditorModel) 'reopen: the editor model must carry the round-tripped model.'
        Assert-Condition ($null -eq $dialog2.Result) 'reopen: Result must start null on the reopened dialog.'
        Assert-Condition ($dialog2.DialogResult -eq [System.Windows.Forms.DialogResult]::None) 'reopen: DialogResult must start as None on the reopened dialog.'
        Assert-ColdDisplay -Dialog $dialog2 -When 'after reopening from the reloaded Prefs'
        Write-Pass 'Round-trip and reopen: Result survived Prefs.Save/Prefs.Load at a throwaway temp path behind a fabricated entropy (a mismatched entropy loads nothing, no sentinel appears in plaintext); a second UniversalDialog prefills every slot from the reloaded Prefs.'

        # ---- 14b. reopened dialog: platform memory, address memory, cancel -

        $state2BackupBefore = Get-SlotState $bundle2Backup
        $state2EditorBefore = Get-SlotState $bundle2Editor

        # switching back to the now-inactive planted platform restores the
        # remembered key and the manually typed model: the per-platform
        # memory survived Save/Load and the reopen.
        $bundle2Main.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxSiliconflow) 'the reopened main combo did not accept switching back to the inactive planted platform.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelMain) ('reopened switch back: the remembered key of the inactive platform must be restored (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedMainUrl) ('reopened switch back: the planted platform preset address must be back (expected "' + $plantedMainUrl + '", got "' + [string]$bundle2Main.Url.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeCustomModel) ('reopened switch back: the manually typed model must survive the restart (expected "' + $fakeCustomModel + '", got "' + [string]$bundle2Main.Model.Text + '").')
        Assert-Condition ((Get-ComboItemTexts -Combo $bundle2Main.Model) -ccontains $plantedMainModel) 'the reopened main model dropdown must offer the planted platform preset again.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupBefore) ('the reopened backup slot changed during the platform switch back: before [' + $state2BackupBefore + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorBefore) ('the reopened editor slot changed during the platform switch back: before [' + $state2EditorBefore + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after switching the reopened main platform back'

        # same platform, fresh address: the old key must not travel with it.
        $bundle2Main.Url.Text = $fakeAltUrl
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeAltUrl) 'the reopened main address did not accept the fresh address.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq '') ('a fresh address on the same platform must not carry the old key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeCustomModel) 'a fresh address on the same platform must keep the manually typed model.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupBefore) ('the reopened backup slot changed during the fresh address edit: before [' + $state2BackupBefore + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorBefore) ('the reopened editor slot changed during the fresh address edit: before [' + $state2EditorBefore + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the fresh address edit'

        # returning to the remembered address restores its key.
        $bundle2Main.Url.Text = $plantedMainUrl
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedMainUrl) 'the reopened main address did not accept returning to the preset address.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelMain) ('returning to the remembered address must restore its key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeCustomModel) 'returning to the remembered address must keep the manually typed model.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupBefore) ('the reopened backup slot changed while the address returned: before [' + $state2BackupBefore + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorBefore) ('the reopened editor slot changed while the address returned: before [' + $state2EditorBefore + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after returning to the remembered address'

        # cancel safety: no save path ran, so Result must stay null and the
        # reloaded Prefs the dialog was constructed with must be untouched.
        Assert-Condition ($null -eq $dialog2.Result) 'the reopened dialog assembled a Result without the save path; the cancel path must never produce one.'
        $reloadMainAfter = Get-MemberValue $mainMember $reloaded
        $reloadEditorAfter = Get-MemberValue $editorMember $reloaded
        Assert-Condition ($null -ne $reloadMainAfter) 'the reloaded Prefs lost its Main channel during the reopened edits.'
        Assert-Condition ([string]$reloadMainAfter.Key -ceq $sentinelFinal) 'the reloaded Prefs was mutated during the reopened edits: Main.Key changed.'
        Assert-Condition ($null -eq (Get-MemberValue $backupMember $reloaded)) 'the reloaded Prefs was mutated during the reopened edits: Backup is no longer null.'
        Assert-Condition ($null -ne $reloadEditorAfter) 'the reloaded Prefs lost its Editor channel during the reopened edits.'
        Assert-Condition ([string]$reloadEditorAfter.Key -ceq $sentinelEditor) 'the reloaded Prefs was mutated during the reopened edits: Editor.Key changed.'
        $reloadAfter = Get-PrefsSnapshot -Instance $reloaded
        Assert-Condition ($reloadAfter -ceq $reloadBaseline) ('the reloaded Prefs was mutated by the reopened dialog (public-member dump differs): before [' + $reloadBaseline + '] after [' + $reloadAfter + '].')
        Write-Pass 'Reopened memory and cancel safety: switching back to the inactive platform restores its remembered key and manually typed model; a fresh address drops the key and the remembered address restores it; Result stays null and the source Prefs dump is unchanged.'

        # ---- 14c. reopened dialog: reselect, isolation, cleared-key memory

        $state2MainAt14c = Get-SlotState $bundle2Main
        $state2EditorAt14c = Get-SlotState $bundle2Editor

        # the backup slot was closed before the restart; selecting its
        # former platform back must restore the remembered channel.
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $closedIndex) 'the reopened backup slot must still sit on the closed entry before the reselect.'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq '') 'the closed backup key box must be empty before the reselect.'
        $bundle2Backup.Combo.SelectedIndex = $idxDeepseek
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $idxDeepseek) 'the reopened backup combo did not accept selecting its former platform back.'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq $sentinelBackup) ('reselecting the former backup platform must restore its remembered key (got "' + [string]$bundle2Backup.Key.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Url.Text -ceq $plantedBackupUrl) ('reselecting the former backup platform must restore its preset address (expected "' + $plantedBackupUrl + '", got "' + [string]$bundle2Backup.Url.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Model.Text -ceq $plantedBackupModel) ('reselecting the former backup platform must restore its preset model (expected "' + $plantedBackupModel + '", got "' + [string]$bundle2Backup.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the backup was reselected: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14c) ('the editor slot changed while the backup was reselected: before [' + $state2EditorAt14c + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after reselecting the closed backup platform'

        # three slots on the same platform inherit the shared preset key on
        # first visit without altering the source slot, keep their own purpose
        # default model, and still isolate any slot-specific key override.
        $bundle2Backup.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $idxSiliconflow) 'the backup combo did not accept the same platform as the main slot.'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq $sentinelMain) ('a fresh preset visit on the backup slot must inherit the main slot''s shared key (got "' + [string]$bundle2Backup.Key.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Url.Text -ceq $plantedMainUrl) ('a fresh visit on the backup slot must carry the platform preset address (expected "' + $plantedMainUrl + '", got "' + [string]$bundle2Backup.Url.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Model.Text -ceq $plantedMainModel) ('a fresh visit on the backup slot must carry the platform preset model (expected "' + $plantedMainModel + '", got "' + [string]$bundle2Backup.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the backup visited its platform: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14c) ('the editor slot changed while the backup visited its platform: before [' + $state2EditorAt14c + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the backup visited the main platform'

        # the backup slot types its own distinct key on that platform.
        $bundle2Backup.Key.Text = $sentinelRefill
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq $sentinelRefill) 'the backup slot did not accept its own distinct key.'
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the backup key was typed: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14c) ('the editor slot changed while the backup key was typed: before [' + $state2EditorAt14c + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after typing the backup key'
        $state2BackupTyped = Get-SlotState $bundle2Backup

        # the editor slot visits the same platform fresh as well and inherits
        # the shared preset key without touching the other slots.
        $bundle2Editor.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Editor.Combo.SelectedIndex -eq $idxSiliconflow) 'the editor combo did not accept the same platform as the main slot.'
        Assert-Condition ([string]$bundle2Editor.Key.Text -ceq $sentinelMain) ('a fresh preset visit on the editor slot must inherit the shared preset key (got "' + [string]$bundle2Editor.Key.Text + '").')
        Assert-Condition ([string]$bundle2Editor.Url.Text -ceq $plantedMainUrl) ('a fresh visit on the editor slot must carry the platform preset address (expected "' + $plantedMainUrl + '", got "' + [string]$bundle2Editor.Url.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the editor visited its platform: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupTyped) ('the backup slot changed while the editor visited its platform: before [' + $state2BackupTyped + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the editor visited the main platform'
        $state2EditorSf = Get-SlotState $bundle2Editor

        # the backup slot re-remembers its OWN keys across a switch cycle:
        # its deepseek key first, then its own siliconflow key - never the
        # main slot's remembered one.
        $bundle2Backup.Combo.SelectedIndex = $idxDeepseek
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $idxDeepseek) 'the backup combo did not accept switching back to its former platform.'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq $sentinelBackup) ('the backup slot must restore its own former-platform key (got "' + [string]$bundle2Backup.Key.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Url.Text -ceq $plantedBackupUrl) ('the backup slot must restore its own former-platform address (expected "' + $plantedBackupUrl + '", got "' + [string]$bundle2Backup.Url.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Model.Text -ceq $plantedBackupModel) ('the backup slot must restore its own former-platform model (expected "' + $plantedBackupModel + '", got "' + [string]$bundle2Backup.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the backup switched away: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorSf) ('the editor slot changed while the backup switched away: before [' + $state2EditorSf + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the backup returned to its former platform'

        $bundle2Backup.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Backup.Combo.SelectedIndex -eq $idxSiliconflow) 'the backup combo did not accept returning to the main platform.'
        Assert-Condition ([string]$bundle2Backup.Key.Text -ceq $sentinelRefill) ('the backup slot must re-remember its own typed key on the main platform, not the main slot key (got "' + [string]$bundle2Backup.Key.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Url.Text -ceq $plantedMainUrl) ('the backup slot must keep the platform preset address (expected "' + $plantedMainUrl + '", got "' + [string]$bundle2Backup.Url.Text + '").')
        Assert-Condition ([string]$bundle2Backup.Model.Text -ceq $plantedMainModel) ('the backup slot must keep the platform preset model (expected "' + $plantedMainModel + '", got "' + [string]$bundle2Backup.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Main) -ceq $state2MainAt14c) ('the main slot changed while the backup returned: before [' + $state2MainAt14c + '] after [' + (Get-SlotState $bundle2Main) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorSf) ('the editor slot changed while the backup returned: before [' + $state2EditorSf + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the backup returned to the main platform'
        $state2BackupSf = Get-SlotState $bundle2Backup

        # a manually cleared main key stays cleared across a switch cycle;
        # switching back must never resurrect an older remembered key.
        $bundle2Main.Key.Text = ''
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq '') 'manually clearing the main key failed.'
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedMainUrl) 'manually clearing the main key must leave the address untouched.'
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeCustomModel) 'manually clearing the main key must leave the model untouched.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupSf) ('the backup slot changed while the main key was cleared: before [' + $state2BackupSf + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorSf) ('the editor slot changed while the main key was cleared: before [' + $state2EditorSf + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after manually clearing the main key'

        $bundle2Main.Combo.SelectedIndex = $idxDeepseek
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxDeepseek) 'the main combo did not accept switching away after the key was cleared.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelBackup) ('switching away to deepseek must inherit the active backup slot''s deepseek key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedBackupUrl) ('the fresh away platform must refresh the preset address (expected "' + $plantedBackupUrl + '", got "' + [string]$bundle2Main.Url.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $plantedBackupModel) ('the fresh away platform must refresh the preset model (expected "' + $plantedBackupModel + '", got "' + [string]$bundle2Main.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupSf) ('the backup slot changed while the cleared main switched away: before [' + $state2BackupSf + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorSf) ('the editor slot changed while the cleared main switched away: before [' + $state2EditorSf + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after switching the cleared main slot away'

        $bundle2Main.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxSiliconflow) 'the main combo did not accept switching back after the key was cleared.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq '') ('switching back after a manual clear must stay without a key, never an older remembered one (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedMainUrl) ('switching back must return the platform preset address (expected "' + $plantedMainUrl + '", got "' + [string]$bundle2Main.Url.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupSf) ('the backup slot changed while the cleared main switched back: before [' + $state2BackupSf + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorSf) ('the editor slot changed while the cleared main switched back: before [' + $state2EditorSf + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after switching the cleared main slot back'

        # the cancel-safety contract must survive this extra driving too.
        Assert-Condition ($null -eq $dialog2.Result) 'the reopened dialog assembled a Result during the reselect and isolation driving; the cancel path must never produce one.'
        $reloadAfter14c = Get-PrefsSnapshot -Instance $reloaded
        Assert-Condition ($reloadAfter14c -ceq $reloadBaseline) 'the reloaded Prefs was mutated during the reselect and isolation driving (public-member dump differs from the pre-reopen baseline).'
        Write-Pass 'Reopened reselect, isolation and cleared-key memory: the closed backup reselects its former platform with its remembered channel; three slots on the same platform keep their keys isolated and each slot re-remembers its own; a manually cleared main key stays cleared across a switch cycle; Result stays null and the source Prefs dump is unchanged.'

        # ---- 14d. reopened dialog: a no-blur combo fill survives a switch

        # The address edit below never fires Leave (a programmatic Text set
        # raises TextChanged only; the dialog is never shown, so no focus
        # ever moves), leaving the slot in the unsettled state while a key
        # and a model are typed in. The key edit must settle the combo onto
        # the typed address, so switching the platform away to B and back
        # to A restores exactly that address/key/model - never an older
        # remembered combo, and never with the typed key lost.
        $state2BackupAt14d = Get-SlotState $bundle2Backup
        $state2EditorAt14d = Get-SlotState $bundle2Editor
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxSiliconflow) 'no-blur pre-state: the reopened main slot must sit on the planted platform.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq '') 'no-blur pre-state: the reopened main key must still be empty after the cleared-key cycle.'
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedMainUrl) 'no-blur pre-state: the reopened main address must be the preset.'
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $plantedMainModel) 'no-blur pre-state: the reopened main model must be the preset.'

        # the address edit without any focus loss (no Leave event fires).
        $bundle2Main.Url.Text = $fakeBlurlessUrl
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeBlurlessUrl) 'the no-blur address edit was not accepted.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq '') ('the no-blur address edit must leave the key empty (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $plantedMainModel) 'the no-blur address edit must keep the model.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupAt14d) ('the backup slot changed during the no-blur address edit: before [' + $state2BackupAt14d + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14d) ('the editor slot changed during the no-blur address edit: before [' + $state2EditorAt14d + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the no-blur address edit'

        # typing the key while the combo is still unsettled (no blur ever
        # happened; the key edit itself must settle the combo).
        $bundle2Main.Key.Text = $sentinelBlurless
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelBlurless) 'the no-blur key fill was not accepted.'
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeBlurlessUrl) 'the no-blur key fill must leave the address untouched.'
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $plantedMainModel) 'the no-blur key fill must leave the model untouched.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupAt14d) ('the backup slot changed during the no-blur key fill: before [' + $state2BackupAt14d + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14d) ('the editor slot changed during the no-blur key fill: before [' + $state2EditorAt14d + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the no-blur key fill'

        # typing a custom model on top (model edits never touch the key).
        $bundle2Main.Model.Text = $fakeBlurlessModel
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeBlurlessModel) 'the no-blur model fill was not accepted.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelBlurless) ('the no-blur model fill must keep the typed key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeBlurlessUrl) 'the no-blur model fill must leave the address untouched.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupAt14d) ('the backup slot changed during the no-blur model fill: before [' + $state2BackupAt14d + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14d) ('the editor slot changed during the no-blur model fill: before [' + $state2EditorAt14d + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after the no-blur model fill'

        # switch away to platform B: the unsettled combo must be recorded
        # on the way out (the key edit settled it onto the typed address).
        $bundle2Main.Combo.SelectedIndex = $idxDeepseek
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxDeepseek) 'the main combo did not accept switching away for the no-blur combo.'
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelBackup) ('platform B must inherit the active backup slot''s deepseek key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $plantedBackupUrl) ('platform B must refresh its preset address (expected "' + $plantedBackupUrl + '", got "' + [string]$bundle2Main.Url.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $plantedBackupModel) ('platform B must refresh its preset model (expected "' + $plantedBackupModel + '", got "' + [string]$bundle2Main.Model.Text + '").')
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupAt14d) ('the backup slot changed while the no-blur combo switched away: before [' + $state2BackupAt14d + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14d) ('the editor slot changed while the no-blur combo switched away: before [' + $state2EditorAt14d + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after switching the no-blur combo away'

        # switch back to platform A: the no-blur combo must come back whole.
        $bundle2Main.Combo.SelectedIndex = $idxSiliconflow
        Assert-Condition ($bundle2Main.Combo.SelectedIndex -eq $idxSiliconflow) 'the main combo did not accept switching back to the no-blur platform.'
        Assert-Condition ([string]$bundle2Main.Url.Text -ceq $fakeBlurlessUrl) ('switching back must restore the no-blur edited address (expected "' + $fakeBlurlessUrl + '", got "' + [string]$bundle2Main.Url.Text + '").')
        Assert-Condition ([string]$bundle2Main.Key.Text -ceq $sentinelBlurless) ('switching back must restore the no-blur typed key (got "' + [string]$bundle2Main.Key.Text + '").')
        Assert-Condition ([string]$bundle2Main.Model.Text -ceq $fakeBlurlessModel) ('switching back must restore the no-blur typed model (expected "' + $fakeBlurlessModel + '", got "' + [string]$bundle2Main.Model.Text + '").')
        Assert-Condition ((Get-ComboItemTexts -Combo $bundle2Main.Model) -ccontains $plantedMainModel) 'the main model dropdown must offer the platform preset again after the no-blur restore.'
        Assert-Condition ((Get-SlotState $bundle2Backup) -ceq $state2BackupAt14d) ('the backup slot changed while the no-blur combo switched back: before [' + $state2BackupAt14d + '] after [' + (Get-SlotState $bundle2Backup) + '].')
        Assert-Condition ((Get-SlotState $bundle2Editor) -ceq $state2EditorAt14d) ('the editor slot changed while the no-blur combo switched back: before [' + $state2EditorAt14d + '] after [' + (Get-SlotState $bundle2Editor) + '].')
        Assert-ColdDisplay -Dialog $dialog2 -When 'after switching the no-blur combo back'

        # the cancel-safety contract must survive this driving too.
        Assert-Condition ($null -eq $dialog2.Result) 'the reopened dialog assembled a Result during the no-blur driving; the cancel path must never produce one.'
        $reloadAfter14d = Get-PrefsSnapshot -Instance $reloaded
        Assert-Condition ($reloadAfter14d -ceq $reloadBaseline) 'the reloaded Prefs was mutated during the no-blur driving (public-member dump differs from the pre-reopen baseline).'
        Write-Pass 'No-blur combo memory: a key and model typed after an address edit that never lost focus survive a platform round-trip - switching away and back restores that exact address, key and model; Result stays null and the source Prefs dump is unchanged.'

        # ---- 15. bulk memory round-trip: 260 in, most recent 255 out ----

        # The per-slot combination memory is capped and deduplicated on both
        # the write side (FilterMemory) and the read side (ReadMemory): the
        # same platform + exact address re-entered with new values wins as
        # the most recent entry, and only the most recent 255 combos survive
        # the cap. A raw memory of 260 entries - 258 unique combos plus two
        # updated duplicates at the recent end - is round-tripped through
        # the same throwaway temp path and the same fake entropy as above.
        $memoryArrayType = $channelType.MakeArrayType()
        $mainMemoryMember = Find-ScalarMember $prefsType 'mainmemory' $memoryArrayType
        Assert-Condition ($null -ne $mainMemoryMember) 'Prefs.MainMemory was not found in the assembly; update check-keys.ps1.'

        $bulkTotal = 260
        $bulkUnique = 258
        $bulkKeep = 255
        $bulkDropped = $bulkUnique - $bulkKeep
        $bulkUpdateA = 100
        $bulkUpdateB = 200
        Assert-Condition ($bulkDropped -eq 3) 'internal: 258 unique combos capped at 255 must drop exactly the 3 oldest entries.'

        $bulkUrls = [string[]]@(for ($i = 0; $i -lt $bulkUnique; $i++) {
            ('https://keys-check-bulk' + $i.ToString('d3') + '.example.invalid/v1')
        })
        Assert-Condition ($bulkUrls.Count -eq $bulkUnique) 'internal: the bulk url table must hold one url per unique combo.'

        $bulkRaw = [Array]::CreateInstance($channelType, $bulkTotal)
        for ($i = 0; $i -lt $bulkUnique; $i++) {
            $bulkKey = 'sk-KEYCHECK-BULK-' + $i.ToString('d3') + '-old'
            $bulkModel = 'keys-check-bulk-model-' + $i.ToString('d3') + '-old'
            $bulkRaw.SetValue((New-ChannelInstance $channelType 'siliconflow' $bulkKey $bulkUrls[$i] $bulkModel), $i)
        }
        # two updated duplicates at the recent end: the same platform +
        # exact address as combos 100 and 200, re-entered with new values.
        $bulkRaw.SetValue((New-ChannelInstance $channelType 'siliconflow' ('sk-KEYCHECK-BULK-' + $bulkUpdateA.ToString('d3') + '-new') $bulkUrls[$bulkUpdateA] ('keys-check-bulk-model-' + $bulkUpdateA.ToString('d3') + '-new')), $bulkUnique)
        $bulkRaw.SetValue((New-ChannelInstance $channelType 'siliconflow' ('sk-KEYCHECK-BULK-' + $bulkUpdateB.ToString('d3') + '-new') $bulkUrls[$bulkUpdateB] ('keys-check-bulk-model-' + $bulkUpdateB.ToString('d3') + '-new')), ($bulkUnique + 1))
        Assert-Condition ($bulkRaw.Length -eq $bulkTotal) 'internal: the raw bulk memory must hold 260 entries.'

        $bulkPrefs = New-EmptyInstance $prefsType
        Assert-Condition (Set-PublicMember $bulkPrefs $mainMember.Name (New-ChannelInstance $channelType 'siliconflow' $sentinelMain $plantedMainUrl $plantedMainModel)) 'the Main channel slot on the bulk Prefs is not writable.'
        Assert-Condition (Set-PublicMember $bulkPrefs $workspaceMember.Name $fakeWorkspace) 'the workspace member on the bulk Prefs is not writable.'
        Assert-Condition (Set-PublicMember $bulkPrefs $liveMember.Name $false) 'the Live member on the bulk Prefs is not writable.'
        Assert-Condition (Set-PublicMember $bulkPrefs $polishMember.Name $false) 'the Polish member on the bulk Prefs is not writable.'
        Assert-Condition (Set-PublicMember $bulkPrefs $mainMemoryMember.Name $bulkRaw) 'the MainMemory slot on the bulk Prefs is not writable.'

        # same throwaway temp path and same fake entropy as the first
        # round-trip (reused; the real store and the real DPAPI entropy of
        # the store are never touched).
        $null = $saveMethodHits[0].Invoke($null, [object[]]@($bulkPrefs, $tempPath, $fakeEntropy))
        Assert-Condition (Test-Path -LiteralPath $tempPath -PathType Leaf) 'Prefs.Save did not rewrite the throwaway round-trip file for the bulk memory.'
        Assert-NoSentinelPlaintext -Bytes ([System.IO.File]::ReadAllBytes($tempPath)) -Label 'the bulk round-trip file'
        $bulkReloaded = $loadMethodHits[0].Invoke($null, [object[]]@($tempPath, $fakeEntropy))
        Assert-Condition ($null -ne $bulkReloaded) 'Prefs.Load returned null for the bulk round-trip file.'
        Assert-Condition ($null -eq $loadMethodHits[0].Invoke($null, [object[]]@($tempPath, $mismatchedEntropy))) 'Prefs.Load must still yield nothing for the bulk file under the mismatched entropy.'

        $bulkMemory = Get-MemberValue $mainMemoryMember $bulkReloaded
        Assert-Condition ($null -ne $bulkMemory) 'the reloaded bulk Prefs lost its MainMemory.'
        Assert-Condition ($bulkMemory.Length -eq $bulkKeep) ('the reloaded bulk memory must keep exactly the most recent ' + $bulkKeep + ' entries (raw ' + $bulkTotal + ' with two updated duplicates -> ' + $bulkUnique + ' unique -> capped), got ' + $bulkMemory.Length + '.')

        # expected order: the 3 oldest unique combos are dropped, the old
        # versions of the updated duplicates are superseded, the kept
        # relative order is unchanged and the updated duplicates sit at the
        # tail (the most recent one last).
        $bulkExpected = [string[]]@(
            for ($i = $bulkDropped; $i -lt $bulkUnique; $i++) {
                if ($i -eq $bulkUpdateA -or $i -eq $bulkUpdateB) { continue }
                $bulkUrls[$i]
            }
            $bulkUrls[$bulkUpdateA]
            $bulkUrls[$bulkUpdateB]
        )
        Assert-Condition ($bulkExpected.Count -eq $bulkKeep) 'internal: the expected bulk order must hold exactly 255 urls.'
        for ($i = 0; $i -lt $bulkExpected.Count; $i++) {
            Assert-Condition ([string]$bulkMemory[$i].BaseUrl -ceq $bulkExpected[$i]) ('bulk memory entry ' + $i + ' expected url "' + $bulkExpected[$i] + '", got "' + [string]$bulkMemory[$i].BaseUrl + '".')
        }

        # the oldest kept entry keeps its original values.
        Assert-Condition ([string]$bulkMemory[0].Key -ceq ('sk-KEYCHECK-BULK-' + $bulkDropped.ToString('d3') + '-old')) ('the oldest kept bulk entry must keep its original key (got "' + [string]$bulkMemory[0].Key + '").')
        Assert-Condition ([string]$bulkMemory[0].Model -ceq ('keys-check-bulk-model-' + $bulkDropped.ToString('d3') + '-old')) 'the oldest kept bulk entry must keep its original model.'

        # an untouched middle entry keeps its original values.
        $bulkMiddle = @($bulkMemory | Where-Object { [string]$_.BaseUrl -ceq $bulkUrls[150] })
        Assert-Condition ($bulkMiddle.Count -eq 1) ('the untouched middle combo must appear exactly once in the kept memory (found ' + $bulkMiddle.Count + ').')
        Assert-Condition ([string]$bulkMiddle[0].Key -ceq 'sk-KEYCHECK-BULK-150-old') ('the untouched middle combo must keep its original key (got "' + [string]$bulkMiddle[0].Key + '").')
        Assert-Condition ([string]$bulkMiddle[0].Model -ceq 'keys-check-bulk-model-150-old') 'the untouched middle combo must keep its original model.'

        # the updated duplicates win with their new values and sit at the tail.
        $bulkTailA = $bulkMemory[$bulkKeep - 2]
        $bulkTailB = $bulkMemory[$bulkKeep - 1]
        Assert-Condition ([string]$bulkTailA.BaseUrl -ceq $bulkUrls[$bulkUpdateA]) 'bulk tail-1 must be the updated duplicate of combo 100.'
        Assert-Condition ([string]$bulkTailA.Key -ceq ('sk-KEYCHECK-BULK-' + $bulkUpdateA.ToString('d3') + '-new')) ('the updated duplicate of combo 100 must win with its new key (got "' + [string]$bulkTailA.Key + '").')
        Assert-Condition ([string]$bulkTailA.Model -ceq ('keys-check-bulk-model-' + $bulkUpdateA.ToString('d3') + '-new')) 'the updated duplicate of combo 100 must win with its new model.'
        Assert-Condition ([string]$bulkTailB.BaseUrl -ceq $bulkUrls[$bulkUpdateB]) 'the bulk tail (most recent) must be the updated duplicate of combo 200.'
        Assert-Condition ([string]$bulkTailB.Key -ceq ('sk-KEYCHECK-BULK-' + $bulkUpdateB.ToString('d3') + '-new')) ('the updated duplicate of combo 200 must win with its new key (got "' + [string]$bulkTailB.Key + '").')
        Assert-Condition ([string]$bulkTailB.Model -ceq ('keys-check-bulk-model-' + $bulkUpdateB.ToString('d3') + '-new')) 'the updated duplicate of combo 200 must win with its new model.'

        # no combo appears twice; the dropped oldest entries never come back.
        foreach ($comboUrl in @($bulkUrls[$bulkUpdateA], $bulkUrls[$bulkUpdateB])) {
            $comboHits = @($bulkMemory | Where-Object { [string]$_.BaseUrl -ceq $comboUrl })
            Assert-Condition ($comboHits.Count -eq 1) ('an updated combo must appear exactly once in the kept memory (found ' + $comboHits.Count + ' for ' + $comboUrl + ').')
        }
        for ($i = 0; $i -lt $bulkDropped; $i++) {
            $droppedHits = @($bulkMemory | Where-Object { [string]$_.BaseUrl -ceq $bulkUrls[$i] })
            Assert-Condition ($droppedHits.Count -eq 0) ('the dropped oldest entry ' + $i + ' must not survive the cap (found ' + $droppedHits.Count + ').')
        }
        Write-Pass 'Bulk memory round-trip: 260 raw entries with two updated duplicates come back as exactly the most recent 255 - the 3 oldest unique combos are dropped, the updated duplicates win with their new key and model at the tail, the kept order is unchanged and no combo appears twice; the rewritten file stays DPAPI-protected behind the reused fake entropy (a mismatched entropy still loads nothing).'

        # ---- 16. ApplyModelList backfill + selection -> save -> read-back --

        # A short independent case on a third dialog built from the pristine
        # fake Prefs: every group's model row is backfilled through the
        # private ApplyModelList - the pure-local apply step the /models
        # fetch hands its results to, invoked here directly so no request is
        # ever dispatched (FetchModelList is never called) - one backfilled
        # entry is selected per group, the save path assembles the Result,
        # and a temp-path DPAPI round-trip behind the reused fake entropy
        # must return every group's sentinel key together with the selected
        # model.
        $dialog3 = $prefCtors[0].Invoke([object[]]@($prefs))
        Assert-Condition ($null -ne $dialog3) 'UniversalDialog(Prefs) construction for the ApplyModelList case returned null.'
        $bundle3Main = Find-SlotBundle -Dialog $dialog3 -DialogType $dialogType -Token 'main' -Label 'ApplyList main slot'
        $bundle3Backup = Find-SlotBundle -Dialog $dialog3 -DialogType $dialogType -Token 'backup' -Label 'ApplyList backup slot'
        $bundle3Editor = Find-SlotBundle -Dialog $dialog3 -DialogType $dialogType -Token 'editor' -Label 'ApplyList editor slot'
        Assert-Condition ($bundle3Main.Combo.SelectedIndex -eq $idxSiliconflow) 'ApplyList prefill: the main combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle3Main.Key.Text -ceq $sentinelMain) 'ApplyList prefill: the main key must carry the planted sentinel.'
        Assert-Condition ($bundle3Backup.Combo.SelectedIndex -eq $idxDeepseek) 'ApplyList prefill: the backup combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle3Backup.Key.Text -ceq $sentinelBackup) 'ApplyList prefill: the backup key must carry the planted sentinel.'
        Assert-Condition ($bundle3Editor.Combo.SelectedIndex -eq $idxGroq) 'ApplyList prefill: the editor combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle3Editor.Key.Text -ceq $sentinelEditor) 'ApplyList prefill: the editor key must carry the planted sentinel.'

        $modelWiresField = $dialogType.GetField('modelWires', [Reflection.BindingFlags]'Instance,NonPublic')
        Assert-Condition ($null -ne $modelWiresField) 'UniversalDialog no longer declares the model-wire list modelWires; update check-keys.ps1.'
        $wireList = [System.Collections.IList]$modelWiresField.GetValue($dialog3)
        Assert-Condition ($wireList.Count -eq 4) ('expected four model wires (main/backup/editor/backup2), found ' + $wireList.Count + '.')
        $secondBundle = Find-SlotBundle -Dialog $dialog3 -DialogType $dialogType -Token 'backup2' -Label 'Second backup'
        Assert-Condition ($secondBundle.Combo.SelectedIndex -eq $closedIndex) 'second backup must default to closed.'
        $applyListMethod = $dialogType.GetMethod('ApplyModelList', [Reflection.BindingFlags]'Instance,NonPublic')
        Assert-Condition ($null -ne $applyListMethod) 'UniversalDialog no longer declares the private ApplyModelList(ModelWire, string[]) apply step; update check-keys.ps1.'
        $publicInstanceFlags = [Reflection.BindingFlags]'Instance,Public'
        $wireSlotField = $wireList[0].GetType().GetField('slot', $publicInstanceFlags)
        Assert-Condition ($null -ne $wireSlotField) 'ModelWire.slot was not found in the assembly.'
        $slotModelField = $wireSlotField.GetValue($wireList[0]).GetType().GetField('Model', $publicInstanceFlags)
        Assert-Condition ($null -ne $slotModelField) 'the Slot type does not expose its Model control.'

        # backfill + select per group; the main list carries a duplicate and
        # an empty entry so ApplyModelList's local cleaning is covered too.
        $applyGroups = @(
            [pscustomobject]@{ Label = 'main';   WireIndex = 0; Bundle = $bundle3Main;   Sentinel = $sentinelMain;   Models = [string[]]@('keys-check-apply-main-a', 'keys-check-apply-main-b', 'keys-check-apply-main-b', ''); Items = [string[]]@('keys-check-apply-main-a', 'keys-check-apply-main-b'); Pick = 1 }
            [pscustomobject]@{ Label = 'backup'; WireIndex = 1; Bundle = $bundle3Backup; Sentinel = $sentinelBackup; Models = [string[]]@('keys-check-apply-backup-a', 'keys-check-apply-backup-b'); Items = [string[]]@('keys-check-apply-backup-a', 'keys-check-apply-backup-b'); Pick = 1 }
            [pscustomobject]@{ Label = 'editor'; WireIndex = 2; Bundle = $bundle3Editor; Sentinel = $sentinelEditor; Models = [string[]]@('keys-check-apply-editor-a', 'keys-check-apply-editor-b'); Items = [string[]]@('keys-check-apply-editor-a', 'keys-check-apply-editor-b'); Pick = 1 }
        )
        foreach ($applyGroup in $applyGroups) {
            $groupWire = $wireList[$applyGroup.WireIndex]
            $groupWireModel = $slotModelField.GetValue($wireSlotField.GetValue($groupWire))
            Assert-Condition ($groupWireModel -eq $applyGroup.Bundle.Model) ('the model-wire order no longer matches the slot order for the ' + $applyGroup.Label + ' group.')
            $null = $applyListMethod.Invoke($dialog3, [object[]]@($groupWire, $applyGroup.Models))
            $groupItems = Get-ComboItemTexts -Combo $applyGroup.Bundle.Model
            Assert-Condition (($groupItems -join '|') -ceq ($applyGroup.Items -join '|')) ('the ' + $applyGroup.Label + ' model row was not backfilled with the cleaned candidate list (expected [' + ($applyGroup.Items -join '|') + '], got [' + ($groupItems -join '|') + ']).')
            $applyGroup.Bundle.Model.SelectedIndex = $applyGroup.Pick
            Assert-Condition ([string]$applyGroup.Bundle.Model.Text -ceq $applyGroup.Items[$applyGroup.Pick]) ('the ' + $applyGroup.Label + ' group did not select the backfilled entry (expected "' + $applyGroup.Items[$applyGroup.Pick] + '", got "' + [string]$applyGroup.Bundle.Model.Text + '").')
            Assert-Condition ([string]$applyGroup.Bundle.Key.Text -ceq $applyGroup.Sentinel) ('selecting a backfilled model must keep the ' + $applyGroup.Label + ' key (got "' + [string]$applyGroup.Bundle.Key.Text + '").')
        }
        Assert-ColdDisplay -Dialog $dialog3 -When 'after the ApplyModelList backfill and selection'

        # the save path (same private OnOkClick as above, no PerformClick).
        $null = $okHandler.Invoke($dialog3, [object[]]@($dialog3, [EventArgs]::Empty))
        $result3 = $dialog3.Result
        Assert-Condition ($null -ne $result3) 'the ApplyModelList save path did not assemble a Result.'
        Assert-Condition ($dialog3.DialogResult -eq [System.Windows.Forms.DialogResult]::OK) 'the ApplyModelList save path did not set DialogResult.OK.'
        Assert-ColdDisplay -Dialog $dialog3 -When 'after the ApplyModelList save path'

        # temp-path DPAPI round-trip behind the reused fake entropy.
        $null = $saveMethodHits[0].Invoke($null, [object[]]@($result3, $tempPath, $fakeEntropy))
        Assert-NoSentinelPlaintext -Bytes ([System.IO.File]::ReadAllBytes($tempPath)) -Label 'the ApplyModelList round-trip file'
        $reload3 = $loadMethodHits[0].Invoke($null, [object[]]@($tempPath, $fakeEntropy))
        Assert-Condition ($null -ne $reload3) 'Prefs.Load returned null for the ApplyModelList round-trip file.'

        $roundTripGroups = @(
            [pscustomobject]@{ Label = 'main';   Channel = (Get-MemberValue $mainMember $reload3);   Sentinel = $sentinelMain;   Model = 'keys-check-apply-main-b' }
            [pscustomobject]@{ Label = 'backup'; Channel = (Get-MemberValue $backupMember $reload3); Sentinel = $sentinelBackup; Model = 'keys-check-apply-backup-b' }
            [pscustomobject]@{ Label = 'editor'; Channel = (Get-MemberValue $editorMember $reload3); Sentinel = $sentinelEditor; Model = 'keys-check-apply-editor-b' }
        )
        foreach ($rtGroup in $roundTripGroups) {
            Assert-Condition ($null -ne $rtGroup.Channel) ('ApplyModelList round-trip: the ' + $rtGroup.Label + ' channel is null.')
            Assert-Condition ([string]$rtGroup.Channel.Key -ceq $rtGroup.Sentinel) ('ApplyModelList round-trip: the ' + $rtGroup.Label + ' key expected its sentinel, got "' + [string]$rtGroup.Channel.Key + '".')
            Assert-Condition ([string]$rtGroup.Channel.Model -ceq $rtGroup.Model) ('ApplyModelList round-trip: the ' + $rtGroup.Label + ' model expected the selected entry "' + $rtGroup.Model + '", got "' + [string]$rtGroup.Channel.Model + '".')
        }
        Write-Pass 'ApplyModelList backfill: every group model row backfilled through the private local apply step (duplicates and empty entries cleaned) carries its selected entry through the save path and the temp-path DPAPI round-trip - each group keeps its sentinel key and comes back with the selected model; no request was ever dispatched.'

        # ---- 17. blank fresh platforms: presets save, custom is refused --

        # A fourth dialog from the pristine fake Prefs. The model rows of
        # both openai groups are actively cleared right before the save,
        # so the Result's preset models can only come from save-time
        # defaulting: the main route must land on the transcription
        # preset, the editor on the chat preset of the same platform,
        # and the fixed DeepSeek dictation model on the backup stays
        # unchanged. A custom main route with a valid loopback address
        # and a fake key but a blank model (custom carries no preset
        # model to default the blank to) must be refused without a Result.
        $idxOpenai = -1
        $idxCustom = -1
        for ($i = 0; $i -lt $providerIds.Length; $i++) {
            if ($providerIds[$i] -ceq 'openai') { $idxOpenai = $i }
            if ($providerIds[$i] -ceq 'custom') { $idxCustom = $i }
        }
        Assert-Condition ($idxOpenai -ge 0) "Prefs.ProviderIds does not contain 'openai'."
        Assert-Condition ($idxCustom -ge 0) "Prefs.ProviderIds does not contain 'custom'."
        $chatModelMethod = $prefsType.GetMethod('DefaultChatModel', [Reflection.BindingFlags]'Static,Public')
        Assert-Condition ($null -ne $chatModelMethod) 'Prefs.DefaultChatModel was not found in the assembly.'
        $openaiUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('openai'))
        $openaiModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('openai'))
        $openaiChatModel = [string]$chatModelMethod.Invoke($null, [object[]]@('openai'))
        Assert-Condition ($openaiUrl.Length -gt 0 -and $openaiModel.Length -gt 0 -and $openaiChatModel.Length -gt 0) 'the openai platform must carry non-empty presets for this case.'
        Assert-Condition ($openaiChatModel -cne $openaiModel) 'the openai chat preset must differ from its transcription preset (the per-slot default contrast).'
        $customPresetUrl = [string]$defaultUrlMethod.Invoke($null, [object[]]@('custom'))
        $customPresetModel = [string]$defaultModelMethod.Invoke($null, [object[]]@('custom'))
        Assert-Condition ($customPresetUrl.Length -eq 0 -and $customPresetModel.Length -eq 0) 'the custom platform must carry empty presets (a blank custom main route cannot save).'

        $dialog4 = $prefCtors[0].Invoke([object[]]@($prefs))
        Assert-Condition ($null -ne $dialog4) 'UniversalDialog(Prefs) construction for the blank-save case returned null.'
        $bundle4Main = Find-SlotBundle -Dialog $dialog4 -DialogType $dialogType -Token 'main' -Label 'BlankSave main slot'
        $bundle4Backup = Find-SlotBundle -Dialog $dialog4 -DialogType $dialogType -Token 'backup' -Label 'BlankSave backup slot'
        $bundle4Editor = Find-SlotBundle -Dialog $dialog4 -DialogType $dialogType -Token 'editor' -Label 'BlankSave editor slot'
        Assert-Condition ($bundle4Main.Combo.SelectedIndex -eq $idxSiliconflow) 'BlankSave prefill: the main combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle4Main.Key.Text -ceq $sentinelMain) 'BlankSave prefill: the main key must carry the planted sentinel.'
        Assert-Condition ($bundle4Backup.Combo.SelectedIndex -eq $idxDeepseek) 'BlankSave prefill: the backup combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle4Backup.Key.Text -ceq $sentinelBackup) 'BlankSave prefill: the backup key must carry the planted sentinel.'
        Assert-Condition ([string]$bundle4Backup.Model.Text -ceq $plantedBackupModel) 'BlankSave prefill: the backup model must carry the fixed DeepSeek preset.'
        Assert-Condition ($bundle4Editor.Combo.SelectedIndex -eq $idxGroq) 'BlankSave prefill: the editor combo must sit on the planted platform.'
        Assert-Condition ([string]$bundle4Editor.Key.Text -ceq $sentinelEditor) 'BlankSave prefill: the editor key must carry the planted sentinel.'
        $state4BackupPrefill = Get-SlotState $bundle4Backup

        # a custom main route with a valid loopback address and a fake key
        # but a blank model must be refused: custom carries no preset model
        # to default the blank to (no Result, no DialogResult, a warning).
        # The key and the address are deliberately valid - exact loopback
        # HTTP, as Channel.ValidateBaseUrl accepts - so only the blank
        # model can be the cause of a refusal. The address is filled
        # before the key: a fresh unmatched address clears the key.
        $fakeLoopbackUrl = 'http://127.0.0.1/keys-check/v1'
        $bundle4Main.Combo.SelectedIndex = $idxCustom
        Assert-Condition ($bundle4Main.Combo.SelectedIndex -eq $idxCustom) 'the main combo did not accept the blank custom platform.'
        Assert-Condition ([string]$bundle4Main.Key.Text -ceq '') 'the blank custom main route must start with an empty key.'
        Assert-Condition ([string]$bundle4Main.Url.Text -ceq '') 'the blank custom main route must stay without a preset address.'
        Assert-Condition ([string]$bundle4Main.Model.Text -ceq '') 'the blank custom main route must stay without a preset model.'
        $bundle4Main.Url.Text = $fakeLoopbackUrl
        Assert-Condition ([string]$bundle4Main.Url.Text -ceq $fakeLoopbackUrl) 'the custom main route did not accept its valid loopback address.'
        $bundle4Main.Key.Text = $sentinelRefill
        Assert-Condition ([string]$bundle4Main.Key.Text -ceq $sentinelRefill) 'the custom main route did not accept its fake key.'
        Assert-Condition ([string]$bundle4Main.Model.Text -ceq '') 'only the custom model may stay blank (its key and address are valid).'
        $null = $okHandler.Invoke($dialog4, [object[]]@($dialog4, [EventArgs]::Empty))
        Assert-Condition ($null -eq $dialog4.Result) 'a custom main route with a valid key and address but a blank model must be refused: the save path assembled a Result.'
        Assert-Condition ($dialog4.DialogResult -eq [System.Windows.Forms.DialogResult]::None) 'a refused save must not set DialogResult.'
        $blankWarning = ''
        if ($null -ne $statusField) {
            $blankStatusLabel = $statusField.GetValue($dialog4)
            if ($null -ne $blankStatusLabel) { $blankWarning = [string]$blankStatusLabel.Text }
        }
        Assert-Condition ($blankWarning.Length -gt 0) 'a refused save must leave a validation warning on the status line.'
        Assert-ColdDisplay -Dialog $dialog4 -When 'after the refused custom save'

        # fresh never-carried platforms first (their preset prefill is
        # asserted), then both model rows are actively cleared right
        # before the save: the Result must still carry each slot's preset
        # default - transcription for the main route, chat for the
        # editor - and the fixed DeepSeek backup model never changes.
        $bundle4Main.Combo.SelectedIndex = $idxOpenai
        Assert-Condition ($bundle4Main.Combo.SelectedIndex -eq $idxOpenai) 'the main combo did not accept the fresh openai platform.'
        Assert-Condition ([string]$bundle4Main.Url.Text -ceq $openaiUrl) ('the fresh main platform must prefill its preset address (expected "' + $openaiUrl + '", got "' + [string]$bundle4Main.Url.Text + '").')
        Assert-Condition ([string]$bundle4Main.Model.Text -ceq $openaiModel) ('the fresh main platform must prefill its transcription preset model (expected "' + $openaiModel + '", got "' + [string]$bundle4Main.Model.Text + '").')
        $bundle4Main.Key.Text = $sentinelRefill
        Assert-Condition ([string]$bundle4Main.Key.Text -ceq $sentinelRefill) 'the fresh main platform did not accept its key.'
        $bundle4Main.Model.Text = ''
        Assert-Condition ([string]$bundle4Main.Model.Text -ceq '') 'clearing the main model row before the save failed.'
        Assert-Condition ([string]$bundle4Main.Key.Text -ceq $sentinelRefill) 'clearing the main model row must keep the typed key.'
        $bundle4Editor.Combo.SelectedIndex = $idxOpenai
        Assert-Condition ($bundle4Editor.Combo.SelectedIndex -eq $idxOpenai) 'the editor combo did not accept the fresh openai platform.'
        Assert-Condition ([string]$bundle4Editor.Url.Text -ceq $openaiUrl) 'the fresh editor platform must prefill its preset address.'
        Assert-Condition ([string]$bundle4Editor.Model.Text -ceq $openaiChatModel) ('the fresh editor platform must prefill its chat preset model, not the transcription one (expected "' + $openaiChatModel + '", got "' + [string]$bundle4Editor.Model.Text + '").')
        $bundle4Editor.Key.Text = $sentinelFinal
        Assert-Condition ([string]$bundle4Editor.Key.Text -ceq $sentinelFinal) 'the fresh editor platform did not accept its key.'
        $bundle4Editor.Model.Text = ''
        Assert-Condition ([string]$bundle4Editor.Model.Text -ceq '') 'clearing the editor model row before the save failed.'
        Assert-Condition ([string]$bundle4Editor.Key.Text -ceq $sentinelFinal) 'clearing the editor model row must keep the typed key.'
        Assert-Condition ((Get-SlotState $bundle4Backup) -ceq $state4BackupPrefill) ('the backup slot changed during the fresh-platform driving: before [' + $state4BackupPrefill + '] after [' + (Get-SlotState $bundle4Backup) + '].')
        Assert-ColdDisplay -Dialog $dialog4 -When 'after the fresh-platform driving'

        # both model rows must still be blank at the very moment of the
        # save, so the Result's preset models can only be save-time
        # defaults - never leftovers of the switch prefill.
        Assert-Condition ([string]$bundle4Main.Model.Text -ceq '') 'the main model row must still be blank at the save.'
        Assert-Condition ([string]$bundle4Editor.Model.Text -ceq '') 'the editor model row must still be blank at the save.'
        $null = $okHandler.Invoke($dialog4, [object[]]@($dialog4, [EventArgs]::Empty))
        $result4 = $dialog4.Result
        Assert-Condition ($null -ne $result4) 'the fresh-platform save path did not assemble a Result.'
        Assert-Condition ($dialog4.DialogResult -eq [System.Windows.Forms.DialogResult]::OK) 'the fresh-platform save path did not set DialogResult.OK.'
        $result4Main = Get-MemberValue $mainMember $result4
        $result4Backup = Get-MemberValue $backupMember $result4
        $result4Editor = Get-MemberValue $editorMember $result4
        Assert-Condition ($null -ne $result4Main) 'the blank-save Result.Main is null.'
        Assert-Condition ([string]$result4Main.Id -ceq 'openai') ('Result.Main.Id expected the fresh platform openai, got "' + [string]$result4Main.Id + '".')
        Assert-Condition ([string]$result4Main.Key -ceq $sentinelRefill) 'Result.Main.Key expected the typed sentinel.'
        Assert-Condition ([string]$result4Main.BaseUrl -ceq $openaiUrl) ('Result.Main.BaseUrl expected the preset default, got "' + [string]$result4Main.BaseUrl + '".')
        Assert-Condition ([string]$result4Main.Model -ceq $openaiModel) ('Result.Main.Model expected the transcription preset default, got "' + [string]$result4Main.Model + '".')
        Assert-Condition ($null -ne $result4Backup) 'the blank-save Result.Backup is null.'
        Assert-Condition ([string]$result4Backup.Id -ceq 'deepseek') 'Result.Backup.Id expected the untouched deepseek.'
        Assert-Condition ([string]$result4Backup.Key -ceq $sentinelBackup) 'Result.Backup.Key expected its untouched sentinel.'
        Assert-Condition ([string]$result4Backup.BaseUrl -ceq $plantedBackupUrl) 'Result.Backup.BaseUrl expected the planted preset.'
        Assert-Condition ([string]$result4Backup.Model -ceq $plantedBackupModel) ('the fixed DeepSeek dictation model must stay unchanged (expected "' + $plantedBackupModel + '", got "' + [string]$result4Backup.Model + '").')
        Assert-Condition ($null -ne $result4Editor) 'the blank-save Result.Editor is null.'
        Assert-Condition ([string]$result4Editor.Id -ceq 'openai') 'Result.Editor.Id expected the fresh platform openai.'
        Assert-Condition ([string]$result4Editor.Key -ceq $sentinelFinal) 'Result.Editor.Key expected the typed sentinel.'
        Assert-Condition ([string]$result4Editor.BaseUrl -ceq $openaiUrl) 'Result.Editor.BaseUrl expected the preset default.'
        Assert-Condition ([string]$result4Editor.Model -ceq $openaiChatModel) ('Result.Editor.Model expected the chat preset default, got "' + [string]$result4Editor.Model + '".')
        Assert-ColdDisplay -Dialog $dialog4 -When 'after the blank-platform save'
        Write-Pass 'Blank model rows at save: with both openai model rows actively cleared, the saved Result still carries each slot''s preset default (transcription for the main route, chat for the editor) and the fixed DeepSeek backup model stays unchanged; a custom main route with a valid loopback address and a fake key but a blank model is refused without a Result and leaves a validation warning.'

        $exitCode = 0
    }
    catch {
        $ex = $_.Exception
        [Console]::Error.WriteLine('KEYS CHECK FAILED: ' + $ex.Message)
        if ($null -ne $ex.InnerException) {
            [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.Message)
            if ($null -ne $ex.InnerException.InnerException) {
                [Console]::Error.WriteLine('CAUSE: ' + $ex.InnerException.InnerException.Message)
            }
        }
        $exitCode = 1
    }
    finally {
        # destroy every dialog even when a check fails (Dispose is idempotent)
        foreach ($victim in @($dialog, $dialog2, $dialog3, $dialog4)) {
            if ($null -eq $victim) { continue }
            try { $victim.Dispose() } catch { $disposeFailures += ('first Dispose on UniversalDialog: ' + $_.Exception.Message) }
            try { $victim.Dispose() } catch { $disposeFailures += ('second Dispose on UniversalDialog: ' + $_.Exception.Message) }
        }
        # remove the throwaway round-trip artefacts (best effort)
        if ($null -ne $tempPath) {
            foreach ($tempArtefact in @($tempPath, ($tempPath + '.tmp'))) {
                try {
                    if (Test-Path -LiteralPath $tempArtefact -PathType Leaf) {
                        Remove-Item -LiteralPath $tempArtefact -Force
                    }
                } catch { }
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
            if ($null -ne $dialog2) { Assert-Condition $dialog2.IsDisposed 'the reopened UniversalDialog was not disposed.' }
            if ($null -ne $dialog3) { Assert-Condition $dialog3.IsDisposed 'the ApplyModelList UniversalDialog was not disposed.' }
            if ($null -ne $dialog4) { Assert-Condition $dialog4.IsDisposed 'the blank-save UniversalDialog was not disposed.' }
            Write-Pass 'Destroyed: Dispose() called twice on every dialog; IsDisposed is true.'
        } catch {
            [Console]::Error.WriteLine('KEYS CHECK FAILED: ' + $_.Exception.Message)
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
        [Console]::Error.WriteLine('KEYS CHECK FAILED: ' + $_.Exception.Message)
        $exitCode = 1
    }

    try {
        if ($null -ne $tempPath) {
            Assert-Condition (-not (Test-Path -LiteralPath $tempPath -PathType Leaf)) ('the throwaway round-trip file was not removed: ' + $tempPath)
            Assert-Condition (-not (Test-Path -LiteralPath ($tempPath + '.tmp') -PathType Leaf)) ('the throwaway round-trip leftover was not removed: ' + $tempPath + '.tmp')
            if ($exitCode -eq 0) {
                Write-Pass 'Temp round-trip artefacts removed; nothing is left behind in the temp directory.'
            }
        }
    } catch {
        [Console]::Error.WriteLine('KEYS CHECK FAILED: ' + $_.Exception.Message)
        $exitCode = 1
    }

    if ($exitCode -eq 0) {
        [Console]::WriteLine('KEYS CHECK OK (no window shown, no shell or child process, no network; the key store is never read or written; the round-trip file lives under the temp directory behind a fake entropy and is removed).')
    }
    return $exitCode
}

# ---- entry point ----------------------------------------------------------

$scriptExe = Join-Path (Join-Path $PSScriptRoot 'dist') 'InkVoice.exe'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    [Console]::Error.WriteLine('KEYS CHECK FAILED: run this check under 64-bit Windows PowerShell (powershell.exe); PowerShell 7 cannot load the .NET Framework assembly.')
    exit 1
}
if (-not [Environment]::Is64BitProcess) {
    [Console]::Error.WriteLine('KEYS CHECK FAILED: run this check from 64-bit Windows PowerShell to load the x64 assembly.')
    exit 1
}

if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
    # MTA host: re-run the check body on a dedicated in-process STA runspace.
    # No shell and no child process is launched.
    $runspace = $null
    $engine = $null
    try {
        $definition = ${function:Invoke-KeysCheck}.ToString()
        $wrapped = 'function Invoke-KeysCheck {' + $definition + "`n}"
        $runspace = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace()
        $runspace.ApartmentState = [System.Threading.ApartmentState]::STA
        $runspace.ThreadOptions = [System.Management.Automation.Runspaces.RunspaceThreadOptions]::ReuseThread
        $runspace.Open()
        $engine = [System.Management.Automation.PowerShell]::Create()
        $engine.Runspace = $runspace
        $quotedPath = "'" + $scriptExe.Replace("'", "''") + "'"
        $null = $engine.AddScript($wrapped + "`nInvoke-KeysCheck -ExePath " + $quotedPath)
        $results = @($engine.Invoke())
        if ($engine.HadErrors) {
            foreach ($errorRecord in $engine.Streams.Error) {
                [Console]::Error.WriteLine('STA RUNSPACE ERROR: ' + $errorRecord.ToString())
            }
            exit 1
        }
        if ($results.Count -lt 1) {
            [Console]::Error.WriteLine('KEYS CHECK FAILED: the STA runspace returned no exit code.')
            exit 1
        }
        exit ([int]$results[0])
    }
    catch {
        [Console]::Error.WriteLine('KEYS CHECK FAILED: could not run the check on an in-process STA runspace: ' + $_.Exception.Message)
        exit 1
    }
    finally {
        if ($null -ne $engine) { $engine.Dispose() }
        if ($null -ne $runspace) { $runspace.Dispose() }
    }
}

exit (Invoke-KeysCheck -ExePath $scriptExe)
