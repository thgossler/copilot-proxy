@echo off
rem Installs Copilot Proxy as the current user's Windows scheduled task, or removes it.
rem Usage: install.cmd [--debug] [--https] [--kill] [--force-login]
rem        install.cmd --remove
rem --remove must be used alone; all other options are forwarded to run.cmd --install-service.
setlocal
set "SCRIPT_DIR=%~dp0"
set "PROJECT=%SCRIPT_DIR%CopilotProxy\CopilotProxy.csproj"
set "FORWARDED_ARGUMENTS="
set "REMOVE=0"
set "INSTALL_OPTIONS=0"

:parse_args
if "%~1"=="" goto dispatch
if /I "%~1"=="--remove" (
    set "REMOVE=1"
    shift
    goto parse_args
)
if /I "%~1"=="--debug" goto accept_argument
if /I "%~1"=="--https" goto accept_argument
if /I "%~1"=="--kill" goto accept_argument
if /I "%~1"=="--force-login" goto accept_argument
if /I "%~1"=="--help" (
    echo Usage: %~nx0 [--debug] [--https] [--kill] [--force-login]
    echo        %~nx0 --remove
    exit /b 0
)
goto usage

:accept_argument
set "INSTALL_OPTIONS=1"
set "FORWARDED_ARGUMENTS=%FORWARDED_ARGUMENTS% %~1"
shift
goto parse_args

:dispatch
if "%REMOVE%"=="0" goto install
if "%INSTALL_OPTIONS%"=="1" goto remove_with_options
dotnet run --project "%PROJECT%" --configuration Release --no-build --no-launch-profile -- service uninstall
exit /b %ERRORLEVEL%

:install
call "%SCRIPT_DIR%run.cmd" --install-service %FORWARDED_ARGUMENTS%
exit /b %ERRORLEVEL%

:remove_with_options
echo --remove cannot be combined with install options. 1>&2
exit /b 2

:usage
echo Usage: %~nx0 [--debug] [--https] [--kill] [--force-login] 1>&2
echo        %~nx0 --remove 1>&2
exit /b 2
