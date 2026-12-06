@echo off
rem Compile GpuOC.exe (VRAM + core en un seul programme), OcStatus.exe et OcApply.exe avec le compilateur C# fourni avec Windows.
rem Builds GpuOC.exe (VRAM + core in one program), OcStatus.exe and OcApply.exe with the C# compiler that ships with Windows.
set CSC="%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
%CSC% /nologo /platform:x64 /unsafe+ /optimize+ /out:"%~dp0GpuOC.exe" "%~dp0Main.cs" "%~dp0GpuOC.cs" "%~dp0VramOC.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: GpuOC & pause & exit /b 1)
%CSC% /nologo /platform:x64 /optimize+ /target:winexe /out:"%~dp0OcStatus.exe" "%~dp0OcStatus.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: OcStatus & pause & exit /b 1)
%CSC% /nologo /platform:x64 /optimize+ /out:"%~dp0OcApply.exe" "%~dp0OcApply.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: OcApply & pause & exit /b 1)
if exist "%~dp0VramOC.exe" del "%~dp0VramOC.exe"
echo OK : GpuOC.exe + OcStatus.exe + OcApply.exe
