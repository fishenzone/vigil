@echo off
setlocal
set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "BIN=%~dp0bin"
if not exist "%BIN%" mkdir "%BIN%"
if errorlevel 1 exit /b 1
set COMMON=/nologo /warnaserror+ /optimize+ /platform:x64 /codepage:65001 /win32icon:"%~dp0Vigil.ico" /resource:"%~dp0Vigil.ico",Vigil.ico /r:System.Management.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
"%CSC%" /target:winexe /win32manifest:"%~dp0app.manifest" /out:"%BIN%\Vigil.exe" %COMMON% "%~dp0Hardware.cs" "%~dp0Monitor.cs" "%~dp0WriterHistory.cs" "%~dp0DiskTrace.cs" "%~dp0Dashboard.cs"
if errorlevel 1 exit /b 1
if /i "%~1"=="test" (
    "%CSC%" /target:exe /main:Vigil.Tests /out:"%BIN%\Checks.exe" %COMMON% /r:"%BIN%\Vigil.exe" "%~dp0Tests.cs"
    if errorlevel 1 exit /b 1
    "%BIN%\Checks.exe"
    if errorlevel 1 exit /b 1
)
