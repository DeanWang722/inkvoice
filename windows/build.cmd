@echo off
setlocal EnableExtensions DisableDelayedExpansion
pushd "%~dp0" || exit /b 1
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" goto fail
if not exist "dist\" mkdir "dist"
if not exist "dist\" goto fail
echo Building InkVoice.exe ...
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /langversion:5 /codepage:65001 /utf8output /win32icon:InkVoice.ico /resource:InkVoice.ico,InkVoice.ico /win32manifest:app.manifest /out:dist\InkVoice.exe /r:System.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:WPF\UIAutomationClient.dll,WPF\UIAutomationTypes.dll,WPF\WindowsBase.dll Program.cs Microphone.cs Recognition.cs Settings.cs Timing.cs Visuals.cs VoiceHud.cs InkWave.cs Dashboard.cs Usage.cs Channels.cs NetProxy.cs Correction.cs Preferences.cs AliLive.cs Capability.cs InlineDraft.cs ModelProbe.cs ModelPicker.cs
if errorlevel 1 goto fail
echo Build OK: dist\InkVoice.exe
popd
exit /b 0

:fail
echo Build failed
popd
exit /b 1
