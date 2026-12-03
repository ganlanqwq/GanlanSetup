@echo off
rem Compiles HelloApp.exe with the C# compiler included in Windows (.NET Framework 4.x).
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /win32icon:"%~dp0..\assets\icon.ico" /out:"%~dp0..\app\HelloApp.exe" "%~dp0HelloApp.cs"
