@echo off
rem Stops, rebuilds, and freshly starts Copilot Proxy.
rem Usage: restart.cmd [--debug] [--https]
rem With no arguments, reuses installed-service settings or recovers foreground debug/HTTPS options.
setlocal EnableExtensions EnableDelayedExpansion

set "SCRIPT_DIR=%~dp0"
set "PROJECT=%SCRIPT_DIR%CopilotProxy\CopilotProxy.csproj"
set "CONFIGURATION=Release"
set "HTTPS_ARGUMENT="
set "EXPLICIT_OPTIONS=0"
set "ASPNETCORE_ENVIRONMENT=Production"

:parse_args
if "%~1"=="" goto determine_mode
set "EXPLICIT_OPTIONS=1"
if /I "%~1"=="--debug" (
    set "CONFIGURATION=Debug"
    set "ASPNETCORE_ENVIRONMENT=Development"
    shift
    goto parse_args
)
if /I "%~1"=="--https" (
    set "HTTPS_ARGUMENT=--https"
    shift
    goto parse_args
)
if /I "%~1"=="--help" (
    echo Usage: %~nx0 [--debug] [--https]
    exit /b 0
)
goto usage

:determine_mode
set "SERVICE_INSTALLED=0"
schtasks.exe /Query /TN CopilotProxy >nul 2>&1 && set "SERVICE_INSTALLED=1"
set "SERVICE_DIRECTORY=%USERPROFILE%\.copilot-proxy\service"
set "SERVICE_OPTIONS=%SERVICE_DIRECTORY%\service-options.json"
set "TASK_XML=%SERVICE_DIRECTORY%\windows-task.xml"

if "%SERVICE_INSTALLED%"=="1" if "%EXPLICIT_OPTIONS%"=="0" if exist "%TASK_XML%" (
    findstr /I /C:"\Debug\" "%TASK_XML%" >nul 2>&1 && (
        set "CONFIGURATION=Debug"
        set "ASPNETCORE_ENVIRONMENT=Development"
    )
)

if "%SERVICE_INSTALLED%"=="1" goto restart_service

set "RECOVERED_OPTIONS="
if "%EXPLICIT_OPTIONS%"=="0" (
    if exist "%USERPROFILE%\.copilot-proxy\foreground-options.txt" (
        for /f "usebackq delims=" %%A in ("%USERPROFILE%\.copilot-proxy\foreground-options.txt") do set "RECOVERED_OPTIONS=%%A"
    )
    set "RECOVERY_FILE=%TEMP%\copilot-proxy-restart-%RANDOM%.txt"
    powershell.exe -NoProfile -Command "$p = Get-CimInstance Win32_Process | Where-Object { ($_.Name -ieq 'CopilotProxy.exe') -or (($_.Name -ieq 'dotnet.exe') -and $_.CommandLine -match 'CopilotProxy\.dll') }; if ($p) { $o = @(); if (($p | Where-Object { $_.CommandLine -match '[\\/]Debug[\\/]' } | Select-Object -First 1)) { $o += '--debug' }; if (($p | Where-Object { $_.CommandLine -match '(^|\s)--https(\s|$)' } | Select-Object -First 1)) { $o += '--https' }; $o -join ' ' }" > "!RECOVERY_FILE!"
    for /f "usebackq delims=" %%A in ("!RECOVERY_FILE!") do set "RECOVERED_OPTIONS=%%A"
    del /Q "!RECOVERY_FILE!" >nul 2>&1

    echo(!RECOVERED_OPTIONS!| findstr /I /C:"--debug" >nul 2>&1 && (
        set "CONFIGURATION=Debug"
        set "ASPNETCORE_ENVIRONMENT=Development"
    )
    echo(!RECOVERED_OPTIONS!| findstr /I /C:"--https" >nul 2>&1 && set "HTTPS_ARGUMENT=--https"
)

powershell.exe -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { ($_.Name -ieq 'CopilotProxy.exe') -or (($_.Name -ieq 'dotnet.exe') -and $_.CommandLine -and ($_.CommandLine -match 'CopilotProxy\.dll')) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
if errorlevel 1 exit /b 1

dotnet build "%PROJECT%" --configuration "%CONFIGURATION%" --nologo
if errorlevel 1 exit /b 1

goto start_foreground

:restart_service
echo Stopping the installed Copilot Proxy service...
if exist "%SERVICE_DIRECTORY%\service-process.txt" (
    for /f "usebackq delims=" %%A in ("%SERVICE_DIRECTORY%\service-process.txt") do (
        if not defined SERVICE_PROCESS_ID set "SERVICE_PROCESS_ID=%%A"
    )
)
if defined SERVICE_PROCESS_ID taskkill.exe /PID %SERVICE_PROCESS_ID% /T /F >nul 2>&1
schtasks.exe /End /TN CopilotProxy >nul 2>&1
powershell.exe -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { ($_.Name -ieq 'CopilotProxy.exe') -or (($_.Name -ieq 'dotnet.exe') -and $_.CommandLine -and ($_.CommandLine -match 'CopilotProxy\.dll')) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
if errorlevel 1 exit /b 1

dotnet build "%PROJECT%" --configuration "%CONFIGURATION%" --nologo
if errorlevel 1 exit /b 1

if "%EXPLICIT_OPTIONS%"=="1" (
    dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT% service install
) else (
    dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- service start
)
exit /b %ERRORLEVEL%

:start_foreground
if not exist "%USERPROFILE%\.copilot-proxy" mkdir "%USERPROFILE%\.copilot-proxy"
set "SAVED_OPTIONS="
if /I "%CONFIGURATION%"=="Debug" set "SAVED_OPTIONS=--debug"
if defined HTTPS_ARGUMENT (
    if defined SAVED_OPTIONS (set "SAVED_OPTIONS=%SAVED_OPTIONS% --https") else (set "SAVED_OPTIONS=--https")
)
> "%USERPROFILE%\.copilot-proxy\foreground-options.txt" echo(%SAVED_OPTIONS%
dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT%
exit /b %ERRORLEVEL%

:usage
echo Usage: %~nx0 [--debug] [--https] 1>&2
exit /b 2
