# Loopback integration check for the universal channel layer (x64 .NET
# Framework, C# 5), with full statistics isolation.
#
# Isolation strategy (NO snapshot/restore of real user stats):
#   1. copy windows\*.cs + tests\Loopback.cs into a temp source directory;
#   2. rewrite EVERY Environment.GetFolderPath(LocalApplicationData)
#      expression -- one-line and wrapped forms, application sources and
#      the test itself -- into an isolated temp path literal;
#   3. verify the rewrite: no copied file may still reference the
#      SpecialFolder.LocalApplicationData enum token, the test file must
#      have been rewritten, and at least four fetches must have been
#      replaced in total;
#   4. compile the patched copies (csc /langversion:5 /main:Loopback) and
#      run the resulting temporary executable;
#   5. clean up: remove the temp source directory and the isolated stats
#      directory (the run only ever wrote there).
#
# Inside that executable a temporary TcpListener-based fake service on a
# random 127.0.0.1 port verifies, with fake keys and fake loopback endpoints
# only (no external network, no real configuration):
#   * Recognition.RunPair: a failing main leg (HTTP 500) fails over to the
#     backup leg and returns its text; each leg carries its own channel key;
#     per-key usage accounting and per-dispatch timing lines are verified;
#   * Correction.Apply: the loopback chat endpoint returns the corrected
#     text, and a stalled endpoint falls back to the original text at the
#     1200 ms hard timeout.
$ErrorActionPreference = 'Stop'

$stamp = [Guid]::NewGuid().ToString('N')
$here = Split-Path -Parent $PSScriptRoot                      # windows\
$work = Join-Path ([IO.Path]::GetTempPath()) ("ptt-loopback-src-" + $stamp)
$data = Join-Path ([IO.Path]::GetTempPath()) ("ptt-loopback-data-" + $stamp)
$exe = Join-Path $work 'ptt-loopback.exe'

# C# string literal with escaped backslashes; "$" is also escaped because
# .NET regex replacement strings treat it specially.
$literal = '"' + $data.Replace('\', '\\').Replace('$', '$$') + '"'
$pattern = 'Environment\.GetFolderPath\(\s*Environment\.SpecialFolder\.LocalApplicationData\s*\)'

try {
    New-Item -ItemType Directory -Path $work | Out-Null
    Copy-Item -Path (Join-Path $here '*.cs') -Destination $work
    Copy-Item -Path (Join-Path $PSScriptRoot 'Loopback.cs') -Destination $work

    $files = @(Get-ChildItem -LiteralPath $work -Filter '*.cs')
    if ($files.Count -lt 5) { throw ("source copy incomplete: " + $files.Count + " file(s)") }

    $total = 0
    $testCount = 0
    foreach ($file in $files) {
        $text = [IO.File]::ReadAllText($file.FullName)
        $count = [regex]::Matches($text, $pattern).Count
        if ($count -gt 0) {
            [IO.File]::WriteAllText($file.FullName, [regex]::Replace($text, $pattern, $literal))
            if ($file.Name -eq 'Loopback.cs') { $testCount = $count }
        }
        $total += $count
    }

    # Verify the rewrite: no SpecialFolder.LocalApplicationData code token may
    # survive (prose mentions in comments are fine) and the test itself must
    # run against the isolated path.
    $missed = @()
    foreach ($file in $files) {
        if ([IO.File]::ReadAllText($file.FullName) -match 'SpecialFolder\.LocalApplicationData') { $missed += $file.Name }
    }
    if ($missed.Count -gt 0) { throw ("rewrite miss in: " + ($missed -join ', ')) }
    if ($total -lt 4 -or $testCount -lt 1) {
        throw ("rewrite verification failed: total=" + $total + " test=" + $testCount)
    }
    Write-Host ("[PASS] sandbox rewrite: " + $total + " LocalApplicationData fetch(es) -> " + $data)

    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /main:Loopback /platform:x64 /optimize+ /langversion:5 /codepage:65001 /utf8output /out:$exe /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:WPF\UIAutomationClient.dll,WPF\UIAutomationTypes.dll,WPF\WindowsBase.dll "$work\*.cs"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $exe
    exit $LASTEXITCODE
} finally {
    foreach ($dir in @($work, $data)) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    }
}
