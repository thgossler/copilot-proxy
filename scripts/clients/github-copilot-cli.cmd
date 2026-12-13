@echo off
rem Starts GitHub Copilot CLI in offline BYOK mode against Copilot Proxy, using any model
rem available through GitHub Copilot, with the current directory as workspace.
rem
rem Usage: scripts\clients\github-copilot-cli.cmd [model] [copilot arguments...]
rem   scripts\clients\github-copilot-cli.cmd claude-sonnet-5
rem   scripts\clients\github-copilot-cli.cmd gpt-5.3-codex
rem
rem Arguments: [model] is optional; when omitted, the script displays a numbered model picker.
rem Any remaining arguments are passed unchanged to GitHub Copilot CLI.
rem Claude models use the Anthropic Messages API, GPT models the Responses API, and other
rem models Chat Completions. Override with COPILOT_PROVIDER_TYPE / COPILOT_PROVIDER_WIRE_API.
rem State is written below scripts\clients\.agents\copilot-cli, leaving %%USERPROFILE%%\.copilot untouched.
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0helpers\copilot-proxy-client.ps1" copilot %*
exit /b %ERRORLEVEL%
