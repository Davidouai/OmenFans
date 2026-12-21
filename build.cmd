@echo off
rem Builds OmenFans.exe with the C# compiler that ships with Windows (nothing to install).
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe /out:OmenFans.exe ^
  /win32manifest:src\app.manifest /win32icon:src\app.ico ^
  /resource:src\MainWindow.xaml,MainWindow.xaml /resource:src\app.ico,app.ico ^
  /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll ^
  /r:System.Management.dll src\*.cs
