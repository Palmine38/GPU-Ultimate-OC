@echo off
rem Compile VramOC.exe et GpuOC.exe avec le compilateur C# fourni avec Windows (aucune installation requise).
rem Builds VramOC.exe and GpuOC.exe with the C# compiler that ships with Windows (nothing to install).
set CSC="%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
%CSC% /nologo /platform:x64 /unsafe+ /optimize+ /out:"%~dp0VramOC.exe" "%~dp0VramOC.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: VramOC & pause & exit /b 1)
%CSC% /nologo /platform:x64 /unsafe+ /optimize+ /out:"%~dp0GpuOC.exe" "%~dp0GpuOC.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: GpuOC & pause & exit /b 1)
%CSC% /nologo /platform:x64 /optimize+ /out:"%~dp0OcStatus.exe" "%~dp0OcStatus.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: OcStatus & pause & exit /b 1)
%CSC% /nologo /platform:x64 /optimize+ /out:"%~dp0OcApply.exe" "%~dp0OcApply.cs" "%~dp0Common.cs"
if errorlevel 1 (echo ECHEC / FAILED: OcApply & pause & exit /b 1)
echo OK : VramOC.exe + GpuOC.exe + OcStatus.exe + OcApply.exe
