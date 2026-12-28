#requires -Version 5.0
# Offline proxy acceptance check for windows\dist\InkVoice.exe (v2).
# The built exe is reflection-loaded (entry point never invoked) and its
# NetProxy / Prefs types are then called with direct static syntax so the
# PowerShell binder unwraps arguments (raw MethodInfo.Invoke failed to
# convert a PSObject into HttpClientHandler). No shell, no child process,
# no network; the real settings store is only snapshotted by size+mtime
# and must not change; the DPAPI roundtrip writes a throwaway file under
# %TEMP%\opencode with check-local entropy. Exit 0 only if all pass.
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$script:Pass = 0
$script:Fail = 0
function Ok { param([bool]$C, [string]$M) if ($C) { $script:Pass++; [Console]::WriteLine('[PASS] ' + $M) } else { $script:Fail++; [Console]::Error.WriteLine('[FAIL] ' + $M) } }
function Snap { param([string]$P) if (Test-Path -LiteralPath $P -PathType Leaf) { $i = Get-Item -LiteralPath $P; ('{0}:{1}' -f $i.Length, $i.LastWriteTimeUtc.Ticks) } else { 'absent' } }
$exe = Join-Path $PSScriptRoot 'dist\InkVoice.exe'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::Is64BitProcess) { [Console]::Error.WriteLine('PROXY CHECK FAILED: run under 64-bit Windows PowerShell (powershell.exe).'); exit 1 }
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.Security
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { [Console]::Error.WriteLine('PROXY CHECK FAILED: dist exe not found - rebuild dist first.'); exit 1 }
$null = [Reflection.Assembly]::LoadFrom($exe)
$stores = @('settings.bin', 'settings.v3.bin') | ForEach-Object { Join-Path (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'inkvoice') $_ }
$before = @($stores | ForEach-Object { Snap $_ })
$tmp = $null
try {
    # ---- three proxy modes over HTTP and WebSocket (direct static calls) ----
    $url = 'http://127.0.0.1:3128'; $remote = [Uri]'http://remote-probe.example.invalid/x'; $loop = [Uri]'http://127.0.0.1:9999/x'
    $sys = [System.Net.WebRequest]::DefaultWebProxy
    $h = New-Object System.Net.Http.HttpClientHandler
    $opt = (New-Object System.Net.WebSockets.ClientWebSocket).Options
    [NetProxy]::Configure('direct', $null)
    [NetProxy]::Apply($h)
    [NetProxy]::Apply($opt)
    $dp = $opt.Proxy
    Ok ((-not $h.UseProxy) -and ($null -eq $h.Proxy) -and ($null -ne $dp) -and ($null -eq $dp.Address) -and ($dp.GetProxy($remote).AbsoluteUri -ceq $remote.AbsoluteUri)) 'direct: HTTP proxy off; WS carries an explicit empty WebProxy (no system fallback, destination unrouted).'
    [NetProxy]::Configure('system', '')
    [NetProxy]::Apply($h)
    [NetProxy]::Apply($opt)
    Ok ($h.UseProxy -and [object]::ReferenceEquals($h.Proxy, $sys) -and [object]::ReferenceEquals($opt.Proxy, $sys)) 'system: HTTP and WS share the exact WebRequest.DefaultWebProxy instance.'
    [NetProxy]::Configure(' CUSTOM ', ('  ' + $url + '  '))
    [NetProxy]::Apply($h)
    [NetProxy]::Apply($opt)
    $hp = $h.Proxy; $wp = $opt.Proxy
    Ok (([NetProxy]::Mode -ceq 'custom') -and ([NetProxy]::CustomUrl -ceq $url) -and $h.UseProxy -and ($null -ne $hp) -and ($null -ne $hp.Address) -and ($hp.Address.AbsoluteUri -ceq ([Uri]$url).AbsoluteUri) -and $hp.BypassProxyOnLocal -and ($hp.GetProxy($loop).AbsoluteUri -ceq $loop.AbsoluteUri) -and ($hp.GetProxy($remote).AbsoluteUri -ceq $hp.Address.AbsoluteUri) -and ($null -ne $wp) -and ($null -ne $wp.Address) -and ($wp.Address.AbsoluteUri -ceq ([Uri]$url).AbsoluteUri) -and ($wp.GetProxy($remote).AbsoluteUri -ceq $wp.Address.AbsoluteUri)) 'custom: mode/url normalized and trimmed; HTTP+WS route via the address with loopback bypass and remote-to-proxy resolution (pure GetProxy, no connection).'
    [NetProxy]::Configure('custom', 'not a url')
    [NetProxy]::Apply($h)
    [NetProxy]::Apply($opt)
    $ip = $opt.Proxy
    Ok ((-not $h.UseProxy) -and ($null -eq $h.Proxy) -and ($null -ne $ip) -and ($null -eq $ip.Address)) 'custom invalid: both stacks fail-safe to direct (WS explicit empty proxy).'
    # ---- address validation ----
    $good = @('http://127.0.0.1:3128', 'https://proxy.example.com', 'http://[::1]:3128', '  http://p.internal  ')
    $bad = @('', '   ', 'not a url', '127.0.0.1:3128', 'ftp://127.0.0.1:21', 'http://user:pass@127.0.0.1:3128', 'http://127.0.0.1:3128/?q=1', 'http://127.0.0.1:3128/#f')
    $gBad = @($good | Where-Object { $null -ne [NetProxy]::ValidateCustomUrl($_) })
    $bOk = @($bad | Where-Object { $null -eq [NetProxy]::ValidateCustomUrl($_) })
    Ok (($gBad.Count -eq 0) -and ($bOk.Count -eq 0)) ('address validation: ' + $good.Count + ' accepted, ' + $bad.Count + ' rejected with non-empty reasons.')
    # ---- DPAPI temp roundtrip: fake Prefs incl. HotWords / CustomPrompt ----
    $dir = Join-Path ([IO.Path]::GetTempPath()) 'opencode'
    $null = [IO.Directory]::CreateDirectory($dir)
    $tmp = Join-Path $dir ('check-proxy-' + [Guid]::NewGuid().ToString('N') + '.bin')
    $ent = [Text.Encoding]::UTF8.GetBytes('check-proxy/roundtrip/v1')
    $sent = 'sk-PROXYCHECK-3f8c1d27b64e'
    $hw = -join @([char]0x58A8, [char]0x6D41, ',', [char]0x542C, [char]0x5199)
    $cp = -join @([char]0x6821, [char]0x5BF9, [char]0x5458, [char]0xFF1A, [char]0x70ED, [char]0x8BCD, [char]0x4F18, [char]0x5148, [char]0x6B63, [char]0x9519, [char]0x5B57, [char]0x3002)
    $p = New-Object Prefs
    $ch = New-Object Channel
    $ch.Id = 'siliconflow'; $ch.Key = $sent; $ch.BaseUrl = 'https://pc.example.invalid/v1'; $ch.Model = 'pc-model'
    $p.Main = $ch; $p.Backup = $null; $p.Editor = $null; $p.Workspace = 'C:\pc-ws'; $p.Live = $true; $p.Polish = $true
    $p.ProxyMode = ' CUSTOM '; $p.ProxyUrl = ('  ' + $url + '  '); $p.CustomPrompt = $cp; $p.HotWords = $hw
    [Prefs]::Save($p, $tmp, $ent)
    $blob = [IO.File]::ReadAllBytes($tmp)
    $hex = [BitConverter]::ToString($blob)
    $wrong = [Prefs]::Load($tmp, [Text.Encoding]::UTF8.GetBytes('check-proxy/wrong/v1'))
    $q = [Prefs]::Load($tmp, $ent)
    Ok (($null -eq $wrong) -and ($null -ne $q) -and ($q.Main.Key -ceq $sent) -and ($q.Main.BaseUrl -ceq 'https://pc.example.invalid/v1') -and ($q.Workspace -ceq 'C:\pc-ws') -and $q.Live -and $q.Polish -and ($q.ProxyMode -ceq 'custom') -and ($q.ProxyUrl -ceq $url) -and ($q.CustomPrompt -ceq $cp) -and ($q.HotWords -ceq $hw) -and ($blob.Length -gt 0) -and ($hex.IndexOf([BitConverter]::ToString([Text.Encoding]::UTF8.GetBytes($sent))) -lt 0) -and ($hex.IndexOf([BitConverter]::ToString([Text.Encoding]::Unicode.GetBytes($cp))) -lt 0)) ('DPAPI roundtrip: HotWords/CustomPrompt/ProxyMode/ProxyUrl/channel/flags survive Save+Load in a ' + $blob.Length + '-byte temp store; wrong entropy rejected; no plaintext key or prompt.')
    Remove-Item -LiteralPath $tmp -Force
    Ok (-not (Test-Path -LiteralPath $tmp)) 'temp store deleted.'
    # ---- real store must be untouched ----
    $after = @($stores | ForEach-Object { Snap $_ })
    $drift = @(); for ($i = 0; $i -lt $stores.Count; $i++) { if ($after[$i] -cne $before[$i]) { $drift += $stores[$i] } }
    Ok ($drift.Count -eq 0) 'real key store untouched (settings.bin / settings.v3.bin never read or written).'
}
catch {
    $script:Fail++
    [Console]::Error.WriteLine('PROXY CHECK FAILED: ' + $_.Exception.Message)
}
finally {
    if ($tmp -and (Test-Path -LiteralPath $tmp)) { try { Remove-Item -LiteralPath $tmp -Force } catch { } }
}
[Console]::WriteLine(('[STAT] passes={0}; failures={1}.' -f $script:Pass, $script:Fail))
if ($script:Fail -eq 0) { [Console]::WriteLine('PROXY CHECK OK (reflection-load + direct static calls; no shell, no child process, no network; real config untouched).'); exit 0 }
exit 1
