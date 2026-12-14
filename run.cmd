@echo off
rem Rebuilds and starts Copilot Proxy in the foreground.
rem Usage: run.cmd [--debug] [--https] [--kill] [--force-login]
rem --kill stops a running proxy without prompting; --force-login runs login --force before startup.
rem Internal option: --install-service installs the rebuilt proxy as the Windows user task instead.
setlocal

set "SCRIPT_DIR=%~dp0"
set "PROJECT=%SCRIPT_DIR%CopilotProxy\CopilotProxy.csproj"
set "ACTION=run"
set "CONFIGURATION=Release"
set "HTTPS_ARGUMENT="
set "SAVED_OPTIONS="
set "STOP_MODE=-Prompt"
set "FORCE_LOGIN=0"
set "ASPNETCORE_ENVIRONMENT=Production"

:parse_args
if "%~1"=="" goto run_build
if /I "%~1"=="--install-service" (
    set "ACTION=install-service"
    shift
    goto parse_args
)
if /I "%~1"=="--debug" (
    set "CONFIGURATION=Debug"
    set "SAVED_OPTIONS=%SAVED_OPTIONS% --debug"
    set "ASPNETCORE_ENVIRONMENT=Development"
    shift
    goto parse_args
)
if /I "%~1"=="--https" (
    set "HTTPS_ARGUMENT=--https"
    set "SAVED_OPTIONS=%SAVED_OPTIONS% --https"
    shift
    goto parse_args
)
if /I "%~1"=="--kill" (
    set "STOP_MODE=-Force"
    shift
    goto parse_args
)
if /I "%~1"=="--force-login" (
    set "FORCE_LOGIN=1"
    shift
    goto parse_args
)
goto usage

:run_build
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%scripts\stop-running-proxy.ps1" %STOP_MODE%
if errorlevel 1 exit /b 1

dotnet build "%PROJECT%" --configuration "%CONFIGURATION%" --nologo
if errorlevel 1 exit /b 1

if "%FORCE_LOGIN%"=="1" (
    dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- login --force
    if errorlevel 1 exit /b 1
)

if /I "%ACTION%"=="install-service" goto install_service

if not exist "%USERPROFILE%\.copilot-proxy" mkdir "%USERPROFILE%\.copilot-proxy"
if defined SAVED_OPTIONS (
    > "%USERPROFILE%\.copilot-proxy\foreground-options.txt" echo %SAVED_OPTIONS:~1%
) else (
    > "%USERPROFILE%\.copilot-proxy\foreground-options.txt" echo.
)
dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT%
exit /b %ERRORLEVEL%

:install_service
dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT% service install
exit /b %ERRORLEVEL%

:usage
echo Usage: %~nx0 [--debug] [--https] [--kill] [--force-login] 1>&2
exit /b 2
