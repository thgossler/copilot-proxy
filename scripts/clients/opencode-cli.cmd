@echo off
rem Starts OpenCode against Copilot Proxy, using any model available through GitHub Copilot,
rem with the current directory as workspace.
rem
rem Usage: scripts\clients\opencode-cli.cmd [model] [opencode arguments...]
rem   scripts\clients\opencode-cli.cmd claude-sonnet-5
rem   scripts\clients\opencode-cli.cmd gpt-5.3-codex
rem
rem Arguments: [model] is optional; when omitted, the script displays a numbered model picker.
rem Any remaining arguments are passed unchanged to OpenCode.
rem The script registers three providers so /models can switch between Anthropic Messages,
rem OpenAI Responses, and OpenAI Chat Completions.
rem State is written below scripts\clients\.agents\opencode, leaving global OpenCode state untouched.
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0helpers\copilot-proxy-client.ps1" opencode %*
exit /b %ERRORLEVEL%
