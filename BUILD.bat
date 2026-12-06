@echo off
setlocal
cd /d "%~dp0"
title LanScreen - Build
echo.
echo  ============================================================
echo    LanScreen build: PC server + Android TV app
echo    First run downloads about 430 MB of tools into .\tools
echo  ============================================================
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" goto :nocsc
if not exist "build" mkdir "build"
"%CSC%" /nologo /codepage:65001 /optimize+ /out:"build\BuildTool.exe" /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Drawing.dll "src\BuildTool.cs"
if errorlevel 1 goto :fail
"build\BuildTool.exe"
if errorlevel 1 goto :fail
echo.
pause
exit /b 0

:nocsc
echo.
echo [ERROR] The .NET Framework 4 C# compiler was not found.
echo         It is part of Windows 10 and 11. Install .NET Framework 4.8 and try again.
:fail
echo.
echo Build failed. Read the messages above.
pause
exit /b 1
