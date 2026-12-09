@echo off
rem Builds AudioNodes.exe with the C# compiler that ships with Windows.
cd /d "%~dp0"
rem Any CPU: 64-bit on 64-bit Windows, 32-bit on 32-bit Windows, ARM64 on Windows 11 on ARM, and 32-bit Intel through
rem the built-in emulation on Windows 10 on ARM. 32-bit Windows has only the 32-bit compiler.
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
"%FW%\csc.exe" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll "/r:%FW%\WPF\System.Speech.dll" /win32icon:icon\AudioNodes.ico /out:AudioNodes.exe Interop.cs Engine.cs Nodes.cs NodeEditor.cs Speech.cs SpeechEngine.cs Languages.cs Translate.cs Logging.cs Logic.cs Numbers.cs Modules.cs Tidy.cs AudioFile.cs AppDevices.cs Cables.cs Video.cs VideoFx.cs Img.cs Installer.cs Recorder.cs Duck.cs Profiles.cs Capture.cs Camera.cs Midi.cs AppMute.cs Theme.cs SpeechSetup.cs MainForm.cs
