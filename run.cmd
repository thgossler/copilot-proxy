@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "PROJECT=%SCRIPT_DIR%CopilotProxy\CopilotProxy.csproj"
set "ACTION=run"
set "CONFIGURATION=Release"
set "HTTPS_ARGUMENT="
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
    set "ASPNETCORE_ENVIRONMENT=Development"
    shift
    goto parse_args
)
if /I "%~1"=="--https" (
    set "HTTPS_ARGUMENT=--https"
    shift
    goto parse_args
)
goto usage

:run_build
dotnet build "%PROJECT%" --configuration "%CONFIGURATION%" --nologo
if errorlevel 1 exit /b 1

if /I "%ACTION%"=="install-service" goto install_service

dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT%
exit /b %ERRORLEVEL%

:install_service
dotnet run --project "%PROJECT%" --configuration "%CONFIGURATION%" --no-build --no-launch-profile -- --host 127.0.0.1 %HTTPS_ARGUMENT% service install
exit /b %ERRORLEVEL%

:usage
echo Usage: %~nx0 [--debug] [--https] 1>&2
exit /b 2
