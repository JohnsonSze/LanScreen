@echo off
setlocal
cd /d "%~dp0"
fltmc >nul 2>&1
if errorlevel 1 (
    if "%~1"=="elevated" (
        echo [ERROR] Administrator rights are required.
        goto :end
    )
    echo Requesting administrator permission...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList 'elevated' -Verb RunAs"
    exit /b
)
set "EXE=%~dp0LanScreenServer.exe"
if not exist "%EXE%" (
    echo LanScreenServer.exe not found. Run BUILD.bat first.
    goto :end
)
echo.
echo Firewall rule for:
echo   %EXE%
echo Allowed: devices on your local subnet only, on Private networks only.
echo.
netsh advfirewall firewall delete rule name=all program="%EXE%" >nul 2>&1
netsh advfirewall firewall add rule name="LanScreen (LAN only)" dir=in action=allow program="%EXE%" enable=yes profile=private remoteip=localsubnet
if errorlevel 1 (
    echo [ERROR] Could not add the firewall rule.
    goto :end
)
echo.
echo Current networks:
powershell -NoProfile -Command "Get-NetConnectionProfile | ForEach-Object { '   ' + $_.Name + '  :  ' + $_.NetworkCategory }"
echo.
echo If your HOME network shows Public, the TV will be blocked.
choice /C YN /M "Change all Public networks to Private now? Only do this at home"
if errorlevel 2 goto :end
powershell -NoProfile -Command "Get-NetConnectionProfile | Where-Object { $_.NetworkCategory -eq 'Public' } | Set-NetConnectionProfile -NetworkCategory Private"
echo Done.
:end
echo.
pause
