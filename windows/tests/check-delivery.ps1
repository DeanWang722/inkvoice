$ErrorActionPreference = 'Stop'
$out = Join-Path ([IO.Path]::GetTempPath()) ("inkvoice-" + [Guid]::NewGuid().ToString('N') + ".exe")
try {
    foreach ($test in 'MicChoice', 'Delivery') {
        & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /main:$test /platform:x64 /langversion:5 /codepage:65001 /out:$out /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:WPF\UIAutomationClient.dll,WPF\UIAutomationTypes.dll,WPF\WindowsBase.dll "$PSScriptRoot\..\*.cs" "$PSScriptRoot\$test.cs"
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        & $out
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
} finally {
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
}
