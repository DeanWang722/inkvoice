# Off-screen model-picker behavior check (x64 .NET Framework, C# 5, STA).
#
# Wrapper ONLY: this script compiles windows\*.cs (the application sources,
# which pick up ModelProbe.cs / ModelPicker.cs automatically as they land)
# plus tests\Picker.cs and runs the temporary executable. Every verification
# -- the 127.0.0.1 random-port fake service, the off-screen dialog driving
# and all behavior assertions -- lives in tests\Picker.cs (STA comes from the
# compiled [STAThread] Main); no shell test logic here.
#
# Exit code is the check body's own exit code (0 pass / 1 assertion failed /
# 2 watchdog timeout); a csc failure propagates as-is.
$ErrorActionPreference = 'Stop'
$out = Join-Path ([IO.Path]::GetTempPath()) ("ptt-picker-" + [Guid]::NewGuid().ToString('N') + ".exe")
try {
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /main:Picker /platform:x64 /optimize+ /langversion:5 /codepage:65001 /utf8output /out:$out /r:System.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:WPF\UIAutomationClient.dll,WPF\UIAutomationTypes.dll,WPF\WindowsBase.dll "$PSScriptRoot\*.cs" "$PSScriptRoot\tests\Picker.cs"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $out
    exit $LASTEXITCODE
} finally {
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
}
