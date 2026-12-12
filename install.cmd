@echo off
setlocal
set "FORWARDED_ARGUMENTS="

:parse_args
if "%~1"=="" goto install
if /I "%~1"=="--debug" goto accept_argument
if /I "%~1"=="--https" goto accept_argument
if /I "%~1"=="--help" (
    echo Usage: %~nx0 [--debug] [--https]
    exit /b 0
)
goto usage

:accept_argument
set "FORWARDED_ARGUMENTS=%FORWARDED_ARGUMENTS% %~1"
shift
goto parse_args

:install
call "%~dp0run.cmd" --install-service %FORWARDED_ARGUMENTS%
exit /b %ERRORLEVEL%

:usage
echo Usage: %~nx0 [--debug] [--https] 1>&2
exit /b 2
