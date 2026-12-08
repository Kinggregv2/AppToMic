@echo off
rem Builds AppToMic.exe with the C# compiler that ships with Windows.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll "/r:%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll" /out:AppToMic.exe Interop.cs Engine.cs Nodes.cs NodeEditor.cs Speech.cs SpeechEngine.cs Languages.cs Translate.cs Logging.cs Logic.cs Numbers.cs Examples.cs AudioFile.cs AppDevices.cs Cables.cs Video.cs Capture.cs Camera.cs Midi.cs AppMute.cs Theme.cs SpeechSetup.cs MainForm.cs
