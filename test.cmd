@echo off
rem Builds and runs the logic tests against fake hardware (no admin rights, no fan touched).
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set OUT=%TEMP%\OmenFans.LogicTests.exe
"%FW%\csc.exe" /nologo /codepage:65001 /platform:x64 /main:LogicTests /out:"%OUT%" ^
  /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll ^
  /r:System.Management.dll tests\*.cs src\*.cs || exit /b 1
"%OUT%"
