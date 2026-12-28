# Offline provider, settings migration and dispatch tests (x64 .NET Framework).
$ErrorActionPreference = 'Stop'
$out = Join-Path ([IO.Path]::GetTempPath()) ("ptt-providers-" + [Guid]::NewGuid().ToString('N') + ".exe")
try {
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /main:Providers /platform:x64 /optimize+ /langversion:5 /codepage:65001 /utf8output /out:$out /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:WPF\UIAutomationClient.dll,WPF\UIAutomationTypes.dll,WPF\WindowsBase.dll "$PSScriptRoot\*.cs" "$PSScriptRoot\tests\Providers.cs"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $out
    exit $LASTEXITCODE
} finally {
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
}
